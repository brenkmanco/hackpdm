using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using HackPDM.Tests.Characterization;
using HackPDM.Tests.Integration;

namespace HackPDM.Tests.Operations;

[Collection( SharedStateCollection.Name )]
public sealed class PauseAndDownloadResumeTests
{
	#region Wait, Parse, and Hash Helpers

	private static async Task WaitUntilAsync( Func<bool> condition, int timeoutMs = 5000 )
	{
		bool reached = await AsyncHelper.WaitUntil( condition, pollingMs: 5, msTimeout: timeoutMs );
		Assert.True( reached, $"Timed out after {timeoutMs}ms waiting for expected condition." );
	}

	private static int[] ExtractIntArray( JsonElement arrayElement )
	{
		if( arrayElement.ValueKind != JsonValueKind.Array )
			return [];
		int[] result = new int[ arrayElement.GetArrayLength() ];
		int i = 0;
		foreach( JsonElement item in arrayElement.EnumerateArray() )
			result[ i++ ] = item.GetInt32();
		return result;
	}

	private static string Sha1Hex( byte[] bytes ) => Convert.ToHexStringLower( SHA1.HashData( bytes ) );

	#endregion

	[Fact]
	public async Task OperationPauseController_Transitions_Pausing_Paused_Resume_Cancel_AndFastPath()
	{
		OperationPauseController ctrl = new();

		// Unpaused fast path completes synchronously without heap wait allocation
		ValueTask fastPath = ctrl.WaitIfPausedAsync();
		Assert.True( fastPath.IsCompletedSuccessfully );

		// Holding an active work unit transitions Running -> Pausing, then Paused on scope dispose
		OperationPauseController.WorkScope scope = OperationPauseController.EnterScope( ctrl );
		ctrl.RequestPause();
		Assert.Equal( OperationPauseState.Pausing, ctrl.State );

		Task blockedWaiter = Task.Run( async () => await ctrl.WaitIfPausedAsync() );
		scope.Dispose();
		Assert.Equal( OperationPauseState.Paused, ctrl.State );

		await Task.Delay( 40 );
		Assert.False( blockedWaiter.IsCompleted );

		ctrl.Resume();
		Assert.Equal( OperationPauseState.Running, ctrl.State );
		await blockedWaiter.WaitAsync( TimeSpan.FromSeconds( 2 ) );

		// Cancelling token while paused throws OperationCanceledException promptly
		ctrl.RequestPause();
		Assert.Equal( OperationPauseState.Paused, ctrl.State );
		using CancellationTokenSource cts = new();
		Task cancelWaiter = ctrl.WaitIfPausedAsync( cts.Token ).AsTask();
		cts.Cancel();
		await Assert.ThrowsAnyAsync<OperationCanceledException>( () => cancelWaiter.WaitAsync( TimeSpan.FromSeconds( 2 ) ) );

		// ResetForCompletion sets None and unblocks any remaining waiter
		Task resetWaiter = Task.Run( async () => await ctrl.WaitIfPausedAsync() );
		ctrl.ResetForCompletion();
		Assert.Equal( OperationPauseState.None, ctrl.State );
		await resetWaiter.WaitAsync( TimeSpan.FromSeconds( 2 ) );
	}

	[Fact]
	public void DownloadResumeStore_AtomicSaveLoadAccountScopingClearAndCorruptJson_AndHackDefaultsDefault()
	{
		using ScopedOdooEnvironment env = new();

		// PersistDownloadResume defaults to true and round-trips through HackDefaults
		Assert.True( HackDefaults.Instance.PersistDownloadResume );
		HackDefaults.Instance.PersistDownloadResume = false;
		Assert.False( HackDefaults.Instance.PersistDownloadResume );
		HackDefaults.Instance.PersistDownloadResume = true;
		Assert.True( HackDefaults.Instance.PersistDownloadResume );

		DownloadResumeStore store = env.ResumeStore;
		string accountKey = DownloadResumeStore.BuildAccountKey( "http://127.0.0.1:8069", "testdb", "alice", env.Vault );

		DownloadResumeState state = new()
		{
			AccountKey = accountKey,
			VaultPath = env.Vault,
			OperationKind = DownloadResumeKind.GetLatest,
			Label = "Get Latest",
			TotalCount = 4,
			CompletedCount = 1,
			DownloadedBytes = 128,
			RemainingVersionIds = [ 102, 103, 104 ],
		};
		store.Save( state );

		Assert.True( File.Exists( store.FilePath ) );
		Assert.False( File.Exists( store.FilePath + ".tmp" ) );

		DownloadResumeState? loaded = store.LoadForAccount( accountKey.ToUpperInvariant() );
		Assert.NotNull( loaded );
		Assert.Equal( [ 102, 103, 104 ], loaded!.RemainingVersionIds );
		Assert.Equal( 1, loaded.CompletedCount );

		string otherAccount = DownloadResumeStore.BuildAccountKey( "http://other-host:8069", "testdb", "alice", env.Vault );
		Assert.Null( store.LoadForAccount( otherAccount ) );

		// Empty remaining work returns null for account resume lookup
		store.Save( new DownloadResumeState
		{
			AccountKey = accountKey,
			VaultPath = env.Vault,
			RemainingVersionIds = [],
			PendingEntryIds = [],
		} );
		Assert.Null( store.LoadForAccount( accountKey ) );

		// Corrupt JSON fails gracefully with null
		File.WriteAllText( store.FilePath, "{ not valid json" );
		Assert.Null( store.Load() );

		store.Clear();
		Assert.False( File.Exists( store.FilePath ) );
		Assert.False( File.Exists( store.FilePath + ".tmp" ) );
	}

	[Fact]
	public async Task DownloadAdaptiveAsync_AndLargeChunkedDownload_PauseResumeAndCancelCleansPartFiles()
	{
		Dictionary<int, byte[]> payloads = new()
		{
			[ 101 ] = Encoding.UTF8.GetBytes( "adaptive-file-101" ),
			[ 102 ] = Encoding.UTF8.GetBytes( "adaptive-file-102" ),
			[ 103 ] = Encoding.UTF8.GetBytes( "adaptive-file-103" ),
			[ 104 ] = Encoding.UTF8.GetBytes( "adaptive-file-104" ),
		};
		byte[] largeBytes = new byte[ 4096 ];
		for( int i = 0; i < largeBytes.Length; i++ )
			largeBytes[ i ] = (byte)( ( i * 31 ) & 0xFF );
		string largeSha1 = Sha1Hex( largeBytes );

		OperationPauseController adaptivePause = new();
		int readBatchCount = 0;
		OperationPauseController chunkPause = new();
		int chunkCallCount = 0;

		await using MockOdooServer server = new( call =>
		{
			if( call.Model == HpVersion.ModelName && call.ModelMethod == "read" )
			{
				int callIndex = Interlocked.Increment( ref readBatchCount );
				if( callIndex == 1 )
					adaptivePause.RequestPause();

				int[] requested = ExtractIntArray( call.Args[ 5 ] );
				List<Dictionary<string, object?>> rows = new( requested.Length );
				foreach( int vid in requested )
				{
					byte[] data = payloads[ vid ];
					rows.Add( new Dictionary<string, object?>
					{
						[ "id" ] = vid,
						[ "name" ] = $"f{vid}.txt",
						[ "checksum" ] = Sha1Hex( data ),
						[ "file_size" ] = data.Length,
						[ "windows_complete_name" ] = $@"root\f{vid}.txt",
						[ "file_contents" ] = Convert.ToBase64String( data ),
					} );
				}
				return rows;
			}
			if( call.Model == HpVersion.ModelName && call.ModelMethod == "read_contents" )
			{
				int c = Interlocked.Increment( ref chunkCallCount );
				if( c == 1 )
					chunkPause.RequestPause();

				long offset = call.Args[ 5 ][ 1 ].GetInt64();
				int wanted = call.Args[ 5 ][ 2 ].GetInt32();
				int take = (int)Math.Min( wanted, Math.Max( 0, largeBytes.Length - offset ) );
				byte[] slice = new byte[ take ];
				Array.Copy( largeBytes, offset, slice, 0, take );
				return new Dictionary<string, object?>
				{
					[ "data" ] = Convert.ToBase64String( slice ),
				};
			}
			return Array.Empty<object>();
		} );

		using ScopedOdooEnvironment env = new( server.BaseUrl );

		// Part A: multi-batch adaptive download pauses between batches, resumes, and writes all files
		HpVersion[] versions = [ .. payloads.Select( kvp => new HpVersion
		{
			id = kvp.Key,
			name = $"f{kvp.Key}.txt",
			checksum = Sha1Hex( kvp.Value ),
			file_size = kvp.Value.Length,
			WinPathway = "",
			windows_complete_name = $@"root\f{kvp.Key}.txt",
		} ) ];

		DownloadOperations.DownloadSummary summary = new();
		Task adaptiveTask = DownloadOperations.DownloadAdaptiveAsync(
			versions,
			CancellationToken.None,
			summary,
			maxBatchCount: 2,
			maxConcurrency: 1,
			pause: adaptivePause );

		await WaitUntilAsync( () => adaptivePause.State == OperationPauseState.Paused );
		await Task.Delay( 50 );
		Assert.Equal( 1, Volatile.Read( ref readBatchCount ) );

		adaptivePause.Resume();
		await adaptiveTask.WaitAsync( TimeSpan.FromSeconds( 5 ) );

		Assert.Equal( 4, summary.Downloaded );
		Assert.Empty( summary.Failed );
		foreach( var (vid, expected) in payloads )
		{
			string localPath = Path.Combine( env.Vault, $"f{vid}.txt" );
			Assert.True( File.Exists( localPath ) );
			Assert.Equal( expected, File.ReadAllBytes( localPath ) );
		}

		// Part B: chunked large download pauses cleanly between chunks and removes .part file when cancelled
		int prevChunkBytes = ContentTransfer.ChunkBytes;
		ContentTransfer.ChunkBytes = 1024;
		HashSet<string> existingParts = Directory.GetFiles( Path.GetTempPath(), "hackpdm-*.part" ).ToHashSet( StringComparer.OrdinalIgnoreCase );
		try
		{
			HpVersion largeVersion = new()
			{
				id = 555,
				name = "large.bin",
				file_size = largeBytes.Length,
				checksum = largeSha1,
			};
			using CancellationTokenSource chunkCts = new();
			Task<Result<string>> largeTask = ContentTransfer.DownloadToTempFileAsync(
				largeVersion,
				chunkCts.Token,
				pause: chunkPause );

			await WaitUntilAsync( () => chunkPause.State == OperationPauseState.Paused );
			await Task.Delay( 50 );
			Assert.Equal( 1, Volatile.Read( ref chunkCallCount ) );

			chunkCts.Cancel();
			await Assert.ThrowsAnyAsync<OperationCanceledException>( () => largeTask.WaitAsync( TimeSpan.FromSeconds( 5 ) ) );

			string[] remainingNewParts = [ .. Directory.GetFiles( Path.GetTempPath(), "hackpdm-*.part" )
				.Where( p => !existingParts.Contains( p ) ) ];
			Assert.Empty( remainingNewParts );
		}
		finally
		{
			ContentTransfer.ChunkBytes = prevChunkBytes;
		}
	}

	[Fact]
	public async Task PdmWorkflowService_DownloadShutdownAndSimulatedRestart_ResumesRemainingOnly_AndClears()
	{
		Dictionary<int, byte[]> payloads = new()
		{
			[ 101 ] = Encoding.UTF8.GetBytes( "workflow-version-101" ),
			[ 102 ] = Encoding.UTF8.GetBytes( "workflow-version-102" ),
			[ 103 ] = Encoding.UTF8.GetBytes( "workflow-version-103" ),
			[ 104 ] = Encoding.UTF8.GetBytes( "workflow-version-104" ),
		};

		RecordingReporter firstReporter = new( pausable: true );
		bool pauseOnFirstContentBatch = true;
		int phase1ContentReads = 0;
		List<int> phase1ReadIds = [];

		await using MockOdooServer server = new( call =>
		{
			if( call.Model == HpVersion.ModelName && call.ModelMethod == "get_recursive_dependency_entries_by_entries" )
				return new[] { 1, 2, 3, 4 };

			if( call.Model == HpEntry.ModelName && call.ModelMethod == "related_browse" )
			{
				return new object[]
				{
					BuildVersionRow( 101, payloads[ 101 ], includeContents: false ),
					BuildVersionRow( 102, payloads[ 102 ], includeContents: false ),
					BuildVersionRow( 103, payloads[ 103 ], includeContents: false ),
					BuildVersionRow( 104, payloads[ 104 ], includeContents: false ),
				};
			}

			if( call.Model == HpVersion.ModelName && call.ModelMethod == "read" )
			{
				bool wantsContents = call.Args[ 6 ].GetRawText().Contains( nameof( HpVersion.file_contents ), StringComparison.Ordinal );
				int[] requested = ExtractIntArray( call.Args[ 5 ] );
				if( wantsContents && pauseOnFirstContentBatch )
				{
					lock( phase1ReadIds )
						phase1ReadIds.AddRange( requested );
					if( Interlocked.Increment( ref phase1ContentReads ) == 1 )
						firstReporter.PauseController?.RequestPause();
				}

				return requested.Select( vid => BuildVersionRow( vid, payloads[ vid ], wantsContents ) ).ToArray();
			}

			return Array.Empty<object>();
		} );

		using ScopedOdooEnvironment env = new( server.BaseUrl );
		OdooDefaults.Instance.Lookups = new OdooLookupCache { MaxBatchSize = 2, MaxConcurrency = 1 };

		PdmWorkflowService firstWorkflow = new( firstReporter, resumeStore: env.ResumeStore );
		Task firstDownloadTask = firstWorkflow.GetLatestAsync( [ 1, 2, 3, 4 ] );

		await WaitUntilAsync( () => firstReporter.PauseController?.State == OperationPauseState.Paused );
		await Task.Delay( 50 );
		Assert.Equal( 1, Volatile.Read( ref phase1ContentReads ) );

		bool hadActiveCommit = firstWorkflow.PrepareForShutdown();
		Assert.False( hadActiveCommit );
		firstReporter.Cancel();
		await firstDownloadTask.WaitAsync( TimeSpan.FromSeconds( 5 ) );

		int[] completedPhase1 = [ .. phase1ReadIds.Distinct().OrderBy( static x => x ) ];
		int[] expectedRemaining = [ .. payloads.Keys.Except( completedPhase1 ).OrderBy( static x => x ) ];
		Assert.Equal( 2, completedPhase1.Length );

		DownloadResumeState? saved = env.ResumeStore.Load();
		Assert.NotNull( saved );
		Assert.Equal( DownloadResumeKind.GetLatest, saved!.OperationKind );
		Assert.Equal( 4, saved.TotalCount );
		Assert.Equal( 2, saved.CompletedCount );
		Assert.Equal<int[]>( expectedRemaining, [ .. saved.RemainingVersionIds.OrderBy( static x => x ) ] );

		// Simulate app restart with a fresh PdmWorkflowService reading from the same store
		pauseOnFirstContentBatch = false;
		server.ClearCalls();

		RecordingReporter secondReporter = new( pausable: true );
		PdmWorkflowService secondWorkflow = new( secondReporter, resumeStore: env.ResumeStore );
		DownloadResumeState? discovered = secondWorkflow.GetResumableDownload();
		Assert.NotNull( discovered );
		Assert.Equal<int[]>( expectedRemaining, [ .. discovered!.RemainingVersionIds.OrderBy( static x => x ) ] );

		bool resumed = await secondWorkflow.ResumeDownloadAsync().WaitAsync( TimeSpan.FromSeconds( 5 ) );
		Assert.True( resumed );

		int[] resumedReadIds = [ .. server.Calls
			.Where( c => c.Model == HpVersion.ModelName && c.ModelMethod == "read" )
			.SelectMany( c => ExtractIntArray( c.Args[ 5 ] ) ) ];
		foreach( int doneId in completedPhase1 )
			Assert.DoesNotContain( doneId, resumedReadIds );
		foreach( int remId in expectedRemaining )
			Assert.Contains( remId, resumedReadIds );

		foreach( var (vid, expected) in payloads )
		{
			string localPath = Path.Combine( env.Vault, $"f{vid}.txt" );
			Assert.True( File.Exists( localPath ), $"Missing expected file {localPath}" );
			Assert.Equal( expected, File.ReadAllBytes( localPath ) );
		}

		Assert.Null( secondWorkflow.GetResumableDownload() );
		Assert.Null( env.ResumeStore.Load() );
		Assert.False( File.Exists( env.ResumeStore.FilePath ) );
	}

	[Fact]
	public async Task PdmWorkflowService_PersistDownloadResumeDisabled_WritesNoCheckpoint()
	{
		Dictionary<int, byte[]> payloads = new()
		{
			[ 101 ] = Encoding.UTF8.GetBytes( "disabled-101" ),
			[ 102 ] = Encoding.UTF8.GetBytes( "disabled-102" ),
			[ 103 ] = Encoding.UTF8.GetBytes( "disabled-103" ),
			[ 104 ] = Encoding.UTF8.GetBytes( "disabled-104" ),
		};

		RecordingReporter reporter = new( pausable: true );
		int contentReads = 0;

		await using MockOdooServer server = new( call =>
		{
			if( call.Model == HpVersion.ModelName && call.ModelMethod == "get_recursive_dependency_entries_by_entries" )
				return new[] { 1, 2, 3, 4 };

			if( call.Model == HpEntry.ModelName && call.ModelMethod == "related_browse" )
			{
				return new object[]
				{
					BuildVersionRow( 101, payloads[ 101 ], includeContents: false ),
					BuildVersionRow( 102, payloads[ 102 ], includeContents: false ),
					BuildVersionRow( 103, payloads[ 103 ], includeContents: false ),
					BuildVersionRow( 104, payloads[ 104 ], includeContents: false ),
				};
			}

			if( call.Model == HpVersion.ModelName && call.ModelMethod == "read" )
			{
				bool wantsContents = call.Args[ 6 ].GetRawText().Contains( nameof( HpVersion.file_contents ), StringComparison.Ordinal );
				if( wantsContents && Interlocked.Increment( ref contentReads ) == 1 )
					reporter.PauseController?.RequestPause();

				int[] requested = ExtractIntArray( call.Args[ 5 ] );
				return requested.Select( vid => BuildVersionRow( vid, payloads[ vid ], wantsContents ) ).ToArray();
			}

			return Array.Empty<object>();
		} );

		using ScopedOdooEnvironment env = new( server.BaseUrl );
		HackDefaults.Instance.PersistDownloadResume = false;
		OdooDefaults.Instance.Lookups = new OdooLookupCache { MaxBatchSize = 2, MaxConcurrency = 1 };

		PdmWorkflowService service = new( reporter, resumeStore: env.ResumeStore );
		Task downloadTask = service.GetLatestAsync( [ 1, 2, 3, 4 ] );

		await WaitUntilAsync( () => reporter.PauseController?.State == OperationPauseState.Paused );
		service.PrepareForShutdown();
		reporter.Cancel();
		await downloadTask.WaitAsync( TimeSpan.FromSeconds( 5 ) );

		Assert.Null( env.ResumeStore.Load() );
		Assert.Null( service.GetResumableDownload() );
		Assert.False( File.Exists( env.ResumeStore.FilePath ) );
	}

	[Fact]
	public async Task PdmWorkflowService_CommitPauseResume_AndCancelWhilePausedRollsBackWithoutPersisting()
	{
		RecordingReporter? activeReporter = null;
		int nextStagedId = 1000;

		await using MockOdooServer server = new( call =>
		{
			if( call.Model == HpEntry.ModelName && call.ModelMethod == "search_read" )
				return Array.Empty<object>();

			if( call.Model == HpPDMCommit.ModelName && call.ModelMethod == "create" )
				return 900;

			if( call.Model == HpDirectory.ModelName && call.ModelMethod == "last_available_directory" )
				return new Dictionary<string, object?> { [ "index" ] = 0, [ "dir_id" ] = 1 };

			if( call.Model == HpDirectory.ModelName && call.ModelMethod == "read" )
			{
				return new object[]
				{
					new Dictionary<string, object?> { [ "id" ] = 1, [ "name" ] = "root" },
				};
			}

			if( call.Model == HpRecordStaged.ModelName && call.ModelMethod == "create" )
			{
				if( call.Args.GetRawText().Contains( $"\"{HpVersion.ModelName}\"", StringComparison.Ordinal ) )
					activeReporter?.PauseController?.RequestPause();
				return Interlocked.Increment( ref nextStagedId );
			}

			if( call.Model == HpPDMCommit.ModelName && call.ModelMethod == "start_commit" )
			{
				return new object[]
				{
					new Dictionary<string, object?> { [ "id" ] = 900, [ "committed" ] = true, [ "errored" ] = false },
				};
			}

			if( call.Model == HpPDMCommit.ModelName && call.ModelMethod == "clear_commit" )
				return true;

			return Array.Empty<object>();
		} );

		using ScopedOdooEnvironment env = new( server.BaseUrl );
		string filePath = Path.Combine( env.Vault, "commit-part.txt" );
		File.WriteAllText( filePath, "commit content" );
		HackFile commitFile = HackFile.GetFromPath( filePath )!;

		PdmWorkflowService service = new( activeReporter = new RecordingReporter( pausable: true ), resumeStore: env.ResumeStore );

		// Sub-case A: Pause after staging (before start_commit), verify no start_commit, then resume to completion
		Task commitA = service.CommitAsync( [ commitFile ] );
		await WaitUntilAsync( () => activeReporter.PauseController?.State == OperationPauseState.Paused );
		await Task.Delay( 50 );

		Assert.True( service.HasActiveCommit );
		Assert.DoesNotContain( server.Calls, c => c.Model == HpPDMCommit.ModelName && c.ModelMethod == "start_commit" );
		Assert.Null( env.ResumeStore.Load() );

		activeReporter.PauseController!.Resume();
		await commitA.WaitAsync( TimeSpan.FromSeconds( 5 ) );

		Assert.False( service.HasActiveCommit );
		Assert.Single( server.Calls, c => c.Model == HpPDMCommit.ModelName && c.ModelMethod == "start_commit" );
		Assert.DoesNotContain( server.Calls, c => c.Model == HpPDMCommit.ModelName && c.ModelMethod == "clear_commit" );
		Assert.Null( env.ResumeStore.Load() );

		// Sub-case B: Pause after staging, then cancel -> clears commit on server and persists nothing
		server.ClearCalls();
		RecordingReporter reporterB = new( pausable: true );
		service = new PdmWorkflowService( activeReporter = reporterB, resumeStore: env.ResumeStore );

		Task commitB = service.CommitAsync( [ commitFile ] );
		await WaitUntilAsync( () => reporterB.PauseController?.State == OperationPauseState.Paused );

		Assert.True( service.HasActiveCommit );
		Assert.DoesNotContain( server.Calls, c => c.Model == HpPDMCommit.ModelName && c.ModelMethod == "start_commit" );

		reporterB.Cancel();
		await commitB.WaitAsync( TimeSpan.FromSeconds( 5 ) );

		Assert.False( service.HasActiveCommit );
		Assert.Contains( server.Calls, c => c.Model == HpPDMCommit.ModelName && c.ModelMethod == "clear_commit" );
		Assert.DoesNotContain( server.Calls, c => c.Model == HpPDMCommit.ModelName && c.ModelMethod == "start_commit" );
		Assert.Null( env.ResumeStore.Load() );
	}

	private static Dictionary<string, object?> BuildVersionRow( int versionId, byte[] bytes, bool includeContents )
	{
		Dictionary<string, object?> row = new()
		{
			[ "id" ] = versionId,
			[ "name" ] = $"f{versionId}.txt",
			[ "checksum" ] = Sha1Hex( bytes ),
			[ "file_size" ] = bytes.Length,
			[ "windows_complete_name" ] = $@"root\f{versionId}.txt",
		};
		if( includeContents )
			row[ "file_contents" ] = Convert.ToBase64String( bytes );
		return row;
	}

	[Fact]
	public async Task FilterVersionsToDownloadAsync_AndInterleavedQueue_AreDeterministic()
	{
		using ScopedOdooEnvironment env = new();
		HpVersion[] versions =
		[
			.. Enumerable.Range( 1, 24 ).Select( i => new HpVersion
			{
				id = 100 + i,
				name = $"det-{i:D2}.txt",
				checksum = new string( 'a', 40 ),
				file_size = 16,
				windows_complete_name = $@"root\det-{i:D2}.txt",
			} )
		];

		DownloadOperations.DownloadSummary s1 = new();
		DownloadOperations.DownloadSummary s2 = new();
		List<HpVersion> filtered1 = await DownloadOperations.FilterVersionsToDownloadAsync( versions, CancellationToken.None, s1 );
		List<HpVersion> filtered2 = await DownloadOperations.FilterVersionsToDownloadAsync( versions, CancellationToken.None, s2 );

		Assert.Equal( versions.Select( v => v.id ), filtered1.Select( v => v.id ) );
		Assert.Equal( filtered1.Select( v => v.id ), filtered2.Select( v => v.id ) );

		// Equal-size versions dequeue deterministically by id
		HpVersion[] reversed = [ .. versions.Reverse() ];
		InterleavedDownloadQueue q1 = new( versions );
		InterleavedDownloadQueue q2 = new( reversed );
		AdaptiveTransferController c1 = new( maxBatchCount: 4 );
		AdaptiveTransferController c2 = new( maxBatchCount: 4 );

		List<int?> order1 = [];
		List<int?> order2 = [];
		while( q1.TryDequeue( c1, out List<HpVersion> b1, out _ ) )
			order1.AddRange( b1.Select( v => v.id ) );
		while( q2.TryDequeue( c2, out List<HpVersion> b2, out _ ) )
			order2.AddRange( b2.Select( v => v.id ) );

		Assert.Equal( order1, order2 );
	}
}
