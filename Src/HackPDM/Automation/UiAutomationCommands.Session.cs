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
using HackPDM.FileManager;
using HackPDM.Login;
using HackPDM.Shell;

namespace HackPDM.Automation;

internal static partial class UiAutomationCommands
{
	private const string ProfileBusyMessage = "ProfileManagerViewModel is busy (login or connection test already in progress)";
	private static readonly SemaphoreSlim SessionGate = new( 1, 1 );

	private static void RegisterSession( AutomationRegistry r )
	{
		r.Register( "session.login", "Sign in to Odoo",
			"Signs in like the Profile Manager's 'Odoo Login' button (server check, metadata sync, client compatibility check). Connection fields that are passed replace the current ones for this run; omitted ones keep the saved profile values. Returns whether it succeeded and the login status messages.",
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
			( a, ctx, token ) => RunWithSessionGateAsync( "Sign In", token, () => LoginSessionAsync( a, ctx, token ) ) );

		r.Register( "session.logout", "Sign out",
			"Signs out of the Odoo session (Profile Manager's Sign out).",
			null,
			AutomationHints.RequiresUi | AutomationHints.ChangesUi,
			( a, ctx, token ) => RunWithSessionGateAsync( "Sign Out", token, async () =>
			{
				await EnsureProfileManagerIdleAsync( navigate: true, "ProfileManagerViewModel is busy", token );
				object? outcome = await InvokeVmCommandInScopeAsync( a, ctx, token, nameof( ProfileManagerViewModel ), "Logout" );
				ctx.Emit( "session.changed", new { loggedIn = AppComposition.Session.IsLoggedIn } );
				return (object)new { loggedIn = AppComposition.Session.IsLoggedIn, outcome };
			} ) );

		r.Register( "session.apply_profile", "Load a connection profile",
			"Applies a saved HackPDM profile JSON file (server, database, user, vault path, optionally password) like Profile Manager's Load. Call session.login afterwards.",
			s => s.String( "path", "Absolute path of the profile .json", required: true ),
			AutomationHints.RequiresUi,
			( a, _, token ) => RunWithSessionGateAsync( "Load Profile", token, () => ApplyProfileAsync( a.RequiredString( "path" ), token ) ) );
	}

	private static async Task<object?> LoginSessionAsync( AutomationArgs a, AutomationContext ctx, CancellationToken token )
	{
		await EnsureProfileManagerIdleAsync( navigate: true, ProfileBusyMessage, token );
		using( AppComposition.OperationLock.AcquireOrThrow( "Sign In" ) )
		{
			bool vaultChanged = await Task.Run( () => ApplyLoginOverrides( a ), token );
			await ResetSessionUiStateAsync( clearSearch: false, token );
			if( vaultChanged )
				await AppComposition.OnVaultPathChangedAsync().WaitAsync( token );
		}

		TimeSpan timeout = TimeSpan.FromMilliseconds( a.Int( "timeout_ms", 120_000 ) );
		object? outcome = await InvokeVmCommandInScopeAsync(
			a, ctx, token, nameof( ProfileManagerViewModel ), "Login" ).WaitAsync( timeout, token );

		bool loggedIn = AppComposition.Session.IsLoggedIn && OdooDefaults.Instance.OdooId > 0;
		if( loggedIn )
		{
			await UiThread.WaitUntilAsync(
				() => HackApp.HomePage?.ContentFrame.Content is HackFileManagerView { IsLoaded: true } fm
					&& fm.ViewModel.IsTreeLoaded
					&& !fm.ViewModel.IsEntriesLoading
					&& fm.TreeSelectionTask is not { IsCompleted: false },
				TimeSpan.FromSeconds( 15 ),
				token,
				pollMs: 25 );
		}
		ctx.Emit( "session.changed", new { loggedIn } );
		return new
		{
			loggedIn,
			loginError = OdooDefaults.Instance.LoginError,
			versionMismatch = AppComposition.Session.VersionMismatchMessage,
			messages = AppComposition.Session.LastErrors.TakeLast( 15 )
				.Select( static m => new { status = m.Status.ToString(), m.Category, m.Message } )
				.ToList(),
			outcome,
		};
	}

	private static bool ApplyLoginOverrides( AutomationArgs a )
	{
		OdooDefaults odoo = OdooDefaults.Instance;
		if( a.String( "address" ) is { } address )
			odoo.OdooAddress = address;
		if( a.String( "port" ) is { } port )
			odoo.OdooPort = port;
		if( a.Bool( "https" ) is bool useHttps )
			odoo.OdooUseHttps = useHttps;
		if( a.String( "database" ) is { } database )
			odoo.OdooDb = database;
		if( a.String( "user" ) is { } user )
			odoo.OdooUser = user;
		if( a.String( "password" ) is { } password )
			odoo.OdooPass = password;
		if( a.Has( "address" ) || a.Has( "port" ) || a.Has( "https" ) )
			odoo.OdooUrl = OdooEndpoint.BuildUrl( odoo.OdooAddress?.Trim() ?? "", odoo.OdooPort?.Trim() ?? "", odoo.OdooUseHttps );

		bool vaultChanged = false;
		if( a.String( "vault_path" ) is { Length: > 0 } vault )
		{
			Directory.CreateDirectory( vault );
			vaultChanged = !string.Equals( HackDefaults.Instance.PwaPathAbsolute, vault, PwaPaths.PathComparison );
			HackDefaults.Instance.PwaPathAbsolute = vault;
		}
		odoo.OdooId = 0;
		odoo.Lookups = OdooLookupCache.Empty;
		return vaultChanged;
	}

	private static async Task<object?> ApplyProfileAsync( string path, CancellationToken token )
	{
		if( !File.Exists( path ) )
			throw UiInspector.NotFound( $"profile file '{path}' does not exist" );
		SavedProfileData profile;
		try
		{
			profile = await ProfileStore.ReadAsync( path ).WaitAsync( token )
				?? throw UiInspector.InvalidArg( "the file is not a HackPDM profile" );
		}
		catch( Exception ex ) when( ex is FileNotFoundException or DirectoryNotFoundException )
		{
			throw UiInspector.NotFound( ex.Message );
		}
		catch( JsonException ex )
		{
			throw UiInspector.InvalidArg( $"invalid profile JSON: {ex.Message}" );
		}
		catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException )
		{
			throw UiInspector.InvalidArg( $"unable to read profile '{path}': {ex.Message}" );
		}

		await EnsureProfileManagerIdleAsync( navigate: false, ProfileBusyMessage, token );
		using( AppComposition.OperationLock.AcquireOrThrow( "Load Profile" ) )
		{
			await ProfileStore.ApplyAsync( profile, token );
			await ResetSessionUiStateAsync( clearSearch: true, token );
			await AppComposition.OnVaultPathChangedAsync().WaitAsync( token );
		}
		OdooDefaults odoo = OdooDefaults.Instance;
		return new
		{
			applied = true,
			odoo.OdooUrl,
			odoo.OdooDb,
			odoo.OdooUser,
			vault = PwaPaths.Vault,
			hasPassword = !string.IsNullOrEmpty( odoo.OdooPass ),
		};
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

	private static async Task EnsureProfileManagerIdleAsync( bool navigate, string busyMessage, CancellationToken token )
	{
		if( navigate )
		{
			await UiThread.RunAsync( () =>
			{
				if( HackApp.HomePage?.ContentFrame.Content is not ProfileManagerView )
					AppComposition.Navigation.NavigateTo( NavigatePageMenu.ProfileManager );
			}, token );
			if( !await UiThread.WaitUntilAsync(
				() => HackApp.HomePage?.ContentFrame.Content is ProfileManagerView,
				TimeSpan.FromSeconds( 10 ),
				token ) )
				throw new AutomationException( AutomationErrorCodes.Timeout, "ProfileManagerView did not become active within 10 s" );
		}
		if( !await UiThread.WaitUntilAsync(
			() => HackApp.HomePage?.ContentFrame.Content is not ProfileManagerView view || !view.ViewModel.IsBusy,
			TimeSpan.FromSeconds( 10 ),
			token ) )
			throw UiInspector.BusyError( busyMessage );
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
