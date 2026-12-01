using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;

using HackPDM.Common;
using HackPDM.Core.Automation;
using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.FileManager;
using HackPDM.Login;
using HackPDM.Shell;

using Microsoft.UI.Xaml;

namespace HackPDM.Automation;

/// <summary>Registers the commands that drive the desktop UI: navigation, panels, the visual tree, dialogs, view models and the file manager.</summary>
internal static class UiAutomationCommands
{
	private const AutomationHints UiRead = AutomationHints.ReadOnly | AutomationHints.RequiresUi;
	private const AutomationHints UiChange = AutomationHints.ChangesUi | AutomationHints.RequiresUi;
	private const AutomationHints UiAct = AutomationHints.RequiresUi;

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

	// ------------------------------------------------------------------ navigation & panels

	private static void RegisterNavigation( AutomationRegistry r )
	{
		r.Register(
			"nav.current",
			"Current page",
			"The page shown in the main window, the rail item selected, whether the status/search drawers are open, and all open windows.",
			null,
			UiRead,
			( _, _, token ) => UiThread.RunAsync<object?>( CurrentNav, token ) );

		r.Register(
			"nav.pages",
			"Available pages",
			"The pages of the navigation rail: HackFileManager (vault browser), DependencyGraph, ProfileManager (login/profiles), Configuration (Odoo + client settings), Settings (app settings/theme). "
				+ "File manager and graph require login.",
			null,
			UiRead,
			( _, _ ) => Enum.GetValues<NavigatePageMenu>().Select( p => new
			{
				page = p.ToString(),
				view = HomeView.PageTypeOf( p ).Name,
				requiresLogin = p is NavigatePageMenu.HackFileManager or NavigatePageMenu.DependencyGraph,
			} ).ToList() );

		r.Register(
			"nav.go",
			"Navigate to a page",
			"Shows a page of the main window (like clicking its rail item) and waits until it is displayed. Pages needing login show the 'not signed in' page instead when signed out.",
			s => s.String( "page", "Page to show", required: true, @enum: Enum.GetNames<NavigatePageMenu>() )
				.Integer( "timeout_ms", "How long to wait for the page", @default: 10_000, minimum: 0, maximum: 60_000 ),
			UiChange,
			async ( a, ctx, token ) =>
			{
				NavigatePageMenu page = a.Enum<NavigatePageMenu>( "page" ) ?? throw AutomationArgs.Missing( "page" );
				Type expected = HomeView.PageTypeOf( page );
				await UiThread.RunAsync( () => AppComposition.Navigation.NavigateTo( page ), token );
				bool shown = await UiThread.WaitUntilAsync(
					() => HackApp.HomePage?.ContentFrame.CurrentSourcePageType is { } t && ( t == expected || t == typeof( NotLoggedInView ) ),
					TimeSpan.FromMilliseconds( a.Int( "timeout_ms", 10_000 ) ),
					token );
				object state = await UiThread.RunAsync( CurrentNav, token );
				return new { requested = page.ToString(), shown, state };
			} );

		r.Register(
			"nav.back",
			"Go back",
			"Goes back to the previously shown page (the rail's back button).",
			null,
			UiChange,
			( _, _, token ) => UiThread.RunAsync<object?>( () =>
			{
				HomeView home = HackApp.HomePage ?? throw new AutomationException( AutomationErrorCodes.UiUnavailable, "the home page is not loaded" );
				home.GoBack();
				return CurrentNav();
			}, token ) );

		foreach( (string panel, string title) in (ValueTuple<string, string>[])[ ( "status", "Status Log" ), ( "search", "Search Vault" ) ] )
		{
			r.Register(
				$"panels.{panel}",
				$"{title} panel",
				$"Shows, hides or rearranges the {title} panel: show, close, toggle, detach (own window), dock (drawer in the main window), minimal (compact) or full.",
				s => s.String( "action", "What to do", required: true, @enum: [ "show", "close", "toggle", "detach", "dock", "minimal", "full" ] ),
				UiChange,
				async ( a, _, token ) =>
				{
					IDialogService d = AppComposition.Dialogs;
					string action = a.RequiredString( "action" ).ToLowerInvariant();
					Action run = ( panel, action ) switch
					{
						( "status", "show" ) => d.ShowStatusWindow,
						( "status", "close" ) => d.CloseStatusWindow,
						( "status", "toggle" ) => d.ToggleStatusWindow,
						( "status", "detach" ) => d.DetachStatusWindow,
						( "status", "dock" ) => d.DockStatusWindow,
						( "status", "minimal" ) => () => d.SetStatusMinimalMode( true ),
						( "status", "full" ) => d.ShowFullStatusWindow,
						( "search", "show" ) => d.ShowSearchWindow,
						( "search", "close" ) => d.CloseSearchWindow,
						( "search", "toggle" ) => d.ToggleSearchWindow,
						( "search", "detach" ) => d.DetachSearchWindow,
						( "search", "dock" ) => d.DockSearchWindow,
						( "search", "minimal" ) => () => d.SetSearchMinimalMode( true ),
						( "search", "full" ) => d.ShowFullSearchWindow,
						_ => throw AutomationArgs.Invalid( "action", "show, close, toggle, detach, dock, minimal or full" ),
					};
					await UiThread.RunAsync( run, token );
					await Task.Delay( 250, token );
					return await UiThread.RunAsync( CurrentNav, token );
				} );
		}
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
			windows = AutomationWindows.All.Select( w => UiInspector.DescribeWindow( w.Id, w.Window ) ).ToList(),
		};
	}

	// ------------------------------------------------------------------ visual tree

	private static UiQuery QueryFrom( AutomationArgs a, bool interactiveDefault )
		=> new(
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

	private static void SelectorSchema( SchemaBuilder s )
		=> s.String( "name", "x:Name of the element (exact, case-insensitive)" )
			.String( "type", "Control type, e.g. Button, TextBox, ComboBox, CheckBox, ListView, TreeViewItem (base types match too)" )
			.String( "text", "Substring of the label (automation name, content, header, tooltip) or current text" )
			.String( "automation_id", "AutomationProperties.AutomationId" )
			.Integer( "window_id", "Only this window (see nav.current)" )
			.String( "root_id", "Only below this element id" );

	private static void RegisterUiTree( AutomationRegistry r )
	{
		r.Register(
			"ui.snapshot",
			"Snapshot the UI",
			"Describes what is on screen. Default: a flat list per window of interactive elements (buttons, text boxes, combo boxes, lists, toggles, tree items) plus visible text, "
				+ "each with an 'id' to pass to ui.act, its type, x:Name, label, value, available actions, enabled state, bounds and a landmark 'path'. "
				+ "Use mode='tree' for the nested structure, interactive_only=false for every element, root_id/window_id to narrow it down. Ids stay valid while the element lives.",
			s =>
			{
				s.String( "mode", "flat or tree", @default: "flat", @enum: [ "flat", "tree" ] )
					.Integer( "window_id", "Only this window" )
					.String( "root_id", "Start at this element id" )
					.Boolean( "interactive_only", "Only actionable elements, visible text and named landmarks", @default: true )
					.Boolean( "include_text", "Include TextBlocks", @default: true )
					.Boolean( "include_hidden", "Include collapsed elements", @default: false )
					.Integer( "max_depth", "Maximum depth", @default: 64 )
					.Integer( "max_nodes", "Maximum elements", @default: 1500, minimum: 1, maximum: 20_000 );
			},
			UiRead,
			( a, _, token ) => UiThread.RunAsync( () => UiInspector.Snapshot( QueryFrom( a, true ), a.String( "mode" ) == "tree" ), token ) );

		r.Register(
			"ui.find",
			"Find UI elements",
			"Finds elements by x:Name, type, label/text or automation id (all optional, combined with AND). Returns their ids, labels, values and actions.",
			s => { SelectorSchema( s ); s.Boolean( "interactive_only", "Only actionable elements", @default: false ).Boolean( "include_hidden", "Include collapsed elements", @default: false ).Integer( "max", "Maximum matches", @default: 50 ); },
			UiRead,
			( a, _, token ) => UiThread.RunAsync( () =>
			{
				List<FrameworkElement> found = UiInspector.Find( QueryFrom( a, false ), a.Int( "max", 50 ) );
				return found.Select( fe => UiInspector.Describe( fe, fe.XamlRoot?.Content ) ).ToList();
			}, token ) );

		r.Register(
			"ui.element",
			"Inspect an element",
			"Full description of one element (by id from ui.snapshot/ui.find), its data context type and its parent chain.",
			s => s.String( "id", "Element id", required: true ),
			UiRead,
			( a, _, token ) => UiThread.RunAsync( () =>
			{
				FrameworkElement fe = UiInspector.Resolve( a.RequiredString( "id" ) );
				JsonObject json = UiInspector.Describe( fe, fe.XamlRoot?.Content );
				json[ "dataContext" ] = fe.DataContext?.GetType().Name;
				json[ "dataItem" ] = fe.DataContext is RowData row ? AutomationJson.ToNode( row, AutomationJson.SnapshotLimits.Shallow ) : null;
				List<string> parents = [];
				for( DependencyObject? p = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent( fe ); p is not null && parents.Count < 40; p = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent( p ) )
				{
					if( p is FrameworkElement pf )
						parents.Add( pf.Name is { Length: > 0 } n ? $"{pf.GetType().Name}#{n}" : pf.GetType().Name );
				}
				json[ "ancestors" ] = new JsonArray( [ .. parents.Select( p => (JsonNode)p ) ] );
				return json;
			}, token ) );

		r.Register(
			"ui.act",
			"Act on a UI element",
			"Performs a user action on an element given by 'id' (from ui.snapshot/ui.find) or by selector (first match): "
				+ "invoke (click a button/menu/list item), toggle (check box/switch; value true/false or omit to flip), set_text (text/password/search boxes), "
				+ "set_value (number box/slider), select (combo box/list: value = index, item text, or array for multi-select; tree view: node text), "
				+ "expand/collapse (expanders, combo drop-downs, tree items), focus, scroll_into_view. "
				+ "If the action opens a dialog, the call returns at once; see dialogs.list. Prefer vm.invoke when a view-model command exists for the same action.",
			s =>
			{
				s.String( "id", "Element id" );
				SelectorSchema( s );
				s.String( "action", "Action to perform", required: true, @enum: [ "invoke", "toggle", "set_text", "set_value", "select", "expand", "collapse", "focus", "scroll_into_view" ] )
					.Any( "value", "Action value (text, number, boolean, index, item text or array)" )
					.Integer( "settle_ms", "Wait this long after acting before describing the element again", @default: 150, minimum: 0, maximum: 10_000 );
			},
			UiAct,
			async ( a, ctx, token ) =>
			{
				JsonElement value = a.TryGet( "value", out JsonElement v ) ? v : default;
				JsonObject result = await UiThread.RunAsync( async () =>
				{
					FrameworkElement fe = a.String( "id" ) is { Length: > 0 } id
						? UiInspector.Resolve( id )
						: UiInspector.Find( QueryFrom( a, false ) with { IncludeHidden = false }, 1 ).FirstOrDefault()
							?? throw new AutomationException( AutomationErrorCodes.NotFound, "no element matches the selector" );
					return await UiInspector.PerformAsync( fe, a.RequiredString( "action" ), value );
				}, token );
				int settle = a.Int( "settle_ms", 150 );
				if( settle > 0 )
					await Task.Delay( settle, token );
				ctx.Emit( "ui.acted", new { action = a.RequiredString( "action" ), element = result[ "element" ]?[ "id" ]?.GetValue<string>() } );
				return result;
			} );

		r.Register(
			"ui.wait_for",
			"Wait for an element",
			"Waits until an element matching the selector appears (or disappears with gone=true), e.g. a page finishing loading or a dialog opening.",
			s => { SelectorSchema( s ); s.Boolean( "gone", "Wait for it to disappear instead", @default: false ).Integer( "timeout_ms", "Maximum wait", @default: 10_000, minimum: 0, maximum: 300_000 ); },
			UiRead,
			async ( a, _, token ) =>
			{
				UiQuery q = QueryFrom( a, false );
				bool gone = a.Bool( "gone", false );
				bool met = await UiThread.WaitUntilAsync( () => UiInspector.Find( q, 1 ).Count > 0 != gone, TimeSpan.FromMilliseconds( a.Int( "timeout_ms", 10_000 ) ), token, pollMs: 150 );
				JsonNode? element = gone || !met ? null : await UiThread.RunAsync( () => (JsonNode)UiInspector.Describe( UiInspector.Find( q, 1 )[ 0 ] ), token );
				return new { met, element };
			} );

		r.Register(
			"ui.screenshot",
			"Screenshot",
			"Captures a window (default: the main window) or one element as a PNG. Returns base64 PNG data (when include_data is true) and/or saves it to 'save_path'.",
			s => s.Integer( "window_id", "Window to capture (default main window)" )
				.String( "element_id", "Capture only this element" )
				.String( "save_path", "Also write the PNG to this absolute path" )
				.Boolean( "include_data", "Return the PNG as base64", @default: true ),
			UiRead,
			async ( a, _, token ) =>
			{
				(byte[] png, int w, int h) = await UiThread.RunAsync( async () =>
				{
					UIElement target = a.String( "element_id" ) is { Length: > 0 } eid
						? UiInspector.Resolve( eid )
						: ( a.Int( "window_id" ) is int wid ? AutomationWindows.Find( wid ) : HackApp.Window )?.Content
							?? throw new AutomationException( AutomationErrorCodes.NotFound, "no such window" );
					return await UiInspector.CaptureAsync( target );
				}, token );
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
			} );

		r.Register(
			"ui.close_window",
			"Close a window",
			"Closes a secondary window (detached panel, preview window, message box). The main window cannot be closed this way.",
			s => s.Integer( "window_id", "Window id from nav.current", required: true ),
			UiChange,
			( a, _, token ) => UiThread.RunAsync( () =>
			{
				Window window = AutomationWindows.Find( a.RequiredInt( "window_id" ) ) ?? throw new AutomationException( AutomationErrorCodes.NotFound, "no such window" );
				if( ReferenceEquals( window, HackApp.Window ) )
					throw new AutomationException( AutomationErrorCodes.InvalidArguments, "the main window cannot be closed through automation" );
				window.Close();
				return new { closed = true };
			}, token ) );
	}

	// ------------------------------------------------------------------ dialogs

	private static void RegisterDialogs( AutomationRegistry r )
	{
		r.Register(
			"dialogs.list",
			"Open dialogs",
			"Message boxes currently waiting for an answer: id, caption, message, the buttons offered and the results they give. "
				+ "An operation that raised one is paused until it is answered with dialogs.respond.",
			null,
			UiRead,
			( _, _ ) => MessageBox.OpenDialogs.Select( DescribeDialog ).ToList() );

		r.Register(
			"dialogs.respond",
			"Answer a dialog",
			"Answers an open message box as if its button were clicked. 'result' is the button: OK, Cancel, Yes, No, Retry, Abort, Ignore, TryAgain, Continue. "
				+ "Without 'id' the most recently opened dialog is answered.",
			s => s.Integer( "id", "Dialog id from dialogs.list (default: newest)" )
				.String( "result", "Button to press", required: true, @enum: [ "OK", "Cancel", "Yes", "No", "Retry", "Abort", "Ignore", "TryAgain", "Continue" ] ),
			UiAct,
			( a, ctx, token ) => UiThread.RunAsync( () =>
			{
				IReadOnlyList<MessageBox.OpenDialog> open = MessageBox.OpenDialogs;
				if( open.Count == 0 )
					throw new AutomationException( AutomationErrorCodes.NotFound, "no dialog is open" );
				MessageBox.OpenDialog dialog = a.Int( "id" ) is int id
					? open.FirstOrDefault( d => d.Id == id ) ?? throw new AutomationException( AutomationErrorCodes.NotFound, $"no open dialog {id}" )
					: open[ ^1 ];
				DialogResult result = a.Enum<DialogResult>( "result" ) ?? throw AutomationArgs.Missing( "result" );
				IReadOnlyList<DialogResult> allowed = MessageBox.ResultsFor( dialog.Buttons );
				if( !allowed.Contains( result ) )
					throw new AutomationException( AutomationErrorCodes.InvalidArguments, $"dialog {dialog.Id} offers {string.Join( ", ", allowed )}, not {result}" );
				dialog.Page.RespondForAutomation( result );
				return new { answered = dialog.Id, result = result.ToString() };
			}, token ) );
	}

	internal static object DescribeDialog( MessageBox.OpenDialog d )
		=> new
		{
			id = d.Id,
			caption = d.Caption,
			message = d.Message,
			buttons = d.Buttons.ToString(),
			results = MessageBox.ResultsFor( d.Buttons ).Select( x => x.ToString() ).ToList(),
			openedAt = d.OpenedAt,
		};

	// ------------------------------------------------------------------ view models

	private static void RegisterViewModels( AutomationRegistry r )
	{
		r.Register(
			"vm.list",
			"Live view models",
			"The view models behind the pages and panels that are open (plus the always-present StatusDialogViewModel and SearchOdooViewModel), "
				+ "with the commands each exposes. Commands are the same actions as the buttons and context menus. Open a page with nav.go to make its view model live.",
			null,
			UiRead,
			( _, _, token ) => UiThread.RunAsync( () => ViewModelAutomation.Discover().Select( vm =>
			{
				JsonObject d = ViewModelAutomation.Describe( vm, includeValues: false );
				return new JsonObject
				{
					[ "key" ] = vm.Key,
					[ "page" ] = vm.Page,
					[ "windowId" ] = vm.WindowId,
					[ "commands" ] = new JsonArray( [ .. d[ "commands" ]!.AsArray().Select( c => (JsonNode)c![ "name" ]!.GetValue<string>() ) ] ),
				};
			} ).ToList(), token ) );

		r.Register(
			"vm.describe",
			"Describe a view model",
			"A view model's commands (with canExecute/isRunning and parameter type), properties (type, writable, current value or item count) and public methods.",
			s => s.String( "vm", "View model key from vm.list, e.g. HackFileManagerViewModel (the 'ViewModel' suffix may be omitted)", required: true )
				.Boolean( "values", "Include current property values", @default: true ),
			UiRead,
			( a, _, token ) => UiThread.RunAsync( () => ViewModelAutomation.Describe( ViewModelAutomation.Get( a.RequiredString( "vm" ) ), a.Bool( "values", true ) ), token ) );

		r.Register(
			"vm.get",
			"Read a view-model property",
			"Reads one property of a live view model. Collections (Entries, OHistories, OStatus …) are paged with offset/max_items.",
			s => s.String( "vm", "View model key", required: true )
				.String( "property", "Property name", required: true )
				.Integer( "offset", "First item for collections", @default: 0, minimum: 0 )
				.Integer( "max_items", "Items for collections", @default: 100, minimum: 1, maximum: 5000 ),
			UiRead,
			( a, _, token ) => UiThread.RunAsync( () => ViewModelAutomation.ReadProperty( ViewModelAutomation.Get( a.RequiredString( "vm" ) ), a.RequiredString( "property" ), a.Int( "max_items", 100 ), a.Int( "offset", 0 ) ), token ) );

		r.Register(
			"vm.set",
			"Set a view-model property",
			"Sets a writable property of a live view model (e.g. a search text, a filter flag, ShowInactive, IsGroupingEnabled, SelectedEntries). "
				+ "Row-typed values can be given as an id, a name or {id}/{name}; they are looked up in the view model's lists.",
			s => s.String( "vm", "View model key", required: true )
				.String( "property", "Property name", required: true )
				.Any( "value", "New value", required: true ),
			UiChange,
			( a, ctx, token ) => UiThread.RunAsync( () => ViewModelAutomation.SetProperty( ViewModelAutomation.Get( a.RequiredString( "vm" ) ), a.RequiredString( "property" ), a.Required( "value" ) ), token ) );

		r.Register(
			"vm.invoke",
			"Run a view-model command",
			"Executes a command of a live view model — the same code path as the button or menu item — e.g. HackFileManagerViewModel.GetLatestSelectedCommand, "
				+ "ProfileManagerViewModel.LoginCommand, SearchOdooViewModel.SearchCommand. Waits for async commands unless wait=false. "
				+ "Returns the command outcome plus any status log lines and dialogs it produced.",
			s => s.String( "vm", "View model key", required: true )
				.String( "command", "Command name, with or without the 'Command' suffix", required: true )
				.Any( "parameter", "Command parameter, if it takes one" )
				.Boolean( "wait", "Wait for an async command to finish", @default: true )
				.String( "dialogs", DialogsArgDescription, @default: "auto_ok", @enum: [ "auto_ok", "auto_accept", "auto_decline", "show" ] ),
			UiAct,
			( a, ctx, token ) => RunInUiScopeAsync( a, ctx, token, () =>
			{
				JsonElement parameter = a.TryGet( "parameter", out JsonElement p ) ? p : default;
				return ViewModelAutomation.InvokeCommandAsync( ViewModelAutomation.Get( a.RequiredString( "vm" ) ), a.RequiredString( "command" ), parameter, a.Bool( "wait", true ) );
			} ) );

		r.Register(
			"vm.call",
			"Call a view-model method",
			"Calls a public method of a live view model (see vm.describe 'methods'), e.g. HackFileManagerViewModel.SortEntriesAsync(fieldName, descending). "
				+ "'args' is an array (positional) or an object (by parameter name). Row-typed arguments can be ids or names.",
			s => s.String( "vm", "View model key", required: true )
				.String( "method", "Method name", required: true )
				.Any( "args", "Arguments: array or object" )
				.String( "dialogs", DialogsArgDescription, @default: "auto_ok" ),
			UiAct,
			( a, ctx, token ) => RunInUiScopeAsync( a, ctx, token, () =>
			{
				JsonElement args = a.TryGet( "args", out JsonElement x ) ? x : default;
				return ViewModelAutomation.CallMethodAsync( ViewModelAutomation.Get( a.RequiredString( "vm" ) ), a.RequiredString( "method" ), args );
			} ) );
	}

	/// <summary>
	/// Runs UI work with the requested dialog policy active on the UI thread's async flow, and returns its result with
	/// the dialogs and status lines it produced.
	/// </summary>
	private static async Task<object?> RunInUiScopeAsync( AutomationArgs a, AutomationContext ctx, CancellationToken token, Func<Task<object?>> work )
	{
		AutomationDialogMode mode = AutomationDialogScope.TryParseMode( a.String( "dialogs" ), out AutomationDialogMode parsed ) ? parsed : AutomationDialogMode.AutoOk;
		List<CapturedDialog> dialogs = [];
		long startSeq = ctx.Registry.Events.LastSequence;
		object? result = await UiThread.RunAsync( async () =>
		{
			// begun on the UI thread so the scope flows into the command's own continuations
			using IDisposable _ = AutomationDialogScope.Begin( mode, dialogs );
			return await work();
		}, token );
		return new
		{
			result,
			dialogs = dialogs.Select( d => new { d.Caption, d.Message, buttons = d.Buttons.ToString(), autoAnswer = d.AutoAnswer?.ToString() } ).ToList(),
			openDialogs = MessageBox.OpenDialogs.Select( DescribeDialog ).ToList(),
			log = ctx.Registry.Events.Since( startSeq, 300, "status.log" ).Select( e => e.Payload ).ToList(),
		};
	}

	// ------------------------------------------------------------------ file manager

	private static HackFileManagerView RequireFileManager()
		=> HackApp.HomePage?.ContentFrame.Content as HackFileManagerView
			?? throw new AutomationException( AutomationErrorCodes.NotFound, "the file manager is not open; call nav.go {page: HackFileManager} (requires login)" );

	private static readonly string[] FileManagerActions = typeof( HackFileManagerViewModel )
		.GetProperties( BindingFlags.Public | BindingFlags.Instance )
		.Where( p => typeof( ICommand ).IsAssignableFrom( p.PropertyType ) )
		.Select( p => p.Name.EndsWith( "Command", StringComparison.Ordinal ) ? p.Name[ ..^"Command".Length ] : p.Name )
		.OrderBy( n => n, StringComparer.Ordinal )
		.ToArray();

	private static void RegisterFileManager( AutomationRegistry r )
	{
		r.Register(
			"file_manager.state",
			"File manager state",
			"What the file manager shows: selected folder, loading flags, counts, the selected entries, the open detail tab, grouping/sort, and the first rows of the entry list.",
			s => s.Integer( "rows", "How many entry rows to include", @default: 50, minimum: 0, maximum: 5000 ),
			UiRead,
			( a, _, token ) => UiThread.RunAsync<object?>( () =>
			{
				HackFileManagerViewModel vm = RequireFileManager().ViewModel;
				int rows = a.Int( "rows", 50 );
				return (object)new
				{
					selectedDirectory = vm.SelectedDirectory,
					vm.IsTreeLoaded,
					vm.IsTreeLoading,
					vm.IsListLoaded,
					vm.IsEntriesLoading,
					vm.EntriesLoadingStatus,
					vm.IsEmptyDirectory,
					labels = new[] { vm.EntriesLabel, vm.EntriesLabelLocal, vm.EntriesLabelRemote, vm.EntriesLabelModified },
					vm.SelectionLabel,
					vm.ShowInactive,
					vm.IsGroupingEnabled,
					vm.GroupField,
					sort = vm.EntrySort is { } sort ? new { sort.Field, sort.Descending } : null,
					vm.SelectedDetailTab,
					vm.HasResumableDownload,
					selectedEntries = vm.SelectedEntries.Select( CoreAutomationCommands.EntryToJson ).ToList(),
					entryCount = vm.Entries.Count,
					entries = vm.Entries.Take( rows ).Select( CoreAutomationCommands.EntryToJson ).ToList(),
					localChanges = vm.LocalChanges.Count,
					remoteChanges = vm.RemoteChanges.Count,
				};
			}, token ) );

		r.Register(
			"file_manager.open_folder",
			"Open a folder in the file manager",
			"Navigates to the file manager and selects a folder (and optionally a file in it), like Locate in File Manager. "
				+ "Give 'path' relative to the vault root ('/'-separated, without the root folder name), or 'directory_id'. Waits until the list has loaded.",
			s => s.String( "path", "Folder path below the vault root, e.g. 'Projects/Bracket'" )
				.Integer( "directory_id", "hp.directory id (alternative to path)" )
				.String( "file_name", "Also select this file in the folder" )
				.Integer( "timeout_ms", "Maximum wait for the list", @default: 60_000, minimum: 0, maximum: 600_000 ),
			UiChange | AutomationHints.RequiresLogin,
			async ( a, _, token ) =>
			{
				IReadOnlyList<string> segments = a.Int( "directory_id" ) is int dirId
					? await SegmentsOfDirectoryAsync( dirId, token )
					: ( a.String( "path" ) ?? "" ).Split( [ '/', '\\' ], StringSplitOptions.RemoveEmptyEntries );
				Task located = await UiThread.RunAsync( () => AppComposition.LocateInFileManagerAsync( segments, a.String( "file_name" ) ), token );
				TimeSpan timeout = TimeSpan.FromMilliseconds( a.Int( "timeout_ms", 60_000 ) );
				await located.WaitAsync( timeout, token );
				bool loaded = await UiThread.WaitUntilAsync( () => HackApp.HomePage?.ContentFrame.Content is HackFileManagerView v && v.ViewModel.IsListLoaded && !v.ViewModel.IsEntriesLoading, timeout, token );
				return await UiThread.RunAsync( () =>
				{
					HackFileManagerViewModel vm = RequireFileManager().ViewModel;
					return (object)new
					{
						loaded,
						selectedDirectory = vm.SelectedDirectory,
						entryCount = vm.Entries.Count,
						selectedEntries = vm.SelectedEntries.Select( CoreAutomationCommands.EntryToJson ).ToList(),
					};
				}, token );
			} );

		r.Register(
			"file_manager.select_entries",
			"Select files",
			"Selects rows of the current folder's entry list by entry id and/or file name (replacing the selection), as if clicked, so file_manager.action and "
				+ "the selection-based commands act on them. Pass empty lists to clear the selection.",
			s => s.IntegerArray( "ids", "hp.entry ids" ).StringArray( "names", "File names (case-insensitive)" ),
			UiChange,
			async ( a, _, token ) =>
			{
				IReadOnlyList<int> ids = a.IntList( "ids" );
				HashSet<string> names = new( a.StringList( "names" ), StringComparer.OrdinalIgnoreCase );
				return await UiThread.RunAsync( async () =>
				{
					HackFileManagerView view = RequireFileManager();
					List<EntryRow> rows = view.ViewModel.Entries.Where( e => ( e.Id is int id && ids.Contains( id ) ) || ( e.Name is { } n && names.Contains( n ) ) ).ToList();
					List<string> missing = [ .. names.Where( n => !rows.Any( e => string.Equals( e.Name, n, StringComparison.OrdinalIgnoreCase ) ) ),
						.. ids.Where( i => !rows.Any( e => e.Id == i ) ).Select( i => $"#{i}" ) ];
					await view.SelectEntriesForAutomationAsync( rows );
					return (object)new { selected = rows.Select( CoreAutomationCommands.EntryToJson ).ToList(), missing };
				}, token );
			} );

		r.Register(
			"file_manager.action",
			"Run a file manager action",
			"Runs one of the file manager's commands (toolbar, folder and file context menus) on the current folder/selection, through the same code path as the UI. "
				+ "Actions ending in 'Selected' act on the selected rows (see file_manager.select_entries); 'Directory' ones on the selected folder; 'History' ones on the selected history row. "
				+ "Returns the outcome with status log lines and dialogs.",
			s => s.String( "action", "Command name", required: true, @enum: FileManagerActions )
				.Any( "parameter", "Command parameter, if it takes one" )
				.String( "dialogs", DialogsArgDescription, @default: "auto_ok", @enum: [ "auto_ok", "auto_accept", "auto_decline", "show" ] ),
			UiAct | AutomationHints.RequiresLogin | AutomationHints.OpenWorld,
			( a, ctx, token ) => RunInUiScopeAsync( a, ctx, token, () =>
			{
				RequireFileManager();
				JsonElement parameter = a.TryGet( "parameter", out JsonElement p ) ? p : default;
				return ViewModelAutomation.InvokeCommandAsync( ViewModelAutomation.Get( nameof( HackFileManagerViewModel ) ), a.RequiredString( "action" ), parameter, wait: true );
			} ) );

		r.Register(
			"file_manager.refresh",
			"Refresh the file manager",
			"Reloads the folder tree and the current folder's list from the server (the Refresh button).",
			null,
			UiChange | AutomationHints.OpenWorld,
			( _, _, token ) => UiThread.RunAsync( () =>
			{
				RequireFileManager().ViewModel.RefreshFromServer();
				return new { refreshing = true };
			}, token ) );
	}

	private static async Task<IReadOnlyList<string>> SegmentsOfDirectoryAsync( int directoryId, CancellationToken token )
	{
		Result<IReadOnlyList<OdooRow>> rows = await OdooRpc.ReadAsync( Core.Odoo.Models.HpDirectory.ModelName, [ directoryId ], [ "complete_name" ], token: token );
		string? complete = rows.Ok && rows.Value is [ var row, .. ] ? OdooValues.ReadString( row.GetValueOrDefault( "complete_name" ) ) : null;
		if( complete is null )
			throw new AutomationException( AutomationErrorCodes.NotFound, $"hp.directory {directoryId} not found{( rows.Ok ? "" : $": {rows.Error}" )}" );
		string[] parts = complete.Split( [ '\\', '/' ], StringSplitOptions.RemoveEmptyEntries );
		return parts.Length <= 1 ? [] : parts[ 1.. ];
	}

	// ------------------------------------------------------------------ session (UI flows)

	private static void RegisterSession( AutomationRegistry r )
	{
		r.Register(
			"session.login",
			"Sign in to Odoo",
			"Signs in like the Profile Manager's 'Odoo Login' button (server check, metadata sync, client compatibility check). "
				+ "Connection fields that are passed replace the current ones for this run; omitted ones keep the saved profile values. "
				+ "Returns whether it succeeded and the login status messages.",
			s => s.String( "address", "Server host name or IP" )
				.String( "port", "Server port" )
				.Boolean( "https", "Use HTTPS" )
				.String( "database", "Odoo database" )
				.String( "user", "Odoo login" )
				.String( "password", "Odoo password or API key" )
				.String( "vault_path", "Absolute local working folder" )
				.Integer( "timeout_ms", "Maximum wait", @default: 120_000, minimum: 1000, maximum: 600_000 )
				.String( "dialogs", DialogsArgDescription, @default: "auto_ok" ),
			AutomationHints.RequiresUi | AutomationHints.OpenWorld,
			async ( a, ctx, token ) =>
			{
				bool vaultChanged = false;
				OdooDefaults odoo = OdooDefaults.Instance;
				if( a.String( "address" ) is { } address ) odoo.OdooAddress = address;
				if( a.String( "port" ) is { } port ) odoo.OdooPort = port;
				if( a.Bool( "https" ) is bool https ) odoo.OdooUseHttps = https;
				if( a.String( "database" ) is { } db ) odoo.OdooDb = db;
				if( a.String( "user" ) is { } user ) odoo.OdooUser = user;
				if( a.String( "password" ) is { } pass ) odoo.OdooPass = pass;
				if( a.Has( "address" ) || a.Has( "port" ) || a.Has( "https" ) )
					odoo.OdooUrl = OdooEndpoint.BuildUrl( odoo.OdooAddress?.Trim() ?? "", odoo.OdooPort?.Trim() ?? "", odoo.OdooUseHttps );
				if( a.String( "vault_path" ) is { Length: > 0 } vault )
				{
					Directory.CreateDirectory( vault );
					HackDefaults.Instance.PwaPathAbsolute = vault;
					vaultChanged = true;
				}
				if( vaultChanged )
					await AppComposition.OnVaultPathChangedAsync();

				await UiThread.RunAsync( () => AppComposition.Navigation.NavigateTo( NavigatePageMenu.ProfileManager ), token );
				await UiThread.WaitUntilAsync( () => HackApp.HomePage?.ContentFrame.Content is ProfileManagerView, TimeSpan.FromSeconds( 10 ), token );
				object? outcome = await RunInUiScopeAsync( a, ctx, token, () =>
					ViewModelAutomation.InvokeCommandAsync( ViewModelAutomation.Get( nameof( ProfileManagerViewModel ) ), "Login", default, wait: true ) ).WaitAsync( TimeSpan.FromMilliseconds( a.Int( "timeout_ms", 120_000 ) ), token );
				bool loggedIn = AppComposition.Session.IsLoggedIn && OdooDefaults.Instance.OdooId > 0;
				ctx.Emit( "session.changed", new { loggedIn } );
				return new
				{
					loggedIn,
					loginError = OdooDefaults.Instance.LoginError,
					versionMismatch = AppComposition.Session.VersionMismatchMessage,
					messages = AppComposition.Session.LastErrors.TakeLast( 15 ).Select( m => new { status = m.Status.ToString(), m.Category, m.Message } ).ToList(),
					outcome,
				};
			} );

		r.Register(
			"session.logout",
			"Sign out",
			"Signs out of the Odoo session (Profile Manager's Sign out).",
			null,
			AutomationHints.RequiresUi | AutomationHints.ChangesUi,
			async ( a, ctx, token ) =>
			{
				await UiThread.RunAsync( () => AppComposition.Navigation.NavigateTo( NavigatePageMenu.ProfileManager ), token );
				await UiThread.WaitUntilAsync( () => HackApp.HomePage?.ContentFrame.Content is ProfileManagerView, TimeSpan.FromSeconds( 10 ), token );
				object? outcome = await RunInUiScopeAsync( a, ctx, token, () =>
					ViewModelAutomation.InvokeCommandAsync( ViewModelAutomation.Get( nameof( ProfileManagerViewModel ) ), "Logout", default, wait: true ) );
				ctx.Emit( "session.changed", new { loggedIn = AppComposition.Session.IsLoggedIn } );
				return new { loggedIn = AppComposition.Session.IsLoggedIn, outcome };
			} );

		r.Register(
			"session.apply_profile",
			"Load a connection profile",
			"Applies a saved HackPDM profile JSON file (server, database, user, vault path, optionally password) like Profile Manager's Load. Call session.login afterwards.",
			s => s.String( "path", "Absolute path of the profile .json", required: true ),
			AutomationHints.RequiresUi,
			async ( a, _, token ) =>
			{
				SavedProfileData profile = await ProfileStore.ReadAsync( a.RequiredString( "path" ) )
					?? throw new AutomationException( AutomationErrorCodes.InvalidArguments, "the file is not a HackPDM profile" );
				await ProfileStore.ApplyAsync( profile, token );
				await AppComposition.OnVaultPathChangedAsync();
				OdooDefaults odoo = OdooDefaults.Instance;
				return new { applied = true, odoo.OdooUrl, odoo.OdooDb, odoo.OdooUser, vault = PwaPaths.Vault, hasPassword = !string.IsNullOrEmpty( odoo.OdooPass ) };
			} );
	}

	// ------------------------------------------------------------------ operations

	private static void RegisterOperations( AutomationRegistry r )
	{
		r.Register(
			"operations.cancel",
			"Cancel the running operation",
			"Cancels the PDM operation in progress (download, commit, checkout …), like the status panel's Cancel button.",
			s => s.Boolean( "silent", "Cancel without the confirmation notice", @default: true ),
			AutomationHints.RequiresUi,
			( a, _ ) =>
			{
				if( a.Bool( "silent", true ) )
					AppComposition.Reporter.CancelSilent();
				else
					AppComposition.Reporter.Cancel();
				return new { cancelRequested = true };
			} );

		r.Register(
			"operations.toggle_pause",
			"Pause / resume",
			"Pauses the running PDM operation, or resumes it if paused.",
			null,
			AutomationHints.RequiresUi,
			( _, _ ) =>
			{
				AppComposition.Reporter.TogglePause();
				return new { toggled = true };
			} );

		r.Register(
			"operations.status",
			"Operation progress",
			"Progress of the current/last PDM operation as the status panel shows it (counts, bytes, rates, pause state) and the latest log lines.",
			s => s.Integer( "lines", "Recent log lines", @default: 30, minimum: 0, maximum: 1000 ),
			UiRead,
			( a, ctx, token ) => UiThread.RunAsync<object?>( () =>
			{
				JsonObject vm = ViewModelAutomation.Describe( ViewModelAutomation.Get( "StatusDialogViewModel" ), includeValues: true );
				JsonObject props = [];
				foreach( JsonNode? p in vm[ "properties" ]!.AsArray() )
				{
					if( p?[ "value" ] is { } v && p[ "name" ]?.GetValue<string>() is { } n )
						props[ n ] = v.DeepClone();
				}
				int lines = a.Int( "lines", 30 );
				return (object)new
				{
					state = props,
					log = ctx.Registry.Events.Since( Math.Max( 0, ctx.Registry.Events.LastSequence - 5000 ), int.MaxValue, "status.log" ).TakeLast( lines ).Select( e => e.Payload ).ToList(),
					openDialogs = MessageBox.OpenDialogs.Select( DescribeDialog ).ToList(),
				};
			}, token ) );
	}
}
