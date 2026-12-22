using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Automation;
using HackPDM.Core.Configuration;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.Dialogs;
using HackPDM.Infrastructure;
using HackPDM.Shell;

using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Navigation;

namespace HackPDM.Automation;

/// <summary>
/// Boots the automation surface inside the desktop client: registers core/UI commands, bridges client
/// activity to <see cref="AutomationEvent"/>s, loads plugins, and starts <see cref="AutomationBridgeServer"/>.
/// </summary>
internal static class AutomationHost
{
	private const string LogCategory = "Automation";

	private static readonly CancellationTokenSource Shutdown = new();
	private static readonly Lock StopGate = new();
	private static readonly List<Action> DetachActions = [];
	private static AutomationBridgeServer? _bridge;
	private static TaskCompletionSource? s_bridgeStartGate;
	private static Task? _stopTask;
	private static Task? s_stopRunnerTask;
	private static int _initialized;

	public static AutomationRegistry Registry => AutomationRegistry.Shared;
	public static AutomationOptions Options { get; private set; } = new();
	public static AutomationBridgeServer? Bridge => _bridge;

	/// <summary>Call once from <see cref="HackApp.OnLaunched"/>, after the main window and home page exist.</summary>
	public static void Initialize( Window mainWindow )
	{
		if( Interlocked.Exchange( ref _initialized, 1 ) != 0 )
			return;
		try {
			Options = AutomationOptions.FromEnvironment( AppComposition.Settings );
			AutomationRegistry registry = Registry;
			registry.Policy = Options.Policy;
			registry.IsUiAvailable = static () => HackApp.Window is not null && HackApp.HomePage is not null;
			registry.IsLoggedIn = static () => AppComposition.Session.IsLoggedIn && Core.Odoo.OdooDefaults.Instance.OdooId > 0;

			CoreAutomationCommands.Register( registry, new CoreAutomationServices {
				Workflow = static () => AppComposition.Workflow,
				EntryDetails = AppComposition.EntryDetails,
				EntryFiles = AppComposition.EntryFiles,
				Settings = AppComposition.Settings,
				Session = AppComposition.Session,
				Telemetry = AppComposition.Telemetry,
				TrackOperation = TrackOperationAsync,
				CancelOperation = static () => AppComposition.Reporter.CancelSilent(),
				AfterStateChange = static () => UiDispatcher.RunOrPost(
					static () => AppComposition.FileManagerState.MarkStale( FileManagerRefresh.All ) ),
			} );
			UiAutomationCommands.Register( registry );

			AutomationWindows.Track( mainWindow );
			HookEvents( registry );
			AutomationPluginLoader.LoadFromEnvironment(
				new AutomationPluginContext { Registry = registry, Options = Options, Shutdown = Shutdown.Token } );

			if( Options.BridgeEnabled )
				StartBridgeDeferred( mainWindow, registry );

			string bridgeNote = Options.BridgeEnabled
				? $"on (pipe '{Options.PipeName}', deferred until first frame)"
				: "off";
			HackLogger.Info(
				LogCategory,
				$"Automation ready: {registry.Count} commands, bridge {bridgeNote}, "
				+ $"policy readOnly={Options.Policy.ReadOnly} destructive={Options.Policy.AllowDestructive}" );
		} catch( Exception ex ) {
			HackLogger.Error( LogCategory, $"Automation setup failed: {ex.Message}", ex );
		}
	}

	public static Task StopAsync( CancellationToken ct = default )
	{
		Task stopTask = InitiateStop();
		return ct.CanBeCanceled ? stopTask.WaitAsync( ct ) : stopTask;
	}

	public static void Stop()
	{
		InitiateStopCore();
	}

	private static Task InitiateStop()
	{
		InitiateStopCore();
		lock( StopGate ) {
			return _stopTask!;
		}
	}

	private static void InitiateStopCore()
	{
		TaskCompletionSource stopTcs;
		Action[] detach;
		AutomationBridgeServer? bridge;
		Task? pendingStart;

		lock( StopGate ) {
			if( _stopTask is not null ) {
				return;
			}
			stopTcs = new TaskCompletionSource( TaskCreationOptions.RunContinuationsAsynchronously );
			_stopTask = stopTcs.Task;
			detach = [ .. DetachActions ];
			DetachActions.Clear();
			bridge = _bridge;
			_bridge = null;
			pendingStart = s_bridgeStartGate?.Task;
		}

		Volatile.Write( ref s_stopRunnerTask, StopCoreAsync( detach, bridge, pendingStart, stopTcs ) );
	}

	private static void StartBridgeDeferred( Window mainWindow, AutomationRegistry registry )
	{
		AutomationBridgeServer bridge;
		lock( StopGate ) {
			if( _stopTask is not null ) {
				return;
			}
			bridge = new AutomationBridgeServer( registry, Options );
			_bridge = bridge;
		}

		void EnqueueStart()
		{
			if( Shutdown.IsCancellationRequested )
				return;
			if( !mainWindow.DispatcherQueue.TryEnqueue( DispatcherQueuePriority.Low, () => TryStartDeferredBridge( bridge ) ) )
				TryStartDeferredBridge( bridge );
		}

		if( HackApp.HomePage is not { IsLoaded: false } home ) {
			EnqueueStart();
			return;
		}

		RoutedEventHandler? onLoaded = null;
		onLoaded = ( _, _ ) => {
			home.Loaded -= onLoaded;
			EnqueueStart();
		};
		home.Loaded += onLoaded;
		if( !TryRegisterDetach( [ DetachOnUi( () => home.Loaded -= onLoaded ) ] ) )
			home.Loaded -= onLoaded;
	}

	private static void TryStartDeferredBridge( AutomationBridgeServer bridge )
	{
		if( Shutdown.IsCancellationRequested ) {
			return;
		}

		TaskCompletionSource startGate = new( TaskCreationOptions.RunContinuationsAsynchronously );
		lock( StopGate ) {
			if( _stopTask is not null || !ReferenceEquals( _bridge, bridge ) || s_bridgeStartGate is not null ) {
				return;
			}
			s_bridgeStartGate = startGate;
		}

		try {
			bridge.Start();
		} catch( ObjectDisposedException ) {
		} catch( Exception ex ) {
			HackLogger.Error( LogCategory, $"Deferred automation bridge start failed: {ex.Message}", ex );
		} finally {
			lock( StopGate ) {
				if( ReferenceEquals( s_bridgeStartGate, startGate ) ) {
					s_bridgeStartGate = null;
				}
			}
			startGate.TrySetResult();
		}
	}

	private static async Task StopCoreAsync(
		Action[] detach,
		AutomationBridgeServer? bridge,
		Task? pendingStart,
		TaskCompletionSource stopTcs )
	{
		try {
			foreach( Action action in detach ) {
				RunWarned( action, "Failed to detach automation event handler" );
			}

			bridge?.CleanupDiscoveryFile();
			RunWarned( Shutdown.Cancel, "Error cancelling automation shutdown", ignoreDisposed: true );

			if( pendingStart is not null ) {
				await WaitPendingBridgeStartAsync( pendingStart ).ConfigureAwait( false );
			}

			if( bridge is not null ) {
				await Task.Run( () => DisposeBridgeAsync( bridge ) ).ConfigureAwait( false );
			}
		} catch( Exception ex ) {
			HackLogger.Warn( LogCategory, $"Error stopping automation host: {ex.Message}", ex );
		} finally {
			stopTcs.TrySetResult();
		}
	}

	private static async Task WaitPendingBridgeStartAsync( Task pendingStart )
	{
		try {
			await pendingStart.WaitAsync( TimeSpan.FromSeconds( 2 ) ).ConfigureAwait( false );
		} catch( TimeoutException ex ) {
			HackLogger.Warn( LogCategory, $"Timed out waiting for deferred automation bridge start during shutdown: {ex.Message}" );
		} catch( Exception ex ) {
			HackLogger.Warn( LogCategory, $"Error waiting for deferred automation bridge start during shutdown: {ex.Message}", ex );
		}
	}

	private static async Task DisposeBridgeAsync( AutomationBridgeServer bridge )
	{
		try {
			await bridge.DisposeAsync().AsTask().WaitAsync( TimeSpan.FromSeconds( 2 ) ).ConfigureAwait( false );
		} catch( TimeoutException ex ) {
			HackLogger.Warn( LogCategory, $"Timed out stopping automation bridge: {ex.Message}" );
		} catch( Exception ex ) {
			HackLogger.Warn( LogCategory, $"Error stopping automation bridge: {ex.Message}", ex );
		}
	}

	private static async Task<OperationOutcome> TrackOperationAsync( Func<Task> operation )
	{
		using Status.StatusWindowReporter.OperationScope scope = AppComposition.Reporter.BeginTrackingScope();
		await operation().ConfigureAwait( false );
		return new OperationOutcome( scope.CompletedWithoutErrors, scope.HasErrors, scope.WasCancelled );
	}

	private static void HookEvents( AutomationRegistry registry )
	{
		AutomationEventHub events = registry.Events;
		List<Action> detach = [];

		void Sub<THandler>( Action<THandler> add, Action<THandler> remove, THandler handler )
		{
			add( handler );
			detach.Add( () => remove( handler ) );
		}

		Sub<Action<StatusMessage, string>>(
			static h => AppComposition.Reporter.Logged += h, static h => AppComposition.Reporter.Logged -= h,
			( status, message ) => events.Publish( "status.log", new { status = status.ToString(), message } ) );

		Sub<Action<BasicStatusMessage>>(
			static h => AppComposition.Session.MessageLogged += h, static h => AppComposition.Session.MessageLogged -= h,
			m => events.Publish( "session.message", new { status = m.Status.ToString(), m.Category, m.Message } ) );

		Sub<Action<MessageBox.OpenDialog, bool, DialogResult?>>(
			static h => MessageBox.DialogChanged += h, static h => MessageBox.DialogChanged -= h,
			( dialog, opened, result ) => events.Publish(
				opened ? "dialog.opened" : "dialog.closed",
				opened
					? UiAutomationCommands.DescribeDialog( dialog )
					: new { id = dialog.Id, caption = dialog.Caption, result = result?.ToString() } ) );

		Sub<Action<int, Window, bool>>(
			static h => AutomationWindows.Changed += h, static h => AutomationWindows.Changed -= h,
			( id, window, opened ) => events.Publish(
				opened ? "window.opened" : "window.closed",
				new { windowId = id, title = AutomationSafe.TryGet( () => window.Title ) } ) );

		if( HackApp.HomePage is { } home ) {
			NavigatedEventHandler onNavigated = ( _, e ) => events.Publish(
				"ui.navigated", new { page = e.SourcePageType?.Name, railItem = home.CurrentMenu.ToString() } );
			home.ContentFrame.Navigated += onNavigated;
			detach.Add( DetachOnUi( () => home.ContentFrame.Navigated -= onNavigated ) );
		}

		Sub<Action<IReadOnlyList<LocalFileChange>>>(
			static h => AppComposition.LocalFiles.Changed += h,
			static h => {
				if( AppComposition.TryGetLocalFiles( out LocalFileWatcher? localFiles ) ) {
					localFiles.Changed -= h;
				}
			},
			batch => events.Publish( "vault.changed", new {
				count = batch.Count,
				changes = batch.Take( 25 ).Select( static c => new { kind = c.Kind.ToString(), path = c.FullPath } ).ToList(),
			} ) );

		Sub<Action<AutomationCommandInfo, AutomationContext, AutomationResult>>(
			h => registry.Invoked += h, h => registry.Invoked -= h,
			( info, ctx, result ) => {
				if( !info.IsReadOnly ) {
					events.Publish(
						"automation.invoked",
						new { command = info.Name, caller = ctx.Caller, ok = result.Ok, error = result.ErrorCode },
						ctx.CallId );
				}
			} );

		if( !TryRegisterDetach( detach ) ) {
			foreach( Action action in detach )
				AutomationSafe.RunQuiet( action );
		}
	}

	private static Action DetachOnUi( Action remove )
		=> () => UiDispatcher.RunOrPost( () => AutomationSafe.RunQuiet( remove ) );

	private static bool TryRegisterDetach( IEnumerable<Action> detach )
	{
		lock( StopGate ) {
			if( _stopTask is not null )
				return false;
			DetachActions.AddRange( detach );
			return true;
		}
	}

	private static void RunWarned( Action action, string prefix, bool ignoreDisposed = false )
	{
		try {
			action();
		} catch( ObjectDisposedException ) when( ignoreDisposed ) {
		} catch( Exception ex ) {
			HackLogger.Warn( LogCategory, $"{prefix}: {ex.Message}", ex );
		}
	}
}