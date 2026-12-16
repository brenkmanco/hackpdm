using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.Infrastructure;
using HackPDM.Login;

using Microsoft.UI.Xaml.Data;

namespace HackPDM.Settings;

/// <summary>View model for <see cref="AboutUpdatesView"/>: version metadata, update checks/install, and diagnostics links.</summary>
[Bindable]
public sealed partial class AboutUpdatesViewModel : OperationLockedViewModelBase
{
	private const string DefaultStatus = "Click Check for Updates to query your Odoo server and GitHub Releases.";

	private static readonly Lock StateGate = new();
	private static CancellationTokenSource? _updateCts;
	private static bool _sharedUpdating;
	private static UpdateInfo? _sharedUpdate;
	private static string _sharedStatus = DefaultStatus;
	private static string _sharedReleaseNotesUrl = UpdateRules.DefaultReleaseNotesUrl;
	private static string? _sharedPolicyOverride;
	private static event Action? SharedStateChanged;

	private string _releaseNotesUrl = UpdateRules.DefaultReleaseNotesUrl;

	public AboutUpdatesViewModel( IPdmOperationLock? operationLock = null ) : base( operationLock ) => Attach();

	public string VersionText { get; } = $"Version {ClientUpdate.CurrentText}";
	public string RuntimeText { get; } = $"{RuntimeInformation.FrameworkDescription}  •  {RuntimeInformation.OSDescription.Trim()}";

	[ObservableProperty] public partial string ServerPolicyText { get; set; } = string.Empty;
	[ObservableProperty] public partial string UpdateStatusText { get; set; } = DefaultStatus;

	[ObservableProperty]
	[NotifyCanExecuteChangedFor( nameof( CheckUpdatesCommand ), nameof( InstallUpdateCommand ) )]
	public partial bool IsUpdating { get; set; }

	[ObservableProperty]
	[NotifyCanExecuteChangedFor( nameof( InstallUpdateCommand ) )]
	[NotifyPropertyChangedFor( nameof( HasAvailableUpdate ), nameof( InstallButtonText ) )]
	public partial UpdateInfo? AvailableUpdate { get; set; }

	public bool HasAvailableUpdate => AvailableUpdate is not null;
	public string InstallButtonText => AvailableUpdate is { } u ? $"Download & Install {u.Version}" : "Download & Install";

	public void RefreshServerPolicy() => ServerPolicyText = FormatServerPolicy();
	public void CancelPendingUpdates() => CtsHelper.CancelAndDispose( ref _updateCts );

	protected override void OnAttached()
	{
		SharedStateChanged += OnSharedStateChanged;
		SyncFromSharedState();
		RefreshServerPolicy();
	}

	protected override void OnDetached() => SharedStateChanged -= OnSharedStateChanged;
	protected override void OnOperationLockChanged()
	{
		CheckUpdatesCommand.NotifyCanExecuteChanged();
		InstallUpdateCommand.NotifyCanExecuteChanged();
	}

	private bool CanCheckUpdates() => !IsUpdating && !IsOperationLocked;
	private bool CanInstallUpdate() => !IsUpdating && !IsOperationLocked && AvailableUpdate is not null;

	private void OnSharedStateChanged()
	{
		if( LockGate.IsAttached )
			SyncFromSharedState();
	}

	private void SyncFromSharedState()
	{
		bool updating;
		UpdateInfo? available;
		string status;
		string releaseNotesUrl;
		string? policyOverride;
		lock( StateGate ) {
			updating = _sharedUpdating;
			available = _sharedUpdate;
			status = _sharedStatus;
			releaseNotesUrl = _sharedReleaseNotesUrl;
			policyOverride = _sharedPolicyOverride;
		}
		IsUpdating = updating;
		AvailableUpdate = available;
		UpdateStatusText = status;
		_releaseNotesUrl = releaseNotesUrl;
		if( policyOverride is not null )
			ServerPolicyText = policyOverride;
	}

	private static string FormatServerPolicy()
	{
		string? required = HackUpdater.RequiredVersionRequirement;
		string? latest = HackUpdater.LatestServerVersion;
		return (string.IsNullOrWhiteSpace( required ), string.IsNullOrWhiteSpace( latest )) switch {
			(true, true ) => "Server update policy: not connected or no policy configured (GitHub Releases fallback enabled).",
			(false, true ) => $"Server required version: {required}",
			(true, false ) => $"Server latest published version: {latest}",
			(false, false ) => $"Server required version: {required}  •  Latest published: {latest}",
		};
	}

	[RelayCommand( CanExecute = nameof( CanCheckUpdates ) )]
	private Task CheckUpdatesAsync() => RunWithLockAsync( AppComposition.Dialogs, "Check for Updates", () => RunSharedUpdateAsync(
		static () => "Checking for updates…",
		clearAvailable: true,
		async token => {
			Result<UpdateInfo?> result = await HackUpdater.CheckForUpdateAsync( allowGitHubFallback: true, token: token );
			if( token.IsCancellationRequested )
				return;
			lock( StateGate ) {
				_sharedPolicyOverride = FormatServerPolicy();
				if( !result.Ok )
					_sharedStatus = $"Update check failed: {result.Error}";
				else if( result.Value is not { } update )
					_sharedStatus = $"You are up to date (HackPDM {ClientUpdate.CurrentText}).";
				else {
					_sharedUpdate = update;
					if( !string.IsNullOrWhiteSpace( update.ReleaseNotesUrl ) )
						_sharedReleaseNotesUrl = update.ReleaseNotesUrl;
					string kind = update.IsMandatory ? "Required update" : "Update";
					_sharedStatus = $"{kind} available: HackPDM {update.Version} (from {update.Source}).";
				}
			}
		},
		"Manual update check failed",
		"Update check failed",
		onFinallyLocked: static () => _sharedPolicyOverride = FormatServerPolicy() ) );

	[RelayCommand( CanExecute = nameof( CanInstallUpdate ) )]
	private Task InstallUpdateAsync() => RunWithLockAsync( AppComposition.Dialogs, "Install Update", () => {
		UpdateInfo? target = null;
		return RunSharedUpdateAsync(
			() => ( target = _sharedUpdate ) is null ? null : $"Downloading and verifying HackPDM {target.Version}…",
			clearAvailable: false,
			async token => {
				bool ok = await HackUpdater.InstallUpdateAsync( target!, token );
				if( !token.IsCancellationRequested ) {
					lock( StateGate )
						_sharedStatus = ok ? "Update package downloaded." : "Update was not installed.";
				}
			},
			"Installing update failed",
			"Update failed" );
	} );

	private static async Task RunSharedUpdateAsync(
		Func<string?> resolveStatus,
		bool clearAvailable,
		Func<CancellationToken, Task> work,
		string logPrefix,
		string statusPrefix,
		Action? onFinallyLocked = null )
	{
		CancellationToken token;
		lock( StateGate ) {
			if( _sharedUpdating || resolveStatus() is not { } statusText )
				return;
			_sharedUpdating = true;
			if( clearAvailable )
				_sharedUpdate = null;
			_sharedStatus = statusText;
			token = CtsHelper.Replace( ref _updateCts ).Token;
		}
		UiDispatcher.RunOrPost( static () => SharedStateChanged?.Invoke() );

		try {
			await work( token );
		} catch( OperationCanceledException ) when( token.IsCancellationRequested ) {
		} catch( Exception ex ) {
			HackLogger.Error( "Updater", $"{logPrefix}: {ex.Message}", ex );
			lock( StateGate )
				_sharedStatus = $"{statusPrefix}: {ex.Message}";
		} finally {
			lock( StateGate ) {
				onFinallyLocked?.Invoke();
				_sharedUpdating = false;
			}
			UiDispatcher.RunOrPost( static () => SharedStateChanged?.Invoke() );
		}
	}

	[RelayCommand]
	private void OpenReleaseNotes() => ShellLauncher.OpenUrl( _releaseNotesUrl );

	[RelayCommand]
	private void OpenRepo() => ShellLauncher.OpenUrl( "https://github.com/moonxbears/wyrmpdm" );

	[RelayCommand]
	private Task OpenLogsAsync() => Task.Run( static () => {
		try {
			Directory.CreateDirectory( HackLogger.LogDirectory );
		} catch {
		}
		ShellLauncher.OpenFolder( HackLogger.LogDirectory );
	} );
}