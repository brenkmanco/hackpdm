using HackPDM.FileManager;

namespace HackPDM.Tests.Core;

public sealed class CollectionBatchCoordinatorTests
{
	[Fact]
	public void MutationEpoch_AdvancesMonotonicallyAndDetectsSuperseding()
	{
		MutationEpoch epoch = new();
		long initial = epoch.Current;
		Assert.True( epoch.IsCurrent( initial ) );

		long first = epoch.Advance();
		Assert.True( first > initial );
		Assert.False( epoch.IsCurrent( initial ) );
		Assert.True( epoch.IsCurrent( first ) );

		long second = epoch.Advance();
		Assert.True( second > first );
		Assert.False( epoch.IsCurrent( first ) );
		Assert.True( epoch.IsCurrent( second ) );
	}

	[Fact]
	public void MutationEpoch_ConcurrentAdvancesRemainUnique()
	{
		MutationEpoch epoch = new();
		long[] values = new long[ 128 ];

		Parallel.For( 0, values.Length, i => values[ i ] = epoch.Advance() );

		Assert.Equal( values.Length, values.Distinct().Count() );
		Assert.True( epoch.IsCurrent( values.Max() ) );
	}

	[Fact]
	public void SuppressionCounter_OverlappingOutOfOrderAndDoubleDispose_EmitSingleCausalPair()
	{
		List<bool> transitions = [];
		SuppressionCounter counter = new( transitions.Add );

		IDisposable scopeA = counter.Enter();
		Assert.True( counter.IsSuppressed );
		Assert.Equal( 1, counter.Depth );
		Assert.Equal( [ true ], transitions );

		IDisposable scopeB = counter.Enter();
		Assert.True( counter.IsSuppressed );
		Assert.Equal( 2, counter.Depth );
		Assert.Equal( [ true ], transitions );

		// Dispose outer scope first, then double-dispose it: inner scope must remain active.
		scopeA.Dispose();
		scopeA.Dispose();
		Assert.True( counter.IsSuppressed );
		Assert.Equal( 1, counter.Depth );
		Assert.Equal( [ true ], transitions );

		// Dispose inner scope twice: depth clamps at zero and emits exactly one false.
		scopeB.Dispose();
		scopeB.Dispose();
		Assert.False( counter.IsSuppressed );
		Assert.Equal( 0, counter.Depth );
		Assert.Equal( [ true, false ], transitions );
	}

	[Fact]
	public void SuppressionCounter_BeginEndBridge_ClampsAtZeroAndTransitionsCleanly()
	{
		List<bool> transitions = [];
		SuppressionCounter counter = new( transitions.Add );

		counter.End();
		Assert.False( counter.IsSuppressed );
		Assert.Equal( 0, counter.Depth );
		Assert.Empty( transitions );

		counter.Begin();
		counter.Begin();
		counter.End();
		Assert.True( counter.IsSuppressed );
		Assert.Equal( 1, counter.Depth );
		Assert.Equal( [ true ], transitions );

		counter.End();
		counter.End();
		Assert.False( counter.IsSuppressed );
		Assert.Equal( 0, counter.Depth );
		Assert.Equal( [ true, false ], transitions );
	}

	[Fact]
	public void SuppressionCounter_ReEntrantCallback_PreservesCausalOrderWithoutDeadlock()
	{
		List<bool> transitions = [];
		SuppressionCounter? counter = null;
		bool reentered = false;
		counter = new SuppressionCounter( active => {
			transitions.Add( active );
			if( active && !reentered ) {
				reentered = true;
				using IDisposable nested = counter!.Enter();
				Assert.True( counter.IsSuppressed );
				Assert.Equal( 2, counter.Depth );
			}
		} );

		using( counter.Enter() ) {
			Assert.True( reentered );
			Assert.True( counter.IsSuppressed );
			Assert.Equal( 1, counter.Depth );
		}

		Assert.False( counter.IsSuppressed );
		Assert.Equal( 0, counter.Depth );
		Assert.Equal( [ true, false ], transitions );
	}

	[Fact]
	public void SuppressionCounter_ThrowingCallback_AllowsSubsequentNotifications()
	{
		int calls = 0;
		List<bool> observed = [];
		SuppressionCounter counter = new( active => {
			calls++;
			if( calls == 1 ) {
				throw new InvalidOperationException( "boom" );
			}
			observed.Add( active );
		} );

		Assert.Throws<InvalidOperationException>( () => counter.Begin() );
		counter.End();
		Assert.False( counter.IsSuppressed );
		Assert.Equal( [ false ], observed );
	}

	[Fact]
	public async Task InterleavedSortLoadAndGrouping_EpochAndSuppressionPreventClobberAndStaleWrites()
	{
		MutationEpoch loadEpoch = new();
		MutationEpoch applyEpoch = new();
		MutationEpoch flatEpoch = new();
		List<bool> liveBatchEvents = [];
		SuppressionCounter liveBatchSuppression = new( liveBatchEvents.Add );
		List<string> canonical = [ "a", "b", "c", "d", "e", "f" ];
		List<string> entries = [];
		List<string> flat = [];
		bool groupingEnabled = false;

		TaskCompletionSource sortAYield = new( TaskCreationOptions.RunContinuationsAsynchronously );
		TaskCompletionSource sortAResume = new( TaskCreationOptions.RunContinuationsAsynchronously );
		TaskCompletionSource sortBYield = new( TaskCreationOptions.RunContinuationsAsynchronously );
		TaskCompletionSource sortBResume = new( TaskCreationOptions.RunContinuationsAsynchronously );
		TaskCompletionSource flatYield = new( TaskCreationOptions.RunContinuationsAsynchronously );
		TaskCompletionSource flatResume = new( TaskCreationOptions.RunContinuationsAsynchronously );

		async Task<bool> RunSliceAsync(
			List<string> rows,
			long expectedLoad,
			long expectedApply,
			long expectedFlat,
			TaskCompletionSource onYield,
			TaskCompletionSource resume )
		{
			entries = [ .. rows.GetRange( 0, 2 ) ];
			if( !groupingEnabled && flatEpoch.IsCurrent( expectedFlat ) )
				flat = [ .. rows.GetRange( 0, 2 ) ];
			onYield.TrySetResult();
			await resume.Task;

			if( !loadEpoch.IsCurrent( expectedLoad ) || !applyEpoch.IsCurrent( expectedApply ) )
				return false;
			for( int i = 2; i < rows.Count; i++ ) {
				entries.Add( rows[ i ] );
				if( !groupingEnabled && flatEpoch.IsCurrent( expectedFlat ) )
					flat.Add( rows[ i ] );
			}
			return true;
		}

		long load1 = loadEpoch.Advance();

		Task<bool> sortA = Task.Run( async () => {
			using IDisposable suppression = liveBatchSuppression.Enter();
			long myApply = applyEpoch.Advance();
			long myFlat = flatEpoch.Advance();
			return await RunSliceAsync( [ "f", "e", "d", "c", "b", "a" ], load1, myApply, myFlat, sortAYield, sortAResume );
		} );
		await sortAYield.Task;
		Assert.True( liveBatchSuppression.IsSuppressed );

		Task<bool> sortB = Task.Run( async () => {
			using IDisposable suppression = liveBatchSuppression.Enter();
			long myApply = applyEpoch.Advance();
			long myFlat = flatEpoch.Advance();
			return await RunSliceAsync( [ "a", "b", "c", "d", "e", "f" ], load1, myApply, myFlat, sortBYield, sortBResume );
		} );
		await sortBYield.Task;
		Assert.Equal( 2, liveBatchSuppression.Depth );

		sortAResume.SetResult();
		Assert.False( await sortA );
		Assert.True( liveBatchSuppression.IsSuppressed );
		Assert.Equal( 1, liveBatchSuppression.Depth );
		Assert.Equal( [ true ], liveBatchEvents );

		groupingEnabled = true;
		flatEpoch.Advance();
		flat.Clear();
		groupingEnabled = false;
		SuppressionCounter flatSyncSuppression = new();
		Task<bool> flatSync = Task.Run( async () => {
			using IDisposable suppression = flatSyncSuppression.Enter();
			long myFlat = flatEpoch.Advance();
			List<string> snapshot = [ .. canonical ];
			flat = [ .. snapshot.GetRange( 0, 2 ) ];
			flatYield.TrySetResult();
			await flatResume.Task;
			if( groupingEnabled || !flatEpoch.IsCurrent( myFlat ) )
				return false;
			for( int i = 2; i < snapshot.Count; i++ )
				flat.Add( snapshot[ i ] );
			return true;
		} );
		await flatYield.Task;

		sortBResume.SetResult();
		Assert.True( await sortB );
		Assert.False( liveBatchSuppression.IsSuppressed );
		Assert.Equal( [ true, false ], liveBatchEvents );
		Assert.Equal( [ "a", "b", "c", "d", "e", "f" ], entries );
		Assert.Equal( [ "a", "b" ], flat );

		flatResume.SetResult();
		Assert.True( await flatSync );
		Assert.False( flatSyncSuppression.IsSuppressed );
		Assert.Equal( canonical, flat );

		long load2 = loadEpoch.Advance();
		Assert.False( loadEpoch.IsCurrent( load1 ) );
		Assert.True( loadEpoch.IsCurrent( load2 ) );
		applyEpoch.Advance();
		flatEpoch.Advance();
		canonical = [];
		entries.Clear();
		if( !groupingEnabled )
			flat.Clear();
		Assert.Empty( entries );
		Assert.Empty( flat );
	}
}
