using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Controls;
using HackPDM.Core.Configuration;
using HackPDM.Core.Graph;
using HackPDM.Core.Odoo;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.Core.Theming;
using HackPDM.Dialogs;
using HackPDM.FileManager;
using HackPDM.Graph;
using HackPDM.Infrastructure;
using HackPDM.Login;
using HackPDM.Search;
using HackPDM.Settings;
using HackPDM.Shell;
using HackPDM.Status;
using HackPDM.Storage;
using HackPDM.Themes;
using HackPDM.Windowing;

using Microsoft.UI.Xaml;

namespace HackPDM.SmokeTests;

/// <summary>
/// End-to-end smoke test of the real client against a live Odoo server.
/// Enabled with HACKPDM_SMOKE_TEST=1. It walks the same code paths a user triggers:
/// profile login, navigating to the file manager, loading the directory tree from Odoo,
/// selecting a directory (entries via JSON-RPC) and selecting an entry (history/versions).
/// Each step is timed and written to a JSON report; the process exits 0 on success,
/// 1 on a failed step or unhandled exception, 2 on the overall timeout.
/// </summary>
/// <remarks>
/// Environment:
///   HACKPDM_SMOKE_TEST          1/true to enable
///   HACKPDM_ODOO_ADDRESS        host (default localhost)
///   HACKPDM_ODOO_PORT           port (default 8069)
///   HACKPDM_ODOO_DB             database name (required)
///   HACKPDM_ODOO_USER           login (default admin)
///   HACKPDM_ODOO_PASSWORD       password (default admin)
///   HACKPDM_SMOKE_PWA           local working folder (default: a fresh temp dir)
///   HACKPDM_SMOKE_DIRECTORY     name of the directory node to open (default: first directory with entries)
///   HACKPDM_SMOKE_MIN_ENTRIES   minimum entries expected in that directory (default 1)
///   HACKPDM_SMOKE_REPORT        path of the JSON report (default smoke-report.json in the working dir)
///   HACKPDM_SMOKE_TIMEOUT       overall timeout in seconds (default 240)
///   HACKPDM_SMOKE_PERF          1/true: after opening the directory, measure UI responsiveness and stop (read-only)
///   HACKPDM_SMOKE_GROUPING      0/1: show the entries list as a table or grouped (default: the saved setting)
///   HACKPDM_SMOKE_A11Y          1 (with HACKPDM_SMOKE_PERF): screenshot the main pages with accessibility settings changed
///   HACKPDM_SMOKE_TEXT_SIZE     Small | Medium | Large | ExtraLarge for HACKPDM_SMOKE_A11Y (default ExtraLarge)
///   HACKPDM_SMOKE_A11Y_EXTRAS   0: leave High-contrast text and Comfortable row spacing off for HACKPDM_SMOKE_A11Y
/// </remarks>
internal static class SmokeTestRunner
{
	private static readonly Lock _reportLock = new();
	private static readonly List<StepResult> _steps = [];
	private static readonly List<string> _unhandled = [];
	private static readonly Stopwatch _total = new();
	private static int _finished;

	private static void RecordUnhandled( string message )
	{
		lock( _reportLock )
			_unhandled.Add( message );
	}

	private static bool HasUnhandled()
	{
		lock( _reportLock )
			return _unhandled.Count > 0;
	}

	private static void RecordStep( StepResult result )
	{
		lock( _reportLock )
			_steps.Add( result );
	}

	/// <summary>Whether HACKPDM_SMOKE_TEST is set to 1 or true.</summary>
	public static bool IsEnabled
		=> Environment.GetEnvironmentVariable( "HACKPDM_SMOKE_TEST" ) is "1" or "true" or "TRUE" or "True";

	private static string Env( string name, string fallback )
		=> Environment.GetEnvironmentVariable( name ) is { Length: > 0 } v ? v : fallback;

	private static TimeSpan StepTimeout => TimeSpan.FromSeconds( 60 );

	/// <summary>Starts the smoke test on the UI thread; the process exits when it finishes, fails or times out.</summary>
	/// <remarks>
	/// Call once the main window and <see cref="UiDispatcher.Current"/> are set up. Hooks unhandled-exception handlers (any
	/// unhandled exception ends the run with exit code 1), starts the overall timeout and the UI stall probe, then queues the
	/// steps on the UI thread and returns at once.
	/// </remarks>
	public static void Start()
	{
		_total.Start();
		Log( "smoke test enabled" );
		// surface Debug.WriteLine output (the app logs swallowed exceptions that way)
		Trace.Listeners.Add( new ConsoleTraceListener( useErrorStream: true ) );

		Application.Current.UnhandledException += ( _, e ) =>
		{
			RecordUnhandled( e.Exception?.ToString() ?? e.Message );
			Log( $"UNHANDLED (UI): {e.Exception}" );
			e.Handled = true;
			Finish( 1 );
		};
		AppDomain.CurrentDomain.UnhandledException += ( _, e ) =>
		{
			RecordUnhandled( e.ExceptionObject?.ToString() ?? "unknown" );
			Log( $"UNHANDLED (domain): {e.ExceptionObject}" );
			Finish( 1 );
		};

		int timeout = int.TryParse( Env( "HACKPDM_SMOKE_TIMEOUT", "240" ), out var t ) ? t : 240;
		_ = Task.Run( async () =>
		{
			await Task.Delay( TimeSpan.FromSeconds( timeout ) );
			Log( $"overall timeout of {timeout}s reached" );
			Finish( 2 );
		} );

		StartUiStallProbe();
		UiDispatcher.Post( () => _ = RunSmokeEntryAsync() );
	}

	private static async Task RunSmokeEntryAsync()
	{
		int code = 1;
		try
		{
			try
			{
				code = await RunAsync() || _stoppedEarly ? 0 : 1;
			}
			catch( Exception ex )
			{
				RecordUnhandled( ex.ToString() );
				Log( $"runner crashed: {ex}" );
				code = 1;
			}
			// let any exceptions queued on the UI thread surface before exiting
			await Task.Delay( 1000 );
		}
		catch( Exception ex )
		{
			RecordUnhandled( ex.ToString() );
			Log( $"post-run delay failed: {ex}" );
			code = 1;
		}
		Finish( HasUnhandled() ? 1 : code );
	}

	// ------------------------------------------------------------------ steps

	private static async Task<bool> RunAsync()
	{
		HackFileManagerView? page = null;
		TreeData? directory = null;

		return await Step( "configure", async () =>
			{
				string address = Env( "HACKPDM_ODOO_ADDRESS", "localhost" );
				string port = Env( "HACKPDM_ODOO_PORT", "8069" );
				string db = Environment.GetEnvironmentVariable( "HACKPDM_ODOO_DB" )
					?? throw new InvalidOperationException( "HACKPDM_ODOO_DB is not set" );

				var odoo = OdooDefaults.Instance;
				odoo.OdooAddress = address;
				odoo.OdooPort = port;
				odoo.OdooUrl = $"http://{address}:{port}"; // plain HTTP is accepted to this computer only
				odoo.OdooDb = db;
				odoo.OdooUser = Env( "HACKPDM_ODOO_USER", "admin" );
				odoo.OdooPass = Env( "HACKPDM_ODOO_PASSWORD", "admin" );
				odoo.OdooId = 0;
				// HACKPDM_SMOKE_GROUPING=0/1: the entries list as a table or grouped (default: the saved setting)
				if( Environment.GetEnvironmentVariable( "HACKPDM_SMOKE_GROUPING" ) is "0" or "1" )
					UIStorage.ColumnsInfo.GroupingEnabled = Environment.GetEnvironmentVariable( "HACKPDM_SMOKE_GROUPING" ) == "1";

				string pwa = Env( "HACKPDM_SMOKE_PWA",
					Path.Combine( Path.GetTempPath(), $"hackpdm-smoke-{Guid.NewGuid():N}" ) );
				Directory.CreateDirectory( pwa );
				HackDefaults.Instance.PwaPathAbsolute = pwa;

				await WaitUntil(
					() => HackApp.HomePage?.ContentFrame.Content is ProfileManagerView { IsLoaded: true },
					"initial ProfileManagerView loaded" );
				await UiDispatcher.YieldSliceAsync();
				_ = AppComposition.StatusLog;
				await UiDispatcher.YieldSliceAsync();
				_ = AppComposition.LocalFiles;
				await UiDispatcher.YieldSliceAsync();
				_ = AppComposition.Workflow;
				await UiDispatcher.YieldSliceAsync();
				_ = AppComposition.SearchOdoo;
				await UiDispatcher.YieldSliceAsync();

				return $"{odoo.OdooUrl} db={db} user={odoo.OdooUser} pwa={pwa}";
			} )
			&& await Step( "login", async () =>
			{
				// Reuse the active shell ProfileManagerViewModel instead of constructing a duplicate instance
				ProfileManagerViewModel? owned = null;
				ProfileManagerViewModel pm = ( HackApp.HomePage?.ContentFrame.Content as ProfileManagerView )?.ViewModel
					?? ( owned = AppComposition.CreateProfileManager() );
				try
				{
					pm.IsLoggedIn = await pm.AbleToLoginAsync();
					if( !pm.IsLoggedIn )
					{
						string reasons = string.Join( "; ", pm.OStatus.Select( s => s.Message ) );
						throw new InvalidOperationException(
							$"login rejected: {( reasons.Length > 0 ? reasons : "no status" )}; login: {OdooDefaults.Instance.LoginError}" );
					}
					var odoo = OdooDefaults.Instance;
					return $"uid={odoo.OdooId} node={odoo.MyNode?.name} root={odoo.HpDirectoryRoot?.name}";
				}
				finally
				{
					owned?.Dispose();
				}
			} )
			&& await Step( "navigate to file manager", async () =>
			{
				// same call the Profile Manager makes after a successful login
				AppComposition.Navigation.NavigateTo( NavigatePageMenu.HackFileManager );
				var frame = HackApp.HomePage?.ContentFrame
					?? throw new InvalidOperationException( "home page has no content frame" );

				await WaitUntil( () => frame.Content is HackFileManagerView { IsLoaded: true }, "HackFileManager page loaded",
					() => $"frame shows {frame.Content?.GetType().Name ?? "nothing"}" );
				page = (HackFileManagerView)frame.Content;

				// the window takes the file manager's size (its preset), not the Profile Manager's
				var preset = WindowHelper.Preset( nameof( NavigatePageMenu.HackFileManager ) );
				var appWindow = HackApp.Window!.AppWindow;
				string Size() => $"{appWindow.Size.Width}x{appWindow.Size.Height}";
				await WaitUntil( () => appWindow.Size.Width >= preset.Width * 0.9 && appWindow.Size.Height >= preset.Height * 0.9,
					$"window resized to the file manager preset {preset.Width}x{preset.Height}", () => $"window is {Size()}" );
				return $"HackFileManager loaded, window {Size()}";
			} )
			&& await Step( "load directory tree", async () =>
			{
				var vm = page!.ViewModel;
				var tree = page.GetOdooDirectoryTree();
				string? wanted = Environment.GetEnvironmentVariable( "HACKPDM_SMOKE_DIRECTORY" );
				IEnumerable<TreeData> Nodes() => Flatten( tree.RootNodes.Select( n => n.LinkedData ) );
				string Dump() => $"[{string.Join( ", ", Nodes().Select( d => $"{d.FullPath}#{d.DirectoryId}" ) )}] treeLoaded={vm.IsTreeLoaded}";
				await WaitUntil( () => vm.IsTreeLoaded && Nodes().Any( d => d.DirectoryId is > 0
						&& ( wanted is not { Length: > 0 } || string.Equals( d.Name, wanted, StringComparison.OrdinalIgnoreCase ) ) ),
					"directory tree loaded from server", Dump );

				var all = Nodes().ToList();
				directory = wanted is { Length: > 0 }
					? all.FirstOrDefault( d => string.Equals( d.Name, wanted, StringComparison.OrdinalIgnoreCase ) )
					: all.FirstOrDefault( d => d.DirectoryId is > 0 && !d.HasSubfolders )
						?? all.FirstOrDefault( d => d.DirectoryId is > 0 );
				if( directory is null )
					throw new InvalidOperationException(
						$"directory '{wanted ?? "<any remote>"}' not in tree: [{string.Join( ", ", all.Select( d => $"{d.FullPath}#{d.DirectoryId}" ) )}]"
						+ $"; root={OdooDefaults.Instance.HpDirectoryRoot?.name}#{OdooDefaults.Instance.HpDirectoryRoot?.id}" );

				return $"{all.Count} nodes; opening {directory.FullPath} (id {directory.DirectoryId})";
			} )
			&& await Step( "open directory (entries)", async () =>
			{
				var vm = page!.ViewModel;
				int min = int.TryParse( Env( "HACKPDM_SMOKE_MIN_ENTRIES", "1" ), out var m ) ? m : 1;

				// selecting the node in the tree raises SelectionChanged -> ViewModel.LoadEntriesAsync
				var node = directory!.Node;
				directory.EnsureVisible( page.GetOdooDirectoryTree() );

				var master = vm.Entries;
				await WaitUntil( () => page.LastSelectedNode == node, "tree selection applied" );
				await WaitUntil( () => master.Count >= min && page.TreeSelectionTask is { IsCompleted: true },
					$">= {min} entries listed", () => $"{master.Count} listed" );
				await WaitStable( () => master.Count );
				// RestartEntries / SearchOdoo / the entry locator wait on this flag
				await WaitUntil( () => vm.IsListLoaded, "IsListLoaded set after the directory loaded" );

				var grid = page.GetOdooEntryList();
				string statuses = string.Join( " ", master.GroupBy( e => $"{e.Status}/{e.ReprType}" ).OrderBy( g => g.Key ).Select( g => $"{g.Key}={g.Count()}" ) );
				return $"{master.Count} entries [{statuses}] grid rows={( grid.ItemsSource as System.Collections.ICollection )?.Count}; first: {string.Join( ", ", master.Take( 5 ).Select( e => e.Name ) )}";
			} )
			&& ( !IsPerfOnly || await Step( "entries list responsiveness", () => EntriesResponsivenessStepAsync( page!, directory! ) ) && Stop() )
			&& await Step( "select entry (history)", async () =>
			{
				var vm = page!.ViewModel;
				var entry = vm.Entries.FirstOrDefault( e => e.Id is > 0 )
					?? throw new InvalidOperationException( "no entry that exists on the server" );

				page.LowerTabIndex = page.HistoryTabItem;
				page.SelectEntriesForTest( entry );

				await WaitUntil( () => vm.OHistories.Count > 0, $"history rows for {entry.Name}" );
				return $"{entry.Name}: {vm.OHistories.Count} history row(s)";
			} )
			&& await Step( "leave and come back (context kept)", async () =>
			{
				// a new page and view model each visit; the tree, folder, rows, selection and tab come back
				// from the session's FileManagerState without asking the server again
				var before = page!;
				var oldVm = before.ViewModel;
				string? folder = oldVm.LastSelectedNodePath;
				var selected = oldVm.SelectedEntries.FirstOrDefault()
					?? throw new InvalidOperationException( "no entry selected before leaving" );
				EntryRow firstRow = oldVm.Entries[ 0 ];
				var keptTree = AppComposition.FileManagerState.Tree;
				var frame = HackApp.HomePage!.ContentFrame;

				AppComposition.Navigation.NavigateTo( NavigatePageMenu.ProfileManager );
				await WaitUntil( () => frame.Content is ProfileManagerView, "Profile Manager shown" );
				if( !oldVm.IsDisposed )
					throw new InvalidOperationException( "the file manager's view model was not disposed when its page was left" );

				var sw = Stopwatch.StartNew();
				AppComposition.Navigation.NavigateTo( NavigatePageMenu.HackFileManager );
				await WaitUntil( () => frame.Content is HackFileManagerView { IsLoaded: true } p && p != before, "file manager shown again" );
				page = (HackFileManagerView)frame.Content;
				var vm = page.ViewModel;
				if( ReferenceEquals( vm, oldVm ) )
					throw new InvalidOperationException( "the view model was reused instead of made for the new visit" );

				await WaitUntil( () => vm.IsListLoaded && page.LastSelectedNode?.LinkedData.FullPath == folder,
					$"folder {folder} selected again", () => $"selected {page.LastSelectedNode?.LinkedData.FullPath ?? "nothing"}" );
				await WaitUntil( () => vm.SelectedEntries.Any( r => r.Name == selected.Name ),
					$"{selected.Name} selected again" );
				await WaitUntil( () => vm.OHistories.Count > 0, "history tab filled again" );

				if( !ReferenceEquals( AppComposition.FileManagerState.Tree, keptTree ) )
					throw new InvalidOperationException( "the directory tree was fetched again instead of kept" );
				if( !vm.Entries.Any( r => ReferenceEquals( r, firstRow ) ) )
					throw new InvalidOperationException( "the folder's rows were fetched again instead of kept" );
				if( page.LowerTabIndex?.Name != page.HistoryTabItem.Name )
					throw new InvalidOperationException( $"detail tab not restored: {page.LowerTabIndex?.Name}" );

				return $"back in {sw.ElapsedMilliseconds} ms: {folder}, {vm.Entries.Count} kept rows, {selected.Name} selected, history tab";
			} )
			&& await Step( "live file changes (one row, tree badge)", async () =>
			{
				// the file watcher rebuilds just the changed file's row; other folders get a badge
				var vm = page!.ViewModel;
				string listed = PwaPaths.ToAbsolute( vm.LastSelectedNodePath )!;
				Directory.CreateDirectory( listed );
				EntryRow edited = vm.Entries.FirstOrDefault( e => e.Id is > 0 )
					?? throw new InvalidOperationException( "no remote row to edit" );
				List<EntryRow> others = [ .. vm.Entries.Where( e => e != edited ) ];

				// a local copy appears for a remote-only row: that row is rebuilt as local + remote
				await File.WriteAllTextAsync( Path.Combine( listed, edited.Name! ), "changed locally" );
				await WaitUntil( () => vm.Entries.Any( e => e.Name == edited.Name && !ReferenceEquals( e, edited ) && e.ReprType == EntryReprType.Both ),
					$"{edited.Name} rebuilt as a local + remote row",
					() => string.Join( ", ", vm.Entries.Select( e => $"{e.Name}:{e.ReprType}" ) ) );
				if( others.Any( o => !vm.Entries.Contains( o ) ) )
					throw new InvalidOperationException( "other rows were rebuilt too (the whole list reloaded)" );

				// a new file adds a row; deleting it removes the row
				string added = Path.Combine( listed, "smoke-live.txt" );
				await File.WriteAllTextAsync( added, "new" );
				await WaitUntil( () => vm.Entries.Any( e => e.Name == "smoke-live.txt" && e.ReprType == EntryReprType.Local ), "new local row" );
				File.Delete( added );
				await WaitUntil( () => vm.Entries.All( e => e.Name != "smoke-live.txt" ), "deleted file's row removed" );

				// a file in a folder that is not listed: a badge on that folder
				int badges = page.BadgesShown;
				await File.WriteAllTextAsync( Path.Combine( PwaPaths.Vault, "smoke-elsewhere.txt" ), "x" );
				await WaitUntil( () => page.BadgesShown > badges, "a change badge on the root folder" );

				return $"{edited.Name} rebuilt, {others.Count} other rows untouched, added + removed a row, badge shown";
			} )
			&& await Step( "pdm write ops (commit, checkout, get-latest, delete)", () => PdmWriteOperationsStepAsync( page! ) )
			&& await Step( "dependency graph (children, parents, both, zoom)", DependencyGraphStepAsync )
			&& await Step( "capture affected visuals", CaptureAffectedVisualsAsync );
	}

	/// <summary>HACKPDM_SMOKE_PERF=1: stop after measuring the entries list (no write operations, safe on a dev database).</summary>
	private static bool IsPerfOnly
		=> Environment.GetEnvironmentVariable( "HACKPDM_SMOKE_PERF" ) is "1" or "true" or "TRUE" or "True";

	private static bool _stoppedEarly;

	/// <summary>Ends the step chain early; the run still counts as passed.</summary>
	private static bool Stop()
	{
		_stoppedEarly = true;
		return false;
	}

	/// <summary>
	/// How the UI thread copes with a big folder (point HACKPDM_SMOKE_DIRECTORY at one with thousands of entries):
	/// stalls after it is listed, while rows are selected and when it is opened again, plus the rows kept realized.
	/// The grouped list used to realize every row (thousands of containers) and freeze the window for seconds.
	/// </summary>
	private static async Task<string> EntriesResponsivenessStepAsync( HackFileManagerView page, TreeData directory )
	{
		var vm = page.ViewModel;

		// the worst stall in each 100 ms slice, and when the last slice with a visible (> 50 ms) stall ended
		static async Task<(long Max, long LastBusyMs)> Watch( int ms )
		{
			var sw = Stopwatch.StartNew();
			long max = 0, lastBusy = 0;
			while( sw.ElapsedMilliseconds < ms )
			{
				Interlocked.Exchange( ref _maxUiStallMs, 0 );
				await Task.Delay( 100 );
				long stall = Interlocked.Read( ref _maxUiStallMs );
				max = Math.Max( max, stall );
				if( stall > 50 )
					lastBusy = sw.ElapsedMilliseconds;
			}
			return (max, lastBusy);
		}

		var settle = await Watch( 3000 );

		int realized = 0;
		var queue = new Queue<DependencyObject>();
		queue.Enqueue( page );
		while( queue.Count > 0 )
		{
			DependencyObject d = queue.Dequeue();
			if( d is Microsoft.UI.Xaml.Controls.Primitives.SelectorItem { DataContext: EntryRow } )
				realized++;
			int count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount( d );
			for( int i = 0; i < count; i++ )
				queue.Enqueue( Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild( d, i ) );
		}

		long selectMax = 0;
		for( int i = 0; i < 5 && i < vm.Entries.Count; i++ )
		{
			var sw = Stopwatch.StartNew();
			page.SelectEntriesForTest( vm.Entries[ i * 7 % vm.Entries.Count ] );
			selectMax = Math.Max( selectMax, sw.ElapsedMilliseconds );
			selectMax = Math.Max( selectMax, ( await Watch( 300 ) ).Max );
		}

		// a picture of the list with a few rows selected (HACKPDM_SMOKE_SCREENSHOT)
		page.SelectEntriesForTest( vm.Entries[ 1 ], vm.Entries[ 2 ], vm.Entries[ 4 ] );
		string shot = await SaveScreenshotAsync( page, "entries" );

		// HACKPDM_SMOKE_A11Y=1: the main pages with accessibility settings changed live (HACKPDM_SMOKE_TEXT_SIZE picks the
		// text size, default Extra large; HACKPDM_SMOKE_A11Y_EXTRAS=0 leaves contrast and row spacing off)
		if( Environment.GetEnvironmentVariable( "HACKPDM_SMOKE_A11Y" ) == "1" )
		{
			TextSize size = Enum.TryParse( Environment.GetEnvironmentVariable( "HACKPDM_SMOKE_TEXT_SIZE" ), out TextSize parsed ) ? parsed : TextSize.ExtraLarge;
			bool extras = Environment.GetEnvironmentVariable( "HACKPDM_SMOKE_A11Y_EXTRAS" ) != "0";
			AccessibilityService.SetTextSize( size );
			AccessibilityService.SetHighContrastText( extras );
			AccessibilityService.SetComfortableRowSpacing( extras );
			await Task.Delay( 600 );
			shot += await SaveScreenshotAsync( page, $"{size}-entries" );
			var frame = HackApp.HomePage!.ContentFrame;
			async Task Page<T>( NavigatePageMenu menu, string name, Action<T>? prepare = null ) where T : UIElement
			{
				AppComposition.Navigation.NavigateTo( menu );
				await WaitUntil( () => frame.Content is T and FrameworkElement { IsLoaded: true }, $"{typeof( T ).Name} shown" );
				prepare?.Invoke( (T)frame.Content );
				await Task.Delay( 600 );
				shot += await SaveScreenshotAsync( (UIElement)frame.Content, $"{size}-{name}" );
			}
			await Page<ApplicationSettingsView>( NavigatePageMenu.Settings, "accessibility-settings",
				p => p.SelectSection( ApplicationSettingsView.AccessibilitySectionKey ) );
			await Page<ApplicationSettingsView>( NavigatePageMenu.Settings, "theme-settings",
				p => p.SelectSection( ApplicationSettingsView.ThemeSectionKey ) );
			await Page<DependencyGraphView>( NavigatePageMenu.DependencyGraph, "graph" );
			await Page<ProfileManagerView>( NavigatePageMenu.ProfileManager, "profile-manager" );
			await Page<HackFileManagerView>( NavigatePageMenu.HackFileManager, "entries-again" );
			AccessibilityService.SetTextSize( TextSize.Medium );
			AccessibilityService.SetHighContrastText( false );
			AccessibilityService.SetComfortableRowSpacing( false );
			return shot;
		}

		// away to the parent folder and back (the rows come from the session cache)
		string reopen = "no parent folder";
		if( directory.Parent is { DirectoryId: > 0 } parent )
		{
			var tree = page.GetOdooDirectoryTree();
			parent.EnsureVisible( tree );
			await WaitUntil( () => page.LastSelectedNode == parent.Node, "parent folder selected" );
			await Watch( 1500 );
			directory.EnsureVisible( tree );
			await WaitUntil( () => page.LastSelectedNode == directory.Node, "folder selected again" );
			var again = await Watch( 3000 );
			reopen = $"max stall {again.Max} ms, busy until +{again.LastBusyMs} ms";
		}

		return $"{vm.Entries.Count} rows ({( vm.IsGroupingEnabled ? "grouped" : "table" )}), {realized} realized; "
			+ $"after open: max stall {settle.Max} ms, busy until +{settle.LastBusyMs} ms; select: max {selectMax} ms; re-open: {reopen}{shot}";
	}

	private static async Task<string> PdmWriteOperationsStepAsync( HackFileManagerView page )
	{
		var vm = page.ViewModel;
		string listed = PwaPaths.ToAbsolute( vm.LastSelectedNodePath )
			?? throw new InvalidOperationException( "no active folder path for PDM write ops" );
		Directory.CreateDirectory( listed );

		string ext = ResolveWritableExtension();
		string smokeName = $"smoke-op-{Guid.NewGuid():N}"[ ..17 ] + $".{ext}";
		string opFile = Path.Combine( listed, smokeName );

		int messageBoxesDismissed = 0;
		MessageBox.TestOpenedCallback = ( box, _ ) =>
		{
			if( box.DefaultButtonForTest is null )
				RecordUnhandled( "MessageBox opened without a default button" );
			messageBoxesDismissed++;
			if( !UiDispatcher.Post( () => box.CloseForTest( DialogResult.OK ) ) )
				box.CloseForTest( DialogResult.OK );
		};

		try
		{
			await File.WriteAllTextAsync( opFile, "smoke write test v1\n" );
			EntryRow? row = null;
			await WaitUntil( () => ( row = vm.Entries.FirstOrDefault( e => e.Name == smokeName ) ) is { ReprType: EntryReprType.Local },
				$"{smokeName} local row detected" );

			page.SelectEntriesForTest( row! );
			await WaitUntil( () => vm.SelectedEntries is [ { } s ] && s.Name == smokeName, $"{smokeName} selected for commit" );
			await vm.CommitSelectedCommand.ExecuteAsync( null );
			await WaitUntil( () => ( row = vm.Entries.FirstOrDefault( e => e.Name == smokeName ) ) is { Id: > 0, LatestId: > 0, Status: FileStatus.Ok },
				$"{smokeName} committed to server",
				() => row is null ? "missing row" : $"id={row.Id} latest={row.LatestId} status={row.Status}" );

			page.SelectEntriesForTest( row! );
			await vm.CheckoutSelectedCommand.ExecuteAsync( null );
			await WaitUntil( () => ( row = vm.Entries.FirstOrDefault( e => e.Name == smokeName ) ) is { Checkout: not null },
				$"{smokeName} checked out" );

			page.SelectEntriesForTest( row! );
			await vm.UndoCheckoutSelectedCommand.ExecuteAsync( null );
			await WaitUntil( () => ( row = vm.Entries.FirstOrDefault( e => e.Name == smokeName ) ) is { Checkout: null },
				$"{smokeName} undo checkout" );

			File.Delete( opFile );
			await WaitUntil( () => ( row = vm.Entries.FirstOrDefault( e => e.Name == smokeName ) ) is { ReprType: EntryReprType.Remote, Status: FileStatus.Ro },
				$"{smokeName} became remote-only after local delete" );

			page.SelectEntriesForTest( row! );
			await vm.GetLatestSelectedCommand.ExecuteAsync( null );
			await WaitUntil( () => File.Exists( opFile )
					&& ( row = vm.Entries.FirstOrDefault( e => e.Name == smokeName ) ) is { ReprType: EntryReprType.Both, Status: FileStatus.Ok },
				$"{smokeName} downloaded via get-latest" );

			page.SelectEntriesForTest( row! );
			await vm.LogicalDeleteSelectedCommand.ExecuteAsync( null );
			await WaitUntil( () => vm.Entries.All( e => e.Name != smokeName ),
				$"{smokeName} logically deleted" );

			if( messageBoxesDismissed == 0 )
				throw new InvalidOperationException( "Expected completion MessageBox was never displayed" );

			return $"{smokeName}: commit -> checkout -> undo-checkout -> get-latest -> logical-delete ({messageBoxesDismissed} dialog(s))";
		}
		finally
		{
			MessageBox.TestOpenedCallback = null;
			try { if( File.Exists( opFile ) ) File.Delete( opFile ); } catch { }
		}
	}

	private static string ResolveWritableExtension()
	{
		var odoo = OdooDefaults.Instance;
		if( odoo.RestrictTypes != true || odoo.ExtToType.ContainsKey( "txt" ) || odoo.ExtToType.ContainsKey( ".txt" ) )
			return "txt";
		foreach( var t in odoo.HpTypes ?? [] )
		{
			string ext = ( t.file_ext ?? "" ).Trim().TrimStart( '.' ).ToLowerInvariant();
			if( ext.Length > 0 && !HackPDM.Core.SolidWorks.SwDocumentTypes.IsSolidWorksExtension( ext ) )
				return ext;
		}
		return "txt";
	}

	private static async Task<string> CaptureAffectedVisualsAsync()
	{
		if( Environment.GetEnvironmentVariable( ThemeService.SmokeThemeVariable ) is { Length: > 0 } )
			return "skipped (theme matrix run)";

		var frame = HackApp.HomePage!.ContentFrame;
		List<string> saved = [];

		AppComposition.Navigation.NavigateTo( NavigatePageMenu.HackFileManager );
		await WaitUntil( () => frame.Content is HackFileManagerView { IsLoaded: true } fm && fm.ViewModel.IsListLoaded, "HackFileManager shown with entries" );
		var fmPage = (HackFileManagerView)frame.Content;
		await Task.Delay( 200 );
		saved.Add( await SaveScreenshotAsync( (UIElement)HackApp.Window!.Content!, "shell-nav" ) );
		saved.Add( await SaveScreenshotAsync( fmPage, "file-manager" ) );
		fmPage.ApplyLayoutPresetForTest( WorkspaceLayoutPreset.RightInspector );
		await Task.Delay( 200 );
		saved.Add( await SaveScreenshotAsync( fmPage, "file-manager-docked" ) );
		fmPage.ApplyLayoutPresetForTest( WorkspaceLayoutPreset.Balanced );
		await Task.Delay( 150 );
		fmPage.ShowTopTab( changes: true );
		await Task.Delay( 200 );
		saved.Add( await SaveScreenshotAsync( fmPage, "file-manager-changes" ) );
		fmPage.ShowTopTab( changes: false );

		// Capture File Manager active loading overlays (determinate hashing progress + tree overlay)
		fmPage.ViewModel.TreeLoadingStatus = "Syncing local workspace folders…";
		fmPage.ViewModel.IsTreeLoading = true;
		fmPage.ViewModel.EntriesLoadingStatus = "Comparing local files (640 / 1,280)…";
		fmPage.ViewModel.IsEntriesProgressIndeterminate = false;
		fmPage.ViewModel.EntriesLoadingPercent = 50;
		fmPage.ViewModel.IsEntriesLoading = true;
		await Task.Delay( 150 );
		saved.Add( await SaveScreenshotAsync( fmPage, "file-manager-loading" ) );
		fmPage.ViewModel.IsEntriesLoading = false;
		fmPage.ViewModel.IsTreeLoading = false;

		var (typesPage, typesWindow) = await WindowHelper.CreateWindowAndPageAsync<OdooFileTypeManagerView>( presetName: WindowHelper.Presets.OdooFileTypeManagerView );
		typesPage.StoreWindowInstance( typesWindow );
		await WaitUntil( () => typesPage.IsLoaded, "OdooFileTypeManagerView shown" );
		await Task.Delay( 200 );
		saved.Add( await SaveScreenshotAsync( typesPage, "file-types" ) );
		typesWindow.Close();

		AppComposition.Navigation.NavigateTo( NavigatePageMenu.ProfileManager );
		await WaitUntil( () => frame.Content is ProfileManagerView { IsLoaded: true }, "ProfileManager shown" );
		var pmPage = (ProfileManagerView)frame.Content;
		pmPage.ViewModel.CheckStatusCommand.Execute( null );
		await pmPage.ViewModel.TestConnectionCommand.ExecuteAsync( null );
		if( !pmPage.ViewModel.OStatus.Any( m => m.Category == ProfileStatusCategory.Login )
			|| !pmPage.ViewModel.OStatus.Any( m => m.Category == ProfileStatusCategory.Connection )
			|| !pmPage.ViewModel.OStatus.Any( m => m.Category == ProfileStatusCategory.Configuration )
			|| !pmPage.ViewModel.OStatus.Any( m => m.Category == ProfileStatusCategory.Settings ) )
			throw new InvalidOperationException( "ProfileManager missing expected Login/Connection/Configuration/Settings status messages" );

		// Exercise area filter round-trip and restore All Areas before capturing visual
		pmPage.ViewModel.SelectedCategoryFilterIndex = 2;
		await WaitUntil( () => pmPage.ViewModel.FilteredStatus.All( m => m.Category == ProfileStatusCategory.Connection ) && pmPage.ViewModel.FilteredStatus.Count > 0, "ProfileManager Connection filter applied" );
		pmPage.ViewModel.SelectedCategoryFilterIndex = 0;

		await Task.Delay( 200 );
		saved.Add( await SaveScreenshotAsync( pmPage, "profile-manager" ) );

		pmPage.ViewModel.LoginStatusText = "Loading workspace metadata (nodes, users, types, settings)…";
		pmPage.ViewModel.IsLoggingIn = true;
		await Task.Delay( 150 );
		saved.Add( await SaveScreenshotAsync( pmPage, "profile-manager-loading" ) );
		pmPage.ViewModel.IsLoggingIn = false;
		pmPage.ViewModel.LoginStatusText = string.Empty;

		AppComposition.Navigation.NavigateTo( NavigatePageMenu.Configuration );
		await WaitUntil( () => frame.Content is ConfigurationView { IsLoaded: true }, "ConfigurationView shown" );
		await Task.Delay( 200 );
		saved.Add( await SaveScreenshotAsync( (UIElement)frame.Content, "configuration" ) );

		AppComposition.Navigation.NavigateTo( NavigatePageMenu.Settings );
		await WaitUntil( () => frame.Content is ApplicationSettingsView { IsLoaded: true }, "ApplicationSettingsView shown" );
		var settingsPage = (ApplicationSettingsView)frame.Content;
		settingsPage.SelectSection( "Theme" );
		await Task.Delay( 100 );
		settingsPage.SelectSection( "About" );
		await Task.Delay( 100 );
		settingsPage.SelectSection( "Status" );
		await Task.Delay( 250 );
		saved.Add( await SaveScreenshotAsync( settingsPage, "status-settings" ) );
		settingsPage.SelectSection( ApplicationSettingsView.AccessibilitySectionKey );
		await Task.Delay( 250 );
		saved.Add( await SaveScreenshotAsync( settingsPage, "accessibility-settings" ) );

		// Exercise Graph -> FileManager locate navigation
		AppComposition.Navigation.NavigateTo( NavigatePageMenu.DependencyGraph );
		await WaitUntil( () => frame.Content is DependencyGraphView { IsLoaded: true }, "DependencyGraph shown for locate" );
		await UiDispatcher.YieldSliceAsync();
		await AppComposition.LocateInFileManagerAsync( PwaPaths.Segments( @"Projects\Assembly" ), "bolt.sldprt" );
		await WaitUntil( () => frame.Content is HackFileManagerView { IsLoaded: true } locatedFm
				&& locatedFm.ViewModel.IsListLoaded
				&& locatedFm.ViewModel.SelectedEntries.Any( e => string.Equals( e.Name, "bolt.sldprt", StringComparison.OrdinalIgnoreCase ) ),
			"Graph locate navigated to HackFileManager and selected bolt.sldprt" );

		// Populate representative statuses + metrics, and test docked + detached Status Log & Search Vault extensions
		var statusVm = AppComposition.StatusLog;
		statusVm.AutoClose = false;
		statusVm.ResetProgress( 5 );
		statusVm.AddLog( new( ) { Status = StatusMessage.PROCESSING, Message = "Downloading latest version: Projects\\Parts\\bracket.txt" } );
		statusVm.AddLog( new( ) { Status = StatusMessage.SUCCESS, Message = "Committed 2 file(s) to Projects\\Assembly" } );
		statusVm.AddLog( new( ) { Status = StatusMessage.INFO, Message = "Found 5 entries in Projects\\Assembly" } );
		statusVm.AddLog( new( ) { Status = StatusMessage.WARNING, Message = "Kept local changes to Projects\\Parts\\plate.txt" } );
		statusVm.AddLog( new( ) { Status = StatusMessage.ERROR, Message = "Checksum mismatch downloading Projects\\Parts\\nut.sldprt" } );
		statusVm.Advance( 3, 1 );
		statusVm.AddDownloadedBytes( 1_572_864 );
		statusVm.AddUploadedBytes( 524_288 );

		var dialogs = (DialogService)AppComposition.Dialogs;
		dialogs.SetStatusMinimalMode( false );
		dialogs.SetSearchMinimalMode( false );
		dialogs.ShowStatusWindow();
		await UiDispatcher.YieldSliceAsync();
		dialogs.ShowSearchWindow();
		await WaitUntil(
			() => dialogs.CurrentStatusPage is { IsLoaded: true }
				&& dialogs.CurrentSearchPage is { IsLoaded: true }
				&& HackApp.HomePage is { IsStatusDrawerOpen: true, IsSearchDrawerOpen: true },
			"Docked StatusDialogView and SearchOdooView shown in HomeView" );
		var statusPage = dialogs.CurrentStatusPage!;
		var searchPage = dialogs.CurrentSearchPage!;

		// Exercise Search query + Locate to FileManager navigation
		searchPage.ViewModel.FileName = "arm.sldasm";
		await searchPage.ViewModel.SearchCommand.ExecuteAsync( null );
		SearchRow armMatch = searchPage.ViewModel.SearchResultsList.FirstOrDefault(
				r => string.Equals( r.Name, "arm.sldasm", StringComparison.OrdinalIgnoreCase )
					&& ( r.Directory?.Contains( "Assembly", StringComparison.OrdinalIgnoreCase ) ?? false ) )
			?? searchPage.ViewModel.SearchResultsList.FirstOrDefault( r => string.Equals( r.Name, "arm.sldasm", StringComparison.OrdinalIgnoreCase ) )
			?? throw new InvalidOperationException( "Search did not return arm.sldasm" );
		searchPage.ViewModel.LocateCommand.Execute( armMatch );
		await WaitUntil( () => frame.Content is HackFileManagerView { IsLoaded: true } locatedSearchFm
				&& locatedSearchFm.ViewModel.IsListLoaded
				&& locatedSearchFm.ViewModel.SelectedEntries.Any( e => string.Equals( e.Name, "arm.sldasm", StringComparison.OrdinalIgnoreCase ) ),
			"Search locate selected arm.sldasm in HackFileManager" );

		searchPage.ViewModel.FileName = string.Empty;
		await searchPage.ViewModel.SearchCommand.ExecuteAsync( null );
		await Task.Delay( 250 );
		saved.Add( await SaveScreenshotAsync( (UIElement)HackApp.Window!.Content!, "shell-docked-extensions" ) );

		// Switch both extensions to Minimal mode, verify category counts + Error hover popup, and capture visual
		dialogs.SetSearchMinimalMode( true );
		dialogs.SetStatusMinimalMode( true );
		await WaitUntil(
			() => statusPage.IsMinimalMode
				&& searchPage.IsMinimalMode
				&& statusVm.OStatus.Count >= 1
				&& statusVm.InfoCount >= 1
				&& statusVm.WarningCount >= 1
				&& statusVm.ErrorCount >= 1,
			"Minimal Search and Status categories shown" );
		await Task.Delay( 200 );
		statusPage.OpenHoverPopupForTest( StatusMessage.ERROR );
		await Task.Delay( 150 );
		saved.Add( await SaveScreenshotAsync( (UIElement)HackApp.Window!.Content!, "shell-minimal-extensions" ) );

		// Clicking the hover popup opens the full Status Dialog; opening full Search restores full Search view
		statusPage.ClickHoverPopupForTest();
		dialogs.ShowFullSearchWindow();
		await WaitUntil( () => !statusPage.IsMinimalMode && !searchPage.IsMinimalMode, "Full Status and Search restored from minimal mode" );

		// Detach Status Log into its own window, capture screenshot, exercise minimal-detach -> re-dock cleanly, then close
		await dialogs.DetachStatusWindowAsync();
		await WaitUntil( () => statusPage.ParentWindow is not null && statusPage.IsLoaded, "StatusDialogView detached" );
		await Task.Delay( 200 );
		saved.Add( await SaveScreenshotAsync( statusPage, "status-dialog" ) );
		dialogs.SetStatusMinimalMode( true );
		await WaitUntil( () => statusPage.IsMinimalMode, "Detached StatusDialogView switched to minimal mode" );
		statusPage.OpenHoverPopupForTest( StatusMessage.WARNING );
		await Task.Delay( 100 );
		dialogs.DockStatusWindow();
		await WaitUntil( () => HackApp.HomePage is { IsStatusDrawerOpen: true } && statusPage.ParentWindow is null && statusPage.IsLoaded, "StatusDialogView re-docked" );
		dialogs.SetStatusMinimalMode( false );
		dialogs.CloseStatusWindow();
		await WaitUntil( () => HackApp.HomePage is { IsStatusDrawerOpen: false }, "StatusDialogView closed" );

		// Detach Search Vault into its own window, capture screenshot, re-dock back into HomeView, then close
		await dialogs.DetachSearchWindowAsync();
		await WaitUntil( () => dialogs.CurrentSearchPage is { IsLoaded: true }, "SearchOdooView detached" );
		await Task.Delay( 200 );
		saved.Add( await SaveScreenshotAsync( searchPage, "search" ) );
		dialogs.DockSearchWindow();
		await WaitUntil( () => HackApp.HomePage is { IsSearchDrawerOpen: true } && searchPage.IsLoaded, "SearchOdooView re-docked" );
		dialogs.CloseSearchWindow();
		await WaitUntil( () => HackApp.HomePage is { IsSearchDrawerOpen: false }, "SearchOdooView closed" );

		AppComposition.Session.IsLoggedIn = false;
		AppComposition.Navigation.NavigateTo( NavigatePageMenu.HackFileManager );
		await WaitUntil( () => frame.Content is NotLoggedInView { IsLoaded: true }, "NotLoggedInView shown" );
		saved.Add( await SaveScreenshotAsync( (UIElement)frame.Content, "not-logged-in" ) );

		return $"ui checks + locate + status/search panels passed{string.Join( "", saved )}";
	}

	/// <summary>
	/// The dependency graph page on the seeded Projects\Assembly folder:
	/// frame.slddrw -> frame.sldasm -> arm.sldasm -> bolt.sldprt, plate.sldprt; frame.sldasm -> bolt.sldprt.
	/// </summary>
	private static async Task<string> DependencyGraphStepAsync()
	{
		AppComposition.Navigation.NavigateTo( NavigatePageMenu.DependencyGraph );
		var frame = HackApp.HomePage!.ContentFrame;
		await WaitUntil( () => frame.Content is DependencyGraphView { IsLoaded: true }, "dependency graph page loaded",
			() => $"frame shows {frame.Content?.GetType().Name ?? "nothing"}" );
		var page = (DependencyGraphView)frame.Content;
		var graph = page.GraphView;

		TreeData? folder = null;
		await WaitUntil( () => ( folder = Flatten( page.Folders.RootNodes.Select( n => n.LinkedData ) )
			.FirstOrDefault( d => d.Name == "Assembly" ) ) is not null, "Assembly folder in the tree" );
		await page.OpenFolderAsync( folder!.Node! );
		await WaitUntil( () => page.Entries.Count == 5, "5 files listed in Assembly",
			() => string.Join( ", ", page.Entries.Select( e => e.Name ) ) );

		HashSet<string> Shown() => [ .. graph.Layout.Nodes.Select( n => n.Node.Name ) ];
		string Dump() => $"[{string.Join( ", ", graph.Layout.Nodes.Select( n => $"{n.Node.Name}@{n.Layer}" ) )}]";
		double X( string name ) => graph.Layout.Nodes.First( n => n.Node.Name == name ).X;
		async Task Expect( string what, params string[] names )
		{
			await WaitUntil( () => Shown().SetEquals( names ) && page.PendingLoad is { IsCompleted: true }, what, Dump );
			await WaitStable( () => graph.Layout.Nodes.Count + page.Roots.Count * 1000 );
			if( !Shown().SetEquals( names ) )
				throw new InvalidOperationException( $"{what}: shows {Dump()}" );
		}

		// children (the default): the selected file leftmost
		page.SelectEntries( "frame.sldasm" );
		await Expect( "children of frame.sldasm", "frame.sldasm", "arm.sldasm", "bolt.sldprt", "plate.sldprt" );
		if( graph.Layout.Nodes.Any( n => n.Node.Name != "frame.sldasm" && n.X <= X( "frame.sldasm" ) ) )
			throw new InvalidOperationException( $"frame.sldasm is not leftmost: {Dump()}" );
		if( X( "bolt.sldprt" ) <= X( "arm.sldasm" ) )
			throw new InvalidOperationException( $"bolt is not right of arm (it is used through arm): {Dump()}" );
		if( graph.Layout.Edges.Count != 4 )
			throw new InvalidOperationException( $"expected 4 links, got {graph.Layout.Edges.Count}" );

		// parents: the selected file rightmost
		page.SetDirection( GraphDirection.Parents );
		page.SelectEntries( "bolt.sldprt" );
		await Expect( "parents of bolt.sldprt", "bolt.sldprt", "arm.sldasm", "frame.sldasm", "frame.slddrw" );
		if( graph.Layout.Nodes.Any( n => n.Node.Name != "bolt.sldprt" && n.X >= X( "bolt.sldprt" ) ) )
			throw new InvalidOperationException( $"bolt.sldprt is not rightmost: {Dump()}" );

		// both: the selected file in the middle
		page.SetDirection( GraphDirection.Both );
		page.SelectEntries( "arm.sldasm" );
		await Expect( "both around arm.sldasm", "arm.sldasm", "frame.sldasm", "frame.slddrw", "bolt.sldprt", "plate.sldprt" );
		if( !( X( "frame.sldasm" ) < X( "arm.sldasm" ) && X( "arm.sldasm" ) < X( "plate.sldprt" ) ) )
			throw new InvalidOperationException( $"arm.sldasm is not in the middle: {Dump()}" );

		// several files at once
		page.SetDirection( GraphDirection.Children );
		page.SetSelectAll( true );
		await WaitUntil( () => page.Roots.Count == 5 && page.PendingLoad is { IsCompleted: true }, "all 5 files as roots",
			() => $"{page.Roots.Count} roots" );

		// zoom and pan
		page.SelectEntries( "frame.slddrw" );
		await Expect( "children of frame.slddrw", "frame.slddrw", "frame.sldasm", "arm.sldasm", "bolt.sldprt", "plate.sldprt" );
		var before = graph.View;
		graph.ZoomBy( 2 );
		graph.PanBy( 30, -20 );
		var after = graph.View;
		if( Math.Abs( after.Zoom - Math.Min( before.Zoom * 2, NodeGraphView.MaxZoom ) ) > 1e-6 )
			throw new InvalidOperationException( $"zoom {before.Zoom} -> {after.Zoom}" );
		graph.Fit();
		if( Math.Abs( graph.View.Zoom - before.Zoom ) > 1e-6 )
			throw new InvalidOperationException( $"fit gave {graph.View.Zoom}, first fit was {before.Zoom}" );

		var sizes = graph.Layout.Nodes.OrderBy( n => n.Node.Size ).Select( n => n.Width ).ToList();
		if( !sizes.SequenceEqual( sizes.Order() ) || sizes[ 0 ] >= sizes[ ^1 ] )
			throw new InvalidOperationException( "boxes do not grow with the file size" );

		// clicking a box opens its details: an info card and the file manager's tables
		int frameAsm = graph.Layout.Nodes.First( n => n.Node.Name == "frame.sldasm" ).Node.Id;
		page.ShowDetailTab( "History" );
		graph.SelectNode( frameAsm );
		await WaitUntil( () => page.DetailsOpen && page.HistoryRows.Count == 1, "details of frame.sldasm with 1 history row",
			() => $"open={page.DetailsOpen} history={page.HistoryRows.Count}" );
		string card = page.DetailsText;
		foreach( string expected in new[] { "frame.sldasm", "SolidWorks assembly", "1 version", "Not checked out", @"root\Projects\Assembly", "2 files: arm.sldasm, bolt.sldprt", "frame.slddrw" } )
			if( !card.Contains( expected ) )
				throw new InvalidOperationException( $"info card lacks '{expected}': {card}" );
		page.ShowDetailTab( "Dependents" );
		await WaitUntil( () => page.ChildRows.Count == 2, "Dependents table: arm and bolt", () => $"{page.ChildRows.Count} rows" );
		page.ShowDetailTab( "Where Used" );
		await WaitUntil( () => page.ParentRows.Count == 1, "Where Used table: frame.slddrw", () => $"{page.ParentRows.Count} rows" );
		page.ShowDetailTab( "History" );
		await WaitUntil( () => page.HistoryRows.Count == 1, "History table again" );

		// the seeded files have no preview image: the card says so once the server answered
		await WaitUntil( () => page.DetailsText.StartsWith( "no preview" ), "preview looked up", () => page.DetailsText );

		string shot = await SaveScreenshotAsync( page );

		// themes: the app's colors and shapes, with the open details kept
		shot += await ThemeChecksAsync( page, frameAsm );

		graph.SelectNode( frameAsm );
		page.CloseDetailsForTest();
		if( page.DetailsOpen )
			throw new InvalidOperationException( "details did not close" );
		return $"children/parents/both laid out, 5 roots with select all, zoom {before.Zoom:0.00}->{after.Zoom:0.00}, details card + tables{shot}";
	}

	/// <summary>
	/// The theme presets. Normally: switched live (not saved) from Dark / Default: Navy blue recolors the running app,
	/// Light previews until a restart, every style redraws the graph and recolors the panels; then back to Dark / Default.
	/// With HACKPDM_SMOKE_THEME ("Palette:Form") the app started in that preset: what only startup sets is checked
	/// (base theme, density, corners, recolored brushes) and the graph, file manager and settings are pictured.
	/// </summary>
	private static async Task<string> ThemeChecksAsync( DependencyGraphView page, int fileId )
	{
		var theme = AppComposition.Theme;
		var graph = page.GraphView;
		var resources = Application.Current.Resources;
		var root = (FrameworkElement)HackApp.Window!.Content!;
		uint Argb( string key ) => ( (Microsoft.UI.Xaml.Media.SolidColorBrush)resources[ key ] ).Color is var c
			? (uint)c.A << 24 | (uint)c.R << 16 | (uint)c.G << 8 | c.B : 0;
		void Check( bool ok, string what )
		{
			if( !ok )
				throw new InvalidOperationException( $"{theme.Palette} + {theme.Form}: {what}" );
		}
		void CheckColors( AppPalette p, AppForm f )
		{
			foreach( var (key, argb) in p.Brushes )
				Check( Argb( key ) == argb, $"{key} is {Argb( key ):X8}, the preset says {argb:X8}" );
			Check( Argb( ThemeService.PanelStrokeKey ) == ThemePresets.PanelStroke( p, f ), "panel border color" );
		}

		string? startup = Environment.GetEnvironmentVariable( ThemeService.SmokeThemeVariable );
		if( startup is { Length: > 0 } )
		{
			AppPalette p = ThemePresets.Palette( theme.Palette );
			AppForm f = ThemePresets.Form( theme.Form );
			Check( $"{theme.Palette}:{theme.Form}" == startup, $"started as {theme.Palette}:{theme.Form}, asked for {startup}" );
			Check( Application.Current.RequestedTheme == ( p.IsDark ? ApplicationTheme.Dark : ApplicationTheme.Light ), "base theme" );
			Check( ThemeService.IsCompactDensity( resources ) == f.CompactDensity, $"compact density should be {f.CompactDensity}" );
			Check( ( (CornerRadius)resources[ ThemeService.PanelCornerKey ] ).TopLeft == f.PanelCornerRadius, "panel corners" );
			Check( ( (CornerRadius)resources[ "ControlCornerRadius" ] ).TopLeft == f.ControlCornerRadius, "control corners" );
			Check( !theme.NeedsRestart && !theme.StyleNeedsRestart, "a restart asked for right after starting" );
			CheckColors( p, f );
			Check( graph.Theme == theme.GraphTheme, "graph colors" );

			string tag = startup.Replace( ':', '-' ).ToLowerInvariant();
			string shots = await SaveScreenshotAsync( root, $"{tag}-graph" );
			var frame = HackApp.HomePage!.ContentFrame;
			AppComposition.Navigation.NavigateTo( NavigatePageMenu.HackFileManager );
			await WaitUntil( () => frame.Content is HackFileManagerView { IsLoaded: true } fm && fm.ViewModel.IsListLoaded, "file manager shown" );
			shots += await SaveScreenshotAsync( root, $"{tag}-files" );
			AppComposition.Navigation.NavigateTo( NavigatePageMenu.Settings );
			await WaitUntil( () => frame.Content is ApplicationSettingsView { IsLoaded: true }, "settings shown" );
			await Task.Delay( 1000 );
			shots += await SaveScreenshotAsync( root, $"{tag}-settings" );
			return $"; started as {startup}: density, corners, colors as the preset{shots}";
		}

		PaletteName startPalette = theme.Palette;
		FormName startForm = theme.Form;
		GraphTheme startGraphTheme = theme.GraphTheme;
		uint startPage = Argb( "ApplicationPageBackgroundThemeBrush" );
		List<string> seen = [];
		foreach( var (palette, form) in new[] { (PaletteName.NavyBlue, FormName.Fancy), (PaletteName.Light, FormName.Modern), (PaletteName.Dark, FormName.Compact) } )
		{
			theme.SetPalette( palette );
			theme.SetForm( form );
			AppPalette p = ThemePresets.Palette( palette );
			AppForm f = ThemePresets.Form( form );
			await WaitUntil( () => graph.Theme == theme.GraphTheme && graph.Layout.Nodes.Count == 5, $"{palette} + {form} graph drawn",
				() => $"{graph.Theme.Palette.Name} + {graph.Theme.Form.Name}, {graph.Layout.Nodes.Count} boxes" );
			Check( graph.SelectedNode?.Id == fileId && page.DetailsOpen, "the clicked file's details were lost" );
			var box = graph.Layout.Find( fileId )!;
			Check( Math.Abs( box.Width - GraphLayout.BoxSize( box.Node.Size, graph.Theme.Form.Layout ).Width ) < 0.01, "graph box size" );
			bool live = p.IsDark == ( ThemeService.StartupIsDark ?? ( Application.Current.RequestedTheme == ApplicationTheme.Dark ) );
			Check( theme.NeedsRestart != live, live ? "asks for a restart" : "should ask for a restart (other base theme)" );
			if( live )
				CheckColors( p, f );
			else
				Check( Argb( ThemeService.PanelStrokeKey ) == ThemePresets.PanelStroke( p, f ), "panel border color" );
			Check( root.RequestedTheme == ( p.IsDark ? ElementTheme.Dark : ElementTheme.Light ), "window preview theme" );
			Check( theme.StyleNeedsRestart, "a style switch should ask for a restart (controls)" );
			seen.Add( $"{palette}+{form}{( live ? " live" : " preview" )}" + await SaveScreenshotAsync( root, $"live-{palette}-{form}".ToLowerInvariant() ) );
		}
		theme.SetPalette( startPalette );
		theme.SetForm( startForm );
		await WaitUntil( () => graph.Theme == startGraphTheme, $"back to {startPalette} + {startForm}" );
		Check( Argb( "ApplicationPageBackgroundThemeBrush" ) == startPage, "startup colors not restored" );
		Check( !theme.NeedsRestart && !theme.StyleNeedsRestart, "still asks for a restart after switching back" );
		return "; themes: " + string.Join( ", ", seen );
	}

	/// <summary>Saves <paramref name="element"/> as a PNG to HACKPDM_SMOKE_SCREENSHOT, if set; says where (or why not).</summary>
	private static async Task<string> SaveScreenshotAsync( UIElement element, string? suffix = null )
	{
		string? path = Environment.GetEnvironmentVariable( "HACKPDM_SMOKE_SCREENSHOT" );
		if( path is not { Length: > 0 } )
			return "";
		if( suffix is not null )
			path = Path.Combine( Path.GetDirectoryName( path ) ?? "", $"{Path.GetFileNameWithoutExtension( path )}-{suffix}{Path.GetExtension( path )}" );
		try
		{
			await Task.Delay( 300 );
			await UiDispatcher.YieldSliceAsync();
			var bitmap = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
			await bitmap.RenderAsync( element );
			await UiDispatcher.YieldSliceAsync();
			var pixels = await bitmap.GetPixelsAsync();
			await UiDispatcher.YieldSliceAsync();
			byte[] bgra = System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.ToArray( pixels );
			int width = bitmap.PixelWidth;
			int height = bitmap.PixelHeight;
			await Task.Run( async () =>
			{
				Directory.CreateDirectory( Path.GetDirectoryName( Path.GetFullPath( path ) )! );
				byte[] png = HackPDM.Core.Automation.PngEncoder.FromBgra( bgra, width, height );
				await File.WriteAllBytesAsync( path, png );
			} );
			return $"; screenshot {width}x{height} at {path}";
		}
		catch( Exception e )
		{
			return $"; no screenshot: {e.GetType().Name}: {e.Message}";
		}
	}

	// ------------------------------------------------------------------ helpers

	private static IEnumerable<TreeData> Flatten( IEnumerable<TreeData> nodes )
	{
		foreach( var node in nodes )
		{
			yield return node;
			foreach( var child in Flatten( node.Node?.Children.Select( c => c.LinkedData ) ?? [] ) )
				yield return child;
		}
	}

	private static async Task WaitUntil( Func<bool> condition, string what, Func<string>? detail = null )
	{
		var sw = Stopwatch.StartNew();
		while( !condition() )
		{
			if( sw.Elapsed > StepTimeout )
				throw new TimeoutException( $"timed out waiting for {what}{( detail is null ? "" : $" ({detail()})" )}" );
			await Task.Delay( 100 );
		}
	}

	private static async Task WaitStable( Func<int> value, int quietMs = 750 )
	{
		int last = value();
		var quiet = Stopwatch.StartNew();
		var total = Stopwatch.StartNew();
		while( quiet.ElapsedMilliseconds < quietMs && total.Elapsed < StepTimeout )
		{
			await Task.Delay( 100 );
			int now = value();
			if( now != last )
			{
				last = now;
				quiet.Restart();
			}
		}
	}

	private static async Task<bool> Step( string name, Func<Task<string>> body )
	{
		var sw = Stopwatch.StartNew();
		Interlocked.Exchange( ref _maxUiStallMs, 0 );
		try
		{
			string detail = await body();
			long stall = Interlocked.Read( ref _maxUiStallMs );
			RecordStep( new( name, true, sw.ElapsedMilliseconds, stall, detail ) );
			Log( $"PASS {name} ({sw.ElapsedMilliseconds} ms, max UI stall {stall} ms): {detail}" );
			return !HasUnhandled();
		}
		catch( Exception ex )
		{
			long stall = Interlocked.Read( ref _maxUiStallMs );
			RecordStep( new( name, false, sw.ElapsedMilliseconds, stall, ex.Message ) );
			Log( $"FAIL {name} ({sw.ElapsedMilliseconds} ms, max UI stall {stall} ms): {ex}" );
			return false;
		}
	}

	private static long _maxUiStallMs;

	/// <summary>
	/// Measures UI responsiveness: every 16 ms a background loop posts a no-op to the UI
	/// dispatcher and records how long it waited to run. The worst wait during a step is
	/// the longest time the UI thread was blocked (a frozen window from the user's view).
	/// </summary>
	private static void StartUiStallProbe()
		=> _ = Task.Run( async () =>
		{
			while( Volatile.Read( ref _finished ) == 0 )
			{
				var sw = Stopwatch.StartNew();
				var ran = new TaskCompletionSource( TaskCreationOptions.RunContinuationsAsynchronously );
				if( !UiDispatcher.Post( () => ran.TrySetResult() ) )
					return;
				await ran.Task;
				long waited = sw.ElapsedMilliseconds;
				long current;
				while( waited > ( current = Interlocked.Read( ref _maxUiStallMs ) )
					&& Interlocked.CompareExchange( ref _maxUiStallMs, waited, current ) != current ) { }
				await Task.Delay( 16 );
			}
		} );

	private static void Log( string message )
	{
		Console.WriteLine( $"[smoke {_total.Elapsed:mm\\:ss\\.fff}] {message}" );
		Console.Out.Flush();
	}

	private static void Finish( int exitCode )
	{
		if( Interlocked.Exchange( ref _finished, 1 ) == 1 )
			return;

		string path = Env( "HACKPDM_SMOKE_REPORT", Path.Combine( Environment.CurrentDirectory, "smoke-report.json" ) );
		try
		{
			List<StepResult> stepsSnapshot;
			List<string> unhandledSnapshot;
			lock( _reportLock )
			{
				stepsSnapshot = [ .. _steps ];
				unhandledSnapshot = [ .. _unhandled ];
			}
			string? parent = Path.GetDirectoryName( Path.GetFullPath( path ) );
			if( !string.IsNullOrEmpty( parent ) )
				Directory.CreateDirectory( parent );
			using( FileStream fs = File.Create( path ) )
			using( Utf8JsonWriter writer = new( fs, new JsonWriterOptions { Indented = true } ) )
			{
				writer.WriteStartObject();
				writer.WriteBoolean( "passed", exitCode == 0 );
				writer.WriteNumber( "exitCode", exitCode );
				writer.WriteNumber( "totalMs", _total.ElapsedMilliseconds );

				writer.WriteStartArray( "steps" );
				foreach( StepResult step in stepsSnapshot )
				{
					writer.WriteStartObject();
					writer.WriteString( nameof( StepResult.Name ), step.Name );
					writer.WriteBoolean( nameof( StepResult.Passed ), step.Passed );
					writer.WriteNumber( nameof( StepResult.DurationMs ), step.DurationMs );
					writer.WriteNumber( nameof( StepResult.MaxUiStallMs ), step.MaxUiStallMs );
					writer.WriteString( nameof( StepResult.Detail ), step.Detail );
					writer.WriteEndObject();
				}
				writer.WriteEndArray();

				writer.WriteStartArray( "unhandledExceptions" );
				foreach( string unhandled in unhandledSnapshot )
					writer.WriteStringValue( unhandled );
				writer.WriteEndArray();

				writer.WriteEndObject();
			}
			Log( $"report written to {path}" );
		}
		catch( Exception ex )
		{
			Log( $"could not write report: {ex.Message}" );
		}
		Log( exitCode == 0 ? "SMOKE TEST PASSED" : $"SMOKE TEST FAILED (exit {exitCode})" );
		Environment.Exit( exitCode );
	}

	private sealed record StepResult( string Name, bool Passed, long DurationMs, long MaxUiStallMs, string Detail );
}
