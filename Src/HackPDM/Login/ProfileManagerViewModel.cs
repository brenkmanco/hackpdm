using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using HackPDM.Core.Configuration;
using HackPDM.Core.Credentials;
using HackPDM.Core.Odoo;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.Core.Telemetry;
using HackPDM.Dialogs;
using HackPDM.Infrastructure;
using HackPDM.Search;
using HackPDM.Shell;

using Microsoft.UI.Xaml.Data;

namespace HackPDM.Login;

[Bindable]
public sealed partial class ProfileManagerViewModel : OperationLockedViewModelBase
{
	private const string ProfileExtension = ".json";
	private const string KeyringDegradedTitle = "Session-only credentials (system keyring unavailable)";
	private const string DefaultKeyringDegradedWarning =
		"The operating system keyring is unavailable or locked. Your Odoo password is kept in memory for this session only and will not be saved to disk.";

	private static readonly string[] SharedCategoryFilterOptions =
	[
		"All Areas",
		ProfileStatusCategory.Login,
		ProfileStatusCategory.Connection,
		ProfileStatusCategory.Configuration,
		ProfileStatusCategory.Settings,
	];

	private static readonly string[] SharedLevelFilterOptions =
		[ "All Levels", "Errors & Warnings", "Errors Only", "Info & Success" ];

	private static readonly Lock InitGate = new();
	private static Task? _inflightInitTask;
	private static long _initGeneration;

	private readonly LoginSession _session;
	private readonly IDialogService _dialogs;
	private readonly IFilePickerService _pickers;
	private readonly INavigationService _navigation;
	private readonly Func<Task> _accountChanged;
	private readonly Func<IReadOnlyList<(StatusMessage Status, string Category, string Message)>> _inspectSettings;
	private readonly SearchOdooViewModel _search;
	private readonly Action? _onAuthStateChanged;
	private readonly IOperationReporter _reporter;
	private readonly IErrorTelemetryService? _telemetry;

	private CancellationTokenSource? _operationCts;
	private CancellationTokenSource? _inspectCts;
	private Task? _inspectTask;
	private bool _batchingSessionLogs;
	private StatusCounts _counts;

	public ProfileManagerViewModel(
		LoginSession session,
		IDialogService dialogs,
		IFilePickerService pickers,
		INavigationService navigation,
		Func<Task> accountChanged,
		Func<IReadOnlyList<(StatusMessage Status, string Category, string Message)>> inspectSettings,
		SearchOdooViewModel search,
		Action? onAuthStateChanged = null,
		IPdmOperationLock? operationLock = null,
		IOperationReporter? reporter = null,
		IErrorTelemetryService? telemetry = null )
		: base( operationLock )
	{
		this._session = session;
		this._dialogs = dialogs;
		this._pickers = pickers;
		this._navigation = navigation;
		this._accountChanged = accountChanged;
		this._inspectSettings = inspectSettings;
		this._search = search;
		this._onAuthStateChanged = onAuthStateChanged;
		this._reporter = reporter ?? AppComposition.Reporter;
		this._telemetry = telemetry;
		this.IsLoggedIn = session.IsLoggedIn;
		this.Attach();
	}

	public RangeObservableCollection<BasicStatusMessage> OStatus { get; } = [];
	public RangeObservableCollection<BasicStatusMessage> FilteredStatus { get; } = [];
	public string[] CategoryFilterOptions => SharedCategoryFilterOptions;
	public string[] LevelFilterOptions => SharedLevelFilterOptions;

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( ConnectionBadgeText ) )]
	public partial bool IsLoggedIn { get; private set; }

	partial void OnIsLoggedInChanged( bool value ) => this._session.IsLoggedIn = value;

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( IsBusy ), nameof( IsIdle ), nameof( CanMutateSession ), nameof( LoginButtonText ) )]
	[NotifyCanExecuteChangedFor( nameof( LoginCommand ), nameof( LogoutCommand ), nameof( LoadProfileCommand ), nameof( TestConnectionCommand ), nameof( CancelOperationCommand ) )]
	public partial bool IsLoggingIn { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( IsBusy ), nameof( IsIdle ), nameof( CanMutateSession ), nameof( TestConnectionButtonText ) )]
	[NotifyCanExecuteChangedFor( nameof( LoginCommand ), nameof( LogoutCommand ), nameof( LoadProfileCommand ), nameof( TestConnectionCommand ), nameof( CancelOperationCommand ) )]
	public partial bool IsTestingConnection { get; set; }

	[ObservableProperty] public partial bool IsKeyringDegraded { get; set; }
	[ObservableProperty] public partial string KeyringWarningTitle { get; set; } = string.Empty;
	[ObservableProperty] public partial string KeyringWarningMessage { get; set; } = string.Empty;

	[ObservableProperty] public partial string LoginStatusText { get; set; } = string.Empty;
	[ObservableProperty] public partial string ConnectionTargetText { get; set; } = string.Empty;
	[ObservableProperty] public partial int SelectedCategoryFilterIndex { get; set; }
	[ObservableProperty] public partial int SelectedLevelFilterIndex { get; set; }
	[ObservableProperty] public partial bool HasBanner { get; set; }
	[ObservableProperty] public partial StatusMessage BannerStatus { get; set; } = StatusMessage.INFO;
	[ObservableProperty] public partial string BannerTitle { get; set; } = string.Empty;
	[ObservableProperty] public partial string BannerMessage { get; set; } = string.Empty;
	[ObservableProperty] public partial bool ShowOpenConfigurationsAction { get; set; }
	[ObservableProperty] public partial string StatusCountsText { get; set; } = "No messages";
	[ObservableProperty] public partial string EmptyHintTitle { get; set; } = "Ready to connect";
	[ObservableProperty]
	public partial string EmptyHintSubtitle { get; set; } =
		"Click Odoo Login below to authenticate and sync workspace metadata.";

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( HasSelectedStatusMessage ), nameof( SelectedStatusMessageText ) )]
	public partial BasicStatusMessage? SelectedStatusMessage { get; set; }

	public bool IsBusy => IsLoggingIn || IsTestingConnection;
	public bool IsIdle => !IsBusy;
	public bool CanMutateSession => IsIdle && !IsOperationLocked;
	public string LoginButtonText => IsLoggingIn ? "Signing in…" : "Odoo Login";
	public string TestConnectionButtonText => IsTestingConnection ? "Testing…" : "Test Connection";
	public string ConnectionBadgeText => IsLoggedIn ? "Signed In" : "Not Signed In";
	public bool IsFilteredStatusEmpty => FilteredStatus.Count == 0;
	public bool HasSelectedStatusMessage => SelectedStatusMessage is not null;
	public string SelectedStatusMessageText => SelectedStatusMessage is { } m
		? $"[{m.TimestampText}] [{m.Status}] {m.Category}: {m.Message}"
		: string.Empty;

	partial void OnSelectedCategoryFilterIndexChanged( int value ) => ApplyFilters();
	partial void OnSelectedLevelFilterIndexChanged( int value ) => ApplyFilters();

	protected override void OnAttached()
	{
		this._session.MessageLogged += this.OnSessionMessageLogged;
		this._session.MessagesCleared += this.OnSessionMessagesCleared;
		this.SyncFromSession();
		this.RefreshKeyringWarning();
	}

	protected override void OnDetached()
	{
		CtsHelper.CancelAndDispose( ref _operationCts );
		CtsHelper.CancelAndDispose( ref _inspectCts );
		_session.MessageLogged -= OnSessionMessageLogged;
		_session.MessagesCleared -= OnSessionMessagesCleared;
	}

	protected override void OnOperationLockChanged()
	{
		OnPropertyChanged( nameof( CanMutateSession ) );
		LoginCommand.NotifyCanExecuteChanged();
		LogoutCommand.NotifyCanExecuteChanged();
		LoadProfileCommand.NotifyCanExecuteChanged();
		TestConnectionCommand.NotifyCanExecuteChanged();
	}

	public void RefreshKeyringWarning()
	{
		if( !CrossPlatformCredentialManager.IsDegraded ) {
			this.IsKeyringDegraded = false;
			this.KeyringWarningTitle = string.Empty;
			this.KeyringWarningMessage = string.Empty;
			return;
		}

		string? detail = CrossPlatformCredentialManager.DegradedWarning;
		this.IsKeyringDegraded = true;
		this.KeyringWarningTitle = KeyringDegradedTitle;
		this.KeyringWarningMessage = string.IsNullOrWhiteSpace( detail )
			? DefaultKeyringDegradedWarning
			: detail.Trim();
	}

	public void RefreshConnectionSummary() => _ = RefreshConnectionSummaryAsync();

	public Task RefreshConnectionSummaryAsync()
	{
		IsLoggedIn = _session.IsLoggedIn;
		return _inspectTask = RunInspectAsync( forceLog: false, CtsHelper.Replace( ref _inspectCts ).Token );
	}

	// ------------------------------------------------------------------ commands

	[RelayCommand]
	private Task CheckStatusAsync()
		=> _inspectTask = RunInspectAsync( forceLog: true, CtsHelper.Replace( ref _inspectCts ).Token );

	[RelayCommand]
	private void OpenSettings() => _navigation.NavigateTo( NavigatePageMenu.Configuration );

	[RelayCommand]
	private void ClearStatus()
	{
		_session.ClearMessages();
		HasBanner = false;
		ShowOpenConfigurationsAction = false;
	}

	[RelayCommand( CanExecute = nameof( IsBusy ) )]
	private void CancelOperation() => CtsHelper.CancelAndDispose( ref _operationCts );

	[RelayCommand( CanExecute = nameof( CanMutateSession ) )]
	private async Task TestConnectionAsync()
	{
		if( this.IsBusy ) {
			return;
		}
		await this.RunWithLockAsync( this._dialogs, "Test Connection", async () => {
			using TrackedProfileOperation op = this.BeginTrackedOperation( "Testing connection to Odoo…" );
			CancellationToken token = op.Token;
			this.IsTestingConnection = true;
			this.LoginStatusText = "Testing connection to Odoo…";
			try {
				await this.WaitPendingInspectAsync( token );
				(OdooDefaults _, string host, string portText, bool useHttps, string url) = ReadOdooEndpoint();
				if( host.Length == 0 || OdooConnection.ResolveEndpoint( host, portText, useHttps ) is not (string resolvedHost, int resolvedPort) ) {
					string invalidMsg = "Cannot test connection: Odoo server address or port is missing or invalid.";
					this._reporter.Log( StatusMessage.ERROR, invalidMsg );
					this.LogError( ProfileStatusCategory.Configuration, invalidMsg );
					return;
				}

				(StatusMessage secStatus, string secMsg) = EvaluateEndpointSecurity( url, useHttps, forTest: true );
				this.LogSession( secStatus, ProfileStatusCategory.Connection, secMsg, updateBanner: secStatus == StatusMessage.ERROR );
				if( secStatus == StatusMessage.ERROR ) {
					this._reporter.Log( StatusMessage.ERROR, secMsg );
					return;
				}

				this.ReportProgressStatus( $"Resolving host '{resolvedHost}'…" );
				if( !await OdooConnection.CorrectOdooAddress().WaitAsync( token ) ) {
					string dnsErr = $"Host '{resolvedHost}' is unreachable or could not be resolved in DNS.";
					this._reporter.Log( StatusMessage.ERROR, dnsErr );
					this.LogError( ProfileStatusCategory.Connection, dnsErr );
					return;
				}

				this.ReportProgressStatus( $"Checking TCP port {resolvedPort}…" );
				if( !await OdooConnection.CorrectOdooPort().WaitAsync( token ) ) {
					string portErr = $"TCP port {resolvedPort} on '{resolvedHost}' refused the connection or timed out.";
					this._reporter.Log( StatusMessage.ERROR, portErr );
					this.LogError( ProfileStatusCategory.Connection, portErr );
					return;
				}

				this.ReportProgressStatus( "Probing Odoo JSON-RPC service…" );
				Stopwatch sw = Stopwatch.StartNew();
				Result<JsonElement> probe = await OdooRpc.CallAsync( "common", "version", [], timeoutMs: 5000, token: token );
				sw.Stop();
				if( probe.Ok ) {
					string? ver = probe.Value.ValueKind == JsonValueKind.Object && probe.Value.TryGetProperty( "server_version", out JsonElement v )
						? v.GetString()
						: null;
					string label = ver is { Length: > 0 } ? $" (Odoo {ver})" : string.Empty;
					string okMsg = $"Odoo JSON-RPC responded at {url}{label} in {sw.ElapsedMilliseconds} ms.";
					this._reporter.Log( StatusMessage.INFO, okMsg );
					this.LogBanner( StatusMessage.SUCCESS, ProfileStatusCategory.Connection, okMsg );
				} else {
					string probeErr = $"TCP port {resolvedPort} opened, but Odoo JSON-RPC probe failed: {probe.Error ?? "unknown error"}";
					this._reporter.Log( StatusMessage.ERROR, probeErr );
					this.LogError( ProfileStatusCategory.Connection, probeErr );
				}
			} catch( OperationCanceledException ) when( token.IsCancellationRequested ) {
				this.LogBanner( StatusMessage.INFO, ProfileStatusCategory.Connection, "Connection test cancelled." );
			} catch( Exception ex ) {
				string failMsg = $"Connection test failed: {ex.Message}";
				this._reporter.Log( StatusMessage.ERROR, failMsg );
				this.LogError( ProfileStatusCategory.Connection, failMsg );
			} finally {
				if( this.LockGate.IsAttached ) {
					this.LoginStatusText = string.Empty;
				}
				this.IsTestingConnection = false;
			}
		} );
	}

	[RelayCommand( CanExecute = nameof( CanMutateSession ) )]
	private Task LogoutAsync() => this.GuardProfileAsync( "Sign out", ProfileStatusCategory.Login, () =>
		this.RunWithLockAsync( this._dialogs, "Sign Out", async () => {
			await InvalidateAndWaitPendingInitAsync();
			string target = await Task.Run( FormatConnectionTarget );
			this.ResetSessionState( clearVersionMismatch: true );
			await this._accountChanged();
			this.LogBanner( StatusMessage.INFO, ProfileStatusCategory.Login, $"Signed out of Odoo session ({target})." );
		} ) );

	[RelayCommand( CanExecute = nameof( CanMutateSession ) )]
	private async Task LoginAsync()
	{
		if( this.IsBusy ) {
			return;
		}
		bool wasCancelled = false;
		bool signedIn = false;
		await this.RunWithLockAsync( this._dialogs, "Sign In", async () => {
			using TrackedProfileOperation op = this.BeginTrackedOperation( "Signing in to Odoo…" );
			CancellationToken token = op.Token;
			this.IsLoggingIn = true;
			this.LoginStatusText = "Signing in to Odoo…";
			try {
				await this.WaitPendingInspectAsync( token );
				signedIn = await this.AbleToLoginAsync( token );
				this.IsLoggedIn = signedIn;
				if( signedIn ) {
					await this.FinalizeSuccessfulLoginAsync( token );
				} else {
					this._reporter.Log( StatusMessage.ERROR, "Sign-in did not complete." );
				}
			} catch( OperationCanceledException ) when( token.IsCancellationRequested ) {
				signedIn = false;
				wasCancelled = true;
				this.IsLoggedIn = false;
				this.LogBanner( StatusMessage.INFO, ProfileStatusCategory.Login, "Sign-in cancelled." );
			} catch( Exception ex ) {
				signedIn = false;
				this.IsLoggedIn = false;
				HackLogger.Error( "Login", $"Post-login setup failed: {ex.Message}", ex );
				string failMsg = $"Sign-in failed: {ex.Message}";
				this._reporter.Log( StatusMessage.ERROR, failMsg );
				this.LogError( ProfileStatusCategory.Login, failMsg );
			} finally {
				wasCancelled |= token.IsCancellationRequested;
				string refreshedTarget = await Task.Run( FormatConnectionTarget );
				if( this.LockGate.IsAttached ) {
					this.ConnectionTargetText = refreshedTarget;
					if( !signedIn ) {
						this.LoginStatusText = string.Empty;
					}
				}
				this.IsLoggingIn = false;
			}
		} );
		if( signedIn && !wasCancelled ) {
			this._navigation.NavigateTo( NavigatePageMenu.HackFileManager );
			this.LoginStatusText = string.Empty;
		}
	}

	[RelayCommand( CanExecute = nameof( CanMutateSession ) )]
	private Task LoadProfileAsync() => GuardProfileAsync( "Load profile", ProfileStatusCategory.Configuration, async () => {
		if( !await LockGate.EnsureNotLockedAsync( _dialogs, "Load Profile" ) )
			return;
		if( await _pickers.PickOpenFileAsync( ProfileExtension ) is not { } path )
			return;
		CancellationToken token = CtsHelper.Replace( ref _operationCts ).Token;
		string fileName = Path.GetFileName( path );

		SavedProfileData? profile = null;
		string? readError = null;
		try {
			profile = await ProfileStore.ReadAsync( path ).WaitAsync( token );
			if( profile is null )
				readError = "profile JSON evaluated to null";
		} catch( OperationCanceledException ) when( token.IsCancellationRequested ) {
			return;
		} catch( Exception ex ) when( ex is JsonException or IOException or UnauthorizedAccessException ) {
			readError = ex.Message;
		}

		if( profile is null ) {
			LogError( ProfileStatusCategory.Configuration,
				$"Unable to load profile '{fileName}': {readError ?? "invalid JSON format"}." );
			await _dialogs.ShowMessageAsync(
				"Unable to read JSON profile file.", "Invalid Profile", MessageBoxButtons.OK, MessageBoxIcon.Error );
			return;
		}

		bool applied = false;
		bool hasPasswordAfterApply = false;
		string? validationError = null;
		await this.RunWithLockAsync( this._dialogs, "Load Profile", async () => {
			await InvalidateAndWaitPendingInitAsync( token );
			bool targetChanged;
			try {
				(targetChanged, hasPasswordAfterApply) = await Task.Run( () => ApplyProfileAndDetectChange( profile ), token );
			} catch( OperationCanceledException ) when( token.IsCancellationRequested ) {
				return;
			} catch( ArgumentException ex ) {
				validationError = ex.Message;
				return;
			}

			this.ResetSessionState( clearVersionMismatch: true );
			if( targetChanged ) {
				await this._accountChanged();
			}
			applied = true;
		} );
		if( validationError is not null ) {
			this.LogError( ProfileStatusCategory.Configuration, $"Unable to load profile '{fileName}': {validationError}" );
			await this._dialogs.ShowMessageAsync(
				$"Profile '{fileName}' is invalid and was not applied:{Environment.NewLine}{validationError}",
				"Invalid Profile",
				MessageBoxButtons.OK,
				MessageBoxIcon.Warning );
			return;
		}
		if( !applied ) {
			return;
		}

		this.RefreshKeyringWarning();
		string targetSummary = await Task.Run( FormatConnectionTarget, token );
		LogBanner( StatusMessage.INFO, ProfileStatusCategory.Configuration, $"Loaded profile '{fileName}' ({targetSummary})." );
		if( string.IsNullOrEmpty( profile.Password ) ) {
			string msg = hasPasswordAfterApply
				? $"Profile '{fileName}' has no password; using credentials from its matching keyring target."
				: $"Profile '{fileName}' has no password; enter a password in Configurations or supply one when logging in.";
			LogSession( StatusMessage.WARNING, ProfileStatusCategory.Configuration, msg );
		}
		await RefreshConnectionSummaryAsync();
	} );

	[RelayCommand]
	private Task SaveProfileAsync()
		=> SaveAsync( () => ProfileStore.Current( includePassword: true ), "profile (with password)" );

	[RelayCommand]
	private Task SaveProfileWithoutPasswordAsync()
		=> SaveAsync( () => ProfileStore.Current( includePassword: false ), "profile (without password)" );

	[RelayCommand]
	private Task CreateTemplateAsync()
		=> SaveAsync( static () => ProfileStore.Template, "template profile" );

	// ------------------------------------------------------------------ login & connection helpers

	public async Task<bool> AbleToLoginAsync( CancellationToken token = default )
	{
		bool initializedAttempt = false;
		try {
			token.ThrowIfCancellationRequested();
			List<(string Category, string Message)> errors = [];
			using UiThreadProgress<string> stageProgress = new( message =>
			{
				if( !token.IsCancellationRequested && this.LockGate.IsAttached ) {
					this.ReportProgressStatus( message );
				}
			} );
			LoginStatusText = "Signing in to Odoo…";
			string targetText = await Task.Run( FormatConnectionTarget, token );
			LogSession( StatusMessage.INFO, ProfileStatusCategory.Login, $"Attempting login ({targetText})…" );

			await RunOdooInitializeAsync( stageProgress, errors, token );
			initializedAttempt = true;
			token.ThrowIfCancellationRequested();

			if( OdooConnection.CorrectUserId() == 1 ) {
				if( await VerifyClientCompatibilityAsync( errors, token ) )
					return true;
			} else {
				LoginStatusText = "Checking server reachability…";
				if( !await OdooConnection.CorrectOdooAddress().WaitAsync( token ) )
					errors.Add( (ProfileStatusCategory.Connection, "Invalid Odoo address or unreachable host.") );
				else if( !await OdooConnection.CorrectOdooPort().WaitAsync( token ) )
					errors.Add( (ProfileStatusCategory.Connection, "Invalid Odoo port or server is down.") );
				else if( OdooDefaults.Instance.LoginError is { Length: > 0 } loginErr )
					errors.Add( (ProfileStatusRules.ClassifyErrorCategory( loginErr ), loginErr) );
				else if( errors.Count == 0 )
					errors.Add( (ProfileStatusCategory.Login, "Invalid Odoo credentials.") );
			}

			foreach( var (category, message) in errors.DistinctBy( static e => $"{e.Category}:{e.Message}", StringComparer.OrdinalIgnoreCase ) )
				LogError( category, message );
			return false;
		} catch( OperationCanceledException ) when( token.IsCancellationRequested ) {
			if( initializedAttempt )
				ResetSessionState( clearVersionMismatch: false );
			throw;
		} catch( Exception ex ) {
			if( initializedAttempt )
				ResetSessionState( clearVersionMismatch: false );
			HackLogger.Error( "Login", $"Unexpected login error: {ex.Message}", ex );
			LogError( ProfileStatusCategory.Login, $"Unexpected login error: {ex.Message}" );
			return false;
		}
	}

	private async Task FinalizeSuccessfulLoginAsync( CancellationToken token )
	{
		OdooDefaults odoo = OdooDefaults.Instance;
		string accountKey = $"{odoo.OdooUrl}|{odoo.OdooDb}|{odoo.OdooUser}|{HackDefaults.Instance.PwaPathAbsolute}";
		if( _session.LoggedInAs( accountKey ) ) {
			await _accountChanged();
			_search.ResetForSessionChange();
			LogSession( StatusMessage.INFO, ProfileStatusCategory.Login,
				$"Switched active account to '{odoo.OdooUser}' on '{odoo.OdooDb}'; cached workspace cleared." );
		}
		_onAuthStateChanged?.Invoke();
		this._telemetry?.OnSessionAuthenticated();
		_search.LoadLookups();

		bool savedCredentials = await Task.Run( () => odoo.SaveCredentials(), token );
		this.RefreshKeyringWarning();
		bool storedPersistently = savedCredentials && !this.IsKeyringDegraded;
		this.LogSession(
			storedPersistently ? StatusMessage.INFO : StatusMessage.WARNING,
			ProfileStatusCategory.Settings,
			storedPersistently
				? $"Credentials saved to keyring ({odoo.OdooCredentialTarget ?? PdmConstants.DefaultOdooCredentials})."
				: this.IsKeyringDegraded && this.KeyringWarningMessage.Length > 0
					? this.KeyringWarningMessage
					: "Credentials could not be stored in the system keyring; password is kept in memory for this session only." );
		string successMsg = $"Signed in as '{odoo.OdooUser}' (uid {odoo.OdooId}) on '{odoo.OdooDb}'.";
		this._reporter.Log( StatusMessage.INFO, successMsg );
		this.LogBanner( StatusMessage.SUCCESS, ProfileStatusCategory.Login, successMsg );
		this.LoginStatusText = "Opening File Manager…";
	}

	private void ReportProgressStatus( string message )
	{
		this.LoginStatusText = message;
		this._reporter.Log( StatusMessage.PROCESSING, message );
	}

	private TrackedProfileOperation BeginTrackedOperation( string initialStatus )
	{
		CancellationTokenSource reporterCts = this._reporter.BeginOperation( canPause: false );
		CancellationTokenSource? opCts = null;
		CancellationTokenSource? linkedCts = null;
		CancellationTokenRegistration cancelForward = default;
		try {
			opCts = CtsHelper.Replace( ref this._operationCts );
			linkedCts = CancellationTokenSource.CreateLinkedTokenSource( opCts.Token, reporterCts.Token );
			cancelForward = opCts.Token.Register( static state => {
				CancellationTokenSource target = (CancellationTokenSource)state!;
				try {
					if( !target.IsCancellationRequested ) {
						target.Cancel();
					}
				} catch( ObjectDisposedException ) {
				}
			}, reporterCts );
			this._reporter.Log( StatusMessage.PROCESSING, initialStatus );
			return new TrackedProfileOperation( this, this._reporter, opCts, linkedCts, cancelForward );
		} catch {
			cancelForward.Dispose();
			linkedCts?.Dispose();
			if( opCts is not null && ReferenceEquals( Interlocked.CompareExchange( ref this._operationCts, null, opCts ), opCts ) ) {
				opCts.Dispose();
			}
			this._reporter.Complete();
			throw;
		}
	}

	private sealed class TrackedProfileOperation(
		ProfileManagerViewModel owner,
		IOperationReporter reporter,
		CancellationTokenSource opCts,
		CancellationTokenSource linkedCts,
		CancellationTokenRegistration cancelForward ) : IDisposable
	{
		private int _disposed;

		public CancellationToken Token => linkedCts.Token;

		public void Dispose()
		{
			if( Interlocked.Exchange( ref this._disposed, 1 ) != 0 ) {
				return;
			}
			cancelForward.Dispose();
			linkedCts.Dispose();
			if( ReferenceEquals( Interlocked.CompareExchange( ref owner._operationCts, null, opCts ), opCts ) ) {
				opCts.Dispose();
			}
			reporter.Complete();
		}
	}

	internal static async Task InvalidateAndWaitPendingInitAsync( CancellationToken token = default )
	{
		while( true ) {
			Task? inflight;
			lock( InitGate ) {
				_initGeneration++;
				inflight = _inflightInitTask;
			}
			if( inflight is not { IsCompleted: false } ) {
				return;
			}
			try {
				await inflight.WaitAsync( token ).ConfigureAwait( false );
			} catch( OperationCanceledException ) when( token.IsCancellationRequested ) {
				throw;
			} catch {
			}
		}
	}

	private async Task RunOdooInitializeAsync(
		IProgress<string> stageProgress,
		List<(string Category, string Message)> errors,
		CancellationToken token )
	{
		long myGen;
		Task initTask;
		while( true ) {
			Task? priorInit;
			lock( InitGate ) {
				if( _inflightInitTask is { IsCompleted: false } existing ) {
					priorInit = existing;
				} else {
					myGen = ++_initGeneration;
					initTask = _inflightInitTask = Task.Run( () => OdooDefaults.Instance.InitializeAsync( stageProgress, token ), token );
					break;
				}
			}
			try {
				await priorInit.WaitAsync( token );
			} catch( Exception ) when( !token.IsCancellationRequested ) {
			}
			if( !this._session.IsLoggedIn ) {
				ClearCachedOdooAuth();
			}
		}

		try {
			await initTask.WaitAsync( token );
		} catch( OperationCanceledException ) when( token.IsCancellationRequested ) {
			LoginSession capturedSession = this._session;
			_ = initTask.ContinueWith(
				static ( t, state ) => {
					_ = t.Exception;
					(LoginSession s, long gen, Task task) = ( (LoginSession, long, Task) )state!;
					lock( InitGate ) {
						if( ReferenceEquals( _inflightInitTask, task ) ) {
							_inflightInitTask = null;
						}
						if( _initGeneration == gen && !s.IsLoggedIn ) {
							ClearCachedOdooAuth();
						}
					}
				},
				(capturedSession, myGen, initTask),
				CancellationToken.None,
				TaskContinuationOptions.ExecuteSynchronously,
				TaskScheduler.Default );
			throw;
		} catch( Exception ex ) {
			bool clearAuth;
			lock( InitGate ) {
				if( ReferenceEquals( _inflightInitTask, initTask ) ) {
					_inflightInitTask = null;
				}
				clearAuth = _initGeneration == myGen;
			}
			if( clearAuth ) {
				OdooDefaults.Instance.OdooId = 0;
			}
			errors.Add( (ProfileStatusRules.ClassifyErrorCategory( ex.Message ), ex.Message) );
			return;
		}

		bool isCurrentGen;
		lock( InitGate ) {
			if( ReferenceEquals( _inflightInitTask, initTask ) ) {
				_inflightInitTask = null;
			}
			isCurrentGen = _initGeneration == myGen;
		}
		if( !isCurrentGen ) {
			throw new OperationCanceledException( token );
		}
	}

	private async Task<bool> VerifyClientCompatibilityAsync( List<(string Category, string Message)> errors, CancellationToken token )
	{
		LoginStatusText = "Checking client compatibility…";
		if( await HackUpdater.EnsureUpdatedAsync( showOutdatedUpdater: true, token: token ) ) {
			_session.VersionMismatchMessage = null;
			OdooDefaults odoo = OdooDefaults.Instance;
			LogSession( StatusMessage.INFO, ProfileStatusCategory.Connection,
				$"Synced server metadata (node: {odoo.MyNode?.name ?? "(none)"}, {odoo.HpTypes?.Length ?? 0} file types, {odoo.HpProperties?.Length ?? 0} properties)." );
			return true;
		}
		ResetSessionState( clearVersionMismatch: false );
		string required = HackUpdater.RequiredVersionRequirement ?? "(unspecified)";
		string mismatchMsg =
			$"Access denied: HackPDM {ClientUpdate.CurrentText} does not satisfy the server's required version '{required}'. Update HackPDM to continue.";
		_session.VersionMismatchMessage = mismatchMsg;
		_dialogs.CloseSearchWindow();
		errors.Add( (ProfileStatusCategory.Login, mismatchMsg) );
		return false;
	}

	// ------------------------------------------------------------------ profile IO & inspection

	private static (bool Changed, bool HasPasswordAfterApply) ApplyProfileAndDetectChange( SavedProfileData profile )
	{
		OdooDefaults d = OdooDefaults.Instance;
		var before = (d.OdooUrl, d.OdooDb, d.OdooUser, d.OdooPass, d.OdooCredentialTarget, Pwa: HackDefaults.Instance.PwaPathAbsolute);
		ProfileStore.Apply( profile );
		bool changed = !string.Equals( before.Pwa, HackDefaults.Instance.PwaPathAbsolute, PwaPaths.PathComparison )
			|| !string.Equals( before.OdooUrl, d.OdooUrl, StringComparison.OrdinalIgnoreCase )
			|| !string.Equals( before.OdooDb, d.OdooDb, StringComparison.Ordinal )
			|| !string.Equals( before.OdooUser, d.OdooUser, StringComparison.Ordinal )
			|| !string.Equals( before.OdooPass, d.OdooPass, StringComparison.Ordinal )
			|| !string.Equals( before.OdooCredentialTarget, d.OdooCredentialTarget, StringComparison.Ordinal );
		bool hasPass = !string.IsNullOrEmpty( profile.Password ) || !string.IsNullOrEmpty( d.OdooPass );
		return (changed, hasPass);
	}

	private Task SaveAsync( Func<SavedProfileData> buildProfile, string label ) => GuardProfileAsync(
		$"Save {label}", ProfileStatusCategory.Configuration, async () => {
			if( await _pickers.PickSaveFileAsync( "JSON file", ProfileExtension, "hack-odoo" ) is not { } path )
				return;
			string fileName = Path.GetFileName( path );
			try {
				await ProfileStore.WriteAsync( path, await Task.Run( buildProfile ) );
				LogBanner( StatusMessage.INFO, ProfileStatusCategory.Configuration, $"Saved {label}: '{fileName}'." );
			} catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException or JsonException ) {
				LogError( ProfileStatusCategory.Configuration, $"Failed saving {label} '{fileName}': {ex.Message}" );
				await _dialogs.ShowMessageAsync(
					$"Unable to save {label}: {ex.Message}", "Save Failed", MessageBoxButtons.OK, MessageBoxIcon.Error );
			}
		} );

	private async Task WaitPendingInspectAsync( CancellationToken token )
	{
		if( _inspectTask is not { IsCompleted: false } pending )
			return;
		try {
			await pending.WaitAsync( token );
		} catch( OperationCanceledException ) when( !token.IsCancellationRequested ) {
		}
	}

	private async Task RunInspectAsync( bool forceLog, CancellationToken token )
	{
		try {
			var (target, findings) = await Task.Run( GatherEnvironmentSnapshot, token );
			if( token.IsCancellationRequested )
				return;

			this.ConnectionTargetText = target;
			this.RefreshKeyringWarning();
			string fingerprint = string.Join( '|', findings.Select( static f => $"{(int)f.Status}:{f.Category}:{f.Message}" ) );
			if( forceLog || !string.Equals( _session.LastReadinessFingerprint, fingerprint, StringComparison.Ordinal ) ) {
				_session.LastReadinessFingerprint = fingerprint;
				UiGuards.RunSuppressed( ref _batchingSessionLogs, () => {
					foreach( var item in findings )
						_session.AddStatus( item.Status, item.Category, item.Message );
				} );
				SyncFromSession();
			}

			var firstError = findings.FirstOrDefault( static f => f.Status == StatusMessage.ERROR && f.Message.Length > 0 );
			var firstWarning = findings.FirstOrDefault( static f => f.Status == StatusMessage.WARNING && f.Message.Length > 0 );
			if( firstError.Message is { Length: > 0 } )
				SetBanner( StatusMessage.ERROR, firstError.Category, firstError.Message );
			else if( firstWarning.Message is { Length: > 0 } )
				SetBanner( StatusMessage.WARNING, firstWarning.Category, firstWarning.Message );
			else if( _session.LastErrors is { Count: > 0 } lastErrors ) {
				BasicStatusMessage latest = lastErrors[ ^1 ];
				SetBanner( latest.Status, latest.Category, latest.Message ?? string.Empty );
			} else if( IsLoggedIn )
				SetBanner( StatusMessage.SUCCESS, ProfileStatusCategory.Login, $"Connected as {ConnectionTargetText}." );
		} catch( OperationCanceledException ) when( token.IsCancellationRequested ) {
		} catch( Exception ex ) {
			HackLogger.Warn( "ProfileManager", $"Environment inspection failed: {ex.Message}", ex );
		}
	}

	private (string Target, List<(StatusMessage Status, string Category, string Message)> Findings) GatherEnvironmentSnapshot()
	{
		List<(StatusMessage Status, string Category, string Message)> findings = [];
		void AddCfg( StatusMessage status, string message ) => findings.Add( (status, ProfileStatusCategory.Configuration, message) );

		var (odoo, host, port, useHttps, url) = ReadOdooEndpoint();
		string db = odoo.OdooDb?.Trim() ?? string.Empty;
		string user = odoo.OdooUser?.Trim() ?? string.Empty;
		string pass = odoo.OdooPass ?? string.Empty;

		if( host.Length == 0 )
			AddCfg( StatusMessage.ERROR, "Odoo server address is not configured." );
		else if( port.Length > 0 && ( !int.TryParse( port, out int parsedPort ) || parsedPort is < 1 or > 65535 ) )
			AddCfg( StatusMessage.ERROR, $"Odoo port '{port}' is invalid (expected 1–65535)." );

		if( db.Length == 0 )
			AddCfg( StatusMessage.ERROR, "Odoo database name is not configured." );
		if( user.Length == 0 || pass.Length == 0 )
			AddCfg( StatusMessage.WARNING, "Odoo username or password is not set." );
		if( host.Length > 0 && db.Length > 0 && user.Length > 0 )
			AddCfg( StatusMessage.INFO, $"Odoo configuration target: {user} @ {db} ({url})." );

		string pwa = HackDefaults.Instance.PwaPathAbsolute.Trim();
		if( pwa.Length == 0 )
			AddCfg( StatusMessage.WARNING, "Local workspace folder (PWA) is not configured." );
		else if( !Directory.Exists( pwa ) )
			AddCfg( StatusMessage.WARNING, $"Local workspace folder does not exist yet: '{pwa}'." );
		else
			AddCfg( StatusMessage.INFO, $"Local workspace folder ready: '{pwa}'." );

		if( host.Length > 0 ) {
			var (secStatus, secMsg) = EvaluateEndpointSecurity( url, useHttps, forTest: false );
			findings.Add( (secStatus, ProfileStatusCategory.Connection, secMsg) );
		}
		if( CrossPlatformCredentialManager.IsDegraded ) {
			string? detail = CrossPlatformCredentialManager.DegradedWarning;
			string keyringMessage = string.IsNullOrWhiteSpace( detail )
				? DefaultKeyringDegradedWarning
				: detail.Trim();
			findings.Add( (StatusMessage.WARNING, ProfileStatusCategory.Settings, keyringMessage) );
		}
		if( _inspectSettings() is { } settingsItems )
			findings.AddRange( settingsItems );

		return (ProfileStatusRules.FormatConnectionTarget( host, port, useHttps, url, user, db ), findings);
	}

	private static (StatusMessage Status, string Message) EvaluateEndpointSecurity( string url, bool useHttps, bool forTest )
	{
		if( OdooEndpoint.InsecureReason( url, allowPlainHttp: !useHttps ) is { } blocked )
			return (StatusMessage.ERROR, blocked);
		if( !useHttps && OdooEndpoint.InsecureReason( url, allowPlainHttp: false ) is not null ) {
			string noun = forTest ? "credentials" : "passwords";
			return (StatusMessage.WARNING, $"Plain HTTP enabled for {url}; {noun} are not encrypted.");
		}
		return (StatusMessage.INFO, forTest ? $"Endpoint policy valid: {url}." : $"Connection endpoint ready: {url}.");
	}

	// ------------------------------------------------------------------ status list & banner helpers

	private static (OdooDefaults Odoo, string Host, string Port, bool UseHttps, string Url) ReadOdooEndpoint()
	{
		OdooDefaults odoo = OdooDefaults.Instance;
		string host = odoo.OdooAddress?.Trim() ?? string.Empty;
		string port = odoo.OdooPort?.Trim() ?? string.Empty;
		string url = odoo.OdooUrl is { Length: > 0 } existing ? existing : OdooEndpoint.BuildUrl( host, port, odoo.OdooUseHttps );
		return (odoo, host, port, odoo.OdooUseHttps, url);
	}

	private static string FormatConnectionTarget()
	{
		OdooDefaults o = OdooDefaults.Instance;
		return ProfileStatusRules.FormatConnectionTarget( o.OdooAddress, o.OdooPort, o.OdooUseHttps, o.OdooUrl, o.OdooUser, o.OdooDb );
	}

	private static void ClearCachedOdooAuth()
	{
		OdooDefaults.Instance.OdooId = 0;
		OdooDefaults.Instance.Lookups = OdooLookupCache.Empty;
	}

	private async Task GuardProfileAsync( string what, string category, Func<Task> body )
	{
		try {
			await body();
		} catch( OperationCanceledException ) {
		} catch( Exception ex ) {
			HackLogger.Error( "Profile", $"{what} failed: {ex.Message}", ex );
			LogError( category, $"{what} failed: {ex.Message}" );
		}
	}

	private void ResetSessionState( bool clearVersionMismatch )
	{
		IsLoggedIn = false;
		if( clearVersionMismatch )
			_session.VersionMismatchMessage = null;
		ClearCachedOdooAuth();
		this._telemetry?.OnSessionSignedOut();
		_onAuthStateChanged?.Invoke();
		_search.ResetForSessionChange();
	}

	private void LogError( string category, string message )
		=> LogBanner( StatusMessage.ERROR, category, message );

	private void LogBanner( StatusMessage status, string category, string message )
		=> LogSession( status, category, message, updateBanner: true );

	private void LogSession( StatusMessage status, string category, string message, bool updateBanner = false )
	{
		BasicStatusMessage entry = _session.AddStatus( status, category, message );
		if( updateBanner )
			UiDispatcher.RunOrPost( () => SetBanner( entry.Status, entry.Category, entry.Message ?? string.Empty ) );
	}

	private void SetBanner( StatusMessage status, string category, string message )
	{
		if( string.IsNullOrWhiteSpace( message ) ) {
			HasBanner = false;
			ShowOpenConfigurationsAction = false;
			return;
		}
		BannerStatus = status;
		string levelWord = status switch
		{
			StatusMessage.ERROR => "Error",
			StatusMessage.WARNING => "Warning",
			StatusMessage.SUCCESS => "Ready",
			_ => "Status",
		};
		BannerTitle = string.IsNullOrEmpty( category ) ? levelWord : $"{category} {levelWord}";
		BannerMessage = message;
		ShowOpenConfigurationsAction = status is StatusMessage.ERROR or StatusMessage.WARNING
			&& category is ProfileStatusCategory.Configuration or ProfileStatusCategory.Connection;
		HasBanner = true;
	}

	private void OnSessionMessageLogged( BasicStatusMessage entry )
	{
		if( _batchingSessionLogs )
			return;
		UiDispatcher.RunOrPost( () => {
			StatusCounts counts = _counts;
			ProfileStatusRules.AppendCapped(
				OStatus, FilteredStatus, ref counts, entry, MatchesFilters, SelectedStatusMessage, out bool clearSelected );
			_counts = counts;
			if( clearSelected )
				SelectedStatusMessage = null;
			if( entry.Status is StatusMessage.ERROR or StatusMessage.WARNING or StatusMessage.SUCCESS )
				SetBanner( entry.Status, entry.Category, entry.Message ?? string.Empty );
			UpdateCountsAndHints();
		} );
	}

	private void OnSessionMessagesCleared() => UiDispatcher.RunOrPost( () => {
		OStatus.ClearIfNonEmpty();
		FilteredStatus.ClearIfNonEmpty();
		SelectedStatusMessage = null;
		_counts = default;
		UpdateCountsAndHints();
	} );

	private void SyncFromSession()
	{
		_counts = ProfileStatusRules.SyncCapped(
			_session.LastErrors, OStatus.ReplaceAll, FilteredStatus.ReplaceAll,
			MatchesFilters, SelectedStatusMessage, out bool clearSelected );
		if( clearSelected )
			SelectedStatusMessage = null;
		UpdateCountsAndHints();
	}

	private void ApplyFilters()
	{
		List<BasicStatusMessage> matching = [ .. OStatus.Reverse().Where( MatchesFilters ) ];
		FilteredStatus.ReplaceAll( matching );
		if( SelectedStatusMessage is { } current && !matching.Contains( current ) )
			SelectedStatusMessage = null;
		UpdateCountsAndHints();
	}

	private bool MatchesFilters( BasicStatusMessage item )
		=> ProfileStatusRules.MatchesFilters( item, SelectedCategoryFilterIndex, CategoryFilterOptions, SelectedLevelFilterIndex );

	private void UpdateCountsAndHints()
	{
		OnPropertyChanged( nameof( IsFilteredStatusEmpty ) );
		StatusCountsText = ProfileStatusRules.FormatCountsText( OStatus.Count, _counts );
		bool filteredEmpty = OStatus.Count > 0 && FilteredStatus.Count == 0;
		EmptyHintTitle = filteredEmpty ? "No matching status messages" : "Ready to connect";
		EmptyHintSubtitle = OStatus.Count == 0
			? "Click Odoo Login or Test Connection to record login, connection, config, and settings status."
			: filteredEmpty
				? "Change the area or severity filter above to view other recorded messages."
				: "Click Odoo Login below to authenticate and sync workspace metadata.";
	}
}