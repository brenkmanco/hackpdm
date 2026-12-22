using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using HackPDM.Core.Configuration;
using HackPDM.Core.Credentials;
using HackPDM.Core.Odoo;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.Dialogs;
using HackPDM.Infrastructure;
using HackPDM.Login;
using HackPDM.Search;

using Microsoft.UI.Xaml.Data;

namespace HackPDM.Settings;

[Bindable]
public sealed partial class OdooSettingsViewModel : OperationLockedViewModelBase
{
	private const string LogCategory = "OdooSettings";

	private readonly IDialogService _dialogs;
	private readonly LoginSession? _session;
	private readonly FileManagerState _fileManagerState;
	private readonly SearchOdooViewModel _search;
	private readonly Func<Task>? _accountChanged;
	private readonly Action? _onAuthStateChanged;
	private CancellationTokenSource? _loadCts;
	private Task? _credentialsLoadTask;
	private bool _loadingCredentials;
	private bool _credentialsLoadSucceeded;
	private bool _userDirty;
	private bool _passDirty;

	[ObservableProperty] public partial string OdooAddress { get; set; }
	[ObservableProperty] public partial string OdooPort { get; set; }
	[ObservableProperty] public partial string OdooDb { get; set; }
	[ObservableProperty] public partial string OdooUser { get; set; } = string.Empty;
	[ObservableProperty]
	[JsonIgnore]
	public partial string OdooPass { get; set; } = string.Empty;
	[ObservableProperty] public partial bool OdooUseHttps { get; set; }

	partial void OnOdooUserChanged( string value ) => _userDirty |= !_loadingCredentials;
	partial void OnOdooPassChanged( string value ) => _passDirty |= !_loadingCredentials;

	public OdooSettingsViewModel(
		IDialogService dialogs,
		LoginSession? session,
		FileManagerState fileManagerState,
		SearchOdooViewModel search,
		Func<Task>? accountChanged = null,
		Action? onAuthStateChanged = null,
		IPdmOperationLock? operationLock = null )
		: base( operationLock )
	{
		_dialogs = dialogs;
		_session = session;
		_fileManagerState = fileManagerState;
		_search = search;
		_accountChanged = accountChanged;
		_onAuthStateChanged = onAuthStateChanged;
		OdooDefaults d = OdooDefaults.Instance;
		OdooAddress = d.OdooAddress ?? "";
		OdooPort = d.OdooPort ?? "";
		OdooDb = d.OdooDb ?? "";
		OdooUseHttps = d.OdooUseHttps;
	}

	protected override void OnOperationLockChanged() => SubmitCommand.NotifyCanExecuteChanged();
	private bool CanSubmit() => !IsOperationLocked;

	public Task LoadCredentialsAsync()
		=> _credentialsLoadTask = LoadCredentialsCoreAsync( CtsHelper.Replace( ref _loadCts ).Token );

	public void CancelPendingLoads() => CtsHelper.CancelAndDispose( ref _loadCts );

	public override void Dispose()
	{
		base.Dispose();
		CancelPendingLoads();
	}

	private async Task LoadCredentialsCoreAsync( CancellationToken token )
	{
		try {
			OdooDefaults defaults = OdooDefaults.Instance;
			(string user, string pass) = await Task.Run(
				() => (defaults.OdooUser ?? string.Empty, defaults.OdooPass ?? string.Empty), token );
			if( token.IsCancellationRequested )
				return;

			_credentialsLoadSucceeded = true;
			UiGuards.RunSuppressed( ref _loadingCredentials, () => {
				if( !_userDirty && string.IsNullOrEmpty( OdooUser ) )
					OdooUser = user;
				if( !_passDirty && string.IsNullOrEmpty( OdooPass ) )
					OdooPass = pass;
			} );
		} catch( OperationCanceledException ) when( token.IsCancellationRequested ) {
		} catch( Exception ex ) {
			_credentialsLoadSucceeded = false;
			HackLogger.Warn( LogCategory, $"Loading stored Odoo credentials failed: {ex.Message}", ex );
		}
	}

	[RelayCommand( CanExecute = nameof( CanSubmit ) )]
	private async Task SubmitAsync()
	{
		if( !await LockGate.EnsureNotLockedAsync( _dialogs, "Save Odoo Settings" ) )
			return;
		try {
			EndpointValidationResult endpoint = OdooSettingsRules.ValidateAndNormalizeEndpoint( OdooAddress, OdooPort, OdooUseHttps );
			if( !endpoint.IsValid ) {
				_session?.LogError( ProfileStatusCategory.Configuration, $"Odoo configuration error: {endpoint.ErrorMessage}" );
				await _dialogs.ShowMessageAsync( endpoint.ErrorMessage!, endpoint.ErrorTitle!, MessageBoxButtons.OK, MessageBoxIcon.Warning );
				return;
			}

			string db = OdooDb.Trim();
			string uiUser = OdooUser;
			string uiPass = OdooPass;
			bool userDirty = _userDirty;
			bool passDirty = _passDirty;
			bool cancelledPlainHttp = false;

			(bool Changed, string User, CredentialPersistenceAction Action, bool? CredSaved, string? CredError, bool ClearedCredsForTargetChange, bool ClearUserInUi) result =
				(false, string.Empty, CredentialPersistenceAction.None, null, null, false, false);
			bool locked = await RunWithLockAsync( _dialogs, "Save Odoo Settings", async () =>
			{
				if( OdooSettingsRules.RequiresPlainHttpConfirmation( endpoint.BuiltUrl, endpoint.EffectiveUseHttps ) )
				{
					if( !await _dialogs.ConfirmAsync(
						"Without HTTPS your password is sent unencrypted. Save anyway?",
						"Unencrypted connection",
						MessageBoxIcon.Warning ) )
					{
						_session?.LogWarning(
							ProfileStatusCategory.Configuration,
							$"Odoo configuration for '{endpoint.BuiltUrl}' was not saved because unencrypted HTTP was declined." );
						cancelledPlainHttp = true;
						return;
					}
					_session?.LogWarning(
						ProfileStatusCategory.Connection,
						$"Plain HTTP enabled for {endpoint.BuiltUrl}; Odoo password will be transmitted unencrypted." );
				}

				OdooAddress = endpoint.NormalizedAddress;
				OdooPort = endpoint.EffectivePort;
				OdooUseHttps = endpoint.EffectiveUseHttps;

				if( ( !userDirty || !passDirty ) && _credentialsLoadTask is { IsCompleted: false } pending )
				{
					try
					{
						await pending;
					}
					catch
					{
					}
				}

				await ProfileManagerViewModel.InvalidateAndWaitPendingInitAsync();
				bool loadSucceeded = this._credentialsLoadSucceeded;
				result = await Task.Run( () => PersistSettings( endpoint, db, uiUser, uiPass, userDirty, passDirty, loadSucceeded ) );
				if( result.CredError is null && result.Changed )
					await ResetSessionAfterConnectionChangeAsync();
			} );
			if( !locked || cancelledPlainHttp )
				return;

			if( result.CredError is not null ) {
				_session?.LogError( ProfileStatusCategory.Configuration, $"Odoo credentials error: {result.CredError}" );
				await _dialogs.ShowMessageAsync( result.CredError, "Incomplete Credentials", MessageBoxButtons.OK, MessageBoxIcon.Warning );
				return;
			}

			if( result.ClearedCredsForTargetChange ) {
				UiGuards.RunSuppressed( ref _loadingCredentials, () => {
					OdooPass = string.Empty;
					if( result.ClearUserInUi )
						OdooUser = string.Empty;
				} );
				_session?.LogWarning(
					ProfileStatusCategory.Configuration,
					"Server, database, or user changed without a new password; stored credentials were not copied to the new target. Enter credentials and save again." );
			}

			ReportSavedSettings( result.User, result.Action, result.CredSaved, db, endpoint.BuiltUrl );
			await _dialogs.ShowMessageAsync( "Odoo settings saved.", "Saved", MessageBoxButtons.OK, MessageBoxIcon.Information );
		} catch( Exception ex ) {
			HackLogger.Error( LogCategory, $"Saving Odoo settings failed: {ex.Message}", ex );
			_session?.LogError( ProfileStatusCategory.Configuration, $"Failed saving Odoo settings: {ex.Message}" );
			await _dialogs.ShowMessageAsync(
				$"Unable to save Odoo settings: {ex.Message}", "Save Failed", MessageBoxButtons.OK, MessageBoxIcon.Error );
		}
	}

	private static (bool Changed, string User, CredentialPersistenceAction Action, bool? CredSaved, string? CredError, bool ClearedCredsForTargetChange, bool ClearUserInUi) PersistSettings(
		EndpointValidationResult endpoint,
		string db,
		string uiUser,
		string uiPass,
		bool userDirty,
		bool passDirty,
		bool loadSucceeded )
	{
		OdooDefaults defaults = OdooDefaults.Instance;
		bool canUpdateCreds = loadSucceeded || userDirty || passDirty;
		string? existingUser = null;
		string? existingPass = null;
		if( loadSucceeded ) {
			try {
				existingUser = defaults.OdooUser;
				existingPass = defaults.OdooPass;
			} catch {
			}
		}

		bool endpointOrDbChanged = !string.Equals( defaults.OdooUrl, endpoint.BuiltUrl, StringComparison.OrdinalIgnoreCase )
			|| !string.Equals( defaults.OdooDb?.Trim() ?? string.Empty, db, StringComparison.Ordinal );
		bool userChangedWithoutPass = !endpointOrDbChanged
			&& loadSucceeded
			&& userDirty
			&& !passDirty
			&& uiUser.Trim().Length > 0
			&& !string.Equals( existingUser ?? string.Empty, uiUser.Trim(), StringComparison.Ordinal );
		bool suppressPasswordCarryover = !passDirty
			&& ( ( endpointOrDbChanged && ( loadSucceeded || !userDirty ) ) || userChangedWithoutPass );

		CredentialSavePlan plan = suppressPasswordCarryover
			? new CredentialSavePlan( userDirty ? uiUser.Trim() : string.Empty, string.Empty, CredentialPersistenceAction.None )
			: OdooSettingsRules.ResolveCredentials( uiUser, uiPass, userDirty, passDirty, loadSucceeded, existingUser, existingPass );
		if( plan.ErrorMessage is not null )
			return (false, string.Empty, CredentialPersistenceAction.None, null, plan.ErrorMessage, false, false);

		bool changed = OdooSettingsRules.HasConnectionChanged(
			defaults.OdooUrl, endpoint.BuiltUrl, defaults.OdooDb, db,
			existingUser, plan.EffectiveUser, existingPass, plan.EffectivePass, compareCredentials: canUpdateCreds );

		KeyValuePair<string, object?>[] settingsBatch =
		[
			new( nameof( OdooConnectionSettings.OdooAddress ), endpoint.NormalizedAddress ),
			new( nameof( OdooConnectionSettings.OdooPort ), endpoint.EffectivePort ),
			new( nameof( OdooConnectionSettings.OdooDb ), db ),
			new( nameof( OdooConnectionSettings.OdooUseHttps ), endpoint.EffectiveUseHttps ),
		];
		defaults.Settings?.SetManyOrThrow( settingsBatch );

		if( changed ) {
			defaults.OdooId = 0;
			defaults.Lookups = OdooLookupCache.Empty;
		}

		string? applyUser = suppressPasswordCarryover
			? ( userDirty && plan.EffectiveUser.Length > 0 ? plan.EffectiveUser : null )
			: ( canUpdateCreds && ( loadSucceeded || userDirty ) ? plan.EffectiveUser : null );
		string? applyPass = suppressPasswordCarryover
			? null
			: ( canUpdateCreds && ( loadSucceeded || passDirty ) ? plan.EffectivePass : null );

		List<KeyValuePair<string, object?>> inMemoryBatch = new( 4 );
		defaults.Connection.ApplyConnectionAndCredentials(
			endpoint.NormalizedAddress,
			endpoint.EffectivePort,
			db,
			endpoint.EffectiveUseHttps,
			credentialTarget: null,
			hasExplicitDedicatedTarget: false,
			username: applyUser,
			password: applyPass,
			persistBatch: inMemoryBatch );
		defaults.OdooUrl = endpoint.BuiltUrl;

		bool? persisted = null;
		if( canUpdateCreds && !suppressPasswordCarryover ) {
			if( loadSucceeded || userDirty )
				defaults.OdooUser = plan.EffectiveUser;
			if( loadSucceeded || passDirty )
				defaults.OdooPass = plan.EffectivePass;
			if( plan.Action == CredentialPersistenceAction.Save )
				persisted = defaults.SaveCredentials();
			else if( plan.Action == CredentialPersistenceAction.Delete ) {
				CrossPlatformCredentialManager.DeleteCredential( defaults.OdooCredentialTarget ?? PdmConstants.DefaultOdooCredentials );
				persisted = true;
			}
		}
		bool clearUserField = suppressPasswordCarryover && endpointOrDbChanged && !userDirty;
		return (changed, plan.EffectiveUser, plan.Action, persisted, null, suppressPasswordCarryover, clearUserField);
	}

	private async Task ResetSessionAfterConnectionChangeAsync()
	{
		if( _session is not null ) {
			_session.IsLoggedIn = false;
			_session.VersionMismatchMessage = null;
		}
		EntryIcons.ClearServerCache();
		_fileManagerState.Reset();
		if( _accountChanged is not null )
			await _accountChanged();
		_onAuthStateChanged?.Invoke();
		_search.ResetForSessionChange();
	}

	private void ReportSavedSettings( string user, CredentialPersistenceAction action, bool? credSaved, string db, string url )
	{
		if( credSaved == true && action is CredentialPersistenceAction.Save or CredentialPersistenceAction.Delete )
			_credentialsLoadSucceeded = true;

		if( action == CredentialPersistenceAction.Save ) {
			if( credSaved == true ) {
				string target = OdooDefaults.Instance.OdooCredentialTarget ?? PdmConstants.DefaultOdooCredentials;
				_session?.LogInfo( ProfileStatusCategory.Settings, $"Credentials saved to keyring ({target})." );
			} else
				_session?.LogWarning( ProfileStatusCategory.Settings, "Credentials could not be stored in the system keyring." );
		} else if( action == CredentialPersistenceAction.Delete ) {
			_session?.LogInfo( ProfileStatusCategory.Settings, "Removed cleared Odoo credentials from keyring." );
		}

		_session?.LogInfo(
			ProfileStatusCategory.Configuration,
			$"Saved Odoo configuration: {( user.Length > 0 ? user : "(no user)" )} @ {( db.Length > 0 ? db : "(no db)" )} — {url}." );
	}
}