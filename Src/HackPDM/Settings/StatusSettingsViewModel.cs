using System;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;
using HackPDM.Core.Ops;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.Dialogs;
using HackPDM.Infrastructure;
using HackPDM.Status;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using Microsoft.UI.Xaml.Data;

namespace HackPDM.Settings;

/// <summary>Configures status log retention, auto-close behavior, download persistence, and log clearing.</summary>
[Bindable]
public sealed partial class StatusSettingsViewModel : ObservableObject, IDisposable
{
	private readonly StatusDialogViewModel statusLog;
	private readonly IDialogService dialogs;
	private readonly LoginSession? session;
	private readonly IPdmWorkflowService? workflow;
	private readonly OperationLockGate _lockGate;

	public StatusSettingsViewModel(
		StatusDialogViewModel statusLog,
		IDialogService dialogs,
		LoginSession? session = null,
		IPdmWorkflowService? workflow = null,
		IPdmOperationLock? operationLock = null )
	{
		this.statusLog = statusLog;
		this.dialogs = dialogs;
		this.session = session;
		this.workflow = workflow;
		_lockGate = new OperationLockGate( operationLock ?? workflow?.OperationLock, OnOperationLockChanged );
		HistoryLengthText = StatusDialogViewModel.HistoryLength.ToString();
		AutoClose = statusLog.AutoClose;
		Attach();
	}

	[ObservableProperty] public partial string HistoryLengthText { get; set; } = string.Empty;
	[ObservableProperty] public partial bool AutoClose { get; set; }
	[ObservableProperty] public partial bool PersistDownloadResume { get; set; } = HackDefaults.Instance.PersistDownloadResume;

	[ObservableProperty]
	[NotifyCanExecuteChangedFor( nameof( ClearSavedDownloadCommand ) )]
	public partial bool HasSavedDownload { get; private set; }

	[ObservableProperty] public partial string SavedDownloadStatusText { get; private set; } = string.Empty;

	public bool IsOperationLocked => _lockGate.IsLocked;
	private bool IsOperationActive => statusLog.IsInProcess || IsOperationLocked;

	public void Attach()
	{
		if( _lockGate.IsAttached )
			return;
		_lockGate.Attach();
		statusLog.PropertyChanged += OnStatusLogPropertyChanged;
		NotifyOperationCommands();
		RefreshSavedDownloadState();
	}

	public void Detach()
	{
		if( !_lockGate.IsAttached )
			return;
		_lockGate.Detach();
		statusLog.PropertyChanged -= OnStatusLogPropertyChanged;
	}

	public void Dispose() => Detach();

	private void OnOperationLockChanged()
	{
		OnPropertyChanged( nameof( IsOperationLocked ) );
		NotifyOperationCommands();
		if( !IsOperationActive )
			RefreshSavedDownloadState();
	}

	private void NotifyOperationCommands()
	{
		ClearSavedDownloadCommand.NotifyCanExecuteChanged();
		ClearLogsCommand.NotifyCanExecuteChanged();
		SubmitCommand.NotifyCanExecuteChanged();
	}

	private void OnStatusLogPropertyChanged( object? sender, System.ComponentModel.PropertyChangedEventArgs e )
	{
		if( e.PropertyName is not (null or "" or nameof( StatusDialogViewModel.IsInProcess ) or nameof( StatusDialogViewModel.HasResumableDownload )) )
			return;

		UiDispatcher.RunOrPost( () =>
		{
			if( !_lockGate.IsAttached )
				return;
			NotifyOperationCommands();
			if( !statusLog.IsInProcess )
				RefreshSavedDownloadState();
		} );
	}

	private bool CanSubmit() => !IsOperationActive;

	[RelayCommand( CanExecute = nameof( CanSubmit ) )]
	private async Task SubmitAsync()
	{
		if( !await EnsureOperationIdleAsync( "Save Status Settings", "Cannot change status settings while an operation is in progress." ) )
			return;
		if( !int.TryParse( HistoryLengthText, out int historyLength ) || historyLength < 10 || historyLength > 1_000_000 )
		{
			session?.LogError( ProfileStatusCategory.Settings, $"Invalid Status History Length '{HistoryLengthText}': must be between 10 and 1,000,000." );
			await dialogs.ShowMessageAsync( "History Length must be a whole number between 10 and 1,000,000." );
			return;
		}
		bool autoClose = AutoClose;
		bool persistDownloadResume = PersistDownloadResume;
		(bool acquired, IDisposable? lease) = await _lockGate.TryAcquireAsync( dialogs, "Save Status Settings" );
		if( !acquired )
			return;
		using( lease )
		{
			statusLog.AutoClose = autoClose;
			await Task.Run( () =>
			{
				statusLog.SetHistoryLength( historyLength );
				HackDefaults.Instance.PersistDownloadResume = persistDownloadResume;
				if( !persistDownloadResume )
					ClearStoredDownload();
			} );
		}
		if( !persistDownloadResume )
		{
			statusLog.RefreshResumableDownloadState();
			await RefreshSavedDownloadStateAsync();
		}
		session?.LogInfo( ProfileStatusCategory.Settings, $"Saved Status settings (history length: {historyLength}, auto-close: {(autoClose ? "on" : "off")}, persist download resume: {(persistDownloadResume ? "on" : "off")})." );
		await dialogs.ShowMessageAsync( "Status settings saved" );
	}

	private bool CanClearSavedDownload() => HasSavedDownload && !IsOperationActive;

	[RelayCommand( CanExecute = nameof( CanClearSavedDownload ) )]
	private async Task ClearSavedDownloadAsync()
	{
		if( !await EnsureOperationIdleAsync( "Clear Saved Download", "Could not clear saved download state while an operation is in progress.", "Cannot clear saved download state while an operation is in progress." ) )
			return;
		(bool acquired, IDisposable? lease) = await _lockGate.TryAcquireAsync( dialogs, "Clear Saved Download" );
		if( !acquired )
			return;
		using( lease )
			await Task.Run( ClearStoredDownload );
		statusLog.RefreshResumableDownloadState();
		await RefreshSavedDownloadStateAsync();
		session?.LogInfo( ProfileStatusCategory.Settings, "Cleared saved download resume state." );
		await dialogs.ShowMessageAsync( "Saved download state cleared" );
	}

	private async Task<bool> EnsureOperationIdleAsync( string actionName, string logMessage, string? dialogMessage = null )
	{
		if( !IsOperationActive )
			return true;
		string msg = _lockGate.Lock is { IsLocked: true } opLock
			? opLock.FormatBusyMessage( actionName )
			: ( dialogMessage ?? logMessage );
		session?.LogWarning( ProfileStatusCategory.Settings, _lockGate.Lock is { IsLocked: true } ? msg : logMessage );
		await dialogs.ShowMessageAsync( msg, "Operation In Progress", MessageBoxButtons.OK, MessageBoxIcon.Information );
		return false;
	}

	private void ClearStoredDownload()
	{
		if( workflow is not null )
			workflow.ClearResumableDownload();
		else
			OpDownloadResume.Default.Clear();
	}

	private void RefreshSavedDownloadState()
		=> _ = RefreshSavedDownloadStateAsync();

	private async Task RefreshSavedDownloadStateAsync()
	{
		try
		{
			DownloadResumeState? saved = await Task.Run( OpDownloadResume.Default.Load ).ConfigureAwait( false );
			bool hasSaved = saved is { HasRemainingWork: true };
			string summary = hasSaved
				? saved!.FormatSummary()
				: "No unfinished download checkpoint is currently saved.";
			UiDispatcher.RunOrPost( () =>
			{
				HasSavedDownload = hasSaved;
				SavedDownloadStatusText = summary;
			} );
		}
		catch( Exception ex )
		{
			HackLogger.Warn( "StatusSettings", $"Could not inspect saved download checkpoint: {ex.Message}", ex );
		}
	}

	private bool CanClearLogs() => !IsOperationActive;

	[RelayCommand( CanExecute = nameof( CanClearLogs ) )]
	private async Task ClearLogsAsync()
	{
		if( !await EnsureOperationIdleAsync( "Clear Status Logs", "Could not clear status logs while an operation is in progress.", "Cannot clear logs while an operation is in progress." ) )
			return;
		statusLog.ClearLogs();
		session?.LogInfo( ProfileStatusCategory.Settings, "Cleared Status Log history." );
		await dialogs.ShowMessageAsync( "Status logs cleared" );
	}
}
