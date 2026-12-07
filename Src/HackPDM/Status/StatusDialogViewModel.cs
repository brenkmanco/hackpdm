using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using HackPDM.Common;
using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;

using Microsoft.UI.Xaml.Data;

namespace HackPDM.Status;

/// <summary>Tracks operation log entries, transfer counters, and progress with coalesced UI-thread updates.</summary>
[Bindable]
public sealed partial class StatusDialogViewModel : ObservableObject, IDisposable
{
	private const string HistoryLengthSettingKey = "StatusHistoryLength";
	private const string AutoCloseSettingKey = "StatusAutoClose";
	private const int DefaultHistoryLength = 1000;
	private const int UiFlushIntervalMs = 75;
	private const int RateRefreshIntervalMs = 1000;

	private static readonly Lock SettingsSaveLock = new();
	private static int _cachedHistoryLength = -1;
	private static int _historySaveScheduled;

	private readonly LogDrainBuffer _logBuffer = new();
	private readonly TransferProgressModel _progress = new();
	private readonly Action _cancelOperation;
	private readonly Action _cancelSilentOperation;
	private readonly Action? _togglePauseOperation;
	private readonly Func<Task>? _resumeSavedDownload;
	private readonly Action? _clearSavedDownload;
	private readonly Func<DownloadResumeState?>? _getResumableDownload;
	private readonly IPdmOperationLock? _operationLock;
	private readonly IDialogService _dialogs;
	private readonly Action _runUiFlush;
	private readonly Action _syncProgressAction;
	private readonly Timer _uiFlushTimer;
	private readonly Timer _rateRefreshTimer;

	private long _lastUiFlushTick;
	private int _uiFlushScheduled;
	private int _logDirty;
	private int _progressDirty;
	private int _disposed;
	private int _autoCloseSaveTarget;
	private int _autoCloseSaveScheduled;
	private readonly bool _initialized;

	[ObservableProperty]
	public partial bool AutoClose { get; set; }

	[ObservableProperty]
	public partial string LatestProcessingMessage { get; private set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( ShowResumableDownloadBanner ) )]
	[NotifyCanExecuteChangedFor( nameof( ResumeSavedDownloadCommand ) )]
	[NotifyCanExecuteChangedFor( nameof( ClearSavedDownloadCommand ) )]
	public partial bool HasResumableDownload { get; private set; }

	[ObservableProperty]
	public partial string ResumableDownloadSummary { get; private set; } = string.Empty;

	private UiProgressState _ui = UiProgressState.Initial;

	public event Action? OperationCompleted;

	public static int HistoryLength
	{
		get
		{
			int cached = Volatile.Read( ref _cachedHistoryLength );
			if( cached >= 0 )
				return cached;
			int saved = HackDefaults.Instance.SettingsProvider?.Get( HistoryLengthSettingKey, DefaultHistoryLength ) ?? DefaultHistoryLength;
			int clamped = Math.Clamp( saved, 10, 1_000_000 );
			Volatile.Write( ref _cachedHistoryLength, clamped );
			return clamped;
		}
		private set
		{
			int clamped = Math.Clamp( value, 10, 1_000_000 );
			Volatile.Write( ref _cachedHistoryLength, clamped );
		}
	}

	public StatusDialogViewModel(
		IDialogService dialogs,
		Action cancelOperation,
		Action? cancelSilentOperation = null,
		Action? togglePauseOperation = null,
		Func<Task>? resumeSavedDownload = null,
		Action? clearSavedDownload = null,
		Func<DownloadResumeState?>? getResumableDownload = null,
		IPdmOperationLock? operationLock = null )
	{
		_dialogs = dialogs;
		_cancelOperation = cancelOperation;
		_cancelSilentOperation = cancelSilentOperation ?? cancelOperation;
		_togglePauseOperation = togglePauseOperation;
		_resumeSavedDownload = resumeSavedDownload;
		_clearSavedDownload = clearSavedDownload;
		_getResumableDownload = getResumableDownload;
		_operationLock = operationLock;
		if( _operationLock is not null )
			_operationLock.StateChanged += OnOperationLockStateChanged;
		bool savedAutoClose = HackDefaults.Instance.SettingsProvider?.Get( AutoCloseSettingKey, false ) ?? false;
		_autoCloseSaveTarget = savedAutoClose ? 1 : 0;
		AutoClose = savedAutoClose;
		LatestProcessingMessage = "Idle";
		_initialized = true;

		int capacity = HistoryLength;
		OStatus = new( capacity, newestFirst: true );
		OInfo = new( capacity, newestFirst: true );
		OError = new( capacity, newestFirst: true );
		OWarnings = new( capacity, newestFirst: true );
		OErrorsOnly = new( capacity, newestFirst: true );

		_runUiFlush = RunUiFlush;
		_syncProgressAction = SyncProgressFromGate;
		_uiFlushTimer = new Timer( static state => ( (StatusDialogViewModel)state! ).OnUiFlushTimer(), this, Timeout.Infinite, Timeout.Infinite );
		_rateRefreshTimer = new Timer( static state => ( (StatusDialogViewModel)state! ).RefreshRatesIfActive(), this, Timeout.Infinite, Timeout.Infinite );
	}

	public ObservableRingBuffer<BasicStatusMessage> OStatus { get; }
	public ObservableRingBuffer<BasicStatusMessage> OInfo { get; }
	public ObservableRingBuffer<BasicStatusMessage> OError { get; }
	public ObservableRingBuffer<BasicStatusMessage> OWarnings { get; }
	public ObservableRingBuffer<BasicStatusMessage> OErrorsOnly { get; }

	public bool IsInProcess => _progress.IsInProcess;
	public bool CanAutoClose => _progress.CanAutoClose( AutoClose );

	public bool CanSortLogColumns => !_ui.IsInProcess;
	public bool CanPause => _ui.CanPause;
	public OperationPauseState PauseState => _ui.PauseState;
	public bool IsPausing => _ui.IsInProcess && _ui.PauseState == OperationPauseState.Pausing;
	public bool IsPaused => _ui.IsInProcess && _ui.PauseState == OperationPauseState.Paused;
	public bool IsActivelyRunning => _ui.IsInProcess && _ui.PauseState != OperationPauseState.Paused;
	public bool ShowPauseButton => _ui.IsInProcess && _ui.CanPause;
	public bool CanTogglePause => _ui.IsInProcess && _ui.CanPause && _ui.PauseState != OperationPauseState.Pausing;
	public string PauseButtonText => _ui.PauseState switch
	{
		OperationPauseState.Pausing => "Pausing…",
		OperationPauseState.Paused => "Resume",
		_ => "Pause",
	};
	public bool IsOperationLocked => _operationLock?.IsLocked ?? false;
	public bool ShowResumableDownloadBanner => !_ui.IsInProcess && !IsOperationLocked && HasResumableDownload;
	public bool IsIndeterminate => _ui.IsIndeterminate;
	public int MaxCount => _ui.MaxCount;
	public int TotalProcessed => _ui.TotalProcessed;
	public int SkipCounter => _ui.SkipCounter;
	public long DownloadedBytes => _ui.DownloadedBytes;
	public long SessionDownloadedBytes => _ui.SessionDownloadedBytes;
	public long UploadedBytes => _ui.UploadedBytes;
	public long SessionUploadedBytes => _ui.SessionUploadedBytes;

	public int InfoCount => OInfo.Count;
	public int WarningCount => OWarnings.Count;
	public int ErrorCount => OErrorsOnly.Count;

	public string ProcessingSummaryText => _ui.ProcessingSummaryText;
	public string InfoSummaryText => InfoCount == 1 ? "1 info" : $"{InfoCount} info";
	public string WarningSummaryText => WarningCount == 1 ? "1 warning" : $"{WarningCount} warnings";
	public string ErrorSummaryText => ErrorCount == 1 ? "1 error" : $"{ErrorCount} errors";

	public string CompactProgressText => _ui.CompactProgressText;
	public string ProgressText => _ui.ProgressText;
	public string EtaText => _ui.EtaText;
	public bool HasEta => _ui.HasEta;
	public string SkippedText => _ui.SkippedText;
	public string DownloadedText => _ui.DownloadedText;
	public string SessionDownloadedText => _ui.SessionDownloadedText;
	public string UploadedText => _ui.UploadedText;
	public string SessionUploadedText => _ui.SessionUploadedText;

	partial void OnAutoCloseChanged( bool value )
	{
		if( !_initialized )
			return;
		Volatile.Write( ref _autoCloseSaveTarget, value ? 1 : 0 );
		QueueSaveAutoClose();
	}

	public void SetHistoryLength( int length )
	{
		int clamped = Math.Clamp( length, 10, 1_000_000 );
		HistoryLength = clamped;
		QueueSaveHistoryLength();

		UiDispatcher.RunOrPost( () =>
		{
			OStatus.Resize( clamped );
			OInfo.Resize( clamped );
			OError.Resize( clamped );
			OWarnings.Resize( clamped );
			OErrorsOnly.Resize( clamped );
			SyncProgressFromGate();
			NotifySummaryChanged();
		} );
	}

	internal void BeginOuterScope() => _progress.BeginOuterScope();

	internal void EndOuterScope( bool wasCancelled, bool hasErrors )
	{
		if( !_progress.EndOuterScope( wasCancelled, hasErrors ) )
			return;
		UiDispatcher.RunOrPost( () =>
		{
			if( Volatile.Read( ref _disposed ) != 0 )
				return;
			FlushAllPendingLogsCore();
			SyncProgressFromGate();
			if( !_progress.IsInProcess && _progress.OuterScopeDepth == 0 )
				OperationCompleted?.Invoke();
		} );
	}

	public void AddLog( BasicStatusMessage message )
	{
		if( Volatile.Read( ref _disposed ) != 0 )
			return;

		_progress.RecordLogOutcome( message.Status );
		_logBuffer.Enqueue( message, HistoryLength );
		Volatile.Write( ref _logDirty, 1 );
		ScheduleUiFlush();
	}

	private void OnUiFlushTimer()
	{
		if( Volatile.Read( ref _disposed ) != 0 )
			return;
		UiDispatcher.Post( _runUiFlush );
	}

	private void ScheduleUiFlush()
	{
		if( Volatile.Read( ref _disposed ) != 0 )
			return;
		if( Interlocked.CompareExchange( ref _uiFlushScheduled, 1, 0 ) != 0 )
			return;
		if( UiDispatcher.Current is InlineUiDispatcher )
		{
			UiDispatcher.Post( _runUiFlush );
			return;
		}
		long elapsed = Environment.TickCount64 - Volatile.Read( ref _lastUiFlushTick );
		if( elapsed >= UiFlushIntervalMs )
			UiDispatcher.Post( _runUiFlush );
		else
			TryChangeTimer( _uiFlushTimer, (int)( UiFlushIntervalMs - elapsed ), Timeout.Infinite );
	}

	private void RunUiFlush()
	{
		if( Volatile.Read( ref _disposed ) != 0 )
			return;
		try
		{
			FlushPendingLogsCore();
			if( Interlocked.Exchange( ref _progressDirty, 0 ) != 0 )
				SyncProgressFromGate();
			else
				SyncProcessingSummaryIfChanged();
		}
		finally
		{
			Volatile.Write( ref _lastUiFlushTick, Environment.TickCount64 );
			Volatile.Write( ref _uiFlushScheduled, 0 );
		}

		if( Volatile.Read( ref _disposed ) == 0
			&& ( Volatile.Read( ref _logDirty ) != 0 || Volatile.Read( ref _progressDirty ) != 0 || _logBuffer.HasPending )
			&& Interlocked.CompareExchange( ref _uiFlushScheduled, 1, 0 ) == 0 )
		{
			if( UiDispatcher.Current is InlineUiDispatcher )
				UiDispatcher.Post( _runUiFlush );
			else
				TryChangeTimer( _uiFlushTimer, UiFlushIntervalMs, Timeout.Infinite );
		}
	}

	private void FlushAllPendingLogsCore()
	{
		do
		{
			FlushPendingLogsCore();
		}
		while( _logBuffer.HasPending );
	}

	private void FlushPendingLogsCore()
	{
		Volatile.Write( ref _logDirty, 0 );
		if( !_logBuffer.Drain( LatestProcessingMessage, out LogDrainBatch batch ) )
			return;

		bool statusAdded = batch.Status.Count > 0;
		bool infoAdded = batch.Info.Count > 0;
		bool warningsAdded = batch.Warnings.Count > 0;
		bool errorsAdded = batch.ErrorsOnly.Count > 0;

		if( statusAdded )
			OStatus.AddRange( batch.Status );
		if( infoAdded )
			OInfo.AddRange( batch.Info );
		if( batch.Error.Count > 0 )
			OError.AddRange( batch.Error );
		if( warningsAdded )
			OWarnings.AddRange( batch.Warnings );
		if( errorsAdded )
			OErrorsOnly.AddRange( batch.ErrorsOnly );

		_logBuffer.ResetBatchScratch();

		if( infoAdded )
		{
			OnPropertyChanged( nameof( InfoCount ) );
			OnPropertyChanged( nameof( InfoSummaryText ) );
		}
		if( warningsAdded )
		{
			OnPropertyChanged( nameof( WarningCount ) );
			OnPropertyChanged( nameof( WarningSummaryText ) );
		}
		if( errorsAdded )
		{
			OnPropertyChanged( nameof( ErrorCount ) );
			OnPropertyChanged( nameof( ErrorSummaryText ) );
		}

		LatestProcessingMessage = batch.LatestProcessingMessage;
		if( statusAdded )
			SyncProcessingSummaryIfChanged();
	}

	[RelayCommand( CanExecute = nameof( CanCancel ) )]
	private void Cancel() => _cancelOperation();

	private bool CanCancel() => IsInProcess;

	[RelayCommand( CanExecute = nameof( CanTogglePause ) )]
	private void TogglePause() => _togglePauseOperation?.Invoke();

	private void OnOperationLockStateChanged()
	{
		if( Volatile.Read( ref _disposed ) != 0 )
			return;
		UiDispatcher.RunOrPost( () =>
		{
			if( Volatile.Read( ref _disposed ) != 0 )
				return;
			OnPropertyChanged( nameof( IsOperationLocked ) );
			OnPropertyChanged( nameof( ShowResumableDownloadBanner ) );
			ResumeSavedDownloadCommand.NotifyCanExecuteChanged();
			ClearSavedDownloadCommand.NotifyCanExecuteChanged();
		} );
	}

	private bool CanResumeSavedDownload() => !IsInProcess && !IsOperationLocked && HasResumableDownload && _resumeSavedDownload is not null;

	[RelayCommand( CanExecute = nameof( CanResumeSavedDownload ) )]
	private async Task ResumeSavedDownloadAsync()
	{
		if( _operationLock is { IsLocked: true } opLock && !opLock.IsHeldByCurrentFlow )
		{
			await _dialogs.ShowMessageAsync( opLock.FormatBusyMessage( "Resume Download" ), "Operation In Progress", MessageBoxButtons.OK, MessageBoxIcon.Information );
			return;
		}
		if( _resumeSavedDownload is { } resume )
		{
			try
			{
				await resume();
				// S3-15: AppComposition.ResumeSavedDownloadFromStatusAsync marks state stale after Workflow.ResumeDownloadAsync returns
				if( Volatile.Read( ref _disposed ) == 0 )
					UiDispatcher.RunOrPost( () => OperationCompleted?.Invoke() );
			}
			catch( PdmOperationInProgressException ex )
			{
				await _dialogs.ShowMessageAsync( ex.Message, "Operation In Progress", MessageBoxButtons.OK, MessageBoxIcon.Information );
			}
		}
	}

	private bool CanClearSavedDownload() => !IsInProcess && !IsOperationLocked && HasResumableDownload && _clearSavedDownload is not null;

	[RelayCommand( CanExecute = nameof( CanClearSavedDownload ) )]
	private void ClearSavedDownload()
	{
		using( IDisposable? lease = _operationLock?.TryAcquire( "Clear Saved Download" ) )
		{
			if( _operationLock is not null && lease is null )
				return;
			_clearSavedDownload?.Invoke();
		}
		RefreshResumableDownloadState();
	}

	public void RefreshResumableDownloadState()
	{
		if( Volatile.Read( ref _disposed ) != 0 || _getResumableDownload is null )
			return;
		_ = RefreshResumableDownloadStateAsync();
	}

	private async Task RefreshResumableDownloadStateAsync()
	{
		try
		{
			DownloadResumeState? state = await Task.Run( () => _getResumableDownload?.Invoke() ).ConfigureAwait( false );
			bool has = state is { HasRemainingWork: true };
			string summary = state is { HasRemainingWork: true } ? state.FormatSummary() : string.Empty;
			UiDispatcher.RunOrPost( () =>
			{
				if( Volatile.Read( ref _disposed ) != 0 )
					return;
				HasResumableDownload = has;
				ResumableDownloadSummary = summary;
			} );
		}
		catch( Exception ex )
		{
			HackLogger.Warn( "StatusDialog", $"Could not check resumable download state: {ex.Message}", ex );
		}
	}

	public void SetInProcess( bool inProcess ) => SetInProcessCore( inProcess, token: null );
	internal void SetInProcess( bool inProcess, long token ) => SetInProcessCore( inProcess, token );

	internal void SetPauseState( bool canPause, OperationPauseState state, long token )
	{
		bool allowTimer = Volatile.Read( ref _disposed ) == 0 && UiDispatcher.Current is not InlineUiDispatcher;
		var (changed, stopRate, startRate) = _progress.SetPauseState( canPause, state, token, allowTimer );
		if( stopRate )
			TryChangeTimer( _rateRefreshTimer, Timeout.Infinite, Timeout.Infinite );
		else if( startRate )
			TryChangeTimer( _rateRefreshTimer, RateRefreshIntervalMs, RateRefreshIntervalMs );

		if( changed )
			UiDispatcher.RunOrPost( _syncProgressAction );
	}

	internal void TryClearInProcess( long expectedToken )
	{
		var (changed, stopRate) = _progress.TryClearInProcess( expectedToken, cancelled: true );
		if( stopRate )
			TryChangeTimer( _rateRefreshTimer, Timeout.Infinite, Timeout.Infinite );
		if( changed )
			UiDispatcher.RunOrPost( _syncProgressAction );
	}

	internal void RecordCancelled( long? expectedToken )
		=> _progress.RecordCancelled( expectedToken );

	private void SetInProcessCore( bool inProcess, long? token )
	{
		var (changed, stopRate) = _progress.SetInProcess( inProcess, token );
		if( stopRate )
			TryChangeTimer( _rateRefreshTimer, Timeout.Infinite, Timeout.Infinite );
		if( changed )
			UiDispatcher.RunOrPost( _syncProgressAction );
	}

	public void ClearLogs()
	{
		var (cleared, stopTimer) = _progress.TryClearForLogClear();
		if( !cleared )
			return;
		if( stopTimer )
			TryChangeTimer( _rateRefreshTimer, Timeout.Infinite, Timeout.Infinite );

		CancelPendingUiFlush();

		UiDispatcher.RunOrPost( () =>
		{
			if( IsInProcess )
				return;
			CancelPendingUiFlush();
			OStatus.Clear();
			OInfo.Clear();
			OError.Clear();
			OWarnings.Clear();
			OErrorsOnly.Clear();
			LatestProcessingMessage = "Idle";
			SyncProgressFromGate();
			NotifySummaryChanged();
		} );
	}

	private void CancelPendingUiFlush()
	{
		TryChangeTimer( _uiFlushTimer, Timeout.Infinite, Timeout.Infinite );
		_logBuffer.Clear();
		Volatile.Write( ref _logDirty, 0 );
		Volatile.Write( ref _progressDirty, 0 );
		Volatile.Write( ref _uiFlushScheduled, 0 );
	}

	public async Task<bool> ConfirmCloseAsync()
	{
		if( !IsInProcess )
			return true;
		bool close = DialogResult.OK == await _dialogs.ShowMessageAsync(
			"There are items still processing.\nCancel the running operation and close this window?",
			"Cancel Operation?",
			MessageBoxButtons.OKCancel,
			MessageBoxIcon.Warning );
		if( close )
		{
			_cancelSilentOperation();
			SetInProcess( false );
		}
		return close;
	}

	public void ResetProgress( int total ) => ResetProgress( total, token: null );
	internal void ResetProgress( int total, long? token )
	{
		if( _progress.ResetProgress( total, token ) )
			TryChangeTimer( _rateRefreshTimer, Timeout.Infinite, Timeout.Infinite );
		QueueProgressRefresh();
	}

	public void RestoreProgress( int total, int processed, int skipped, long downloadedBytes )
		=> RestoreProgress( total, processed, skipped, downloadedBytes, token: null );

	internal void RestoreProgress( int total, int processed, int skipped, long downloadedBytes, long? token )
	{
		if( _progress.RestoreProgress( total, processed, skipped, downloadedBytes, token ) )
			TryChangeTimer( _rateRefreshTimer, Timeout.Infinite, Timeout.Infinite );
		QueueProgressRefresh();
	}

	public void BeginDownloadTransfer() => BeginDownloadTransfer( token: null );
	internal void BeginDownloadTransfer( long? token )
	{
		bool allowTimer = Volatile.Read( ref _disposed ) == 0 && UiDispatcher.Current is not InlineUiDispatcher;
		if( _progress.BeginDownloadTransfer( allowTimer, token ) )
			TryChangeTimer( _rateRefreshTimer, RateRefreshIntervalMs, RateRefreshIntervalMs );
		QueueProgressRefresh();
	}

	public void EndDownloadTransfer() => EndDownloadTransfer( token: null );
	internal void EndDownloadTransfer( long? token )
	{
		if( _progress.EndDownloadTransfer( token ) )
			TryChangeTimer( _rateRefreshTimer, Timeout.Infinite, Timeout.Infinite );
		QueueProgressRefresh();
	}

	public void BeginUploadTransfer() => BeginUploadTransfer( token: null );
	internal void BeginUploadTransfer( long? token )
	{
		bool allowTimer = Volatile.Read( ref _disposed ) == 0 && UiDispatcher.Current is not InlineUiDispatcher;
		if( _progress.BeginUploadTransfer( allowTimer, token ) )
			TryChangeTimer( _rateRefreshTimer, RateRefreshIntervalMs, RateRefreshIntervalMs );
		QueueProgressRefresh();
	}

	public void EndUploadTransfer() => EndUploadTransfer( token: null );
	internal void EndUploadTransfer( long? token )
	{
		if( _progress.EndUploadTransfer( token ) )
			TryChangeTimer( _rateRefreshTimer, Timeout.Infinite, Timeout.Infinite );
		QueueProgressRefresh();
	}

	public void AddDownloadedBytes( long bytes ) => AddDownloadedBytes( bytes, token: null );
	internal void AddDownloadedBytes( long bytes, long? token )
	{
		bool allowTimer = Volatile.Read( ref _disposed ) == 0 && UiDispatcher.Current is not InlineUiDispatcher;
		var (accepted, startTimer) = _progress.AddDownloadedBytes( bytes, allowTimer, token );
		if( !accepted )
			return;
		if( startTimer )
			TryChangeTimer( _rateRefreshTimer, RateRefreshIntervalMs, RateRefreshIntervalMs );
		QueueProgressRefresh();
	}

	public void AddUploadedBytes( long bytes ) => AddUploadedBytes( bytes, token: null );
	internal void AddUploadedBytes( long bytes, long? token )
	{
		bool allowTimer = Volatile.Read( ref _disposed ) == 0 && UiDispatcher.Current is not InlineUiDispatcher;
		var (accepted, startTimer) = _progress.AddUploadedBytes( bytes, allowTimer, token );
		if( !accepted )
			return;
		if( startTimer )
			TryChangeTimer( _rateRefreshTimer, RateRefreshIntervalMs, RateRefreshIntervalMs );
		QueueProgressRefresh();
	}

	public void Advance( int processed, int skipped ) => Advance( processed, skipped, token: null );
	internal void Advance( int processed, int skipped, long? token )
	{
		if( _progress.Advance( processed, skipped, token ) )
			QueueProgressRefresh();
	}

	public void SetProcessed( int processed ) => SetProcessed( processed, token: null );
	internal void SetProcessed( int processed, long? token )
	{
		if( _progress.SetProcessed( processed, token ) )
			QueueProgressRefresh();
	}

	public void CompleteProgress() => CompleteProgressCore( expectedToken: null, wasCancelled: false, hasErrors: false );
	internal void CompleteProgress( long expectedToken, bool wasCancelled = false, bool hasErrors = false )
		=> CompleteProgressCore( expectedToken, wasCancelled, hasErrors );

	private void CompleteProgressCore( long? expectedToken, bool wasCancelled, bool hasErrors )
	{
		var (applied, wasInProcess, completedToken, stopTimer) = _progress.CompleteProgress( expectedToken, wasCancelled, hasErrors );
		if( !applied )
			return;
		if( stopTimer )
			TryChangeTimer( _rateRefreshTimer, Timeout.Infinite, Timeout.Infinite );
		if( !_progress.IsInProcess )
		{
			TryChangeTimer( _uiFlushTimer, Timeout.Infinite, Timeout.Infinite );
			Volatile.Write( ref _uiFlushScheduled, 0 );
		}

		UiDispatcher.RunOrPost( () =>
		{
			if( Volatile.Read( ref _disposed ) != 0 )
				return;
			if( !_progress.IsInProcess )
				TryChangeTimer( _uiFlushTimer, Timeout.Infinite, Timeout.Infinite );
			Volatile.Write( ref _progressDirty, 0 );
			FlushAllPendingLogsCore();
			SyncProgressFromGate();

			if( wasInProcess && _progress.IsStillCompleted( completedToken ) && _progress.OuterScopeDepth == 0 )
				OperationCompleted?.Invoke();
		} );
	}

	private void RefreshRatesIfActive()
	{
		if( Volatile.Read( ref _disposed ) != 0 )
			return;
		if( _progress.IsAnyTransferActive() )
			QueueProgressRefresh();
		else
			TryChangeTimer( _rateRefreshTimer, Timeout.Infinite, Timeout.Infinite );
	}

	[RelayCommand]
	private async Task OpenLogsFolderAsync()
	{
		string dir = HackLogger.LogDirectory;
		try
		{
			await Task.Run( () =>
			{
				Directory.CreateDirectory( dir );
				ShellLauncher.OpenFolder( dir );
			} );
		}
		catch( Exception ex )
		{
			HackLogger.Warn( "StatusDialog", $"Could not open logs folder '{dir}'", ex );
		}
	}

	public string BuildDiagnosticSummary()
	{
		OdooDefaults defaults = OdooDefaults.Instance;
		return HackLogger.BuildDiagnosticSummary(
			clientVersion: ClientUpdate.CurrentText,
			odooUrl: defaults.OdooUrl,
			odooDb: defaults.OdooDb );
	}

	private void QueueProgressRefresh()
	{
		if( Volatile.Read( ref _disposed ) != 0 )
			return;
		Volatile.Write( ref _progressDirty, 1 );
		ScheduleUiFlush();
	}

	private void SyncProgressFromGate()
	{
		ProgressSnapshot snap = _progress.CaptureSnapshot();
		UiProgressState prev = _ui;
		UiProgressState next = TransferProgressModel.BuildUiState( in snap, OStatus.Count );
		_ui = next;
		PublishUiDiffs( in prev, in next );
	}

	private void SyncProcessingSummaryIfChanged()
	{
		string nextSummary = TransferProgressModel.FormatProcessingSummary(
			_ui.IsInProcess,
			_ui.PauseState,
			_ui.MaxCount,
			_ui.TotalProcessed,
			OStatus.Count,
			_progress.LastOutcome );
		if( string.Equals( nextSummary, _ui.ProcessingSummaryText, StringComparison.Ordinal ) )
			return;
		_ui = _ui with { ProcessingSummaryText = nextSummary };
		OnPropertyChanged( nameof( ProcessingSummaryText ) );
	}

	private void PublishUiDiffs( in UiProgressState prev, in UiProgressState next )
	{
		if( next.IsInProcess != prev.IsInProcess )
		{
			OnPropertyChanged( nameof( IsInProcess ) );
			OnPropertyChanged( nameof( CanSortLogColumns ) );
			OnPropertyChanged( nameof( ShowResumableDownloadBanner ) );
			CancelCommand.NotifyCanExecuteChanged();
			ResumeSavedDownloadCommand.NotifyCanExecuteChanged();
			ClearSavedDownloadCommand.NotifyCanExecuteChanged();
		}
		if( next.CanPause != prev.CanPause )
			OnPropertyChanged( nameof( CanPause ) );
		if( next.PauseState != prev.PauseState )
		{
			OnPropertyChanged( nameof( PauseState ) );
			OnPropertyChanged( nameof( IsPausing ) );
			OnPropertyChanged( nameof( IsPaused ) );
			OnPropertyChanged( nameof( PauseButtonText ) );
		}
		if( next.IsInProcess != prev.IsInProcess || next.CanPause != prev.CanPause || next.PauseState != prev.PauseState )
		{
			OnPropertyChanged( nameof( IsActivelyRunning ) );
			OnPropertyChanged( nameof( ShowPauseButton ) );
			OnPropertyChanged( nameof( CanTogglePause ) );
			OnPropertyChanged( nameof( IsPausing ) );
			OnPropertyChanged( nameof( IsPaused ) );
			TogglePauseCommand.NotifyCanExecuteChanged();
		}
		if( next.IsIndeterminate != prev.IsIndeterminate )
			OnPropertyChanged( nameof( IsIndeterminate ) );
		if( next.MaxCount != prev.MaxCount )
			OnPropertyChanged( nameof( MaxCount ) );
		if( next.TotalProcessed != prev.TotalProcessed )
			OnPropertyChanged( nameof( TotalProcessed ) );
		if( next.SkipCounter != prev.SkipCounter )
			OnPropertyChanged( nameof( SkipCounter ) );
		if( next.DownloadedBytes != prev.DownloadedBytes )
			OnPropertyChanged( nameof( DownloadedBytes ) );
		if( next.SessionDownloadedBytes != prev.SessionDownloadedBytes )
			OnPropertyChanged( nameof( SessionDownloadedBytes ) );
		if( next.UploadedBytes != prev.UploadedBytes )
			OnPropertyChanged( nameof( UploadedBytes ) );
		if( next.SessionUploadedBytes != prev.SessionUploadedBytes )
			OnPropertyChanged( nameof( SessionUploadedBytes ) );
		if( !string.Equals( next.EtaText, prev.EtaText, StringComparison.Ordinal ) )
			OnPropertyChanged( nameof( EtaText ) );
		if( next.HasEta != prev.HasEta )
			OnPropertyChanged( nameof( HasEta ) );
		if( !string.Equals( next.CompactProgressText, prev.CompactProgressText, StringComparison.Ordinal ) )
			OnPropertyChanged( nameof( CompactProgressText ) );
		if( !string.Equals( next.ProgressText, prev.ProgressText, StringComparison.Ordinal ) )
			OnPropertyChanged( nameof( ProgressText ) );
		if( !string.Equals( next.SkippedText, prev.SkippedText, StringComparison.Ordinal ) )
			OnPropertyChanged( nameof( SkippedText ) );
		if( !string.Equals( next.DownloadedText, prev.DownloadedText, StringComparison.Ordinal ) )
			OnPropertyChanged( nameof( DownloadedText ) );
		if( !string.Equals( next.SessionDownloadedText, prev.SessionDownloadedText, StringComparison.Ordinal ) )
			OnPropertyChanged( nameof( SessionDownloadedText ) );
		if( !string.Equals( next.UploadedText, prev.UploadedText, StringComparison.Ordinal ) )
			OnPropertyChanged( nameof( UploadedText ) );
		if( !string.Equals( next.SessionUploadedText, prev.SessionUploadedText, StringComparison.Ordinal ) )
			OnPropertyChanged( nameof( SessionUploadedText ) );
		if( !string.Equals( next.ProcessingSummaryText, prev.ProcessingSummaryText, StringComparison.Ordinal ) )
			OnPropertyChanged( nameof( ProcessingSummaryText ) );
	}

	private void NotifySummaryChanged()
	{
		OnPropertyChanged( nameof( InfoCount ) );
		OnPropertyChanged( nameof( WarningCount ) );
		OnPropertyChanged( nameof( ErrorCount ) );
		OnPropertyChanged( nameof( InfoSummaryText ) );
		OnPropertyChanged( nameof( WarningSummaryText ) );
		OnPropertyChanged( nameof( ErrorSummaryText ) );
	}

	private static void QueueSaveHistoryLength()
	{
		if( Interlocked.CompareExchange( ref _historySaveScheduled, 1, 0 ) != 0 )
			return;
		_ = Task.Run( () =>
		{
			try
			{
				lock( SettingsSaveLock )
				{
					Volatile.Write( ref _historySaveScheduled, 0 );
					int value = Volatile.Read( ref _cachedHistoryLength );
					if( value >= 10 )
						HackDefaults.Instance.SettingsProvider?.Set( HistoryLengthSettingKey, value );
				}
			}
			catch( Exception ex )
			{
				Volatile.Write( ref _historySaveScheduled, 0 );
				HackLogger.Warn( "StatusDialog", $"Could not persist {HistoryLengthSettingKey}: {ex.Message}", ex );
			}
		} );
	}

	private void QueueSaveAutoClose()
	{
		if( Interlocked.CompareExchange( ref _autoCloseSaveScheduled, 1, 0 ) != 0 )
			return;
		_ = Task.Run( () =>
		{
			try
			{
				lock( SettingsSaveLock )
				{
					Volatile.Write( ref _autoCloseSaveScheduled, 0 );
					bool value = Volatile.Read( ref _autoCloseSaveTarget ) != 0;
					HackDefaults.Instance.SettingsProvider?.Set( AutoCloseSettingKey, value );
				}
			}
			catch( Exception ex )
			{
				Volatile.Write( ref _autoCloseSaveScheduled, 0 );
				HackLogger.Warn( "StatusDialog", $"Could not persist {AutoCloseSettingKey}: {ex.Message}", ex );
			}
		} );
	}

	private void TryChangeTimer( Timer timer, int dueTimeMs, int periodMs )
	{
		if( Volatile.Read( ref _disposed ) != 0 )
			return;
		try { timer.Change( dueTimeMs, periodMs ); }
		catch( ObjectDisposedException ) { }
	}

	public void Dispose()
	{
		if( Interlocked.Exchange( ref _disposed, 1 ) != 0 )
			return;
		if( _operationLock is not null )
			_operationLock.StateChanged -= OnOperationLockStateChanged;
		_uiFlushTimer.Dispose();
		_rateRefreshTimer.Dispose();
	}
}
