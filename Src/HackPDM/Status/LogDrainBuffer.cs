using System;
using System.Collections.Generic;
using System.Threading;

using HackPDM.Core.Pdm;
using HackPDM.Core.Services;

namespace HackPDM.Status;

internal readonly record struct LogDrainBatch(
	List<BasicStatusMessage> Status,
	List<BasicStatusMessage> Info,
	List<BasicStatusMessage> Error,
	List<BasicStatusMessage> Warnings,
	List<BasicStatusMessage> ErrorsOnly,
	string LatestProcessingMessage );

/// <summary>
/// Thread-safe dual-queue log buffer preserving sequence order between priority and transient entries
/// while coalescing bursty <see cref="StatusMessage.PROCESSING"/> lines within the incremental cap.
/// </summary>
internal sealed class LogDrainBuffer
{
	public const int MaxPendingTransientCeiling = 4096;
	public const int IncrementalBatchCap = 10;
	private const int BatchListTrimThreshold = 1024;

	private readonly Lock _gate = new();
	private readonly Queue<(long Seq, BasicStatusMessage Msg)> _pendingPriority = new();
	private readonly Queue<(long Seq, BasicStatusMessage Msg)> _pendingTransient = new();
	private readonly List<(long Seq, BasicStatusMessage Msg)> _drainPriority = [];
	private readonly List<(long Seq, BasicStatusMessage Msg)> _drainTransient = [];
	private readonly List<(BasicStatusMessage Msg, bool IsTransient)> _statusScratch = [];
	private readonly List<BasicStatusMessage>[] _batches = [ [], [], [], [], [] ];

	private long _seq;
	private string? _latestQueuedProcessing;

	public bool HasPending
	{
		get
		{
			lock( _gate )
				return _pendingPriority.Count > 0 || _pendingTransient.Count > 0;
		}
	}

	public bool Enqueue( BasicStatusMessage message, int historyLength )
	{
		ArgumentNullException.ThrowIfNull( message );
		bool isTransient = message.Status == StatusMessage.PROCESSING;
		int cap = (int)Math.Clamp( (long)historyLength * 2, 32L, MaxPendingTransientCeiling );

		lock( _gate )
		{
			long seq = ++_seq;
			if( !isTransient )
			{
				_pendingPriority.Enqueue( ( seq, message ) );
				return false;
			}
			if( !string.IsNullOrWhiteSpace( message.Message ) )
				_latestQueuedProcessing = message.Message;
			while( _pendingTransient.Count >= cap )
				_pendingTransient.Dequeue();
			_pendingTransient.Enqueue( ( seq, message ) );
			return true;
		}
	}

	public void Clear()
	{
		lock( _gate )
		{
			_pendingPriority.Clear();
			_pendingTransient.Clear();
			_latestQueuedProcessing = null;
		}
	}

	public bool Drain(
		string currentLatestProcessing,
		out LogDrainBatch batch,
		int incrementalStatusCap = IncrementalBatchCap,
		bool drainAllPriority = false )
	{
		string? latestFromQueue;
		bool hasItems;
		lock( _gate )
		{
			hasItems = _pendingPriority.Count > 0 || _pendingTransient.Count > 0;
			if( !hasItems )
			{
				latestFromQueue = _latestQueuedProcessing;
				_latestQueuedProcessing = null;
				if( string.IsNullOrWhiteSpace( latestFromQueue ) )
				{
					batch = default;
					return false;
				}
			}
			else
			{
				DrainQueuesLocked( incrementalStatusCap, drainAllPriority, out latestFromQueue );
			}
		}

		ClearBatches( trim: false );
		string nextLatest = latestFromQueue ?? currentLatestProcessing;
		if( hasItems )
		{
			nextLatest = MergeAndRoute( currentLatestProcessing, out int nonTransient );
			CoalesceStatusScratch( incrementalStatusCap, nonTransient );
			if( !string.IsNullOrWhiteSpace( latestFromQueue ) && _batches[ 0 ].Count == 0 )
				nextLatest = latestFromQueue;
		}
		batch = new( _batches[ 0 ], _batches[ 1 ], _batches[ 2 ], _batches[ 3 ], _batches[ 4 ], nextLatest );
		return true;
	}

	public void ResetBatchScratch() => ClearBatches( trim: true );

	private void DrainQueuesLocked( int cap, bool drainAllPriority, out string? latestFromQueue )
	{
		_drainPriority.Clear();
		int limit = drainAllPriority || cap <= 0 ? int.MaxValue : cap;
		int drainedSuccess = 0;
		while( _pendingPriority.TryPeek( out var entry ) )
		{
			if( entry.Msg.Status == StatusMessage.SUCCESS && drainedSuccess >= limit )
				break;
			_drainPriority.Add( _pendingPriority.Dequeue() );
			if( entry.Msg.Status == StatusMessage.SUCCESS )
				drainedSuccess++;
		}

		_drainTransient.Clear();
		long seqCutoff = _pendingPriority.TryPeek( out var next ) ? next.Seq : long.MaxValue;
		while( _pendingTransient.TryPeek( out var entry ) && entry.Seq < seqCutoff )
			_drainTransient.Add( _pendingTransient.Dequeue() );

		latestFromQueue = _pendingTransient.Count == 0 ? _latestQueuedProcessing : null;
		if( _pendingTransient.Count == 0 )
			_latestQueuedProcessing = null;
	}

	private string MergeAndRoute( string currentLatest, out int nonTransientCount )
	{
		string nextLatest = currentLatest;
		nonTransientCount = 0;
		_statusScratch.Clear();

		int pi = 0;
		int ti = 0;
		while( pi < _drainPriority.Count || ti < _drainTransient.Count )
		{
			bool takePriority = ti >= _drainTransient.Count
				|| ( pi < _drainPriority.Count && _drainPriority[ pi ].Seq <= _drainTransient[ ti ].Seq );
			BasicStatusMessage msg = takePriority ? _drainPriority[ pi++ ].Msg : _drainTransient[ ti++ ].Msg;

			switch( msg.Status )
			{
				case StatusMessage.PROCESSING or StatusMessage.SUCCESS:
					_statusScratch.Add( ( msg, !takePriority ) );
					if( takePriority )
						nonTransientCount++;
					if( !string.IsNullOrWhiteSpace( msg.Message ) )
						nextLatest = msg.Message;
					break;
				case StatusMessage.WARNING:
					_batches[ 2 ].Add( msg );
					_batches[ 3 ].Add( msg );
					break;
				case StatusMessage.ERROR:
					_batches[ 2 ].Add( msg );
					_batches[ 4 ].Add( msg );
					break;
				default:
					_batches[ 1 ].Add( msg );
					break;
			}
		}
		_drainPriority.Clear();
		_drainTransient.Clear();
		return nextLatest;
	}

	private void CoalesceStatusScratch( int cap, int nonTransientCount )
	{
		int toSkip = cap > 0 && _statusScratch.Count > cap
			? Math.Max( 0, _statusScratch.Count - nonTransientCount - Math.Max( 0, cap - nonTransientCount ) )
			: 0;

		foreach( var (msg, isTransient) in _statusScratch )
		{
			if( isTransient && toSkip > 0 )
				toSkip--;
			else
				_batches[ 0 ].Add( msg );
		}
		_statusScratch.Clear();
	}

	private void ClearBatches( bool trim )
	{
		foreach( List<BasicStatusMessage> list in _batches )
		{
			list.Clear();
			if( trim && list.Capacity > BatchListTrimThreshold )
				list.TrimExcess();
		}
	}
}
