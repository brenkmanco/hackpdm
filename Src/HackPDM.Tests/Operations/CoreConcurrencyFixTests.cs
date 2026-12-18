using System.Collections;
using System.Collections.Specialized;

namespace HackPDM.Tests.Operations;

[Collection( SharedStateCollection.Name )]
public sealed class CoreConcurrencyFixTests
{
	private static EntryListResult MakeEntries( int count, string prefix )
	{
		List<EntryRow> rows = new( count );
		for( int i = 0; i < count; i++ ) {
			rows.Add( new EntryRow { Id = i + 1, Name = $"{prefix}_{i}.sldprt" } );
		}
		return new EntryListResult( rows, count, 0, count );
	}

	// #9: RememberEntries checks stale version atomically inside _cacheLock so concurrent invalidations are never lost.
	[Fact]
	public void FileManagerState_RememberEntries_WithStaleVersionMismatch_PreservesConcurrentInvalidation()
	{
		FileManagerState state = new();
		EntryListResult initial = MakeEntries( 2, "initial" );
		state.RememberEntries( @"root\Parts", includeDeleted: false, initial );
		Assert.True( state.TryGetEntries( @"root\Parts", includeDeleted: false, out _ ) );

		int versionBeforeFetch = state.StaleVersion;
		state.MarkStale( FileManagerRefresh.Entries );
		Assert.NotEqual( versionBeforeFetch, state.StaleVersion );

		EntryListResult staleFetch = MakeEntries( 3, "stale_fetch" );
		state.RememberEntries( @"root\Parts", includeDeleted: false, staleFetch, versionBeforeFetch );

		Assert.True( ( state.Stale & FileManagerRefresh.Entries ) != 0 );
		Assert.False( state.TryGetEntries( @"root\Parts", includeDeleted: false, out _ ) );
		Assert.True( state.TryGetCachedEntries( @"root\Parts", includeDeleted: false, out EntryListResult? cached, out bool isStale ) );
		Assert.Same( staleFetch, cached );
		Assert.True( isStale );

		EntryListResult freshFetch = MakeEntries( 4, "fresh_fetch" );
		state.RememberEntries( @"root\Parts", includeDeleted: false, freshFetch, state.StaleVersion );
		Assert.Equal( FileManagerRefresh.None, state.Stale );
		Assert.True( state.TryGetEntries( @"root\Parts", includeDeleted: false, out EntryListResult? fresh ) );
		Assert.Same( freshFetch, fresh );
	}

	// #9: Concurrent MarkStale / RememberEntries / TreeRefreshed / SavedGraph / SelectedPath / LivePages mutations do not lose bits or corrupt state.
	[Fact]
	public async Task FileManagerState_ConcurrentStaleAndTreeMutations_PreserveBitsAndRespectTreeLock()
	{
		FileManagerState state = new();
		state.MarkStale( FileManagerRefresh.Tree );

		const int iterations = 250;
		using Barrier barrier = new( 3 );
		Task entriesWriter = Task.Run( () => {
			barrier.SignalAndWait( TestKit.Timeout );
			for( int i = 0; i < iterations; i++ ) {
				state.RememberEntries( @"root\Parts", includeDeleted: false, MakeEntries( 1, $"r{i}" ) );
			}
		} );
		Task staleMarker = Task.Run( () => {
			barrier.SignalAndWait( TestKit.Timeout );
			for( int i = 0; i < iterations; i++ ) {
				state.MarkStale( FileManagerRefresh.Tree );
			}
		} );
		Task metadataMutator = Task.Run( () => {
			barrier.SignalAndWait( TestKit.Timeout );
			for( int i = 0; i < iterations; i++ ) {
				state.SelectedPath = i % 2 == 0 ? @"root\Parts" : null;
				state.LivePages = i % 2;
				state.SavedGraph = new GraphViewSnapshot( GraphDirection.Children, [ 1 ], [], @"root\Parts", null );
			}
		} );

		await Task.WhenAll( entriesWriter, staleMarker, metadataMutator ).Wait5s();
		Assert.True( ( state.Stale & FileManagerRefresh.Tree ) != 0 );

		// TreeRefreshed and Reset must serialize Tree writes behind TreeLock.
		DirectoryNode original = new( "root", 1 );
		DirectoryNode replacement = new( "root", 2 );
		state.TreeRefreshed( original );
		Assert.Same( original, state.Tree );

		using ManualResetEventSlim refreshStarted = new( false );
		using ManualResetEventSlim refreshFinished = new( false );
		Task refreshTask;
		lock( state.TreeLock ) {
			refreshTask = Task.Run( () => {
				refreshStarted.Set();
				state.TreeRefreshed( replacement );
				refreshFinished.Set();
			} );
			Assert.True( refreshStarted.Wait( TestKit.Timeout ) );
			Assert.Same( original, state.Tree );
			Assert.False( refreshFinished.IsSet );
		}
		await refreshTask.Wait5s();
		Assert.Same( replacement, state.Tree );

		using ManualResetEventSlim resetStarted = new( false );
		using ManualResetEventSlim resetFinished = new( false );
		Task resetTask;
		lock( state.TreeLock ) {
			resetTask = Task.Run( () => {
				resetStarted.Set();
				state.Reset();
				resetFinished.Set();
			} );
			Assert.True( resetStarted.Wait( TestKit.Timeout ) );
			Assert.Same( replacement, state.Tree );
			Assert.False( resetFinished.IsSet );
		}
		await resetTask.Wait5s();
		Assert.Null( state.Tree );
		Assert.Equal( FileManagerRefresh.None, state.Stale );
		Assert.Null( state.SavedGraph );
	}

	// #10: Subscriber exceptions in Flush (Changed) and EndBurst/Add (Overflowed) are caught and logged without crashing or blocking sibling subscribers.
	[Fact]
	public async Task LocalFileWatcher_SubscriberExceptions_DoNotCrashOrBlockSiblingSubscribers()
	{
		using TempDir dir = new( "watcher-ex" );
		using LocalFileWatcher watcher = new();

		using ManualResetEventSlim firstDelivered = new( false );
		using ManualResetEventSlim secondDelivered = new( false );
		using ManualResetEventSlim firstOverflowDelivered = new( false );
		using ManualResetEventSlim secondOverflowDelivered = new( false );
		string file1 = dir.Combine( "first.txt" );
		string file2 = dir.Combine( "second.txt" );
		int changedCallsAfterThrow = 0;
		int overflowCallsAfterThrow = 0;

		watcher.Changed += _ => throw new InvalidOperationException( "simulated Changed failure" );
		watcher.Changed += batch => {
			if( batch.Any( c => string.Equals( c.FullPath, file1, PwaPaths.PathComparison ) ) ) {
				Interlocked.Increment( ref changedCallsAfterThrow );
				firstDelivered.Set();
			}
			if( batch.Any( c => string.Equals( c.FullPath, file2, PwaPaths.PathComparison ) ) ) {
				Interlocked.Increment( ref changedCallsAfterThrow );
				secondDelivered.Set();
			}
		};
		watcher.Overflowed += () => throw new InvalidOperationException( "simulated Overflowed failure" );
		watcher.Overflowed += () => {
			int count = Interlocked.Increment( ref overflowCallsAfterThrow );
			if( count == 1 ) {
				firstOverflowDelivered.Set();
			} else if( count >= 2 ) {
				secondOverflowDelivered.Set();
			}
		};

		watcher.Watch( dir.Path );
		await File.WriteAllTextAsync( file1, "one" );
		Assert.True( firstDelivered.Wait( TestKit.Timeout ) );

		// Watcher timer continues dispatching subsequent batches after a subscriber throws.
		await File.WriteAllTextAsync( file2, "two" );
		Assert.True( secondDelivered.Wait( TestKit.Timeout ) );
		Assert.True( Volatile.Read( ref changedCallsAfterThrow ) >= 2 );

		// Exceed MaxPendingChanges quickly in parallel to enter burst mode (immediate overflow #1),
		// then write another file while in burst mode so EndBurst() emits trailing overflow #2.
		Parallel.For( 0, LocalFileWatcher.MaxPendingChanges + 120, i => {
			using FileStream fs = File.Create( dir.Combine( $"burst_{i:D3}.txt" ) );
		} );
		Assert.True( firstOverflowDelivered.Wait( TestKit.Timeout ) );

		await File.WriteAllTextAsync( dir.Combine( "during_burst.txt" ), "trailing" );
		Assert.True( secondOverflowDelivered.Wait( TestKit.Timeout ) );
		Assert.True( Volatile.Read( ref overflowCallsAfterThrow ) >= 2 );
	}

	// #10: Dispose synchronizes with _flushDispatchLock so in-flight callbacks finish before Dispose returns and no events fire afterward.
	[Fact]
	public async Task LocalFileWatcher_Dispose_WaitsForInFlightFlush_AndBlocksPostDisposeEvents()
	{
		using TempDir dir = new( "watcher-dispose" );
		LocalFileWatcher watcher = new();
		try {
			using ManualResetEventSlim callbackEntered = new( false );
			using ManualResetEventSlim allowCallbackExit = new( false );
			int sequence = 0;
			int callbackExitSeq = 0;
			int disposeReturnSeq = 0;
			int callbackCount = 0;

			watcher.Changed += _ => {
				if( Interlocked.Increment( ref callbackCount ) == 1 ) {
					callbackEntered.Set();
					Assert.True( allowCallbackExit.Wait( TestKit.Timeout ) );
					Volatile.Write( ref callbackExitSeq, Interlocked.Increment( ref sequence ) );
				}
			};

			watcher.Watch( dir.Path );
			await File.WriteAllTextAsync( dir.Combine( "trigger.txt" ), "hello" );
			Assert.True( callbackEntered.Wait( TestKit.Timeout ) );

			using ManualResetEventSlim disposeStarted = new( false );
			Task disposeTask = Task.Run( () => {
				disposeStarted.Set();
				watcher.Dispose();
				Volatile.Write( ref disposeReturnSeq, Interlocked.Increment( ref sequence ) );
			} );

			Assert.True( disposeStarted.Wait( TestKit.Timeout ) );
			Assert.Equal( 0, Volatile.Read( ref disposeReturnSeq ) );

			allowCallbackExit.Set();
			await disposeTask.Wait5s();

			Assert.True( Volatile.Read( ref callbackExitSeq ) > 0 );
			Assert.True( Volatile.Read( ref disposeReturnSeq ) > Volatile.Read( ref callbackExitSeq ) );
			Assert.Equal( 1, Volatile.Read( ref callbackCount ) );

			// Post-dispose writes and idempotent re-dispose must not throw or dispatch.
			await File.WriteAllTextAsync( dir.Combine( "after-dispose.txt" ), "ignored" );
			watcher.Dispose();
			await watcher.DisposeAsync();
			Assert.Equal( 1, Volatile.Read( ref callbackCount ) );
		} finally {
			watcher.Dispose();
		}
	}

	// #10: Owned bounded folder-scan worker drains and cancels cleanly via DisposeAsync.
	[Fact]
	public async Task LocalFileWatcher_DisposeAsync_CancelsAndDrainsFolderScanWorkerCleanly()
	{
		using TempDir dir = new( "watcher-scan-drain" );
		await using LocalFileWatcher watcher = new();
		using ManualResetEventSlim nestedObserved = new( false );

		watcher.Changed += batch => {
			if( batch.Any( static c => c.FullPath.EndsWith( "leaf.txt", StringComparison.OrdinalIgnoreCase ) ) ) {
				nestedObserved.Set();
			}
		};

		watcher.Watch( dir.Path );
		string subDir = Directory.CreateDirectory( Path.Combine( dir.Path, "SubA", "SubB" ) ).FullName;
		await File.WriteAllTextAsync( Path.Combine( subDir, "leaf.txt" ), "payload" );
		Assert.True( nestedObserved.Wait( TestKit.Timeout ) );

		// Queue another folder creation and immediately DisposeAsync to verify clean worker cancellation & teardown.
		string secondSub = Directory.CreateDirectory( Path.Combine( dir.Path, "SubC" ) ).FullName;
		await File.WriteAllTextAsync( Path.Combine( secondSub, "more.txt" ), "payload2" );

		await watcher.DisposeAsync().AsTask().Wait5s();
		await watcher.DisposeAsync().AsTask().Wait5s();
	}

	// #11: DownloadCheckpointTracker.CompleteAsync drains its background flush worker before returning.
	[Fact]
	public async Task DownloadCheckpointTracker_CompleteAsync_DrainsBackgroundFlushWorker()
	{
		using TempDir dir = new( "checkpoint-drain" );
		OpDownloadResume store = new( dir.Combine( "resume.json" ) );
		int[] versionIds = [ .. Enumerable.Range( 1, 30 ) ];
		DownloadResumeState initial = new()
		{
			AccountKey = "https://odoo|db|alice|vault",
			VaultPath = dir.Path,
			OperationKind = DownloadResumeKind.DownloadVersions,
			Label = "Download Versions",
			TotalCount = versionIds.Length,
			RemainingVersionIds = versionIds,
		};

		DownloadCheckpointTracker tracker = new(
			store,
			initial.AccountKey,
			initial.VaultPath,
			initial.OperationKind,
			initial.Label,
			existingState: initial );

		// Completing 25 items triggers FlushItemThreshold and spawns the background flush loop.
		for( int id = 1; id <= 25; id++ ) {
			tracker.MarkVersionCompleted( id, 128 );
		}

		await tracker.CompleteAsync().Wait5s();

		DownloadResumeState? persisted = store.Load();
		Assert.NotNull( persisted );
		Assert.Equal( 25, persisted!.CompletedCount );
		Assert.Equal( 5, persisted.RemainingVersionIds.Length );
		Assert.Equal( 25 * 128L, persisted.DownloadedBytes );

		// After Clear + CompleteAsync, late MarkVersionCompleted calls must be ignored and never recreate the file.
		tracker.Clear();
		tracker.MarkVersionCompleted( 26, 128 );
		Assert.Null( store.Load() );
	}

	// #11: PdmWorkflowService awaits checkpoint.CompleteAsync() before releasing OperationLock and raising ResumableDownloadChanged.
	[Fact]
	public async Task PdmWorkflowService_RunDownloadOpAsync_DrainsCheckpointBeforeEventAndLockRelease()
	{
		const int versionCount = 26;
		Dictionary<int, byte[]> payloads = Enumerable.Range( 201, versionCount )
			.ToDictionary( static id => id, static id => Encoding.UTF8.GetBytes( $"payload-{id}" ) );

		await using OdooTestHost host = OdooMock.Create()
			.On( HpVersion.ModelName, "read", call => {
				bool wantsContents = call.FieldsJson.Contains( nameof( HpVersion.file_contents ), StringComparison.Ordinal );
				return call.IntArrayArg( 5 )
					.Select( vid => OdooRows.Version( vid, $"v{vid}.txt", payloads[ vid ], includeContents: wantsContents, entryId: vid ) )
					.ToArray();
			} )
			.On( HpEntry.ModelName, "search_read", _ => payloads.Keys
				.Select( static vid => (object)OdooRows.Entry( vid, $"v{vid}.txt", checkoutUser: false ) )
				.ToArray() )
			.Host().WithLookups( new OdooLookupCache { MaxBatchSize = 5, MaxConcurrency = 2 } );

		PdmWorkflowService workflow = host.Workflow( new RecordingReporter( pausable: true ) );
		int changedEvents = 0;
		bool lockHeldDuringEvent = false;
		DownloadResumeState? stateDuringEvent = new();

		workflow.ResumableDownloadChanged += () => {
			Interlocked.Increment( ref changedEvents );
			lockHeldDuringEvent = workflow.OperationLock.IsLocked;
			stateDuringEvent = host.ResumeStore.Load();
		};

		int[] ids = [ .. payloads.Keys ];
		IReadOnlyList<int> failed = await workflow.DownloadVersionsAsync( ids ).Wait5s();

		Assert.Empty( failed );
		Assert.Equal( 1, Volatile.Read( ref changedEvents ) );
		Assert.True( lockHeldDuringEvent );
		Assert.Null( stateDuringEvent );
		Assert.False( workflow.OperationLock.IsLocked );

		// Immediately persisting a second download's checkpoint must never be overwritten by the first download's worker.
		DownloadResumeState nextDownload = new()
		{
			AccountKey = OpDownloadResume.CurrentAccountKey(),
			VaultPath = host.Vault,
			OperationKind = DownloadResumeKind.DownloadVersions,
			Label = "Second Download",
			TotalCount = 1,
			RemainingVersionIds = [ 999 ],
		};
		host.ResumeStore.Save( nextDownload );
		DownloadResumeState? loadedNext = host.ResumeStore.Load();
		Assert.NotNull( loadedNext );
		Assert.Equal( "Second Download", loadedNext!.Label );
		Assert.Equal( [ 999 ], loadedNext.RemainingVersionIds );
	}

	// #12: ObservableRingBuffer must never hold its internal lock while invoking CollectionChanged or PropertyChanged.
	[Fact]
	public void ObservableRingBuffer_RaisesAllNotificationsOutsideLock_PreventingCrossThreadDeadlock()
	{
		ObservableRingBuffer<int> buffer = new( capacity: 4, newestFirst: false );
		int notificationsObserved = 0;

		void VerifyLockReleasedOnOtherThread()
		{
			Interlocked.Increment( ref notificationsObserved );
			using ManualResetEventSlim readDone = new( false );
			int observedCount = -1;
			Task.Run( () => {
				observedCount = buffer.Count;
				_ = buffer.ToArray();
				readDone.Set();
			} );
			Assert.True( readDone.Wait( TestKit.Timeout ), "Subscriber deadlock detected: internal lock was held during event dispatch." );
			Assert.True( observedCount >= 0 );
		}

		buffer.PropertyChanged += ( _, _ ) => VerifyLockReleasedOnOtherThread();
		buffer.CollectionChanged += ( _, _ ) => VerifyLockReleasedOnOtherThread();

		buffer.Add( 1 );
		buffer.AddRange( [ 2, 3 ] ); // incremental path
		buffer.Add( 4 );
		buffer.Add( 5 ); // eviction at capacity
		buffer[ 0 ] = 20; // indexer replace
		( ( IList )buffer ).Add( 6 ); // IList.Add
		buffer.AddRange( [ 10, 11, 12, 13 ] ); // bulk reset path
		buffer.Resize( 2 );
		buffer.Clear();

		Assert.True( Volatile.Read( ref notificationsObserved ) > 0 );
	}

	// #12: If a CollectionChanged subscriber throws on Remove at capacity, buffer state is already fully and consistently updated.
	[Theory]
	[InlineData( false )]
	[InlineData( true )]
	public void ObservableRingBuffer_AddAtCapacity_SubscriberException_LeavesConsistentState( bool newestFirst )
	{
		ObservableRingBuffer<int> buffer = new( capacity: 3, newestFirst: newestFirst );
		buffer.Add( 1 );
		buffer.Add( 2 );
		buffer.Add( 3 );

		buffer.CollectionChanged += ( _, e ) => {
			if( e.Action == NotifyCollectionChangedAction.Remove ) {
				throw new InvalidOperationException( "subscriber failed on remove" );
			}
		};

		Assert.Throws<InvalidOperationException>( () => buffer.Add( 4 ) );

		Assert.Equal( 3, buffer.Count );
		int[] expected = newestFirst ? [ 4, 3, 2 ] : [ 2, 3, 4 ];
		Assert.Equal( expected, buffer.ToArray() );
	}
}