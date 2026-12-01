using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Common;
using HackPDM.Core.Automation;
using HackPDM.Core.Configuration;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;

using Microsoft.UI.Xaml;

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
	private static AutomationBridgeServer? _bridge;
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
				AfterStateChange = () => UiDispatcher.RunOrPost( () => AppComposition.FileManagerState.MarkStale( FileManagerRefresh.All ) ),
			} );
			UiAutomationCommands.Register( registry );

			AutomationWindows.Track( mainWindow );
			HookEvents( registry );

			AutomationPluginLoader.LoadFromEnvironment( new AutomationPluginContext { Registry = registry, Options = Options, Shutdown = Shutdown.Token } );

			if( Options.BridgeEnabled )
			{
				_bridge = new AutomationBridgeServer( registry, Options );
				_bridge.Start();
			}
			HackLogger.Info( "Automation", $"Automation ready: {registry.Count} commands, bridge {( Options.BridgeEnabled ? $"on (pipe '{Options.PipeName}')" : "off" )}, policy readOnly={Options.Policy.ReadOnly} destructive={Options.Policy.AllowDestructive}" );
		}
		catch( Exception e )
		{
			// automation must never stop the client from starting
			HackLogger.Error( "Automation", $"Automation setup failed: {e.Message}", e );
		}
	}

	/// <summary>Stops the bridge and plugins; safe to call more than once.</summary>
	public static void Stop()
	{
		try { Shutdown.Cancel(); }
		catch { }
		if( Interlocked.Exchange( ref _bridge, null ) is { } bridge )
		{
			try { bridge.DisposeAsync().AsTask().Wait( TimeSpan.FromSeconds( 2 ) ); }
			catch { }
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

		AppComposition.Reporter.Logged += ( status, message ) =>
		{
			// PROCESSING lines are high-volume progress chatter; keep them but they are easy to filter by 'status'
			events.Publish( "status.log", new { status = status.ToString(), message } );
		};

		AppComposition.Session.MessageLogged += m =>
			events.Publish( "session.message", new { status = m.Status.ToString(), m.Category, m.Message } );

		MessageBox.DialogChanged += ( dialog, opened, result ) =>
		{
			if( opened )
				events.Publish( "dialog.opened", UiAutomationCommands.DescribeDialog( dialog ) );
			else
				events.Publish( "dialog.closed", new { id = dialog.Id, caption = dialog.Caption, result = result?.ToString() } );
		};

		AutomationWindows.Changed += ( id, window, opened ) =>
			events.Publish( opened ? "window.opened" : "window.closed", new { windowId = id, title = SafeTitle( window ) } );

		if( HackApp.HomePage is { } home )
		{
			home.ContentFrame.Navigated += ( _, e ) =>
				events.Publish( "ui.navigated", new { page = e.SourcePageType?.Name, railItem = home.CurrentMenu.ToString() } );
		}

		AppComposition.LocalFiles.Changed += batch =>
			events.Publish( "vault.changed", new
			{
				count = batch.Count,
				changes = batch.Take( 25 ).Select( c => new { kind = c.Kind.ToString(), path = c.FullPath } ).ToList(),
			} );

		registry.Invoked += ( info, ctx, result ) =>
		{
			if( !info.IsReadOnly )
				events.Publish( "automation.invoked", new { command = info.Name, caller = ctx.Caller, ok = result.Ok, error = result.ErrorCode }, ctx.CallId );
		};
	}

	private static string? SafeTitle( Window window )
	{
		try { return window.Title; }
		catch { return null; }
	}
}
