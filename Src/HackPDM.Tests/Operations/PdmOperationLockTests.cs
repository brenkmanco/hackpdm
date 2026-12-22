using HackPDM.Core.Automation;

namespace HackPDM.Tests.Operations;

[Collection( SharedStateCollection.Name )]
public sealed class PdmOperationLockTests
{
	private static readonly (string Command, string Args)[] PdmBusyCalls =
	[
		( "pdm.restore", """{"directory_id":1}""" ),
		( "pdm.permanent_delete", """{"entry_ids":[1]}""" ),
		( "pdm.download_versions", """{"version_ids":[1]}""" ),
		( "pdm.resume_download", "{}" ),
		( "pdm.get_latest", """{"entry_ids":[1]}""" ),
		( "pdm.checkout", """{"entry_ids":[1]}""" ),
		( "pdm.undo_checkout", """{"entry_ids":[1]}""" ),
		( "pdm.delete", """{"entry_ids":[1]}""" ),
	];

	private static (PdmOperationLock Lock, Func<int> Changes) TrackedLock()
	{
		PdmOperationLock opLock = new();
		int changes = 0;
		opLock.StateChanged += () => Interlocked.Increment( ref changes );
		return ( opLock, () => Volatile.Read( ref changes ) );
	}

	private static AutomationRegistry CreateAutomationRegistry(
		ScopedOdooEnvironment env, PdmOperationLock opLock,
		JsonFileSettingsProvider? settings = null,
		Func<Func<Task>, Task<OperationOutcome>>? trackOperation = null )
	{
		PdmWorkflowService workflow = env.Workflow( opLock: opLock );
		EntryFileService entryFiles = new( opLock );
		QueryEntryDetails entryDetails = new( opLock );
		CoreAutomationServices services = trackOperation is null
			? new() { Workflow = () => workflow, EntryFiles = entryFiles, EntryDetails = entryDetails, Settings = settings }
			: new()
			{
				Workflow = () => workflow, EntryFiles = entryFiles, EntryDetails = entryDetails,
				Settings = settings, TrackOperation = trackOperation,
			};
		return AutomationTestKit.CreateCoreRegistry( services );
	}

	private static async Task AssertAllBusyAsync( AutomationRegistry registry, params (string Command, string Args)[] calls )
	{
		foreach( var (command, args) in calls )
			await registry.InvokeErrorAsync(
				command, args, AutomationErrorCodes.Busy, message: $"Expected '{command}' to be blocked while locked." );
	}

	private static async Task AssertGatedRpcHoldsLockAsync<TResult>(
		Func<RpcGate, OdooMock> buildMock, string expectedOpName,
		Func<PdmOperationLock, PdmWorkflowService, OdooTestHost, Task<TResult>> runPrimary,
		Func<PdmOperationLock, PdmWorkflowService, OdooTestHost, Task> whileLocked,
		Action<OdooTestHost>? configureHost = null,
		Action<TResult, OdooTestHost>? assertResult = null )
	{
		using RpcGate gate = new();
		await using OdooTestHost host = buildMock( gate ).Host();
		configureHost?.Invoke( host );
		PdmOperationLock opLock = new();
		PdmWorkflowService workflow = host.Workflow( opLock: opLock );

		Task<TResult> primaryTask = Task.Run( () => runPrimary( opLock, workflow, host ) );
		try
		{
			gate.WaitStarted( $"{expectedOpName} did not reach RPC" );
			Assert.True( opLock.IsLocked );
			Assert.Equal( expectedOpName, opLock.ActiveOperation );

			await whileLocked( opLock, workflow, host );
		}
		finally
		{
			gate.Release();
		}

		TResult outcome = await primaryTask.Wait5s();
		Assert.True( gate.ReleasedCleanly, $"{expectedOpName} RPC gate timed out before explicit release." );
		assertResult?.Invoke( outcome, host );
		Assert.False( opLock.IsLocked );
		Assert.Null( opLock.ActiveOperation );
	}

	private static Task AssertGatedRpcHoldsLockAsync<TResult>(
		Func<RpcGate, OdooMock> buildMock, string expectedOpName,
		Func<PdmOperationLock, Task<TResult>> runPrimary,
		Func<PdmWorkflowService, Func<Task>[]> getBlockedOps,
		Action<TResult>? assertResult = null )
		=> AssertGatedRpcHoldsLockAsync(
			buildMock, expectedOpName, ( opLock, _, _ ) => runPrimary( opLock ),
			async ( _, wf, _ ) =>
			{
				foreach( Func<Task> blocked in getBlockedOps( wf ) )
					await Assert.ThrowsAsync<PdmOperationInProgressException>( blocked );
			},
			assertResult: assertResult is null ? null : ( res, _ ) => assertResult( res ) );

	[Fact]
	public async Task PdmOperationLock_BlocksOtherAsyncFlows_AndReleasesCleanly()
	{
		var (opLock, changes) = TrackedLock();
		Assert.False( opLock.IsLocked );
		Assert.Null( opLock.ActiveOperation );
		Assert.False( opLock.IsHeldByCurrentFlow );

		IDisposable? lease = opLock.TryAcquire( "Get Latest" );
		Assert.NotNull( lease );
		Assert.True( opLock.IsLocked );
		Assert.True( opLock.IsHeldByCurrentFlow );
		Assert.Equal( "Get Latest", opLock.ActiveOperation );
		Assert.Equal( 1, changes() );

		await TestKit.RunIndependentAsync( () =>
		{
			Assert.True( opLock.IsLocked );
			Assert.False( opLock.IsHeldByCurrentFlow );
			Assert.Null( opLock.TryAcquire( "Commit" ) );

			PdmOperationInProgressException AssertBusy( Action action, string attempted )
			{
				PdmOperationInProgressException ex = Assert.Throws<PdmOperationInProgressException>( action );
				Assert.Equal( "Get Latest", ex.ActiveOperation );
				Assert.Equal( attempted, ex.AttemptedOperation );
				return ex;
			}
			PdmOperationInProgressException acquireEx = AssertBusy( () => opLock.AcquireOrThrow( "Commit" ), "Commit" );
			Assert.Contains( "Get Latest", acquireEx.Message );
			Assert.Contains( "Commit", acquireEx.Message );
			AssertBusy( () => opLock.ThrowIfLockedByOther( "Open" ), "Open" );
		} );

		lease!.Dispose();
		lease.Dispose();
		Assert.False( opLock.IsLocked );
		Assert.False( opLock.IsHeldByCurrentFlow );
		Assert.Null( opLock.ActiveOperation );
		Assert.Equal( 2, changes() );

		await TestKit.RunIndependentAsync( () =>
		{
			using IDisposable? next = opLock.TryAcquire( "Commit" );
			Assert.NotNull( next );
			Assert.True( opLock.IsLocked );
			Assert.Equal( "Commit", opLock.ActiveOperation );
		} );
		Assert.False( opLock.IsLocked );
		Assert.Equal( 4, changes() );
	}

	[Fact]
	public async Task PdmOperationLock_AsyncMethodYield_DoesNotLeakOwnershipBackToCallerThread()
	{
		PdmOperationLock opLock = new();
		TaskCompletionSource resume = TestKit.Tcs();
		async Task StartOperationAsync()
		{
			using IDisposable lease = opLock.AcquireOrThrow( "Get Latest" );
			await resume.Task;
		}

		Task running = StartOperationAsync();
		Assert.True( opLock.IsLocked );
		Assert.False( opLock.IsHeldByCurrentFlow );
		Assert.Null( opLock.TryAcquire( "Commit" ) );
		Assert.Throws<PdmOperationInProgressException>( () => opLock.ThrowIfLockedByOther( "Open" ) );

		resume.SetResult();
		await running;
		Assert.False( opLock.IsLocked );
	}

	[Fact]
	public async Task PdmOperationLock_ReentrancyOnSameAsyncFlow_StaysLockedUntilOutermostDispose()
	{
		var (opLock, changes) = TrackedLock();
		using( IDisposable outer = opLock.AcquireOrThrow( "Checkout" ) )
		{
			Assert.Equal( 1, changes() );
			await Task.Yield();
			Assert.True( opLock.IsHeldByCurrentFlow );

			using( IDisposable inner = opLock.AcquireOrThrow( "Get Latest" ) )
			{
				Assert.Equal( 1, changes() );
				Assert.Equal( "Checkout", opLock.ActiveOperation );
				opLock.ThrowIfLockedByOther( "Open File" );
			}

			Assert.True( opLock.IsLocked );
			Assert.True( opLock.IsHeldByCurrentFlow );
			Assert.Equal( 1, changes() );
			await TestKit.RunIndependentAsync( () => Assert.Null( opLock.TryAcquire( "Delete" ) ) );
		}
		Assert.False( opLock.IsLocked );
		Assert.Equal( 2, changes() );
	}

	[Fact]
	public async Task PdmOperationLock_StateChangedSubscriber_CannotInheritOwnershipOrBreakRelease()
	{
		PdmOperationLock opLock = new();
		Task<bool>? sneakyAcquire = null;
		int secondSubscriberCalls = 0;

		opLock.StateChanged += () =>
		{
			if( opLock.IsLocked && sneakyAcquire is null )
				sneakyAcquire = Task.Run( () =>
				{
					using IDisposable? s = opLock.TryAcquire( "Sneaky" );
					return s is not null;
				} );
			throw new InvalidOperationException( "subscriber failure must not leak lock" );
		};
		opLock.StateChanged += () => Interlocked.Increment( ref secondSubscriberCalls );

		using( IDisposable lease = opLock.AcquireOrThrow( "Commit" ) )
		{
			Assert.NotNull( sneakyAcquire );
			Assert.False( await sneakyAcquire! );
			Assert.Equal( 1, secondSubscriberCalls );
		}
		Assert.False( opLock.IsLocked );
		Assert.Equal( 2, secondSubscriberCalls );
	}

	[Fact]
	public async Task PdmOperationLock_ConcurrentAcquireRace_AllowsExactlyOneWinner()
	{
		PdmOperationLock opLock = new();
		using ManualResetEventSlim go = new( false );
		using ManualResetEventSlim winnerEntered = new( false );
		using ManualResetEventSlim releaseWinner = new( false );
		using CountdownEvent losersDone = new( 31 );
		int winners = 0;

		Task[] racers = [ .. Enumerable.Range( 0, 32 ).Select( i => Task.Run( () => {
			go.Wait();
			using IDisposable? lease = opLock.TryAcquire( $"Op-{i}" );
			if( lease is not null ) {
				Interlocked.Increment( ref winners );
				winnerEntered.Set();
				Assert.True( releaseWinner.Wait( TestKit.Timeout ) );
			} else {
				losersDone.Signal();
			}
		} ) ) ];

		try {
			go.Set();
			Assert.True( winnerEntered.Wait( TestKit.Timeout ) );
			Assert.True( losersDone.Wait( TestKit.Timeout ) );
			Assert.Equal( 1, Volatile.Read( ref winners ) );
			Assert.True( opLock.IsLocked );
		} finally {
			releaseWinner.Set();
		}
		await Task.WhenAll( racers );
		Assert.Equal( 1, winners );
		Assert.False( opLock.IsLocked );
	}

	[Fact]
	public void PdmOperationLock_EmptyOrWhitespaceOperationName_NormalizedSafely()
	{
		PdmOperationLock opLock = new();
		using IDisposable lease = opLock.AcquireOrThrow( "   " );
		Assert.Equal( "A PDM operation", opLock.ActiveOperation );
		Assert.Contains( "A PDM operation", opLock.FormatBusyMessage() );
	}

	[Fact]
	public async Task GetLatestInProgress_BlocksAllMutatingAndOpenActions_WhileAllowingReadOnlyInspection()
	{
		byte[] payload = "part-data-v1"u8.ToArray();
		EntryRow remoteEntry = new()
		{
			Id = 101, LatestId = 201, Name = "part.txt", FullName = @"root\part.txt",
			ReprType = EntryReprType.Both, Status = FileStatus.Ok,
		};
		HpVersion sampleVersion = new() { id = 201, name = "part.txt", windows_complete_name = @"root\part.txt" };

		await AssertGatedRpcHoldsLockAsync(
			gate => OdooMock.Create().WithVersionRead( 201, "part.txt", payload, gate, entryId: 101, withRootDir: true ),
			"Get Latest",
			async ( _, wf, _ ) =>
			{
				await wf.GetLatestAsync( [ 101 ] );
				return true;
			},
			async ( opLock, workflow, host ) =>
			{
				EntryFileService entryFiles = new( opLock );
				QueryEntryDetails entryDetails = new( opLock );
				string localFile = host.WriteVaultText( "local.txt", "local" );
				HackFile commitCandidate = HackFile.GetFromPath( localFile )!;

				foreach( Func<Task> action in (Func<Task>[])[
					() => workflow.GetLatestAsync( [ 101 ] ),
					() => workflow.GetLatestAsync( [] ),
					() => workflow.CommitAsync( [ commitCandidate ] ),
					() => workflow.CommitAsync( [] ),
					() => workflow.CheckoutAsync( [ 101 ] ),
					() => workflow.CheckoutLatestAsync( [ 101 ] ),
					() => workflow.UnCheckoutAsync( [ 101 ] ),
					() => workflow.LogicalDeleteAsync( [ 101 ] ),
					() => workflow.PermanentDeleteAsync( [ 101 ] ),
					() => workflow.RestoreDeletedInDirectoryAsync( 1 ),
					() => workflow.DownloadVersionsAsync( [ 201 ] ),
					() => workflow.ResumeDownloadAsync(),
					() => entryFiles.OpenEntriesAsync( [ remoteEntry ], EntryOpenMode.Open ),
					() => entryFiles.OpenEntriesAsync( [ remoteEntry ], EntryOpenMode.LatestLocal ),
					() => entryFiles.OpenEntriesAsync( [ remoteEntry ], EntryOpenMode.LatestRemote ),
					() => entryFiles.OpenLatestRemoteAsync( 101 ),
					() => entryFiles.DownloadVersionAsync( sampleVersion, toTemp: true ),
					() => entryFiles.ExecuteMoveAsync( sampleVersion, entryFiles.PlanMove( sampleVersion, toTemp: true ).Value! ),
					() => entryDetails.UploadPreviewImageAsync( 201, [ 0x89, 0x50, 0x4E, 0x47 ] ),
				] )
					await Assert.ThrowsAsync<PdmOperationInProgressException>( action );

				foreach( Action action in (Action[])[
					() => workflow.ClearResumableDownload(),
					() => entryFiles.OpenContainingFolders( [ remoteEntry ] ),
					() => entryFiles.OpenFolder( host.Vault ),
					() => entryFiles.OpenFile( localFile ),
					() => entryFiles.DeleteFiles( [ new FileInfo( localFile ) ] ),
					() => entryFiles.DeleteDirectory( host.Vault ),
				] )
					Assert.Throws<PdmOperationInProgressException>( action );

				Assert.Single( await entryDetails.GetHistoryAsync( remoteEntry ) );
				Assert.NotNull( await entryDetails.GetParentsAsync( remoteEntry ) );
				Assert.NotNull( await entryDetails.GetChildrenAsync( remoteEntry ) );
				Assert.NotNull( await entryDetails.GetPropertiesAsync( remoteEntry ) );
				Assert.Single( await entryDetails.GetVersionInfoAsync( remoteEntry ) );
				Assert.NotNull( await new QueryEntryList().LoadAsync( 1, "root", false, false, CancellationToken.None ) );
				Assert.NotNull( await new QueryTree().LoadAsync( null ) );
				Assert.True( opLock.IsLocked );
				Assert.Equal( "Get Latest", opLock.ActiveOperation );
			},
			configureHost: h => h.WithRootDir(),
			assertResult: ( _, host ) => Assert.True( File.Exists( Path.Combine( host.Vault, "part.txt" ) ) ) );
	}

	[Fact]
	public async Task CheckoutLatestAsync_HoldsLockContinuouslyAcrossDownloadAndCheckoutPhases()
	{
		byte[] payload = "checkout-latest"u8.ToArray();
		await using OdooTestHost host = OdooMock.Create()
			.WithVersionRead( 401, "box.txt", payload, entryId: 301 )
			.OnRows( HpEntry.ModelName, "search_read",
				OdooRows.Entry( 301, "box.txt", 401, @"root\box.txt", checkoutUser: false ) )
			.On( HpVersion.ModelName, "checkout_entry", true )
			.Host();

		PdmOperationLock opLock = new();
		List<bool> transitions = [];
		opLock.StateChanged += () => transitions.Add( opLock.IsLocked );

		await host.Workflow( opLock: opLock ).CheckoutLatestAsync( [ 301 ] );
		Assert.Equal( [ true, false ], transitions );
		Assert.False( opLock.IsLocked );
	}

	[Fact]
	public async Task CommitInProgress_RemainsLockedWhilePaused_AndReleasesOnCancel()
	{
		using ManualResetEventSlim commitCreated = new( false );
		RecordingReporter reporter = new( pausable: true );

		await using OdooTestHost host = OdooMock.Create()
			.On( HpPDMCommit.ModelName, "create", _ =>
			{
				reporter.PauseController?.RequestPause();
				commitCreated.Set();
				return 77;
			} )
			.On( HpPDMCommit.ModelName, "clear_commit", true )
			.Host();

		string filePath = host.WriteVaultText( "paused.txt", "paused payload" );
		PdmOperationLock opLock = new();
		PdmWorkflowService workflow = host.Workflow( reporter, opLock );

		Task commitTask = Task.Run( () => workflow.CommitAsync( [ HackFile.GetFromPath( filePath )! ] ) );
		Assert.True( commitCreated.Wait( TestKit.Timeout ) );
		await TestKit.WaitUntilAsync( () => reporter.PauseController?.State == OperationPauseState.Paused );

		Assert.Equal( OperationPauseState.Paused, reporter.PauseController?.State );
		Assert.True( opLock.IsLocked );
		Assert.Equal( "Commit", opLock.ActiveOperation );
		await Assert.ThrowsAsync<PdmOperationInProgressException>( () => workflow.LogicalDeleteAsync( [ 1 ] ) );

		reporter.Cancel();
		await commitTask.Wait5s();
		Assert.False( opLock.IsLocked );
		Assert.Null( opLock.ActiveOperation );
	}

	[Fact]
	public async Task UnCheckoutAndDelete_ReleaseLockEvenWhenRpcErrors()
	{
		await using OdooTestHost host = OdooMock.Create().Default( JsonRpc.Error( "ServerError", "boom" ) ).Host();
		PdmOperationLock opLock = new();
		PdmWorkflowService workflow = host.Workflow( opLock: opLock );

		foreach( Func<Task> op in (Func<Task>[])[
			() => workflow.UnCheckoutAsync( [ 10 ] ),
			() => workflow.LogicalDeleteAsync( [ 10 ] ),
			() => workflow.PermanentDeleteAsync( [ 10 ] ),
		] )
		{
			await op();
			Assert.False( opLock.IsLocked );
		}
	}

	[Fact]
	public async Task AutomationRegistry_ReturnsBusyError_ForMutatingAndOpenCommands_WhenLocked()
	{
		await using OdooTestHost host = OdooMock.Create().Host();
		string localFile = host.WriteVaultText( "auto.txt", "auto" );
		PdmOperationLock opLock = new();
		JsonFileSettingsProvider settings = new( Path.Combine( host.Vault, "settings.json" ) );
		settings.Set( "SampleKey", "before" );
		AutomationRegistry registry = CreateAutomationRegistry( host, opLock, settings );

		await using( await TestKit.HoldLockAsync( opLock, "Commit" ) )
		{
			await AssertAllBusyAsync( registry,
			[
				.. PdmBusyCalls,
				( "pdm.commit", $$"""{"paths":[{{JsonSerializer.Serialize( localFile )}}]}""" ),
				( "pdm.clear_resumable_download", "{}" ),
				( "files.open", $$"""{"path":{{JsonSerializer.Serialize( localFile )}}}""" ),
				( "files.open", """{"entry_id":1}""" ),
				( "files.open_folder", $$"""{"path":{{JsonSerializer.Serialize( host.Vault )}}}""" ),
				( "entries.upload_preview", """{"version_id":1,"base64":"AAAA"}""" ),
				( "settings.set", """{"key":"SampleKey","value":"mutated"}""" ),
			] );
			Assert.Equal( "before", settings.Get<string>( "SampleKey" ) );

			foreach( var (cmd, args) in new (string, string)[]
			{
				( "entries.history", """{"entry_id":1}""" ),
				( "entries.properties", """{"entry_id":1}""" ),
				( "settings.get", """{"key":"SampleKey"}""" ),
			} )
				await registry.InvokeOkAsync( cmd, args );
		}

		await registry.InvokeOkAsync( "settings.set", """{"key":"SampleKey","value":"after"}""" );
		Assert.Equal( "after", settings.Get<string>( "SampleKey" ) );
		Assert.False( opLock.IsLocked );
	}

	[Fact]
	public async Task AutomationRegistry_BlockedPdmCommands_DoNotEmitOperationEventsOrInvokeTracker()
	{
		await using OdooTestHost host = OdooMock.Create().Host();
		host.WriteVaultText( "blocked.txt", "blocked" );

		PdmOperationLock opLock = new();
		int trackCalls = 0;
		AutomationRegistry registry = CreateAutomationRegistry( host, opLock, trackOperation: async op =>
		{
			Interlocked.Increment( ref trackCalls );
			await op().ConfigureAwait( false );
			return new OperationOutcome( true, false, false );
		} );

		long seqBefore = registry.Events.LastSequence;
		await using( await TestKit.HoldLockAsync( opLock, "Get Latest" ) )
		{
			await AssertAllBusyAsync( registry, PdmBusyCalls );
			Assert.Equal( 0, Volatile.Read( ref trackCalls ) );
			Assert.DoesNotContain( registry.Events.Since( seqBefore, 200 ),
				e => e.Kind is "operation.started" or "operation.completed" );
		}
	}

	[Fact]
	public async Task EntryFileService_DownloadVersionAsync_HoldsLockWhileActive_AndBlocksConcurrentPdmOperations()
	{
		byte[] payload = "version-download-lock"u8.ToArray();
		HpVersion version = TestKit.HpVer( 501, "ver.txt", payload, wcn: @"root\ver.txt" );
		await AssertGatedRpcHoldsLockAsync(
			gate => OdooMock.Create().WithVersionRead( 501, "ver.txt", payload, gate ),
			"Download Version",
			opLock => new EntryFileService( opLock ).DownloadVersionAsync( version, toTemp: false ),
			wf => [ () => wf.LogicalDeleteAsync( [ 1 ] ), () => wf.GetLatestAsync( [ 1 ] ) ],
			path => Assert.True( path.Ok && !string.IsNullOrEmpty( path.Value ), path.Error ) );
	}

	[Fact]
	public async Task EntryDetailsService_UploadPreviewImageAsync_HoldsLockWhileActive_AndBlocksConcurrentPdmOperations()
		=> await AssertGatedRpcHoldsLockAsync(
			gate => OdooMock.Create().OnGated( HpVersion.ModelName, "write", gate, true ),
			"Upload Preview Image",
			opLock => new QueryEntryDetails( opLock ).UploadPreviewImageAsync( 601, TestKit.MinimalPng ),
			wf => [ () => wf.GetLatestAsync( [ 1 ] ), () => wf.CheckoutAsync( [ 1 ] ) ],
			res =>
			{
				Assert.True( res.Ok );
				Assert.True( res.Value );
			} );

	[Fact]
	public async Task EntryFileService_OpenLatestRemoteAsync_BlocksLaunchIfPdmLockAcquiredMidDownload()
	{
		using RpcGate gate = new();
		await using OdooTestHost host = OdooMock.Create()
			.WithVersionRead( 701, "preview.txt", "preview-race"u8.ToArray(), gate ).Host();
		PdmOperationLock opLock = new();

		Task previewTask = Task.Run( () => new EntryFileService( opLock ).OpenLatestRemoteAsync( 700 ) );
		gate.WaitStarted();
		using IDisposable commitLease = opLock.AcquireOrThrow( "Commit" );
		gate.Release();
		await Assert.ThrowsAsync<PdmOperationInProgressException>( () => previewTask.Wait5s() );
	}

	[Fact]
	public void ClearResumableDownload_AcquiresAndReleasesLock_AndSupportsReentrancy()
	{
		using ScopedOdooEnvironment env = new( "http://127.0.0.1:1" );
		PdmOperationLock opLock = new();
		List<(bool Locked, string? Op)> transitions = [];
		opLock.StateChanged += () => transitions.Add( ( opLock.IsLocked, opLock.ActiveOperation ) );

		PdmWorkflowService workflow = env.Workflow( opLock: opLock );
		workflow.ClearResumableDownload();
		Assert.Equal( [ ( true, "Clear Saved Download" ), ( false, null ) ], transitions );
		Assert.False( opLock.IsLocked );

		transitions.Clear();
		using( IDisposable outer = opLock.AcquireOrThrow( "Clear Saved Download" ) )
		{
			workflow.ClearResumableDownload();
			Assert.True( opLock.IsLocked );
		}
		Assert.Equal( [ ( true, "Clear Saved Download" ), ( false, null ) ], transitions );
		Assert.False( opLock.IsLocked );
	}

	[Fact]
	public void PdmOperationInProgressException_FromMessage_AndLockMetadata_WorkAsExpected()
	{
		const string preformatted = "Cannot start Checkout while Get Latest is running.";
		PdmOperationInProgressException preserved = PdmOperationInProgressException.FromMessage( preformatted );
		Assert.Equal( preformatted, preserved.Message );

		PdmOperationInProgressException fallback = PdmOperationInProgressException.FromMessage( "   ", "Get Latest", "Checkout" );
		Assert.Equal( PdmOperationInProgressException.FormatBusy( "Get Latest", "Checkout" ), fallback.Message );

		PdmOperationLock opLock = new();
		Assert.Null( opLock.Current );
		using( IDisposable? lease = opLock.TryAcquire( "Get Latest", "caller-42" ) ) {
			Assert.NotNull( lease );
			OperationLockInfo? info = opLock.Current;
			Assert.NotNull( info );
			Assert.False( string.IsNullOrWhiteSpace( info!.OperationId ) );
			Assert.Equal( "Get Latest", info.OperationName );
			Assert.Equal( "caller-42", info.CallerId );
		}
		Assert.Null( opLock.Current );
	}

	[Fact]
	public async Task OuterScopedAcquire_AllowsReentrantGetLatestAndCheckoutWorkflows()
	{
		byte[] payload = "reentrant-lock"u8.ToArray();
		await using OdooTestHost host = OdooMock.Create()
			.WithVersionRead( 401, "box.txt", payload, entryId: 301, withRootDir: true )
			.OnRows( HpEntry.ModelName, "search_read",
				OdooRows.Entry( 301, "box.txt", 401, @"root\box.txt", checkoutUser: false ) )
			.On( HpVersion.ModelName, "checkout_entry", true )
			.Host().WithNode();

		PdmOperationLock opLock = new();
		PdmWorkflowService workflow = host.Workflow( opLock: opLock );

		using( IDisposable? lease = opLock.TryAcquire( "Get Latest" ) ) {
			Assert.NotNull( lease );
			await workflow.GetLatestAsync( [ 301 ] );
			Assert.True( opLock.IsHeldByCurrentFlow );
			await TestKit.RunIndependentAsync( () => Assert.Null( opLock.TryAcquire( "Commit" ) ) );
		}
		Assert.False( opLock.IsLocked );

		using( IDisposable? lease = opLock.TryAcquire( "Checkout" ) ) {
			Assert.NotNull( lease );
			await workflow.CheckoutLatestAsync( [ 301 ], includeDependencies: false );
			Assert.True( opLock.IsHeldByCurrentFlow );
			await TestKit.RunIndependentAsync( () => Assert.Null( opLock.TryAcquire( "Commit" ) ) );
		}
		Assert.False( opLock.IsLocked );
	}

	[Fact]
	public async Task OdooLookupCache_LoadAsync_HonorsCancellationTokenMidRpc()
	{
		using RpcGate gate = new();
		await using OdooTestHost host = OdooMock.Create()
			.Default( _ => gate.Enter<object>( Array.Empty<object>() ) ).Host();

		using CancellationTokenSource cts = new();
		Task<OdooLookupCache> loadTask = OdooLookupCache.LoadAsync( cts.Token );
		gate.WaitStarted( "OdooLookupCache.LoadAsync did not issue RPC" );
		cts.Cancel();
		await Assert.ThrowsAnyAsync<OperationCanceledException>( () => loadTask.Wait5s() );
	}

	[Fact]
	public async Task AutomationRegistry_SettingsSet_InvalidArgs_DoesNotAcquireOrLeakLock()
	{
		using ScopedOdooEnvironment env = new( "http://127.0.0.1:1" );
		var (opLock, changes) = TrackedLock();
		JsonFileSettingsProvider settings = new( Path.Combine( env.Vault, "settings.json" ) );
		AutomationRegistry registry = CreateAutomationRegistry( env, opLock, settings );

		await registry.InvokeErrorAsync( "settings.set", """{"key":"OnlyKey"}""", AutomationErrorCodes.InvalidArguments );
		Assert.Equal( 0, changes() );
		Assert.False( opLock.IsLocked );
	}
}