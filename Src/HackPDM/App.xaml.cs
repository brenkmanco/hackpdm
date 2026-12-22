using System;
#if WINDOWS
using System.Diagnostics;
#endif
using System.IO;
#if WINDOWS
using System.Runtime.InteropServices;
#endif
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.Core.Theming;
using HackPDM.Infrastructure;
using HackPDM.Shell;
using HackPDM.Storage;
using HackPDM.Themes;
using HackPDM.Windowing;

using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;

namespace HackPDM;

/// <summary>Application entry point, crash handlers, startup theme setup, and main window lifecycle.</summary>
public sealed partial class HackApp : Application
{
	public static HomeView? HomePage;
	public static Window? Window;

	private static readonly TimeSpan AutomationStopTimeout = TimeSpan.FromSeconds( 3 );
	private static readonly TimeSpan TelemetryStopTimeout = TimeSpan.FromSeconds( 2 );
	private static readonly Lock s_instanceGuardLock = new();
	private static SingleInstanceGuard? s_instanceGuard;
	private static int _terminating;
	private static int s_exitingForUpdate;
	private static Task? s_updatePrepareTask;

	private bool _closeSaveCompleted;
	private bool _closeSaveInProgress;
	private Task? _closeSaveTask;
	private int _windowClosedStarted;
	private int _workflowShutdownStarted;

	public HackApp()
	{
#if WINDOWS
		if( !TryEnsureSingleInstance() ) {
			HandleDuplicateInstanceSync();
			return;
		}
#endif
		AppSettingsStore.StartPreload();
#if !WINDOWS
		Uno.UI.FeatureConfiguration.Font.DefaultTextFontFamily = AccessibilityService.FontUriFor( UiFontFamily.Inter );
		CompositionProgressRingVisualSourceProvider.Install();
#endif
		this.RegisterCrashHandlers();
		this.InitializeComponent();
#if !WINDOWS
		SupplementalBindableMetadataProvider.Install();
#endif
		ThemeService.SystemIsDark = this.RequestedTheme == ApplicationTheme.Dark;
		ThemeSettings startupTheme = ThemeService.ReadSavedSettings();
		(PaletteName palette, _) = ThemeService.StartupTheme( startupTheme );
		this.RequestedTheme = ResolveAppTheme( palette );
	}

	private static ApplicationTheme ResolveAppTheme( PaletteName palette )
		=> ThemePresets.Palette( palette ).IsDark ? ApplicationTheme.Dark : ApplicationTheme.Light;

	private void RegisterCrashHandlers()
	{
		UnhandledException += ( _, e ) => WriteCrashAndTerminate(
			"App.UnhandledException",
			e.Exception,
			$"ActivePage={HomePage?.ContentFrame.CurrentSourcePageType?.Name ?? "none"}",
			logDumpPath: true );

		AppDomain.CurrentDomain.UnhandledException += ( _, e ) => WriteCrashAndTerminate(
			"AppDomain.UnhandledException",
			e.ExceptionObject as Exception,
			$"IsTerminating={e.IsTerminating}",
			logDumpPath: false );

		TaskScheduler.UnobservedTaskException += ( _, e ) => {
			HackLogger.Error( "TaskScheduler", "Unobserved task exception", e.Exception );
			e.SetObserved();
		};
	}

	private static void WriteCrashAndTerminate(
		string source,
		Exception? ex,
		string? context = null,
		bool logDumpPath = false )
	{
		try {
			string? dump = HackLogger.WriteCrashDump( source, ex, ClientUpdate.CurrentText, context: context );
			if( logDumpPath )
				HackLogger.Critical( "App", $"Fatal UI unhandled exception; crash dump: {dump ?? "(unavailable)"}" );
			else if( ex is not null )
				HackLogger.Critical( "App", $"Fatal error in {source}: {ex.Message}", ex );
		} catch { }
		TerminateProcess();
	}

	internal static bool TryEnsureSingleInstance()
	{
		lock( s_instanceGuardLock ) {
			if( s_instanceGuard is not null ) {
				return true;
			}
			s_instanceGuard = SingleInstanceGuard.TryAcquire();
			return s_instanceGuard is not null;
		}
	}

	internal static void ReleaseInstanceGuard()
	{
		SingleInstanceGuard? guard;
		lock( s_instanceGuardLock ) {
			guard = s_instanceGuard;
			s_instanceGuard = null;
		}
		guard?.Dispose();
	}

	private static void TerminateProcess()
	{
		if( Interlocked.Exchange( ref _terminating, 1 ) != 0 )
			return;
		RunQuiet( Automation.AutomationHost.Stop );
		RunQuiet( AppComposition.DisposeLocalFilesIfCreated );
		RunQuiet( ReleaseInstanceGuard );
		Environment.Exit( 1 );
	}

	internal static bool IsExitingForUpdate => Volatile.Read( ref s_exitingForUpdate ) != 0;

	internal static Task PrepareForUpdateExitAsync( CancellationToken ct = default )
	{
		Volatile.Write( ref s_exitingForUpdate, 1 );
		Task prepareTask = PrepareForUpdateExitCoreAsync( ct );
		Volatile.Write( ref s_updatePrepareTask, prepareTask );
		return prepareTask;
	}

	private static async Task PrepareForUpdateExitCoreAsync( CancellationToken ct )
	{
		await RunSafeAsync( "capture layout state before update exit", async () => {
			if( UiDispatcher.Current.HasThreadAccess ) {
				CaptureAllStateSafe( logErrors: true );
			} else {
				await UiDispatcher.Current.RunAsync( static () => CaptureAllStateSafe( logErrors: true ), ct ).ConfigureAwait( false );
			}
		} ).ConfigureAwait( false );
		await FlushAndStopServicesAsync( "before update exit", disposeLocalFiles: true, ct ).ConfigureAwait( false );
		RunQuiet( ReleaseInstanceGuard );
	}

	internal static void AbortUpdateExit()
	{
		Volatile.Write( ref s_exitingForUpdate, 0 );
		Volatile.Write( ref s_updatePrepareTask, null );
		if( !TryEnsureSingleInstance() ) {
			HackLogger.Warn( "App", "Could not re-acquire single-instance guard after failed installer launch." );
		}
	}

	internal static async Task CompleteUpdateExitAsync( CancellationToken ct = default )
	{
		await RunSafeAsync( "flush logs before update exit", static () => HackLogger.FlushAsync() )
			.ConfigureAwait( false );
		await RunSafeAsync( "close windows before update exit", async () => {
			if( UiDispatcher.Current.HasThreadAccess ) {
				CloseAllWindowsForUpdateExit();
			} else {
				await UiDispatcher.Current
					.RunAsync( CloseAllWindowsForUpdateExit, ct )
					.WaitAsync( TimeSpan.FromSeconds( 1 ), ct )
					.ConfigureAwait( false );
			}
		} ).ConfigureAwait( false );
	}

	private static void CloseAllWindowsForUpdateExit()
	{
		RunQuiet( CloseSecondaryWindows );
		if( Window is { } mainWindow ) {
			RunQuiet( mainWindow.Close );
		}
	}

	protected override async void OnLaunched( LaunchActivatedEventArgs args )
	{
		try {
			if( !TryEnsureSingleInstance() ) {
				await HandleDuplicateInstanceAsync();
				return;
			}

			MainWindow mainWindow = new();
			Window = mainWindow;
			AppComposition.Initialize( Window.DispatcherQueue );
			Window.SetWindowType( AppWindowPresenterKind.Overlapped );
			X11WindowInterop.KeepRenderChildInSync( Window );
			if( Window.AppWindow is { } appWindow )
				appWindow.Closing += MainWindow_Closing;
			Window.Closed += Window_Closed;

			await AppSettingsStore.EnsureLoadedAsync();
			ApplySavedThemeAndAccessibility();
			AppComposition.InitializeDefaults();

			WindowPreset startupPreset =
				WindowHelper.ApplyMainWindowStartupState( Window, WindowHelper.Presets.ProfileManager );
			HomePage = new HomeView();
			mainWindow.ContentFrame.Content = HomePage;
			AppComposition.Theme.Attach( Window );
			Window.Activate();
			WindowHelper.FinishActivation( Window, startupPreset );

			EnsureTempDirectoryAsync();
			HackLogger.Info(
				"App",
				$"HackPDM {ClientUpdate.CurrentText} started "
				+ $"(UI config loaded={UIStorage.GlobalData.IsLoadedFromFile}, logs={HackLogger.LogDirectory})" );

			Automation.AutomationHost.Initialize( Window );
		} catch( Exception ex ) {
			WriteCrashAndTerminate( "App.OnLaunched", ex );
		}
	}

	private void ApplySavedThemeAndAccessibility()
	{
		ThemeSettings savedTheme = UIStorage.GlobalData.Theme;
		AccessibilitySettings accessibility = UIStorage.GlobalData.Accessibility;
#if !WINDOWS
		var (palette, _) = ThemeService.StartupTheme( savedTheme );
		ApplicationTheme targetTheme = ResolveAppTheme( palette );
		try
		{
			if( RequestedTheme != targetTheme )
				RequestedTheme = targetTheme;
		}
		catch { }
#endif
		ThemeService.ApplyStartupResources( Resources, savedTheme, accessibility, deferCompactRemoval: false );
		AccessibilityService.ApplyStartupResources( Resources, accessibility );
	}

	private static void EnsureTempDirectoryAsync()
	{
		if( string.IsNullOrEmpty( PdmConstants.TemporaryPath ) )
			return;
		string tempPath = PdmConstants.TemporaryPath;
		_ = Task.Run( () => {
			try {
				Directory.CreateDirectory( tempPath );
			} catch( Exception ex ) {
				HackLogger.Warn( "App", $"Could not create temp dir '{tempPath}': {ex.Message}", ex );
			}
		} );
	}

	private async void MainWindow_Closing( AppWindow sender, AppWindowClosingEventArgs args )
	{
		if( this._closeSaveCompleted || IsExitingForUpdate ) {
			return;
		}

		args.Cancel = true;
		if( this._closeSaveInProgress ) {
			return;
		}

		this._closeSaveInProgress = true;
		try {
			IPdmWorkflowService? workflow = AppComposition.TryGetWorkflow( out IPdmWorkflowService? wf ) ? wf : null;
			if( workflow is not null && !await ConfirmCloseIfBusyAsync( workflow ) ) {
				this._closeSaveInProgress = false;
				return;
			}

			Task saveTask = this.CompleteMainWindowClosingAsync( workflow );
			this._closeSaveTask = saveTask;
			await saveTask;
			Window?.Close();
		} catch( Exception ex ) {
			this._closeSaveInProgress = false;
			HackLogger.Error( "App", $"Error while closing main window: {ex.Message}", ex );
		}
	}

	private async Task CompleteMainWindowClosingAsync( IPdmWorkflowService? workflow )
	{
		if( workflow is not null && Interlocked.Exchange( ref this._workflowShutdownStarted, 1 ) == 0 ) {
			await RunSafeAsync( "flush active workflow state on close", () => PrepareWorkflowShutdownAsync( workflow ) );
		}

		CaptureAllStateSafe( logErrors: true );
		try {
			await FlushAndStopServicesAsync( "on close", disposeLocalFiles: false );
		} finally {
			this._closeSaveCompleted = true;
			this._closeSaveInProgress = false;
		}
	}

	private static async Task<bool> ConfirmCloseIfBusyAsync( IPdmWorkflowService workflow )
	{
		(string msg, string title)? prompt = workflow.HasActiveCommit
			? ( "A commit operation is currently running or paused. Closing now will cancel the commit and "
				+ "roll back uncommitted server staging.\n\nClose anyway?", "Commit In Progress" )
			: workflow.OperationLock.IsLocked
				? ( $"{workflow.OperationLock.ActiveOperation ?? "A PDM operation"} is currently in progress. "
					+ "Closing now will cancel it.\n\nClose anyway?", "Operation In Progress" )
				: null;
		return prompt is not var (m, t) || await AppComposition.Dialogs.ConfirmAsync( m, t, MessageBoxIcon.Warning );
	}

	private void Window_Closed( object sender, WindowEventArgs args )
	{
		if( Interlocked.Exchange( ref this._windowClosedStarted, 1 ) != 0 ) {
			return;
		}

		bool exitingForUpdate = IsExitingForUpdate;
		bool wasCompleted = this._closeSaveCompleted || exitingForUpdate;
		Task? inProgressSave = this._closeSaveTask;
		Task? updatePrepareTask = Volatile.Read( ref s_updatePrepareTask );
		this._closeSaveInProgress = true;
		this._closeSaveCompleted = true;

		RunQuiet( CloseSecondaryWindows );
		if( !exitingForUpdate ) {
			CaptureAllStateSafe( logErrors: !wasCompleted );
		}
		Task flushTask = exitingForUpdate
			? Task.CompletedTask
			: RunQuiet( () => UIStorage.BeginFlushFromUiThread(), Task.CompletedTask );
		Task stopAutomationTask = RunQuiet( () => Automation.AutomationHost.StopAsync(), Task.CompletedTask );
		new Thread( () => {
			try {
				this.RunShutdownFlushAsync( inProgressSave, updatePrepareTask, flushTask, stopAutomationTask, exitingForUpdate )
					.GetAwaiter().GetResult();
			} catch { }
			RunQuiet( AppComposition.DisposeLocalFilesIfCreated );
			RunQuiet( ReleaseInstanceGuard );
			Environment.Exit( 0 );
		} ) {
			IsBackground = false,
			Name = "UIStorageShutdownSave",
		}.Start();
	}

	private static void CloseSecondaryWindows()
	{
		foreach( (int _, Window win) in Automation.AutomationWindows.All ) {
			if( !ReferenceEquals( win, Window ) ) {
				RunQuiet( win.Close );
			}
		}
	}

	private async Task RunShutdownFlushAsync(
		Task? inProgressSave,
		Task? updatePrepareTask,
		Task flushTask,
		Task stopAutomationTask,
		bool skipWorkflowShutdown )
	{
		if( inProgressSave is not null ) {
			try {
				await inProgressSave.WaitAsync( TimeSpan.FromSeconds( 4 ) ).ConfigureAwait( false );
			} catch { }
		}
		if( updatePrepareTask is not null ) {
			try {
				await updatePrepareTask.WaitAsync( TimeSpan.FromSeconds( 4 ) ).ConfigureAwait( false );
			} catch { }
		}
		try {
			if( !skipWorkflowShutdown
				&& AppComposition.TryGetWorkflow( out IPdmWorkflowService? workflow )
				&& workflow is not null
				&& Interlocked.Exchange( ref this._workflowShutdownStarted, 1 ) == 0 ) {
				await PrepareWorkflowShutdownAsync( workflow, runOffThread: false ).ConfigureAwait( false );
			}
		} catch { }
		try {
			await DisposeTelemetryBoundedAsync( CancellationToken.None ).ConfigureAwait( false );
		} catch { }
		try {
			await Task.WhenAll( flushTask, stopAutomationTask, HackLogger.FlushAsync() )
				.WaitAsync( TimeSpan.FromSeconds( 4 ) )
				.ConfigureAwait( false );
		} catch { }
	}

	private static async Task FlushAndStopServicesAsync(
		string context,
		bool disposeLocalFiles,
		CancellationToken ct = default )
	{
		await RunSafeAsync( $"flush UI config {context}", () => UIStorage.FlushAsync( ct ) ).ConfigureAwait( false );
		await RunSafeAsync(
			$"stop automation host {context}",
			() => Automation.AutomationHost.StopAsync( ct ).WaitAsync( AutomationStopTimeout, ct ) )
			.ConfigureAwait( false );
		if( disposeLocalFiles )
			RunQuiet( AppComposition.DisposeLocalFilesIfCreated );
		await RunSafeAsync(
			$"flush error telemetry {context}",
			() => DisposeTelemetryBoundedAsync( ct ) )
			.ConfigureAwait( false );
		try {
			await HackLogger.FlushAsync().ConfigureAwait( false );
		} catch { }
	}

	private static async Task DisposeTelemetryBoundedAsync( CancellationToken ct )
	{
		using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource( ct );
		timeoutCts.CancelAfter( TelemetryStopTimeout );
		await AppComposition.DisposeTelemetryIfCreatedAsync( timeoutCts.Token )
			.WaitAsync( TelemetryStopTimeout, ct )
			.ConfigureAwait( false );
	}

	private static void CaptureAllStateSafe( bool logErrors )
	{
		try {
			HomePage?.CaptureLayoutState();
			WindowStateTracker.CaptureAllTrackedLayouts();
		} catch( Exception ex ) {
			if( logErrors )
				HackLogger.Warn( "App", $"Could not capture window/layout state on close: {ex.Message}", ex );
		}
	}

	private static async Task PrepareWorkflowShutdownAsync( IPdmWorkflowService workflow, bool runOffThread = true )
	{
		bool waitCommitCleanup = runOffThread
			? await Task.Run( workflow.PrepareForShutdown )
			: workflow.PrepareForShutdown();
		AppComposition.Reporter.CancelSilent();
		if( waitCommitCleanup )
			await workflow.WaitActiveCommitCleanupAsync( AutomationStopTimeout ).ConfigureAwait( false );
	}

	private static async Task RunSafeAsync( string what, Func<Task> action )
	{
		try {
			await action().ConfigureAwait( false );
		} catch( Exception ex ) {
			HackLogger.Warn( "App", $"Could not {what}: {ex.Message}", ex );
		}
	}

	private static void RunQuiet( Action action )
	{
		try {
			action();
		} catch { }
	}

	private static async Task HandleDuplicateInstanceAsync()
	{
		string message = $"Another HackPDM instance is already running for data directory '{AppDataPaths.Data}'. Exiting.";
		HackLogger.Warn( "App", message );
#if WINDOWS
		TryActivateExistingWindow();
#endif
		await RunSafeAsync(
			"flush logs before duplicate-instance exit",
			static () => HackLogger.FlushAsync().WaitAsync( TimeSpan.FromSeconds( 2 ) ) );
		Environment.Exit( 0 );
	}

#if WINDOWS
	private static void HandleDuplicateInstanceSync()
	{
		string message = $"Another HackPDM instance is already running for data directory '{AppDataPaths.Data}'. Exiting.";
		HackLogger.Warn( "App", message );
		TryActivateExistingWindow();
		try {
			using ManualResetEventSlim flushed = new( false );
			_ = HackLogger.FlushAsync().ContinueWith(
				static ( _, state ) => ( ( ManualResetEventSlim )state! ).Set(),
				flushed,
				CancellationToken.None,
				TaskContinuationOptions.ExecuteSynchronously,
				TaskScheduler.Default );
			_ = flushed.Wait( TimeSpan.FromSeconds( 2 ) );
		} catch { }
		Environment.Exit( 0 );
	}

	private const int SwRestore = 9;

	[LibraryImport( "user32.dll" )]
	[return: MarshalAs( UnmanagedType.Bool )]
	private static partial bool IsIconic( IntPtr hWnd );

	[LibraryImport( "user32.dll" )]
	[return: MarshalAs( UnmanagedType.Bool )]
	private static partial bool ShowWindow( IntPtr hWnd, int nCmdShow );

	[LibraryImport( "user32.dll" )]
	[return: MarshalAs( UnmanagedType.Bool )]
	private static partial bool SetForegroundWindow( IntPtr hWnd );

	private static void TryActivateExistingWindow()
	{
		try {
			using Process current = Process.GetCurrentProcess();
			Process[] candidates = Process.GetProcessesByName( current.ProcessName );
			try {
				foreach( Process candidate in candidates ) {
					if( candidate.Id == current.Id ) {
						continue;
					}
					IntPtr hwnd = IntPtr.Zero;
					try {
						hwnd = candidate.MainWindowHandle;
					} catch { }
					if( hwnd == IntPtr.Zero ) {
						continue;
					}
					if( IsIconic( hwnd ) ) {
						_ = ShowWindow( hwnd, SwRestore );
					}
					if( SetForegroundWindow( hwnd ) ) {
						HackLogger.Info( "App", $"Activated existing HackPDM window (PID {candidate.Id})." );
					}
					return;
				}
			} finally {
				foreach( Process candidate in candidates ) {
					candidate.Dispose();
				}
			}
		} catch( Exception ex ) {
			HackLogger.Debug( "App", $"Could not activate existing HackPDM window: {ex.Message}" );
		}
	}
#endif

	private static T RunQuiet<T>( Func<T> action, T fallback )
	{
		try {
			return action();
		} catch {
			return fallback;
		}
	}
}