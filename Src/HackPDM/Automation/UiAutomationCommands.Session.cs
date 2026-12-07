using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Automation;
using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.Login;
using HackPDM.Shell;

namespace HackPDM.Automation;

internal static partial class UiAutomationCommands
{
	private static readonly SemaphoreSlim SessionGate = new( 1, 1 );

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
			( a, ctx, token ) => RunWithSessionGateAsync( "Sign In", token, async () =>
			{
				string? address = a.String( "address" );
				string? port = a.String( "port" );
				bool? https = a.Bool( "https" );
				string? db = a.String( "database" );
				string? user = a.String( "user" );
				string? pass = a.String( "password" );
				string? vault = a.String( "vault_path" );
				bool hasEndpoint = a.Has( "address" ) || a.Has( "port" ) || a.Has( "https" );

				// Navigate to ProfileManager and ensure it is idle BEFORE mutating OdooDefaults / session state
				await EnsureProfileManagerReadyAsync( "ProfileManagerViewModel is busy (login or connection test already in progress)", token );

				using( AppComposition.OperationLock.AcquireOrThrow( "Sign In" ) )
				{
					bool vaultChanged = await Task.Run( () =>
					{
						OdooDefaults odoo = OdooDefaults.Instance;
						if( address is not null )
							odoo.OdooAddress = address;
						if( port is not null )
							odoo.OdooPort = port;
						if( https is bool useHttps )
							odoo.OdooUseHttps = useHttps;
						if( db is not null )
							odoo.OdooDb = db;
						if( user is not null )
							odoo.OdooUser = user;
						if( pass is not null )
							odoo.OdooPass = pass;
						if( hasEndpoint )
							odoo.OdooUrl = OdooEndpoint.BuildUrl( odoo.OdooAddress?.Trim() ?? "", odoo.OdooPort?.Trim() ?? "", odoo.OdooUseHttps );

						bool changed = false;
						if( vault is { Length: > 0 } )
						{
							Directory.CreateDirectory( vault );
							changed = !string.Equals( HackDefaults.Instance.PwaPathAbsolute, vault, PwaPaths.PathComparison );
							HackDefaults.Instance.PwaPathAbsolute = vault;
						}

						// Reset cached login state so OdooDefaults.InitializeLoginAsync performs a fresh login
						odoo.OdooId = 0;
						odoo.Lookups = OdooLookupCache.Empty;
						return changed;
					}, token );

					await ResetSessionUiStateAsync( clearSearch: false, token );

					if( vaultChanged )
						await AppComposition.OnVaultPathChangedAsync().WaitAsync( token );
				}

				TimeSpan timeout = TimeSpan.FromMilliseconds( a.Int( "timeout_ms", 120_000 ) );
				object? outcome = await InvokeVmCommandInScopeAsync( a, ctx, token, nameof( ProfileManagerViewModel ), "Login" ).WaitAsync( timeout, token );

				bool loggedIn = AppComposition.Session.IsLoggedIn && OdooDefaults.Instance.OdooId > 0;
				if( loggedIn )
				{
					await UiThread.WaitUntilAsync(
						() => HackApp.HomePage?.ContentFrame.Content is FileManager.HackFileManagerView fm
							&& fm.IsLoaded
							&& fm.ViewModel.IsTreeLoaded
							&& !fm.ViewModel.IsEntriesLoading
							&& ( fm.TreeSelectionTask is null || fm.TreeSelectionTask.IsCompleted ),
						TimeSpan.FromSeconds( 15 ),
						token,
						pollMs: 25 );
				}
				ctx.Emit( "session.changed", new { loggedIn } );
				return (object)new
				{
					loggedIn,
					loginError = OdooDefaults.Instance.LoginError,
					versionMismatch = AppComposition.Session.VersionMismatchMessage,
					messages = AppComposition.Session.LastErrors.TakeLast( 15 ).Select( m => new { status = m.Status.ToString(), m.Category, m.Message } ).ToList(),
					outcome,
				};
			} ) );

		r.Register(
			"session.logout",
			"Sign out",
			"Signs out of the Odoo session (Profile Manager's Sign out).",
			null,
			AutomationHints.RequiresUi | AutomationHints.ChangesUi,
			( a, ctx, token ) => RunWithSessionGateAsync( "Sign Out", token, async () =>
			{
				await EnsureProfileManagerReadyAsync( "ProfileManagerViewModel is busy", token );
				object? outcome = await InvokeVmCommandInScopeAsync( a, ctx, token, nameof( ProfileManagerViewModel ), "Logout" );
				ctx.Emit( "session.changed", new { loggedIn = AppComposition.Session.IsLoggedIn } );
				return (object)new { loggedIn = AppComposition.Session.IsLoggedIn, outcome };
			} ) );

		r.Register(
			"session.apply_profile",
			"Load a connection profile",
			"Applies a saved HackPDM profile JSON file (server, database, user, vault path, optionally password) like Profile Manager's Load. Call session.login afterwards.",
			s => s.String( "path", "Absolute path of the profile .json", required: true ),
			AutomationHints.RequiresUi,
			( a, _, token ) => RunWithSessionGateAsync( "Load Profile", token, async () =>
			{
				string path = a.RequiredString( "path" );
				if( !File.Exists( path ) )
					throw new AutomationException( AutomationErrorCodes.NotFound, $"profile file '{path}' does not exist" );
				SavedProfileData profile;
				try
				{
					profile = await ProfileStore.ReadAsync( path ).WaitAsync( token )
						?? throw new AutomationException( AutomationErrorCodes.InvalidArguments, "the file is not a HackPDM profile" );
				}
				catch( Exception ex ) when( ex is FileNotFoundException or DirectoryNotFoundException )
				{
					throw new AutomationException( AutomationErrorCodes.NotFound, ex.Message );
				}
				catch( JsonException ex )
				{
					throw new AutomationException( AutomationErrorCodes.InvalidArguments, $"invalid profile JSON: {ex.Message}" );
				}
				catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException )
				{
					throw new AutomationException( AutomationErrorCodes.InvalidArguments, $"unable to read profile '{path}': {ex.Message}" );
				}
				await WaitProfileManagerIdleAsync( "ProfileManagerViewModel is busy (login or connection test already in progress)", token );
				using( AppComposition.OperationLock.AcquireOrThrow( "Load Profile" ) )
				{
					await ProfileStore.ApplyAsync( profile, token );
					await ResetSessionUiStateAsync( clearSearch: true, token );
					await AppComposition.OnVaultPathChangedAsync().WaitAsync( token );
				}
				OdooDefaults odoo = OdooDefaults.Instance;
				return (object)new { applied = true, odoo.OdooUrl, odoo.OdooDb, odoo.OdooUser, vault = PwaPaths.Vault, hasPassword = !string.IsNullOrEmpty( odoo.OdooPass ) };
			} ) );
	}

	private static async Task<object?> RunWithSessionGateAsync( string operationName, CancellationToken token, Func<Task<object?>> action )
	{
		AppComposition.OperationLock.ThrowIfLockedByOther( operationName );
		await SessionGate.WaitAsync( token );
		try
		{
			AppComposition.OperationLock.ThrowIfLockedByOther( operationName );
			return await action();
		}
		finally
		{
			SessionGate.Release();
		}
	}

	private static async Task EnsureProfileManagerReadyAsync( string busyMessage, CancellationToken token )
	{
		await UiThread.RunAsync( () =>
		{
			if( HackApp.HomePage?.ContentFrame.Content is not ProfileManagerView )
				AppComposition.Navigation.NavigateTo( NavigatePageMenu.ProfileManager );
		}, token );
		if( !await UiThread.WaitUntilAsync( () => HackApp.HomePage?.ContentFrame.Content is ProfileManagerView, TimeSpan.FromSeconds( 10 ), token ) )
			throw new AutomationException( AutomationErrorCodes.Timeout, "ProfileManagerView did not become active within 10 s" );
		await WaitProfileManagerIdleAsync( busyMessage, token );
	}

	private static async Task WaitProfileManagerIdleAsync( string busyMessage, CancellationToken token )
	{
		if( !await UiThread.WaitUntilAsync(
			() => HackApp.HomePage?.ContentFrame.Content is not ProfileManagerView view || !view.ViewModel.IsBusy,
			TimeSpan.FromSeconds( 10 ),
			token ) )
		{
			throw new AutomationException( AutomationErrorCodes.Busy, busyMessage );
		}
	}

	private static Task ResetSessionUiStateAsync( bool clearSearch, CancellationToken token )
		=> UiThread.RunAsync( () =>
		{
			AppComposition.Session.IsLoggedIn = false;
			AppComposition.Session.VersionMismatchMessage = null;
			if( clearSearch )
				AppComposition.SearchOdoo.ResetForSessionChange();
		}, token );
}
