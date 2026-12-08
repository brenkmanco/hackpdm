using System.Text;

using HackPDM.Tests.Characterization;

namespace HackPDM.Tests.Operations;

[Collection( SharedStateCollection.Name )]
public sealed class PauseAndDownloadResumeTests
{
	private static Dictionary<int, byte[]> MakePayloads( string prefix )
		=> Enumerable.Range( 101, 4 ).ToDictionary( id => id, id => Encoding.UTF8.GetBytes( $"{prefix}-{id}" ) );

	private static MockOdooServer CreateVersionDownloadServer(
		Dictionary<int, byte[]> payloads, Func<bool> pauseEnabled, Action<int[]>? onContentRead = null )
		=> new( call =>
		{
			if( call.Is( HpVersion.ModelName, "get_recursive_dependency_entries_by_entries" ) )
				return new[] { 1, 2, 3, 4 };
			if( call.Is( HpEntry.ModelName, "related_browse" ) )
				return payloads.Select( kvp => OdooRows.Version( kvp.Key, $"f{kvp.Key}.txt", kvp.Value ) ).ToArray();
			if( call.Is( HpVersion.ModelName, "read" ) )
			{
				bool wantsContents = call.Args[ 6 ].GetRawText().Contains( nameof( HpVersion.file_contents ), StringComparison.Ordinal );
				int[] requested = call.IntArrayArg( 5 );
				if( wantsContents && pauseEnabled() )
					onContentRead?.Invoke( requested );
				return requested
					.Select( vid => OdooRows.Version( vid, $"f{vid}.txt", payloads[ vid ], includeContents: wantsContents ) )
					.ToArray();
			}
			return Array.Empty<object>();
		} );

	[Fact]
	public async Task OperationPauseController_Transitions_Pausing_Paused_Resume_Cancel_AndFastPath()
	{
		OperationPauseController ctrl = new();
		Assert.True( ctrl.WaitIfPausedAsync().IsCompletedSuccessfully );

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

		ctrl.RequestPause();
		Assert.Equal( OperationPauseState.Paused, ctrl.State );
		using CancellationTokenSource cts = new();
		Task cancelWaiter = ctrl.WaitIfPausedAsync( cts.Token ).AsTask();
		cts.Cancel();
		await Assert.ThrowsAnyAsync<OperationCanceledException>( () => cancelWaiter.WaitAsync( TimeSpan.FromSeconds( 2 ) ) );

		Task resetWaiter = Task.Run( async () => await ctrl.WaitIfPausedAsync() );
		ctrl.ResetForCompletion();
		Assert.Equal( OperationPauseState.None, ctrl.State );
		await resetWaiter.WaitAsync( TimeSpan.FromSeconds( 2 ) );
	}

	[Fact]
	public void DownloadResumeStore_AtomicSaveLoadAccountScopingClearAndCorruptJson_AndHackDefaultsDefault()
	{
		using ScopedOdooEnvironment env = new();
		Assert.True( HackDefaults.Instance.PersistDownloadResume );
		HackDefaults.Instance.PersistDownloadResume = false;
		Assert.False( HackDefaults.Instance.PersistDownloadResume );
		HackDefaults.Instance.PersistDownloadResume = true;
		Assert.True( HackDefaults.Instance.PersistDownloadResume );

		OpDownloadResume store = env.ResumeStore;
		string accountKey = OpDownloadResume.BuildAccountKey( "http://127.0.0.1:8069", "testdb", "alice", env.Vault );
		store.Save( new DownloadResumeState
		{
			AccountKey = accountKey, VaultPath = env.Vault, OperationKind = DownloadResumeKind.GetLatest,
			Label = "Get Latest", TotalCount = 4, CompletedCount = 1, DownloadedBytes = 128,
			RemainingVersionIds = [ 102, 103, 104 ],
		} );

		Assert.True( File.Exists( store.FilePath ) );
		Assert.False( File.Exists( store.FilePath + ".tmp" ) );

		DownloadResumeState? loaded = store.LoadForAccount( accountKey.ToUpperInvariant() );
		Assert.NotNull( loaded );
		Assert.Equal( [ 102, 103, 104 ], loaded!.RemainingVersionIds );
		Assert.Equal( 1, loaded.CompletedCount );

		string otherAccount = OpDownloadResume.BuildAccountKey( "http://other-host:8069", "testdb", "alice", env.Vault );
		Assert.Null( store.LoadForAccount( otherAccount ) );

		store.Save( new DownloadResumeState
		{
			AccountKey = accountKey, VaultPath = env.Vault, RemainingVersionIds = [], PendingEntryIds = [],
		} );
		Assert.Null( store.LoadForAccount( accountKey ) );

		File.WriteAllText( store.FilePath, "{ not valid json" );
		Assert.Null( store.Load() );

		store.Clear();
		Assert.False( File.Exists( store.FilePath ) );
		Assert.False( File.Exists( store.FilePath + ".tmp" ) );
	}

	[Fact]
	public async Task DownloadAdaptiveAsync_AndLargeChunkedDownload_PauseResumeAndCancelCleansPartFiles()
	{
		Dictionary<int, byte[]> payloads = MakePayloads( "adaptive-file" );
		byte[] largeBytes = [ .. Enumerable.Range( 0, 4096 ).Select( static i => (byte)( ( i * 31 ) & 0xFF ) ) ];
		OperationPauseController adaptivePause = new();
		OperationPauseController chunkPause = new();
		int readBatchCount = 0;
		int chunkCallCount = 0;

		await using OdooTestHost host = new( call =>
		{
			if( call.Is( HpVersion.ModelName, "read" ) )
			{
				if( Interlocked.Increment( ref readBatchCount ) == 1 )
					adaptivePause.RequestPause();
				return call.IntArrayArg( 5 )
					.Select( vid => OdooRows.Version( vid, $"f{vid}.txt", payloads[ vid ], includeContents: true ) )
					.ToArray();
			}
			if( call.Is( HpVersion.ModelName, "read_contents" ) )
			{
				if( Interlocked.Increment( ref chunkCallCount ) == 1 )
					chunkPause.RequestPause();
				long offset = call.Args[ 5 ][ 1 ].GetInt64();
				int take = (int)Math.Min( call.Args[ 5 ][ 2 ].GetInt32(), Math.Max( 0, largeBytes.Length - offset ) );
				return new Dictionary<string, object?> { [ "data" ] = Convert.ToBase64String( largeBytes, (int)offset, take ) };
			}
			return Array.Empty<object>();
		} );

		HpVersion[] versions = [ .. payloads.Select( kvp => new HpVersion
		{
			id = kvp.Key, name = $"f{kvp.Key}.txt", checksum = TestKit.Sha1Hex( kvp.Value ),
			file_size = kvp.Value.Length, WinPathway = "", windows_complete_name = $@"root\f{kvp.Key}.txt",
		} ) ];

		OpDownload.DownloadSummary summary = new();
		Task adaptiveTask = OpDownload.DownloadAdaptiveAsync(
			versions, CancellationToken.None, summary, maxBatchCount: 2, maxConcurrency: 1, pause: adaptivePause );
		await TestKit.WaitUntilAsync( () => adaptivePause.State == OperationPauseState.Paused );
		await Task.Delay( 50 );
		Assert.Equal( 1, Volatile.Read( ref readBatchCount ) );

		adaptivePause.Resume();
		await adaptiveTask.WaitAsync( TimeSpan.FromSeconds( 5 ) );
		Assert.Equal( 4, summary.Downloaded );
		Assert.Empty( summary.Failed );
		foreach( var (vid, expected) in payloads )
			Assert.Equal( expected, File.ReadAllBytes( Path.Combine( host.Vault, $"f{vid}.txt" ) ) );

		int prevChunkBytes = ContentTransfer.ChunkBytes;
		ContentTransfer.ChunkBytes = 1024;
		HashSet<string> existingParts = Directory.GetFiles( Path.GetTempPath(), "hackpdm-*.part" ).ToHashSet( StringComparer.OrdinalIgnoreCase );
		try
		{
			HpVersion largeVersion = new()
			{
				id = 555, name = "large.bin", file_size = largeBytes.Length, checksum = TestKit.Sha1Hex( largeBytes ),
			};
			using CancellationTokenSource chunkCts = new();
			Task<Result<string>> largeTask = ContentTransfer.DownloadToTempFileAsync( largeVersion, chunkCts.Token, pause: chunkPause );

			await TestKit.WaitUntilAsync( () => chunkPause.State == OperationPauseState.Paused );
			await Task.Delay( 50 );
			Assert.Equal( 1, Volatile.Read( ref chunkCallCount ) );

			chunkCts.Cancel();
			await Assert.ThrowsAnyAsync<OperationCanceledException>( () => largeTask.WaitAsync( TimeSpan.FromSeconds( 5 ) ) );
			string[] remainingParts = Directory.GetFiles( Path.GetTempPath(), "hackpdm-*.part" );
			Assert.Empty( remainingParts.Except( existingParts, StringComparer.OrdinalIgnoreCase ) );
		}
		finally
		{
			ContentTransfer.ChunkBytes = prevChunkBytes;
		}
	}

	[Fact]
	public async Task PdmWorkflowService_DownloadShutdownAndSimulatedRestart_ResumesRemainingOnly_AndClears()
	{
		Dictionary<int, byte[]> payloads = MakePayloads( "workflow-version" );
		RecordingReporter firstReporter = new( pausable: true );
		bool pauseOnFirst = true;
		int phase1ContentReads = 0;
		List<int> phase1ReadIds = [];

		await using OdooTestHost host = new( CreateVersionDownloadServer( payloads, () => pauseOnFirst, requested =>
		{
			lock( phase1ReadIds ) phase1ReadIds.AddRange( requested );
			if( Interlocked.Increment( ref phase1ContentReads ) == 1 )
				firstReporter.PauseController?.RequestPause();
		} ) );
		OdooDefaults.Instance.Lookups = new OdooLookupCache { MaxBatchSize = 2, MaxConcurrency = 1 };

		PdmWorkflowService firstWorkflow = new( firstReporter, resumeStore: host.ResumeStore );
		Task firstDownloadTask = firstWorkflow.GetLatestAsync( [ 1, 2, 3, 4 ] );
		await TestKit.WaitUntilAsync( () => firstReporter.PauseController?.State == OperationPauseState.Paused );
		await Task.Delay( 50 );
		Assert.Equal( 1, Volatile.Read( ref phase1ContentReads ) );

		Assert.False( firstWorkflow.PrepareForShutdown() );
		firstReporter.Cancel();
		await firstDownloadTask.WaitAsync( TimeSpan.FromSeconds( 5 ) );

		int[] completedPhase1 = [ .. phase1ReadIds.Distinct().Order() ];
		int[] expectedRemaining = [ .. payloads.Keys.Except( completedPhase1 ).Order() ];
		Assert.Equal( 2, completedPhase1.Length );

		DownloadResumeState? saved = host.ResumeStore.Load();
		Assert.NotNull( saved );
		Assert.Equal( DownloadResumeKind.GetLatest, saved!.OperationKind );
		Assert.Equal( 4, saved.TotalCount );
		Assert.Equal( 2, saved.CompletedCount );
		Assert.Equal<int[]>( expectedRemaining, [ .. saved.RemainingVersionIds.Order() ] );

		pauseOnFirst = false;
		host.ClearCalls();

		PdmWorkflowService secondWorkflow = new( new RecordingReporter( pausable: true ), resumeStore: host.ResumeStore );
		DownloadResumeState? discovered = secondWorkflow.GetResumableDownload();
		Assert.NotNull( discovered );
		Assert.Equal<int[]>( expectedRemaining, [ .. discovered!.RemainingVersionIds.Order() ] );
		Assert.True( await secondWorkflow.ResumeDownloadAsync().WaitAsync( TimeSpan.FromSeconds( 5 ) ) );

		int[] resumedReadIds = [ .. host.Calls.Where( c => c.Is( HpVersion.ModelName, "read" ) ).SelectMany( c => c.IntArrayArg( 5 ) ) ];
		Assert.All( completedPhase1, doneId => Assert.DoesNotContain( doneId, resumedReadIds ) );
		Assert.All( expectedRemaining, remId => Assert.Contains( remId, resumedReadIds ) );
		foreach( var (vid, expected) in payloads )
			Assert.Equal( expected, File.ReadAllBytes( Path.Combine( host.Vault, $"f{vid}.txt" ) ) );

		Assert.Null( secondWorkflow.GetResumableDownload() );
		Assert.Null( host.ResumeStore.Load() );
		Assert.False( File.Exists( host.ResumeStore.FilePath ) );
	}

	[Fact]
	public async Task PdmWorkflowService_PersistDownloadResumeDisabled_WritesNoCheckpoint()
	{
		Dictionary<int, byte[]> payloads = MakePayloads( "disabled" );
		RecordingReporter reporter = new( pausable: true );
		int contentReads = 0;

		await using OdooTestHost host = new( CreateVersionDownloadServer( payloads, () => true, _ =>
		{
			if( Interlocked.Increment( ref contentReads ) == 1 )
				reporter.PauseController?.RequestPause();
		} ) );
		HackDefaults.Instance.PersistDownloadResume = false;
		OdooDefaults.Instance.Lookups = new OdooLookupCache { MaxBatchSize = 2, MaxConcurrency = 1 };

		PdmWorkflowService service = new( reporter, resumeStore: host.ResumeStore );
		Task downloadTask = service.GetLatestAsync( [ 1, 2, 3, 4 ] );
		await TestKit.WaitUntilAsync( () => reporter.PauseController?.State == OperationPauseState.Paused );
		service.PrepareForShutdown();
		reporter.Cancel();
		await downloadTask.WaitAsync( TimeSpan.FromSeconds( 5 ) );

		Assert.Null( host.ResumeStore.Load() );
		Assert.Null( service.GetResumableDownload() );
		Assert.False( File.Exists( host.ResumeStore.FilePath ) );
	}

	[Fact]
	public async Task PdmWorkflowService_CommitPauseResume_AndCancelWhilePausedRollsBackWithoutPersisting()
	{
		RecordingReporter? activeReporter = null;
		await using OdooTestHost host = new( MockOdooServer.CreateCommitServer( 900, call =>
		{
			if( call.Args.GetRawText().Contains( $"\"{HpVersion.ModelName}\"", StringComparison.Ordinal ) )
				activeReporter?.PauseController?.RequestPause();
		} ) );
		HackFile commitFile = HackFile.GetFromPath( host.WriteVaultText( "commit-part.txt", "commit content" ) )!;

		PdmWorkflowService service = new( activeReporter = new RecordingReporter( pausable: true ), resumeStore: host.ResumeStore );
		Task commitA = service.CommitAsync( [ commitFile ] );
		await TestKit.WaitUntilAsync( () => activeReporter.PauseController?.State == OperationPauseState.Paused );
		await Task.Delay( 50 );
		Assert.True( service.HasActiveCommit );
		Assert.DoesNotContain( host.Calls, c => c.Is( HpPDMCommit.ModelName, "start_commit" ) );
		Assert.Null( host.ResumeStore.Load() );

		activeReporter.PauseController!.Resume();
		await commitA.WaitAsync( TimeSpan.FromSeconds( 5 ) );
		Assert.False( service.HasActiveCommit );
		Assert.Single( host.Calls, c => c.Is( HpPDMCommit.ModelName, "start_commit" ) );
		Assert.DoesNotContain( host.Calls, c => c.Is( HpPDMCommit.ModelName, "clear_commit" ) );
		Assert.Null( host.ResumeStore.Load() );

		host.ClearCalls();
		RecordingReporter reporterB = new( pausable: true );
		service = new PdmWorkflowService( activeReporter = reporterB, resumeStore: host.ResumeStore );
		Task commitB = service.CommitAsync( [ commitFile ] );
		await TestKit.WaitUntilAsync( () => reporterB.PauseController?.State == OperationPauseState.Paused );
		Assert.True( service.HasActiveCommit );
		Assert.DoesNotContain( host.Calls, c => c.Is( HpPDMCommit.ModelName, "start_commit" ) );

		reporterB.Cancel();
		await commitB.WaitAsync( TimeSpan.FromSeconds( 5 ) );
		Assert.False( service.HasActiveCommit );
		Assert.Contains( host.Calls, c => c.Is( HpPDMCommit.ModelName, "clear_commit" ) );
		Assert.DoesNotContain( host.Calls, c => c.Is( HpPDMCommit.ModelName, "start_commit" ) );
		Assert.Null( host.ResumeStore.Load() );
	}

	[Fact]
	public async Task FilterVersionsToDownloadAsync_AndInterleavedQueue_AreDeterministic()
	{
		using ScopedOdooEnvironment env = new();
		HpVersion[] versions = [ .. Enumerable.Range( 1, 24 ).Select( i => new HpVersion
		{
			id = 100 + i, name = $"det-{i:D2}.txt", checksum = new string( 'a', 40 ),
			file_size = 16, windows_complete_name = $@"root\det-{i:D2}.txt",
		} ) ];

		List<HpVersion> filtered1 = await OpDownload.FilterVersionsToDownloadAsync( versions, CancellationToken.None, new() );
		List<HpVersion> filtered2 = await OpDownload.FilterVersionsToDownloadAsync( versions, CancellationToken.None, new() );
		Assert.Equal( versions.Select( v => v.id ), filtered1.Select( v => v.id ) );
		Assert.Equal( filtered1.Select( v => v.id ), filtered2.Select( v => v.id ) );

		static List<int?> DrainIds( HpVersion[] input )
		{
			InterleavedDownloadQueue q = new( input );
			TransferThrottle c = new( maxBatchCount: 4 );
			List<int?> order = [];
			while( q.TryDequeue( c, out List<HpVersion> batch, out _ ) )
				order.AddRange( batch.Select( v => v.id ) );
			return order;
		}
		Assert.Equal( DrainIds( versions ), DrainIds( [ .. versions.Reverse() ] ) );
	}
}
