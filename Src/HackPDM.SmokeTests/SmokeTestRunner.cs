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
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace HackPDM.SmokeTests;

/// <summary>
/// End-to-end smoke test of the real client against a live Odoo server (HACKPDM_SMOKE_TEST=1).
/// Walks login, file manager, directory tree, entries, history, context retention, live watcher,
/// PDM write ops, dependency graph, themes, and visuals. Exits 0 on pass, 1 on fail, 2 on timeout.
/// </summary>
internal static class SmokeTestRunner
{
	private sealed class RunContext
	{
		public HackFileManagerView? Page { get; set; }
		public TreeData? Directory { get; set; }
	}

	private sealed record StepResult( string Name, bool Passed, long DurationMs, long MaxUiStallMs, string Detail );

	private static readonly Lock _reportLock = new();
	private static readonly List<StepResult> _steps = [];
	private static readonly List<string> _unhandled = [];
	private static readonly Stopwatch _total = new();
	private static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds( 60 );
	private static long _maxUiStallMs;
	private static int _finished;
	private static bool _stoppedEarly;

	public static bool IsEnabled => EnvBool( "HACKPDM_SMOKE_TEST" );
	private static bool IsPerfOnly => EnvBool( "HACKPDM_SMOKE_PERF" );

	private static bool EnvBool( string name ) => Environment.GetEnvironmentVariable( name ) is "1" or "true" or "TRUE" or "True";
	private static string Env( string name, string fallback )
		=> Environment.GetEnvironmentVariable( name ) is { Length: > 0 } v ? v : fallback;
	private static int EnvInt( string name, int fallback ) => int.TryParse( Env( name, "" ), out int value ) ? value : fallback;
	private static void Require( bool condition, string message )
	{
		if( !condition )
			throw new InvalidOperationException( message );
	}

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

	private static void FailUnhandled( string source, string? detail )
	{
		RecordUnhandled( detail ?? "unknown" );
		Log( $"UNHANDLED ({source}): {detail}" );
		Finish( 1 );
	}

	/// <summary>Starts the smoke test on the UI thread; the process exits when it finishes, fails, or times out.</summary>
	public static void Start()
	{
		_total.Start();
		Log( "smoke test enabled" );
		Trace.Listeners.Add( new ConsoleTraceListener( useErrorStream: true ) );

		Application.Current.UnhandledException += ( _, e ) =>
		{
			e.Handled = true;
			FailUnhandled( "UI", e.Exception?.ToString() ?? e.Message );
		};
		AppDomain.CurrentDomain.UnhandledException += ( _, e ) => FailUnhandled( "domain", e.ExceptionObject?.ToString() );

		int timeout = EnvInt( "HACKPDM_SMOKE_TIMEOUT", 240 );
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
			code = await RunAsync() || _stoppedEarly ? 0 : 1;
			await Task.Delay( 1000 );
		}
		catch( Exception ex )
		{
			RecordUnhandled( ex.ToString() );
			Log( $"runner crashed: {ex}" );
			code = 1;
		}
		Finish( HasUnhandled() ? 1 : code );
	}

	// ------------------------------------------------------------------ step pipeline

	private static async Task<bool> RunAsync()
	{
		RunContext ctx = new();
		bool coreOk = await RunStepsAsync(
			( "configure", ConfigureStepAsync ),
			( "login", LoginStepAsync ),
			( "navigate to file manager", () => NavigateFileManagerStepAsync( ctx ) ),
			( "load directory tree", () => LoadDirectoryTreeStepAsync( ctx ) ),
			( "open directory (entries)", () => OpenDirectoryStepAsync( ctx ) ) );
		if( !coreOk )
			return false;

		if( IsPerfOnly )
		{
			bool perfOk = await Step( "entries list responsiveness", () => EntriesResponsivenessStepAsync( ctx.Page!, ctx.Directory! ) );
			if( perfOk )
				_stoppedEarly = true;
			return false;
		}

		return await RunStepsAsync(
			( "select entry (history)", () => SelectEntryHistoryStepAsync( ctx ) ),
			( "leave and come back (context kept)", () => RevisitContextStepAsync( ctx ) ),
			( "live file changes (one row, tree badge)", () => LiveFileChangesStepAsync( ctx ) ),
			( "pdm write ops (commit, checkout, get-latest, delete)", () => PdmWriteOperationsStepAsync( ctx.Page! ) ),
			( "dependency graph (children, parents, both, zoom)", DependencyGraphStepAsync ),
			( "capture affected visuals", CaptureAffectedVisualsAsync ) );
	}

	private static async Task<bool> RunStepsAsync( params (string Name, Func<Task<string>> Run)[] steps )
	{
		foreach( var (name, run) in steps )
			if( !await Step( name, run ) )
				return false;
		return true;
	}

	// ------------------------------------------------------------------ core steps

	private static async Task<string> ConfigureStepAsync()
	{
		string address = Env( "HACKPDM_ODOO_ADDRESS", "localhost" );
		string port = Env( "HACKPDM_ODOO_PORT", "8069" );
		string db = Environment.GetEnvironmentVariable( "HACKPDM_ODOO_DB" )
			?? throw new InvalidOperationException( "HACKPDM_ODOO_DB is not set" );

		var odoo = OdooDefaults.Instance;
		odoo.OdooAddress = address;
		odoo.OdooPort = port;
		odoo.OdooUrl = $"http://{address}:{port}";
		odoo.OdooDb = db;
		odoo.OdooUser = Env( "HACKPDM_ODOO_USER", "admin" );
		odoo.OdooPass = Env( "HACKPDM_ODOO_PASSWORD", "admin" );
		odoo.OdooId = 0;

		if( Environment.GetEnvironmentVariable( "HACKPDM_SMOKE_GROUPING" ) is "0" or "1" )
			UIStorage.ColumnsInfo.GroupingEnabled = Environment.GetEnvironmentVariable( "HACKPDM_SMOKE_GROUPING" ) == "1";

		string pwa = Env( "HACKPDM_SMOKE_PWA", Path.Combine( Path.GetTempPath(), $"hackpdm-smoke-{Guid.NewGuid():N}" ) );
		Directory.CreateDirectory( pwa );
		HackDefaults.Instance.PwaPathAbsolute = pwa;

		await WaitUntil(
			() => HackApp.HomePage?.ContentFrame.Content is ProfileManagerView { IsLoaded: true },
			"initial ProfileManagerView loaded" );
		Func<object>[] warmups =
		[
			() => AppComposition.StatusLog,
			() => AppComposition.LocalFiles,
			() => AppComposition.Workflow,
			() => AppComposition.SearchOdoo,
		];
		foreach( Func<object> init in warmups )
		{
			await UiDispatcher.YieldSliceAsync();
			_ = init();
		}
		await UiDispatcher.YieldSliceAsync();

		return $"{odoo.OdooUrl} db={db} user={odoo.OdooUser} pwa={pwa}";
	}

	private static async Task<string> LoginStepAsync()
	{
		ProfileManagerViewModel? owned = null;
		ProfileManagerViewModel pm = ( HackApp.HomePage?.ContentFrame.Content as ProfileManagerView )?.ViewModel
			?? ( owned = AppComposition.CreateProfileManager() );
		try
		{
			pm.IsLoggedIn = await pm.AbleToLoginAsync();
			string reasons = string.Join( "; ", pm.OStatus.Select( s => s.Message ) );
			Require(
				pm.IsLoggedIn,
				$"login rejected: {( reasons.Length > 0 ? reasons : "no status" )}; login: {OdooDefaults.Instance.LoginError}" );
			var odoo = OdooDefaults.Instance;
			return $"uid={odoo.OdooId} node={odoo.MyNode?.name} root={odoo.HpDirectoryRoot?.name}";
		}
		finally
		{
			owned?.Dispose();
		}
	}

	private static async Task<string> NavigateFileManagerStepAsync( RunContext ctx )
	{
		ctx.Page = await NavigateToAsync<HackFileManagerView>( NavigatePageMenu.HackFileManager, "HackFileManager page loaded" );
		var preset = WindowHelper.Preset( nameof( NavigatePageMenu.HackFileManager ) );
		var appWindow = HackApp.Window!.AppWindow;
		string Size() => $"{appWindow.Size.Width}x{appWindow.Size.Height}";
		await WaitUntil(
			() => appWindow.Size.Width >= preset.Width * 0.9 && appWindow.Size.Height >= preset.Height * 0.9,
			$"window resized to the file manager preset {preset.Width}x{preset.Height}",
			() => $"window is {Size()}" );
		return $"HackFileManager loaded, window {Size()}";
	}

	private static async Task<string> LoadDirectoryTreeStepAsync( RunContext ctx )
	{
		var vm = ctx.Page!.ViewModel;
		var tree = ctx.Page.GetOdooDirectoryTree();
		string? wanted = Environment.GetEnvironmentVariable( "HACKPDM_SMOKE_DIRECTORY" );
		IEnumerable<TreeData> Nodes() => Flatten( tree.RootNodes.Select( n => n.LinkedData ) );
		string Dump() => $"[{string.Join( ", ", Nodes().Select( d => $"{d.FullPath}#{d.DirectoryId}" ) )}] treeLoaded={vm.IsTreeLoaded}";

		await WaitUntil(
			() => vm.IsTreeLoaded && Nodes().Any( d => d.DirectoryId is > 0
				&& ( wanted is not { Length: > 0 } || string.Equals( d.Name, wanted, StringComparison.OrdinalIgnoreCase ) ) ),
			"directory tree loaded from server", Dump );

		List<TreeData> all = Nodes().ToList();
		ctx.Directory = wanted is { Length: > 0 }
			? all.FirstOrDefault( d => string.Equals( d.Name, wanted, StringComparison.OrdinalIgnoreCase ) )
			: all.FirstOrDefault( d => d.DirectoryId is > 0 && !d.HasSubfolders ) ?? all.FirstOrDefault( d => d.DirectoryId is > 0 );
		Require( ctx.Directory is not null,
			$"directory '{wanted ?? "<any remote>"}' not in tree: [{string.Join( ", ", all.Select( d => $"{d.FullPath}#{d.DirectoryId}" ) )}]"
			+ $"; root={OdooDefaults.Instance.HpDirectoryRoot?.name}#{OdooDefaults.Instance.HpDirectoryRoot?.id}" );

		return $"{all.Count} nodes; opening {ctx.Directory!.FullPath} (id {ctx.Directory.DirectoryId})";
	}

	private static async Task<string> OpenDirectoryStepAsync( RunContext ctx )
	{
		var page = ctx.Page!;
		var vm = page.ViewModel;
		int min = EnvInt( "HACKPDM_SMOKE_MIN_ENTRIES", 1 );

		var node = ctx.Directory!.Node;
		ctx.Directory.EnsureVisible( page.GetOdooDirectoryTree() );

		var master = vm.Entries;
		await WaitUntil( () => page.LastSelectedNode == node, "tree selection applied" );
		await WaitUntil( () => master.Count >= min && page.TreeSelectionTask is { IsCompleted: true },
			$">= {min} entries listed", () => $"{master.Count} listed" );
		await WaitStable( () => master.Count );
		await WaitUntil( () => vm.IsListLoaded, "IsListLoaded set after the directory loaded" );

		int? gridRows = ( page.GetOdooEntryList().ItemsSource as System.Collections.ICollection )?.Count;
		string statuses = string.Join(
			" ",
			master.GroupBy( e => $"{e.Status}/{e.ReprType}" ).OrderBy( g => g.Key ).Select( g => $"{g.Key}={g.Count()}" ) );
		string firstFive = string.Join( ", ", master.Take( 5 ).Select( e => e.Name ) );
		return $"{master.Count} entries [{statuses}] grid rows={gridRows}; first: {firstFive}";
	}

	private static async Task<string> SelectEntryHistoryStepAsync( RunContext ctx )
	{
		var page = ctx.Page!;
		var vm = page.ViewModel;
		var entry = vm.Entries.FirstOrDefault( e => e.Id is > 0 )
			?? throw new InvalidOperationException( "no entry that exists on the server" );

		page.LowerTabIndex = page.HistoryTabItem;
		page.SelectEntriesForTest( entry );
		await WaitUntil( () => vm.OHistories.Count > 0, $"history rows for {entry.Name}" );
		return $"{entry.Name}: {vm.OHistories.Count} history row(s)";
	}

	private static async Task<string> RevisitContextStepAsync( RunContext ctx )
	{
		var before = ctx.Page!;
		var oldVm = before.ViewModel;
		string? folder = oldVm.LastSelectedNodePath;
		var selected = oldVm.SelectedEntries.FirstOrDefault() ?? throw new InvalidOperationException( "no entry selected before leaving" );
		EntryRow firstRow = oldVm.Entries[ 0 ];
		var keptTree = AppComposition.FileManagerState.Tree;

		await NavigateToAsync<ProfileManagerView>( NavigatePageMenu.ProfileManager, "Profile Manager shown" );
		Require( oldVm.IsDisposed, "the file manager's view model was not disposed when its page was left" );

		var sw = Stopwatch.StartNew();
		ctx.Page = await NavigateToAsync<HackFileManagerView>(
			NavigatePageMenu.HackFileManager, "file manager shown again", p => p != before );
		var page = ctx.Page;
		var vm = page.ViewModel;
		Require( !ReferenceEquals( vm, oldVm ), "the view model was reused instead of made for the new visit" );

		await WaitUntil( () => vm.IsListLoaded && page.LastSelectedNode?.LinkedData.FullPath == folder,
			$"folder {folder} selected again", () => $"selected {page.LastSelectedNode?.LinkedData.FullPath ?? "nothing"}" );
		await WaitUntil( () => vm.SelectedEntries.Any( r => r.Name == selected.Name ), $"{selected.Name} selected again" );
		await WaitUntil( () => vm.OHistories.Count > 0, "history tab filled again" );

		Require( ReferenceEquals( AppComposition.FileManagerState.Tree, keptTree ), "the directory tree was fetched again instead of kept" );
		Require( vm.Entries.Any( r => ReferenceEquals( r, firstRow ) ), "the folder's rows were fetched again instead of kept" );
		Require( page.LowerTabIndex?.Name == page.HistoryTabItem.Name, $"detail tab not restored: {page.LowerTabIndex?.Name}" );
		return $"back in {sw.ElapsedMilliseconds} ms: {folder}, {vm.Entries.Count} kept rows, {selected.Name} selected, history tab";
	}

	private static async Task<string> LiveFileChangesStepAsync( RunContext ctx )
	{
		var page = ctx.Page!;
		var vm = page.ViewModel;
		string listed = PwaPaths.ToAbsolute( vm.LastSelectedNodePath )!;
		Directory.CreateDirectory( listed );
		EntryRow edited = vm.Entries.FirstOrDefault( e => e.Id is > 0 ) ?? throw new InvalidOperationException( "no remote row to edit" );
		List<EntryRow> others = [ .. vm.Entries.Where( e => e != edited ) ];

		await File.WriteAllTextAsync( Path.Combine( listed, edited.Name! ), "changed locally" );
		await WaitUntil(
			() => vm.Entries.Any( e => e.Name == edited.Name && !ReferenceEquals( e, edited ) && e.ReprType == EntryReprType.Both ),
			$"{edited.Name} rebuilt as a local + remote row",
			() => string.Join( ", ", vm.Entries.Select( e => $"{e.Name}:{e.ReprType}" ) ) );
		Require( others.All( vm.Entries.Contains ), "other rows were rebuilt too (the whole list reloaded)" );

		string added = Path.Combine( listed, "smoke-live.txt" );
		await File.WriteAllTextAsync( added, "new" );
		await WaitUntil( () => vm.Entries.Any( e => e.Name == "smoke-live.txt" && e.ReprType == EntryReprType.Local ), "new local row" );
		File.Delete( added );
		await WaitUntil( () => vm.Entries.All( e => e.Name != "smoke-live.txt" ), "deleted file's row removed" );

		int badges = page.BadgesShown;
		await File.WriteAllTextAsync( Path.Combine( PwaPaths.Vault, "smoke-elsewhere.txt" ), "x" );
		await WaitUntil( () => page.BadgesShown > badges, "a change badge on the root folder" );

		return $"{edited.Name} rebuilt, {others.Count} other rows untouched, added + removed a row, badge shown";
	}

	// ------------------------------------------------------------------ perf & a11y step

	private static async Task<string> EntriesResponsivenessStepAsync( HackFileManagerView page, TreeData directory )
	{
		var vm = page.ViewModel;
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
			return ( max, lastBusy );
		}

		var settle = await Watch( 3000 );
		int realized = CountRealizedEntryRows( page );

		long selectMax = 0;
		for( int i = 0; i < 5 && i < vm.Entries.Count; i++ )
		{
			var sw = Stopwatch.StartNew();
			page.SelectEntriesForTest( vm.Entries[ i * 7 % vm.Entries.Count ] );
			selectMax = Math.Max( selectMax, Math.Max( sw.ElapsedMilliseconds, ( await Watch( 300 ) ).Max ) );
		}

		page.SelectEntriesForTest( vm.Entries[ 1 ], vm.Entries[ 2 ], vm.Entries[ 4 ] );
		string shot = await SaveScreenshotAsync( page, "entries" );
		if( Environment.GetEnvironmentVariable( "HACKPDM_SMOKE_A11Y" ) == "1" )
			return shot + await CaptureAccessibilityShotsAsync( page );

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

	private static async Task<string> CaptureAccessibilityShotsAsync( HackFileManagerView page )
	{
		TextSize size = Enum.TryParse( Environment.GetEnvironmentVariable( "HACKPDM_SMOKE_TEXT_SIZE" ), out TextSize parsed )
			? parsed : TextSize.ExtraLarge;
		bool extras = Environment.GetEnvironmentVariable( "HACKPDM_SMOKE_A11Y_EXTRAS" ) != "0";

		AccessibilityService.SetTextSize( size );
		AccessibilityService.SetHighContrastText( extras );
		AccessibilityService.SetComfortableRowSpacing( extras );

		List<string> shots = [ await CaptureAsync( page, $"{size}-entries", delayMs: 600 ) ];
		async Task ShotAsync<T>( NavigatePageMenu menu, string name, Action<T>? prepare = null ) where T : FrameworkElement
		{
			T target = await NavigateToAsync<T>( menu, $"{typeof( T ).Name} shown" );
			prepare?.Invoke( target );
			shots.Add( await CaptureAsync( target, $"{size}-{name}", delayMs: 600 ) );
		}

		await ShotAsync<ApplicationSettingsView>(
			NavigatePageMenu.Settings, "accessibility-settings",
			p => p.SelectSection( ApplicationSettingsView.AccessibilitySectionKey ) );
		await ShotAsync<ApplicationSettingsView>(
			NavigatePageMenu.Settings, "theme-settings",
			p => p.SelectSection( ApplicationSettingsView.ThemeSectionKey ) );
		await ShotAsync<DependencyGraphView>( NavigatePageMenu.DependencyGraph, "graph" );
		await ShotAsync<ProfileManagerView>( NavigatePageMenu.ProfileManager, "profile-manager" );
		await ShotAsync<HackFileManagerView>( NavigatePageMenu.HackFileManager, "entries-again" );

		AccessibilityService.SetTextSize( TextSize.Medium );
		AccessibilityService.SetHighContrastText( false );
		AccessibilityService.SetComfortableRowSpacing( false );
		return string.Concat( shots );
	}

	private static int CountRealizedEntryRows( DependencyObject root )
	{
		int realized = 0;
		Queue<DependencyObject> queue = new( [ root ] );
		while( queue.Count > 0 )
		{
			DependencyObject d = queue.Dequeue();
			if( d is SelectorItem { DataContext: EntryRow } )
				realized++;
			for( int i = 0, n = VisualTreeHelper.GetChildrenCount( d ); i < n; i++ )
				queue.Enqueue( VisualTreeHelper.GetChild( d, i ) );
		}
		return realized;
	}

	// ------------------------------------------------------------------ PDM write ops step

	private static async Task<string> PdmWriteOperationsStepAsync( HackFileManagerView page )
	{
		var vm = page.ViewModel;
		string listed = PwaPaths.ToAbsolute( vm.LastSelectedNodePath )
			?? throw new InvalidOperationException( "no active folder path for PDM write ops" );
		Directory.CreateDirectory( listed );

		string smokeName = $"smoke-op-{Guid.NewGuid():N}"[ ..17 ] + $".{ResolveWritableExtension()}";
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
			EntryRow? FindRow() => vm.Entries.FirstOrDefault( e => e.Name == smokeName );
			EntryRow? row = null;

			async Task RunRowOpAsync(
				Func<Task> execute, Func<bool> done, string what,
				bool verifySelected = false, Func<string>? detail = null )
			{
				page.SelectEntriesForTest( row! );
				if( verifySelected )
					await WaitUntil( () => vm.SelectedEntries is [ { } s ] && s.Name == smokeName, $"{smokeName} selected for commit" );
				await execute();
				await WaitUntil( done, what, detail );
			}

			await File.WriteAllTextAsync( opFile, "smoke write test v1\n" );
			await WaitUntil( () => ( row = FindRow() ) is { ReprType: EntryReprType.Local }, $"{smokeName} local row detected" );

			await RunRowOpAsync( () => vm.CommitSelectedCommand.ExecuteAsync( null ),
				() => ( row = FindRow() ) is { Id: > 0, LatestId: > 0, Status: FileStatus.Ok },
				$"{smokeName} committed to server", verifySelected: true,
				detail: () => row is null ? "missing row" : $"id={row.Id} latest={row.LatestId} status={row.Status}" );
			await RunRowOpAsync( () => vm.CheckoutSelectedCommand.ExecuteAsync( null ),
				() => ( row = FindRow() ) is { Checkout: not null }, $"{smokeName} checked out" );
			await RunRowOpAsync( () => vm.UndoCheckoutSelectedCommand.ExecuteAsync( null ),
				() => ( row = FindRow() ) is { Checkout: null }, $"{smokeName} undo checkout" );

			File.Delete( opFile );
			await WaitUntil( () => ( row = FindRow() ) is { ReprType: EntryReprType.Remote, Status: FileStatus.Ro },
				$"{smokeName} became remote-only after local delete" );

			await RunRowOpAsync( () => vm.GetLatestSelectedCommand.ExecuteAsync( null ),
				() => File.Exists( opFile ) && ( row = FindRow() ) is { ReprType: EntryReprType.Both, Status: FileStatus.Ok },
				$"{smokeName} downloaded via get-latest" );
			await RunRowOpAsync( () => vm.LogicalDeleteSelectedCommand.ExecuteAsync( null ),
				() => vm.Entries.All( e => e.Name != smokeName ), $"{smokeName} logically deleted" );

			Require( messageBoxesDismissed > 0, "Expected completion MessageBox was never displayed" );
			return $"{smokeName}: commit -> checkout -> undo-checkout -> get-latest -> logical-delete ({messageBoxesDismissed} dialog(s))";
		}
		finally
		{
			MessageBox.TestOpenedCallback = null;
			try
			{
				if( File.Exists( opFile ) )
					File.Delete( opFile );
			}
			catch { }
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

	// ------------------------------------------------------------------ visual & panel checks step

	private static async Task<string> CaptureAffectedVisualsAsync()
	{
		if( Environment.GetEnvironmentVariable( ThemeService.SmokeThemeVariable ) is { Length: > 0 } )
			return "skipped (theme matrix run)";

		List<string> saved = [];
		async Task SnapAsync( UIElement el, string tag, int delayMs = 200 ) => saved.Add( await CaptureAsync( el, tag, delayMs ) );

		// File Manager visuals + loading overlay + File Types window
		HackFileManagerView fmPage = await NavigateToAsync<HackFileManagerView>(
			NavigatePageMenu.HackFileManager, "HackFileManager shown with entries", fm => fm.ViewModel.IsListLoaded );
		await SnapAsync( (UIElement)HackApp.Window!.Content!, "shell-nav" );
		await SnapAsync( fmPage, "file-manager", delayMs: 0 );
		fmPage.ApplyLayoutPresetForTest( WorkspaceLayoutPreset.RightInspector );
		await SnapAsync( fmPage, "file-manager-docked" );
		fmPage.ApplyLayoutPresetForTest( WorkspaceLayoutPreset.Balanced );
		await Task.Delay( 150 );
		fmPage.ShowTopTab( changes: true );
		await SnapAsync( fmPage, "file-manager-changes" );
		fmPage.ShowTopTab( changes: false );

		fmPage.ViewModel.TreeLoadingStatus = "Syncing local workspace folders…";
		fmPage.ViewModel.IsTreeLoading = true;
		fmPage.ViewModel.EntriesLoadingStatus = "Comparing local files (640 / 1,280)…";
		fmPage.ViewModel.IsEntriesProgressIndeterminate = false;
		fmPage.ViewModel.EntriesLoadingPercent = 50;
		fmPage.ViewModel.IsEntriesLoading = true;
		await SnapAsync( fmPage, "file-manager-loading", delayMs: 150 );
		fmPage.ViewModel.IsEntriesLoading = false;
		fmPage.ViewModel.IsTreeLoading = false;

		var (typesPage, typesWindow) = await WindowHelper.CreateWindowAndPageAsync<OdooFileTypeManagerView>(
			presetName: WindowHelper.Presets.OdooFileTypeManagerView );
		typesPage.StoreWindowInstance( typesWindow );
		await WaitUntil( () => typesPage.IsLoaded, "OdooFileTypeManagerView shown" );
		await SnapAsync( typesPage, "file-types" );
		typesWindow.Close();

		// Profile Manager, Configuration, Settings, and Graph -> FileManager locate
		await CaptureProfileSettingsAndLocateAsync( SnapAsync );

		// Docked, minimal, hover-popup, and detached Status & Search panels
		await CaptureStatusAndSearchPanelsAsync( SnapAsync );

		AppComposition.Session.IsLoggedIn = false;
		NotLoggedInView loggedOut = await NavigateToAsync<NotLoggedInView>( NavigatePageMenu.HackFileManager, "NotLoggedInView shown" );
		await SnapAsync( loggedOut, "not-logged-in", delayMs: 0 );
		return $"ui checks + locate + status/search panels passed{string.Concat( saved )}";
	}

	private static async Task CaptureProfileSettingsAndLocateAsync( Func<UIElement, string, int, Task> snapAsync )
	{
		ProfileManagerView pmPage = await NavigateToAsync<ProfileManagerView>( NavigatePageMenu.ProfileManager, "ProfileManager shown" );
		pmPage.ViewModel.CheckStatusCommand.Execute( null );
		await pmPage.ViewModel.TestConnectionCommand.ExecuteAsync( null );

		string[] requiredCategories =
		[
			ProfileStatusCategory.Login, ProfileStatusCategory.Connection,
			ProfileStatusCategory.Configuration, ProfileStatusCategory.Settings,
		];
		Require( requiredCategories.All( c => pmPage.ViewModel.OStatus.Any( m => m.Category == c ) ),
			"ProfileManager missing expected Login/Connection/Configuration/Settings status messages" );

		pmPage.ViewModel.SelectedCategoryFilterIndex = 2;
		await WaitUntil(
			() => pmPage.ViewModel.FilteredStatus.All( m => m.Category == ProfileStatusCategory.Connection )
				&& pmPage.ViewModel.FilteredStatus.Count > 0,
			"ProfileManager Connection filter applied" );
		pmPage.ViewModel.SelectedCategoryFilterIndex = 0;
		await snapAsync( pmPage, "profile-manager", 200 );

		pmPage.ViewModel.LoginStatusText = "Loading workspace metadata (nodes, users, types, settings)…";
		pmPage.ViewModel.IsLoggingIn = true;
		await snapAsync( pmPage, "profile-manager-loading", 150 );
		pmPage.ViewModel.IsLoggingIn = false;
		pmPage.ViewModel.LoginStatusText = string.Empty;

		ConfigurationView cfgPage = await NavigateToAsync<ConfigurationView>( NavigatePageMenu.Configuration, "ConfigurationView shown" );
		await snapAsync( cfgPage, "configuration", 200 );

		ApplicationSettingsView settingsPage = await NavigateToAsync<ApplicationSettingsView>(
			NavigatePageMenu.Settings, "ApplicationSettingsView shown" );
		foreach( string section in new[] { "Theme", "About" } )
		{
			settingsPage.SelectSection( section );
			await Task.Delay( 100 );
		}
		settingsPage.SelectSection( "Status" );
		await snapAsync( settingsPage, "status-settings", 250 );
		settingsPage.SelectSection( ApplicationSettingsView.AccessibilitySectionKey );
		await snapAsync( settingsPage, "accessibility-settings", 250 );

		await NavigateToAsync<DependencyGraphView>( NavigatePageMenu.DependencyGraph, "DependencyGraph shown for locate" );
		await UiDispatcher.YieldSliceAsync();
		await AppComposition.LocateInFileManagerAsync( PwaPaths.Segments( @"Projects\Assembly" ), "bolt.sldprt" );
		await WaitUntilLocatedAsync( "bolt.sldprt", "Graph locate navigated to HackFileManager and selected bolt.sldprt" );
	}

	private static async Task CaptureStatusAndSearchPanelsAsync( Func<UIElement, string, int, Task> snapAsync )
	{
		var statusVm = AppComposition.StatusLog;
		statusVm.AutoClose = false;
		statusVm.ResetProgress( 5 );
		(StatusMessage Status, string Message)[] sampleLogs =
		[
			( StatusMessage.PROCESSING, @"Downloading latest version: Projects\Parts\bracket.txt" ),
			( StatusMessage.SUCCESS, @"Committed 2 file(s) to Projects\Assembly" ),
			( StatusMessage.INFO, @"Found 5 entries in Projects\Assembly" ),
			( StatusMessage.WARNING, @"Kept local changes to Projects\Parts\plate.txt" ),
			( StatusMessage.ERROR, @"Checksum mismatch downloading Projects\Parts\nut.sldprt" ),
		];
		foreach( var (status, msg) in sampleLogs )
			statusVm.AddLog( new() { Status = status, Message = msg } );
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
			() => dialogs.CurrentStatusPage is { IsLoaded: true } && dialogs.CurrentSearchPage is { IsLoaded: true }
				&& HackApp.HomePage is { IsStatusDrawerOpen: true, IsSearchDrawerOpen: true },
			"Docked StatusDialogView and SearchOdooView shown in HomeView" );
		var statusPage = dialogs.CurrentStatusPage!;
		var searchPage = dialogs.CurrentSearchPage!;

		searchPage.ViewModel.FileName = "arm.sldasm";
		await searchPage.ViewModel.SearchCommand.ExecuteAsync( null );
		SearchRow armMatch = searchPage.ViewModel.SearchResultsList.FirstOrDefault(
				r => string.Equals( r.Name, "arm.sldasm", StringComparison.OrdinalIgnoreCase )
					&& ( r.Directory?.Contains( "Assembly", StringComparison.OrdinalIgnoreCase ) ?? false ) )
			?? searchPage.ViewModel.SearchResultsList.FirstOrDefault( r => string.Equals( r.Name, "arm.sldasm", StringComparison.OrdinalIgnoreCase ) )
			?? throw new InvalidOperationException( "Search did not return arm.sldasm" );
		searchPage.ViewModel.LocateCommand.Execute( armMatch );
		await WaitUntilLocatedAsync( "arm.sldasm", "Search locate selected arm.sldasm in HackFileManager" );

		searchPage.ViewModel.FileName = string.Empty;
		await searchPage.ViewModel.SearchCommand.ExecuteAsync( null );
		await snapAsync( (UIElement)HackApp.Window!.Content!, "shell-docked-extensions", 250 );

		dialogs.SetSearchMinimalMode( true );
		dialogs.SetStatusMinimalMode( true );
		await WaitUntil(
			() => statusPage.IsMinimalMode && searchPage.IsMinimalMode
				&& statusVm.OStatus.Count >= 1 && statusVm.InfoCount >= 1 && statusVm.WarningCount >= 1 && statusVm.ErrorCount >= 1,
			"Minimal Search and Status categories shown" );
		await Task.Delay( 200 );
		statusPage.OpenHoverPopupForTest( StatusMessage.ERROR );
		await snapAsync( (UIElement)HackApp.Window!.Content!, "shell-minimal-extensions", 150 );

		statusPage.ClickHoverPopupForTest();
		dialogs.ShowFullSearchWindow();
		await WaitUntil( () => !statusPage.IsMinimalMode && !searchPage.IsMinimalMode, "Full Status and Search restored from minimal mode" );

		// Status panel detach -> minimal/hover -> re-dock -> close
		await dialogs.DetachStatusWindowAsync();
		await WaitUntil( () => statusPage.ParentWindow is not null && statusPage.IsLoaded, "StatusDialogView detached" );
		await snapAsync( statusPage, "status-dialog", 200 );
		dialogs.SetStatusMinimalMode( true );
		await WaitUntil( () => statusPage.IsMinimalMode, "Detached StatusDialogView switched to minimal mode" );
		statusPage.OpenHoverPopupForTest( StatusMessage.WARNING );
		await Task.Delay( 100 );
		dialogs.DockStatusWindow();
		await WaitUntil(
			() => HackApp.HomePage is { IsStatusDrawerOpen: true } && statusPage.ParentWindow is null && statusPage.IsLoaded,
			"StatusDialogView re-docked" );
		dialogs.SetStatusMinimalMode( false );
		dialogs.CloseStatusWindow();
		await WaitUntil( () => HackApp.HomePage is { IsStatusDrawerOpen: false }, "StatusDialogView closed" );

		// Search panel detach -> re-dock -> close
		await dialogs.DetachSearchWindowAsync();
		await WaitUntil( () => dialogs.CurrentSearchPage is { IsLoaded: true }, "SearchOdooView detached" );
		await snapAsync( searchPage, "search", 200 );
		dialogs.DockSearchWindow();
		await WaitUntil(
			() => HackApp.HomePage is { IsSearchDrawerOpen: true } && searchPage.IsLoaded,
			"SearchOdooView re-docked" );
		dialogs.CloseSearchWindow();
		await WaitUntil( () => HackApp.HomePage is { IsSearchDrawerOpen: false }, "SearchOdooView closed" );
	}

	private static Task WaitUntilLocatedAsync( string fileName, string what )
	{
		var frame = HackApp.HomePage!.ContentFrame;
		return WaitUntil(
			() => frame.Content is HackFileManagerView { IsLoaded: true } fm
				&& fm.ViewModel.IsListLoaded
				&& fm.ViewModel.SelectedEntries.Any( e => string.Equals( e.Name, fileName, StringComparison.OrdinalIgnoreCase ) ),
			what );
	}

	// ------------------------------------------------------------------ dependency graph & themes step

	private static async Task<string> DependencyGraphStepAsync()
	{
		DependencyGraphView page = await NavigateToAsync<DependencyGraphView>(
			NavigatePageMenu.DependencyGraph, "dependency graph page loaded" );
		var graph = page.GraphView;

		TreeData? folder = null;
		await WaitUntil(
			() => ( folder = Flatten( page.Folders.RootNodes.Select( n => n.LinkedData ) )
				.FirstOrDefault( d => d.Name == "Assembly" ) ) is not null,
			"Assembly folder in the tree" );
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
			Require( Shown().SetEquals( names ), $"{what}: shows {Dump()}" );
		}

		page.SelectEntries( "frame.sldasm" );
		await Expect( "children of frame.sldasm", "frame.sldasm", "arm.sldasm", "bolt.sldprt", "plate.sldprt" );
		Require(
			graph.Layout.Nodes.All( n => n.Node.Name == "frame.sldasm" || n.X > X( "frame.sldasm" ) ),
			$"frame.sldasm is not leftmost: {Dump()}" );
		Require( X( "bolt.sldprt" ) > X( "arm.sldasm" ), $"bolt is not right of arm (it is used through arm): {Dump()}" );
		Require( graph.Layout.Edges.Count == 4, $"expected 4 links, got {graph.Layout.Edges.Count}" );

		page.SetDirection( GraphDirection.Parents );
		page.SelectEntries( "bolt.sldprt" );
		await Expect( "parents of bolt.sldprt", "bolt.sldprt", "arm.sldasm", "frame.sldasm", "frame.slddrw" );
		Require(
			graph.Layout.Nodes.All( n => n.Node.Name == "bolt.sldprt" || n.X < X( "bolt.sldprt" ) ),
			$"bolt.sldprt is not rightmost: {Dump()}" );

		page.SetDirection( GraphDirection.Both );
		page.SelectEntries( "arm.sldasm" );
		await Expect( "both around arm.sldasm", "arm.sldasm", "frame.sldasm", "frame.slddrw", "bolt.sldprt", "plate.sldprt" );
		Require(
			X( "frame.sldasm" ) < X( "arm.sldasm" ) && X( "arm.sldasm" ) < X( "plate.sldprt" ),
			$"arm.sldasm is not in the middle: {Dump()}" );

		page.SetDirection( GraphDirection.Children );
		page.SetSelectAll( true );
		await WaitUntil(
			() => page.Roots.Count == 5 && page.PendingLoad is { IsCompleted: true },
			"all 5 files as roots", () => $"{page.Roots.Count} roots" );

		page.SelectEntries( "frame.slddrw" );
		await Expect( "children of frame.slddrw", "frame.slddrw", "frame.sldasm", "arm.sldasm", "bolt.sldprt", "plate.sldprt" );
		var before = graph.View;
		graph.ZoomBy( 2 );
		graph.PanBy( 30, -20 );
		var after = graph.View;
		Require(
			Math.Abs( after.Zoom - Math.Min( before.Zoom * 2, NodeGraphView.MaxZoom ) ) <= 1e-6,
			$"zoom {before.Zoom} -> {after.Zoom}" );
		graph.Fit();
		Require( Math.Abs( graph.View.Zoom - before.Zoom ) <= 1e-6, $"fit gave {graph.View.Zoom}, first fit was {before.Zoom}" );

		List<double> sizes = graph.Layout.Nodes.OrderBy( n => n.Node.Size ).Select( n => n.Width ).ToList();
		Require( sizes.SequenceEqual( sizes.Order() ) && sizes[ 0 ] < sizes[ ^1 ], "boxes do not grow with the file size" );

		int frameAsm = graph.Layout.Nodes.First( n => n.Node.Name == "frame.sldasm" ).Node.Id;
		page.ShowDetailTab( "History" );
		graph.SelectNode( frameAsm );
		await WaitUntil( () => page.DetailsOpen && page.HistoryRows.Count == 1, "details of frame.sldasm with 1 history row",
			() => $"open={page.DetailsOpen} history={page.HistoryRows.Count}" );
		string card = page.DetailsText;
		string[] cardParts =
		[
			"frame.sldasm", "SolidWorks assembly", "1 version", "Not checked out",
			@"root\Projects\Assembly", "2 files: arm.sldasm, bolt.sldprt", "frame.slddrw",
		];
		foreach( string expected in cardParts )
			Require( card.Contains( expected ), $"info card lacks '{expected}': {card}" );

		(string Tab, Func<int> Count, int Expected, string What)[] detailTabs =
		[
			( "Dependents", () => page.ChildRows.Count, 2, "Dependents table: arm and bolt" ),
			( "Where Used", () => page.ParentRows.Count, 1, "Where Used table: frame.slddrw" ),
			( "History", () => page.HistoryRows.Count, 1, "History table again" ),
		];
		foreach( var (tab, count, expected, what) in detailTabs )
		{
			page.ShowDetailTab( tab );
			await WaitUntil( () => count() == expected, what, () => $"{count()} rows" );
		}
		await WaitUntil( () => page.DetailsText.StartsWith( "no preview" ), "preview looked up", () => page.DetailsText );

		string shot = await SaveScreenshotAsync( page ) + await ThemeChecksAsync( page, frameAsm );
		graph.SelectNode( frameAsm );
		page.CloseDetailsForTest();
		Require( !page.DetailsOpen, "details did not close" );
		return $"children/parents/both laid out, 5 roots with select all, zoom {before.Zoom:0.00}->{after.Zoom:0.00}, details card + tables{shot}";
	}

	private static async Task<string> ThemeChecksAsync( DependencyGraphView page, int fileId )
	{
		var theme = AppComposition.Theme;
		var graph = page.GraphView;
		var resources = Application.Current.Resources;
		var root = (FrameworkElement)HackApp.Window!.Content!;

		uint Argb( string key ) => ( (SolidColorBrush)resources[ key ] ).Color is var c
			? (uint)c.A << 24 | (uint)c.R << 16 | (uint)c.G << 8 | c.B : 0;
		void Check( bool ok, string what ) => Require( ok, $"{theme.Palette} + {theme.Form}: {what}" );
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
			await NavigateToAsync<HackFileManagerView>(
				NavigatePageMenu.HackFileManager, "file manager shown", fm => fm.ViewModel.IsListLoaded );
			shots += await SaveScreenshotAsync( root, $"{tag}-files" );
			await NavigateToAsync<ApplicationSettingsView>( NavigatePageMenu.Settings, "settings shown" );
			shots += await CaptureAsync( root, $"{tag}-settings", delayMs: 1000 );
			return $"; started as {startup}: density, corners, colors as the preset{shots}";
		}

		PaletteName startPalette = theme.Palette;
		FormName startForm = theme.Form;
		GraphTheme startGraphTheme = theme.GraphTheme;
		uint startPage = Argb( "ApplicationPageBackgroundThemeBrush" );
		List<string> seen = [];
		(PaletteName Palette, FormName Form)[] transitions =
			[ ( PaletteName.NavyBlue, FormName.Fancy ), ( PaletteName.Light, FormName.Modern ), ( PaletteName.Dark, FormName.Compact ) ];

		foreach( var (palette, form) in transitions )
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

	// ------------------------------------------------------------------ navigation, capture & timing helpers

	private static async Task<TPage> NavigateToAsync<TPage>( NavigatePageMenu menu, string what, Func<TPage, bool>? ready = null )
		where TPage : FrameworkElement
	{
		AppComposition.Navigation.NavigateTo( menu );
		var frame = HackApp.HomePage?.ContentFrame ?? throw new InvalidOperationException( "home page has no content frame" );
		await WaitUntil(
			() => frame.Content is TPage { IsLoaded: true } p && ( ready is null || ready( p ) ),
			what, () => $"frame shows {frame.Content?.GetType().Name ?? "nothing"}" );
		return (TPage)frame.Content;
	}

	private static async Task<string> CaptureAsync( UIElement element, string suffix, int delayMs = 200 )
	{
		if( delayMs > 0 )
			await Task.Delay( delayMs );
		return await SaveScreenshotAsync( element, suffix );
	}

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
			int width = bitmap.PixelWidth, height = bitmap.PixelHeight;
			await Task.Run( async () =>
			{
				Directory.CreateDirectory( Path.GetDirectoryName( Path.GetFullPath( path ) )! );
				await File.WriteAllBytesAsync( path, HackPDM.Core.Automation.PngEncoder.FromBgra( bgra, width, height ) );
			} );
			return $"; screenshot {width}x{height} at {path}";
		}
		catch( Exception e )
		{
			return $"; no screenshot: {e.GetType().Name}: {e.Message}";
		}
	}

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
		bool ok;
		string detail, logDetail;
		try
		{
			detail = logDetail = await body();
			ok = true;
		}
		catch( Exception ex )
		{
			detail = ex.Message;
			logDetail = ex.ToString();
			ok = false;
		}

		long stall = Interlocked.Read( ref _maxUiStallMs );
		lock( _reportLock )
			_steps.Add( new( name, ok, sw.ElapsedMilliseconds, stall, detail ) );
		Log( $"{( ok ? "PASS" : "FAIL" )} {name} ({sw.ElapsedMilliseconds} ms, max UI stall {stall} ms): {logDetail}" );
		return ok && !HasUnhandled();
	}

	private static void StartUiStallProbe()
		=> _ = Task.Run( async () =>
		{
			while( Volatile.Read( ref _finished ) == 0 )
			{
				var sw = Stopwatch.StartNew();
				TaskCompletionSource ran = new( TaskCreationOptions.RunContinuationsAsynchronously );
				if( !UiDispatcher.Post( () => ran.TrySetResult() ) )
					return;
				await ran.Task;
				long waited = sw.ElapsedMilliseconds, current;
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
			WriteJsonReport( path, exitCode, stepsSnapshot, unhandledSnapshot );
			Log( $"report written to {path}" );
		}
		catch( Exception ex )
		{
			Log( $"could not write report: {ex.Message}" );
		}
		Log( exitCode == 0 ? "SMOKE TEST PASSED" : $"SMOKE TEST FAILED (exit {exitCode})" );
		Environment.Exit( exitCode );
	}

	private static void WriteJsonReport( string path, int exitCode, List<StepResult> steps, List<string> unhandled )
	{
		string? parent = Path.GetDirectoryName( Path.GetFullPath( path ) );
		if( !string.IsNullOrEmpty( parent ) )
			Directory.CreateDirectory( parent );

		using FileStream fs = File.Create( path );
		using Utf8JsonWriter writer = new( fs, new JsonWriterOptions { Indented = true } );
		writer.WriteStartObject();
		writer.WriteBoolean( "passed", exitCode == 0 );
		writer.WriteNumber( "exitCode", exitCode );
		writer.WriteNumber( "totalMs", _total.ElapsedMilliseconds );

		writer.WriteStartArray( "steps" );
		foreach( StepResult step in steps )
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
		foreach( string msg in unhandled )
			writer.WriteStringValue( msg );
		writer.WriteEndArray();
		writer.WriteEndObject();
	}
}
