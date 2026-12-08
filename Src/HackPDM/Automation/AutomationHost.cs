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
/// Boots the automation surface inside the desktop client: fills <see cref="AutomationRegistry.Shared"/> with the core
/// and UI commands, turns client activity into <see cref="AutomationEvent"/>s, loads in-process plugins and, when
/// enabled, starts the local <see cref="AutomationBridgeServer"/>. Nothing listens unless automation is enabled
/// (see <see cref="AutomationOptions"/>); the in-process registry is always available to code and tests.
/// </summary>
internal static class AutomationHost
{
	private static readonly CancellationTokenSource Shutdown = new();
	private static readonly Lock StopGate = new();
	private static readonly List<Action> DetachActions = [];
	private static AutomationBridgeServer? _bridge;
	private static Task? _stopTask;
	private static int _initialized;

	public static AutomationRegistry Registry => AutomationRegistry.Shared;
	public static AutomationOptions Options { get; private set; } = new();
	public static AutomationBridgeServer? Bridge => _bridge;

	/// <summary>Call once from <see cref="HackApp.OnLaunched"/>, after the main window and home page exist.</summary>
	public static void Initialize( Window mainWindow )
	{
		if( Interlocked.Exchange( ref _initialized, 1 ) != 0 )
			return;
		try
		{
			Options = AutomationOptions.FromEnvironment( AppComposition.Settings );
			AutomationRegistry registry = Registry;
			registry.Policy = Options.Policy;
			registry.IsUiAvailable = static () => HackApp.Window is not null && HackApp.HomePage is not null;
			registry.IsLoggedIn = static () => AppComposition.Session.IsLoggedIn && Core.Odoo.OdooDefaults.Instance.OdooId > 0;

			CoreAutomationCommands.Register( registry, new CoreAutomationServices
			{
				Workflow = () => AppComposition.Workflow,
				EntryDetails = AppComposition.EntryDetails,
				EntryFiles = AppComposition.EntryFiles,
				Settings = AppComposition.Settings,
				Session = AppComposition.Session,
				TrackOperation = TrackOperationAsync,
				CancelOperation = static () => AppComposition.Reporter.CancelSilent(),
				AfterStateChange = () => UiDispatcher.RunOrPost( () => AppComposition.FileManagerState.MarkStale( FileManagerRefresh.All ) ),
			} );
			UiAutomationCommands.Register( registry );

			AutomationWindows.Track( mainWindow );
			HookEvents( registry );

			AutomationPluginLoader.LoadFromEnvironment( new AutomationPluginContext { Registry = registry, Options = Options, Shutdown = Shutdown.Token } );

			if( Options.BridgeEnabled )
			{
				AutomationBridgeServer bridge = new( registry, Options );
				bool stopped;
				lock( StopGate )
					stopped = _stopTask is not null;
				if( stopped )
				{
					_ = Task.Run( async () =>
					{
						try { await bridge.DisposeAsync().ConfigureAwait( false ); }
						catch { }
					} );
				}
				else
				{
					_bridge = bridge;
					ScheduleBridgeStart( mainWindow, bridge );
				}
			}
			HackLogger.Info( "Automation", $"Automation ready: {registry.Count} commands, bridge {( Options.BridgeEnabled ? $"on (pipe '{Options.PipeName}', deferred until first frame)" : "off" )}, policy readOnly={Options.Policy.ReadOnly} destructive={Options.Policy.AllowDestructive}" );
		}
		catch( Exception e )
		{
			// automation must never stop the client from starting
			HackLogger.Error( "Automation", $"Automation setup failed: {e.Message}", e );
		}
	}

	private static void ScheduleBridgeStart( Window mainWindow, AutomationBridgeServer bridge )
	{
		DispatcherQueue queue = mainWindow.DispatcherQueue;
		void EnqueueLowPriorityStart()
		{
			if( Shutdown.IsCancellationRequested )
				return;
			if( !queue.TryEnqueue( DispatcherQueuePriority.Low, () => TryStartDeferredBridge( bridge ) ) )
				TryStartDeferredBridge( bridge );
		}

		if( HackApp.HomePage is { } home )
		{
			if( home.IsLoaded )
			{
				EnqueueLowPriorityStart();
				return;
			}
			RoutedEventHandler? onLoaded = null;
			onLoaded = ( _, _ ) =>
			{
				home.Loaded -= onLoaded;
				EnqueueLowPriorityStart();
			};
			home.Loaded += onLoaded;
			bool attached;
			lock( StopGate )
			{
				attached = _stopTask is null;
				if( attached )
					DetachActions.Add( () => UiDispatcher.RunOrPost( () =>
					{
						try { home.Loaded -= onLoaded; }
						catch { }
					} ) );
			}
			if( !attached )
				home.Loaded -= onLoaded;
			return;
		}

		EnqueueLowPriorityStart();
	}

	private static void TryStartDeferredBridge( AutomationBridgeServer bridge )
	{
		if( Shutdown.IsCancellationRequested )
			return;
		lock( StopGate )
		{
			if( _stopTask is not null || !ReferenceEquals( _bridge, bridge ) )
				return;
		}
		try
		{
			bridge.Start();
		}
		catch( ObjectDisposedException ) { }
		catch( Exception e )
		{
			HackLogger.Error( "Automation", $"Deferred automation bridge start failed: {e.Message}", e );
		}
	}

	/// <summary>Asynchronously stops the bridge, detaches event subscriptions, and cancels plugins without blocking the calling thread.</summary>
	public static Task StopAsync( CancellationToken ct = default )
	{
		Task stopTask;
		lock( StopGate )
			stopTask = _stopTask ??= StopCoreAsync();
		return ct.CanBeCanceled ? stopTask.WaitAsync( ct ) : stopTask;
	}

	/// <summary>Non-blocking fallback that initiates bounded background shutdown; safe to call more than once.</summary>
	public static void Stop()
		=> _ = StopAsync();

	private static async Task StopCoreAsync()
	{
		Action[] detach;
		lock( StopGate )
		{
			detach = [ .. DetachActions ];
			DetachActions.Clear();
		}
		foreach( Action action in detach )
		{
			try { action(); }
			catch( Exception ex ) { HackLogger.Warn( "Automation", $"Failed to detach automation event handler: {ex.Message}", ex ); }
		}

		AutomationBridgeServer? bridge = Interlocked.Exchange( ref _bridge, null );
		bridge?.CleanupDiscoveryFile();

		try { Shutdown.Cancel(); }
		catch( ObjectDisposedException ) { }
		catch( Exception ex ) { HackLogger.Warn( "Automation", $"Error cancelling automation shutdown: {ex.Message}", ex ); }

		if( bridge is not null )
		{
			await Task.Run( async () =>
			{
				try
				{
					await bridge.DisposeAsync().AsTask().WaitAsync( TimeSpan.FromSeconds( 2 ) ).ConfigureAwait( false );
				}
				catch( TimeoutException ex )
				{
					HackLogger.Warn( "Automation", $"Timed out stopping automation bridge: {ex.Message}" );
				}
				catch( Exception ex )
				{
					HackLogger.Warn( "Automation", $"Error stopping automation bridge: {ex.Message}", ex );
				}
			} ).ConfigureAwait( false );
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

		Action<StatusMessage, string> onReporterLogged = ( status, message ) =>
		{
			// PROCESSING lines are high-volume progress chatter; keep them but they are easy to filter by 'status'
			events.Publish( "status.log", new { status = status.ToString(), message } );
		};
		AppComposition.Reporter.Logged += onReporterLogged;
		detach.Add( () => AppComposition.Reporter.Logged -= onReporterLogged );

		Action<BasicStatusMessage> onSessionMessage = m =>
			events.Publish( "session.message", new { status = m.Status.ToString(), m.Category, m.Message } );
		AppComposition.Session.MessageLogged += onSessionMessage;
		detach.Add( () => AppComposition.Session.MessageLogged -= onSessionMessage );

		Action<MessageBox.OpenDialog, bool, DialogResult?> onDialogChanged = ( dialog, opened, result ) =>
		{
			if( opened )
				events.Publish( "dialog.opened", UiAutomationCommands.DescribeDialog( dialog ) );
			else
				events.Publish( "dialog.closed", new { id = dialog.Id, caption = dialog.Caption, result = result?.ToString() } );
		};
		MessageBox.DialogChanged += onDialogChanged;
		detach.Add( () => MessageBox.DialogChanged -= onDialogChanged );

		Action<int, Window, bool> onWindowChanged = ( id, window, opened ) =>
			events.Publish( opened ? "window.opened" : "window.closed", new { windowId = id, title = SafeTitle( window ) } );
		AutomationWindows.Changed += onWindowChanged;
		detach.Add( () => AutomationWindows.Changed -= onWindowChanged );

		if( HackApp.HomePage is { } home )
		{
			NavigatedEventHandler onNavigated = ( _, e ) =>
				events.Publish( "ui.navigated", new { page = e.SourcePageType?.Name, railItem = home.CurrentMenu.ToString() } );
			home.ContentFrame.Navigated += onNavigated;
			detach.Add( () => UiDispatcher.RunOrPost( () =>
			{
				try { home.ContentFrame.Navigated -= onNavigated; }
				catch { }
			} ) );
		}

		Action<IReadOnlyList<LocalFileChange>> onLocalFilesChanged = batch =>
			events.Publish( "vault.changed", new
			{
				count = batch.Count,
				changes = batch.Take( 25 ).Select( c => new { kind = c.Kind.ToString(), path = c.FullPath } ).ToList(),
			} );
		AppComposition.LocalFiles.Changed += onLocalFilesChanged;
		detach.Add( () => AppComposition.LocalFiles.Changed -= onLocalFilesChanged );

		Action<AutomationCommandInfo, AutomationContext, AutomationResult> onRegistryInvoked = ( info, ctx, result ) =>
		{
			if( !info.IsReadOnly )
				events.Publish( "automation.invoked", new { command = info.Name, caller = ctx.Caller, ok = result.Ok, error = result.ErrorCode }, ctx.CallId );
		};
		registry.Invoked += onRegistryInvoked;
		detach.Add( () => registry.Invoked -= onRegistryInvoked );

		bool alreadyStopped;
		lock( StopGate )
		{
			alreadyStopped = _stopTask is not null;
			if( !alreadyStopped )
				DetachActions.AddRange( detach );
		}
		if( alreadyStopped )
		{
			foreach( Action action in detach )
			{
				try { action(); }
				catch { }
			}
		}
	}

	private static string? SafeTitle( Window window )
	{
		try { return window.Title; }
		catch { return null; }
	}
}
