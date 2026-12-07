using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using HackPDM.Common;
using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.Login;

using Microsoft.UI.Xaml.Data;

namespace HackPDM.Settings;

/// <summary>View model for <see cref="AboutUpdatesView"/>: version metadata, update checks/install, and diagnostics links.</summary>
[Bindable]
public sealed partial class AboutUpdatesViewModel : ObservableObject, IDisposable
{
	private sealed class UpdateCoordinator
	{
		private readonly Lock _gate = new();
		private CancellationTokenSource? _updateCts;

		public bool IsUpdating { get; private set; }
		public UpdateInfo? AvailableUpdate { get; private set; }
		public string UpdateStatusText { get; private set; } = "Click Check for Updates to query your Odoo server and GitHub Releases.";
		public string ReleaseNotesUrl { get; private set; } = UpdatePolicyLogic.DefaultReleaseNotesUrl;
		public string? ServerPolicyOverride { get; private set; }

		public event Action? StateChanged;

		public void Cancel()
			=> CtsHelper.CancelAndDispose( ref _updateCts );

		public async Task CheckUpdatesAsync( Func<string> computeServerPolicy )
		{
			CancellationToken token;
			lock( _gate )
			{
				if( IsUpdating )
					return;
				IsUpdating = true;
				AvailableUpdate = null;
				UpdateStatusText = "Checking for updates…";
				token = CtsHelper.Replace( ref _updateCts ).Token;
			}
			NotifyStateChanged();

			try
			{
				Result<UpdateInfo?> result = await HackUpdater.CheckForUpdateAsync( allowGitHubFallback: true, token: token );
				if( token.IsCancellationRequested )
					return;

				lock( _gate )
				{
					ServerPolicyOverride = computeServerPolicy();
					if( !result.Ok )
					{
						UpdateStatusText = $"Update check failed: {result.Error}";
						return;
					}
					if( result.Value is null )
					{
						UpdateStatusText = $"You are up to date (HackPDM {ClientUpdate.CurrentText}).";
						return;
					}

					UpdateInfo update = result.Value;
					AvailableUpdate = update;
					if( !string.IsNullOrWhiteSpace( update.ReleaseNotesUrl ) )
						ReleaseNotesUrl = update.ReleaseNotesUrl;

					string kind = update.IsMandatory ? "Required update" : "Update";
					UpdateStatusText = $"{kind} available: HackPDM {update.Version} (from {update.Source}).";
				}
			}
			catch( OperationCanceledException ) when( token.IsCancellationRequested )
			{
			}
			catch( Exception ex )
			{
				HackLogger.Error( "Updater", $"Manual update check failed: {ex.Message}", ex );
				lock( _gate )
					UpdateStatusText = $"Update check failed: {ex.Message}";
			}
			finally
			{
				lock( _gate )
				{
					ServerPolicyOverride = computeServerPolicy();
					IsUpdating = false;
				}
				NotifyStateChanged();
			}
		}

		public async Task InstallUpdateAsync()
		{
			UpdateInfo update;
			CancellationToken token;
			lock( _gate )
			{
				if( IsUpdating || AvailableUpdate is not { } available )
					return;
				update = available;
				IsUpdating = true;
				UpdateStatusText = $"Downloading and verifying HackPDM {update.Version}…";
				token = CtsHelper.Replace( ref _updateCts ).Token;
			}
			NotifyStateChanged();

			try
			{
				bool ok = await HackUpdater.InstallUpdateAsync( update, token );
				if( token.IsCancellationRequested )
					return;
				lock( _gate )
					UpdateStatusText = ok ? "Update package downloaded." : "Update was not installed.";
			}
			catch( OperationCanceledException ) when( token.IsCancellationRequested )
			{
			}
			catch( Exception ex )
			{
				HackLogger.Error( "Updater", $"Installing update failed: {ex.Message}", ex );
				lock( _gate )
					UpdateStatusText = $"Update failed: {ex.Message}";
			}
			finally
			{
				lock( _gate )
					IsUpdating = false;
				NotifyStateChanged();
			}
		}

		public void Snapshot( out bool isUpdating, out UpdateInfo? availableUpdate, out string statusText, out string releaseNotesUrl, out string? policy )
		{
			lock( _gate )
			{
				isUpdating = IsUpdating;
				availableUpdate = AvailableUpdate;
				statusText = UpdateStatusText;
				releaseNotesUrl = ReleaseNotesUrl;
				policy = ServerPolicyOverride;
			}
		}

		private void NotifyStateChanged()
			=> UiDispatcher.RunOrPost( () => StateChanged?.Invoke() );
	}

	private static readonly UpdateCoordinator Coordinator = new();

	private readonly IPdmOperationLock? _operationLock;
	private string _releaseNotesUrl = UpdatePolicyLogic.DefaultReleaseNotesUrl;
	private bool _attached;

	public AboutUpdatesViewModel( IPdmOperationLock? operationLock = null )
	{
		_operationLock = operationLock;
		IsOperationLocked = _operationLock?.IsLocked ?? false;
		Attach();
	}

	public string VersionText { get; } = $"Version {ClientUpdate.CurrentText}";
	public string RuntimeText { get; } = $"{RuntimeInformation.FrameworkDescription}  •  {RuntimeInformation.OSDescription.Trim()}";

	[ObservableProperty] public partial string ServerPolicyText { get; set; } = string.Empty;
	[ObservableProperty] public partial string UpdateStatusText { get; set; } = "Click Check for Updates to query your Odoo server and GitHub Releases.";

	[ObservableProperty]
	[NotifyCanExecuteChangedFor( nameof( CheckUpdatesCommand ), nameof( InstallUpdateCommand ) )]
	public partial bool IsUpdating { get; set; }

	[ObservableProperty]
	[NotifyCanExecuteChangedFor( nameof( InstallUpdateCommand ) )]
	[NotifyPropertyChangedFor( nameof( HasAvailableUpdate ), nameof( InstallButtonText ) )]
	public partial UpdateInfo? AvailableUpdate { get; set; }

	[ObservableProperty]
	[NotifyCanExecuteChangedFor( nameof( InstallUpdateCommand ) )]
	public partial bool IsOperationLocked { get; private set; }

	public bool HasAvailableUpdate => AvailableUpdate is not null;
	public string InstallButtonText => AvailableUpdate is { } u ? $"Download & Install {u.Version}" : "Download & Install";

	private bool CanCheckUpdates() => !IsUpdating;
	private bool CanInstallUpdate() => !IsUpdating && !IsOperationLocked && AvailableUpdate is not null;

	public void Attach()
	{
		if( !_attached )
		{
			Coordinator.StateChanged += OnCoordinatorStateChanged;
			if( _operationLock is not null )
				_operationLock.StateChanged += OnOperationLockStateChanged;
			_attached = true;
		}
		IsOperationLocked = _operationLock?.IsLocked ?? false;
		SyncFromCoordinator();
		RefreshServerPolicy();
	}

	public void Detach()
	{
		if( !_attached )
			return;
		Coordinator.StateChanged -= OnCoordinatorStateChanged;
		if( _operationLock is not null )
			_operationLock.StateChanged -= OnOperationLockStateChanged;
		_attached = false;
	}

	private void OnOperationLockStateChanged()
	{
		if( _attached )
			UiDispatcher.RunOrPost( () =>
			{
				if( _attached )
					IsOperationLocked = _operationLock?.IsLocked ?? false;
			} );
	}

	public void RefreshServerPolicy() => ServerPolicyText = FormatServerPolicy();

	private static string FormatServerPolicy()
	{
		string? required = HackUpdater.RequiredVersionRequirement;
		string? latest = HackUpdater.LatestServerVersion;
		return ( string.IsNullOrWhiteSpace( required ), string.IsNullOrWhiteSpace( latest ) ) switch
		{
			( true, true ) => "Server update policy: not connected or no policy configured (GitHub Releases fallback enabled).",
			( false, true ) => $"Server required version: {required}",
			( true, false ) => $"Server latest published version: {latest}",
			( false, false ) => $"Server required version: {required}  •  Latest published: {latest}",
		};
	}

	public void CancelPendingUpdates() => Coordinator.Cancel();

	public void Dispose() => Detach();

	private void OnCoordinatorStateChanged()
	{
		if( _attached )
			SyncFromCoordinator();
	}

	private void SyncFromCoordinator()
	{
		Coordinator.Snapshot( out bool isUpdating, out UpdateInfo? available, out string status, out string releaseNotes, out string? policy );
		IsUpdating = isUpdating;
		AvailableUpdate = available;
		UpdateStatusText = status;
		_releaseNotesUrl = releaseNotes;
		if( policy is not null )
			ServerPolicyText = policy;
	}

	[RelayCommand( CanExecute = nameof( CanCheckUpdates ) )]
	private Task CheckUpdatesAsync() => Coordinator.CheckUpdatesAsync( FormatServerPolicy );

	[RelayCommand( CanExecute = nameof( CanInstallUpdate ) )]
	private async Task InstallUpdateAsync()
	{
		using IDisposable? lease = _operationLock?.TryAcquire( "Install Update" );
		if( _operationLock is not null && lease is null )
		{
			await AppComposition.Dialogs.ShowMessageAsync( _operationLock.FormatBusyMessage( "Install Update" ), "Operation In Progress", MessageBoxButtons.OK, MessageBoxIcon.Information );
			return;
		}
		await Coordinator.InstallUpdateAsync();
	}

	[RelayCommand]
	private void OpenReleaseNotes() => ShellLauncher.OpenUrl( _releaseNotesUrl );

	[RelayCommand]
	private async Task OpenLogsAsync()
	{
		await Task.Run( static () =>
		{
			try { Directory.CreateDirectory( HackLogger.LogDirectory ); }
			catch { }
			ShellLauncher.OpenFolder( HackLogger.LogDirectory );
		} );
	}

	[RelayCommand]
	private void OpenRepo() => ShellLauncher.OpenUrl( "https://github.com/moonxbears/wyrmpdm" );
}
