using System;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;
using HackPDM.Core.Credentials;
using HackPDM.Core.Odoo;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.Dialogs;
using HackPDM.Infrastructure;
using HackPDM.Search;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using Microsoft.UI.Xaml.Data;

namespace HackPDM.Settings;

[Bindable]
public sealed partial class OdooSettingsViewModel : ObservableObject, IDisposable
{
	private readonly IDialogService _dialogs;
	private readonly LoginSession? _session;
	private readonly FileManagerState _fileManagerState;
	private readonly SearchOdooViewModel _search;
	private readonly Func<Task>? _accountChanged;
	private readonly Action? _onAuthStateChanged;
	private readonly OperationLockGate _lockGate;
	private CancellationTokenSource? _loadCts;
	private Task? _credentialsLoadTask;
	private bool _loadingCredentials;
	private bool _credentialsLoadSucceeded;
	private bool _userDirty;
	private bool _passDirty;

	[ObservableProperty] public partial string OdooAddress { get; set; }
	[ObservableProperty] public partial string OdooPort { get; set; }
	[ObservableProperty] public partial string OdooDb { get; set; }
	[ObservableProperty] public partial string OdooUser { get; set; }
	[ObservableProperty] public partial string OdooPass { get; set; }
	[ObservableProperty] public partial bool OdooUseHttps { get; set; }

	partial void OnOdooUserChanged( string value )
	{
		if( !_loadingCredentials )
			_userDirty = true;
	}

	partial void OnOdooPassChanged( string value )
	{
		if( !_loadingCredentials )
			_passDirty = true;
	}

	public OdooSettingsViewModel(
		IDialogService dialogs,
		LoginSession? session,
		FileManagerState fileManagerState,
		SearchOdooViewModel search,
		Func<Task>? accountChanged = null,
		Action? onAuthStateChanged = null,
		IPdmOperationLock? operationLock = null )
	{
		_dialogs = dialogs;
		_session = session;
		_fileManagerState = fileManagerState;
		_search = search;
		_accountChanged = accountChanged;
		_onAuthStateChanged = onAuthStateChanged;
		_lockGate = new OperationLockGate( operationLock, OnOperationLockChanged );
		OdooDefaults defaults = OdooDefaults.Instance;
		OdooAddress = defaults.OdooAddress ?? "";
		OdooPort = defaults.OdooPort ?? "";
		OdooDb = defaults.OdooDb ?? "";
		OdooUser = "";
		OdooPass = "";
		OdooUseHttps = defaults.OdooUseHttps;
	}

	public bool IsOperationLocked => _lockGate.IsLocked;

	public void Attach() => _lockGate.Attach();

	public void Detach() => _lockGate.Detach();

	public Task LoadCredentialsAsync()
	{
		CancellationToken token = CtsHelper.Replace( ref _loadCts ).Token;
		return _credentialsLoadTask = LoadCredentialsCoreAsync( token );
	}

	public void Dispose()
	{
		Detach();
		CancelPendingLoads();
	}

	private void OnOperationLockChanged()
	{
		OnPropertyChanged( nameof( IsOperationLocked ) );
		SubmitCommand.NotifyCanExecuteChanged();
	}

	private bool CanSubmit() => !IsOperationLocked;

	public void CancelPendingLoads() => CtsHelper.CancelAndDispose( ref _loadCts );

	private async Task LoadCredentialsCoreAsync( CancellationToken token )
	{
		try
		{
			OdooDefaults defaults = OdooDefaults.Instance;
			(string user, string pass) = await Task.Run( () => ( defaults.OdooUser ?? string.Empty, defaults.OdooPass ?? string.Empty ), token );
			if( token.IsCancellationRequested )
				return;

			_credentialsLoadSucceeded = true;
			_loadingCredentials = true;
			try
			{
				if( !_userDirty && string.IsNullOrEmpty( OdooUser ) )
					OdooUser = user;
				if( !_passDirty && string.IsNullOrEmpty( OdooPass ) )
					OdooPass = pass;
			}
			finally
			{
				_loadingCredentials = false;
			}
		}
		catch( OperationCanceledException ) when( token.IsCancellationRequested )
		{
		}
		catch( Exception ex )
		{
			_credentialsLoadSucceeded = false;
			HackLogger.Warn( "OdooSettings", $"Loading stored Odoo credentials failed: {ex.Message}", ex );
		}
	}

	[RelayCommand( CanExecute = nameof( CanSubmit ) )]
	private async Task SubmitAsync()
	{
		if( !await _lockGate.EnsureNotLockedAsync( _dialogs, "Save Odoo Settings" ) )
			return;
		try
		{
			EndpointValidationResult endpoint = OdooSettingsRules.ValidateAndNormalizeEndpoint( OdooAddress, OdooPort, OdooUseHttps );
			if( !endpoint.IsValid )
			{
				_session?.LogError( ProfileStatusCategory.Configuration, $"Odoo configuration error: {endpoint.ErrorMessage}" );
				await _dialogs.ShowMessageAsync( endpoint.ErrorMessage!, endpoint.ErrorTitle!, MessageBoxButtons.OK, MessageBoxIcon.Warning );
				return;
			}

			string address = endpoint.NormalizedAddress;
			string trimmedPort = endpoint.EffectivePort;
			bool useHttps = endpoint.EffectiveUseHttps;
			string url = endpoint.BuiltUrl;

			OdooAddress = address;
			OdooPort = trimmedPort;
			OdooUseHttps = useHttps;

			if( OdooSettingsRules.RequiresPlainHttpConfirmation( url, useHttps ) )
			{
				if( !await _dialogs.ConfirmAsync( "Without HTTPS your password is sent unencrypted. Save anyway?", "Unencrypted connection", MessageBoxIcon.Warning ) )
				{
					_session?.LogWarning( ProfileStatusCategory.Configuration, $"Odoo configuration for '{url}' was not saved because unencrypted HTTP was declined." );
					return;
				}
				_session?.LogWarning( ProfileStatusCategory.Connection, $"Plain HTTP enabled for {url}; Odoo password will be transmitted unencrypted." );
			}

			if( ( !_userDirty || !_passDirty ) && _credentialsLoadTask is { IsCompleted: false } loadTask )
			{
				try { await loadTask; }
				catch { }
			}

			string db = OdooDb.Trim();
			string uiUser = OdooUser;
			string uiPass = OdooPass;
			bool userDirty = _userDirty;
			bool passDirty = _passDirty;
			bool loadSucceeded = _credentialsLoadSucceeded;

			bool changed;
			string savedUser;
			CredentialPersistenceAction credAction;
			bool? credSaved;
			string? credError;
			(bool acquired, IDisposable? lease) = await _lockGate.TryAcquireAsync( _dialogs, "Save Odoo Settings" );
			if( !acquired )
				return;
			using( lease )
			{
				(changed, savedUser, credAction, credSaved, credError) = await Task.Run( () =>
				{
					OdooDefaults defaults = OdooDefaults.Instance;
					bool canReadOrUpdateCreds = loadSucceeded || userDirty || passDirty;
					string? existingUser = null;
					string? existingPass = null;
					if( loadSucceeded )
					{
						try
						{
							existingUser = defaults.OdooUser;
							existingPass = defaults.OdooPass;
						}
						catch
						{
						}
					}

					CredentialSavePlan credPlan = OdooSettingsRules.ResolveCredentials(
						uiUser,
						uiPass,
						userDirty,
						passDirty,
						loadSucceeded,
						existingUser,
						existingPass );

					if( credPlan.ErrorMessage is not null )
						return (false, string.Empty, CredentialPersistenceAction.None, (bool?)null, credPlan.ErrorMessage);

					bool isChanged = OdooSettingsRules.HasConnectionChanged(
						defaults.OdooUrl,
						url,
						defaults.OdooDb,
						db,
						existingUser,
						credPlan.EffectiveUser,
						existingPass,
						credPlan.EffectivePass,
						compareCredentials: canReadOrUpdateCreds );

					if( isChanged )
					{
						defaults.OdooId = 0;
						defaults.Lookups = OdooLookupCache.Empty;
					}

					defaults.OdooUseHttps = useHttps;
					defaults.OdooAddress = address;
					defaults.OdooPort = trimmedPort;
					defaults.OdooDb = db;
					defaults.OdooUrl = url;

					bool? persisted = null;
					if( canReadOrUpdateCreds )
					{
						if( loadSucceeded || userDirty )
							defaults.OdooUser = credPlan.EffectiveUser;
						if( loadSucceeded || passDirty )
							defaults.OdooPass = credPlan.EffectivePass;
						if( credPlan.Action == CredentialPersistenceAction.Save )
						{
							persisted = defaults.SaveCredentials();
						}
						else if( credPlan.Action == CredentialPersistenceAction.Delete )
						{
							CrossPlatformCredentialManager.DeleteCredential( defaults.OdooCredentialTarget ?? PdmConstants.DefaultOdooCredentials );
							persisted = true;
						}
					}

					return (isChanged, credPlan.EffectiveUser, credPlan.Action, persisted, (string?)null);
				} );

				if( credError is null && changed )
				{
					if( _session is not null )
					{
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
			}

			if( credError is not null )
			{
				_session?.LogError( ProfileStatusCategory.Configuration, $"Odoo credentials error: {credError}" );
				await _dialogs.ShowMessageAsync( credError, "Incomplete Credentials", MessageBoxButtons.OK, MessageBoxIcon.Warning );
				return;
			}

			if( credSaved == true && credAction is CredentialPersistenceAction.Save or CredentialPersistenceAction.Delete )
				_credentialsLoadSucceeded = true;

			if( credAction == CredentialPersistenceAction.Save )
			{
				if( credSaved == true )
					_session?.LogInfo( ProfileStatusCategory.Settings, $"Credentials saved to keyring ({OdooDefaults.Instance.OdooCredentialTarget ?? PdmConstants.DefaultOdooCredentials})." );
				else
					_session?.LogWarning( ProfileStatusCategory.Settings, "Credentials could not be stored in the system keyring." );
			}
			else if( credAction == CredentialPersistenceAction.Delete )
			{
				_session?.LogInfo( ProfileStatusCategory.Settings, "Removed cleared Odoo credentials from keyring." );
			}

			string displayUser = savedUser.Length > 0 ? savedUser : "(no user)";
			_session?.LogInfo( ProfileStatusCategory.Configuration, $"Saved Odoo configuration: {displayUser} @ {( db.Length > 0 ? db : "(no db)" )} — {url}." );
			await _dialogs.ShowMessageAsync( "Odoo settings saved.", "Saved", MessageBoxButtons.OK, MessageBoxIcon.Information );
		}
		catch( Exception ex )
		{
			HackLogger.Error( "OdooSettings", $"Saving Odoo settings failed: {ex.Message}", ex );
			_session?.LogError( ProfileStatusCategory.Configuration, $"Failed saving Odoo settings: {ex.Message}" );
			await _dialogs.ShowMessageAsync( $"Unable to save Odoo settings: {ex.Message}", "Save Failed", MessageBoxButtons.OK, MessageBoxIcon.Error );
		}
	}
}
