using System.Collections.Concurrent;

using HackPDM.Core.Credentials;

namespace HackPDM.Tests.Operations;

[Collection( SharedStateCollection.Name )]
public sealed class AuditCorePdmOpsFixTests
{
	// H-01: Unreadable local file during strictLatest Get Latest must fail closed, never queue overwrite.
	[Fact]
	public async Task H01_FilterVersionsToDownloadAsync_UnreadableLocalFile_FailsClosedAndDoesNotQueue()
	{
		using ScopedOdooEnvironment env = new();
		string localPath = env.WriteVaultText( "Sub/locked.txt", "uncommitted-local-edits" );
		byte[] serverBytes = "server-latest-bytes"u8.ToArray();
		HpVersion version = TestKit.HpVer( 101, "locked.txt", serverBytes, winPath: "Sub" );

		OpDownload.DownloadSummary summary = new();
		MockStatusLogger log = new();

		using( FileStream exclusiveLock = new( localPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None ) ) {
			List<HpVersion> toDownload = await OpDownload.FilterVersionsToDownloadAsync(
				[ version ], CancellationToken.None, summary, log.Log );

			Assert.Empty( toDownload );
			Assert.Equal( 0, summary.Skipped );
			Assert.Contains( 101, summary.FailedIds );
			Assert.Single( summary.Failed );
			Assert.True( log.HasMessageContaining( "Could not read local file" ) );
		}

		Assert.Equal( "uncommitted-local-edits", File.ReadAllText( localPath ) );
	}

	// H-02: RPC failure when verifying local modifications must fail closed in FindModifiedLocalPathsAsync and ReleaseCheckoutsAsync.
	[Fact]
	public async Task H02_UndoCheckoutVerification_PropagatesVersionReadRpcErrors_WithoutClearingCheckout()
	{
		await using OdooTestHost host = OdooMock.Create()
			.OnError( HpVersion.ModelName, "read", "odoo.exceptions.AccessError", "version read denied" )
			.On( HpEntry.ModelName, "write", true )
			.Host();

		string localPath = host.WriteVaultText( "part.txt", "modified-locally" );
		HpEntry entry = new()
		{
			id = 40,
			name = "part.txt",
			windows_complete_name = @"root\part.txt",
			checkout_user = new Many2One { id = 10, name = "testuser" },
			latest_version_id = new Many2One { id = 50, name = "v1" },
		};

		OdooException findError = await Assert.ThrowsAsync<OdooException>(
			() => OpCheckout.FindModifiedLocalPathsAsync( [ entry ], CancellationToken.None ) );
		Assert.Contains( "version read denied", findError.Message );

		OdooException releaseError = await Assert.ThrowsAsync<OdooException>(
			() => VersionFileService.ReleaseCheckoutsAsync(
				[ entry ], currentUserId: 10, verifyLocalChanges: true, revertLocalChanges: true ) );
		Assert.Contains( "version read denied", releaseError.Message );

		Assert.DoesNotContain( host.Calls, c => c.Is( HpEntry.ModelName, "write" ) );
		Assert.False( new FileInfo( localPath ).IsReadOnly );
	}

	// H-02: Missing version metadata in IsLocalFileModified must conservatively treat existing local files as modified,
	// while verifyLocalChanges: false (OpCommit unchanged check-in) still marks files read-only.
	[Fact]
	public async Task H02_IsLocalFileModified_MissingMetadata_IsConservative_AndUnverifiedCommitCheckInMarksReadOnly()
	{
		await using OdooTestHost host = OdooMock.Create()
			.OnRows( HpVersion.ModelName, "read" )
			.On( HpEntry.ModelName, "write", true )
			.Host();

		string missingMetaPath = host.WriteVaultText( "missing_meta.txt", "local-edits" );
		HpEntry missingMetaEntry = new()
		{
			id = 41,
			name = "missing_meta.txt",
			windows_complete_name = @"root\missing_meta.txt",
			checkout_user = new Many2One { id = 10, name = "testuser" },
			latest_version_id = new Many2One { id = 51, name = "v1" },
		};

		Assert.True( VersionFileService.IsLocalFileModified(
			missingMetaEntry, new Dictionary<int, HpVersion>(), out string? resolvedPath, out HpVersion? latestVer ) );
		Assert.Equal( missingMetaPath, resolvedPath );
		Assert.Null( latestVer );

		List<string> modifiedPaths = await OpCheckout.FindModifiedLocalPathsAsync(
			[ missingMetaEntry ], CancellationToken.None );
		Assert.Single( modifiedPaths, missingMetaPath );

		(int released, int kept) = await VersionFileService.ReleaseCheckoutsAsync(
			[ missingMetaEntry ], currentUserId: 10, verifyLocalChanges: true, revertLocalChanges: false );
		Assert.Equal( 1, released );
		Assert.Equal( 1, kept );
		Assert.False( new FileInfo( missingMetaPath ).IsReadOnly );

		string unchangedPath = host.WriteVaultText( "unchanged.txt", "committed-content" );
		HpEntry unchangedEntry = new()
		{
			id = 42,
			name = "unchanged.txt",
			windows_complete_name = @"root\unchanged.txt",
			checkout_user = new Many2One { id = 10, name = "testuser" },
			latest_version_id = new Many2One { id = 52, name = "v1" },
		};

		(int releasedUnverified, int keptUnverified) = await VersionFileService.ReleaseCheckoutsAsync(
			[ unchangedEntry ], currentUserId: 10, verifyLocalChanges: false, revertLocalChanges: false );
		Assert.Equal( 1, releasedUnverified );
		Assert.Equal( 0, keptUnverified );
		Assert.True( new FileInfo( unchangedPath ).IsReadOnly );
	}

	// H-03: EnterScopeAsync atomically checks pause state and increments work units so no work runs after Paused.
	[Fact]
	public async Task H03_EnterScopeAsync_BlocksWhilePaused_AndNeverStartsWorkAfterPausedState()
	{
		OperationPauseController controller = new();
		controller.RequestPause();
		Assert.Equal( OperationPauseState.Paused, controller.State );

		using ManualResetEventSlim workerEntered = new( false );
		using ManualResetEventSlim scopeAcquired = new( false );
		Task worker = Task.Run( async () => {
			workerEntered.Set();
			using OperationPauseController.WorkScope scope = await OperationPauseController
				.EnterScopeAsync( controller, CancellationToken.None );
			scopeAcquired.Set();
		} );

		Assert.True( workerEntered.Wait( TestKit.Timeout ) );
		Assert.False( scopeAcquired.Wait( 50 ) );

		controller.Resume();
		await worker.Wait5s();
		Assert.True( scopeAcquired.IsSet );

		// Race RequestPause against RunScopedAsync repeatedly: work must never begin after Paused is observed before Resume.
		for( int i = 0; i < 100; i++ ) {
			OperationPauseController raceController = new();
			int pausedEmitted = 0;
			int resumed = 0;
			int workStartedWhilePaused = 0;
			raceController.StateChanged += state => {
				if( state == OperationPauseState.Paused )
					Volatile.Write( ref pausedEmitted, 1 );
			};

			using Barrier barrier = new( 2 );
			using CancellationTokenSource resumeCts = new();
			Task pauseTask = Task.Run( () => {
				barrier.SignalAndWait( TestKit.Timeout );
				raceController.RequestPause();
			} );
			Task workTask = Task.Run( async () => {
				barrier.SignalAndWait( TestKit.Timeout );
				await OperationPauseController.RunScopedAsync( raceController, () => {
					if( ( Volatile.Read( ref pausedEmitted ) != 0 && Volatile.Read( ref resumed ) == 0 )
						|| raceController.State == OperationPauseState.Paused ) {
						Volatile.Write( ref workStartedWhilePaused, 1 );
					}
					return Task.CompletedTask;
				}, resumeCts.Token );
			} );

			await pauseTask.Wait5s();
			Assert.Equal( 0, Volatile.Read( ref workStartedWhilePaused ) );

			Volatile.Write( ref resumed, 1 );
			raceController.Resume();
			await workTask.Wait5s();
			Assert.Equal( 0, Volatile.Read( ref workStartedWhilePaused ) );
		}
	}

	// M-01: MissingChecksum and BadPath must record failures in Failed/FailedIds and NOT inflate Skipped;
	// RunLatestAsync must return Succeeded == false when only MissingChecksum entries exist.
	[Fact]
	public async Task M01_FilterVersionsToDownloadAndRunLatest_RecordMissingChecksumAndBadPathAsFailuresNotSkipped()
	{
		byte[] upToDateBytes = "already-current"u8.ToArray();
		await using OdooTestHost host = OdooMock.Create()
			.On( HpVersion.ModelName, "get_recursive_dependency_entries_by_entries", new[] { 301 } )
			.OnRows( HpEntry.ModelName, "related_browse",
				new
				{
					id = 201,
					name = "no_checksum.bin",
					checksum = false,
					file_size = 10,
					windows_complete_name = @"root\no_checksum.bin",
				} )
			.Host();

		host.WriteVaultBytes( "current.txt", upToDateBytes );

		HpVersion missingChecksum = new()
		{
			id = 201,
			name = "no_checksum.bin",
			checksum = null,
			file_size = 10,
			windows_complete_name = @"root\no_checksum.bin",
		};
		HpVersion badPath = new()
		{
			id = 202,
			name = "escape.txt",
			checksum = TestKit.Sha1Hex( upToDateBytes ),
			file_size = upToDateBytes.Length,
			windows_complete_name = @"root\..\escape.txt",
		};
		HpVersion upToDate = TestKit.HpVer( 203, "current.txt", upToDateBytes, wcn: @"root\current.txt" );

		OpDownload.DownloadSummary summary = new();
		List<HpVersion> toDownload = await OpDownload.FilterVersionsToDownloadAsync(
			[ missingChecksum, badPath, upToDate ], CancellationToken.None, summary );

		Assert.Empty( toDownload );
		Assert.Equal( 1, summary.Skipped );
		Assert.Equal( 2, summary.Failed.Count );
		Assert.Contains( 201, summary.FailedIds );
		Assert.Contains( 202, summary.FailedIds );
		Assert.DoesNotContain( 203, summary.FailedIds );

		RecordingReporter reporter = new();
		OpContext ctx = new( reporter );
		(bool succeeded, _) = await OpDownload.RunLatestAsync(
			[ 301 ], resumeState: null, caption: "Get Latest", getCheckpoint: static () => null, ctx );
		Assert.False( succeeded );
	}

	// M-02: Definitive server JSON-RPC error on start_commit fails immediately (no polling/replay) and cleans up via clear_commit.
	[Fact]
	public async Task M02_ServerCommit_DefinitiveJsonRpcError_FailsImmediatelyWithoutPollingAndClearsCommit()
	{
		await using OdooTestHost host = OdooMock.Commit( commitId: 910 )
			.OnError( HpPDMCommit.ModelName, "start_commit", "odoo.exceptions.UserError", "duplicate entry name" )
			.Host();

		int[] savedDelays = HpPDMCommit.OutcomeRetryDelaysMs;
		HpPDMCommit.OutcomeRetryDelaysMs = [ 5_000, 5_000 ];
		try {
			HpPDMCommit commit = new() { id = 910 };
			(bool committed, string? error, bool outcomeUnknown) = await commit.ServerCommitDetailedAsync();

			Assert.False( committed );
			Assert.False( outcomeUnknown );
			Assert.Contains( "duplicate entry name", error );
			Assert.Single( host.Calls, c => c.Is( HpPDMCommit.ModelName, "start_commit" ) );
			Assert.DoesNotContain( host.Calls, c => c.Is( HpPDMCommit.ModelName, "read" ) );

			host.Server.ClearCalls();
			string localFile = host.WriteVaultText( "newpart.txt", "content" );
			HackFile hack = new( new FileInfo( localFile ) );
			RecordingReporter reporter = new();
			bool workflowOk = await OpCommit.RunWorkflowAsync( [ hack ], new OpContext( reporter ) );

			Assert.False( workflowOk );
			Assert.Single( host.Calls, c => c.Is( HpPDMCommit.ModelName, "start_commit" ) );
			Assert.Contains( host.Calls, c => c.Is( HpPDMCommit.ModelName, "clear_commit" ) );
		} finally {
			HpPDMCommit.OutcomeRetryDelaysMs = savedDelays;
		}
	}

	// M-02: Transport failure with undecided server outcome must skip SafeClearCommitAsync so an in-flight commit is not destroyed.
	[Fact]
	public async Task M02_OpCommit_TransportFailureWithUnknownOutcome_SkipsClearCommit()
	{
		await using OdooTestHost host = OdooMock.Commit( commitId: 911 )
			.On( HpPDMCommit.ModelName, "start_commit",
				new MockHttpResponse( 502, "Bad Gateway", "gateway timeout" ) )
			.On( HpPDMCommit.ModelName, "read",
				OdooRows.CommitOutcome( 911, committed: false, errored: false ) )
			.Host();

		int[] savedDelays = HpPDMCommit.OutcomeRetryDelaysMs;
		HpPDMCommit.OutcomeRetryDelaysMs = [ 1 ];
		try {
			string localFile = host.WriteVaultText( "undecided.txt", "payload" );
			HackFile hack = new( new FileInfo( localFile ) );
			RecordingReporter reporter = new();
			bool workflowOk = await OpCommit.RunWorkflowAsync( [ hack ], new OpContext( reporter ) );

			Assert.False( workflowOk );
			Assert.True( host.Calls.Count( c => c.Is( HpPDMCommit.ModelName, "start_commit" ) ) >= 2 );
			Assert.DoesNotContain( host.Calls, c => c.Is( HpPDMCommit.ModelName, "clear_commit" ) );
		} finally {
			HpPDMCommit.OutcomeRetryDelaysMs = savedDelays;
		}
	}

	// M-03: HTTP 502 with Connection: close and HTTP/1.1 Connection: close must not permanently disable pooling;
	// HTTP/1.1 keep-alive clears an earlier HTTP/1.0 close flag.
	[Fact]
	public async Task M03_OdooTransport_Http502AndHttp11Close_KeepPoolingEnabled_AndKeepAliveClearsHttp10Flag()
	{
		await using MockOdooServer server502 = new( _ => new MockHttpResponse(
			502, "Bad Gateway", "upstream down", CloseConnection: true, HttpVersion: "HTTP/1.1" ) );
		JsonRpcRequest req = new() { Params = new() { Service = "common", Method = "version", Args = [] } };
		await Assert.ThrowsAsync<HttpRequestException>( () => req.SendJsonAsync( server502.JsonRpcUrl, timeout: 5_000 ) );
		Assert.False( OdooTransport.ServerClosesConnections( server502.JsonRpcUrl ) );

		await using MockOdooServer server11Close = new( _ => new MockHttpResponse(
			200, "OK", JsonRpc.SerializeJsonRpcResult( 7 ), CloseConnection: true, HttpVersion: "HTTP/1.1" ) );
		JsonRpcResponse? resp11 = await req.SendJsonAsync( server11Close.JsonRpcUrl, timeout: 5_000 );
		Assert.Equal( 7, resp11?.Result?.GetInt32() );
		Assert.False( OdooTransport.ServerClosesConnections( server11Close.JsonRpcUrl ) );

		int callNum = 0;
		await using MockOdooServer serverUpgrade = new( _ => Interlocked.Increment( ref callNum ) == 1
			? new MockHttpResponse( 200, "OK", JsonRpc.SerializeJsonRpcResult( 1 ), CloseConnection: true, HttpVersion: "HTTP/1.0" )
			: new MockHttpResponse( 200, "OK", JsonRpc.SerializeJsonRpcResult( 2 ), CloseConnection: false, HttpVersion: "HTTP/1.1" ) );
		JsonRpcResponse? first = await req.SendJsonAsync( serverUpgrade.JsonRpcUrl, timeout: 5_000 );
		Assert.Equal( 1, first?.Result?.GetInt32() );
		Assert.True( OdooTransport.ServerClosesConnections( serverUpgrade.JsonRpcUrl ) );

		JsonRpcResponse? second = await req.SendJsonAsync( serverUpgrade.JsonRpcUrl, timeout: 5_000 );
		Assert.Equal( 2, second?.Result?.GetInt32() );
		Assert.False( OdooTransport.ServerClosesConnections( serverUpgrade.JsonRpcUrl ) );
	}

	// M-04: >2 GiB file_size must parse as long? on HpVersion and IrAttachment and route through large chunked downloads.
	[Fact]
	public void M04_HpVersionAndIrAttachment_FileSizeOver2GiB_ParsesAsLongAndRoutesLarge()
	{
		const long threeGiB = 3L * 1024 * 1024 * 1024;
		Assert.Equal( threeGiB, OdooValues.ReadLong( threeGiB ) );
		Assert.Equal( 42L, OdooValues.ReadLong( 42 ) );
		Assert.Null( OdooValues.ReadLong( false ) );
		Assert.Null( OdooValues.ReadLong( null ) );

		using JsonDocument versionDoc = JsonDocument.Parse(
			$$"""[{"id": 500, "name": "huge.sldasm", "file_size": {{threeGiB}}}]""" );
		HpVersion[] versions = Repository<HpVersion>.PopulateFromJson( versionDoc.RootElement );
		HpVersion version = Assert.Single( versions );
		Assert.Equal( threeGiB, version.file_size );
		Assert.True( ContentTransfer.IsLarge( version.file_size ) );

		InterleavedDownloadQueue queue = new( [ version ] );
		TransferThrottle throttle = new();
		Assert.True( queue.TryDequeue( throttle, out List<HpVersion> batch, out bool isLarge ) );
		Assert.True( isLarge );
		Assert.Single( batch, version );

		using JsonDocument attachDoc = JsonDocument.Parse(
			$$"""[{"id": 600, "name": "huge.sldasm", "file_size": {{threeGiB}}}]""" );
		IrAttachment[] attachments = Repository<IrAttachment>.PopulateFromJson( attachDoc.RootElement );
		IrAttachment attachment = Assert.Single( attachments );
		Assert.Equal( threeGiB, attachment.file_size );
	}

	// M-05: Large file download must stage its .part file in the validated destination directory for atomic same-volume rename.
	[Fact]
	public async Task M05_DownloadFileAsync_LargeFile_StagesPartFileInDestinationDirectory()
	{
		byte[] payload = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"u8.ToArray();
		string? observedPartInDestDir = null;
		string destSubDir = "";

		using IDisposable limits = TestKit.TransferLimits( inlineBytes: 16, chunkBytes: 16 );
		await using OdooTestHost host = OdooMock.Create()
			.On( HpVersion.ModelName, "read_contents", call => {
				long offset = call.Args[ 6 ].GetInt64();
				int wanted = call.Args[ 7 ].GetInt32();
				if( offset > 0 && observedPartInDestDir is null && Directory.Exists( destSubDir ) ) {
					string[] parts = Directory.GetFiles( destSubDir, "hackpdm-*.part" );
					if( parts.Length > 0 )
						observedPartInDestDir = parts[ 0 ];
				}
				int take = (int)Math.Min( wanted, Math.Max( 0, payload.Length - offset ) );
				return new { data = Convert.ToBase64String( payload, (int)offset, take ) };
			} )
			.Host();

		destSubDir = Path.Combine( host.Vault, "Sub", "Nested" );
		HpVersion largeVersion = TestKit.HpVer( 710, "staged_large.bin", payload, winPath: @"Sub\Nested" );
		bool downloaded = await largeVersion.DownloadFileAsync();

		Assert.True( downloaded );
		Assert.NotNull( observedPartInDestDir );
		Assert.Equal( destSubDir, Path.GetDirectoryName( observedPartInDestDir ) );
		Assert.Empty( Directory.GetFiles( destSubDir, "hackpdm-*.part" ) );
		Assert.Equal( payload, File.ReadAllBytes( Path.Combine( destSubDir, "staged_large.bin" ) ) );
	}

	// M-06: QueryDependencies.ExpandWithDependenciesAsync must throw on non-missing-method errors, ReadLatestVersionIdsAsync errors,
	// and failed chunks (>10,000 entries) instead of silently truncating dependencies.
	[Fact]
	public async Task M06_ExpandWithDependenciesAsync_PropagatesNonMissingMethodAndChunkRpcErrors()
	{
		// 1) Non-missing-method error on direct RPC must throw without falling back to hp.entry.read.
		await using( OdooTestHost host = OdooMock.Create()
			.OnError( HpVersion.ModelName, "get_recursive_dependency_entries_by_entries", "odoo.exceptions.AccessError", "dep access denied" )
			.Host() ) {
			MockStatusLogger log = new();
			OdooException ex = await Assert.ThrowsAsync<OdooException>(
				() => QueryDependencies.ExpandWithDependenciesAsync( [ 1, 2 ], log.Log ) );
			Assert.Contains( "dep access denied", ex.Message );
			Assert.DoesNotContain( host.Calls, c => c.Is( HpEntry.ModelName, "read" ) );
		}

		// 2) Missing direct method -> ReadLatestVersionIdsAsync RPC failure must throw.
		await using( OdooTestHost host = OdooMock.Create()
			.OnError( HpVersion.ModelName, "get_recursive_dependency_entries_by_entries", "builtins.AttributeError", "has no attribute" )
			.OnError( HpEntry.ModelName, "read", "psycopg2.OperationalError", "entry read timeout" )
			.Host() ) {
			MockStatusLogger log = new();
			OdooException ex = await Assert.ThrowsAsync<OdooException>(
				() => QueryDependencies.ExpandWithDependenciesAsync( [ 1, 2 ], log.Log ) );
			Assert.Contains( "entry read timeout", ex.Message );
		}

		// 3) Missing direct method -> get_recursive_dependency_entries RPC failure must throw and log error.
		await using( OdooTestHost host = OdooMock.Create()
			.OnError( HpVersion.ModelName, "get_recursive_dependency_entries_by_entries", "builtins.AttributeError", "has no attribute" )
			.On( HpEntry.ModelName, "read", new object[] { new { id = 1, latest_version_id = 100 } } )
			.OnError( HpVersion.ModelName, "get_recursive_dependency_entries", "odoo.exceptions.UserError", "fallback dep failed" )
			.Host() ) {
			MockStatusLogger log = new();
			OdooException ex = await Assert.ThrowsAsync<OdooException>(
				() => QueryDependencies.ExpandWithDependenciesAsync( [ 1 ], log.Log ) );
			Assert.Contains( "fallback dep failed", ex.Message );
			Assert.True( log.HasMessageContaining( "fallback dep failed" ) );
		}

		// 4) >10,000 entries: second chunk failure in FetchAndUnionDepsAsync must log and throw.
		int chunkCall = 0;
		await using( OdooTestHost host = OdooMock.Create()
			.On( HpVersion.ModelName, "get_recursive_dependency_entries_by_entries", _ =>
				Interlocked.Increment( ref chunkCall ) == 1
					? (object)new[] { 1, 2 }
					: JsonRpc.Error( "odoo.exceptions.UserError", "chunk two failed" ) )
			.Host() ) {
			int[] manyIds = [ .. Enumerable.Range( 1, 10_002 ) ];
			MockStatusLogger log = new();
			OdooException ex = await Assert.ThrowsAsync<OdooException>(
				() => QueryDependencies.ExpandWithDependenciesAsync( manyIds, log.Log ) );
			Assert.Contains( "chunk two failed", ex.Message );
			Assert.True( log.HasMessageContaining( "chunk two failed" ) );
		}
	}

	// M-07: OpDelete.SetDeletedByIdsAsync and RestoreDirectoryAsync must fail and log on entry-lookup RPC errors.
	[Fact]
	public async Task M07_OpDelete_EntryLookupRpcErrors_LogErrorAndReturnFalse()
	{
		await using( OdooTestHost host = OdooMock.Create()
			.OnError( HpEntry.ModelName, "read", "odoo.exceptions.AccessError", "cannot read entries" )
			.On( HpEntry.ModelName, "write", true )
			.Host() ) {
			MockStatusLogger log = new();
			OpContext ctx = new( new RecordingReporter(), log.Log );
			Assert.False( await OpDelete.SetDeletedByIdsAsync( [ 10, 11 ], deleted: true, ctx ) );
			Assert.True( log.HasMessageContaining( "cannot read entries" ) );
			Assert.DoesNotContain( host.Calls, c => c.Is( HpEntry.ModelName, "write" ) );
		}

		await using( OdooTestHost host = OdooMock.Create()
			.On( HpDirectory.ModelName, "restore", new { restored_dir_ids = new[] { 20 } } )
			.On( HpDirectory.ModelName, "get_all_entry_ids", new[] { 101 } )
			.OnError( HpEntry.ModelName, "search_read", "odoo.exceptions.AccessError", "sub-entry lookup failed" )
			.On( HpEntry.ModelName, "write", true )
			.Host() ) {
			MockStatusLogger log = new();
			OpContext ctx = new( new RecordingReporter(), log.Log );
			Assert.False( await OpDelete.RestoreDirectoryAsync( 20, withSubdirectories: true, ctx ) );
			Assert.True( log.HasMessageContaining( "sub-entry lookup failed" ) );
			Assert.DoesNotContain( host.Calls, c => c.Is( HpEntry.ModelName, "write" ) );
		}

		await using( OdooTestHost host = OdooMock.Create()
			.On( HpDirectory.ModelName, "restore", new { restored_dir_ids = new[] { 21 } } )
			.OnError( HpEntry.ModelName, "search_read", "odoo.exceptions.AccessError", "dir-entry lookup failed" )
			.On( HpEntry.ModelName, "write", true )
			.Host() ) {
			MockStatusLogger log = new();
			OpContext ctx = new( new RecordingReporter(), log.Log );
			Assert.False( await OpDelete.RestoreDirectoryAsync( 21, withSubdirectories: false, ctx ) );
			Assert.True( log.HasMessageContaining( "dir-entry lookup failed" ) );
			Assert.DoesNotContain( host.Calls, c => c.Is( HpEntry.ModelName, "write" ) );
		}
	}

	// M-08: EntryFileService.CountFiles and DeleteDirectory must refuse directories outside the vault.
	[Fact]
	public void M08_EntryFileService_CountFilesAndDeleteDirectory_RefusePathsOutsideVault()
	{
		using SymlinkVaultScope scope = new( "m08-outside" );
		string outsideSub = Directory.CreateDirectory( Path.Combine( scope.Outside, "Victim" ) ).FullName;
		string outsideFile = Path.Combine( outsideSub, "keep.txt" );
		File.WriteAllText( outsideFile, "do-not-delete" );

		string vaultSub = Directory.CreateDirectory( Path.Combine( scope.Vault, "SafeSub" ) ).FullName;
		string vaultFile = Path.Combine( vaultSub, "ok.txt" );
		File.WriteAllText( vaultFile, "inside-vault" );

		EntryFileService service = new();
		Assert.Null( service.CountFiles( outsideSub ) );
		service.DeleteDirectory( outsideSub );
		Assert.True( Directory.Exists( outsideSub ) );
		Assert.True( File.Exists( outsideFile ) );

		Assert.Equal( 1, service.CountFiles( vaultSub ) );
		service.DeleteDirectory( vaultSub );
		Assert.False( Directory.Exists( vaultSub ) );
	}

	// M-08: EntryFileService.CountFiles and DeleteDirectory must reject paths traversing an ancestor symlink.
	[SymlinkFact]
	public void M08_EntryFileService_CountFilesAndDeleteDirectory_RejectAncestorSymlink()
	{
		using SymlinkVaultScope scope = new( "m08-symlink" );
		string outsideNested = Directory.CreateDirectory( Path.Combine( scope.Outside, "Nested" ) ).FullName;
		string outsideFile = Path.Combine( outsideNested, "secret.txt" );
		File.WriteAllText( outsideFile, "secret-data" );
		scope.RequireLinkDir( "EscapeLink", scope.Outside );

		string viaSymlink = Path.Combine( scope.Vault, "EscapeLink", "Nested" );
		EntryFileService service = new();

		Assert.Null( service.CountFiles( viaSymlink ) );
		service.DeleteDirectory( viaSymlink );

		Assert.True( Directory.Exists( outsideNested ) );
		Assert.True( File.Exists( outsideFile ) );
	}

	// M-09: ProfileStore.Apply must clear OdooPass when host/URL or username changes with empty password,
	// without re-hydrating the old host's password from a shared credential target, while allowing a distinct target.
	[Fact]
	public void M09_ProfileStore_Apply_ClearsPasswordOnHostOrUserChange_UnlessDistinctTarget()
	{
		ICredentialStore? previousStore = CrossPlatformCredentialManager.PlatformStore;
		InMemoryCredentialStore fakeStore = new();
		CrossPlatformCredentialManager.ClearSessionStore();
		CrossPlatformCredentialManager.PlatformStore = fakeStore;
		try {
			using ScopedOdooEnvironment env = new( "https://server-a.example.com" );
			fakeStore.Write( PdmConstants.DefaultOdooCredentials, "alice", "secret-from-server-a" );
			fakeStore.Write( "ServerB_Creds", "bob", "secret-from-server-b" );

			OdooDefaults odoo = OdooDefaults.Instance;
			odoo.OdooAddress = "server-a.example.com";
			odoo.OdooPort = "443";
			odoo.OdooUseHttps = true;
			odoo.OdooUrl = "https://server-a.example.com:443";
			odoo.OdooUser = "alice";
			odoo.OdooPass = "secret-from-server-a";

			// 1) Switching host with empty password and same/omitted credential target must clear password (and not re-hydrate Server A's).
			ProfileStore.Apply( new SavedProfileData
			{
				OdooAddress = "server-b.example.com",
				OdooPort = "443",
				OdooUseHttps = true,
				Username = "alice",
				Password = "",
			} );
			Assert.Equal( "https://server-b.example.com:443", odoo.OdooUrl );
			Assert.Equal( "alice", odoo.OdooUser );
			Assert.True( string.IsNullOrEmpty( odoo.OdooPass ) );

			// 2) Switching username on the same host with empty password must clear password.
			odoo.OdooPass = "secret-alice-b";
			ProfileStore.Apply( new SavedProfileData
			{
				Username = "charlie",
				Password = null,
			} );
			Assert.Equal( "charlie", odoo.OdooUser );
			Assert.True( string.IsNullOrEmpty( odoo.OdooPass ) );

			// 3) Database-only change without password must clear credentials (CP-04), while vault-only change preserves password.
			odoo.OdooPass = "secret-charlie-b";
			ProfileStore.Apply( new SavedProfileData
			{
				PWAPathAbsolute = env.Vault,
			} );
			Assert.Equal( "secret-charlie-b", odoo.OdooPass );

			ProfileStore.Apply( new SavedProfileData
			{
				OdooDb = "other_db",
			} );
			Assert.True( string.IsNullOrEmpty( odoo.OdooPass ) );

			// 4) Explicitly switching to a distinct credential target loads that target's stored credential.
			ProfileStore.Apply( new SavedProfileData
			{
				OdooAddress = "server-c.example.com",
				OdooPort = "443",
				OdooUseHttps = true,
				OdooCredentialTarget = "ServerB_Creds",
				Username = "bob",
				Password = null,
			} );
			Assert.Equal( "ServerB_Creds", odoo.OdooCredentialTarget );
			Assert.Equal( "bob", odoo.OdooUser );
			Assert.Equal( "secret-from-server-b", odoo.OdooPass );
		} finally {
			CrossPlatformCredentialManager.ClearSessionStore();
			CrossPlatformCredentialManager.PlatformStore = previousStore;
		}
	}

	[Fact]
	public async Task OpCommit_SegmentCommitFilesAsync_SkipsLocalCaseCollisionsAndAmbiguousRemoteEntries()
	{
		if( OperatingSystem.IsWindows() )
			return;

		await using OdooTestHost host = OdooMock.Create()
			.OnRows( HpEntry.ModelName, "search_read",
				new
				{
					id = 101,
					name = "Ambig.txt",
					windows_complete_name = @"root\Ambig.txt",
					deleted = false,
				},
				new
				{
					id = 102,
					name = "ambig.txt",
					windows_complete_name = @"root\ambig.txt",
					deleted = false,
				} )
			.Host();
		OdooDefaults.Instance.Lookups = OdooDefaults.Instance.Lookups with { RestrictTypes = false };

		string upper = host.WriteVaultText( "Part.txt", "upper" );
		string lower = host.WriteVaultText( "part.txt", "lower" );
		string ambig = host.WriteVaultText( "Ambig.txt", "ambig" );
		string unique = host.WriteVaultText( "Unique.txt", "unique" );

		HackFile upperFile = new( upper );
		HackFile lowerFile = new( lower );
		HackFile ambigFile = new( ambig );
		HackFile uniqueFile = new( unique );
		MockStatusLogger log = new();

		var (localOnly, remoteExisting, unchanged, _) = await OpCommit.SegmentCommitFilesAsync(
			[ upperFile, upperFile, lowerFile, ambigFile, uniqueFile ], log.Log );

		Assert.Single( localOnly );
		Assert.Same( uniqueFile, localOnly[ 0 ] );
		Assert.Empty( remoteExisting );
		Assert.Empty( unchanged );
		Assert.True( log.HasMessageContaining( "case collision detected" ) );
		Assert.True( log.HasMessageContaining( "ambiguous remote entries" ) );
	}

	[Fact]
	public async Task OpCommit_CommitRecordInternalAsync_DoesNotMutateSharedCachedHpEntry()
	{
		await using OdooTestHost host = OdooMock.Commit( commitId: 920 )
			.On( HpRecordStaged.ModelName, "create", 5001 )
			.Host();
		OdooDefaults.Instance.Lookups = OdooDefaults.Instance.Lookups with { RestrictTypes = false };

		string localFile = host.WriteVaultText( "cached.txt", "hello-version" );
		HackFile hack = new( localFile );
		HpEntry cached = new()
		{
			id = 77,
			name = "cached.txt",
			windows_complete_name = @"root\cached.txt",
			dir_id = new Many2One { id = 1, name = "root" },
			checkout_user = new Many2One { id = 10, name = "testuser" },
			checkout_node = new Many2One { id = 9, name = "workstation-1" },
			returnType = default,
			commit_id = null,
			LocalFile = null,
		};
		Dictionary<string, HpEntry> cache = new( StringComparer.OrdinalIgnoreCase )
		{
			[ @"root\cached.txt" ] = cached,
		};

		bool ok = await OpCommit.CommitRecordInternalAsync(
			hack,
			new HpPDMCommit { id = 920 },
			inOdoo: true,
			log: null,
			onRecordStaged: null,
			onBytesUploaded: null,
			directoryCache: null,
			remoteEntryCache: cache,
			clearOnFailure: false,
			token: CancellationToken.None );

		Assert.True( ok );
		Assert.Equal( default, cached.returnType );
		Assert.Null( cached.commit_id );
		// HpEntry.LocalFile lazily resolves from windows_complete_name on read; verify it was not assigned `hack`.
		Assert.NotSame( hack, cached.LocalFile );
		Assert.Equal( 9, cached.checkout_node?.id );
	}

	private sealed class InMemoryCredentialStore : ICredentialStore
	{
		private readonly ConcurrentDictionary<string, StoredCredential> _items = new( StringComparer.Ordinal );

		public string Name => "test-memory-keychain";

		public StoredCredential? Read( string target )
			=> this._items.TryGetValue( target, out StoredCredential? cred ) ? cred : null;

		public bool Write( string target, string userName, string password )
		{
			this._items[ target ] = new StoredCredential( userName, password );
			return true;
		}

		public bool Delete( string target )
			=> this._items.TryRemove( target, out _ );
	}
}