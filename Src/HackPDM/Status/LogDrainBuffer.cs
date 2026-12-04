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
/// Thread-safe dual-queue log buffer that preserves sequence order between priority and transient
/// status entries and coalesces bursty transient <see cref="StatusMessage.PROCESSING"/> lines so
/// <see cref="ObservableRingBuffer{T}"/> stays incremental (&lt;= 10 items) instead of triggering full UI resets.
/// </summary>
internal sealed class LogDrainBuffer
{
	public const int MaxPendingTransientCeiling = 4096;
	public const int IncrementalBatchCap = 10;
	private const int BatchListTrimThreshold = 1024;

	private readonly Lock _gate = new();
	private readonly Queue<(long Seq, BasicStatusMessage Msg, bool IsTransient)> _pendingPriority = new();
	private readonly Queue<(long Seq, BasicStatusMessage Msg, bool IsTransient)> _pendingTransient = new();
	private readonly List<(long Seq, BasicStatusMessage Msg, bool IsTransient)> _drainPriority = [];
	private readonly List<(long Seq, BasicStatusMessage Msg, bool IsTransient)> _drainTransient = [];
	private readonly List<(BasicStatusMessage Msg, bool IsTransient)> _statusScratch = [];
	private readonly List<BasicStatusMessage> _batchStatus = [];
	private readonly List<BasicStatusMessage> _batchInfo = [];
	private readonly List<BasicStatusMessage> _batchError = [];
	private readonly List<BasicStatusMessage> _batchWarnings = [];
	private readonly List<BasicStatusMessage> _batchErrorsOnly = [];

	private long _seq;
	private string? _latestQueuedProcessingMessage;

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
		int transientCap = (int)Math.Clamp( (long)historyLength * 2, 32L, MaxPendingTransientCeiling );

		lock( _gate )
		{
			long seq = ++_seq;
			if( isTransient )
			{
				if( message.Status == StatusMessage.PROCESSING && !string.IsNullOrWhiteSpace( message.Message ) )
					_latestQueuedProcessingMessage = message.Message;
				while( _pendingTransient.Count >= transientCap )
					_pendingTransient.Dequeue();
				_pendingTransient.Enqueue( ( seq, message, true ) );
			}
			else
			{
				_pendingPriority.Enqueue( ( seq, message, false ) );
			}
		}
		return isTransient;
	}

	public void Clear()
	{
		lock( _gate )
		{
			_pendingPriority.Clear();
			_pendingTransient.Clear();
			_latestQueuedProcessingMessage = null;
		}
	}

	public bool Drain( string currentLatestProcessing, out LogDrainBatch batch, int incrementalStatusCap = IncrementalBatchCap )
	{
		string? latestFromQueue;
		lock( _gate )
		{
			if( _pendingPriority.Count == 0 && _pendingTransient.Count == 0 )
			{
				latestFromQueue = _latestQueuedProcessingMessage;
				_latestQueuedProcessingMessage = null;
				if( !string.IsNullOrWhiteSpace( latestFromQueue ) )
				{
					_batchStatus.Clear();
					_batchInfo.Clear();
					_batchError.Clear();
					_batchWarnings.Clear();
					_batchErrorsOnly.Clear();
					batch = new LogDrainBatch( _batchStatus, _batchInfo, _batchError, _batchWarnings, _batchErrorsOnly, latestFromQueue );
					return true;
				}
				batch = default;
				return false;
			}

			_drainPriority.Clear();
			int priorityStatusLimit = incrementalStatusCap > 0 ? incrementalStatusCap : int.MaxValue;
			int drainedNonTransientStatus = 0;
			while( _pendingPriority.TryPeek( out var entry ) )
			{
				if( entry.Msg.Status == StatusMessage.SUCCESS && drainedNonTransientStatus >= priorityStatusLimit )
					break;
				_pendingPriority.Dequeue();
				_drainPriority.Add( entry );
				if( entry.Msg.Status == StatusMessage.SUCCESS )
					drainedNonTransientStatus++;
			}

			_drainTransient.Clear();
			long seqCutoff = _pendingPriority.TryPeek( out var nextPendingPriority ) ? nextPendingPriority.Seq : long.MaxValue;
			while( _pendingTransient.TryPeek( out var entry ) && entry.Seq < seqCutoff )
			{
				_pendingTransient.Dequeue();
				_drainTransient.Add( entry );
			}

			latestFromQueue = _pendingTransient.Count == 0 ? _latestQueuedProcessingMessage : null;
			if( _pendingTransient.Count == 0 )
				_latestQueuedProcessingMessage = null;
		}

		string nextLatest = currentLatestProcessing;
		_statusScratch.Clear();
		_batchStatus.Clear();
		_batchInfo.Clear();
		_batchError.Clear();
		_batchWarnings.Clear();
		_batchErrorsOnly.Clear();

		int pi = 0;
		int ti = 0;
		while( pi < _drainPriority.Count || ti < _drainTransient.Count )
		{
			(long _, BasicStatusMessage message, bool isTransient) =
				ti >= _drainTransient.Count || ( pi < _drainPriority.Count && _drainPriority[ pi ].Seq <= _drainTransient[ ti ].Seq )
					? _drainPriority[ pi++ ]
					: _drainTransient[ ti++ ];

			switch( message.Status )
			{
				case StatusMessage.PROCESSING or StatusMessage.SUCCESS:
					_statusScratch.Add( (message, isTransient) );
					if( !string.IsNullOrWhiteSpace( message.Message ) )
						nextLatest = message.Message;
					break;
				case StatusMessage.WARNING:
					_batchError.Add( message );
					_batchWarnings.Add( message );
					break;
				case StatusMessage.ERROR:
					_batchError.Add( message );
					_batchErrorsOnly.Add( message );
					break;
				default:
					_batchInfo.Add( message );
					break;
			}
		}

		_drainPriority.Clear();
		_drainTransient.Clear();

		CoalesceStatusScratch( _statusScratch, _batchStatus, incrementalStatusCap );
		_statusScratch.Clear();

		if( !string.IsNullOrWhiteSpace( latestFromQueue ) && _batchStatus.Count == 0 )
			nextLatest = latestFromQueue;

		batch = new LogDrainBatch( _batchStatus, _batchInfo, _batchError, _batchWarnings, _batchErrorsOnly, nextLatest );
		return true;
	}

	public void ResetBatchScratch()
	{
		ResetList( _batchStatus );
		ResetList( _batchInfo );
		ResetList( _batchError );
		ResetList( _batchWarnings );
		ResetList( _batchErrorsOnly );
	}

	private static void CoalesceStatusScratch(
		List<(BasicStatusMessage Msg, bool IsTransient)> source,
		List<BasicStatusMessage> destination,
		int cap )
	{
		if( source.Count <= cap || cap <= 0 )
		{
			for( int i = 0; i < source.Count; i++ )
				destination.Add( source[ i ].Msg );
			return;
		}

		// Preserve every non-transient entry (e.g. SUCCESS, capped above at incrementalStatusCap)
		// and keep only the newest transient PROCESSING entries within the remaining incremental budget
		// so ObservableRingBuffer.AddRange stays <= cap and avoids Reset storms.
		int nonTransientCount = 0;
		for( int i = 0; i < source.Count; i++ )
		{
			if( !source[ i ].IsTransient )
				nonTransientCount++;
		}
		int transientBudget = Math.Max( 0, cap - nonTransientCount );
		int totalTransient = source.Count - nonTransientCount;
		int transientToSkip = Math.Max( 0, totalTransient - transientBudget );

		for( int i = 0; i < source.Count; i++ )
		{
			var (msg, isTransient) = source[ i ];
			if( isTransient && transientToSkip > 0 )
			{
				transientToSkip--;
				continue;
			}
			destination.Add( msg );
		}
	}

	private static void ResetList( List<BasicStatusMessage> batch )
	{
		batch.Clear();
		if( batch.Capacity > BatchListTrimThreshold )
			batch.TrimExcess();
	}
}
