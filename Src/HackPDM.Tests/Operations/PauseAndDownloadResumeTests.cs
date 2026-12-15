namespace HackPDM.Tests.Operations;

[Collection( SharedStateCollection.Name )]
public sealed class PauseAndDownloadResumeTests
{
	private static Dictionary<int, byte[]> MakePayloads( string prefix )
		=> Enumerable.Range( 101, 4 ).ToDictionary( id => id, id => Encoding.UTF8.GetBytes( $"{prefix}-{id}" ) );

	private static OdooTestHost HostWithPagedDownloads(
		Dictionary<int, byte[]> payloads, Func<bool> pauseEnabled, Action<int[]> onContentRead )
		=> OdooMock.Create()
			.WithVersionDownloads( payloads, pauseEnabled, onContentRead )
			.Host().WithLookups( new OdooLookupCache { MaxBatchSize = 2, MaxConcurrency = 1 } );

	private static async Task<PdmWorkflowService> RunPausedShutdownDownloadAsync(
		OdooTestHost host, RecordingReporter reporter, Action<PdmWorkflowService>? beforeCancel = null )
	{
		PdmWorkflowService service = host.Workflow( reporter );
		Task downloadTask = service.GetLatestAsync( [ 1, 2, 3, 4 ] );
		await TestKit.WaitUntilAsync( () => reporter.PauseController?.State == OperationPauseState.Paused );
		beforeCancel?.Invoke( service );
		reporter.Cancel();
		await downloadTask.Wait5s();
		return service;
	}

	private static void AssertNoResumeCheckpoint( OdooTestHost host, PdmWorkflowService workflow )
	{
		Assert.Null( workflow.GetResumableDownload() );
		Assert.Null( host.ResumeStore.Load() );
		Assert.False( File.Exists( host.ResumeStore.FilePath ) );
	}

	[Fact]
	public async Task OperationPauseController_Transitions_Pausing_Paused_Resume_Cancel_AndFastPath()
	{
		OperationPauseController ctrl = new();
		Assert.True( ctrl.WaitIfPausedAsync().IsCompletedSuccessfully );

		OperationPauseController.WorkScope scope = OperationPauseController.EnterScope( ctrl );
		ctrl.RequestPause();
		Assert.Equal( OperationPauseState.Pausing, ctrl.State );

		Task blockedWaiter = ctrl.WaitIfPausedAsync().AsTask();
		Assert.False( blockedWaiter.IsCompleted );
		scope.Dispose();
		Assert.Equal( OperationPauseState.Paused, ctrl.State );
		Assert.False( blockedWaiter.IsCompleted );

		ctrl.Resume();
		Assert.Equal( OperationPauseState.Running, ctrl.State );
		await blockedWaiter.Wait5s();

		ctrl.RequestPause();
		Assert.Equal( OperationPauseState.Paused, ctrl.State );
		using CancellationTokenSource cts = new();
		Task cancelWaiter = ctrl.WaitIfPausedAsync( cts.Token ).AsTask();
		cts.Cancel();
		await Assert.ThrowsAnyAsync<OperationCanceledException>( () => cancelWaiter.Wait5s() );

		Task resetWaiter = Task.Run( async () => await ctrl.WaitIfPausedAsync() );
		ctrl.ResetForCompletion();
		Assert.Equal( OperationPauseState.None, ctrl.State );
		await resetWaiter.Wait5s();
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

		string otherKey = OpDownloadResume.BuildAccountKey( "http://other-host:8069", "testdb", "alice", env.Vault );
		Assert.Null( store.LoadForAccount( otherKey ) );

		store.Save( new DownloadResumeState
			{ AccountKey = accountKey, VaultPath = env.Vault, RemainingVersionIds = [], PendingEntryIds = [] } );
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

		await using OdooTestHost host = OdooMock.Create()
			.On( HpVersion.ModelName, "read", call =>
			{
				if( Interlocked.Increment( ref readBatchCount ) == 1 )
					adaptivePause.RequestPause();
				return call.IntArrayArg( 5 )
					.Select( vid => OdooRows.Version( vid, $"f{vid}.txt", payloads[ vid ], includeContents: true ) ).ToArray();
			} )
			.On( HpVersion.ModelName, "read_contents", call =>
			{
				if( Interlocked.Increment( ref chunkCallCount ) == 1 )
					chunkPause.RequestPause();
				long offset = call.Args[ 5 ][ 1 ].GetInt64();
				int take = (int)Math.Min( call.Args[ 5 ][ 2 ].GetInt32(), Math.Max( 0, largeBytes.Length - offset ) );
				return new { data = Convert.ToBase64String( largeBytes, (int)offset, take ) };
			} )
			.Host();

		HpVersion[] versions = [ .. payloads.Select(
			kvp => TestKit.HpVer( kvp.Key, $"f{kvp.Key}.txt", kvp.Value, winPath: "", wcn: $@"root\f{kvp.Key}.txt" ) ) ];

		OpDownload.DownloadSummary summary = new();
		Task adaptiveTask = OpDownload.DownloadAdaptiveAsync(
			versions, CancellationToken.None, summary, maxBatchCount: 2, maxConcurrency: 1, pause: adaptivePause );
		await TestKit.WaitUntilAsync( () => adaptivePause.State == OperationPauseState.Paused );
		Assert.Equal( 1, Volatile.Read( ref readBatchCount ) );

		adaptivePause.Resume();
		await adaptiveTask.Wait5s();
		Assert.Equal( 4, summary.Downloaded );
		Assert.Empty( summary.Failed );
		foreach( var (vid, expected) in payloads )
			Assert.Equal( expected, File.ReadAllBytes( Path.Combine( host.Vault, $"f{vid}.txt" ) ) );

		HashSet<string> existingParts = Directory.GetFiles( Path.GetTempPath(), "hackpdm-*.part" )
			.ToHashSet( StringComparer.OrdinalIgnoreCase );
		using IDisposable _ = TestKit.TransferLimits( chunkBytes: 1024 );

		HpVersion largeVersion = TestKit.HpVer( 555, "large.bin", largeBytes );
		using CancellationTokenSource chunkCts = new();
		Task<Result<string>> largeTask = ContentTransfer.DownloadToTempFileAsync(
			largeVersion, chunkCts.Token, pause: chunkPause );

		await TestKit.WaitUntilAsync( () => chunkPause.State == OperationPauseState.Paused );
		Assert.Equal( 1, Volatile.Read( ref chunkCallCount ) );

		chunkCts.Cancel();
		await Assert.ThrowsAnyAsync<OperationCanceledException>( () => largeTask.Wait5s() );
		string[] newParts = [ .. Directory.GetFiles( Path.GetTempPath(), "hackpdm-*.part" )
			.Except( existingParts, StringComparer.OrdinalIgnoreCase ) ];
		Assert.Empty( newParts );
	}

	[Fact]
	public async Task PdmWorkflowService_DownloadShutdownAndSimulatedRestart_ResumesRemainingOnly_AndClears()
	{
		Dictionary<int, byte[]> payloads = MakePayloads( "workflow-version" );
		RecordingReporter firstReporter = new( pausable: true );
		bool pauseOnFirst = true;
		int phase1ContentReads = 0;
		List<int> phase1ReadIds = [];

		await using OdooTestHost host = HostWithPagedDownloads( payloads, () => pauseOnFirst, requested =>
		{
			lock( phase1ReadIds )
				phase1ReadIds.AddRange( requested );
			if( Interlocked.Increment( ref phase1ContentReads ) == 1 )
				firstReporter.PauseController?.RequestPause();
		} );

		await RunPausedShutdownDownloadAsync( host, firstReporter, wf => {
			Assert.Equal( 1, Volatile.Read( ref phase1ContentReads ) );
			Assert.False( wf.PrepareForShutdown() );
		} );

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

		PdmWorkflowService secondWorkflow = host.Workflow( new RecordingReporter( pausable: true ) );
		DownloadResumeState? discovered = secondWorkflow.GetResumableDownload();
		Assert.NotNull( discovered );
		Assert.Equal<int[]>( expectedRemaining, [ .. discovered!.RemainingVersionIds.Order() ] );
		Assert.True( await secondWorkflow.ResumeDownloadAsync().Wait5s() );

		int[] resumedReadIds = [ .. host.Calls.Where( c => c.Is( HpVersion.ModelName, "read" ) ).SelectMany( c => c.IntArrayArg( 5 ) ) ];
		Assert.All( completedPhase1, doneId => Assert.DoesNotContain( doneId, resumedReadIds ) );
		Assert.All( expectedRemaining, remId => Assert.Contains( remId, resumedReadIds ) );
		foreach( var (vid, expected) in payloads )
			Assert.Equal( expected, File.ReadAllBytes( Path.Combine( host.Vault, $"f{vid}.txt" ) ) );

		AssertNoResumeCheckpoint( host, secondWorkflow );
	}

	[Fact]
	public async Task PdmWorkflowService_PersistDownloadResumeDisabled_WritesNoCheckpoint()
	{
		Dictionary<int, byte[]> payloads = MakePayloads( "disabled" );
		RecordingReporter reporter = new( pausable: true );
		int contentReads = 0;

		await using OdooTestHost host = HostWithPagedDownloads( payloads, () => true, _ =>
		{
			if( Interlocked.Increment( ref contentReads ) == 1 )
				reporter.PauseController?.RequestPause();
		} );
		HackDefaults.Instance.PersistDownloadResume = false;

		PdmWorkflowService service = await RunPausedShutdownDownloadAsync( host, reporter, wf => wf.PrepareForShutdown() );
		AssertNoResumeCheckpoint( host, service );
	}

	[Fact]
	public async Task PdmWorkflowService_CommitPauseResume_AndCancelWhilePausedRollsBackWithoutPersisting()
	{
		RecordingReporter? activeReporter = null;
		await using OdooTestHost host = OdooMock.Commit( 900, call =>
		{
			if( call.Args.GetRawText().Contains( $"\"{HpVersion.ModelName}\"", StringComparison.Ordinal ) )
				activeReporter?.PauseController?.RequestPause();
		} ).Host();
		HackFile commitFile = HackFile.GetFromPath( host.WriteVaultText( "commit-part.txt", "commit content" ) )!;

		async Task<(PdmWorkflowService Service, RecordingReporter Reporter, Task CommitTask)> StartPausedCommitAsync()
		{
			RecordingReporter rep = new( pausable: true );
			activeReporter = rep;
			PdmWorkflowService svc = host.Workflow( rep );
			Task task = svc.CommitAsync( [ commitFile ] );
			await TestKit.WaitUntilAsync( () => rep.PauseController?.State == OperationPauseState.Paused );
			Assert.True( svc.HasActiveCommit );
			Assert.DoesNotContain( host.Calls, c => c.Is( HpPDMCommit.ModelName, "start_commit" ) );
			return ( svc, rep, task );
		}

		var (svcA, repA, commitA) = await StartPausedCommitAsync();
		Assert.Null( host.ResumeStore.Load() );
		repA.PauseController!.Resume();
		await commitA.Wait5s();
		Assert.False( svcA.HasActiveCommit );
		Assert.Single( host.Calls, c => c.Is( HpPDMCommit.ModelName, "start_commit" ) );
		Assert.DoesNotContain( host.Calls, c => c.Is( HpPDMCommit.ModelName, "clear_commit" ) );
		Assert.Null( host.ResumeStore.Load() );

		host.ClearCalls();
		var (svcB, repB, commitB) = await StartPausedCommitAsync();
		repB.Cancel();
		await commitB.Wait5s();
		Assert.False( svcB.HasActiveCommit );
		Assert.Contains( host.Calls, c => c.Is( HpPDMCommit.ModelName, "clear_commit" ) );
		Assert.DoesNotContain( host.Calls, c => c.Is( HpPDMCommit.ModelName, "start_commit" ) );
		Assert.Null( host.ResumeStore.Load() );
	}

	[Fact]
	public async Task FilterVersionsToDownloadAsync_AndInterleavedQueue_AreDeterministic()
	{
		using ScopedOdooEnvironment env = new();
		HpVersion[] versions = [ .. Enumerable.Range( 1, 24 ).Select( i => TestKit.HpVer(
			100 + i, $"det-{i:D2}.txt", checksum: new string( 'a', 40 ), size: 16, wcn: $@"root\det-{i:D2}.txt" ) ) ];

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

	[Fact]
	public async Task DownloadVersionsAsync_ClearsResumeCheckpoint_WhenAllVersionsSucceed()
	{
		byte[] payload = "hist-v1"u8.ToArray();
		await using OdooTestHost host = OdooMock.Create()
			.OnRows( HpVersion.ModelName, "read",
				OdooRows.Version( 601, "hist.txt", payload, includeContents: true, entryId: 61 ) )
			.OnRows( HpEntry.ModelName, "read", new { id = 61, checkout_user = false } )
			.Host();

		PdmWorkflowService workflow = host.Workflow();
		IReadOnlyList<int> failed = await workflow.DownloadVersionsAsync( [ 601 ] );

		Assert.Empty( failed );
		Assert.True( File.Exists( Path.Combine( host.Vault, "hist.txt" ) ) );
		AssertNoResumeCheckpoint( host, workflow );
	}
}
