using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.Core.Theming;
using HackPDM.Dialogs;
using HackPDM.Infrastructure;
using HackPDM.Shell;
using HackPDM.Storage;
using HackPDM.Themes;
using HackPDM.Windowing;

using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace HackPDM;

/// <summary>Application entry point, crash handlers, startup theme setup, and main window lifecycle.</summary>
public sealed partial class HackApp : Application
{
	public static HomeView? HomePage;
	public static Window? Window;

	private bool _closeSaveCompleted;
	private bool _closeSaveInProgress;
	private static int _terminating;

	/// <summary>Roboto, the Material type face used by the app; shipped by Uno.Fonts.Roboto with the Material feature.</summary>
	internal const string RobotoFontFamily = "ms-appx:///Uno.Fonts.Roboto/Fonts/Roboto-Regular.ttf#Roboto";

	public HackApp()
	{
#if !WINDOWS
		// plain TextBlocks on the desktop build default to Open Sans (set by the Uno SDK); match the Material styles
		Uno.UI.FeatureConfiguration.Font.DefaultTextFontFamily = RobotoFontFamily;
#endif
		InitializeComponent();
#if !WINDOWS
		SupplementalBindableMetadataProvider.Install();
#endif
		RegisterCrashHandlers();
		// before RequestedTheme is set below it still holds the system's light/dark setting
		ThemeService.SystemIsDark = RequestedTheme == ApplicationTheme.Dark;
		var (palette, form) = ThemeService.StartupTheme( new ThemeSettings() );
		bool dark = ThemePresets.Palette( palette ).IsDark;
		RequestedTheme = dark ? ApplicationTheme.Dark : ApplicationTheme.Light;
		ThemeService.ApplyStartupResources( Resources, palette, form, overrides: null, highContrastText: false, deferCompactRemoval: true );
		AppSettingsStore.StartPreload();
	}

	private void RegisterCrashHandlers()
	{
		UnhandledException += ( _, e ) =>
		{
			try
			{
				string? dump = HackLogger.WriteCrashDump(
					"App.UnhandledException",
					e.Exception,
					ClientUpdate.CurrentText,
					context: $"ActivePage={HomePage?.ContentFrame.CurrentSourcePageType?.Name ?? "none"}" );
				HackLogger.Critical( "App", $"Fatal UI unhandled exception; crash dump: {dump ?? "(unavailable)"}" );
			}
			catch { }
			TerminateIfNotSmokeTest();
		};

		AppDomain.CurrentDomain.UnhandledException += ( _, e ) =>
		{
			try
			{
				HackLogger.WriteCrashDump(
					"AppDomain.UnhandledException",
					e.ExceptionObject as Exception,
					ClientUpdate.CurrentText,
					context: $"IsTerminating={e.IsTerminating}" );
			}
			catch { }
			TerminateIfNotSmokeTest();
		};

		TaskScheduler.UnobservedTaskException += ( _, e ) =>
		{
			HackLogger.Error( "TaskScheduler", "Unobserved task exception", e.Exception );
			e.SetObserved();
		};
	}

	private static bool IsSmokeTestActive()
	{
#if SMOKE_TESTS
		return HackPDM.SmokeTests.SmokeTestRunner.IsEnabled;
#else
		return false;
#endif
	}

	private static void StartSmokeTestsIfEnabled()
	{
#if SMOKE_TESTS
		if( HackPDM.SmokeTests.SmokeTestRunner.IsEnabled )
			HackPDM.SmokeTests.SmokeTestRunner.Start();
#endif
	}

	private static void TerminateIfNotSmokeTest()
	{
		if( IsSmokeTestActive() )
			return;
		if( Interlocked.Exchange( ref _terminating, 1 ) != 0 )
			return;
		try { Automation.AutomationHost.Stop(); } catch { }
		try { AppComposition.DisposeLocalFilesIfCreated(); } catch { }
		Environment.Exit( 1 );
	}

	internal static async Task ShutdownForUpdateAsync( CancellationToken ct = default )
	{
		try
		{
			if( UiDispatcher.Current.HasThreadAccess )
				WindowStateTracker.CaptureAllTrackedLayouts();
			else
				await UiDispatcher.Current.RunAsync( WindowStateTracker.CaptureAllTrackedLayouts, ct ).ConfigureAwait( false );
		}
		catch( Exception ex )
		{
			HackLogger.Warn( "App", $"Could not capture layout state before update exit: {ex.Message}", ex );
		}

		try
		{
			await UIStorage.FlushAsync( ct ).ConfigureAwait( false );
		}
		catch( Exception ex )
		{
			HackLogger.Warn( "App", $"Could not flush UI config before update exit: {ex.Message}", ex );
		}

		try
		{
			await Automation.AutomationHost.StopAsync( ct ).WaitAsync( TimeSpan.FromSeconds( 3 ), ct ).ConfigureAwait( false );
		}
		catch( Exception ex )
		{
			HackLogger.Warn( "App", $"Could not stop automation host before update exit: {ex.Message}", ex );
		}

		try { AppComposition.DisposeLocalFilesIfCreated(); } catch { }

		try
		{
			await HackLogger.FlushAsync().ConfigureAwait( false );
		}
		catch
		{
		}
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

			ThemeSettings savedTheme = UIStorage.GlobalData.Theme;
			AccessibilitySettings accessibility = UIStorage.GlobalData.Accessibility;
#if !WINDOWS
			var (palette, _) = ThemeService.StartupTheme( savedTheme );
			bool dark = ThemePresets.Palette( palette ).IsDark;
			ApplicationTheme targetTheme = dark ? ApplicationTheme.Dark : ApplicationTheme.Light;
			try
			{
				if( RequestedTheme != targetTheme )
					RequestedTheme = targetTheme;
			}
			catch
			{
			}
#endif
			ThemeService.ApplyStartupResources( Resources, savedTheme, accessibility, deferCompactRemoval: false );
			AccessibilityService.ApplyStartupTextScale( accessibility );
			AppComposition.InitializeDefaults();

			WindowPreset startupPreset = WindowHelper.ApplyMainWindowStartupState( Window, WindowHelper.Presets.ProfileManager );
			Window.Activate();
			WindowHelper.FinishActivation( Window, startupPreset );

			if( !string.IsNullOrEmpty( PdmConstants.TemporaryPath ) )
			{
				string tempPath = PdmConstants.TemporaryPath;
				_ = Task.Run( () =>
				{
					try { Directory.CreateDirectory( tempPath ); }
					catch( Exception ex ) { HackLogger.Warn( "App", $"Could not create temporary directory '{tempPath}': {ex.Message}", ex ); }
				} );
			}
			HackLogger.Info( "App", $"HackPDM {ClientUpdate.CurrentText} started (UI config loaded={UIStorage.GlobalData.IsLoadedFromFile}, logs={HackLogger.LogDirectory})" );

			HomePage = new HomeView();
			mainWindow.ContentFrame.Content = HomePage;
			AppComposition.Theme.Attach( Window );
			Automation.AutomationHost.Initialize( Window );

			StartSmokeTestsIfEnabled();
		}
		catch( Exception ex )
		{
			try
			{
				HackLogger.WriteCrashDump( "App.OnLaunched", ex, ClientUpdate.CurrentText );
				HackLogger.Critical( "App", $"Fatal error during application launch: {ex.Message}", ex );
			}
			catch
			{
			}
			TerminateIfNotSmokeTest();
		}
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
			if( workflow.HasActiveCommit )
			{
				bool confirm = await AppComposition.Dialogs.ConfirmAsync(
					"A commit operation is currently running or paused. Closing now will cancel the commit and roll back uncommitted server staging.\n\nClose anyway?",
					"Commit In Progress",
					MessageBoxIcon.Warning );
				if( !confirm )
				{
					_closeSaveInProgress = false;
					return;
				}
			}
			else if( workflow.OperationLock.IsLocked )
			{
				string opName = workflow.OperationLock.ActiveOperation ?? "A PDM operation";
				bool confirm = await AppComposition.Dialogs.ConfirmAsync(
					$"{opName} is currently in progress. Closing now will cancel it.\n\nClose anyway?",
					"Operation In Progress",
					MessageBoxIcon.Warning );
				if( !confirm )
				{
					_closeSaveInProgress = false;
					return;
				}
			}

			try
			{
				await PrepareWorkflowShutdownAsync( workflow );
			}
			catch( Exception ex )
			{
				HackLogger.Warn( "App", $"Could not flush active workflow state on close: {ex.Message}", ex );
			}
		}

		CaptureAllStateSafe( logErrors: true );

		try
		{
			await UIStorage.FlushAsync();
		}
		catch( Exception ex )
		{
			HackLogger.Warn( "App", $"Could not save UI config on close: {ex.Message}", ex );
		}

		try
		{
			await Automation.AutomationHost.StopAsync().WaitAsync( TimeSpan.FromSeconds( 3 ) );
		}
		catch( Exception ex )
		{
			HackLogger.Warn( "App", $"Could not stop automation host cleanly on close: {ex.Message}", ex );
		}

		try
		{
			await HackLogger.FlushAsync();
		}
		catch
		{
		}
		finally
		{
			_closeSaveCompleted = true;
			_closeSaveInProgress = false;
		}
		Window?.Close();
	}

	private void Window_Closed( object sender, WindowEventArgs args )
	{
		try { AppComposition.DisposeLocalFilesIfCreated(); } catch { }
		if( IsSmokeTestActive() )
		{
			try { Automation.AutomationHost.Stop(); } catch { }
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
			try { Automation.AutomationHost.Stop(); } catch { }
			Environment.Exit( 0 );
			return;
		}

		if( _closeSaveInProgress )
			return;
		_closeSaveInProgress = true;
		_closeSaveCompleted = true;

		// Fallback if Closed arrived without AppWindow.Closing: snapshot on UI thread and start async stop/flush before exiting.
		CaptureAllStateSafe( logErrors: false );

		Task flushTask = Task.CompletedTask;
		try { flushTask = UIStorage.BeginFlushFromUiThread(); } catch { }
		Task stopAutomationTask = Task.CompletedTask;
		try { stopAutomationTask = Automation.AutomationHost.StopAsync(); } catch { }

		Thread saveThread = new( () =>
		{
			try
			{
				Task.Run( async () =>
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
				} ).GetAwaiter().GetResult();
			}
			catch { }
			Environment.Exit( 0 );
		} )
		{
			IsBackground = false,
			Name = "UIStorageShutdownSave",
		};
		saveThread.Start();
	}

	private static void CaptureAllStateSafe( bool logErrors )
	{
		try
		{
			HomePage?.CaptureLayoutState();
			WindowHelper.CaptureAllTrackedWindows();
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
			await workflow.WaitActiveCommitCleanupAsync( TimeSpan.FromSeconds( 3 ) ).ConfigureAwait( false );
	}
}
