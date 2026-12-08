using System.Diagnostics;

using HackPDM.Core.Odoo.Models;

namespace HackPDM.Core.Pdm;

/// <summary>Measures transfer throughput in Mbps strictly over active transfer windows.</summary>
public sealed class TransferRateTracker
{
	private const double RollingWindowSeconds = 8.0;
	private const double MinActiveDisplaySeconds = 0.05;

	private readonly Lock _gate = new();
	private readonly Func<long> _nowTicks;
	private readonly long _tickFrequency;
	private readonly Queue<(long ActiveTick, long Bytes)> _samples = [];
	private long _activeStartTick;
	private long _accumulatedActiveTicks;
	private long _windowBytes;
	private long _totalBytes;
	private bool _active;

	public TransferRateTracker() : this( Stopwatch.GetTimestamp, Stopwatch.Frequency ) { }

	internal TransferRateTracker( Func<long> nowTicks, long tickFrequency )
	{
		_nowTicks = nowTicks;
		_tickFrequency = Math.Max( 1, tickFrequency );
	}

	public bool IsActive
	{
		get
		{
			lock( _gate )
				return _active;
		}
	}

	public long TotalBytes
	{
		get
		{
			lock( _gate )
				return _totalBytes;
		}
	}

	public void Reset()
	{
		lock( _gate )
		{
			_samples.Clear();
			_activeStartTick = 0;
			_accumulatedActiveTicks = 0;
			_windowBytes = 0;
			_totalBytes = 0;
			_active = false;
		}
	}

	public void BeginTransfer()
	{
		lock( _gate )
		{
			if( _active )
				return;
			_activeStartTick = _nowTicks();
			_active = true;
		}
	}

	public void EndTransfer()
	{
		lock( _gate )
		{
			if( !_active )
				return;
			_accumulatedActiveTicks = ActiveTicksAt( _nowTicks() );
			_active = false;
		}
	}

	public void AddBytes( long bytes )
	{
		if( bytes <= 0 )
			return;
		lock( _gate )
		{
			long now = _nowTicks();
			if( !_active )
			{
				_activeStartTick = now;
				_active = true;
			}
			long activeTick = ActiveTicksAt( now );
			_totalBytes += bytes;
			_samples.Enqueue( ( activeTick, bytes ) );
			_windowBytes += bytes;
			PruneSamples( activeTick );
		}
	}

	public double CurrentMbps
	{
		get
		{
			lock( _gate )
			{
				if( _totalBytes <= 0 )
					return 0;
				long activeTicks = ActiveTicksAt( _nowTicks() );
				if( !_active )
					return _accumulatedActiveTicks <= 0
						? 0
						: BytesPerSecondToMbps( _totalBytes / ( (double)_accumulatedActiveTicks / _tickFrequency ) );

				PruneSamples( activeTicks );
				if( activeTicks >= (long)( RollingWindowSeconds * _tickFrequency ) )
					return _windowBytes > 0 ? BytesPerSecondToMbps( _windowBytes / RollingWindowSeconds ) : 0;

				double activeSeconds = (double)activeTicks / _tickFrequency;
				return activeSeconds < MinActiveDisplaySeconds ? 0 : BytesPerSecondToMbps( _totalBytes / activeSeconds );
			}
		}
	}

	public static double BytesPerSecondToMbps( double bytesPerSecond ) => bytesPerSecond * 8.0 / 1_000_000.0;

	public static string FormatMbps( double mbps ) => mbps switch
	{
		<= 0 => string.Empty,
		< 0.1 => "<0.1 Mbps",
		< 10 => $"{mbps:F2} Mbps",
		< 100 => $"{mbps:F1} Mbps",
		_ => $"{mbps:F0} Mbps",
	};

	private long ActiveTicksAt( long now )
		=> _accumulatedActiveTicks + ( _active && now > _activeStartTick ? now - _activeStartTick : 0 );

	private void PruneSamples( long activeTick )
	{
		long cutoff = activeTick - (long)( RollingWindowSeconds * _tickFrequency );
		while( _samples.Count > 0 && _samples.Peek().ActiveTick < cutoff )
			_windowBytes -= _samples.Dequeue().Bytes;
	}
}

/// <summary>Dynamically tunes batch byte budgets, file counts, and chunk sizes toward ~2s per RPC.</summary>
public sealed class TransferThrottle
{
	public const double TargetRpcSeconds = 2.0;
	public const int MaxAdaptiveBatchCount = 50;
	public const int MinAdaptiveBatchCount = 5;
	public const long InitialBatchBytes = 5L * 1024 * 1024;
	public const long MinBatchBytes = 512L * 1024;
	public const long MaxAdaptiveBatchBytes = 16L * 1024 * 1024;
	public const int MinChunkBytes = 512 * 1024;
	public const int MaxServerChunkBytes = 8 * 1024 * 1024;

	private const long OneGiB = 1024L * 1024 * 1024;
	private const long HalfGiB = 512L * 1024 * 1024;
	private const long MinBandwidthSampleBytes = 64L * 1024;
	private const double EwmaAlpha = 0.35;
	private const double MaxStepUpFactor = 1.6;
	private const double MaxStepDownFactor = 0.5;

	private readonly Lock _gate = new();
	private readonly int _maxCountCeiling;
	private readonly int _minCountFloor;
	private readonly long _maxBytesCeiling;
	private readonly Func<long> _effectiveRamBatchBytes;
	private long _currentBatchBytes;
	private int _currentBatchCount;
	private double _ewmaBytesPerSecond;
	private double _ewmaFilesPerSecond;

	public TransferThrottle(
		int maxBatchCount = MaxAdaptiveBatchCount,
		long? maxBatchBytesCeiling = null,
		Func<long>? effectiveRamBatchBytes = null )
	{
		_maxCountCeiling = Math.Clamp(
			maxBatchCount <= 0 ? MaxAdaptiveBatchCount : maxBatchCount, 1, MaxAdaptiveBatchCount );
		_minCountFloor = Math.Min( MinAdaptiveBatchCount, _maxCountCeiling );
		_maxBytesCeiling = maxBatchBytesCeiling is > 0
			? Math.Clamp( maxBatchBytesCeiling.Value, MinBatchBytes, MaxAdaptiveBatchBytes )
			: MaxAdaptiveBatchBytes;
		_effectiveRamBatchBytes = effectiveRamBatchBytes ?? ( () => EffectiveBatchBytes( _maxBytesCeiling ) );
		_currentBatchCount = _maxCountCeiling;
		_currentBatchBytes = Math.Clamp( InitialBatchBytes, MinBatchBytes, CurrentMaxBytesCap() );
	}

	public long CurrentBatchBytes
	{
		get
		{
			long cap = CurrentMaxBytesCap();
			lock( _gate )
				return Math.Clamp( _currentBatchBytes, MinBatchBytes, cap );
		}
	}

	public int CurrentBatchCount
	{
		get
		{
			lock( _gate )
				return _currentBatchCount;
		}
	}

	public int GetChunkBytes( int? explicitChunkLimit = null )
	{
		int ceiling = (int)Math.Max( MinChunkBytes, Math.Min( MaxServerChunkBytes, CurrentMaxBytesCap() ) );
		int target;
		lock( _gate )
			target = (int)Math.Clamp( _currentBatchBytes, MinChunkBytes, ceiling );
		return explicitChunkLimit is int limit and > 0 ? Math.Min( target, limit ) : target;
	}

	public void RecordRpcSample( long bytes, int fileCount, TimeSpan elapsed )
	{
		if( bytes <= 0 && fileCount <= 0 )
			return;
		double seconds = Math.Max( elapsed.TotalSeconds, 0.01 );
		long maxBytesCap = CurrentMaxBytesCap();

		lock( _gate )
		{
			bool countDominated = fileCount >= _minCountFloor
				&& fileCount >= Math.Max( 1, _currentBatchCount - 2 )
				&& bytes < _currentBatchBytes / 2;
			if( countDominated )
			{
				_ewmaFilesPerSecond = BlendEwma( _ewmaFilesPerSecond, fileCount / seconds );
				int minStep = Math.Max( _minCountFloor, (int)Math.Floor( _currentBatchCount * MaxStepDownFactor ) );
				int upStep = Math.Max( _currentBatchCount + 1, (int)Math.Ceiling( _currentBatchCount * MaxStepUpFactor ) );
				int maxStep = Math.Min( _maxCountCeiling, upStep );
				_currentBatchCount = Math.Clamp( (int)Math.Round( _ewmaFilesPerSecond * TargetRpcSeconds ), minStep, maxStep );
				return;
			}
			if( bytes < MinBandwidthSampleBytes )
				return;

			_ewmaBytesPerSecond = BlendEwma( _ewmaBytesPerSecond, bytes / seconds );
			long stepDown = Math.Max( MinBatchBytes, (long)( _currentBatchBytes * MaxStepDownFactor ) );
			long stepUp = Math.Min( maxBytesCap, (long)( _currentBatchBytes * MaxStepUpFactor ) );
			long targetBytes = (long)Math.Round( _ewmaBytesPerSecond * TargetRpcSeconds );
			_currentBatchBytes = Math.Clamp( targetBytes, Math.Min( stepDown, maxBytesCap ), Math.Max( MinBatchBytes, stepUp ) );
		}
	}

	public static int GetMemoryPressureTier()
	{
		GCMemoryInfo mem = GC.GetGCMemoryInfo();
		long total = mem.TotalAvailableMemoryBytes;
		if( total <= 0 )
			return 0;
		long free = Math.Max( 0, total - mem.MemoryLoadBytes );
		double loadRatio = (double)mem.MemoryLoadBytes / total;
		if( free < HalfGiB || ( loadRatio >= 0.92 && free < 2 * OneGiB ) )
			return 3;
		if( free < OneGiB || ( loadRatio >= 0.88 && free < 3 * OneGiB ) )
			return 2;
		return free < 2 * OneGiB ? 1 : 0;
	}

	public static long EffectiveBatchBytes( long? requestedMaxBytes = null )
	{
		long cap = requestedMaxBytes ?? MaxAdaptiveBatchBytes;
		long ramCap = GetMemoryPressureTier() switch
		{
			3 => 2L * 1024 * 1024,
			2 => 4L * 1024 * 1024,
			1 => 8L * 1024 * 1024,
			_ => cap,
		};
		return Math.Min( cap, ramCap );
	}

	public static int EffectiveConcurrency( int requestedConcurrency )
	{
		int capped = Math.Max( 1, requestedConcurrency );
		return GetMemoryPressureTier() switch
		{
			3 => 1,
			2 => Math.Min( capped, 2 ),
			_ => capped,
		};
	}

	public static bool IsMemoryPressureHigh() => GetMemoryPressureTier() >= 3;

	private long CurrentMaxBytesCap() => Math.Clamp( _effectiveRamBatchBytes(), MinBatchBytes, _maxBytesCeiling );

	private static double BlendEwma( double current, double sample )
		=> current <= 0 ? sample : current * ( 1.0 - EwmaAlpha ) + sample * EwmaAlpha;
}

/// <summary>Interleaves large (>4 MiB) files with medium and small inline batches sliced on demand.</summary>
internal sealed class InterleavedDownloadQueue
{
	private readonly Lock _gate = new();
	private readonly List<HpVersion> _largeDescending = [];
	private readonly List<HpVersion> _inlineAscending = [];
	private int _largeIndex;
	private int _inlineSmallIndex;
	private int _inlineLargeIndex;
	private int _turn;

	public InterleavedDownloadQueue( IEnumerable<HpVersion> versions )
	{
		foreach( HpVersion v in versions )
			( ContentTransfer.IsLarge( v.file_size ) ? _largeDescending : _inlineAscending ).Add( v );
		_largeDescending.Sort( static ( a, b ) => CompareBySize( a, b, sizeDescending: true ) );
		_inlineAscending.Sort( static ( a, b ) => CompareBySize( a, b, sizeDescending: false ) );
		_inlineLargeIndex = _inlineAscending.Count - 1;
	}

	public bool TryDequeue( TransferThrottle controller, out List<HpVersion> batch, out bool isLarge )
	{
		int maxCount = controller.CurrentBatchCount;
		long byteBudget = controller.CurrentBatchBytes;
		lock( _gate )
		{
			for( int attempt = 0; attempt < 3; attempt++ )
			{
				int slot = _turn;
				_turn = ( _turn + 1 ) % 3;
				if( slot == 0 && _largeIndex < _largeDescending.Count )
				{
					batch = [ _largeDescending[ _largeIndex++ ] ];
					isLarge = true;
					return true;
				}
				if( slot is 1 or 2 && _inlineSmallIndex <= _inlineLargeIndex )
				{
					batch = TakeInlineBatchLocked( maxCount, byteBudget, fromLargeEnd: slot == 1 );
					isLarge = false;
					return true;
				}
			}
			batch = [];
			isLarge = false;
			return false;
		}
	}

	private static int CompareBySize( HpVersion first, HpVersion second, bool sizeDescending )
	{
		int sizeCmp = ( first.file_size ?? 0 ).CompareTo( second.file_size ?? 0 );
		return sizeCmp != 0
			? ( sizeDescending ? -sizeCmp : sizeCmp )
			: ( first.id ?? 0 ).CompareTo( second.id ?? 0 );
	}

	private List<HpVersion> TakeInlineBatchLocked( int maxCount, long byteBudget, bool fromLargeEnd )
	{
		List<HpVersion> batch = [];
		long bytes = 0;
		while( _inlineSmallIndex <= _inlineLargeIndex && batch.Count < maxCount )
		{
			HpVersion next = _inlineAscending[ fromLargeEnd ? _inlineLargeIndex : _inlineSmallIndex ];
			long size = Math.Max( 0, (long)( next.file_size ?? 0 ) );
			if( batch.Count > 0 && bytes + size > byteBudget )
				break;
			batch.Add( next );
			bytes += size;
			if( fromLargeEnd )
				_inlineLargeIndex--;
			else
				_inlineSmallIndex++;
		}
		return batch;
	}
}
