using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

using HackPDM.Core.Pdm;
using HackPDM.Core.Services;

namespace HackPDM.Status;

internal enum OperationOutcome { None, Succeeded, Cancelled, Failed }

internal readonly record struct TransferChannelSnapshot( long OpBytes, long SessionBytes, bool Active, double Mbps );

internal readonly record struct ProgressSnapshot(
	bool IsInProcess, bool CanPause, OperationPauseState PauseState,
	int MaxCount, int TotalProcessed, int SkipCounter,
	TransferChannelSnapshot Download, TransferChannelSnapshot Upload,
	string EtaText, OperationOutcome LastOutcome );

internal readonly record struct UiProgressState(
	ProgressSnapshot Snapshot, string CompactProgressText,
	string DownloadedText, string UploadedText, string ProcessingSummaryText )
{
	public bool IsInProcess => Snapshot.IsInProcess;
	public bool IsIndeterminate => Snapshot.IsInProcess
		&& Snapshot.PauseState != OperationPauseState.Paused
		&& Snapshot.MaxCount <= 0;
	public string EtaText => Snapshot.EtaText ?? string.Empty;

	public static readonly UiProgressState Initial = TransferProgressModel.BuildUiState( default, 0 );
}

/// <summary>
/// Thread-safe progress, ETA, transfer rate, per-operation outcome isolation, and
/// token-gated multi-operation state machine for <see cref="StatusDialogViewModel"/>.
/// </summary>
internal sealed class TransferProgressModel
{
	private sealed class TransferChannel( Func<long> getTimestamp, long frequency )
	{
		public readonly TransferRateTracker Rate = new( getTimestamp, frequency );
		public long OpBytes;
		public long SessionBytes;
		public bool ActiveBeforePause;

		public void AddBytes( long bytes )
		{
			OpBytes += bytes;
			SessionBytes += bytes;
			Rate.AddBytes( bytes );
		}

		public void SetPaused( bool paused )
		{
			if( paused )
			{
				ActiveBeforePause = Rate.IsActive;
				Rate.EndTransfer();
				return;
			}
			if( ActiveBeforePause )
				Rate.BeginTransfer();
			ActiveBeforePause = false;
		}

		public void ResetOp( long opBytes = 0 )
		{
			OpBytes = opBytes;
			Rate.Reset();
		}

		public TransferChannelSnapshot Capture() => new( OpBytes, SessionBytes, Rate.IsActive, Rate.CurrentMbps );
	}

	private readonly Lock _gate = new();
	private readonly Func<long> _getTimestamp;
	private readonly long _timestampFrequency;
	private readonly TransferChannel _download;
	private readonly TransferChannel _upload;
	private readonly List<long> _activeTokens = [];

	private long _activeToken;
	private int _maxCount;
	private int _totalProcessed;
	private int _skipCounter;
	private int _processCounter;
	private long _progressStartTick;
	private long _lastEtaSampleTick;
	private long _pausedAtTick;
	private int _lastEtaSampleProcessed;
	private double _emaItemsPerSec;
	private bool _isInProcess;
	private bool _canPause;
	private bool _rateRefreshRunning;
	private bool _opWasCancelled;
	private OperationPauseState _pauseState;
	private int _outerScopeDepth;
	private int _opWarningCount;
	private int _opErrorCount;
	private OperationOutcome _lastOutcome = OperationOutcome.None;

	public TransferProgressModel( Func<long>? getTimestamp = null, long? timestampFrequency = null )
	{
		_getTimestamp = getTimestamp ?? Stopwatch.GetTimestamp;
		_timestampFrequency = timestampFrequency ?? Stopwatch.Frequency;
		_download = new TransferChannel( _getTimestamp, _timestampFrequency );
		_upload = new TransferChannel( _getTimestamp, _timestampFrequency );
	}

	public bool IsInProcess
	{
		get
		{
			lock( _gate )
				return _isInProcess;
		}
	}

	public long ActiveToken
	{
		get
		{
			lock( _gate )
				return _activeToken;
		}
	}

	public OperationOutcome LastOutcome
	{
		get
		{
			lock( _gate )
				return _lastOutcome;
		}
	}

	public int OuterScopeDepth
	{
		get
		{
			lock( _gate )
				return _outerScopeDepth;
		}
	}

	public void BeginOuterScope()
	{
		lock( _gate )
		{
			if( _outerScopeDepth++ == 0 )
				ResetOutcomeLocked();
		}
	}

	public bool EndOuterScope( bool wasCancelled = false, bool hasErrors = false )
	{
		lock( _gate )
		{
			RecordCompletionFlagsLocked( wasCancelled, hasErrors );
			if( _outerScopeDepth > 0 )
				_outerScopeDepth--;
			if( _outerScopeDepth == 0 && _lastOutcome == OperationOutcome.None && !_isInProcess )
				_lastOutcome = ComputeOutcomeLocked();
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
			if( expectedToken is not long t || t == _activeToken || _activeTokens.Contains( t ) )
				_opWasCancelled = true;
		}
	}

	public bool CanAutoClose( bool autoCloseEnabled )
	{
		lock( _gate )
		{
			return autoCloseEnabled && !_isInProcess && _outerScopeDepth == 0
				&& _opErrorCount == 0 && _opWarningCount == 0 && !_opWasCancelled
				&& _lastOutcome == OperationOutcome.Succeeded;
		}
	}

	public (bool Changed, bool StopRateTimer) SetInProcess( bool inProcess, long? token )
	{
		lock( _gate )
		{
			if( !inProcess )
				return DeactivateAndIdleLocked( token, markCancelled: false, computeOutcome: false );

			bool wasIdle = !_isInProcess && _activeTokens.Count == 0;
			bool changed = !_isInProcess;
			if( token is long startTok )
			{
				bool isKnown = _activeTokens.Contains( startTok );
				if( !isKnown )
					_activeTokens.Add( startTok );
				changed |= !isKnown || startTok != _activeToken;
				_activeToken = startTok;
			}

			_isInProcess = true;
			if( !wasIdle )
				return ( changed, false );

			ResetCountersLocked( maxCount: 0 );
			_lastOutcome = OperationOutcome.None;
			if( _outerScopeDepth == 0 )
				ResetOutcomeLocked();
			_pausedAtTick = 0;
			_download.ActiveBeforePause = false;
			_upload.ActiveBeforePause = false;
			return ( changed, UpdateRateTimerLocked( start: false ) );
		}
	}

	public (bool Changed, bool StopRate, bool StartRate) SetPauseState(
		bool canPause, OperationPauseState state, long token, bool allowTimer )
	{
		lock( _gate )
		{
			if( token != _activeToken && token != 0 )
				return ( false, false, false );

			OperationPauseState prev = _pauseState;
			bool changed = _canPause != canPause || prev != state;
			_canPause = canPause;
			_pauseState = state;

			if( state == OperationPauseState.Paused && prev != OperationPauseState.Paused )
			{
				_pausedAtTick = _getTimestamp();
				_download.SetPaused( true );
				_upload.SetPaused( true );
				return ( changed, UpdateRateTimerLocked( start: false ), false );
			}
			if( prev == OperationPauseState.Paused && state == OperationPauseState.Running )
			{
				long now = _getTimestamp();
				if( _pausedAtTick > 0 && _progressStartTick > 0 && now > _pausedAtTick )
					_progressStartTick += now - _pausedAtTick;
				_pausedAtTick = 0;
				_lastEtaSampleTick = now;
				_lastEtaSampleProcessed = _totalProcessed;
				_download.SetPaused( false );
				_upload.SetPaused( false );
				return ( changed, false, allowTimer && UpdateRateTimerLocked( start: true ) );
			}
			return ( changed, false, false );
		}
	}

	public (bool Changed, bool StopRate) TryClearInProcess( long expectedToken, bool cancelled = true )
	{
		lock( _gate )
			return DeactivateAndIdleLocked( expectedToken, markCancelled: cancelled, computeOutcome: true );
	}

	public (bool Cleared, bool StopRate) TryClearForLogClear()
	{
		lock( _gate )
		{
			if( _isInProcess )
				return ( false, false );
			_activeTokens.Clear();
			ResetCountersLocked( maxCount: 0 );
			ResetOutcomeLocked();
			return ( true, UpdateRateTimerLocked( start: false ) );
		}
	}

	public bool ResetProgress( int total, long? expectedToken = null )
		=> RestoreProgress( total, 0, 0, 0, expectedToken );

	public bool RestoreProgress( int total, int processed, int skipped, long downloadedBytes, long? expectedToken = null )
	{
		lock( _gate )
		{
			if( !IsExpectedTokenLocked( expectedToken ) )
				return false;
			ResetCountersLocked(
				Math.Max( 0, total ), Math.Max( 0, processed ),
				Math.Max( 0, skipped ), Math.Max( 0, downloadedBytes ) );
			_lastEtaSampleProcessed = _totalProcessed;
			return UpdateRateTimerLocked( start: false );
		}
	}

	public bool SetTransferActive( bool isUpload, bool active, bool allowTimer, long? expectedToken = null )
	{
		TransferChannel ch = isUpload ? _upload : _download;
		lock( _gate )
		{
			if( !IsExpectedTokenLocked( expectedToken ) )
				return false;
			if( active )
				ch.Rate.BeginTransfer();
			else
				ch.Rate.EndTransfer();
			return active ? allowTimer && UpdateRateTimerLocked( start: true ) : UpdateRateTimerLocked( start: false );
		}
	}

	public (bool Accepted, bool StartTimer) AddDownloadedBytes( long bytes, bool allowTimer, long? expectedToken = null )
		=> AddTransferBytes( isUpload: false, bytes, allowTimer, expectedToken );

	public (bool Accepted, bool StartTimer) AddTransferBytes(
		bool isUpload, long bytes, bool allowTimer, long? expectedToken = null )
	{
		if( bytes <= 0 )
			return ( false, false );
		TransferChannel ch = isUpload ? _upload : _download;
		lock( _gate )
		{
			if( !IsExpectedTokenLocked( expectedToken ) )
				return ( false, false );
			ch.AddBytes( bytes );
			return ( true, allowTimer && UpdateRateTimerLocked( start: true ) );
		}
	}

	public bool Advance( int processed, int skipped, long? expectedToken = null )
		=> UpdateProcessed( expectedToken, processed, skipped, additive: true );

	public bool SetProcessed( int processed, long? expectedToken = null )
		=> UpdateProcessed( expectedToken, processed, skipped: 0, additive: false );

	public (bool Applied, bool WasInProcess, long CompletedToken, bool StopRateTimer) CompleteProgress(
		long? expectedToken = null, bool wasCancelled = false, bool hasErrors = false )
	{
		lock( _gate )
		{
			if( !TryFinishTokenLocked( expectedToken, out long completedToken, out bool hasMoreActive ) )
				return ( false, false, 0, false );

			RecordCompletionFlagsLocked( wasCancelled, hasErrors );
			if( hasMoreActive )
				return ( true, _isInProcess, completedToken, false );

			bool wasInProcess = _isInProcess;
			_lastOutcome = ComputeOutcomeLocked();
			if( _lastOutcome == OperationOutcome.Succeeded )
			{
				_processCounter = Math.Max( _maxCount - _skipCounter, 0 );
				_totalProcessed = _maxCount;
			}
			_emaItemsPerSec = 0;
			return ( true, wasInProcess, completedToken, TransitionToIdleLocked( computeOutcome: false ) );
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
			bool active = _download.Rate.IsActive || _upload.Rate.IsActive;
			if( !active )
				_rateRefreshRunning = false;
			return active;
		}
	}

	public ProgressSnapshot CaptureSnapshot()
	{
		lock( _gate )
		{
			return new ProgressSnapshot(
				_isInProcess, _canPause, _pauseState,
				_maxCount, _totalProcessed, _skipCounter,
				_download.Capture(), _upload.Capture(),
				ComputeEtaTextLocked(), _lastOutcome );
		}
	}

	public static UiProgressState BuildUiState( in ProgressSnapshot snap, int statusCount )
	{
		ProgressSnapshot s = snap.EtaText is null ? snap with { EtaText = string.Empty } : snap;
		bool isPaused = s.IsInProcess && s.PauseState == OperationPauseState.Paused;
		bool isPausing = s.IsInProcess && s.PauseState == OperationPauseState.Pausing;
		string dlSpeed = isPaused ? string.Empty : TransferRateTracker.FormatMbps( s.Download.Mbps );
		string ulSpeed = isPaused ? string.Empty : TransferRateTracker.FormatMbps( s.Upload.Mbps );
		string activeSpeed = ( s.Download.Active, s.Upload.Active ) switch
		{
			( true, false ) => dlSpeed,
			( false, true ) => ulSpeed,
			_ => dlSpeed.Length > 0 ? dlSpeed : ulSpeed,
		};

		float pct = s.MaxCount > 0 ? Math.Clamp( s.TotalProcessed / (float)s.MaxCount * 100f, 0f, 100f ) : 0f;
		string? outcome = !s.IsInProcess ? OutcomeLabel( s.LastOutcome ) : null;
		string compact;
		if( s.MaxCount <= 0 )
		{
			compact = isPaused ? "Paused" : isPausing ? "Pausing…" : s.IsInProcess ? "Working..." : outcome ?? "Ready";
		}
		else
		{
			string baseText = activeSpeed.Length > 0
				? $"{s.TotalProcessed}/{s.MaxCount} ({pct:f0}%) • {activeSpeed}"
				: $"{s.TotalProcessed}/{s.MaxCount} ({pct:f0}%)";
			string? prefix = isPaused ? "Paused" : isPausing ? "Pausing" : outcome;
			compact = prefix is not null ? $"{prefix} — {baseText}" : baseText;
		}

		string summary = FormatProcessingSummary(
			s.IsInProcess, s.PauseState, s.MaxCount, s.TotalProcessed, statusCount, s.LastOutcome );
		return new UiProgressState(
			s, compact,
			FormatTransferText( "Downloaded", s.Download.OpBytes, dlSpeed ),
			FormatTransferText( "Uploaded", s.Upload.OpBytes, ulSpeed ),
			summary );
	}

	public static string FormatProcessingSummary(
		bool isInProcess, OperationPauseState pauseState, int maxCount, int totalProcessed,
		int statusCount, OperationOutcome lastOutcome = OperationOutcome.None )
	{
		if( !isInProcess )
		{
			string? outcome = OutcomeLabel( lastOutcome );
			if( outcome is not null )
				return statusCount > 0 ? $"{outcome} ({statusCount} ops)" : outcome;
			return statusCount > 0 ? $"{statusCount} ops" : "Idle";
		}
		return pauseState switch
		{
			OperationPauseState.Paused => maxCount > 0 ? $"Paused {totalProcessed}/{maxCount}" : "Paused",
			OperationPauseState.Pausing => maxCount > 0 ? $"Pausing {totalProcessed}/{maxCount}…" : "Pausing…",
			_ => maxCount > 0 ? $"Processing {totalProcessed}/{maxCount}" : "Processing...",
		};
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
		if( minutes < 60 )
			return $"ETA {minutes}m {totalSec % 60:D2}s";
		int hours = minutes / 60;
		return hours < 24 ? $"ETA {hours}h {minutes % 60:D2}m" : "ETA >24h";
	}

	private (bool Changed, bool StopRateTimer) DeactivateAndIdleLocked(
		long? token, bool markCancelled, bool computeOutcome )
	{
		if( token is long tok )
		{
			if( !TryFinishTokenLocked( tok, out _, out bool hasMore ) || hasMore )
				return ( false, false );
		}
		else
		{
			_activeTokens.Clear();
			_activeToken++;
		}
		if( markCancelled )
			_opWasCancelled = true;
		if( computeOutcome && !_isInProcess )
			return ( false, false );
		return ( _isInProcess, TransitionToIdleLocked( computeOutcome ) );
	}

	private bool TransitionToIdleLocked( bool computeOutcome )
	{
		_isInProcess = false;
		_canPause = false;
		_pauseState = OperationPauseState.None;
		_pausedAtTick = 0;
		_download.ActiveBeforePause = false;
		_upload.ActiveBeforePause = false;
		_download.Rate.EndTransfer();
		_upload.Rate.EndTransfer();
		if( computeOutcome )
			_lastOutcome = ComputeOutcomeLocked();
		return UpdateRateTimerLocked( start: false );
	}

	private bool UpdateProcessed( long? expectedToken, int processed, int skipped, bool additive )
	{
		lock( _gate )
		{
			if( !IsExpectedTokenLocked( expectedToken ) )
				return false;
			if( _progressStartTick == 0 && _maxCount > 0 )
			{
				long now = _getTimestamp();
				_progressStartTick = now;
				_lastEtaSampleTick = now;
			}
			_processCounter = additive ? _processCounter + processed : processed;
			if( additive )
				_skipCounter += skipped;
			_totalProcessed = _processCounter + _skipCounter;
			return true;
		}
	}

	private bool IsExpectedTokenLocked( long? expectedToken )
		=> expectedToken is not long t || t == _activeToken;

	private bool TryFinishTokenLocked( long? expectedToken, out long completedToken, out bool hasMoreActive )
	{
		if( expectedToken is not long token )
		{
			_activeTokens.Clear();
			completedToken = _activeToken;
			hasMoreActive = false;
			return true;
		}
		if( !_activeTokens.Remove( token ) )
		{
			completedToken = 0;
			hasMoreActive = false;
			return false;
		}
		completedToken = token;
		hasMoreActive = _activeTokens.Count > 0;
		_activeToken = hasMoreActive
			? ( _activeToken == token ? _activeTokens[ ^1 ] : _activeToken )
			: token;
		return true;
	}

	private void ResetOutcomeLocked()
	{
		_opWarningCount = 0;
		_opErrorCount = 0;
		_opWasCancelled = false;
		_lastOutcome = OperationOutcome.None;
	}

	private void RecordCompletionFlagsLocked( bool wasCancelled, bool hasErrors )
	{
		if( wasCancelled )
			_opWasCancelled = true;
		if( hasErrors )
			_opErrorCount = Math.Max( _opErrorCount, 1 );
	}

	private OperationOutcome ComputeOutcomeLocked()
		=> _opWasCancelled ? OperationOutcome.Cancelled
			: _opErrorCount > 0 ? OperationOutcome.Failed
			: OperationOutcome.Succeeded;

	private void ResetCountersLocked( int maxCount, int processed = 0, int skipped = 0, long downloadedBytes = 0 )
	{
		_maxCount = maxCount;
		_processCounter = processed;
		_skipCounter = skipped;
		_totalProcessed = processed + skipped;
		long startTick = maxCount > 0 && _isInProcess ? _getTimestamp() : 0;
		_progressStartTick = startTick;
		_lastEtaSampleTick = startTick;
		_lastEtaSampleProcessed = 0;
		_emaItemsPerSec = 0;
		_download.ResetOp( downloadedBytes );
		_upload.ResetOp();
	}

	private bool UpdateRateTimerLocked( bool start )
	{
		if( start )
		{
			if( _rateRefreshRunning )
				return false;
			_rateRefreshRunning = true;
			return true;
		}
		if( !_rateRefreshRunning || _download.Rate.IsActive || _upload.Rate.IsActive )
			return false;
		_rateRefreshRunning = false;
		return true;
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
			int delta = _totalProcessed - _lastEtaSampleProcessed;
			if( delta > 0 )
			{
				const double alpha = 0.30;
				double instant = delta / sampleDt;
				_emaItemsPerSec = _emaItemsPerSec <= 0 ? instant : _emaItemsPerSec * ( 1.0 - alpha ) + instant * alpha;
				_lastEtaSampleTick = now;
				_lastEtaSampleProcessed = _totalProcessed;
			}
			else if( sampleDt >= 5.0 && _emaItemsPerSec > 0 )
			{
				_emaItemsPerSec *= 0.7;
				_lastEtaSampleTick = now;
			}
		}

		double elapsed = (double)( now - _progressStartTick ) / _timestampFrequency;
		double rate = _emaItemsPerSec > 0
			? _emaItemsPerSec
			: ( elapsed >= 0.5 && _totalProcessed >= 2 ? _totalProcessed / elapsed : 0 );
		return rate <= 0.001 ? string.Empty : FormatEta( ( _maxCount - _totalProcessed ) / rate );
	}

	private static string? OutcomeLabel( OperationOutcome outcome ) => outcome switch
	{
		OperationOutcome.Cancelled => "Cancelled",
		OperationOutcome.Failed => "Failed",
		_ => null,
	};

	private static string FormatTransferText( string label, long bytes, string speed )
		=> speed.Length > 0
			? $"{label}: {ByteSize.Format( bytes )} ({speed})"
			: $"{label}: {ByteSize.Format( bytes )}";
}
