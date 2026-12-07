using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

using HackPDM.Core.Pdm;
using HackPDM.Core.Services;

namespace HackPDM.Status;

internal enum OperationOutcome
{
	None,
	Succeeded,
	Cancelled,
	Failed,
}

internal readonly record struct ProgressSnapshot(
	bool IsInProcess,
	bool CanPause,
	OperationPauseState PauseState,
	int MaxCount,
	int TotalProcessed,
	int SkipCounter,
	long DownloadedBytes,
	long SessionDownloadedBytes,
	long UploadedBytes,
	long SessionUploadedBytes,
	bool DownloadActive,
	double DownloadMbps,
	bool UploadActive,
	double UploadMbps,
	string EtaText,
	OperationOutcome LastOutcome );

internal readonly record struct UiProgressState(
	bool IsInProcess,
	bool CanPause,
	OperationPauseState PauseState,
	bool IsIndeterminate,
	int MaxCount,
	int TotalProcessed,
	int SkipCounter,
	long DownloadedBytes,
	long SessionDownloadedBytes,
	long UploadedBytes,
	long SessionUploadedBytes,
	string EtaText,
	bool HasEta,
	string CompactProgressText,
	string ProgressText,
	string SkippedText,
	string DownloadedText,
	string SessionDownloadedText,
	string UploadedText,
	string SessionUploadedText,
	string ProcessingSummaryText )
{
	public static readonly UiProgressState Initial = new(
		IsInProcess: false,
		CanPause: false,
		PauseState: OperationPauseState.None,
		IsIndeterminate: false,
		MaxCount: 0,
		TotalProcessed: 0,
		SkipCounter: 0,
		DownloadedBytes: 0,
		SessionDownloadedBytes: 0,
		UploadedBytes: 0,
		SessionUploadedBytes: 0,
		EtaText: string.Empty,
		HasEta: false,
		CompactProgressText: "Ready",
		ProgressText: "(0.00%)\n0 / 0",
		SkippedText: "(0) Skipped",
		DownloadedText: "Downloaded: 0 B",
		SessionDownloadedText: "Session Downloaded: 0 B",
		UploadedText: "Uploaded: 0 B",
		SessionUploadedText: "Session Uploaded: 0 B",
		ProcessingSummaryText: "Idle" );
}

/// <summary>
/// Thread-safe progress, ETA, transfer rate, per-operation error/cancel isolation (<c>S3-08</c>, <c>S3-09</c>),
/// and token-gated multi-operation state machine (<c>S3-20</c>) for <see cref="StatusDialogViewModel"/>.
/// </summary>
internal sealed class TransferProgressModel
{
	private readonly Lock _gate = new();
	private readonly Func<long> _getTimestamp;
	private readonly long _timestampFrequency;
	private readonly TransferRateTracker _downloadRate;
	private readonly TransferRateTracker _uploadRate;
	private readonly List<long> _activeTokens = [];

	private long _activeToken;
	private int _maxCount;
	private int _totalProcessed;
	private int _skipCounter;
	private int _processCounter;
	private long _downloadedBytes;
	private long _sessionDownloadedBytes;
	private long _uploadedBytes;
	private long _sessionUploadedBytes;
	private long _progressStartTick;
	private long _lastEtaSampleTick;
	private int _lastEtaSampleProcessed;
	private double _emaItemsPerSec;
	private bool _isInProcess;
	private bool _canPause;
	private OperationPauseState _pauseState;
	private long _pausedAtTick;
	private bool _wasDownloadActiveBeforePause;
	private bool _wasUploadActiveBeforePause;
	private bool _rateRefreshRunning;

	private int _outerScopeDepth;
	private int _opWarningCount;
	private int _opErrorCount;
	private bool _opWasCancelled;
	private OperationOutcome _lastOutcome = OperationOutcome.None;

	public TransferProgressModel( Func<long>? getTimestamp = null, long? timestampFrequency = null )
	{
		_getTimestamp = getTimestamp ?? Stopwatch.GetTimestamp;
		_timestampFrequency = timestampFrequency ?? Stopwatch.Frequency;
		_downloadRate = new TransferRateTracker( _getTimestamp, _timestampFrequency );
		_uploadRate = new TransferRateTracker( _getTimestamp, _timestampFrequency );
	}

	public bool IsInProcess
	{
		get { lock( _gate ) return _isInProcess; }
	}

	public long ActiveToken
	{
		get { lock( _gate ) return _activeToken; }
	}

	public OperationOutcome LastOutcome
	{
		get { lock( _gate ) return _lastOutcome; }
	}

	public int OuterScopeDepth
	{
		get { lock( _gate ) return _outerScopeDepth; }
	}

	public int OpWarningCount
	{
		get { lock( _gate ) return _opWarningCount; }
	}

	public int OpErrorCount
	{
		get { lock( _gate ) return _opErrorCount; }
	}

	public bool OpWasCancelled
	{
		get { lock( _gate ) return _opWasCancelled; }
	}

	public void BeginOuterScope()
	{
		lock( _gate )
		{
			if( _outerScopeDepth == 0 )
			{
				_opWarningCount = 0;
				_opErrorCount = 0;
				_opWasCancelled = false;
				_lastOutcome = OperationOutcome.None;
			}
			_outerScopeDepth++;
		}
	}

	public bool EndOuterScope( bool wasCancelled = false, bool hasErrors = false )
	{
		lock( _gate )
		{
			if( wasCancelled )
				_opWasCancelled = true;
			if( hasErrors )
				_opErrorCount = Math.Max( _opErrorCount, 1 );
			if( _outerScopeDepth > 0 )
				_outerScopeDepth--;
			if( _outerScopeDepth == 0 && _lastOutcome == OperationOutcome.None && !_isInProcess )
			{
				_lastOutcome = _opWasCancelled
					? OperationOutcome.Cancelled
					: _opErrorCount > 0 ? OperationOutcome.Failed : OperationOutcome.Succeeded;
			}
			return _outerScopeDepth == 0 && !_isInProcess;
		}
	}

	public void RecordLogOutcome( StatusMessage status )
	{
		lock( _gate )
		{
			if( !_isInProcess && _outerScopeDepth == 0 )
				return;
			if( status == StatusMessage.WARNING )
				_opWarningCount++;
			else if( status == StatusMessage.ERROR )
				_opErrorCount++;
		}
	}

	public void RecordCancelled( long? expectedToken = null )
	{
		lock( _gate )
		{
			if( expectedToken is long t && t != _activeToken && !_activeTokens.Contains( t ) )
				return;
			_opWasCancelled = true;
		}
	}

	public bool CanAutoClose( bool autoCloseEnabled )
	{
		lock( _gate )
		{
			return autoCloseEnabled
				&& !_isInProcess
				&& _outerScopeDepth == 0
				&& _opErrorCount == 0
				&& _opWarningCount == 0
				&& !_opWasCancelled
				&& _lastOutcome == OperationOutcome.Succeeded;
		}
	}

	public (bool Changed, bool StopRateTimer) SetInProcess( bool inProcess, long? token )
	{
		bool changed;
		bool stopRate = false;
		lock( _gate )
		{
			if( !inProcess )
			{
				if( token is long tok )
				{
					// S3-20: Reject stale/unknown tokens so an older or unregistered token never clears an active op.
					if( !_activeTokens.Remove( tok ) )
						return (false, false);

					if( _activeTokens.Count > 0 )
					{
						if( _activeToken == tok )
							_activeToken = _activeTokens[ ^1 ];
						return (false, false);
					}

					_activeToken = tok;
				}
				else
				{
					_activeTokens.Clear();
					_activeToken++;
				}

				changed = _isInProcess;
				_isInProcess = false;
				_canPause = false;
				_pauseState = OperationPauseState.None;
				_pausedAtTick = 0;
				_wasDownloadActiveBeforePause = false;
				_wasUploadActiveBeforePause = false;
				_downloadRate.EndTransfer();
				_uploadRate.EndTransfer();
				stopRate = TakeStopRateTimerLocked();
				return (changed, stopRate);
			}

			bool wasIdle = !_isInProcess && _activeTokens.Count == 0;
			if( token is long startTok )
			{
				bool isKnown = _activeTokens.Contains( startTok );
				bool newActiveToken = startTok != _activeToken;
				if( !isKnown )
					_activeTokens.Add( startTok );
				_activeToken = startTok;
				changed = !_isInProcess || !isKnown || newActiveToken;
			}
			else
			{
				changed = !_isInProcess;
			}

			_isInProcess = true;

			if( wasIdle )
			{
				// S3-09: clear stale counters/rates from prior operation so indeterminate ops don't show 100%
				_maxCount = 0;
				_processCounter = 0;
				_skipCounter = 0;
				_totalProcessed = 0;
				_downloadedBytes = 0;
				_uploadedBytes = 0;
				_lastOutcome = OperationOutcome.None;
				if( _outerScopeDepth == 0 )
				{
					_opWarningCount = 0;
					_opErrorCount = 0;
					_opWasCancelled = false;
				}
				_pausedAtTick = 0;
				_wasDownloadActiveBeforePause = false;
				_wasUploadActiveBeforePause = false;
				_downloadRate.Reset();
				_uploadRate.Reset();
				ResetEtaStateLocked( total: 0 );
				stopRate = TakeStopRateTimerLocked();
			}
		}
		return (changed, stopRate);
	}

	public (bool Changed, bool StopRate, bool StartRate) SetPauseState( bool canPause, OperationPauseState state, long token, bool allowTimer )
	{
		bool stopRate = false;
		bool startRate = false;
		bool changed;
		lock( _gate )
		{
			if( token != _activeToken && token != 0 )
				return (false, false, false);
			OperationPauseState prevState = _pauseState;
			changed = _canPause != canPause || prevState != state;
			_canPause = canPause;
			_pauseState = state;

			if( state == OperationPauseState.Paused && prevState != OperationPauseState.Paused )
			{
				_pausedAtTick = _getTimestamp();
				_wasDownloadActiveBeforePause = _downloadRate.IsActive;
				_wasUploadActiveBeforePause = _uploadRate.IsActive;
				_downloadRate.EndTransfer();
				_uploadRate.EndTransfer();
				stopRate = TakeStopRateTimerLocked();
			}
			else if( prevState == OperationPauseState.Paused && state == OperationPauseState.Running )
			{
				long now = _getTimestamp();
				if( _pausedAtTick > 0 && _progressStartTick > 0 && now > _pausedAtTick )
					_progressStartTick += now - _pausedAtTick;
				_pausedAtTick = 0;
				_lastEtaSampleTick = now;
				_lastEtaSampleProcessed = _totalProcessed;
				if( _wasDownloadActiveBeforePause )
					_downloadRate.BeginTransfer();
				if( _wasUploadActiveBeforePause )
					_uploadRate.BeginTransfer();
				_wasDownloadActiveBeforePause = false;
				_wasUploadActiveBeforePause = false;
				startRate = allowTimer && TakeStartRateTimerLocked();
			}
		}
		return (changed, stopRate, startRate);
	}

	public (bool Changed, bool StopRate) TryClearInProcess( long expectedToken, bool cancelled = true )
	{
		bool changed = false;
		bool stopRate = false;
		lock( _gate )
		{
			if( !_activeTokens.Remove( expectedToken ) )
				return (false, false);

			if( _activeTokens.Count > 0 )
			{
				if( _activeToken == expectedToken )
					_activeToken = _activeTokens[ ^1 ];
				return (false, false);
			}

			_activeToken = expectedToken;
			if( cancelled )
				_opWasCancelled = true;
			if( _isInProcess )
			{
				_isInProcess = false;
				_canPause = false;
				_pauseState = OperationPauseState.None;
				_pausedAtTick = 0;
				_wasDownloadActiveBeforePause = false;
				_wasUploadActiveBeforePause = false;
				_downloadRate.EndTransfer();
				_uploadRate.EndTransfer();
				stopRate = TakeStopRateTimerLocked();
				_lastOutcome = _opWasCancelled
					? OperationOutcome.Cancelled
					: _opErrorCount > 0 ? OperationOutcome.Failed : OperationOutcome.Succeeded;
				changed = true;
			}
		}
		return (changed, stopRate);
	}

	public (bool Cleared, bool StopRate) TryClearForLogClear()
	{
		bool stopRate;
		lock( _gate )
		{
			if( _isInProcess )
				return (false, false);
			_activeTokens.Clear();
			( _maxCount, _processCounter, _skipCounter, _totalProcessed ) = ( 0, 0, 0, 0 );
			_downloadedBytes = 0;
			_uploadedBytes = 0;
			_opWarningCount = 0;
			_opErrorCount = 0;
			_opWasCancelled = false;
			_lastOutcome = OperationOutcome.None;
			ResetEtaStateLocked( total: 0 );
			_downloadRate.Reset();
			_uploadRate.Reset();
			stopRate = TakeStopRateTimerLocked();
		}
		return (true, stopRate);
	}

	public bool ResetProgress( int total, long? expectedToken = null )
	{
		bool stopRate;
		lock( _gate )
		{
			if( expectedToken is long t && t != _activeToken )
				return false;
			( _maxCount, _processCounter, _skipCounter, _totalProcessed ) = ( Math.Max( 0, total ), 0, 0, 0 );
			_downloadedBytes = 0;
			_uploadedBytes = 0;
			ResetEtaStateLocked( _maxCount );
			_downloadRate.Reset();
			_uploadRate.Reset();
			stopRate = TakeStopRateTimerLocked();
		}
		return stopRate;
	}

	public bool RestoreProgress( int total, int processed, int skipped, long downloadedBytes, long? expectedToken = null )
	{
		bool stopRate;
		lock( _gate )
		{
			if( expectedToken is long t && t != _activeToken )
				return false;
			_maxCount = Math.Max( 0, total );
			_processCounter = Math.Max( 0, processed );
			_skipCounter = Math.Max( 0, skipped );
			_totalProcessed = _processCounter + _skipCounter;
			_downloadedBytes = Math.Max( 0, downloadedBytes );
			_uploadedBytes = 0;
			ResetEtaStateLocked( _maxCount );
			_lastEtaSampleProcessed = _totalProcessed;
			_downloadRate.Reset();
			_uploadRate.Reset();
			stopRate = TakeStopRateTimerLocked();
		}
		return stopRate;
	}

	public bool BeginDownloadTransfer( bool allowTimer, long? expectedToken = null )
	{
		lock( _gate )
		{
			if( expectedToken is long t && t != _activeToken )
				return false;
			_downloadRate.BeginTransfer();
			return allowTimer && TakeStartRateTimerLocked();
		}
	}

	public bool EndDownloadTransfer( long? expectedToken = null )
	{
		lock( _gate )
		{
			if( expectedToken is long t && t != _activeToken )
				return false;
			_downloadRate.EndTransfer();
			return TakeStopRateTimerLocked();
		}
	}

	public bool BeginUploadTransfer( bool allowTimer, long? expectedToken = null )
	{
		lock( _gate )
		{
			if( expectedToken is long t && t != _activeToken )
				return false;
			_uploadRate.BeginTransfer();
			return allowTimer && TakeStartRateTimerLocked();
		}
	}

	public bool EndUploadTransfer( long? expectedToken = null )
	{
		lock( _gate )
		{
			if( expectedToken is long t && t != _activeToken )
				return false;
			_uploadRate.EndTransfer();
			return TakeStopRateTimerLocked();
		}
	}

	public (bool Accepted, bool StartTimer) AddDownloadedBytes( long bytes, bool allowTimer, long? expectedToken = null )
	{
		if( bytes <= 0 )
			return (false, false);
		lock( _gate )
		{
			if( expectedToken is long t && t != _activeToken )
				return (false, false);
			_downloadedBytes += bytes;
			_sessionDownloadedBytes += bytes;
			_downloadRate.AddBytes( bytes );
			return (true, allowTimer && TakeStartRateTimerLocked());
		}
	}

	public (bool Accepted, bool StartTimer) AddUploadedBytes( long bytes, bool allowTimer, long? expectedToken = null )
	{
		if( bytes <= 0 )
			return (false, false);
		lock( _gate )
		{
			if( expectedToken is long t && t != _activeToken )
				return (false, false);
			_uploadedBytes += bytes;
			_sessionUploadedBytes += bytes;
			_uploadRate.AddBytes( bytes );
			return (true, allowTimer && TakeStartRateTimerLocked());
		}
	}

	public bool Advance( int processed, int skipped, long? expectedToken = null )
	{
		lock( _gate )
		{
			if( expectedToken is long t && t != _activeToken )
				return false;
			if( _progressStartTick == 0 && _maxCount > 0 )
			{
				_progressStartTick = _getTimestamp();
				_lastEtaSampleTick = _progressStartTick;
			}
			_processCounter += processed;
			_skipCounter += skipped;
			_totalProcessed = _processCounter + _skipCounter;
			return true;
		}
	}

	public bool SetProcessed( int processed, long? expectedToken = null )
	{
		lock( _gate )
		{
			if( expectedToken is long t && t != _activeToken )
				return false;
			if( _progressStartTick == 0 && _maxCount > 0 )
			{
				_progressStartTick = _getTimestamp();
				_lastEtaSampleTick = _progressStartTick;
			}
			_processCounter = processed;
			_totalProcessed = _processCounter + _skipCounter;
			return true;
		}
	}

	public (bool Applied, bool WasInProcess, long CompletedToken, bool StopRateTimer) CompleteProgress(
		long? expectedToken = null,
		bool wasCancelled = false,
		bool hasErrors = false )
	{
		lock( _gate )
		{
			long completedToken;
			if( expectedToken is long expected )
			{
				if( !_activeTokens.Remove( expected ) )
					return (false, false, 0, false);

				completedToken = expected;
				if( wasCancelled )
					_opWasCancelled = true;
				if( hasErrors )
					_opErrorCount = Math.Max( _opErrorCount, 1 );

				if( _activeTokens.Count > 0 )
				{
					if( _activeToken == expected )
						_activeToken = _activeTokens[ ^1 ];
					return (true, _isInProcess, completedToken, false);
				}

				_activeToken = expected;
			}
			else
			{
				_activeTokens.Clear();
				completedToken = _activeToken;
				if( wasCancelled )
					_opWasCancelled = true;
				if( hasErrors )
					_opErrorCount = Math.Max( _opErrorCount, 1 );
			}

			bool wasInProcess = _isInProcess;

			if( _opWasCancelled )
				_lastOutcome = OperationOutcome.Cancelled;
			else if( _opErrorCount > 0 )
				_lastOutcome = OperationOutcome.Failed;
			else
				_lastOutcome = OperationOutcome.Succeeded;

			// S3-09: Only mark 100% on genuine non-cancelled, error-free completion.
			if( _lastOutcome == OperationOutcome.Succeeded )
			{
				_processCounter = Math.Max( _maxCount - _skipCounter, 0 );
				_totalProcessed = _maxCount;
			}

			_isInProcess = false;
			_canPause = false;
			_pauseState = OperationPauseState.None;
			_pausedAtTick = 0;
			_wasDownloadActiveBeforePause = false;
			_wasUploadActiveBeforePause = false;
			_emaItemsPerSec = 0;
			_downloadRate.EndTransfer();
			_uploadRate.EndTransfer();
			bool stopTimer = TakeStopRateTimerLocked();
			return (true, wasInProcess, completedToken, stopTimer);
		}
	}

	public bool IsStillCompleted( long completedToken )
	{
		lock( _gate )
			return !_isInProcess && _activeToken == completedToken;
	}

	public bool IsAnyTransferActive()
	{
		lock( _gate )
		{
			bool active = _downloadRate.IsActive || _uploadRate.IsActive;
			if( !active )
				_rateRefreshRunning = false;
			return active;
		}
	}

	public ProgressSnapshot CaptureSnapshot()
	{
		lock( _gate )
		{
			string etaText = ComputeEtaTextLocked();
			return new ProgressSnapshot(
				_isInProcess,
				_canPause,
				_pauseState,
				_maxCount,
				_totalProcessed,
				_skipCounter,
				_downloadedBytes,
				_sessionDownloadedBytes,
				_uploadedBytes,
				_sessionUploadedBytes,
				_downloadRate.IsActive,
				_downloadRate.CurrentMbps,
				_uploadRate.IsActive,
				_uploadRate.CurrentMbps,
				etaText,
				_lastOutcome );
		}
	}

	public static UiProgressState BuildUiState( in ProgressSnapshot snap, int statusCount )
	{
		bool isPaused = snap.IsInProcess && snap.PauseState == OperationPauseState.Paused;
		bool isPausing = snap.IsInProcess && snap.PauseState == OperationPauseState.Pausing;
		bool isIndeterminate = snap.IsInProcess && !isPaused && snap.MaxCount <= 0;

		string dlSpeed = isPaused ? string.Empty : TransferRateTracker.FormatMbps( snap.DownloadMbps );
		string ulSpeed = isPaused ? string.Empty : TransferRateTracker.FormatMbps( snap.UploadMbps );
		string activeSpeed = ( snap.DownloadActive, snap.UploadActive ) switch
		{
			( true, false ) => dlSpeed,
			( false, true ) => ulSpeed,
			_ => dlSpeed.Length > 0 ? dlSpeed : ulSpeed,
		};

		string compactProgressText;
		if( snap.MaxCount <= 0 )
		{
			compactProgressText = isPaused ? "Paused"
				: isPausing ? "Pausing…"
				: snap.IsInProcess ? "Working..."
				: snap.LastOutcome switch
				{
					OperationOutcome.Cancelled => "Cancelled",
					OperationOutcome.Failed => "Failed",
					_ => "Ready",
				};
		}
		else
		{
			float percent = Math.Clamp( snap.TotalProcessed / (float)snap.MaxCount * 100f, 0f, 100f );
			string baseProgress = activeSpeed.Length > 0
				? $"{snap.TotalProcessed}/{snap.MaxCount} ({percent:f0}%) • {activeSpeed}"
				: $"{snap.TotalProcessed}/{snap.MaxCount} ({percent:f0}%)";
			compactProgressText = isPaused ? $"Paused — {baseProgress}"
				: isPausing ? $"Pausing — {baseProgress}"
				: !snap.IsInProcess && snap.LastOutcome == OperationOutcome.Cancelled ? $"Cancelled — {baseProgress}"
				: !snap.IsInProcess && snap.LastOutcome == OperationOutcome.Failed ? $"Failed — {baseProgress}"
				: baseProgress;
		}

		float fullPercent = snap.MaxCount > 0 ? Math.Clamp( snap.TotalProcessed / (float)snap.MaxCount * 100f, 0f, 100f ) : 0f;
		string progressText = $"({fullPercent:f2}%)\n{snap.TotalProcessed} / {snap.MaxCount}";
		string skippedText = $"({snap.SkipCounter}) Skipped";
		string downloadedText = dlSpeed.Length > 0
			? $"Downloaded: {ByteSize.Format( snap.DownloadedBytes )} ({dlSpeed})"
			: $"Downloaded: {ByteSize.Format( snap.DownloadedBytes )}";
		string sessionDownloadedText = $"Session Downloaded: {ByteSize.Format( snap.SessionDownloadedBytes )}";
		string uploadedText = ulSpeed.Length > 0
			? $"Uploaded: {ByteSize.Format( snap.UploadedBytes )} ({ulSpeed})"
			: $"Uploaded: {ByteSize.Format( snap.UploadedBytes )}";
		string sessionUploadedText = $"Session Uploaded: {ByteSize.Format( snap.SessionUploadedBytes )}";
		string processingSummaryText = FormatProcessingSummary( snap.IsInProcess, snap.PauseState, snap.MaxCount, snap.TotalProcessed, statusCount, snap.LastOutcome );
		bool hasEta = snap.EtaText.Length > 0;

		return new UiProgressState(
			snap.IsInProcess,
			snap.CanPause,
			snap.PauseState,
			isIndeterminate,
			snap.MaxCount,
			snap.TotalProcessed,
			snap.SkipCounter,
			snap.DownloadedBytes,
			snap.SessionDownloadedBytes,
			snap.UploadedBytes,
			snap.SessionUploadedBytes,
			snap.EtaText,
			hasEta,
			compactProgressText,
			progressText,
			skippedText,
			downloadedText,
			sessionDownloadedText,
			uploadedText,
			sessionUploadedText,
			processingSummaryText );
	}

	public static string FormatProcessingSummary(
		bool isInProcess,
		OperationPauseState pauseState,
		int maxCount,
		int totalProcessed,
		int statusCount,
		OperationOutcome lastOutcome = OperationOutcome.None )
	{
		if( !isInProcess )
		{
			if( lastOutcome == OperationOutcome.Cancelled )
				return statusCount > 0 ? $"Cancelled ({statusCount} ops)" : "Cancelled";
			if( lastOutcome == OperationOutcome.Failed )
				return statusCount > 0 ? $"Failed ({statusCount} ops)" : "Failed";
			return statusCount > 0 ? $"{statusCount} ops" : "Idle";
		}
		if( pauseState == OperationPauseState.Paused )
			return maxCount > 0 ? $"Paused {totalProcessed}/{maxCount}" : "Paused";
		if( pauseState == OperationPauseState.Pausing )
			return maxCount > 0 ? $"Pausing {totalProcessed}/{maxCount}…" : "Pausing…";
		return maxCount > 0 ? $"Processing {totalProcessed}/{maxCount}" : "Processing...";
	}

	public static string FormatEta( double seconds )
	{
		if( double.IsNaN( seconds ) || double.IsInfinity( seconds ) || seconds < 0 )
			return string.Empty;
		if( seconds < 1.0 )
			return "ETA <1s";
		int totalSec = (int)Math.Min( Math.Round( seconds ), 86400 * 7 );
		if( totalSec < 60 )
			return $"ETA {totalSec}s";
		int minutes = totalSec / 60;
		int remSec = totalSec % 60;
		if( minutes < 60 )
			return $"ETA {minutes}m {remSec:D2}s";
		int hours = minutes / 60;
		int remMin = minutes % 60;
		return hours < 24 ? $"ETA {hours}h {remMin:D2}m" : "ETA >24h";
	}

	private bool TakeStartRateTimerLocked()
	{
		if( _rateRefreshRunning )
			return false;
		_rateRefreshRunning = true;
		return true;
	}

	private bool TakeStopRateTimerLocked()
	{
		if( !_rateRefreshRunning || _downloadRate.IsActive || _uploadRate.IsActive )
			return false;
		_rateRefreshRunning = false;
		return true;
	}

	private void ResetEtaStateLocked( int total )
	{
		_progressStartTick = total > 0 && _isInProcess ? _getTimestamp() : 0;
		_lastEtaSampleTick = _progressStartTick;
		_lastEtaSampleProcessed = 0;
		_emaItemsPerSec = 0;
	}

	private string ComputeEtaTextLocked()
	{
		if( _isInProcess && _pauseState == OperationPauseState.Paused )
			return "Paused";
		if( _isInProcess && _pauseState == OperationPauseState.Pausing )
			return "Pausing…";
		if( !_isInProcess || _maxCount <= 0 || _totalProcessed <= 0 || _totalProcessed >= _maxCount )
			return string.Empty;

		long now = _getTimestamp();
		if( _progressStartTick == 0 )
		{
			_progressStartTick = now;
			_lastEtaSampleTick = now;
			_lastEtaSampleProcessed = _totalProcessed;
			return string.Empty;
		}

		double sampleDt = (double)( now - _lastEtaSampleTick ) / _timestampFrequency;
		if( sampleDt >= 0.35 )
		{
			int deltaItems = _totalProcessed - _lastEtaSampleProcessed;
			if( deltaItems > 0 )
			{
				double instantRate = deltaItems / sampleDt;
				const double alpha = 0.30;
				_emaItemsPerSec = _emaItemsPerSec <= 0
					? instantRate
					: _emaItemsPerSec * ( 1.0 - alpha ) + instantRate * alpha;
				_lastEtaSampleTick = now;
				_lastEtaSampleProcessed = _totalProcessed;
			}
			else if( sampleDt >= 5.0 && _emaItemsPerSec > 0 )
			{
				_emaItemsPerSec *= 0.7;
				_lastEtaSampleTick = now;
			}
		}

		double totalElapsed = (double)( now - _progressStartTick ) / _timestampFrequency;
		double rate = _emaItemsPerSec > 0
			? _emaItemsPerSec
			: ( totalElapsed >= 0.5 && _totalProcessed >= 2 ? _totalProcessed / totalElapsed : 0 );

		if( rate <= 0.001 )
			return string.Empty;

		int remaining = _maxCount - _totalProcessed;
		return FormatEta( remaining / rate );
	}
}
