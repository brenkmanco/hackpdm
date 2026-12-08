using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Automation;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.Dialogs;
using HackPDM.Shell;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace HackPDM.Automation;

/// <summary>Registers the commands that drive the desktop UI: navigation, panels, the visual tree, dialogs, view models and the file manager.</summary>
internal static partial class UiAutomationCommands
{
	private const AutomationHints UiRead = AutomationHints.ReadOnly | AutomationHints.RequiresUi;
	private const AutomationHints UiChange = AutomationHints.ChangesUi | AutomationHints.RequiresUi;
	private const AutomationHints UiAct = AutomationHints.RequiresUi;

	private static readonly string[] DialogModeValues = [ "auto_ok", "auto_accept", "auto_decline", "show" ];
	private static readonly string[] DialogResultValues = [ "OK", "Cancel", "Yes", "No", "Retry", "Abort", "Ignore", "TryAgain", "Continue" ];
	private static readonly string[] PanelActionValues = [ "show", "close", "toggle", "detach", "dock", "minimal", "full" ];
	private static readonly string[] UiActionValues =
		[ "invoke", "toggle", "set_text", "set_value", "select", "expand", "collapse", "focus", "scroll_into_view" ];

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

	private static void RegisterUi(
		AutomationRegistry r,
		string name,
		string title,
		string description,
		Action<SchemaBuilder>? schema,
		AutomationHints hints,
		Func<AutomationArgs, AutomationContext, object?> work )
		=> r.Register( name, title, description, schema, hints, ( a, ctx, token ) => UiThread.RunAsync( () => work( a, ctx ), token ) );

	private static void RegisterVm(
		AutomationRegistry r,
		string name,
		string title,
		string description,
		Action<SchemaBuilder> extraSchema,
		AutomationHints hints,
		Func<LiveViewModel, AutomationArgs, object?> work,
		string vmDesc = "View model key" )
		=> RegisterUi(
			r, name, title, description,
			s => extraSchema( s.String( "vm", vmDesc, required: true ) ),
			hints,
			( a, _ ) => work( ViewModelAutomation.Get( a.RequiredString( "vm" ) ), a ) );

	// ------------------------------------------------------------------ navigation & panels

	private static void RegisterNavigation( AutomationRegistry r )
	{
		RegisterUi( r, "nav.current", "Current page",
			"The page shown in the main window, the rail item selected, whether the status/search drawers are open, and all open windows.",
			null, UiRead, ( _, _ ) => CurrentNav() );

		r.Register( "nav.pages", "Available pages",
			"The pages of the navigation rail: HackFileManager (vault browser), DependencyGraph, ProfileManager (login/profiles), Configuration (Odoo + client settings), Settings (app settings/theme). File manager and graph require login.",
			null, UiRead, ( _, _ ) => Enum.GetValues<NavigatePageMenu>().Select( static p => new
			{
				page = p.ToString(),
				view = HomeView.PageTypeOf( p ).Name,
				requiresLogin = p is NavigatePageMenu.HackFileManager or NavigatePageMenu.DependencyGraph,
			} ).ToList() );

		r.Register( "nav.go", "Navigate to a page",
			"Shows a page of the main window (like clicking its rail item) and waits until it is displayed. Pages needing login show the 'not signed in' page instead when signed out.",
			s => s.String( "page", "Page to show", required: true, @enum: Enum.GetNames<NavigatePageMenu>() )
				.Integer( "timeout_ms", "How long to wait for the page", @default: 10_000, minimum: 0, maximum: 60_000 ),
			UiChange,
			async ( a, _, token ) =>
			{
				NavigatePageMenu page = a.Enum<NavigatePageMenu>( "page" ) ?? throw AutomationArgs.Missing( "page" );
				Type expected = HomeView.PageTypeOf( page );
				await UiThread.RunAsync( () => AppComposition.Navigation.NavigateTo( page ), token );
				bool shown = await UiThread.WaitUntilAsync(
					() => HackApp.HomePage?.ContentFrame.CurrentSourcePageType is { } t
						&& ( t == expected || t == typeof( NotLoggedInView ) ),
					TimeSpan.FromMilliseconds( a.Int( "timeout_ms", 10_000 ) ),
					token );
				return new { requested = page.ToString(), shown, state = await UiThread.RunAsync( CurrentNav, token ) };
			} );

		r.Register( "nav.back", "Go back",
			"Goes back to the previously shown page (the rail's back button).",
			null, UiChange,
			( _, _, token ) => UiThread.RunAsync<object?>( async () =>
			{
				HomeView home = HackApp.HomePage ?? throw UiInspector.UiUnavailable( "the home page is not loaded" );
				await home.GoBackAsync();
				return CurrentNav();
			}, token ) );

		foreach( var (panel, title, isStatus) in new[] { ("status", "Status Log", true), ("search", "Search Vault", false) } )
		{
			r.Register( $"panels.{panel}", $"{title} panel",
				$"Shows, hides or rearranges the {title} panel: show, close, toggle, detach (own window), dock (drawer in the main window), minimal (compact) or full.",
				s => s.String( "action", "What to do", required: true, @enum: PanelActionValues ),
				UiChange,
				async ( a, _, token ) =>
				{
					string action = a.RequiredString( "action" ).ToLowerInvariant();
					await UiThread.RunAsync( () => ExecutePanelActionAsync( isStatus, action, token ), token );
					await Task.Delay( 250, token );
					return await UiThread.RunAsync( CurrentNav, token );
				} );
		}
	}

	private static Task ExecutePanelActionAsync( bool isStatus, string action, CancellationToken token )
	{
		IDialogService d = AppComposition.Dialogs;
		if( action == "detach" )
			return isStatus ? d.DetachStatusWindowAsync( token ) : d.DetachSearchWindowAsync( token );
		Action act = ( isStatus, action ) switch
		{
			( true, "show" ) => d.ShowStatusWindow,
			( false, "show" ) => d.ShowSearchWindow,
			( true, "close" ) => d.CloseStatusWindow,
			( false, "close" ) => d.CloseSearchWindow,
			( true, "toggle" ) => d.ToggleStatusWindow,
			( false, "toggle" ) => d.ToggleSearchWindow,
			( true, "dock" ) => d.DockStatusWindow,
			( false, "dock" ) => d.DockSearchWindow,
			( true, "minimal" ) => () => d.SetStatusMinimalMode( true ),
			( false, "minimal" ) => () => d.SetSearchMinimalMode( true ),
			( true, "full" ) => d.ShowFullStatusWindow,
			( false, "full" ) => d.ShowFullSearchWindow,
			_ => throw AutomationArgs.Invalid( "action", "show, close, toggle, detach, dock, minimal or full" ),
		};
		act();
		return Task.CompletedTask;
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
		=> s.String( "name", "x:Name of the element (exact, case-insensitive)" )
			.String( "type", "Control type, e.g. Button, TextBox, ComboBox, CheckBox, ListView, TreeViewItem (base types match too)" )
			.String( "text", "Substring of the label (automation name, content, header, tooltip) or current text" )
			.String( "automation_id", "AutomationProperties.AutomationId" )
			.Integer( "window_id", "Only this window (see nav.current)" )
			.String( "root_id", "Only below this element id" );

	private static void RegisterUiTree( AutomationRegistry r )
	{
		RegisterUi( r, "ui.snapshot", "Snapshot the UI",
			"Describes what is on screen. Default: a flat list per window of interactive elements (buttons, text boxes, combo boxes, lists, toggles, tree items) plus visible text, each with an 'id' to pass to ui.act, its type, x:Name, label, value, available actions, enabled state, bounds and a landmark 'path'. Use mode='tree' for the nested structure, interactive_only=false for every element, root_id/window_id to narrow it down. Ids stay valid while the element lives.",
			s => s.String( "mode", "flat or tree", @default: "flat", @enum: [ "flat", "tree" ] )
				.Integer( "window_id", "Only this window" )
				.String( "root_id", "Start at this element id" )
				.Boolean( "interactive_only", "Only actionable elements, visible text and named landmarks", @default: true )
				.Boolean( "include_text", "Include TextBlocks", @default: true )
				.Boolean( "include_hidden", "Include collapsed elements", @default: false )
				.Integer( "max_depth", "Maximum depth", @default: 64 )
				.Integer( "max_nodes", "Maximum elements", @default: 1500, minimum: 1, maximum: 20_000 ),
			UiRead,
			( a, _ ) => UiInspector.Snapshot( QueryFrom( a, true ), a.String( "mode" ) == "tree" ) );

		RegisterUi( r, "ui.find", "Find UI elements",
			"Finds elements by x:Name, type, label/text or automation id (all optional, combined with AND). Returns their ids, labels, values and actions.",
			s => SelectorSchema( s )
				.Boolean( "interactive_only", "Only actionable elements", @default: false )
				.Boolean( "include_hidden", "Include collapsed elements", @default: false )
				.Integer( "max", "Maximum matches", @default: 50 ),
			UiRead,
			( a, _ ) => UiInspector.Find( QueryFrom( a, false ), a.Int( "max", 50 ) )
				.Select( static fe => UiInspector.Describe( fe, fe.XamlRoot?.Content ) )
				.ToList() );

		RegisterUi( r, "ui.element", "Inspect an element",
			"Full description of one element (by id from ui.snapshot/ui.find), its data context type and its parent chain.",
			s => s.String( "id", "Element id", required: true ),
			UiRead,
			( a, _ ) => DescribeElementWithAncestors( UiInspector.Resolve( a.RequiredString( "id" ) ) ) );

		r.Register( "ui.act", "Act on a UI element",
			"Performs a user action on an element given by 'id' (from ui.snapshot/ui.find) or by selector (first match): invoke (click a button/menu/list item), toggle (check box/switch; value true/false or omit to flip), set_text (text/password/search boxes), set_value (number box/slider), select (combo box/list: value = index, item text, or array for multi-select; tree view: node text), expand/collapse (expanders, combo drop-downs, tree items), focus, scroll_into_view. If the action opens a dialog, the call returns at once; see dialogs.list. Prefer vm.invoke when a view-model command exists for the same action.",
			s => SelectorSchema( s.String( "id", "Element id" ) )
				.String( "action", "Action to perform", required: true, @enum: UiActionValues )
				.Any( "value", "Action value (text, number, boolean, index, item text or array)" )
				.Integer( "settle_ms", "Wait this long after acting before describing the element again", @default: 150, minimum: 0, maximum: 10_000 ),
			UiAct,
			async ( a, ctx, token ) =>
			{
				JsonElement value = OptionalJson( a, "value" );
				string action = a.RequiredString( "action" );
				JsonObject result = await UiThread.RunAsync( () =>
				{
					FrameworkElement fe = a.String( "id" ) is { Length: > 0 } id
						? UiInspector.Resolve( id )
						: UiInspector.Find( QueryFrom( a, false ) with { IncludeHidden = false }, 1 ).FirstOrDefault()
							?? throw UiInspector.NotFound( "no element matches the selector" );
					return UiInspector.PerformAsync( fe, action, value );
				}, token );
				if( a.Int( "settle_ms", 150 ) is int settle and > 0 )
					await Task.Delay( settle, token );
				ctx.Emit( "ui.acted", new { action, element = result[ "element" ]?[ "id" ]?.GetValue<string>() } );
				return result;
			} );

		r.Register( "ui.wait_for", "Wait for an element",
			"Waits until an element matching the selector appears (or disappears with gone=true), e.g. a page finishing loading or a dialog opening.",
			s => SelectorSchema( s )
				.Boolean( "gone", "Wait for it to disappear instead", @default: false )
				.Integer( "timeout_ms", "Maximum wait", @default: 10_000, minimum: 0, maximum: 300_000 ),
			UiRead,
			async ( a, _, token ) =>
			{
				UiQuery q = QueryFrom( a, false );
				bool gone = a.Bool( "gone", false );
				bool met = await UiThread.WaitUntilAsync(
					() => UiInspector.Find( q, 1 ).Count > 0 != gone,
					TimeSpan.FromMilliseconds( a.Int( "timeout_ms", 10_000 ) ),
					token,
					pollMs: 150 );
				JsonNode? element = gone || !met
					? null
					: await UiThread.RunAsync( () => (JsonNode)UiInspector.Describe( UiInspector.Find( q, 1 )[ 0 ] ), token );
				return new { met, element };
			} );

		r.Register( "ui.screenshot", "Screenshot",
			"Captures a window (default: the main window) or one element as a PNG. Returns base64 PNG data (when include_data is true) and/or saves it to 'save_path'.",
			s => s.Integer( "window_id", "Window to capture (default main window)" )
				.String( "element_id", "Capture only this element" )
				.String( "save_path", "Also write the PNG to this absolute path" )
				.Boolean( "include_data", "Return the PNG as base64", @default: true ),
			UiRead,
			CaptureScreenshotAsync );

		RegisterUi( r, "ui.close_window", "Close a window",
			"Closes a secondary window (detached panel, preview window, message box). The main window cannot be closed this way.",
			s => s.Integer( "window_id", "Window id from nav.current", required: true ),
			UiChange,
			( a, _ ) =>
			{
				Window window = AutomationWindows.Find( a.RequiredInt( "window_id" ) )
					?? throw UiInspector.NotFound( "no such window" );
				if( ReferenceEquals( window, HackApp.Window ) )
					throw UiInspector.InvalidArg( "the main window cannot be closed through automation" );
				window.Close();
				return new { closed = true };
			} );
	}

	private static JsonObject DescribeElementWithAncestors( FrameworkElement fe )
	{
		JsonObject json = UiInspector.Describe( fe, fe.XamlRoot?.Content );
		json[ "dataContext" ] = fe.DataContext?.GetType().Name;
		json[ "dataItem" ] = fe.DataContext is RowData row ? AutomationJson.ToNode( row, AutomationJson.SnapshotLimits.Shallow ) : null;
		JsonArray ancestors = [];
		for( DependencyObject? p = VisualTreeHelper.GetParent( fe ); p is not null && ancestors.Count < 40; p = VisualTreeHelper.GetParent( p ) )
		{
			if( p is FrameworkElement pf )
				ancestors.Add( pf.Name is { Length: > 0 } n ? $"{pf.GetType().Name}#{n}" : pf.GetType().Name );
		}
		json[ "ancestors" ] = ancestors;
		return json;
	}

	private static async Task<object?> CaptureScreenshotAsync( AutomationArgs a, AutomationContext _, CancellationToken token )
	{
		(byte[] bgra, int w, int h) = await UiThread.RunAsync( () =>
		{
			UIElement target = a.String( "element_id" ) is { Length: > 0 } eid
				? UiInspector.Resolve( eid )
				: ( a.Int( "window_id" ) is int wid ? AutomationWindows.Find( wid ) : HackApp.Window )?.Content
					?? throw UiInspector.NotFound( "no such window" );
			return UiInspector.CapturePixelsAsync( target );
		}, token );

		byte[] png = await Task.Run( () => PngEncoder.FromBgra( bgra, w, h ), token );
		string? saved = null;
		if( a.String( "save_path" ) is { Length: > 0 } path )
		{
			Directory.CreateDirectory( Path.GetDirectoryName( Path.GetFullPath( path ) )! );
			await File.WriteAllBytesAsync( path, png, token );
			saved = Path.GetFullPath( path );
		}
		return new
		{
			mimeType = "image/png",
			width = w,
			height = h,
			bytes = png.Length,
			savedTo = saved,
			base64 = a.Bool( "include_data", true ) ? Convert.ToBase64String( png ) : null,
		};
	}

	// ------------------------------------------------------------------ dialogs

	private static void RegisterDialogs( AutomationRegistry r )
	{
		r.Register( "dialogs.list", "Open dialogs",
			"Message boxes currently waiting for an answer: id, caption, message, the buttons offered and the results they give. An operation that raised one is paused until it is answered with dialogs.respond.",
			null, UiRead, ( _, _ ) => MessageBox.OpenDialogs.Select( DescribeDialog ).ToList() );

		RegisterUi( r, "dialogs.respond", "Answer a dialog",
			"Answers an open message box as if its button were clicked. 'result' is the button: OK, Cancel, Yes, No, Retry, Abort, Ignore, TryAgain, Continue. Without 'id' the most recently opened dialog is answered.",
			s => s.Integer( "id", "Dialog id from dialogs.list (default: newest)" )
				.String( "result", "Button to press", required: true, @enum: DialogResultValues ),
			UiAct,
			( a, _ ) =>
			{
				IReadOnlyList<MessageBox.OpenDialog> open = MessageBox.OpenDialogs;
				if( open.Count == 0 )
					throw UiInspector.NotFound( "no dialog is open" );
				MessageBox.OpenDialog dialog = a.Int( "id" ) is int id
					? open.FirstOrDefault( d => d.Id == id ) ?? throw UiInspector.NotFound( $"no open dialog {id}" )
					: open[ ^1 ];
				DialogResult result = a.Enum<DialogResult>( "result" ) ?? throw AutomationArgs.Missing( "result" );
				IReadOnlyList<DialogResult> allowed = MessageBox.ResultsFor( dialog.Buttons );
				if( !allowed.Contains( result ) )
					throw UiInspector.InvalidArg( $"dialog {dialog.Id} offers {string.Join( ", ", allowed )}, not {result}" );
				dialog.Page.RespondForAutomation( result );
				return new { answered = dialog.Id, result = result.ToString() };
			} );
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
		RegisterUi( r, "vm.list", "Live view models",
			"The view models behind the pages and panels that are open (plus the always-present StatusDialogViewModel and SearchOdooViewModel), with the commands each exposes. Commands are the same actions as the buttons and context menus. Open a page with nav.go to make its view model live.",
			null, UiRead,
			( _, _ ) => ViewModelAutomation.Discover().Select( static vm =>
			{
				JsonObject d = ViewModelAutomation.Describe( vm, includeValues: false );
				return new JsonObject
				{
					[ "key" ] = vm.Key,
					[ "page" ] = vm.Page,
					[ "windowId" ] = vm.WindowId,
					[ "commands" ] = new JsonArray( [ .. d[ "commands" ]!.AsArray().Select( static c => (JsonNode)c![ "name" ]!.GetValue<string>() ) ] ),
				};
			} ).ToList() );

		RegisterVm( r, "vm.describe", "Describe a view model",
			"A view model's commands (with canExecute/isRunning and parameter type), properties (type, writable, current value or item count) and public methods.",
			s => s.Boolean( "values", "Include current property values", @default: true ),
			UiRead,
			( vm, a ) => ViewModelAutomation.Describe( vm, a.Bool( "values", true ) ),
			"View model key from vm.list, e.g. HackFileManagerViewModel (the 'ViewModel' suffix may be omitted)" );

		RegisterVm( r, "vm.get", "Read a view-model property",
			"Reads one property of a live view model. Collections (Entries, OHistories, OStatus …) are paged with offset/max_items.",
			s => s.String( "property", "Property name", required: true )
				.Integer( "offset", "First item for collections", @default: 0, minimum: 0 )
				.Integer( "max_items", "Items for collections", @default: 100, minimum: 1, maximum: 5000 ),
			UiRead,
			( vm, a ) => ViewModelAutomation.ReadProperty( vm, a.RequiredString( "property" ), a.Int( "max_items", 100 ), a.Int( "offset", 0 ) ) );

		RegisterVm( r, "vm.set", "Set a view-model property",
			"Sets a writable property of a live view model (e.g. a search text, a filter flag, ShowInactive, IsGroupingEnabled, SelectedEntries). Row-typed values can be given as an id, a name or {id}/{name}; they are looked up in the view model's lists.",
			s => s.String( "property", "Property name", required: true )
				.Any( "value", "New value", required: true ),
			UiChange,
			( vm, a ) => ViewModelAutomation.SetProperty( vm, a.RequiredString( "property" ), a.Required( "value" ) ) );

		r.Register( "vm.invoke", "Run a view-model command",
			"Executes a command of a live view model — the same code path as the button or menu item — e.g. HackFileManagerViewModel.GetLatestSelectedCommand, ProfileManagerViewModel.LoginCommand, SearchOdooViewModel.SearchCommand. Waits for async commands unless wait=false. Returns the command outcome plus any status log lines and dialogs it produced.",
			s => s.String( "vm", "View model key", required: true )
				.String( "command", "Command name, with or without the 'Command' suffix", required: true )
				.Any( "parameter", "Command parameter, if it takes one" )
				.Boolean( "wait", "Wait for an async command to finish", @default: true )
				.String( "dialogs", DialogsArgDescription, @default: "auto_ok", @enum: DialogModeValues ),
			UiAct,
			( a, ctx, token ) => InvokeVmCommandInScopeAsync(
				a, ctx, token, a.RequiredString( "vm" ), a.RequiredString( "command" ),
				OptionalJson( a, "parameter" ), a.Bool( "wait", true ) ) );

		r.Register( "vm.call", "Call a view-model method",
			"Calls a public method of a live view model (see vm.describe 'methods'), e.g. HackFileManagerViewModel.SortEntriesAsync(fieldName, descending). 'args' is an array (positional) or an object (by parameter name). Row-typed arguments can be ids or names.",
			s => s.String( "vm", "View model key", required: true )
				.String( "method", "Method name", required: true )
				.Any( "args", "Arguments: array or object" )
				.String( "dialogs", DialogsArgDescription, @default: "auto_ok" ),
			UiAct,
			( a, ctx, token ) => RunInUiScopeAsync( a, ctx, token, () => ViewModelAutomation.CallMethodAsync(
				ViewModelAutomation.Get( a.RequiredString( "vm" ) ), a.RequiredString( "method" ), OptionalJson( a, "args" ) ) ) );
	}

	private static void RegisterOperations( AutomationRegistry r )
	{
		RegisterUi( r, "operations.cancel", "Cancel the running operation",
			"Cancels the PDM operation in progress (download, commit, checkout …), like the status panel's Cancel button.",
			s => s.Boolean( "silent", "Cancel without the confirmation notice", @default: true ),
			UiAct,
			( a, _ ) =>
			{
				if( a.Bool( "silent", true ) )
					AppComposition.Reporter.CancelSilent();
				else
					AppComposition.Reporter.Cancel();
				return new { cancelRequested = true };
			} );

		RegisterUi( r, "operations.toggle_pause", "Pause / resume",
			"Pauses the running PDM operation, or resumes it if paused.",
			null, UiAct,
			( _, _ ) =>
			{
				AppComposition.Reporter.TogglePause();
				return new { toggled = true };
			} );

		RegisterUi( r, "operations.status", "Operation progress",
			"Progress of the current/last PDM operation as the status panel shows it (counts, bytes, rates, pause state) and the latest log lines.",
			s => s.Integer( "lines", "Recent log lines", @default: 30, minimum: 0, maximum: 1000 ),
			UiRead,
			( a, ctx ) =>
			{
				JsonObject vm = ViewModelAutomation.Describe( ViewModelAutomation.Get( "StatusDialogViewModel" ), includeValues: true );
				JsonObject props = [];
				foreach( JsonNode? p in vm[ "properties" ]!.AsArray() )
				{
					if( p?[ "value" ] is { } v && p[ "name" ]?.GetValue<string>() is { } n )
						props[ n ] = v.DeepClone();
				}
				return new
				{
					state = props,
					log = ctx.Registry.Events.Since( Math.Max( 0, ctx.Registry.Events.LastSequence - 5000 ), int.MaxValue, "status.log" )
						.TakeLast( a.Int( "lines", 30 ) )
						.Select( static e => e.Payload )
						.ToList(),
					openDialogs = MessageBox.OpenDialogs.Select( DescribeDialog ).ToList(),
				};
			} );
	}

	private static Task<object?> InvokeVmCommandInScopeAsync(
		AutomationArgs a,
		AutomationContext ctx,
		CancellationToken token,
		string vmKey,
		string command,
		JsonElement parameter = default,
		bool wait = true )
		=> RunInUiScopeAsync( a, ctx, token, () =>
			ViewModelAutomation.InvokeCommandAsync( ViewModelAutomation.Get( vmKey ), command, parameter, wait ) );

	private static JsonElement OptionalJson( AutomationArgs a, string name )
		=> a.TryGet( name, out JsonElement value ) ? value : default;

	private static async Task<object?> RunInUiScopeAsync(
		AutomationArgs a,
		AutomationContext ctx,
		CancellationToken token,
		Func<Task<object?>> work )
	{
		AutomationDialogMode mode = AutomationDialogScope.TryParseMode( a.String( "dialogs" ), out AutomationDialogMode parsed )
			? parsed
			: AutomationDialogMode.AutoOk;
		List<CapturedDialog> dialogs = [];
		long startSeq = ctx.Registry.Events.LastSequence;
		object? result = await UiThread.RunAsync( async () =>
		{
			using IDisposable _ = AutomationDialogScope.Begin( mode, dialogs );
			return await work();
		}, token );
		return new
		{
			result,
			dialogs = dialogs
				.Select( static d => new
				{
					d.Caption,
					d.Message,
					buttons = d.Buttons.ToString(),
					autoAnswer = d.AutoAnswer?.ToString(),
				} )
				.ToList(),
			openDialogs = MessageBox.OpenDialogs.Select( DescribeDialog ).ToList(),
			log = ctx.Registry.Events.Since( startSeq, 300, "status.log" ).Select( static e => e.Payload ).ToList(),
		};
	}
}
