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
using HackPDM.Dialogs;
using HackPDM.Infrastructure;
using HackPDM.Login;

using Microsoft.UI.Xaml.Data;

namespace HackPDM.Settings;

/// <summary>View model for <see cref="AboutUpdatesView"/>: version metadata, update checks/install, and diagnostics links.</summary>
[Bindable]
public sealed partial class AboutUpdatesViewModel : OperationLockedViewModelBase
{
	private const string DefaultStatus = "Click Check for Updates to query your Odoo server and GitHub Releases.";

	private static readonly Lock s_stateGate = new();
	private static CancellationTokenSource? s_updateCts;
	private static bool s_sharedUpdating;
	private static UpdateInfo? s_sharedUpdate;
	private static string s_sharedStatus = DefaultStatus;
	private static string s_sharedReleaseNotesUrl = UpdateRules.DefaultReleaseNotesUrl;
	private static string? s_sharedPolicyOverride;
	private static event Action? SharedStateChanged;

	private readonly IFilePickerService? _filePickers;
	private readonly IDialogService? _dialogs;
	private string _releaseNotesUrl = UpdateRules.DefaultReleaseNotesUrl;

	public AboutUpdatesViewModel(
		IPdmOperationLock? operationLock = null,
		IFilePickerService? filePickers = null,
		IDialogService? dialogs = null ) : base( operationLock )
	{
		this._filePickers = filePickers;
		this._dialogs = dialogs;
		this.Attach();
	}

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

	[ObservableProperty]
	[NotifyCanExecuteChangedFor( nameof( ExportDiagnosticsCommand ) )]
	public partial bool IsExportingDiagnostics { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( HasDiagnosticsStatus ) )]
	public partial string DiagnosticsStatusText { get; set; } = string.Empty;

	public bool HasAvailableUpdate => this.AvailableUpdate is not null;
	public string InstallButtonText => this.AvailableUpdate is { } u ? $"Download & Install {u.Version}" : "Download & Install";
	public bool HasDiagnosticsStatus => !string.IsNullOrWhiteSpace( this.DiagnosticsStatusText );

	public void RefreshServerPolicy() => this.ServerPolicyText = FormatServerPolicy();
	public void CancelPendingUpdates() => CtsHelper.CancelAndDispose( ref s_updateCts );

	protected override void OnAttached()
	{
		SharedStateChanged += this.OnSharedStateChanged;
		this.SyncFromSharedState();
		this.RefreshServerPolicy();
	}

	protected override void OnDetached() => SharedStateChanged -= this.OnSharedStateChanged;

	protected override void OnOperationLockChanged()
	{
		this.CheckUpdatesCommand.NotifyCanExecuteChanged();
		this.InstallUpdateCommand.NotifyCanExecuteChanged();
	}

	private bool CanCheckUpdates() => !this.IsUpdating && !this.IsOperationLocked;
	private bool CanInstallUpdate() => !this.IsUpdating && !this.IsOperationLocked && this.AvailableUpdate is not null;
	private bool CanExportDiagnostics() => !this.IsExportingDiagnostics;

	private void OnSharedStateChanged()
	{
		if( this.LockGate.IsAttached ) {
			this.SyncFromSharedState();
		}
	}

	private void SyncFromSharedState()
	{
		bool updating;
		UpdateInfo? available;
		string status;
		string releaseNotesUrl;
		string? policyOverride;
		lock( s_stateGate ) {
			updating = s_sharedUpdating;
			available = s_sharedUpdate;
			status = s_sharedStatus;
			releaseNotesUrl = s_sharedReleaseNotesUrl;
			policyOverride = s_sharedPolicyOverride;
		}
		this.IsUpdating = updating;
		this.AvailableUpdate = available;
		this.UpdateStatusText = status;
		this._releaseNotesUrl = releaseNotesUrl;
		if( policyOverride is not null ) {
			this.ServerPolicyText = policyOverride;
		}
	}

	private static string FormatServerPolicy()
	{
		string? required = HackUpdater.RequiredVersionRequirement;
		string? latest = HackUpdater.LatestServerVersion;
		return ( string.IsNullOrWhiteSpace( required ), string.IsNullOrWhiteSpace( latest ) ) switch {
			(true, true ) => "Server update policy: not connected or no policy configured (GitHub Releases fallback enabled).",
			(false, true ) => $"Server required version: {required}",
			(true, false ) => $"Server latest published version: {latest}",
			(false, false ) => $"Server required version: {required}  •  Latest published: {latest}",
		};
	}

	[RelayCommand( CanExecute = nameof( CanCheckUpdates ) )]
	private Task CheckUpdatesAsync() => this.RunWithLockAsync( AppComposition.Dialogs, "Check for Updates", () => RunSharedUpdateAsync(
		static () => "Checking for updates…",
		clearAvailable: true,
		async token =>
		{
			Result<UpdateInfo?> result = await HackUpdater.CheckForUpdateAsync( allowGitHubFallback: true, token: token );
			if( token.IsCancellationRequested ) {
				return;
			}
			lock( s_stateGate ) {
				s_sharedPolicyOverride = FormatServerPolicy();
				if( !result.Ok ) {
					s_sharedStatus = $"Update check failed: {result.Error}";
				} else if( result.Value is not { } update ) {
					s_sharedStatus = $"You are up to date (HackPDM {ClientUpdate.CurrentText}).";
				} else {
					s_sharedUpdate = update;
					s_sharedReleaseNotesUrl = ClientUpdate.IsSafeHttpsUrl( update.ReleaseNotesUrl, out Uri? safeNotesUri, ClientUpdate.AllowedGitHubWebHosts )
						? safeNotesUri!.AbsoluteUri
						: UpdateRules.DefaultReleaseNotesUrl;
					string kind = update.IsMandatory ? "Required update" : "Update";
					s_sharedStatus = $"{kind} available: HackPDM {update.Version} (from {update.Source}).";
				}
			}
		},
		"Manual update check failed",
		"Update check failed",
		onFinallyLocked: static () => s_sharedPolicyOverride = FormatServerPolicy() ) );

	[RelayCommand( CanExecute = nameof( CanInstallUpdate ) )]
	private Task InstallUpdateAsync() => this.RunWithLockAsync( AppComposition.Dialogs, "Install Update", () =>
	{
		UpdateInfo? target = null;
		return RunSharedUpdateAsync(
			() => ( target = s_sharedUpdate ) is null ? null : $"Downloading and verifying HackPDM {target.Version}…",
			clearAvailable: false,
			async token =>
			{
				bool ok = await HackUpdater.InstallUpdateAsync( target!, token );
				if( !token.IsCancellationRequested ) {
					lock( s_stateGate ) {
						s_sharedStatus = ok ? "Update package downloaded." : "Update was not installed.";
					}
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
		lock( s_stateGate ) {
			if( s_sharedUpdating || resolveStatus() is not { } statusText ) {
				return;
			}
			s_sharedUpdating = true;
			if( clearAvailable ) {
				s_sharedUpdate = null;
			}
			s_sharedStatus = statusText;
			token = CtsHelper.Replace( ref s_updateCts ).Token;
		}
		UiDispatcher.RunOrPost( static () => SharedStateChanged?.Invoke() );

		try {
			await work( token );
		} catch( OperationCanceledException ) when( token.IsCancellationRequested ) {
		} catch( Exception ex ) {
			HackLogger.Error( "Updater", $"{logPrefix}: {ex.Message}", ex );
			lock( s_stateGate ) {
				s_sharedStatus = $"{statusPrefix}: {ex.Message}";
			}
		} finally {
			lock( s_stateGate ) {
				onFinallyLocked?.Invoke();
				s_sharedUpdating = false;
			}
			UiDispatcher.RunOrPost( static () => SharedStateChanged?.Invoke() );
		}
	}

	[RelayCommand( CanExecute = nameof( CanExportDiagnostics ) )]
	private async Task ExportDiagnosticsAsync()
	{
		if( this._filePickers is null ) {
			return;
		}

		try {
			string? destinationPath = await this._filePickers.PickSaveFileAsync(
				"ZIP Archive",
				".zip",
				$"hackpdm-diagnostics-{DateTime.UtcNow:yyyyMMdd-HHmmss}" );
			if( string.IsNullOrWhiteSpace( destinationPath ) ) {
				return;
			}

			this.IsExportingDiagnostics = true;
			this.DiagnosticsStatusText = "Exporting diagnostics bundle…";

			DiagnosticsBundleResult result = await Task.Run( () => DiagnosticsBundleExporter.ExportAsync( destinationPath ) );
			string skippedSuffix = result.SkippedFiles > 0 ? $" ({result.SkippedFiles} skipped)" : string.Empty;
			string summary = $"Exported {result.LogFilesIncluded} log file(s) and {result.ConfigFilesIncluded} config file(s){skippedSuffix} to {result.ArchivePath}.";
			this.DiagnosticsStatusText = summary;
			HackLogger.Info( "Diagnostics", summary );

			if( this._dialogs is { } dialogs ) {
				DialogResult choice = await dialogs.ShowMessageAsync(
					$"{summary}{Environment.NewLine}{Environment.NewLine}Open the containing folder?",
					"Diagnostics Bundle Exported",
					MessageBoxButtons.YesNo,
					MessageBoxIcon.Information );
				if( choice == DialogResult.Yes && Path.GetDirectoryName( result.ArchivePath ) is { Length: > 0 } folder ) {
					ShellLauncher.OpenFolder( folder );
				}
			}
		} catch( Exception ex ) {
			HackLogger.Error( "Diagnostics", $"Diagnostics export failed: {ex.Message}", ex );
			this.DiagnosticsStatusText = $"Diagnostics export failed: {ex.Message}";
			if( this._dialogs is { } dialogs ) {
				await ShowErrorSafeAsync(
					dialogs,
					"Diagnostics",
					"Diagnostics Export Failed",
					$"Could not export diagnostics bundle: {ex.Message}" );
			}
		} finally {
			this.IsExportingDiagnostics = false;
		}
	}

	[RelayCommand]
	private void OpenReleaseNotes()
	{
		if( ClientUpdate.IsSafeHttpsUrl( this._releaseNotesUrl, out Uri? safeUri, ClientUpdate.AllowedGitHubWebHosts ) ) {
			ShellLauncher.OpenUrl( safeUri!.AbsoluteUri );
		} else {
			HackLogger.Warn( "Updater", $"Blocked opening unsafe release notes URL '{ClientUpdate.RedactUrlForLog( this._releaseNotesUrl )}'." );
		}
	}

	[RelayCommand]
	private void OpenRepo() => ShellLauncher.OpenUrl( "https://github.com/moonxbears/wyrmpdm" );

	[RelayCommand]
	private Task OpenLogsAsync() => Task.Run( static () =>
	{
		try {
			Directory.CreateDirectory( HackLogger.LogDirectory );
		} catch {
		}
		ShellLauncher.OpenFolder( HackLogger.LogDirectory );
	} );
}