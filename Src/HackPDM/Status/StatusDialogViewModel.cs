using System;
using System.Collections.Generic;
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
public sealed partial class StatusDialogViewModel : OperationLockedViewModelBase
{
	private const string HistoryLengthSettingKey = "StatusHistoryLength";
	private const string AutoCloseSettingKey = "StatusAutoClose";
	private const int DefaultHistoryLength = 1000;
	private const int MinHistoryLength = 10;
	private const int MaxHistoryLength = 1_000_000;
	private const int UiFlushIntervalMs = 75;
	private const int RateRefreshIntervalMs = 1000;

	private static readonly Lock SettingsSaveLock = new();
	private static readonly DebouncedSetting<int> HistorySetting = new( HistoryLengthSettingKey );
	private static readonly string[] SummaryPropertyNames =
	[
		nameof( InfoCount ), nameof( WarningCount ), nameof( ErrorCount ),
		nameof( InfoSummaryText ), nameof( WarningSummaryText ), nameof( ErrorSummaryText ),
	];
	private static int _cachedHistoryLength = -1;

	private readonly LogDrainBuffer _logBuffer = new();
	private readonly TransferProgressModel _progress = new();
	private readonly Action _cancelOperation;
	private readonly Action _cancelSilentOperation;
	private readonly Action? _togglePauseOperation;
	private readonly Func<Task>? _resumeSavedDownload;
	private readonly Action? _clearSavedDownload;
	private readonly Func<DownloadResumeState?>? _getResumableDownload;
	private readonly IDialogService _dialogs;
	private readonly UiFlushScheduler _uiFlush;
	private readonly Timer _rateRefreshTimer;
	private readonly ObservableRingBuffer<BasicStatusMessage>[] _allLogBuffers;
	private readonly DebouncedSetting<bool> _autoCloseSetting = new( AutoCloseSettingKey );
	private readonly bool _initialized;

	private int _logDirty;
	private int _progressDirty;
	private int _disposed;
	private long _resumableDownloadGeneration;
	private UiProgressState _ui = UiProgressState.Initial;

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

	public event Action? OperationCompleted;

	public static int HistoryLength
	{
		get
		{
			int cached = Volatile.Read( ref _cachedHistoryLength );
			if( cached >= 0 )
				return cached;
			int saved = HackDefaults.Instance.SettingsProvider?.Get( HistoryLengthSettingKey, DefaultHistoryLength )
				?? DefaultHistoryLength;
			int clamped = Math.Clamp( saved, MinHistoryLength, MaxHistoryLength );
			Volatile.Write( ref _cachedHistoryLength, clamped );
			return clamped;
		}
		private set => Volatile.Write( ref _cachedHistoryLength, Math.Clamp( value, MinHistoryLength, MaxHistoryLength ) );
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
		: base( operationLock, attachImmediately: true )
	{
		_dialogs = dialogs;
		_cancelOperation = cancelOperation;
		_cancelSilentOperation = cancelSilentOperation ?? cancelOperation;
		_togglePauseOperation = togglePauseOperation;
		_resumeSavedDownload = resumeSavedDownload;
		_clearSavedDownload = clearSavedDownload;
		_getResumableDownload = getResumableDownload;

		AutoClose = HackDefaults.Instance.SettingsProvider?.Get( AutoCloseSettingKey, false ) ?? false;
		LatestProcessingMessage = "Idle";
		_initialized = true;

		int cap = HistoryLength;
		OStatus = new( cap, newestFirst: true );
		OInfo = new( cap, newestFirst: true );
		OError = new( cap, newestFirst: true );
		OWarnings = new( cap, newestFirst: true );
		OErrorsOnly = new( cap, newestFirst: true );
		_allLogBuffers = [ OStatus, OInfo, OError, OWarnings, OErrorsOnly ];

		_uiFlush = new UiFlushScheduler( UiFlushIntervalMs, RunUiFlush, HasPendingUiWork );
		_rateRefreshTimer = new Timer(
			static s => ( (StatusDialogViewModel)s! ).RefreshRatesIfActive(),
			this, Timeout.Infinite, Timeout.Infinite );
	}

	public ObservableRingBuffer<BasicStatusMessage> OStatus { get; }
	public ObservableRingBuffer<BasicStatusMessage> OInfo { get; }
	public ObservableRingBuffer<BasicStatusMessage> OError { get; }
	public ObservableRingBuffer<BasicStatusMessage> OWarnings { get; }
	public ObservableRingBuffer<BasicStatusMessage> OErrorsOnly { get; }

	public bool IsInProcess => _progress.IsInProcess;
	public bool CanAutoClose => _progress.CanAutoClose( AutoClose );
	public bool CanSortLogColumns => !_ui.IsInProcess;
	public bool CanPause => _ui.Snapshot.CanPause;
	public OperationPauseState PauseState => _ui.Snapshot.PauseState;
	public bool IsPausing => _ui.IsInProcess && PauseState == OperationPauseState.Pausing;
	public bool IsPaused => _ui.IsInProcess && PauseState == OperationPauseState.Paused;
	public bool IsActivelyRunning => _ui.IsInProcess && PauseState != OperationPauseState.Paused;
	public bool ShowPauseButton => _ui.IsInProcess && CanPause;
	public bool CanTogglePause => _ui.IsInProcess && CanPause && PauseState != OperationPauseState.Pausing;
	public string PauseButtonText => PauseState switch
	{
		OperationPauseState.Pausing => "Pausing…",
		OperationPauseState.Paused => "Resume",
		_ => "Pause",
	};
	public override bool IsOperationLocked => LockGate.Lock?.IsLocked ?? false;
	public bool ShowResumableDownloadBanner => !_ui.IsInProcess && !IsOperationLocked && HasResumableDownload;
	public bool IsIndeterminate => _ui.IsIndeterminate;
	public int MaxCount => _ui.Snapshot.MaxCount;
	public int TotalProcessed => _ui.Snapshot.TotalProcessed;
	public int SkipCounter => _ui.Snapshot.SkipCounter;
	public long DownloadedBytes => _ui.Snapshot.Download.OpBytes;
	public long SessionDownloadedBytes => _ui.Snapshot.Download.SessionBytes;
	public long UploadedBytes => _ui.Snapshot.Upload.OpBytes;
	public long SessionUploadedBytes => _ui.Snapshot.Upload.SessionBytes;

	public int InfoCount => OInfo.Count;
	public int WarningCount => OWarnings.Count;
	public int ErrorCount => OErrorsOnly.Count;

	public string ProcessingSummaryText => _ui.ProcessingSummaryText;
	public string InfoSummaryText => InfoCount == 1 ? "1 info" : $"{InfoCount} info";
	public string WarningSummaryText => WarningCount == 1 ? "1 warning" : $"{WarningCount} warnings";
	public string ErrorSummaryText => ErrorCount == 1 ? "1 error" : $"{ErrorCount} errors";

	public string CompactProgressText => _ui.CompactProgressText;
	public string ProgressText
	{
		get
		{
			float pct = MaxCount > 0 ? Math.Clamp( TotalProcessed / (float)MaxCount * 100f, 0f, 100f ) : 0f;
			return $"({pct:f2}%)\n{TotalProcessed} / {MaxCount}";
		}
	}
	public string EtaText => _ui.EtaText;
	public bool HasEta => _ui.EtaText.Length > 0;
	public string SkippedText => $"({SkipCounter}) Skipped";
	public string DownloadedText => _ui.DownloadedText;
	public string SessionDownloadedText => $"Session Downloaded: {ByteSize.Format( SessionDownloadedBytes )}";
	public string UploadedText => _ui.UploadedText;
	public string SessionUploadedText => $"Session Uploaded: {ByteSize.Format( SessionUploadedBytes )}";

	private bool IsDisposed => Volatile.Read( ref _disposed ) != 0;
	private bool CanAllowRateTimer => !IsDisposed && UiDispatcher.Current is not InlineUiDispatcher;
	private bool CanActOnSavedDownload => !IsInProcess && !IsOperationLocked && HasResumableDownload;
	private bool CanResumeSavedDownload() => CanActOnSavedDownload && _resumeSavedDownload is not null;
	private bool CanClearSavedDownload() => CanActOnSavedDownload && _clearSavedDownload is not null;

	partial void OnAutoCloseChanged( bool value )
	{
		if( _initialized )
			_autoCloseSetting.Queue( value );
	}

	public void SetHistoryLength( int length )
	{
		int clamped = Math.Clamp( length, MinHistoryLength, MaxHistoryLength );
		HistoryLength = clamped;
		HistorySetting.Queue( clamped );

		UiDispatcher.RunOrPost( () =>
		{
			foreach( var buffer in _allLogBuffers )
				buffer.Resize( clamped );
			SyncProgressFromGate();
			Notify( SummaryPropertyNames );
		} );
	}

	internal void BeginOuterScope() => _progress.BeginOuterScope();

	internal void EndOuterScope( bool wasCancelled, bool hasErrors )
	{
		if( !_progress.EndOuterScope( wasCancelled, hasErrors ) )
			return;
		UiDispatcher.RunOrPost( () =>
		{
			if( IsDisposed )
				return;
			FlushAllPendingLogsCore();
			SyncProgressFromGate();
			if( !_progress.IsInProcess && _progress.OuterScopeDepth == 0 )
				OperationCompleted?.Invoke();
		} );
	}

	public void AddLog( BasicStatusMessage message )
	{
		if( IsDisposed )
			return;
		_progress.RecordLogOutcome( message.Status );
		_logBuffer.Enqueue( message, HistoryLength );
		Volatile.Write( ref _logDirty, 1 );
		_uiFlush.Schedule();
	}

	[RelayCommand( CanExecute = nameof( IsInProcess ) )]
	private void Cancel() => _cancelOperation();

	[RelayCommand( CanExecute = nameof( CanTogglePause ) )]
	private void TogglePause() => _togglePauseOperation?.Invoke();

	[RelayCommand( CanExecute = nameof( CanResumeSavedDownload ) )]
	private async Task ResumeSavedDownloadAsync()
	{
		if( !await this.LockGate.EnsureNotLockedAsync( this._dialogs, "Resume Download" )
			|| this._resumeSavedDownload is not { } resume ) {
			return;
		}
		try {
			await resume();
			if( !this.IsDisposed )
				UiDispatcher.RunOrPost( () => this.OperationCompleted?.Invoke() );
		} catch( PdmOperationInProgressException ex ) {
			await ShowDialogSafeAsync(
				this._dialogs,
				"StatusDialog",
				ex.Message,
				"Operation In Progress",
				MessageBoxIcon.Information );
		} catch( OperationCanceledException ) {
			HackLogger.Info( "StatusDialog", "Resume saved download cancelled." );
		} catch( ObjectDisposedException ) when( this.IsDisposed ) {
		} catch( Exception ex ) {
			HackLogger.Error( "StatusDialog", $"Resume saved download failed: {ex.Message}", ex );
			if( !this.IsDisposed ) {
				await ShowErrorSafeAsync(
					this._dialogs,
					"StatusDialog",
					"Resume Download Failed",
					$"Failed to resume download: {ex.Message}" );
			}
		}
	}

	[RelayCommand( CanExecute = nameof( CanClearSavedDownload ) )]
	private void ClearSavedDownload()
	{
		using( IDisposable? lease = this.LockGate.Lock?.TryAcquire( "Clear Saved Download" ) ) {
			if( this.LockGate.Lock is not null && lease is null )
				return;
			Interlocked.Increment( ref this._resumableDownloadGeneration );
			this._clearSavedDownload?.Invoke();
			Interlocked.Increment( ref this._resumableDownloadGeneration );
			this.HasResumableDownload = false;
			this.ResumableDownloadSummary = string.Empty;
		}
		this.RefreshResumableDownloadState();
	}

	public void RefreshResumableDownloadState()
	{
		if( !IsDisposed && _getResumableDownload is not null )
			_ = RefreshResumableDownloadStateAsync();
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

	internal void SetPauseState( bool canPause, OperationPauseState state, long token )
	{
		var (changed, stopRate, startRate) = _progress.SetPauseState( canPause, state, token, CanAllowRateTimer );
		ApplyProgress( changed, startRate, stopRate, immediate: true );
	}

	internal void TryClearInProcess( long expectedToken )
	{
		var (changed, stopRate) = _progress.TryClearInProcess( expectedToken, cancelled: true );
		ApplyProgress( changed, stopRate: stopRate, immediate: true );
	}

	internal void RecordCancelled( long? expectedToken ) => _progress.RecordCancelled( expectedToken );

	public void SetInProcess( bool inProcess, long? token = null )
	{
		var (changed, stopRate) = _progress.SetInProcess( inProcess, token );
		ApplyProgress( changed, stopRate: stopRate, immediate: true );
	}

	public void ClearLogs()
	{
		var (cleared, stopTimer) = _progress.TryClearForLogClear();
		if( !cleared )
			return;
		UpdateRateTimer( false, stopTimer );
		CancelPendingUiFlush();

		UiDispatcher.RunOrPost( () =>
		{
			if( IsInProcess )
				return;
			CancelPendingUiFlush();
			foreach( var buffer in _allLogBuffers )
				buffer.Clear();
			LatestProcessingMessage = "Idle";
			SyncProgressFromGate();
			Notify( SummaryPropertyNames );
		} );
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

	public void ResetProgress( int total, long? token = null )
		=> ApplyProgress( true, stopRate: _progress.ResetProgress( total, token ) );

	public void RestoreProgress( int total, int processed, int skipped, long downloadedBytes, long? token = null )
		=> ApplyProgress( true, stopRate: _progress.RestoreProgress( total, processed, skipped, downloadedBytes, token ) );

	public void BeginDownloadTransfer( long? token = null )
		=> ApplyProgress( true, startRate: _progress.SetTransferActive( false, true, CanAllowRateTimer, token ) );

	public void EndDownloadTransfer( long? token = null )
		=> ApplyProgress( true, stopRate: _progress.SetTransferActive( false, false, false, token ) );

	public void BeginUploadTransfer( long? token = null )
		=> ApplyProgress( true, startRate: _progress.SetTransferActive( true, true, CanAllowRateTimer, token ) );

	public void EndUploadTransfer( long? token = null )
		=> ApplyProgress( true, stopRate: _progress.SetTransferActive( true, false, false, token ) );

	public void AddDownloadedBytes( long bytes, long? token = null ) => AddTransferBytes( false, bytes, token );
	public void AddUploadedBytes( long bytes, long? token = null ) => AddTransferBytes( true, bytes, token );
	public void Advance( int processed, int skipped, long? token = null )
		=> ApplyProgress( _progress.Advance( processed, skipped, token ) );
	public void SetProcessed( int processed, long? token = null )
		=> ApplyProgress( _progress.SetProcessed( processed, token ) );

	public void CompleteProgress( long? expectedToken = null, bool wasCancelled = false, bool hasErrors = false )
	{
		var (applied, wasInProcess, completedToken, stopTimer) =
			_progress.CompleteProgress( expectedToken, wasCancelled, hasErrors );
		if( !applied )
			return;
		UpdateRateTimer( false, stopTimer );
		if( !_progress.IsInProcess )
			_uiFlush.Cancel();

		UiDispatcher.RunOrPost( () =>
		{
			if( IsDisposed )
				return;
			if( !_progress.IsInProcess )
				_uiFlush.StopTimer();
			Volatile.Write( ref _progressDirty, 0 );
			FlushAllPendingLogsCore();
			SyncProgressFromGate();

			if( wasInProcess && _progress.IsStillCompleted( completedToken ) && _progress.OuterScopeDepth == 0 )
				OperationCompleted?.Invoke();
		} );
	}

	public string BuildDiagnosticSummary()
	{
		OdooDefaults defaults = OdooDefaults.Instance;
		return HackLogger.BuildDiagnosticSummary(
			clientVersion: ClientUpdate.CurrentText,
			odooUrl: defaults.OdooUrl,
			odooDb: defaults.OdooDb );
	}

	public override void Dispose()
	{
		if( Interlocked.Exchange( ref _disposed, 1 ) != 0 )
			return;
		base.Dispose();
		_uiFlush.Dispose();
		_rateRefreshTimer.Dispose();
	}

	private void AddTransferBytes( bool isUpload, long bytes, long? token )
	{
		var (accepted, startRate) = _progress.AddTransferBytes( isUpload, bytes, CanAllowRateTimer, token );
		ApplyProgress( accepted, startRate: startRate );
	}

	protected override void OnOperationLockChanged()
	{
		if( IsDisposed )
			return;
		OnPropertyChanged( nameof( ShowResumableDownloadBanner ) );
		ResumeSavedDownloadCommand.NotifyCanExecuteChanged();
		ClearSavedDownloadCommand.NotifyCanExecuteChanged();
	}

	private async Task RefreshResumableDownloadStateAsync()
	{
		long generation = Interlocked.Increment( ref this._resumableDownloadGeneration );
		try {
			DownloadResumeState? state = await Task.Run( () => this._getResumableDownload?.Invoke() ).ConfigureAwait( false );
			if( this.IsDisposed || generation != Interlocked.Read( ref this._resumableDownloadGeneration ) )
				return;
			bool has = state is { HasRemainingWork: true };
			string summary = has ? state!.FormatSummary() : string.Empty;
			UiDispatcher.RunOrPost( () =>
			{
				if( this.IsDisposed || generation != Interlocked.Read( ref this._resumableDownloadGeneration ) )
					return;
				this.HasResumableDownload = has;
				this.ResumableDownloadSummary = summary;
			} );
		} catch( Exception ex ) {
			HackLogger.Warn( "StatusDialog", $"Could not check resumable download state: {ex.Message}", ex );
		}
	}

	private bool HasPendingUiWork()
		=> Volatile.Read( ref _logDirty ) != 0 || Volatile.Read( ref _progressDirty ) != 0 || _logBuffer.HasPending;

	private void RunUiFlush()
	{
		FlushPendingLogsCore();
		if( Interlocked.Exchange( ref _progressDirty, 0 ) != 0 )
			SyncProgressFromGate();
		else
			SyncProcessingSummaryIfChanged();
	}

	private void FlushAllPendingLogsCore()
	{
		do { FlushPendingLogsCore( drainAllPriority: true ); }
		while( _logBuffer.HasPending );
	}

	private void FlushPendingLogsCore( bool drainAllPriority = false )
	{
		Volatile.Write( ref _logDirty, 0 );
		if( !_logBuffer.Drain( LatestProcessingMessage, out LogDrainBatch batch, drainAllPriority: drainAllPriority ) )
			return;

		bool statusAdded = batch.Status.Count > 0;
		if( statusAdded )
			OStatus.AddRange( batch.Status );
		if( batch.Info.Count > 0 )
		{
			OInfo.AddRange( batch.Info );
			Notify( nameof( InfoCount ), nameof( InfoSummaryText ) );
		}
		if( batch.Error.Count > 0 )
			OError.AddRange( batch.Error );
		if( batch.Warnings.Count > 0 )
		{
			OWarnings.AddRange( batch.Warnings );
			Notify( nameof( WarningCount ), nameof( WarningSummaryText ) );
		}
		if( batch.ErrorsOnly.Count > 0 )
		{
			OErrorsOnly.AddRange( batch.ErrorsOnly );
			Notify( nameof( ErrorCount ), nameof( ErrorSummaryText ) );
		}
		_logBuffer.ResetBatchScratch();

		LatestProcessingMessage = batch.LatestProcessingMessage;
		if( statusAdded )
			SyncProcessingSummaryIfChanged();
	}

	private void CancelPendingUiFlush()
	{
		_uiFlush.Cancel();
		_logBuffer.Clear();
		Volatile.Write( ref _logDirty, 0 );
		Volatile.Write( ref _progressDirty, 0 );
	}

	private void ApplyProgress( bool refresh, bool startRate = false, bool stopRate = false, bool immediate = false )
	{
		UpdateRateTimer( startRate, stopRate );
		if( !refresh || IsDisposed )
			return;
		if( immediate )
		{
			UiDispatcher.RunOrPost( SyncProgressFromGate );
			return;
		}
		Volatile.Write( ref _progressDirty, 1 );
		_uiFlush.Schedule();
	}

	private void UpdateRateTimer( bool start, bool stop )
	{
		if( IsDisposed || ( !start && !stop ) )
			return;
		try
		{
			if( stop )
				_rateRefreshTimer.Change( Timeout.Infinite, Timeout.Infinite );
			if( start )
				_rateRefreshTimer.Change( RateRefreshIntervalMs, RateRefreshIntervalMs );
		}
		catch( ObjectDisposedException ) { }
	}

	private void RefreshRatesIfActive()
	{
		if( IsDisposed )
			return;
		if( _progress.IsAnyTransferActive() )
			ApplyProgress( refresh: true );
		else
			UpdateRateTimer( false, true );
	}

	private void SyncProgressFromGate()
	{
		ProgressSnapshot snap = _progress.CaptureSnapshot();
		UiProgressState prev = _ui;
		UiProgressState next = TransferProgressModel.BuildUiState( in snap, OStatus.Count );
		_ui = next;
		if( prev != next )
			PublishUiDiffs( in prev, in next );
	}

	private void SyncProcessingSummaryIfChanged()
	{
		string nextSummary = TransferProgressModel.FormatProcessingSummary(
			_ui.IsInProcess, PauseState, MaxCount, TotalProcessed, OStatus.Count, _progress.LastOutcome );
		if( string.Equals( nextSummary, _ui.ProcessingSummaryText, StringComparison.Ordinal ) )
			return;
		_ui = _ui with { ProcessingSummaryText = nextSummary };
		OnPropertyChanged( nameof( ProcessingSummaryText ) );
	}

	private void PublishUiDiffs( in UiProgressState prev, in UiProgressState next )
	{
		ProgressSnapshot ps = prev.Snapshot;
		ProgressSnapshot ns = next.Snapshot;
		bool inProc = NotifyIf( ps.IsInProcess, ns.IsInProcess,
			nameof( IsInProcess ), nameof( CanSortLogColumns ), nameof( ShowResumableDownloadBanner ) );
		if( inProc )
		{
			CancelCommand.NotifyCanExecuteChanged();
			ResumeSavedDownloadCommand.NotifyCanExecuteChanged();
			ClearSavedDownloadCommand.NotifyCanExecuteChanged();
		}
		bool pauseChg = NotifyIf( ps.PauseState, ns.PauseState, nameof( PauseState ), nameof( PauseButtonText ) );
		if( inProc | NotifyIf( ps.CanPause, ns.CanPause, nameof( CanPause ) ) | pauseChg )
		{
			Notify( nameof( IsActivelyRunning ), nameof( ShowPauseButton ),
				nameof( CanTogglePause ), nameof( IsPausing ), nameof( IsPaused ) );
			TogglePauseCommand.NotifyCanExecuteChanged();
		}

		NotifyIf( prev.IsIndeterminate, next.IsIndeterminate, nameof( IsIndeterminate ) );
		if( NotifyIf( ps.MaxCount, ns.MaxCount, nameof( MaxCount ) )
			| NotifyIf( ps.TotalProcessed, ns.TotalProcessed, nameof( TotalProcessed ) ) )
			OnPropertyChanged( nameof( ProgressText ) );
		NotifyIf( ps.SkipCounter, ns.SkipCounter, nameof( SkipCounter ), nameof( SkippedText ) );
		NotifyIf( ps.Download.OpBytes, ns.Download.OpBytes, nameof( DownloadedBytes ) );
		NotifyIf( ps.Download.SessionBytes, ns.Download.SessionBytes,
			nameof( SessionDownloadedBytes ), nameof( SessionDownloadedText ) );
		NotifyIf( ps.Upload.OpBytes, ns.Upload.OpBytes, nameof( UploadedBytes ) );
		NotifyIf( ps.Upload.SessionBytes, ns.Upload.SessionBytes,
			nameof( SessionUploadedBytes ), nameof( SessionUploadedText ) );
		NotifyIf( prev.EtaText, next.EtaText, nameof( EtaText ), nameof( HasEta ) );
		NotifyIf( prev.CompactProgressText, next.CompactProgressText, nameof( CompactProgressText ) );
		NotifyIf( prev.DownloadedText, next.DownloadedText, nameof( DownloadedText ) );
		NotifyIf( prev.UploadedText, next.UploadedText, nameof( UploadedText ) );
		NotifyIf( prev.ProcessingSummaryText, next.ProcessingSummaryText, nameof( ProcessingSummaryText ) );
	}

	private bool NotifyIf<T>( T prev, T next, params ReadOnlySpan<string> names )
	{
		if( EqualityComparer<T>.Default.Equals( prev, next ) )
			return false;
		Notify( names );
		return true;
	}

	private void Notify( params ReadOnlySpan<string> names )
	{
		foreach( string name in names )
			OnPropertyChanged( name );
	}

	private sealed class DebouncedSetting<T>( string key )
	{
		private int _scheduled;
		private object? _latestBox;

		public void Queue( T value )
		{
			Volatile.Write( ref _latestBox, value );
			if( Interlocked.CompareExchange( ref _scheduled, 1, 0 ) != 0 )
				return;
			_ = Task.Run( () =>
			{
				try
				{
					lock( SettingsSaveLock )
					{
						Volatile.Write( ref _scheduled, 0 );
						if( Volatile.Read( ref _latestBox ) is T toSave )
							HackDefaults.Instance.SettingsProvider?.Set( key, toSave );
					}
				}
				catch( Exception ex )
				{
					Volatile.Write( ref _scheduled, 0 );
					HackLogger.Warn( "StatusDialog", $"Could not persist {key}: {ex.Message}", ex );
				}
			} );
		}
	}
}