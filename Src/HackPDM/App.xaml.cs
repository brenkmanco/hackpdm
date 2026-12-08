using System;
using System.IO;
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

	internal const string RobotoFontFamily = "ms-appx:///Uno.Fonts.Roboto/Fonts/Roboto-Regular.ttf#Roboto";

	private static readonly TimeSpan AutomationStopTimeout = TimeSpan.FromSeconds( 3 );
	private static int _terminating;

	private bool _closeSaveCompleted;
	private bool _closeSaveInProgress;

	public HackApp()
	{
#if !WINDOWS
		Uno.UI.FeatureConfiguration.Font.DefaultTextFontFamily = RobotoFontFamily;
#endif
		InitializeComponent();
#if !WINDOWS
		SupplementalBindableMetadataProvider.Install();
#endif
		RegisterCrashHandlers();
		ThemeService.SystemIsDark = RequestedTheme == ApplicationTheme.Dark;
		var (palette, form) = ThemeService.StartupTheme( new ThemeSettings() );
		RequestedTheme = ResolveAppTheme( palette );
		ThemeService.ApplyStartupResources(
			Resources, palette, form, overrides: null, highContrastText: false, deferCompactRemoval: true );
		AppSettingsStore.StartPreload();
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

		TaskScheduler.UnobservedTaskException += ( _, e ) =>
		{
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
		try
		{
			string? dump = HackLogger.WriteCrashDump( source, ex, ClientUpdate.CurrentText, context: context );
			if( logDumpPath )
				HackLogger.Critical( "App", $"Fatal UI unhandled exception; crash dump: {dump ?? "(unavailable)"}" );
			else if( ex is not null )
				HackLogger.Critical( "App", $"Fatal error in {source}: {ex.Message}", ex );
		}
		catch { }
		TerminateIfNotSmokeTest();
	}

	private static bool IsSmokeTestActive()
	{
#if SMOKE_TESTS
		return HackPDM.SmokeTests.SmokeTestRunner.IsEnabled;
#else
		return false;
#endif
	}

	private static void TerminateIfNotSmokeTest()
	{
		if( IsSmokeTestActive() || Interlocked.Exchange( ref _terminating, 1 ) != 0 )
			return;
		RunQuiet( Automation.AutomationHost.Stop );
		RunQuiet( AppComposition.DisposeLocalFilesIfCreated );
		Environment.Exit( 1 );
	}

	internal static async Task ShutdownForUpdateAsync( CancellationToken ct = default )
	{
		await RunSafeAsync( "capture layout state before update exit", async () =>
		{
			if( UiDispatcher.Current.HasThreadAccess )
				WindowStateTracker.CaptureAllTrackedLayouts();
			else
				await UiDispatcher.Current.RunAsync( WindowStateTracker.CaptureAllTrackedLayouts, ct ).ConfigureAwait( false );
		} );
		await FlushAndStopServicesAsync( "before update exit", disposeLocalFiles: true, ct ).ConfigureAwait( false );
	}

	protected override async void OnLaunched( LaunchActivatedEventArgs args )
	{
		try
		{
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
			Window.Activate();
			WindowHelper.FinishActivation( Window, startupPreset );

			EnsureTempDirectoryAsync();
			HackLogger.Info(
				"App",
				$"HackPDM {ClientUpdate.CurrentText} started "
				+ $"(UI config loaded={UIStorage.GlobalData.IsLoadedFromFile}, logs={HackLogger.LogDirectory})" );

			HomePage = new HomeView();
			mainWindow.ContentFrame.Content = HomePage;
			AppComposition.Theme.Attach( Window );
			Automation.AutomationHost.Initialize( Window );
#if SMOKE_TESTS
			if( HackPDM.SmokeTests.SmokeTestRunner.IsEnabled )
				HackPDM.SmokeTests.SmokeTestRunner.Start();
#endif
		}
		catch( Exception ex )
		{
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
		AccessibilityService.ApplyStartupTextScale( accessibility );
	}

	private static void EnsureTempDirectoryAsync()
	{
		if( string.IsNullOrEmpty( PdmConstants.TemporaryPath ) )
			return;
		string tempPath = PdmConstants.TemporaryPath;
		_ = Task.Run( () =>
		{
			try
			{
				Directory.CreateDirectory( tempPath );
			}
			catch( Exception ex )
			{
				HackLogger.Warn( "App", $"Could not create temp dir '{tempPath}': {ex.Message}", ex );
			}
		} );
	}

	private async void MainWindow_Closing( AppWindow sender, AppWindowClosingEventArgs args )
	{
		if( _closeSaveCompleted || IsSmokeTestActive() )
			return;

		args.Cancel = true;
		if( _closeSaveInProgress )
			return;

		_closeSaveInProgress = true;
		if( AppComposition.TryGetWorkflow( out IPdmWorkflowService? workflow ) && workflow is not null )
		{
			if( !await ConfirmCloseIfBusyAsync( workflow ) )
			{
				_closeSaveInProgress = false;
				return;
			}
			await RunSafeAsync( "flush active workflow state on close", () => PrepareWorkflowShutdownAsync( workflow ) );
		}

		CaptureAllStateSafe( logErrors: true );
		try
		{
			await FlushAndStopServicesAsync( "on close", disposeLocalFiles: false );
		}
		finally
		{
			_closeSaveCompleted = true;
			_closeSaveInProgress = false;
		}
		Window?.Close();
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
		RunQuiet( AppComposition.DisposeLocalFilesIfCreated );
		if( IsSmokeTestActive() )
		{
			RunQuiet( Automation.AutomationHost.Stop );
			if( !_closeSaveCompleted )
			{
				_closeSaveCompleted = true;
				CaptureAllStateSafe( logErrors: false );
				_ = UIStorage.BeginFlushFromUiThread();
			}
			return;
		}
		if( _closeSaveCompleted )
		{
			RunQuiet( Automation.AutomationHost.Stop );
			Environment.Exit( 0 );
			return;
		}
		if( _closeSaveInProgress )
			return;
		_closeSaveInProgress = true;
		_closeSaveCompleted = true;

		CaptureAllStateSafe( logErrors: false );
		Task flushTask = RunQuiet( () => UIStorage.BeginFlushFromUiThread(), Task.CompletedTask );
		Task stopAutomationTask = RunQuiet( () => Automation.AutomationHost.StopAsync(), Task.CompletedTask );
		new Thread( () =>
		{
			try
			{
				RunShutdownFlushAsync( flushTask, stopAutomationTask ).GetAwaiter().GetResult();
			}
			catch { }
			Environment.Exit( 0 );
		} )
		{
			IsBackground = false,
			Name = "UIStorageShutdownSave",
		}.Start();
	}

	private static async Task RunShutdownFlushAsync( Task flushTask, Task stopAutomationTask )
	{
		try
		{
			if( AppComposition.TryGetWorkflow( out IPdmWorkflowService? workflow ) && workflow is not null )
				await PrepareWorkflowShutdownAsync( workflow, runOffThread: false ).ConfigureAwait( false );
		}
		catch { }
		try
		{
			await Task.WhenAll( flushTask, stopAutomationTask, HackLogger.FlushAsync() )
				.WaitAsync( TimeSpan.FromSeconds( 4 ) )
				.ConfigureAwait( false );
		}
		catch { }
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
		try
		{
			await HackLogger.FlushAsync().ConfigureAwait( false );
		}
		catch { }
	}

	private static void CaptureAllStateSafe( bool logErrors )
	{
		try
		{
			HomePage?.CaptureLayoutState();
			WindowStateTracker.CaptureAllTrackedLayouts();
		}
		catch( Exception ex )
		{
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
		try
		{
			await action().ConfigureAwait( false );
		}
		catch( Exception ex )
		{
			HackLogger.Warn( "App", $"Could not {what}: {ex.Message}", ex );
		}
	}

	private static void RunQuiet( Action action )
	{
		try
		{
			action();
		}
		catch { }
	}

	private static T RunQuiet<T>( Func<T> action, T fallback )
	{
		try
		{
			return action();
		}
		catch
		{
			return fallback;
		}
	}
}
