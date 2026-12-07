using System.Security.Cryptography;
using System.Text;

using HackPDM.Core.Automation;
using HackPDM.Tests.Characterization;
using HackPDM.Tests.Integration;

namespace HackPDM.Tests.Operations;

[Collection( SharedStateCollection.Name )]
public sealed class PdmOperationLockTests
{
	private static string Sha1Hex( byte[] bytes ) => Convert.ToHexStringLower( SHA1.HashData( bytes ) );

	private static Task RunIndependentAsync( Action action )
	{
		using( ExecutionContext.SuppressFlow() )
			return Task.Run( action );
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
		Assert.Equal( "Get Latest", opLock.ActiveOperation );
		Assert.True( opLock.IsHeldByCurrentFlow );
		Assert.Equal( 1, stateChanges );

		// Independent async flow cannot acquire or pass ThrowIfLockedByOther.
		await RunIndependentAsync( () =>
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

		// Dispose is idempotent.
		lease!.Dispose();
		lease.Dispose();

		Assert.False( opLock.IsLocked );
		Assert.Null( opLock.ActiveOperation );
		Assert.False( opLock.IsHeldByCurrentFlow );
		Assert.Equal( 2, stateChanges );

		// Subsequent async flow can now acquire.
		await RunIndependentAsync( () =>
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

		// Calling StartOperationAsync synchronously acquires the lock and yields at await, just like a UI button click.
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

			// Inner disposed, outer still holds lock.
			Assert.True( opLock.IsLocked );
			Assert.True( opLock.IsHeldByCurrentFlow );
			Assert.Equal( 1, stateChanges );
			await RunIndependentAsync( () => Assert.Null( opLock.TryAcquire( "Delete" ) ) );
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
			{
				// Spawning a task inside StateChanged must NOT inherit lock ownership.
				sneakyAcquire = Task.Run( () =>
				{
					using IDisposable? stolen = opLock.TryAcquire( "Sneaky" );
					return stolen is not null;
				} );
			}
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
		byte[] payload = Encoding.UTF8.GetBytes( "part-data-v1" );
		string checksum = Sha1Hex( payload );
		using ManualResetEventSlim downloadStarted = new( false );
		using ManualResetEventSlim allowDownloadFinish = new( false );

		await using MockOdooServer server = new( call =>
		{
			if( call.Model == HpVersion.ModelName && call.ModelMethod == "get_recursive_dependency_entries_by_entries" )
				return new object[] { 101 };

			if( call.Model == HpEntry.ModelName && call.ModelMethod == "related_browse" )
			{
				// Used by GetLatestVersionsAsync AND EntryDetailsService.GetHistoryAsync / GetParentsAsync / GetChildrenAsync / GetPropertiesAsync / GetVersionInfoAsync
				return new object[]
				{
					new Dictionary<string, object?>
					{
						[ "id" ] = 201,
						[ "name" ] = "part.txt",
						[ "checksum" ] = checksum,
						[ "file_size" ] = payload.Length,
						[ "windows_complete_name" ] = @"root\part.txt",
						[ "entry_id" ] = new object[] { 101, "part.txt" },
						[ "checkout_user" ] = false,
						[ "create_uid" ] = new object[] { 7, "tester" },
					},
				};
			}

			if( call.Model == HpVersion.ModelName && call.ModelMethod == "read" )
			{
				downloadStarted.Set();
				allowDownloadFinish.Wait( TimeSpan.FromSeconds( 10 ) );
				return new object[]
				{
					new Dictionary<string, object?>
					{
						[ "id" ] = 201,
						[ "name" ] = "part.txt",
						[ "checksum" ] = checksum,
						[ "file_size" ] = payload.Length,
						[ "file_contents" ] = Convert.ToBase64String( payload ),
					},
				};
			}

			if( call.Model == HpDirectory.ModelName && call.ModelMethod == "get_entries" )
				return Array.Empty<object>();

			if( call.Model == HpDirectory.ModelName && call.ModelMethod == "get_children_directories_by_id" )
				return new Dictionary<string, object?>
				{
					[ "id" ] = 1,
					[ "name" ] = "root",
					[ "child_directories" ] = Array.Empty<object>(),
				};

			return Array.Empty<object>();
		} );

		using ScopedOdooEnvironment env = new( server.BaseUrl );
		OdooDefaults.Instance.Lookups = new OdooLookupCache
		{
			HpDirectoryRoot = new HpDirectory { id = 1, name = "root", IsRecord = true },
		};
		PdmOperationLock opLock = new();
		RecordingReporter reporter = new();
		PdmWorkflowService workflow = new( reporter, resumeStore: env.ResumeStore, operationLock: opLock );
		EntryFileService entryFiles = new( opLock );
		EntryDetailsService entryDetails = new( opLock );
		EntryListService entryList = new();
		DirectoryTreeService dirTree = new();

		string localFile = Path.Combine( env.Vault, "local.txt" );
		await File.WriteAllTextAsync( localFile, "local" );
		HackFile commitCandidate = HackFile.GetFromPath( localFile )!;
		EntryRow remoteEntry = new() { Id = 101, LatestId = 201, Name = "part.txt", FullName = @"root\part.txt", ReprType = EntryReprType.Both, Status = FileStatus.Ok };
		HpVersion sampleVersion = new() { id = 201, name = "part.txt", windows_complete_name = @"root\part.txt" };

		Task getLatestTask = Task.Run( () => workflow.GetLatestAsync( [ 101 ] ) );
		Assert.True( downloadStarted.Wait( TimeSpan.FromSeconds( 5 ) ), "GetLatest did not reach download RPC" );
		Assert.True( opLock.IsLocked );
		Assert.Equal( "Get Latest", opLock.ActiveOperation );

		try
		{
			// 1. All other PDM workflow functions are blocked (including empty-list calls)
			await Assert.ThrowsAsync<PdmOperationInProgressException>( () => workflow.GetLatestAsync( [ 101 ] ) );
			await Assert.ThrowsAsync<PdmOperationInProgressException>( () => workflow.GetLatestAsync( [] ) );
			await Assert.ThrowsAsync<PdmOperationInProgressException>( () => workflow.CommitAsync( [ commitCandidate ] ) );
			await Assert.ThrowsAsync<PdmOperationInProgressException>( () => workflow.CommitAsync( [] ) );
			await Assert.ThrowsAsync<PdmOperationInProgressException>( () => workflow.CheckoutAsync( [ 101 ] ) );
			await Assert.ThrowsAsync<PdmOperationInProgressException>( () => workflow.CheckoutLatestAsync( [ 101 ] ) );
			await Assert.ThrowsAsync<PdmOperationInProgressException>( () => workflow.UnCheckoutAsync( [ 101 ] ) );
			await Assert.ThrowsAsync<PdmOperationInProgressException>( () => workflow.LogicalDeleteAsync( [ 101 ] ) );
			await Assert.ThrowsAsync<PdmOperationInProgressException>( () => workflow.PermanentDeleteAsync( [ 101 ] ) );
			await Assert.ThrowsAsync<PdmOperationInProgressException>( () => workflow.RestoreDeletedInDirectoryAsync( 1 ) );
			await Assert.ThrowsAsync<PdmOperationInProgressException>( () => workflow.DownloadVersionsAsync( [ 201 ] ) );
			await Assert.ThrowsAsync<PdmOperationInProgressException>( () => workflow.ResumeDownloadAsync() );
			Assert.Throws<PdmOperationInProgressException>( () => workflow.ClearResumableDownload() );

			// 2. All open / preview-latest / local-delete / version-download / version-move / preview-upload actions are blocked
			await Assert.ThrowsAsync<PdmOperationInProgressException>( () => entryFiles.OpenEntriesAsync( [ remoteEntry ], EntryOpenMode.Open ) );
			await Assert.ThrowsAsync<PdmOperationInProgressException>( () => entryFiles.OpenEntriesAsync( [ remoteEntry ], EntryOpenMode.LatestLocal ) );
			await Assert.ThrowsAsync<PdmOperationInProgressException>( () => entryFiles.OpenEntriesAsync( [ remoteEntry ], EntryOpenMode.LatestRemote ) );
			await Assert.ThrowsAsync<PdmOperationInProgressException>( () => entryFiles.OpenLatestRemoteAsync( 101 ) );
			Assert.Throws<PdmOperationInProgressException>( () => entryFiles.OpenContainingFolders( [ remoteEntry ] ) );
			Assert.Throws<PdmOperationInProgressException>( () => entryFiles.OpenFolder( env.Vault ) );
			Assert.Throws<PdmOperationInProgressException>( () => entryFiles.OpenFile( localFile ) );
			Assert.Throws<PdmOperationInProgressException>( () => entryFiles.DeleteFiles( [ new FileInfo( localFile ) ] ) );
			Assert.Throws<PdmOperationInProgressException>( () => entryFiles.DeleteDirectory( env.Vault ) );
			await Assert.ThrowsAsync<PdmOperationInProgressException>( () => entryFiles.DownloadVersionAsync( sampleVersion, toTemp: true ) );
			await Assert.ThrowsAsync<PdmOperationInProgressException>( () => entryFiles.ExecuteMoveAsync( sampleVersion, entryFiles.PlanMove( sampleVersion, toTemp: true ) ) );
			await Assert.ThrowsAsync<PdmOperationInProgressException>( () => entryDetails.UploadPreviewImageAsync( 201, [ 0x89, 0x50, 0x4E, 0x47 ] ) );

			// 3. Read-only inspection (entries, directory tree, history, parents, children, properties, info) remains available!
			List<HistoryRow> history = await entryDetails.GetHistoryAsync( remoteEntry );
			Assert.Single( history );
			List<ParentRow> parents = await entryDetails.GetParentsAsync( remoteEntry );
			Assert.NotNull( parents );
			List<ChildrenRow> children = await entryDetails.GetChildrenAsync( remoteEntry );
			Assert.NotNull( children );
			List<PropertiesRow> props = await entryDetails.GetPropertiesAsync( remoteEntry );
			Assert.NotNull( props );
			List<VersionRow> info = await entryDetails.GetVersionInfoAsync( remoteEntry );
			Assert.Single( info );
			EntryListResult list = await entryList.LoadAsync( 1, "root", includeDeleted: false, filterUnknownTypes: false, CancellationToken.None );
			Assert.NotNull( list );
			DirectoryNode? tree = await dirTree.LoadAsync( null );
			Assert.NotNull( tree );
		}
		finally
		{
			allowDownloadFinish.Set();
		}

		await getLatestTask.WaitAsync( TimeSpan.FromSeconds( 5 ) );
		Assert.False( opLock.IsLocked );
		Assert.Null( opLock.ActiveOperation );
		Assert.True( File.Exists( Path.Combine( env.Vault, "part.txt" ) ) );
	}

	[Fact]
	public async Task CheckoutLatestAsync_HoldsLockContinuouslyAcrossDownloadAndCheckoutPhases()
	{
		byte[] payload = Encoding.UTF8.GetBytes( "checkout-latest" );
		string checksum = Sha1Hex( payload );

		await using MockOdooServer server = new( call =>
		{
			if( call.Model == HpVersion.ModelName && call.ModelMethod == "get_recursive_dependency_entries_by_entries" )
				return new object[] { 301 };
			if( call.Model == HpEntry.ModelName && call.ModelMethod == "related_browse" )
				return new object[]
				{
					new Dictionary<string, object?>
					{
						[ "id" ] = 401,
						[ "name" ] = "box.txt",
						[ "checksum" ] = checksum,
						[ "file_size" ] = payload.Length,
						[ "windows_complete_name" ] = @"root\box.txt",
						[ "entry_id" ] = new object[] { 301, "box.txt" },
						[ "checkout_user" ] = false,
					},
				};
			if( call.Model == HpVersion.ModelName && call.ModelMethod == "read" )
				return new object[]
				{
					new Dictionary<string, object?>
					{
						[ "id" ] = 401,
						[ "name" ] = "box.txt",
						[ "checksum" ] = checksum,
						[ "file_size" ] = payload.Length,
						[ "file_contents" ] = Convert.ToBase64String( payload ),
					},
				};
			if( call.Model == HpEntry.ModelName && call.ModelMethod == "search_read" )
				return new object[]
				{
					new Dictionary<string, object?>
					{
						[ "id" ] = 301,
						[ "name" ] = "box.txt",
						[ "latest_version_id" ] = new object[] { 401, "box.txt" },
						[ "windows_complete_name" ] = @"root\box.txt",
						[ "checkout_user" ] = false,
					},
				};
			if( call.Model == HpVersion.ModelName && call.ModelMethod == "checkout_entry" )
				return true;
			return Array.Empty<object>();
		} );

		using ScopedOdooEnvironment env = new( server.BaseUrl );
		PdmOperationLock opLock = new();
		List<bool> transitions = [];
		opLock.StateChanged += () => transitions.Add( opLock.IsLocked );

		PdmWorkflowService workflow = new( new RecordingReporter(), resumeStore: env.ResumeStore, operationLock: opLock );
		await workflow.CheckoutLatestAsync( [ 301 ] );

		// Exactly one lock acquisition and one release across both GetLatest and Checkout phases.
		Assert.Equal( [ true, false ], transitions );
		Assert.False( opLock.IsLocked );
	}

	[Fact]
	public async Task CommitInProgress_RemainsLockedWhilePaused_AndReleasesOnCancel()
	{
		using ManualResetEventSlim commitCreated = new( false );
		RecordingReporter reporter = new( pausable: true );

		await using MockOdooServer server = new( call =>
		{
			if( call.Model == HpEntry.ModelName && call.ModelMethod == "search_read" )
				return Array.Empty<object>();
			if( call.Model == HpPDMCommit.ModelName && call.ModelMethod == "create" )
			{
				reporter.PauseController?.RequestPause();
				commitCreated.Set();
				return 77;
			}
			if( call.Model == HpPDMCommit.ModelName && call.ModelMethod == "clear_commit" )
				return true;
			return Array.Empty<object>();
		} );

		using ScopedOdooEnvironment env = new( server.BaseUrl );
		string filePath = Path.Combine( env.Vault, "paused.txt" );
		await File.WriteAllTextAsync( filePath, "paused payload" );

		PdmOperationLock opLock = new();
		PdmWorkflowService workflow = new( reporter, resumeStore: env.ResumeStore, operationLock: opLock );

		Task commitTask = Task.Run( () => workflow.CommitAsync( [ HackFile.GetFromPath( filePath )! ] ) );
		Assert.True( commitCreated.Wait( TimeSpan.FromSeconds( 5 ) ) );

		// Wait until commit reaches Paused state.
		DateTime deadline = DateTime.UtcNow.AddSeconds( 5 );
		while( reporter.PauseController?.State != OperationPauseState.Paused && DateTime.UtcNow < deadline )
			await Task.Delay( 15 );

		Assert.Equal( OperationPauseState.Paused, reporter.PauseController?.State );
		Assert.True( opLock.IsLocked );
		Assert.Equal( "Commit", opLock.ActiveOperation );

		// While paused, another operation is still blocked.
		await Assert.ThrowsAsync<PdmOperationInProgressException>( () => workflow.LogicalDeleteAsync( [ 1 ] ) );

		// Cancel releases the lock cleanly.
		reporter.Cancel();
		await commitTask.WaitAsync( TimeSpan.FromSeconds( 5 ) );
		Assert.False( opLock.IsLocked );
		Assert.Null( opLock.ActiveOperation );
	}

	[Fact]
	public async Task UnCheckoutAndDelete_ReleaseLockEvenWhenRpcErrors()
	{
		await using MockOdooServer server = new( _ => new MockHttpResponse( 200, "OK", JsonRpc.JsonRpcErrorBody( "ServerError", "boom" ) ) );
		using ScopedOdooEnvironment env = new( server.BaseUrl );
		PdmOperationLock opLock = new();
		PdmWorkflowService workflow = new( new RecordingReporter(), resumeStore: env.ResumeStore, operationLock: opLock );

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
		await using MockOdooServer server = new( call =>
		{
			if( call.Model == HpEntry.ModelName && call.ModelMethod == "related_browse" )
				return Array.Empty<object>();
			return Array.Empty<object>();
		} );
		using ScopedOdooEnvironment env = new( server.BaseUrl );
		string localFile = Path.Combine( env.Vault, "auto.txt" );
		await File.WriteAllTextAsync( localFile, "auto" );

		PdmOperationLock opLock = new();
		PdmWorkflowService workflow = new( new RecordingReporter(), resumeStore: env.ResumeStore, operationLock: opLock );
		EntryFileService entryFiles = new( opLock );
		EntryDetailsService entryDetails = new( opLock );
		JsonFileSettingsProvider settings = new( Path.Combine( env.Vault, "settings.json" ) );
		settings.Set( "SampleKey", "before" );

		AutomationRegistry registry = new()
		{
			Policy = new AutomationPolicy { AllowDestructive = true },
			IsLoggedIn = static () => true,
		};
		CoreAutomationCommands.Register( registry, new CoreAutomationServices
		{
			Workflow = () => workflow,
			EntryFiles = entryFiles,
			EntryDetails = entryDetails,
			Settings = settings,
		} );

		// Hold lock on a separate async flow to simulate an active UI PDM operation.
		TaskCompletionSource locked = new( TaskCreationOptions.RunContinuationsAsynchronously );
		TaskCompletionSource release = new( TaskCreationOptions.RunContinuationsAsynchronously );
		Task holder = Task.Run( async () =>
		{
			using IDisposable lease = opLock.AcquireOrThrow( "Commit" );
			locked.TrySetResult();
			await release.Task;
		} );
		await locked.Task.WaitAsync( TimeSpan.FromSeconds( 5 ) );

		try
		{
			(string Command, string Args)[] blocked =
			[
				( "pdm.get_latest", """{"entry_ids":[1]}""" ),
				( "pdm.checkout", """{"entry_ids":[1]}""" ),
				( "pdm.undo_checkout", """{"entry_ids":[1]}""" ),
				( "pdm.commit", $$"""{"paths":[{{System.Text.Json.JsonSerializer.Serialize( localFile )}}]}""" ),
				( "pdm.delete", """{"entry_ids":[1]}""" ),
				( "pdm.restore", """{"directory_id":1}""" ),
				( "pdm.permanent_delete", """{"entry_ids":[1]}""" ),
				( "pdm.download_versions", """{"version_ids":[1]}""" ),
				( "pdm.resume_download", "{}" ),
				( "pdm.clear_resumable_download", "{}" ),
				( "files.open", $$"""{"path":{{System.Text.Json.JsonSerializer.Serialize( localFile )}}}""" ),
				( "files.open", """{"entry_id":1}""" ),
				( "files.open_folder", $$"""{"path":{{System.Text.Json.JsonSerializer.Serialize( env.Vault )}}}""" ),
				( "entries.upload_preview", """{"version_id":1,"base64":"AAAA"}""" ),
				( "settings.set", """{"key":"SampleKey","value":"mutated"}""" ),
			];

			foreach( var (command, args) in blocked )
			{
				AutomationResult result = await registry.InvokeAsync( command, args );
				Assert.False( result.Ok, $"Expected '{command}' to be blocked while locked." );
				Assert.Equal( AutomationErrorCodes.Busy, result.ErrorCode );
			}
			Assert.Equal( "before", settings.Get<string>( "SampleKey" ) );

			// Read-only detail & settings commands remain allowed while locked.
			AutomationResult historyResult = await registry.InvokeAsync( "entries.history", """{"entry_id":1}""" );
			Assert.True( historyResult.Ok, historyResult.ErrorMessage );
			AutomationResult propsResult = await registry.InvokeAsync( "entries.properties", """{"entry_id":1}""" );
			Assert.True( propsResult.Ok, propsResult.ErrorMessage );
			AutomationResult settingsGetResult = await registry.InvokeAsync( "settings.get", """{"key":"SampleKey"}""" );
			Assert.True( settingsGetResult.Ok, settingsGetResult.ErrorMessage );
		}
		finally
		{
			release.TrySetResult();
			await holder.WaitAsync( TimeSpan.FromSeconds( 5 ) );
		}

		// Once the lock is released, settings.set succeeds and does not leak the lock.
		AutomationResult afterRelease = await registry.InvokeAsync( "settings.set", """{"key":"SampleKey","value":"after"}""" );
		Assert.True( afterRelease.Ok, afterRelease.ErrorMessage );
		Assert.Equal( "after", settings.Get<string>( "SampleKey" ) );
		Assert.False( opLock.IsLocked );
	}

	[Fact]
	public async Task AutomationRegistry_BlockedPdmCommands_DoNotEmitOperationEventsOrInvokeTracker()
	{
		await using MockOdooServer server = new( _ => Array.Empty<object>() );
		using ScopedOdooEnvironment env = new( server.BaseUrl );
		string localFile = Path.Combine( env.Vault, "blocked.txt" );
		await File.WriteAllTextAsync( localFile, "blocked" );

		PdmOperationLock opLock = new();
		PdmWorkflowService workflow = new( new RecordingReporter(), resumeStore: env.ResumeStore, operationLock: opLock );
		int trackCalls = 0;

		AutomationRegistry registry = new()
		{
			Policy = new AutomationPolicy { AllowDestructive = true },
			IsLoggedIn = static () => true,
		};
		CoreAutomationCommands.Register( registry, new CoreAutomationServices
		{
			Workflow = () => workflow,
			EntryFiles = new EntryFileService( opLock ),
			EntryDetails = new EntryDetailsService( opLock ),
			TrackOperation = async op =>
			{
				Interlocked.Increment( ref trackCalls );
				await op().ConfigureAwait( false );
				return new OperationOutcome( true, false, false );
			},
		} );

		long seqBefore = registry.Events.LastSequence;
		TaskCompletionSource locked = new( TaskCreationOptions.RunContinuationsAsynchronously );
		TaskCompletionSource release = new( TaskCreationOptions.RunContinuationsAsynchronously );
		Task holder = Task.Run( async () =>
		{
			using IDisposable lease = opLock.AcquireOrThrow( "Get Latest" );
			locked.TrySetResult();
			await release.Task;
		} );
		await locked.Task.WaitAsync( TimeSpan.FromSeconds( 5 ) );

		try
		{
			(string Command, string Args)[] pdmCommands =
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

			foreach( var (command, args) in pdmCommands )
			{
				AutomationResult result = await registry.InvokeAsync( command, args );
				Assert.False( result.Ok, $"Expected '{command}' to be blocked while locked." );
				Assert.Equal( AutomationErrorCodes.Busy, result.ErrorCode );
			}

			Assert.Equal( 0, Volatile.Read( ref trackCalls ) );
			var emitted = registry.Events.Since( seqBefore, 200 );
			Assert.DoesNotContain( emitted, e => e.Kind is "operation.started" or "operation.completed" );
		}
		finally
		{
			release.TrySetResult();
			await holder.WaitAsync( TimeSpan.FromSeconds( 5 ) );
		}
	}

	[Fact]
	public async Task EntryFileService_DownloadVersionAsync_HoldsLockWhileActive_AndBlocksConcurrentPdmOperations()
	{
		byte[] payload = Encoding.UTF8.GetBytes( "version-download-lock" );
		string checksum = Sha1Hex( payload );
		using ManualResetEventSlim readStarted = new( false );
		using ManualResetEventSlim allowFinish = new( false );

		await using MockOdooServer server = new( call =>
		{
			if( call.Model == HpVersion.ModelName && call.ModelMethod == "read" )
			{
				readStarted.Set();
				allowFinish.Wait( TimeSpan.FromSeconds( 10 ) );
				return new object[]
				{
					new Dictionary<string, object?>
					{
						[ "id" ] = 501,
						[ "name" ] = "ver.txt",
						[ "checksum" ] = checksum,
						[ "file_size" ] = payload.Length,
						[ "file_contents" ] = Convert.ToBase64String( payload ),
					},
				};
			}
			return Array.Empty<object>();
		} );

		using ScopedOdooEnvironment env = new( server.BaseUrl );
		PdmOperationLock opLock = new();
		PdmWorkflowService workflow = new( new RecordingReporter(), resumeStore: env.ResumeStore, operationLock: opLock );
		EntryFileService entryFiles = new( opLock );
		HpVersion version = new()
		{
			id = 501,
			name = "ver.txt",
			checksum = checksum,
			file_size = payload.Length,
			windows_complete_name = @"root\ver.txt",
		};

		Task<string> downloadTask = Task.Run( () => entryFiles.DownloadVersionAsync( version, toTemp: false ) );
		Assert.True( readStarted.Wait( TimeSpan.FromSeconds( 5 ) ), "DownloadVersionAsync did not reach RPC" );
		Assert.True( opLock.IsLocked );
		Assert.Equal( "Download Version", opLock.ActiveOperation );

		try
		{
			await Assert.ThrowsAsync<PdmOperationInProgressException>( () => workflow.LogicalDeleteAsync( [ 1 ] ) );
			await Assert.ThrowsAsync<PdmOperationInProgressException>( () => workflow.GetLatestAsync( [ 1 ] ) );
		}
		finally
		{
			allowFinish.Set();
		}

		string dir = await downloadTask.WaitAsync( TimeSpan.FromSeconds( 5 ) );
		Assert.False( string.IsNullOrEmpty( dir ) );
		Assert.False( opLock.IsLocked );
	}

	[Fact]
	public async Task EntryDetailsService_UploadPreviewImageAsync_HoldsLockWhileActive_AndBlocksConcurrentPdmOperations()
	{
		byte[] pngBytes =
		[
			0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
			0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
		];
		using ManualResetEventSlim writeStarted = new( false );
		using ManualResetEventSlim allowFinish = new( false );

		await using MockOdooServer server = new( call =>
		{
			if( call.Model == HpVersion.ModelName && call.ModelMethod == "write" )
			{
				writeStarted.Set();
				allowFinish.Wait( TimeSpan.FromSeconds( 10 ) );
				return true;
			}
			return Array.Empty<object>();
		} );

		using ScopedOdooEnvironment env = new( server.BaseUrl );
		PdmOperationLock opLock = new();
		PdmWorkflowService workflow = new( new RecordingReporter(), resumeStore: env.ResumeStore, operationLock: opLock );
		EntryDetailsService entryDetails = new( opLock );

		Task<Result<bool>> uploadTask = Task.Run( () => entryDetails.UploadPreviewImageAsync( 601, pngBytes ) );
		Assert.True( writeStarted.Wait( TimeSpan.FromSeconds( 5 ) ), "UploadPreviewImageAsync did not reach RPC" );
		Assert.True( opLock.IsLocked );
		Assert.Equal( "Upload Preview Image", opLock.ActiveOperation );

		try
		{
			await Assert.ThrowsAsync<PdmOperationInProgressException>( () => workflow.GetLatestAsync( [ 1 ] ) );
			await Assert.ThrowsAsync<PdmOperationInProgressException>( () => workflow.CheckoutAsync( [ 1 ] ) );
		}
		finally
		{
			allowFinish.Set();
		}

		Result<bool> uploadResult = await uploadTask.WaitAsync( TimeSpan.FromSeconds( 5 ) );
		Assert.True( uploadResult.Ok );
		Assert.True( uploadResult.Value );
		Assert.False( opLock.IsLocked );
	}

	[Fact]
	public async Task EntryFileService_OpenLatestRemoteAsync_BlocksLaunchIfPdmLockAcquiredMidDownload()
	{
		byte[] payload = Encoding.UTF8.GetBytes( "preview-race" );
		string checksum = Sha1Hex( payload );
		using ManualResetEventSlim readStarted = new( false );
		using ManualResetEventSlim allowReadFinish = new( false );

		await using MockOdooServer server = new( call =>
		{
			if( call.Model == HpEntry.ModelName && call.ModelMethod == "related_browse" )
			{
				return new object[]
				{
					new Dictionary<string, object?>
					{
						[ "id" ] = 701,
						[ "name" ] = "preview.txt",
						[ "checksum" ] = checksum,
						[ "file_size" ] = payload.Length,
						[ "windows_complete_name" ] = @"root\preview.txt",
					},
				};
			}
			if( call.Model == HpVersion.ModelName && call.ModelMethod == "read" )
			{
				readStarted.Set();
				allowReadFinish.Wait( TimeSpan.FromSeconds( 10 ) );
				return new object[]
				{
					new Dictionary<string, object?>
					{
						[ "id" ] = 701,
						[ "name" ] = "preview.txt",
						[ "checksum" ] = checksum,
						[ "file_size" ] = payload.Length,
						[ "file_contents" ] = Convert.ToBase64String( payload ),
					},
				};
			}
			return Array.Empty<object>();
		} );

		using ScopedOdooEnvironment env = new( server.BaseUrl );
		PdmOperationLock opLock = new();
		EntryFileService entryFiles = new( opLock );

		Task previewTask = Task.Run( () => entryFiles.OpenLatestRemoteAsync( 700 ) );
		Assert.True( readStarted.Wait( TimeSpan.FromSeconds( 5 ) ) );

		// A PDM operation acquires the lock while the remote preview download is still in flight.
		using IDisposable commitLease = opLock.AcquireOrThrow( "Commit" );
		allowReadFinish.Set();

		// OpenFile must reject launching the downloaded file while Commit holds the lock.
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

		// Re-entrant call from a caller already holding the lock succeeds without double-unlocking.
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

		await using MockOdooServer server = new( _ =>
		{
			rpcStarted.Set();
			releaseServer.Wait( TimeSpan.FromSeconds( 10 ) );
			return Array.Empty<object>();
		} );

		using ScopedOdooEnvironment env = new( server.BaseUrl );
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

		PdmWorkflowService workflow = new( new RecordingReporter(), resumeStore: env.ResumeStore, operationLock: opLock );
		JsonFileSettingsProvider settings = new( Path.Combine( env.Vault, "settings.json" ) );
		AutomationRegistry registry = new() { IsLoggedIn = static () => true };
		CoreAutomationCommands.Register( registry, new CoreAutomationServices
		{
			Workflow = () => workflow,
			EntryFiles = new EntryFileService( opLock ),
			EntryDetails = new EntryDetailsService( opLock ),
			Settings = settings,
		} );

		AutomationResult missingValue = await registry.InvokeAsync( "settings.set", """{"key":"OnlyKey"}""" );
		Assert.False( missingValue.Ok );
		Assert.Equal( AutomationErrorCodes.InvalidArguments, missingValue.ErrorCode );
		Assert.Equal( 0, Volatile.Read( ref stateChanges ) );
		Assert.False( opLock.IsLocked );
	}
}
