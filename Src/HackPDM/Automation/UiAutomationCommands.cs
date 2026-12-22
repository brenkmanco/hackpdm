using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;

using HackPDM.Core.Automation;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.Dialogs;
using HackPDM.Shell;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace HackPDM.Automation;

/// <summary>Registers the commands that drive the desktop UI: navigation, panels, visual tree, dialogs, view models and workflows.</summary>
internal static partial class UiAutomationCommands
{
	private const AutomationHints UiRead = AutomationHints.ReadOnly | AutomationHints.RequiresUi;
	private const AutomationHints UiChange = AutomationHints.ChangesUi | AutomationHints.RequiresUi;
	private const AutomationHints UiAct = AutomationHints.RequiresUi;

	private static readonly string[] s_dialogResultValues = [ "OK", "Cancel", "Yes", "No", "Retry", "Abort", "Ignore", "TryAgain", "Continue" ];
	private static readonly string[] s_panelActionValues = [ "show", "close", "toggle", "detach", "dock", "minimal", "full" ];
	private static readonly HashSet<string> s_affirmativeDialogLabels = new( StringComparer.OrdinalIgnoreCase ) {
		"OK", "Yes", "Retry", "Ignore", "Try", "TryAgain", "Continue",
	};

	private const string DialogsArgDescription =
		"How dialogs raised while it runs are handled: 'auto_ok' (default; OK-only notices answered, questions shown — answer them with dialogs.respond), "
		+ "'auto_accept' (Yes/OK to everything), 'auto_decline' (No/Cancel to everything), 'show' (show all).";

	public static void Register( AutomationRegistry r )
	{
		RegisterNavigation( r );
		RegisterUiTree( r );
		RegisterDialogs( r );
		RegisterViewModels( r );
		RegisterFileManager( r );
		RegisterSession( r );
		RegisterOperations( r );
	}

	private static void AddUi(
		this CommandGroup g, string name, string title, string desc, Action<SchemaBuilder>? schema,
		Func<AutomationArgs, AutomationContext, object?> work, AutomationHints? hints = null )
		=> g.Add( name, title, desc, schema, ( a, ctx, token ) => UiThread.RunAsync( () => work( a, ctx ), token ), hints );

	private static void AddUi(
		this CommandGroup g, string name, string title, string desc,
		Func<AutomationArgs, AutomationContext, object?> work, AutomationHints? hints = null )
		=> g.AddUi( name, title, desc, null, work, hints );

	private static void AddVm(
		this CommandGroup g, string name, string title, string desc, Action<SchemaBuilder> extraSchema,
		Func<LiveViewModel, AutomationArgs, object?> work, AutomationHints? hints = null, string vmDesc = "View model key" )
		=> g.AddUi( name, title, desc, s => extraSchema( s.Vm( vmDesc ) ),
			( a, _ ) => work( ViewModelAutomation.Get( a.RequiredString( "vm" ) ), a ), hints );

	private static SchemaBuilder UiDialogs( this SchemaBuilder s, bool withEnum = true )
		=> s.Dialogs( DialogsArgDescription, withEnum );

	private static Task EnsurePageAsync<TView>( NavigatePageMenu page, CancellationToken token )
		=> UiThread.RunAsync( () =>
		{
			if( HackApp.HomePage?.ContentFrame.Content is not TView )
				AppComposition.Navigation.NavigateTo( page );
		}, token );

	// ------------------------------------------------------------------ navigation & panels

	private static void RegisterNavigation( AutomationRegistry r )
	{
		CommandGroup nav = r.Group( "nav", UiChange );

		nav.AddUi( "current", "Current page",
			"The page shown in the main window, the rail item selected, whether the status/search drawers are open, and all open windows.",
			static ( _, _ ) => CurrentNav(), UiRead );

		nav.Add( "pages", "Available pages",
			"The pages of the navigation rail: HackFileManager (vault browser), DependencyGraph, ProfileManager (login/profiles), Configuration (Odoo + client settings), Settings (app settings/theme). File manager and graph require login.",
			static ( _, _ ) => Enum.GetValues<NavigatePageMenu>().Select( static p => new
			{
				page = p.ToString(),
				view = HomeView.PageTypeOf( p ).Name,
				requiresLogin = p is NavigatePageMenu.HackFileManager or NavigatePageMenu.DependencyGraph,
			} ).ToList(), UiRead );

		nav.Add( "go", "Navigate to a page",
			"Shows a page of the main window (like clicking its rail item) and waits until it is displayed. Pages needing login show the 'not signed in' page instead when signed out.",
			static s => s.Enum<NavigatePageMenu>( "page", "Page to show", required: true )
				.TimeoutMs( 10_000, "How long to wait for the page", 0, 60_000 ),
			static async ( a, _, token ) =>
			{
				ThrowIfOperationLocked( "Navigate" );
				NavigatePageMenu page = a.RequiredEnum<NavigatePageMenu>( "page" );
				Type expected = HomeView.PageTypeOf( page );
				await UiThread.RunAsync( () => {
					ThrowIfOperationLocked( "Navigate" );
					AppComposition.Navigation.NavigateTo( page );
				}, token );
				bool shown = await UiThread.WaitUntilAsync(
					() => HackApp.HomePage?.ContentFrame.CurrentSourcePageType is { } t
						&& ( t == expected || t == typeof( NotLoggedInView ) ),
					a.TimeSpanMs( "timeout_ms", 10_000 ), token );
				return new { requested = page.ToString(), shown, state = await UiThread.RunAsync( CurrentNav, token ) };
			} );

		nav.Add( "back", "Go back",
			"Goes back to the previously shown page (the rail's back button).",
			static ( _, _, token ) => {
				ThrowIfOperationLocked( "Navigate Back" );
				return UiThread.RunAsync<object?>( async () => {
					ThrowIfOperationLocked( "Navigate Back" );
					HomeView home = HackApp.HomePage ?? throw AutomationException.UiUnavailable( "the home page is not loaded" );
					await home.GoBackAsync();
					return CurrentNav();
				}, token );
			} );

		CommandGroup panels = r.Group( "panels", UiChange );
		foreach( (string panel, string title, bool isStatus) in new[] { ("status", "Status Log", true), ("search", "Search Vault", false) } ) {
			panels.Add( panel, $"{title} panel",
				$"Shows, hides or rearranges the {title} panel: show, close, toggle, detach (own window), dock (drawer in the main window), minimal (compact) or full.",
				static s => s.String( "action", "What to do", required: true, @enum: s_panelActionValues ),
				async ( a, _, token ) =>
				{
					if( !isStatus ) {
						ThrowIfOperationLocked( "Search Vault" );
					}
					string action = a.RequiredString( "action" ).ToLowerInvariant();
					await UiThread.RunAsync( () => {
						if( !isStatus ) {
							ThrowIfOperationLocked( "Search Vault" );
						}
						return ExecutePanelActionAsync( isStatus, action, token );
					}, token );
					await Task.Delay( 250, token );
					return await UiThread.RunAsync( CurrentNav, token );
				} );
		}
	}

	private static async Task ExecutePanelActionAsync( bool isStatus, string action, CancellationToken token )
	{
		IDialogService d = AppComposition.Dialogs;
		if( action == "detach" )
		{
			await ( isStatus ? d.DetachStatusWindowAsync( token ) : d.DetachSearchWindowAsync( token ) );
			return;
		}
		Action act = action switch
		{
			"show" => isStatus ? d.ShowStatusWindow : d.ShowSearchWindow,
			"close" => isStatus ? d.CloseStatusWindow : d.CloseSearchWindow,
			"toggle" => isStatus ? d.ToggleStatusWindow : d.ToggleSearchWindow,
			"dock" => isStatus ? d.DockStatusWindow : d.DockSearchWindow,
			"minimal" => isStatus ? () => d.SetStatusMinimalMode( true ) : () => d.SetSearchMinimalMode( true ),
			"full" => isStatus ? d.ShowFullStatusWindow : d.ShowFullSearchWindow,
			_ => throw AutomationArgs.Invalid( "action", "show, close, toggle, detach, dock, minimal or full" ),
		};
		act();
	}

	private static object CurrentNav()
	{
		HomeView? home = HackApp.HomePage;
		return new
		{
			page = home?.ContentFrame.CurrentSourcePageType?.Name,
			railItem = home?.CurrentMenu.ToString(),
			canGoBack = home?.ContentFrame.CanGoBack ?? false,
			statusDrawerOpen = home?.IsStatusDrawerOpen ?? false,
			searchDrawerOpen = home?.IsSearchDrawerOpen ?? false,
			loggedIn = AppComposition.Session.IsLoggedIn,
			windows = AutomationWindows.All.Select( static w => UiInspector.DescribeWindow( w.Id, w.Window ) ).ToList(),
		};
	}

	// ------------------------------------------------------------------ visual tree

	private static UiQuery QueryFrom( AutomationArgs a, bool interactiveDefault ) => new(
		WindowId: a.Int( "window_id" ),
		RootId: a.String( "root_id" ),
		InteractiveOnly: a.Bool( "interactive_only", interactiveDefault ),
		IncludeHidden: a.Bool( "include_hidden", false ),
		IncludeText: a.Bool( "include_text", true ),
		MaxDepth: a.Int( "max_depth", 64 ),
		MaxNodes: a.Int( "max_nodes", 1500 ),
		Name: a.String( "name" ),
		Type: a.String( "type" ),
		Text: a.String( "text" ),
		AutomationId: a.String( "automation_id" ) );

	private static SchemaBuilder SelectorSchema( SchemaBuilder s )
		=> s.Strings(
				("name", "x:Name of the element (exact, case-insensitive)"),
				("type", "Control type, e.g. Button, TextBox, ComboBox, CheckBox, ListView, TreeViewItem (base types match too)"),
				("text", "Substring of the label (automation name, content, header, tooltip) or current text"),
				("automation_id", "AutomationProperties.AutomationId") )
			.WindowId( "Only this window (see nav.current)" )
			.String( "root_id", "Only below this element id" );

	private static void RegisterUiTree( AutomationRegistry r )
	{
		CommandGroup ui = r.Group( "ui", UiRead );

		ui.AddUi( "snapshot", "Snapshot the UI",
			"Describes what is on screen. Default: a flat list per window of interactive elements (buttons, text boxes, combo boxes, lists, toggles, tree items) plus visible text, each with an 'id' to pass to ui.act, its type, x:Name, label, value, available actions, enabled state, bounds and a landmark 'path'. Use mode='tree' for the nested structure, interactive_only=false for every element, root_id/window_id to narrow it down. Ids stay valid while the element lives.",
			static s => s.String( "mode", "flat or tree", @default: "flat", @enum: [ "flat", "tree" ] )
				.WindowId()
				.String( "root_id", "Start at this element id" )
				.Booleans(
					("interactive_only", "Only actionable elements, visible text and named landmarks", true),
					("include_text", "Include TextBlocks", true),
					("include_hidden", "Include collapsed elements", false) )
				.Integer( "max_depth", "Maximum depth", @default: 64 )
				.Integer( "max_nodes", "Maximum elements", @default: 1500, minimum: 1, maximum: 20_000 ),
			static ( a, _ ) => UiInspector.Snapshot( QueryFrom( a, true ), a.String( "mode" ) == "tree" ) );

		ui.AddUi( "find", "Find UI elements",
			"Finds elements by x:Name, type, label/text or automation id (all optional, combined with AND). Returns their ids, labels, values and actions.",
			static s => SelectorSchema( s )
				.Booleans(
					("interactive_only", "Only actionable elements", false),
					("include_hidden", "Include collapsed elements", false) )
				.Integer( "max", "Maximum matches", @default: 50 ),
			static ( a, _ ) => UiInspector.Find( QueryFrom( a, false ), a.Int( "max", 50 ) )
				.Select( static fe => UiInspector.Describe( fe, fe.XamlRoot?.Content ) )
				.ToList() );

		ui.AddUi( "element", "Inspect an element",
			"Full description of one element (by id from ui.snapshot/ui.find), its data context type and its parent chain.",
			static s => s.String( "id", "Element id", required: true ),
			static ( a, _ ) => UiInspector.DescribeWithAncestors( UiInspector.Resolve( a.RequiredString( "id" ) ) ) );

		ui.Add( "act", "Act on a UI element",
			"Performs a user action on an element given by 'id' (from ui.snapshot/ui.find) or by selector (first match): invoke (click a button/menu/list item), toggle (check box/switch; value true/false or omit to flip), set_text (text/password/search boxes), set_value (number box/slider), select (combo box/list: value = index, item text, or array for multi-select; tree view: node text), expand/collapse (expanders, combo drop-downs, tree items), focus, scroll_into_view. If the action opens a dialog, the call returns at once; see dialogs.list. Prefer vm.invoke when a view-model command exists for the same action.",
			static s => SelectorSchema( s.String( "id", "Element id" ) )
				.String( "action", "Action to perform", required: true, @enum: UiInspector.SupportedActions )
				.Any( "value", "Action value (text, number, boolean, index, item text or array)" )
				.Integer( "settle_ms", "Wait this long after acting before describing the element again", @default: 150, minimum: 0, maximum: 10_000 ),
			ActOnElementAsync, UiAct );

		ui.Add( "wait_for", "Wait for an element",
			"Waits until an element matching the selector appears (or disappears with gone=true), e.g. a page finishing loading or a dialog opening.",
			static s => SelectorSchema( s )
				.Boolean( "gone", "Wait for it to disappear instead", @default: false )
				.TimeoutMs( 10_000, "Maximum wait", 0, 300_000 ),
			static async ( a, _, token ) =>
			{
				UiQuery q = QueryFrom( a, false );
				bool gone = a.Bool( "gone", false );
				bool met = await UiThread.WaitUntilAsync(
					() => UiInspector.Find( q, 1 ).Count > 0 != gone,
					a.TimeSpanMs( "timeout_ms", 10_000 ), token, pollMs: 150 );
				JsonNode? element = gone || !met
					? null
					: await UiThread.RunAsync( () => (JsonNode)UiInspector.Describe( UiInspector.Find( q, 1 )[ 0 ] ), token );
				return new { met, element };
			} );

		ui.Add( "screenshot", "Screenshot",
			"Captures a window (default: the main window) or one element as a PNG. Returns base64 PNG data (when include_data is true) and/or saves it to 'save_path'.",
			static s => s.WindowId( "Window to capture (default main window)" )
				.Strings( ("element_id", "Capture only this element"), ("save_path", "Also write the PNG to this absolute path") )
				.Boolean( "include_data", "Return the PNG as base64", @default: true ),
			CaptureScreenshotAsync );

		ui.AddUi( "close_window", "Close a window",
			"Closes a secondary window (detached panel, preview window, message box). The main window cannot be closed this way.",
			static s => s.WindowId( "Window id from nav.current", required: true ),
			static ( a, _ ) =>
			{
				Window window = AutomationWindows.Find( a.RequiredInt( "window_id" ) )
					?? throw AutomationException.NotFound( "no such window" );
				if( ReferenceEquals( window, HackApp.Window ) )
					throw AutomationException.Invalid( "the main window cannot be closed through automation" );
				window.Close();
				return new { closed = true };
			}, UiChange );
	}

	private static async Task<object?> ActOnElementAsync( AutomationArgs a, AutomationContext ctx, CancellationToken token )
	{
		JsonElement value = a.OptionalJson( "value" );
		string action = a.RequiredString( "action" );
		AutomationPolicy policy = ctx.Registry.Policy;
		bool isAutoAccept = AutomationPolicy.IsAutoAcceptDialogs( a );
		EnforceUiActSelectorPolicy( policy, a, action, isAutoAccept );

		JsonObject result = await UiThread.RunAsync( () => {
			FrameworkElement fe = a.NonEmpty( "id" ) is { } id
				? UiInspector.Resolve( id )
				: UiInspector.Find( QueryFrom( a, false ) with { IncludeHidden = false }, 1 ).FirstOrDefault()
					?? throw AutomationException.NotFound( "no element matches the selector" );
			EnforceUiActElementPolicy( ctx, policy, fe, action, isAutoAccept );
			return UiInspector.PerformAsync( fe, action, value );
		}, token );

		if( a.Int( "settle_ms", 150 ) is int settle and > 0 )
			await Task.Delay( settle, token );
		ctx.Emit( "ui.acted", new { action, element = result[ "element" ]?[ "id" ]?.GetValue<string>() } );
		return result;
	}

	private static void EnforceUiActSelectorPolicy(
		AutomationPolicy policy, AutomationArgs a, string action, bool isAutoAccept )
	{
		string? selectorName = a.NonEmpty( "name" );
		string? selectorAutomationId = a.NonEmpty( "automation_id" );

		bool isDestructive = isAutoAccept
			|| AutomationPolicy.IsDestructiveTarget( selectorName )
			|| AutomationPolicy.IsDestructiveTarget( selectorAutomationId );
		string target = selectorName ?? selectorAutomationId ?? $"ui.act.{action}";

		policy.ThrowIfRefused(
			target,
			isReadOnly: false,
			isDestructive,
			"ui.act",
			$"ui.act.{action}",
			selectorName,
			selectorName is not null ? $"ui.act.{selectorName}" : null,
			selectorAutomationId,
			selectorAutomationId is not null ? $"ui.act.{selectorAutomationId}" : null,
			isAutoAccept ? "dialogs.auto_accept" : null );
	}

	private static void EnforceUiActElementPolicy(
		AutomationContext ctx, AutomationPolicy policy, FrameworkElement fe, string action, bool isAutoAccept )
	{
		string? feName = fe.Name is { Length: > 0 } n ? n : null;
		string? autoId = AutomationSafe.TryGet( () => AutomationProperties.GetAutomationId( fe ) ) is { Length: > 0 } aid
			? aid
			: null;
		string? label = UiInspector.LabelOf( fe );
		ICommand? command = fe switch {
			ButtonBase button => button.Command,
			MenuFlyoutItem menuItem => menuItem.Command,
			_ => null,
		};
		string? vmCommandTarget = ViewModelAutomation.FindCommandTarget( command );
		string? vmCommandShort = vmCommandTarget is not null ? ViewModelAutomation.TrimCommandSuffix( vmCommandTarget ) : null;
		if( vmCommandTarget is not null && vmCommandTarget.IndexOf( '.' ) is int dot and > 0 ) {
			CheckViewModelCommandPolicy( ctx, vmCommandTarget[ ..dot ], vmCommandTarget[ ( dot + 1 ).. ] );
		}
		bool isActionControl = fe is ButtonBase or MenuFlyoutItemBase;
		bool isDestructive = isAutoAccept
			|| AutomationPolicy.IsDestructiveTarget( feName )
			|| AutomationPolicy.IsDestructiveTarget( autoId )
			|| AutomationPolicy.IsDestructiveTarget( vmCommandTarget )
			|| ( isActionControl && AutomationPolicy.IsDestructiveTarget( label ) )
			|| IsDestructiveMessageBoxAffirmative( fe, label );
		string target = vmCommandTarget ?? feName ?? autoId ?? ( isActionControl ? label : null ) ?? $"ui.act.{action}";

		policy.ThrowIfRefused(
			target,
			isReadOnly: false,
			isDestructive,
			"ui.act",
			$"ui.act.{action}",
			feName,
			feName is not null ? $"ui.act.{feName}" : null,
			autoId,
			autoId is not null ? $"ui.act.{autoId}" : null,
			vmCommandShort,
			isAutoAccept ? "dialogs.auto_accept" : null );
	}

	private static bool IsDestructiveMessageBoxAffirmative( FrameworkElement fe, string? label )
	{
		if( fe is not ButtonBase || label is null || !s_affirmativeDialogLabels.Contains( label ) ) {
			return false;
		}
		MessageBox? box = ResolveMessageBox( fe );
		if( box is null ) {
			return false;
		}

		MessageBox.OpenDialog? openDialog = MessageBox.OpenDialogs
			.FirstOrDefault( d => ReferenceEquals( d.Page, box ) );
		if( openDialog is not null
			&& ( AutomationPolicy.IsDestructiveTarget( openDialog.Caption )
				|| AutomationPolicy.IsDestructiveTarget( openDialog.Message ) ) ) {
			return true;
		}

		string? title = AutomationWindows.All
			.FirstOrDefault( w => ReferenceEquals( UnwrapMessageBox( w.Window.Content ), box ) )
			.Window?.Title;
		if( AutomationPolicy.IsDestructiveTarget( title ) ) {
			return true;
		}

		return UiInspector.Walk( box )
			.OfType<TextBlock>()
			.Any( static tb => AutomationPolicy.IsDestructiveTarget( tb.Text ) );
	}

	private static MessageBox? ResolveMessageBox( FrameworkElement fe )
	{
		if( UnwrapMessageBox( fe.XamlRoot?.Content ) is { } fromRoot ) {
			return fromRoot;
		}
		DependencyObject? current = fe;
		while( current is not null ) {
			if( current is MessageBox box ) {
				return box;
			}
			current = AutomationSafe.TryGet( () => VisualTreeHelper.GetParent( current ) );
		}
		return null;
	}

	private static MessageBox? UnwrapMessageBox( object? content )
	{
		return content switch
		{
			MessageBox direct => direct,
			Frame { Content: MessageBox framed } => framed,
			_ => null,
		};
	}

	private static async Task<object?> CaptureScreenshotAsync( AutomationArgs a, AutomationContext ctx, CancellationToken token )
	{
		string? rawSavePath = a.String( "save_path" );
		string? savePath = rawSavePath is not null
			? AutomationPathGuard.EnforceScreenshotSavePolicy( ctx.Registry.Policy, rawSavePath )
			: null;

		(byte[] bgra, int w, int h) = await UiThread.RunAsync( () => {
			UIElement target = a.NonEmpty( "element_id" ) is { } eid
				? UiInspector.Resolve( eid )
				: ( a.Int( "window_id" ) is int wid ? AutomationWindows.Find( wid ) : HackApp.Window )?.Content
					?? throw AutomationException.NotFound( "no such window" );
			return UiInspector.CapturePixelsAsync( target );
		}, token );

		byte[] png = await Task.Run( () => PngEncoder.FromBgra( bgra, w, h ), token );
		if( savePath is not null ) {
			await AutomationPathGuard.WriteScreenshotFileAsync( savePath, png, ctx.Registry.Policy, token );
		}
		return new {
			mimeType = "image/png",
			width = w,
			height = h,
			bytes = png.Length,
			savedTo = savePath,
			base64 = a.Bool( "include_data", true ) ? Convert.ToBase64String( png ) : null,
		};
	}

	// ------------------------------------------------------------------ dialogs

	private static void RegisterDialogs( AutomationRegistry r )
	{
		CommandGroup dialogs = r.Group( "dialogs", UiRead );

		dialogs.Add( "list", "Open dialogs",
			"Message boxes currently waiting for an answer: id, caption, message, the buttons offered and the results they give. An operation that raised one is paused until it is answered with dialogs.respond.",
			static ( _, _ ) => MessageBox.OpenDialogs.Select( DescribeDialog ).ToList() );

		dialogs.AddUi( "respond", "Answer a dialog",
			"Answers an open message box as if its button were clicked. 'result' is the button: OK, Cancel, Yes, No, Retry, Abort, Ignore, TryAgain, Continue. Without 'id' the most recently opened dialog is answered.",
			static s => s.Integer( "id", "Dialog id from dialogs.list (default: newest)" )
				.String( "result", "Button to press", required: true, @enum: s_dialogResultValues ),
			static ( a, ctx ) =>
			{
				IReadOnlyList<MessageBox.OpenDialog> open = MessageBox.OpenDialogs;
				if( open.Count == 0 ) {
					throw AutomationException.NotFound( "no dialog is open" );
				}
				MessageBox.OpenDialog dialog = a.Int( "id" ) is int id
					? open.FirstOrDefault( d => d.Id == id ) ?? throw AutomationException.NotFound( $"no open dialog {id}" )
					: open[ ^1 ];
				DialogResult result = a.RequiredEnum<DialogResult>( "result" );
				IReadOnlyList<DialogResult> allowed = MessageBox.ResultsFor( dialog.Buttons );
				if( !allowed.Contains( result ) ) {
					throw AutomationException.Invalid(
						$"dialog {dialog.Id} offers {string.Join( ", ", allowed )}, not {result}" );
				}
				ctx.Registry.Policy.ThrowIfDialogResponseRefused( dialog.Caption, dialog.Message, result );
				dialog.Page.RespondForAutomation( result );
				return new { answered = dialog.Id, result = result.ToString() };
			}, UiAct );
	}

	internal static object DescribeDialog( MessageBox.OpenDialog d ) => new
	{
		id = d.Id,
		caption = d.Caption,
		message = d.Message,
		buttons = d.Buttons.ToString(),
		results = MessageBox.ResultsFor( d.Buttons ).Select( static x => x.ToString() ).ToList(),
		openedAt = d.OpenedAt,
	};

	// ------------------------------------------------------------------ view models & operations

	private static void RegisterViewModels( AutomationRegistry r )
	{
		CommandGroup vm = r.Group( "vm", UiRead );

		vm.AddUi( "list", "Live view models",
			"The view models behind the pages and panels that are open (plus the always-present StatusDialogViewModel and SearchOdooViewModel), with the commands each exposes. Commands are the same actions as the buttons and context menus. Open a page with nav.go to make its view model live.",
			static ( _, _ ) => ViewModelAutomation.Discover().Select( static m => new JsonObject
			{
				[ "key" ] = m.Key,
				[ "page" ] = m.Page,
				[ "windowId" ] = m.WindowId,
				[ "commands" ] = ViewModelAutomation.CommandNames( m ),
			} ).ToList() );

		vm.AddVm( "describe", "Describe a view model",
			"A view model's commands (with canExecute/isRunning and parameter type), properties (type, writable, current value or item count) and public methods.",
			static s => s.Boolean( "values", "Include current property values", @default: true ),
			static ( m, a ) => ViewModelAutomation.Describe( m, a.Bool( "values", true ) ),
			vmDesc: "View model key from vm.list, e.g. HackFileManagerViewModel (the 'ViewModel' suffix may be omitted)" );

		vm.AddVm( "get", "Read a view-model property",
			"Reads one property of a live view model. Collections (Entries, OHistories, OStatus …) are paged with offset/max_items.",
			static s => s.String( "property", "Property name", required: true )
				.Integer( "offset", "First item for collections", @default: 0, minimum: 0 )
				.Integer( "max_items", "Items for collections", @default: 100, minimum: 1, maximum: 5000 ),
			static ( m, a ) => ViewModelAutomation.ReadProperty(
				m, a.RequiredString( "property" ), a.Int( "max_items", 100 ), a.Int( "offset", 0 ) ) );

		vm.AddUi( "set", "Set a view-model property",
			"Sets a writable property of a live view model (e.g. a search text, a filter flag, ShowInactive, IsGroupingEnabled, SelectedEntries). Row-typed values can be given as an id, a name or {id}/{name}; they are looked up in the view model's lists.",
			static s => s.Vm( "View model key" )
				.String( "property", "Property name", required: true )
				.Any( "value", "New value", required: true ),
			static ( a, ctx ) => {
				string vmKey = a.RequiredString( "vm" );
				string propName = a.RequiredString( "property" );
				ctx.Registry.Policy.ThrowIfVmMemberRefused( "vm.set", vmKey, propName );
				ThrowIfOperationLocked( $"Set {vmKey}.{propName}" );
				LiveViewModel target = ViewModelAutomation.Get( vmKey );
				return ViewModelAutomation.SetProperty(
					target, propName, a.Required( "value" ), ctx.Registry.Policy, "vm.set" );
			}, UiChange );

		vm.Add( "invoke", "Run a view-model command",
			"Executes a command of a live view model — the same code path as the button or menu item — e.g. HackFileManagerViewModel.GetLatestSelectedCommand, ProfileManagerViewModel.LoginCommand, SearchOdooViewModel.SearchCommand. Waits for async commands unless wait=false. Returns the command outcome plus any status log lines and dialogs it produced.",
			static s => s.Vm()
				.String( "command", "Command name, with or without the 'Command' suffix", required: true )
				.Any( "parameter", "Command parameter, if it takes one" )
				.Boolean( "wait", "Wait for an async command to finish", @default: true )
				.UiDialogs(),
			static ( a, ctx, token ) => {
				string vmKey = a.RequiredString( "vm" );
				string command = a.RequiredString( "command" );
				return RunVmMemberInScopeAsync( a, ctx, token, "vm.invoke", vmKey, command,
					vm => {
						CheckViewModelCommandPolicy( ctx, vm.Instance.GetType().Name, command );
						return ViewModelAutomation.InvokeCommandAsync(
							vm, command, a.OptionalJson( "parameter" ), a.Bool( "wait", true ),
							ctx.Registry.Policy, a, "vm.invoke" );
					} );
			}, UiAct );

		vm.Add( "call", "Call a view-model method",
			"Calls a public method of a live view model (see vm.describe 'methods'), e.g. HackFileManagerViewModel.SortEntriesAsync(fieldName, descending). 'args' is an array (positional) or an object (by parameter name). Row-typed arguments can be ids or names.",
			static s => s.Vm()
				.String( "method", "Method name", required: true )
				.Any( "args", "Arguments: array or object" )
				.UiDialogs( withEnum: false ),
			static ( a, ctx, token ) => {
				string vmKey = a.RequiredString( "vm" );
				string method = a.RequiredString( "method" );
				return RunVmMemberInScopeAsync( a, ctx, token, "vm.call", vmKey, method,
					vm => ViewModelAutomation.CallMethodAsync(
						vm, method, a.OptionalJson( "args" ),
						ctx.Registry.Policy, a, "vm.call" ) );
			}, UiAct );
	}

	private static void RegisterOperations( AutomationRegistry r )
	{
		CommandGroup ops = r.Group( "operations", UiAct );

		ops.AddUi( "cancel", "Cancel the running operation",
			"Cancels the PDM operation in progress (download, commit, checkout …), like the status panel's Cancel button.",
			static s => s.Boolean( "silent", "Cancel without the confirmation notice", @default: true ),
			static ( a, _ ) =>
			{
				if( a.Bool( "silent", true ) )
					AppComposition.Reporter.CancelSilent();
				else
					AppComposition.Reporter.Cancel();
				return new { cancelRequested = true };
			} );

		ops.AddUi( "toggle_pause", "Pause / resume",
			"Pauses the running PDM operation, or resumes it if paused.",
			static ( _, _ ) =>
			{
				AppComposition.Reporter.TogglePause();
				return new { toggled = true };
			} );

		ops.AddUi( "status", "Operation progress",
			"Progress of the current/last PDM operation as the status panel shows it (counts, bytes, rates, pause state) and the latest log lines.",
			static s => s.Integer( "lines", "Recent log lines", @default: 30, minimum: 0, maximum: 1000 ),
			static ( a, ctx ) => new
			{
				state = ViewModelAutomation.ReadScalarValues( ViewModelAutomation.Get( "StatusDialogViewModel" ) ),
				log = ctx.Registry.Events
					.PayloadsSince( Math.Max( 0, ctx.Registry.Events.LastSequence - 5000 ), int.MaxValue, "status.log" )
					.TakeLast( a.Int( "lines", 30 ) )
					.ToList(),
				openDialogs = MessageBox.OpenDialogs.Select( DescribeDialog ).ToList(),
			}, UiRead );
	}

	private static readonly Dictionary<string, Dictionary<string, string[]>> ViewModelCommandPolicyMap = new( StringComparer.Ordinal )
	{
		[ nameof( Login.ProfileManagerViewModel ) ] = new( StringComparer.OrdinalIgnoreCase )
		{
			[ "Login" ] = [ "session.login" ],
			[ "Logout" ] = [ "session.logout" ],
			[ "LoadProfile" ] = [ "session.apply_profile" ],
			[ "SaveProfileWithoutPassword" ] = [ "settings.set" ],
			[ "CreateTemplate" ] = [ "settings.set" ],
			[ "CheckStatus" ] = [],
			[ "ClearStatus" ] = [],
			[ "CancelOperation" ] = [ "operations.cancel" ],
			[ "TestConnection" ] = [],
			[ "OpenSettings" ] = [],
		},
		[ nameof( Search.SearchOdooViewModel ) ] = new( StringComparer.OrdinalIgnoreCase )
		{
			[ "Search" ] = [ "search.entries" ],
			[ "Checkout" ] = [ "pdm.checkout" ],
			[ "UndoCheckout" ] = [ "pdm.undo_checkout" ],
			[ "CheckoutAndOpen" ] = [ "pdm.checkout", "files.open" ],
			[ "Open" ] = [ "files.open" ],
			[ "Locate" ] = [],
			[ "AddProperty" ] = [],
			[ "DeleteProperties" ] = [],
			[ "ResetProperties" ] = [],
			[ "Reset" ] = [],
		},
		[ nameof( Settings.OdooSettingsViewModel ) ] = new( StringComparer.OrdinalIgnoreCase )
		{
			[ "Submit" ] = [ "settings.set" ],
		},
		[ nameof( Settings.HackSettingsViewModel ) ] = new( StringComparer.OrdinalIgnoreCase )
		{
			[ "Submit" ] = [ "settings.set" ],
			[ "BrowsePwa" ] = [ "settings.set" ],
			[ "BrowseTemp" ] = [ "settings.set" ],
		},
		[ nameof( Settings.StatusSettingsViewModel ) ] = new( StringComparer.OrdinalIgnoreCase )
		{
			[ "Submit" ] = [ "settings.set" ],
			[ "ClearSavedDownload" ] = [ "pdm.clear_resumable_download" ],
			[ "ClearLogs" ] = [ "logs.clear" ],
		},
		[ nameof( Settings.OdooFileTypeManagerViewModel ) ] = new( StringComparer.OrdinalIgnoreCase )
		{
			[ "Refresh" ] = [],
		},
		[ nameof( Status.StatusDialogViewModel ) ] = new( StringComparer.OrdinalIgnoreCase )
		{
			[ "Cancel" ] = [ "operations.cancel" ],
			[ "TogglePause" ] = [ "operations.toggle_pause" ],
			[ "ResumeSavedDownload" ] = [ "pdm.resume_download" ],
			[ "ClearSavedDownload" ] = [ "pdm.clear_resumable_download" ],
			[ "OpenLogsFolder" ] = [ "files.open_folder" ],
		},
		[ nameof( Settings.AboutUpdatesViewModel ) ] = new( StringComparer.OrdinalIgnoreCase )
		{
			[ "CheckUpdates" ] = [],
			[ "ExportDiagnostics" ] = [ "settings.set" ],
			[ "OpenReleaseNotes" ] = [ "files.open" ],
			[ "OpenRepo" ] = [ "files.open" ],
			[ "OpenLogs" ] = [ "files.open_folder" ],
		},
		[ nameof( Themes.ThemeEditorViewModel ) ] = new( StringComparer.OrdinalIgnoreCase )
		{
			[ "Save" ] = [ "settings.set" ],
			[ "Revert" ] = [],
			[ "ResetSelected" ] = [],
			[ "ResetAll" ] = [],
		},
	};

	private static string NormalizeCommandName( string raw )
	{
		string trimmed = raw.Trim();
		if( trimmed.EndsWith( "Command", StringComparison.OrdinalIgnoreCase ) )
			trimmed = trimmed[ ..^"Command".Length ];
		if( trimmed.EndsWith( "Async", StringComparison.OrdinalIgnoreCase ) )
			trimmed = trimmed[ ..^"Async".Length ];
		return trimmed;
	}

	private static bool IsDestructiveVmCommand( string normalizedCommand )
		=> normalizedCommand.Equals( "Submit", StringComparison.OrdinalIgnoreCase )
			|| normalizedCommand.Equals( "Save", StringComparison.OrdinalIgnoreCase )
			|| normalizedCommand.Equals( "LoadProfile", StringComparison.OrdinalIgnoreCase )
			|| normalizedCommand.Equals( "SaveProfileWithoutPassword", StringComparison.OrdinalIgnoreCase )
			|| normalizedCommand.Equals( "CreateTemplate", StringComparison.OrdinalIgnoreCase )
			|| normalizedCommand.StartsWith( "Open", StringComparison.OrdinalIgnoreCase )
			|| normalizedCommand.StartsWith( "DownloadHistory", StringComparison.OrdinalIgnoreCase );

	private static void CheckSemanticPolicy( AutomationContext ctx, IReadOnlyList<string> canonicalCommands )
	{
		foreach( string canonical in canonicalCommands ) {
			AutomationCommandInfo info = ctx.Registry.TryGet( canonical, out IAutomationCommand cmd )
				? cmd.Info
				: new AutomationCommandInfo(
					canonical,
					canonical,
					"",
					canonical.Contains( '.' ) ? canonical[ ..canonical.IndexOf( '.' ) ] : "general",
					new JsonObject(),
					AutomationHints.Destructive );
			if( ctx.Registry.Policy.Refusal( info ) is { } refusal )
				throw new AutomationException( AutomationErrorCodes.Disabled, refusal );
		}
	}

	private static void CheckViewModelCommandPolicy( AutomationContext ctx, string vmTypeName, string command )
	{
		int hashIndex = vmTypeName.IndexOf( '#' );
		string baseVm = hashIndex > 0 ? vmTypeName[ ..hashIndex ] : vmTypeName;
		string fullVm = baseVm.EndsWith( "ViewModel", StringComparison.OrdinalIgnoreCase )
			? baseVm
			: $"{baseVm}ViewModel";
		string normalized = NormalizeCommandName( command );

		if( string.Equals( fullVm, nameof( FileManager.HackFileManagerViewModel ), StringComparison.OrdinalIgnoreCase ) ) {
			CheckFileManagerActionPolicy( ctx, normalized );
			return;
		}
		if( string.Equals( fullVm, nameof( Login.ProfileManagerViewModel ), StringComparison.OrdinalIgnoreCase )
			&& string.Equals( normalized, "SaveProfile", StringComparison.OrdinalIgnoreCase ) ) {
			throw new AutomationException(
				AutomationErrorCodes.Disabled,
				"ProfileManagerViewModel.SaveProfile exports plaintext passwords and is disabled via automation" );
		}
		if( string.Equals( fullVm, nameof( Settings.AboutUpdatesViewModel ), StringComparison.OrdinalIgnoreCase )
			&& string.Equals( normalized, "InstallUpdate", StringComparison.OrdinalIgnoreCase ) ) {
			throw new AutomationException(
				AutomationErrorCodes.Disabled,
				"AboutUpdatesViewModel.InstallUpdate launches an installer and is disabled via automation" );
		}
		if( IsDestructiveVmCommand( normalized ) ) {
			ctx.Registry.Policy.ThrowIfRefused(
				$"{fullVm}.{normalized}", isReadOnly: false, isDestructive: true, normalized );
		}
		if( ViewModelCommandPolicyMap.TryGetValue( fullVm, out Dictionary<string, string[]>? map )
			&& map.TryGetValue( normalized, out string[]? canonicalCommands ) ) {
			CheckSemanticPolicy( ctx, canonicalCommands );
		}
	}

	private static void ThrowIfOperationLocked( string actionName )
	{
		if( AppComposition.OperationLock.IsLocked ) {
			string active = AppComposition.OperationLock.ActiveOperation ?? "another operation";
			throw AutomationException.Busy( PdmOperationInProgressException.FormatBusy( active, actionName ) );
		}
	}

	private static Task<object?> RunVmMemberInScopeAsync(
		AutomationArgs a, AutomationContext ctx, CancellationToken token,
		string outerCommand, string vmKey, string member, Func<LiveViewModel, Task<object?>> execute )
	{
		ctx.Registry.Policy.ThrowIfVmMemberRefused(
			outerCommand, vmKey, member, AutomationPolicy.IsAutoAcceptDialogs( a ) );
		return RunInUiScopeAsync( a, ctx, token, () => execute( ViewModelAutomation.Get( vmKey ) ) );
	}

	private static Task<object?> InvokeVmCommandInScopeAsync(
		AutomationArgs a, AutomationContext ctx, CancellationToken token,
		string outerCommand, string vmKey, string command, JsonElement parameter = default, bool wait = true )
	{
		return RunVmMemberInScopeAsync( a, ctx, token, outerCommand, vmKey, command,
			vm => ViewModelAutomation.InvokeCommandAsync(
				vm, command, parameter, wait, ctx.Registry.Policy, a, outerCommand ) );
	}

	private static async Task<object?> RunInUiScopeAsync(
		AutomationArgs a, AutomationContext ctx, CancellationToken token, Func<Task<object?>> work )
	{
		if( AutomationPolicy.IsAutoAcceptDialogs( a ) ) {
			ctx.Registry.Policy.ThrowIfRefused( "dialogs.auto_accept", isReadOnly: false, isDestructive: true );
		}
		DialogCaptureRun capture = new( a, ctx.Registry.Events, maxLog: 300 );
		object? result = await UiThread.RunAsync( async () =>
		{
			using IDisposable _ = capture.Begin();
			return await work();
		}, token );
		return new
		{
			result,
			dialogs = capture.DialogSummaries(),
			openDialogs = MessageBox.OpenDialogs.Select( DescribeDialog ).ToList(),
			log = capture.StatusLog(),
		};
	}
}