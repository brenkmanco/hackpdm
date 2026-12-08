namespace HackPDM.Tests.Core;

public sealed class AdaptiveTransferTests
{
	private const long KiB = 1024;
	private const long MiB = 1024 * 1024;

	private static HpVersion Version( int id, long size ) => new() { id = id, name = $"file_{id}.sldprt", file_size = (int)size };

	private static TransferThrottle Throttle( int maxBatch = 50, Func<long>? ramBytes = null )
		=> new( maxBatchCount: maxBatch, effectiveRamBatchBytes: ramBytes ?? ( static () => 16 * MiB ) );

	[Fact]
	public void Controller_StartsAtAtMost50FilesAnd5MiB()
	{
		TransferThrottle controller = Throttle( maxBatch: 100 );
		Assert.Equal( 50, controller.CurrentBatchCount );
		Assert.Equal( 5 * MiB, controller.CurrentBatchBytes );
		Assert.Equal( 5 * MiB, controller.GetChunkBytes() );
	}

	[Fact]
	public void Controller_ScalesUpOnFastRpcs_AndCapsChunksAtServerLimit()
	{
		TransferThrottle controller = Throttle();
		for( int i = 0; i < 4; i++ )
			controller.RecordRpcSample( 5 * MiB, fileCount: 3, TimeSpan.FromMilliseconds( 250 ) );

		Assert.Equal( 16 * MiB, controller.CurrentBatchBytes );
		Assert.Equal( TransferThrottle.MaxServerChunkBytes, controller.GetChunkBytes() );
		Assert.Equal( 100 * 1024, controller.GetChunkBytes( explicitChunkLimit: 100 * 1024 ) );
	}

	[Fact]
	public void Controller_ScalesDownBothBatchesAndChunksOnSlowRpcs()
	{
		TransferThrottle controller = Throttle();
		for( int i = 0; i < 4; i++ )
			controller.RecordRpcSample( 5 * MiB, fileCount: 2, TimeSpan.FromSeconds( 10 ) );

		Assert.InRange( controller.CurrentBatchBytes, 800 * KiB, 1400 * KiB );
		Assert.Equal( controller.CurrentBatchBytes, controller.GetChunkBytes() );
	}

	[Fact]
	public void Controller_SmallFileCountBoundSlowdown_ReducesBatchCountWithoutPoisoningChunkSize()
	{
		TransferThrottle controller = Throttle();
		controller.RecordRpcSample( 5 * MiB, fileCount: 2, TimeSpan.FromSeconds( 1.25 ) );
		long bytesBefore = controller.CurrentBatchBytes;
		Assert.True( bytesBefore > 5 * MiB );

		controller.RecordRpcSample( 50 * 10 * KiB, fileCount: 50, TimeSpan.FromSeconds( 6 ) );
		Assert.True( controller.CurrentBatchCount < 50 );
		Assert.Equal( bytesBefore, controller.CurrentBatchBytes );
	}

	[Fact]
	public void Controller_RespectsLiveRamPressureCeiling()
	{
		long simulatedRamCap = 16 * MiB;
		TransferThrottle controller = Throttle( ramBytes: () => simulatedRamCap );
		for( int i = 0; i < 4; i++ )
			controller.RecordRpcSample( 5 * MiB, fileCount: 2, TimeSpan.FromMilliseconds( 200 ) );
		Assert.Equal( 16 * MiB, controller.CurrentBatchBytes );

		simulatedRamCap = 2 * MiB;
		Assert.Equal( 2 * MiB, controller.CurrentBatchBytes );
		Assert.Equal( 2 * MiB, controller.GetChunkBytes() );
	}

	[Fact]
	public void InterleavedQueue_InterleavesLargeMediumAndSmallFiles_AndAdaptsMidRun()
	{
		List<HpVersion> versions =
		[
			Version( 1, 20 * MiB ), Version( 2, 10 * MiB ),
			Version( 3, 3 * MiB ), Version( 4, 2 * MiB ), Version( 5, 1500 * KiB ),
			Version( 6, 50 * KiB ), Version( 7, 50 * KiB ), Version( 8, 50 * KiB ),
		];
		TransferThrottle controller = Throttle();
		InterleavedDownloadQueue queue = new( versions );

		Assert.True( queue.TryDequeue( controller, out var b1, out bool large1 ) );
		Assert.True( large1 );
		Assert.Equal( [ 1 ], b1.Select( v => v.id!.Value ) );

		Assert.True( queue.TryDequeue( controller, out var b2, out bool large2 ) );
		Assert.False( large2 );
		Assert.Equal( [ 3, 4 ], b2.Select( v => v.id!.Value ) );

		Assert.True( queue.TryDequeue( controller, out var b3, out bool large3 ) );
		Assert.False( large3 );
		Assert.Equal( [ 6, 7, 8 ], b3.Select( v => v.id!.Value ).Intersect( [ 6, 7, 8 ] ).Order() );

		Assert.True( queue.TryDequeue( controller, out var b4, out bool large4 ) );
		Assert.True( large4 );
		Assert.Equal( [ 2 ], b4.Select( v => v.id!.Value ) );

		HashSet<int> dispatched = [ .. b1.Concat( b2 ).Concat( b3 ).Concat( b4 ).Select( v => v.id!.Value ) ];
		while( queue.TryDequeue( controller, out var extra, out _ ) )
			Assert.All( extra, v => Assert.True( dispatched.Add( v.id!.Value ) ) );
		Assert.Equal( versions.Count, dispatched.Count );
	}

	[Fact]
	public void TransferRateTracker_ExcludesSkipCheckDurationAndLocksFinalMbps()
	{
		long clockMs = 0;
		TransferRateTracker tracker = new( () => clockMs, 1000 );

		clockMs = 15_000;
		Assert.Equal( 0, tracker.CurrentMbps );

		tracker.BeginTransfer();
		clockMs = 17_000;
		tracker.AddBytes( 5_000_000 );
		Assert.Equal( 20.0, tracker.CurrentMbps, precision: 2 );

		clockMs = 19_000;
		tracker.AddBytes( 10_000_000 );
		Assert.Equal( 30.0, tracker.CurrentMbps, precision: 2 );

		tracker.EndTransfer();
		clockMs = 49_000;
		Assert.Equal( 30.0, tracker.CurrentMbps, precision: 2 );
	}
}
