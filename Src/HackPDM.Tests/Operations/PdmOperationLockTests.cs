using System.Text;
using System.Text.Json;

using HackPDM.Core.Automation;
using HackPDM.Tests.Characterization;

namespace HackPDM.Tests.Operations;

[Collection( SharedStateCollection.Name )]
public sealed class PdmOperationLockTests
{
	private static MockOdooServer CreateVersionReadServer(
		int versionId, string fileName, byte[] payload,
		ManualResetEventSlim? started = null, ManualResetEventSlim? release = null,
		int? entryId = null, bool supportDirectoryBrowse = false )
		=> new( call =>
		{
			if( entryId is int eid && call.Is( HpVersion.ModelName, "get_recursive_dependency_entries_by_entries" ) )
				return new object[] { eid };
			if( call.Is( HpEntry.ModelName, "related_browse" ) )
				return new object[]
				{
					OdooRows.Version(
						versionId, fileName, payload, entryId: entryId,
						checkoutUser: false, createUid: OdooRows.M2O( 7, "tester" ) ),
				};
			if( call.Is( HpVersion.ModelName, "read" ) )
			{
				started?.Set();
				release?.Wait( TimeSpan.FromSeconds( 10 ) );
				return new object[] { OdooRows.Version( versionId, fileName, payload, includeContents: true ) };
			}
			if( supportDirectoryBrowse && call.Is( HpDirectory.ModelName, "get_children_directories_by_id" ) )
				return new Dictionary<string, object?> { [ "id" ] = 1, [ "name" ] = "root", [ "child_directories" ] = Array.Empty<object>() };
			return Array.Empty<object>();
		} );

	private static AutomationRegistry CreateAutomationRegistry(
		ScopedOdooEnvironment env, PdmOperationLock opLock,
		JsonFileSettingsProvider? settings = null,
		Func<Func<Task>, Task<OperationOutcome>>? trackOperation = null )
	{
		PdmWorkflowService workflow = new( new RecordingReporter(), resumeStore: env.ResumeStore, operationLock: opLock );
		AutomationRegistry registry = new() { Policy = new AutomationPolicy { AllowDestructive = true }, IsLoggedIn = static () => true };
		EntryFileService entryFiles = new( opLock );
		QueryEntryDetails entryDetails = new( opLock );
		CoreAutomationServices services = trackOperation is null
			? new() { Workflow = () => workflow, EntryFiles = entryFiles, EntryDetails = entryDetails, Settings = settings }
			: new()
			{
				Workflow = () => workflow, EntryFiles = entryFiles, EntryDetails = entryDetails,
				Settings = settings, TrackOperation = trackOperation,
			};
		CoreAutomationCommands.Register( registry, services );
		return registry;
	}

	private static async Task AssertAllBusyAsync( AutomationRegistry registry, params (string Command, string Args)[] calls )
	{
		foreach( var (command, args) in calls )
		{
			AutomationResult result = await registry.InvokeAsync( command, args );
			Assert.False( result.Ok, $"Expected '{command}' to be blocked while locked." );
			Assert.Equal( AutomationErrorCodes.Busy, result.ErrorCode );
		}
	}

	private static async Task AssertGatedRpcHoldsLockAsync<TResult>(
		MockOdooServer server,
		ManualResetEventSlim started,
		ManualResetEventSlim release,
		string expectedOpName,
		Func<PdmOperationLock, OdooTestHost, Task<TResult>> runPrimary,
		Func<PdmWorkflowService, Func<Task>[]> getBlockedOps,
		Action<TResult>? assertResult = null )
	{
		await using OdooTestHost host = new( server );
		PdmOperationLock opLock = new();
		PdmWorkflowService workflow = new( new RecordingReporter(), resumeStore: host.ResumeStore, operationLock: opLock );

		Task<TResult> primaryTask = Task.Run( () => runPrimary( opLock, host ) );
		Assert.True( started.Wait( TimeSpan.FromSeconds( 5 ) ), $"{expectedOpName} did not reach RPC" );
		Assert.True( opLock.IsLocked );
		Assert.Equal( expectedOpName, opLock.ActiveOperation );

		try
		{
			foreach( Func<Task> blocked in getBlockedOps( workflow ) )
				await Assert.ThrowsAsync<PdmOperationInProgressException>( blocked );
		}
		finally
		{
			release.Set();
		}

		TResult outcome = await primaryTask.WaitAsync( TimeSpan.FromSeconds( 5 ) );
		assertResult?.Invoke( outcome );
		Assert.False( opLock.IsLocked );
	}

	[Fact]
	public async Task PdmOperationLock_BlocksOtherAsyncFlows_AndReleasesCleanly()
	{
		PdmOperationLock opLock = new();
		int stateChanges = 0;
		opLock.StateChanged += () => Interlocked.Increment( ref stateChanges );

		Assert.False( opLock.IsLocked );
		Assert.Null( opLock.ActiveOperation );
		Assert.False( opLock.IsHeldByCurrentFlow );

		IDisposable? lease = opLock.TryAcquire( "Get Latest" );
		Assert.NotNull( lease );
		Assert.True( opLock.IsLocked );
		Assert.True( opLock.IsHeldByCurrentFlow );
		Assert.Equal( "Get Latest", opLock.ActiveOperation );
		Assert.Equal( 1, stateChanges );

		await TestKit.RunIndependentAsync( () =>
		{
			Assert.True( opLock.IsLocked );
			Assert.False( opLock.IsHeldByCurrentFlow );
			Assert.Null( opLock.TryAcquire( "Commit" ) );

			PdmOperationInProgressException acquireEx = Assert.Throws<PdmOperationInProgressException>( () => opLock.AcquireOrThrow( "Commit" ) );
			Assert.Equal( "Get Latest", acquireEx.ActiveOperation );
			Assert.Equal( "Commit", acquireEx.AttemptedOperation );
			Assert.Contains( "Get Latest", acquireEx.Message );
			Assert.Contains( "Commit", acquireEx.Message );

			PdmOperationInProgressException guardEx = Assert.Throws<PdmOperationInProgressException>( () => opLock.ThrowIfLockedByOther( "Open" ) );
			Assert.Equal( "Get Latest", guardEx.ActiveOperation );
			Assert.Equal( "Open", guardEx.AttemptedOperation );
		} );

		lease!.Dispose();
		lease.Dispose();
		Assert.False( opLock.IsLocked );
		Assert.False( opLock.IsHeldByCurrentFlow );
		Assert.Null( opLock.ActiveOperation );
		Assert.Equal( 2, stateChanges );

		await TestKit.RunIndependentAsync( () =>
		{
			using IDisposable? next = opLock.TryAcquire( "Commit" );
			Assert.NotNull( next );
			Assert.True( opLock.IsLocked );
			Assert.Equal( "Commit", opLock.ActiveOperation );
		} );
		Assert.False( opLock.IsLocked );
		Assert.Equal( 4, stateChanges );
	}

	[Fact]
	public async Task PdmOperationLock_AsyncMethodYield_DoesNotLeakOwnershipBackToCallerThread()
	{
		PdmOperationLock opLock = new();
		TaskCompletionSource resume = new( TaskCreationOptions.RunContinuationsAsynchronously );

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
		PdmOperationLock opLock = new();
		int stateChanges = 0;
		opLock.StateChanged += () => Interlocked.Increment( ref stateChanges );

		using( IDisposable outer = opLock.AcquireOrThrow( "Checkout" ) )
		{
			Assert.Equal( 1, stateChanges );
			await Task.Yield();
			Assert.True( opLock.IsHeldByCurrentFlow );

			using( IDisposable inner = opLock.AcquireOrThrow( "Get Latest" ) )
			{
				Assert.Equal( 1, stateChanges );
				Assert.Equal( "Checkout", opLock.ActiveOperation );
				opLock.ThrowIfLockedByOther( "Open File" );
			}

			Assert.True( opLock.IsLocked );
			Assert.True( opLock.IsHeldByCurrentFlow );
			Assert.Equal( 1, stateChanges );
			await TestKit.RunIndependentAsync( () => Assert.Null( opLock.TryAcquire( "Delete" ) ) );
		}

		Assert.False( opLock.IsLocked );
		Assert.Equal( 2, stateChanges );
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
		using ManualResetEventSlim releaseWinner = new( false );
		int winners = 0;

		Task[] racers = Enumerable.Range( 0, 32 ).Select( i => Task.Run( () =>
		{
			go.Wait();
			using IDisposable? lease = opLock.TryAcquire( $"Op-{i}" );
			if( lease is not null )
			{
				Interlocked.Increment( ref winners );
				releaseWinner.Wait( TimeSpan.FromSeconds( 5 ) );
			}
		} ) ).ToArray();

		go.Set();
		await Task.Delay( 50 );
		Assert.Equal( 1, Volatile.Read( ref winners ) );
		Assert.True( opLock.IsLocked );
		releaseWinner.Set();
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
		using ManualResetEventSlim downloadStarted = new( false );
		using ManualResetEventSlim allowDownloadFinish = new( false );
		await using OdooTestHost host = new( CreateVersionReadServer(
			201, "part.txt", payload, downloadStarted, allowDownloadFinish, entryId: 101, supportDirectoryBrowse: true ) );

		OdooDefaults.Instance.Lookups = new OdooLookupCache { HpDirectoryRoot = new HpDirectory { id = 1, name = "root", IsRecord = true } };
		PdmOperationLock opLock = new();
		PdmWorkflowService workflow = new( new RecordingReporter(), resumeStore: host.ResumeStore, operationLock: opLock );
		EntryFileService entryFiles = new( opLock );
		QueryEntryDetails entryDetails = new( opLock );

		string localFile = host.WriteVaultText( "local.txt", "local" );
		HackFile commitCandidate = HackFile.GetFromPath( localFile )!;
		EntryRow remoteEntry = new()
		{
			Id = 101, LatestId = 201, Name = "part.txt", FullName = @"root\part.txt",
			ReprType = EntryReprType.Both, Status = FileStatus.Ok,
		};
		HpVersion sampleVersion = new() { id = 201, name = "part.txt", windows_complete_name = @"root\part.txt" };

		Task getLatestTask = Task.Run( () => workflow.GetLatestAsync( [ 101 ] ) );
		Assert.True( downloadStarted.Wait( TimeSpan.FromSeconds( 5 ) ), "GetLatest did not reach download RPC" );
		Assert.True( opLock.IsLocked );
		Assert.Equal( "Get Latest", opLock.ActiveOperation );

		try
		{
			Func<Task>[] blockedAsync =
			[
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
				() => entryFiles.ExecuteMoveAsync( sampleVersion, entryFiles.PlanMove( sampleVersion, toTemp: true ) ),
				() => entryDetails.UploadPreviewImageAsync( 201, [ 0x89, 0x50, 0x4E, 0x47 ] ),
			];
			foreach( Func<Task> action in blockedAsync )
				await Assert.ThrowsAsync<PdmOperationInProgressException>( action );

			Action[] blockedSync =
			[
				() => workflow.ClearResumableDownload(),
				() => entryFiles.OpenContainingFolders( [ remoteEntry ] ),
				() => entryFiles.OpenFolder( host.Vault ),
				() => entryFiles.OpenFile( localFile ),
				() => entryFiles.DeleteFiles( [ new FileInfo( localFile ) ] ),
				() => entryFiles.DeleteDirectory( host.Vault ),
			];
			foreach( Action action in blockedSync )
				Assert.Throws<PdmOperationInProgressException>( action );

			Assert.Single( await entryDetails.GetHistoryAsync( remoteEntry ) );
			Assert.NotNull( await entryDetails.GetParentsAsync( remoteEntry ) );
			Assert.NotNull( await entryDetails.GetChildrenAsync( remoteEntry ) );
			Assert.NotNull( await entryDetails.GetPropertiesAsync( remoteEntry ) );
			Assert.Single( await entryDetails.GetVersionInfoAsync( remoteEntry ) );
			Assert.NotNull( await new QueryEntryList().LoadAsync( 1, "root", false, false, CancellationToken.None ) );
			Assert.NotNull( await new QueryTree().LoadAsync( null ) );
		}
		finally
		{
			allowDownloadFinish.Set();
		}

		await getLatestTask.WaitAsync( TimeSpan.FromSeconds( 5 ) );
		Assert.False( opLock.IsLocked );
		Assert.Null( opLock.ActiveOperation );
		Assert.True( File.Exists( Path.Combine( host.Vault, "part.txt" ) ) );
	}

	[Fact]
	public async Task CheckoutLatestAsync_HoldsLockContinuouslyAcrossDownloadAndCheckoutPhases()
	{
		byte[] payload = "checkout-latest"u8.ToArray();
		await using OdooTestHost host = new( call =>
		{
			if( call.Is( HpVersion.ModelName, "get_recursive_dependency_entries_by_entries" ) )
				return new object[] { 301 };
			if( call.Is( HpEntry.ModelName, "related_browse" ) )
				return new object[] { OdooRows.Version( 401, "box.txt", payload, entryId: 301, checkoutUser: false ) };
			if( call.Is( HpVersion.ModelName, "read" ) )
				return new object[] { OdooRows.Version( 401, "box.txt", payload, includeContents: true ) };
			if( call.Is( HpEntry.ModelName, "search_read" ) )
				return new object[] { OdooRows.Entry( 301, "box.txt", 401, @"root\box.txt", checkoutUser: false ) };
			return call.Is( HpVersion.ModelName, "checkout_entry" ) ? true : Array.Empty<object>();
		} );

		PdmOperationLock opLock = new();
		List<bool> transitions = [];
		opLock.StateChanged += () => transitions.Add( opLock.IsLocked );

		await new PdmWorkflowService( new RecordingReporter(), resumeStore: host.ResumeStore, operationLock: opLock )
			.CheckoutLatestAsync( [ 301 ] );

		Assert.Equal( [ true, false ], transitions );
		Assert.False( opLock.IsLocked );
	}

	[Fact]
	public async Task CommitInProgress_RemainsLockedWhilePaused_AndReleasesOnCancel()
	{
		using ManualResetEventSlim commitCreated = new( false );
		RecordingReporter reporter = new( pausable: true );

		await using OdooTestHost host = new( call =>
		{
			if( call.Is( HpPDMCommit.ModelName, "create" ) )
			{
				reporter.PauseController?.RequestPause();
				commitCreated.Set();
				return 77;
			}
			return call.Is( HpPDMCommit.ModelName, "clear_commit" ) ? true : Array.Empty<object>();
		} );

		string filePath = host.WriteVaultText( "paused.txt", "paused payload" );
		PdmOperationLock opLock = new();
		PdmWorkflowService workflow = new( reporter, resumeStore: host.ResumeStore, operationLock: opLock );

		Task commitTask = Task.Run( () => workflow.CommitAsync( [ HackFile.GetFromPath( filePath )! ] ) );
		Assert.True( commitCreated.Wait( TimeSpan.FromSeconds( 5 ) ) );
		await TestKit.WaitUntilAsync( () => reporter.PauseController?.State == OperationPauseState.Paused );

		Assert.Equal( OperationPauseState.Paused, reporter.PauseController?.State );
		Assert.True( opLock.IsLocked );
		Assert.Equal( "Commit", opLock.ActiveOperation );
		await Assert.ThrowsAsync<PdmOperationInProgressException>( () => workflow.LogicalDeleteAsync( [ 1 ] ) );

		reporter.Cancel();
		await commitTask.WaitAsync( TimeSpan.FromSeconds( 5 ) );
		Assert.False( opLock.IsLocked );
		Assert.Null( opLock.ActiveOperation );
	}

	[Fact]
	public async Task UnCheckoutAndDelete_ReleaseLockEvenWhenRpcErrors()
	{
		await using OdooTestHost host = new( _ => JsonRpc.Error( "ServerError", "boom" ) );
		PdmOperationLock opLock = new();
		PdmWorkflowService workflow = new( new RecordingReporter(), resumeStore: host.ResumeStore, operationLock: opLock );

		await workflow.UnCheckoutAsync( [ 10 ] );
		Assert.False( opLock.IsLocked );
		await workflow.LogicalDeleteAsync( [ 10 ] );
		Assert.False( opLock.IsLocked );
		await workflow.PermanentDeleteAsync( [ 10 ] );
		Assert.False( opLock.IsLocked );
	}

	[Fact]
	public async Task AutomationRegistry_ReturnsBusyError_ForMutatingAndOpenCommands_WhenLocked()
	{
		await using OdooTestHost host = new( _ => Array.Empty<object>() );
		string localFile = host.WriteVaultText( "auto.txt", "auto" );
		PdmOperationLock opLock = new();
		JsonFileSettingsProvider settings = new( Path.Combine( host.Vault, "settings.json" ) );
		settings.Set( "SampleKey", "before" );
		AutomationRegistry registry = CreateAutomationRegistry( host.Env, opLock, settings );

		await using( await TestKit.HoldLockAsync( opLock, "Commit" ) )
		{
			await AssertAllBusyAsync( registry,
				( "pdm.get_latest", """{"entry_ids":[1]}""" ),
				( "pdm.checkout", """{"entry_ids":[1]}""" ),
				( "pdm.undo_checkout", """{"entry_ids":[1]}""" ),
				( "pdm.commit", $$"""{"paths":[{{JsonSerializer.Serialize( localFile )}}]}""" ),
				( "pdm.delete", """{"entry_ids":[1]}""" ),
				( "pdm.restore", """{"directory_id":1}""" ),
				( "pdm.permanent_delete", """{"entry_ids":[1]}""" ),
				( "pdm.download_versions", """{"version_ids":[1]}""" ),
				( "pdm.resume_download", "{}" ),
				( "pdm.clear_resumable_download", "{}" ),
				( "files.open", $$"""{"path":{{JsonSerializer.Serialize( localFile )}}}""" ),
				( "files.open", """{"entry_id":1}""" ),
				( "files.open_folder", $$"""{"path":{{JsonSerializer.Serialize( host.Vault )}}}""" ),
				( "entries.upload_preview", """{"version_id":1,"base64":"AAAA"}""" ),
				( "settings.set", """{"key":"SampleKey","value":"mutated"}""" ) );
			Assert.Equal( "before", settings.Get<string>( "SampleKey" ) );

			(string Cmd, string Args)[] readOnlyCalls =
			[
				( "entries.history", """{"entry_id":1}""" ),
				( "entries.properties", """{"entry_id":1}""" ),
				( "settings.get", """{"key":"SampleKey"}""" ),
			];
			foreach( var (cmd, args) in readOnlyCalls )
			{
				AutomationResult allowed = await registry.InvokeAsync( cmd, args );
				Assert.True( allowed.Ok, allowed.ErrorMessage );
			}
		}

		AutomationResult afterRelease = await registry.InvokeAsync( "settings.set", """{"key":"SampleKey","value":"after"}""" );
		Assert.True( afterRelease.Ok, afterRelease.ErrorMessage );
		Assert.Equal( "after", settings.Get<string>( "SampleKey" ) );
		Assert.False( opLock.IsLocked );
	}

	[Fact]
	public async Task AutomationRegistry_BlockedPdmCommands_DoNotEmitOperationEventsOrInvokeTracker()
	{
		await using OdooTestHost host = new( _ => Array.Empty<object>() );
		host.WriteVaultText( "blocked.txt", "blocked" );

		PdmOperationLock opLock = new();
		int trackCalls = 0;
		AutomationRegistry registry = CreateAutomationRegistry( host.Env, opLock, trackOperation: async op =>
		{
			Interlocked.Increment( ref trackCalls );
			await op().ConfigureAwait( false );
			return new OperationOutcome( true, false, false );
		} );

		long seqBefore = registry.Events.LastSequence;
		await using( await TestKit.HoldLockAsync( opLock, "Get Latest" ) )
		{
			await AssertAllBusyAsync( registry,
				( "pdm.restore", """{"directory_id":1}""" ),
				( "pdm.permanent_delete", """{"entry_ids":[1]}""" ),
				( "pdm.download_versions", """{"version_ids":[1]}""" ),
				( "pdm.resume_download", "{}" ),
				( "pdm.get_latest", """{"entry_ids":[1]}""" ),
				( "pdm.checkout", """{"entry_ids":[1]}""" ),
				( "pdm.undo_checkout", """{"entry_ids":[1]}""" ),
				( "pdm.delete", """{"entry_ids":[1]}""" ) );

			Assert.Equal( 0, Volatile.Read( ref trackCalls ) );
			Assert.DoesNotContain( registry.Events.Since( seqBefore, 200 ), e => e.Kind is "operation.started" or "operation.completed" );
		}
	}

	[Fact]
	public async Task EntryFileService_DownloadVersionAsync_HoldsLockWhileActive_AndBlocksConcurrentPdmOperations()
	{
		byte[] payload = "version-download-lock"u8.ToArray();
		using ManualResetEventSlim started = new( false );
		using ManualResetEventSlim release = new( false );
		HpVersion version = new()
		{
			id = 501, name = "ver.txt", checksum = TestKit.Sha1Hex( payload ),
			file_size = payload.Length, windows_complete_name = @"root\ver.txt",
		};

		await AssertGatedRpcHoldsLockAsync(
			CreateVersionReadServer( 501, "ver.txt", payload, started, release ),
			started, release, "Download Version",
			( opLock, _ ) => new EntryFileService( opLock ).DownloadVersionAsync( version, toTemp: false ),
			wf => [ () => wf.LogicalDeleteAsync( [ 1 ] ), () => wf.GetLatestAsync( [ 1 ] ) ],
			path => Assert.False( string.IsNullOrEmpty( path ) ) );
	}

	[Fact]
	public async Task EntryDetailsService_UploadPreviewImageAsync_HoldsLockWhileActive_AndBlocksConcurrentPdmOperations()
	{
		byte[] pngBytes = [ 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52 ];
		using ManualResetEventSlim started = new( false );
		using ManualResetEventSlim release = new( false );
		MockOdooServer server = new( call =>
		{
			if( !call.Is( HpVersion.ModelName, "write" ) )
				return Array.Empty<object>();
			started.Set();
			release.Wait( TimeSpan.FromSeconds( 10 ) );
			return true;
		} );

		await AssertGatedRpcHoldsLockAsync(
			server, started, release, "Upload Preview Image",
			( opLock, _ ) => new QueryEntryDetails( opLock ).UploadPreviewImageAsync( 601, pngBytes ),
			wf => [ () => wf.GetLatestAsync( [ 1 ] ), () => wf.CheckoutAsync( [ 1 ] ) ],
			res =>
			{
				Assert.True( res.Ok );
				Assert.True( res.Value );
			} );
	}

	[Fact]
	public async Task EntryFileService_OpenLatestRemoteAsync_BlocksLaunchIfPdmLockAcquiredMidDownload()
	{
		byte[] payload = "preview-race"u8.ToArray();
		using ManualResetEventSlim readStarted = new( false );
		using ManualResetEventSlim allowReadFinish = new( false );
		await using OdooTestHost host = new( CreateVersionReadServer( 701, "preview.txt", payload, readStarted, allowReadFinish ) );
		PdmOperationLock opLock = new();

		Task previewTask = Task.Run( () => new EntryFileService( opLock ).OpenLatestRemoteAsync( 700 ) );
		Assert.True( readStarted.Wait( TimeSpan.FromSeconds( 5 ) ) );

		using IDisposable commitLease = opLock.AcquireOrThrow( "Commit" );
		allowReadFinish.Set();
		await Assert.ThrowsAsync<PdmOperationInProgressException>( () => previewTask.WaitAsync( TimeSpan.FromSeconds( 5 ) ) );
	}

	[Fact]
	public void ClearResumableDownload_AcquiresAndReleasesLock_AndSupportsReentrancy()
	{
		using ScopedOdooEnvironment env = new( "http://127.0.0.1:1" );
		PdmOperationLock opLock = new();
		List<(bool Locked, string? Op)> transitions = [];
		opLock.StateChanged += () => transitions.Add( ( opLock.IsLocked, opLock.ActiveOperation ) );

		PdmWorkflowService workflow = new( new RecordingReporter(), resumeStore: env.ResumeStore, operationLock: opLock );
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
	public async Task OdooLookupCache_LoadAsync_HonorsCancellationTokenMidRpc()
	{
		using ManualResetEventSlim rpcStarted = new( false );
		using ManualResetEventSlim releaseServer = new( false );
		await using OdooTestHost host = new( _ =>
		{
			rpcStarted.Set();
			releaseServer.Wait( TimeSpan.FromSeconds( 10 ) );
			return Array.Empty<object>();
		} );

		using CancellationTokenSource cts = new();
		Task<OdooLookupCache> loadTask = OdooLookupCache.LoadAsync( cts.Token );
		Assert.True( rpcStarted.Wait( TimeSpan.FromSeconds( 5 ) ), "OdooLookupCache.LoadAsync did not issue RPC" );
		cts.Cancel();

		try
		{
			await Assert.ThrowsAnyAsync<OperationCanceledException>( () => loadTask.WaitAsync( TimeSpan.FromSeconds( 5 ) ) );
		}
		finally
		{
			releaseServer.Set();
		}
	}

	[Fact]
	public async Task AutomationRegistry_SettingsSet_InvalidArgs_DoesNotAcquireOrLeakLock()
	{
		using ScopedOdooEnvironment env = new( "http://127.0.0.1:1" );
		PdmOperationLock opLock = new();
		int stateChanges = 0;
		opLock.StateChanged += () => Interlocked.Increment( ref stateChanges );

		JsonFileSettingsProvider settings = new( Path.Combine( env.Vault, "settings.json" ) );
		AutomationRegistry registry = CreateAutomationRegistry( env, opLock, settings );
		AutomationResult missingValue = await registry.InvokeAsync( "settings.set", """{"key":"OnlyKey"}""" );

		Assert.False( missingValue.Ok );
		Assert.Equal( AutomationErrorCodes.InvalidArguments, missingValue.ErrorCode );
		Assert.Equal( 0, Volatile.Read( ref stateChanges ) );
		Assert.False( opLock.IsLocked );
	}
}
