using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Ops;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.Dialogs;
using HackPDM.Infrastructure;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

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
			ForEachLogBuffer( b => b.Resize( clamped ) );
			SyncProgressFromGate();
			NotifySummaryChanged();
		} );
	}

	private void ForEachLogBuffer( Action<ObservableRingBuffer<BasicStatusMessage>> action )
	{
		action( OStatus );
		action( OInfo );
		action( OError );
		action( OWarnings );
		action( OErrorsOnly );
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

	private static readonly string[] SummaryPropertyNames =
	[
		nameof( InfoCount ), nameof( WarningCount ), nameof( ErrorCount ),
		nameof( InfoSummaryText ), nameof( WarningSummaryText ), nameof( ErrorSummaryText ),
	];

	internal void SetPauseState( bool canPause, OperationPauseState state, long token )
	{
		(bool changed, bool stopRate, bool startRate) = _progress.SetPauseState( canPause, state, token, CanAllowRateTimer );
		StopRateTimerIf( stopRate );
		StartRateTimerIf( startRate );
		if( changed )
			UiDispatcher.RunOrPost( _syncProgressAction );
	}

	internal void TryClearInProcess( long expectedToken )
	{
		(bool changed, bool stopRate) = _progress.TryClearInProcess( expectedToken, cancelled: true );
		StopRateTimerIf( stopRate );
		if( changed )
			UiDispatcher.RunOrPost( _syncProgressAction );
	}

	internal void RecordCancelled( long? expectedToken )
		=> _progress.RecordCancelled( expectedToken );

	public void SetInProcess( bool inProcess, long? token = null )
	{
		(bool changed, bool stopRate) = _progress.SetInProcess( inProcess, token );
		StopRateTimerIf( stopRate );
		if( changed )
			UiDispatcher.RunOrPost( _syncProgressAction );
	}

	public void ClearLogs()
	{
		(bool cleared, bool stopTimer) = _progress.TryClearForLogClear();
		if( !cleared )
			return;
		StopRateTimerIf( stopTimer );

		CancelPendingUiFlush();

		UiDispatcher.RunOrPost( () =>
		{
			if( IsInProcess )
				return;
			CancelPendingUiFlush();
			ForEachLogBuffer( static b => b.Clear() );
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

	private bool CanAllowRateTimer => Volatile.Read( ref _disposed ) == 0 && UiDispatcher.Current is not InlineUiDispatcher;

	private void StopRateTimerIf( bool stop )
	{
		if( stop )
			TryChangeTimer( _rateRefreshTimer, Timeout.Infinite, Timeout.Infinite );
	}

	private void StartRateTimerIf( bool start )
	{
		if( start )
			TryChangeTimer( _rateRefreshTimer, RateRefreshIntervalMs, RateRefreshIntervalMs );
	}

	public void ResetProgress( int total, long? token = null )
		=> StopAndQueue( _progress.ResetProgress( total, token ) );

	public void RestoreProgress( int total, int processed, int skipped, long downloadedBytes, long? token = null )
		=> StopAndQueue( _progress.RestoreProgress( total, processed, skipped, downloadedBytes, token ) );

	public void BeginDownloadTransfer( long? token = null )
		=> StartAndQueue( _progress.BeginDownloadTransfer( CanAllowRateTimer, token ) );

	public void EndDownloadTransfer( long? token = null )
		=> StopAndQueue( _progress.EndDownloadTransfer( token ) );

	public void BeginUploadTransfer( long? token = null )
		=> StartAndQueue( _progress.BeginUploadTransfer( CanAllowRateTimer, token ) );

	public void EndUploadTransfer( long? token = null )
		=> StopAndQueue( _progress.EndUploadTransfer( token ) );

	public void AddDownloadedBytes( long bytes, long? token = null )
		=> ApplyTransferBytes( _progress.AddDownloadedBytes( bytes, CanAllowRateTimer, token ) );

	public void AddUploadedBytes( long bytes, long? token = null )
		=> ApplyTransferBytes( _progress.AddUploadedBytes( bytes, CanAllowRateTimer, token ) );

	public void Advance( int processed, int skipped, long? token = null )
	{
		if( _progress.Advance( processed, skipped, token ) )
			QueueProgressRefresh();
	}

	public void SetProcessed( int processed, long? token = null )
	{
		if( _progress.SetProcessed( processed, token ) )
			QueueProgressRefresh();
	}

	public void CompleteProgress( long? expectedToken = null, bool wasCancelled = false, bool hasErrors = false )
	{
		(bool applied, bool wasInProcess, long completedToken, bool stopTimer) = _progress.CompleteProgress( expectedToken, wasCancelled, hasErrors );
		if( !applied )
			return;
		StopRateTimerIf( stopTimer );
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

	private void StopAndQueue( bool stop )
	{
		StopRateTimerIf( stop );
		QueueProgressRefresh();
	}

	private void StartAndQueue( bool start )
	{
		StartRateTimerIf( start );
		QueueProgressRefresh();
	}

	private void ApplyTransferBytes( (bool Accepted, bool StartTimer) result )
	{
		if( !result.Accepted )
			return;
		StartAndQueue( result.StartTimer );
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

		ReadOnlySpan<(bool Changed, string Name)> diffs =
		[
			( next.IsIndeterminate != prev.IsIndeterminate, nameof( IsIndeterminate ) ),
			( next.MaxCount != prev.MaxCount, nameof( MaxCount ) ),
			( next.TotalProcessed != prev.TotalProcessed, nameof( TotalProcessed ) ),
			( next.SkipCounter != prev.SkipCounter, nameof( SkipCounter ) ),
			( next.DownloadedBytes != prev.DownloadedBytes, nameof( DownloadedBytes ) ),
			( next.SessionDownloadedBytes != prev.SessionDownloadedBytes, nameof( SessionDownloadedBytes ) ),
			( next.UploadedBytes != prev.UploadedBytes, nameof( UploadedBytes ) ),
			( next.SessionUploadedBytes != prev.SessionUploadedBytes, nameof( SessionUploadedBytes ) ),
			( !string.Equals( next.EtaText, prev.EtaText, StringComparison.Ordinal ), nameof( EtaText ) ),
			( next.HasEta != prev.HasEta, nameof( HasEta ) ),
			( !string.Equals( next.CompactProgressText, prev.CompactProgressText, StringComparison.Ordinal ), nameof( CompactProgressText ) ),
			( !string.Equals( next.ProgressText, prev.ProgressText, StringComparison.Ordinal ), nameof( ProgressText ) ),
			( !string.Equals( next.SkippedText, prev.SkippedText, StringComparison.Ordinal ), nameof( SkippedText ) ),
			( !string.Equals( next.DownloadedText, prev.DownloadedText, StringComparison.Ordinal ), nameof( DownloadedText ) ),
			( !string.Equals( next.SessionDownloadedText, prev.SessionDownloadedText, StringComparison.Ordinal ), nameof( SessionDownloadedText ) ),
			( !string.Equals( next.UploadedText, prev.UploadedText, StringComparison.Ordinal ), nameof( UploadedText ) ),
			( !string.Equals( next.SessionUploadedText, prev.SessionUploadedText, StringComparison.Ordinal ), nameof( SessionUploadedText ) ),
			( !string.Equals( next.ProcessingSummaryText, prev.ProcessingSummaryText, StringComparison.Ordinal ), nameof( ProcessingSummaryText ) ),
		];
		foreach( (bool changed, string name) in diffs )
		{
			if( changed )
				OnPropertyChanged( name );
		}
	}

	private void NotifySummaryChanged()
	{
		foreach( string name in SummaryPropertyNames )
			OnPropertyChanged( name );
	}

	private void QueueSaveHistoryLength()
		=> QueueSaveSetting( ref _historySaveScheduled, HistoryLengthSettingKey,
			static () => Volatile.Write( ref _historySaveScheduled, 0 ),
			static settings =>
			{
				int value = Volatile.Read( ref _cachedHistoryLength );
				if( value >= 10 )
					settings.Set( HistoryLengthSettingKey, value );
			} );

	private void QueueSaveAutoClose()
		=> QueueSaveSetting( ref _autoCloseSaveScheduled, AutoCloseSettingKey,
			() => Volatile.Write( ref _autoCloseSaveScheduled, 0 ),
			settings => settings.Set( AutoCloseSettingKey, Volatile.Read( ref _autoCloseSaveTarget ) != 0 ) );

	private static void QueueSaveSetting( ref int scheduledFlag, string key, Action clearScheduled, Action<ISettingsProvider> persist )
	{
		if( Interlocked.CompareExchange( ref scheduledFlag, 1, 0 ) != 0 )
			return;
		_ = Task.Run( () =>
		{
			try
			{
				lock( SettingsSaveLock )
				{
					clearScheduled();
					if( HackDefaults.Instance.SettingsProvider is { } settings )
						persist( settings );
				}
			}
			catch( Exception ex )
			{
				clearScheduled();
				HackLogger.Warn( "StatusDialog", $"Could not persist {key}: {ex.Message}", ex );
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
