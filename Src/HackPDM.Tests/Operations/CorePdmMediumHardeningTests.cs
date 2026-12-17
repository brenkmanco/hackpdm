namespace HackPDM.Tests.Operations;

[Collection( SharedStateCollection.Name )]
public sealed class CorePdmMediumHardeningTests
{
	[Fact]
	public async Task DownloadAllAsync_MissingChecksumOrFileSize_FetchesContentFields_AndVerifiesChecksum()
	{
		byte[] validBytes = "verified-inline-payload"u8.ToArray();
		byte[] corruptBytes = "corrupted-inline-payload"u8.ToArray();
		List<string> requestedFields = [];

		await using OdooTestHost host = OdooMock.Create()
			.On( HpVersion.ModelName, "read", call =>
			{
				requestedFields.Add( call.FieldsJson );
				return call.IntArrayArg( 5 ).Select<int, object>( vid => vid == 701
					? OdooRows.Version( 701, "tampered.txt", corruptBytes, checksum: TestKit.Sha1Hex( validBytes ), wcn: @"root\Sub\tampered.txt", includeContents: true )
					: OdooRows.Version( 702, "good.txt", validBytes, wcn: @"root\Sub\good.txt", includeContents: true ) ).ToArray();
			} )
			.Host();

		HpVersion tampered = new()
		{
			id = 701,
			name = "tampered.txt",
			WinPathway = "Sub",
			windows_complete_name = @"root\Sub\tampered.txt",
			file_modify_stamp = DateTime.UtcNow,
			checksum = null,
			file_size = null,
		};
		HpVersion good = new()
		{
			id = 702,
			name = "good.txt",
			WinPathway = "Sub",
			windows_complete_name = @"root\Sub\good.txt",
			file_modify_stamp = DateTime.UtcNow,
			checksum = "",
			file_size = validBytes.Length,
		};

		List<HpVersion> failed = await VersionFileService.DownloadAllAsync( [ tampered, good ] );

		Assert.Single( failed );
		Assert.Equal( 701, failed[ 0 ].id );
		Assert.False( File.Exists( Path.Combine( host.Vault, "Sub", "tampered.txt" ) ) );
		Assert.Equal( validBytes, File.ReadAllBytes( Path.Combine( host.Vault, "Sub", "good.txt" ) ) );
		Assert.Contains( requestedFields, f => f.Contains( nameof( HpVersion.checksum ), StringComparison.Ordinal ) );
		Assert.Contains( requestedFields, f => f.Contains( nameof( HpVersion.file_size ), StringComparison.Ordinal ) );
	}

	[Fact]
	public async Task DownloadAllAsync_LargeVersionMissingChecksum_FetchesLargeMetadata_AndRejectsMismatch()
	{
		byte[] expectedBytes = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"u8.ToArray();
		byte[] tamperedBytes = "XXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXX"u8.ToArray();
		List<string> readFieldLists = [];
		int readContentsCalls = 0;

		using IDisposable limits = TestKit.TransferLimits( inlineBytes: 32, chunkBytes: 32 );
		await using OdooTestHost host = OdooMock.Create()
			.On( HpVersion.ModelName, "read", call =>
			{
				readFieldLists.Add( call.FieldsJson );
				return new object[]
				{
					OdooRows.Version( 703, "large.bin", expectedBytes, includeContents: false, wcn: @"root\large.bin" ),
				};
			} )
			.On( HpVersion.ModelName, "read_contents", call =>
			{
				Interlocked.Increment( ref readContentsCalls );
				long offset = call.Args[ 6 ].GetInt64();
				int wanted = call.Args[ 7 ].GetInt32();
				int take = (int)Math.Min( wanted, Math.Max( 0, tamperedBytes.Length - offset ) );
				return new { data = Convert.ToBase64String( tamperedBytes, (int)offset, take ) };
			} )
			.Host();

		HpVersion largeMissingChecksum = new()
		{
			id = 703,
			name = "large.bin",
			windows_complete_name = @"root\large.bin",
			WinPathway = "",
			file_modify_stamp = DateTime.UtcNow,
			file_size = expectedBytes.Length,
			checksum = null,
		};

		RecordingReporter reporter = new();
		List<HpVersion> failed = await VersionFileService.DownloadAllAsync( [ largeMissingChecksum ], log: reporter.Log );

		Assert.Single( failed );
		Assert.Equal( 703, failed[ 0 ].id );
		Assert.True( Volatile.Read( ref readContentsCalls ) >= 2 );
		Assert.False( File.Exists( Path.Combine( host.Vault, "large.bin" ) ) );
		Assert.Contains( readFieldLists, f => f.Contains( nameof( HpVersion.checksum ), StringComparison.Ordinal ) );
		Assert.Contains(
			reporter.Logs,
			static l => l.Status == StatusMessage.ERROR
				&& l.Message.Contains( "does not match the vault's checksum", StringComparison.OrdinalIgnoreCase ) );
		Assert.Empty( host.Server.HandlerExceptions );
	}

	[Fact]
	public async Task OperationPauseController_StateChanged_DeliversPausingBeforePaused_AndSupportsReentrantResume()
	{
		OperationPauseController controller = new();
		List<OperationPauseState> observed = [];
		using ManualResetEventSlim inPausingCallback = new( false );
		using ManualResetEventSlim releasePausingCallback = new( false );

		controller.StateChanged += state =>
		{
			lock( observed )
				observed.Add( state );
			if( state == OperationPauseState.Pausing ) {
				inPausingCallback.Set();
				releasePausingCallback.Wait( TestKit.Timeout );
			} else if( state == OperationPauseState.Paused ) {
				controller.Resume();
			}
		};

		OperationPauseController.WorkScope scope = OperationPauseController.EnterScope( controller );
		Task requestPauseTask = Task.Run( () => controller.RequestPause() );
		Assert.True( inPausingCallback.Wait( TestKit.Timeout ) );

		// Dispose work unit on another thread while RequestPause's Pausing handler is still executing.
		Task disposeScopeTask = Task.Run( () => scope.Dispose() );
		await Task.Delay( 30 );
		releasePausingCallback.Set();

		await Task.WhenAll( requestPauseTask, disposeScopeTask ).Wait5s();

		lock( observed ) {
			Assert.Equal(
				[ OperationPauseState.Pausing, OperationPauseState.Paused, OperationPauseState.Running ],
				observed );
		}
		Assert.Equal( OperationPauseState.Running, controller.State );
	}

	[Fact]
	public async Task OperationPauseController_ConcurrentPauseAndScopeDispose_NeverEmitsPausingAfterPaused()
	{
		for( int i = 0; i < 60; i++ ) {
			OperationPauseController controller = new();
			List<OperationPauseState> observed = [];
			controller.StateChanged += state =>
			{
				lock( observed )
					observed.Add( state );
			};

			OperationPauseController.WorkScope scope = OperationPauseController.EnterScope( controller );
			using Barrier startBarrier = new( 2 );
			Task pauseTask = Task.Run( () =>
			{
				startBarrier.SignalAndWait( TestKit.Timeout );
				controller.RequestPause();
			} );
			Task releaseTask = Task.Run( () =>
			{
				startBarrier.SignalAndWait( TestKit.Timeout );
				scope.Dispose();
			} );

			await Task.WhenAll( pauseTask, releaseTask ).Wait5s();

			lock( observed ) {
				Assert.NotEmpty( observed );
				Assert.Equal( OperationPauseState.Paused, observed[ ^1 ] );
				int pausedIdx = observed.IndexOf( OperationPauseState.Paused );
				int pausingIdx = observed.IndexOf( OperationPauseState.Pausing );
				if( pausingIdx >= 0 )
					Assert.True( pausingIdx < pausedIdx, $"Out-of-order notifications on iteration {i}: [{string.Join( ", ", observed )}]" );
			}
		}
	}

	[Fact]
	public async Task OpRunner_UnexpectedInternalOperationCanceledException_PropagatesWithRollback_AndPreservesResumeCheckpoint()
	{
		RecordingReporter reporter = new();
		bool onCancelledCalled = false;
		bool rollbackCalled = false;
		TrackingOp op = new( onRollback: () => rollbackCalled = true );

		using CancellationTokenSource internalCts = new();
		internalCts.Cancel();
		using CancellationTokenSource externalCts = new();

		await Assert.ThrowsAsync<OperationCanceledException>( () => OpRunner.RunAsync(
			op,
			() => throw new OperationCanceledException( internalCts.Token ),
			new OpContext( reporter ),
			new OpRunOptions(
				OperationName: "InternalCancelTest",
				OnCancelledAsync: _ =>
				{
					onCancelledCalled = true;
					return Task.CompletedTask;
				} ),
			externalCts.Token ) );

		Assert.False( onCancelledCalled );
		Assert.True( rollbackCalled );
		Assert.Equal( 1, reporter.CompletedCount );
		Assert.False( reporter.CurrentCancellation?.IsCancellationRequested ?? false );

		// Also verify end-to-end with PdmWorkflowService so an internal OCE does not wipe download-resume.json.
		await using OdooTestHost host = OdooMock.Create()
			.OnRows( HpVersion.ModelName, "read",
				OdooRows.Version( 801, "part.txt", "data"u8.ToArray(), includeContents: false ) )
			.Host();
		string accountKey = OpDownloadResume.CurrentAccountKey();
		host.ResumeStore.Save( new DownloadResumeState
		{
			AccountKey = accountKey,
			VaultPath = host.Vault,
			OperationKind = DownloadResumeKind.DownloadVersions,
			Label = "Download Versions",
			TotalCount = 1,
			CompletedCount = 0,
			RemainingVersionIds = [ 801 ],
		} );

		InternalCancelOnProgressReporter throwingReporter = new( internalCts.Token );
		PdmWorkflowService workflow = host.Workflow( throwingReporter );
		await Assert.ThrowsAsync<OperationCanceledException>( () => workflow.ResumeDownloadAsync() );
		DownloadResumeState? preserved = host.ResumeStore.Load();
		Assert.NotNull( preserved );
		Assert.Equal( [ 801 ], preserved!.RemainingVersionIds );
	}

	[Fact]
	public void EntryFileService_FindLocalFiles_AndDeleteFiles_RejectTraversal()
	{
		using SymlinkVaultScope scope = new( "entry-files-m19" );
		string subDir = Directory.CreateDirectory( Path.Combine( scope.Vault, "Sub" ) ).FullName;
		string safeVaultFile = scope.WriteVault( "Sub/safe.txt", "safe" );
		string deletableVaultFile = scope.WriteVault( "Sub/delete-me.txt", "bye" );
		string outsideSecret = scope.WriteOutside( "secret.txt", "TOP_SECRET" );
		string outsideNestedDir = Directory.CreateDirectory( Path.Combine( scope.Outside, "Nested" ) ).FullName;
		string outsideNested = Path.Combine( outsideNestedDir, "nested-secret.txt" );
		File.WriteAllText( outsideNested, "NESTED_SECRET" );

		FileOps.SetReadOnly( outsideSecret, true );
		FileOps.SetReadOnly( outsideNested, true );

		EntryFileService service = new();

		// Traversal and nested/rooted names must be ignored by FindLocalFiles.
		List<FileInfo> found = service.FindLocalFiles(
			subDir,
			[
				new EntryRow { Name = "safe.txt" },
				new EntryRow { Name = @"..\..\outside\secret.txt" },
				new EntryRow { Name = "../outside/secret.txt" },
				new EntryRow { Name = "Nested/nested-secret.txt" },
				new EntryRow { Name = outsideSecret },
				new EntryRow { Name = ".." },
				new EntryRow { Name = "." },
				new EntryRow { Name = null },
			] );

		FileInfo singleFound = Assert.Single( found );
		Assert.Equal( Path.GetFullPath( safeVaultFile ), singleFound.FullName );

		// Normal file deletion works.
		service.DeleteFiles( [ new FileInfo( deletableVaultFile ) ] );
		Assert.False( File.Exists( deletableVaultFile ) );
	}

	[SymlinkFact]
	public void EntryFileService_FindLocalFiles_AndDeleteFiles_RejectSymlinks()
	{
		using SymlinkVaultScope scope = new( "entry-files-m19-sym" );
		string subDir = Directory.CreateDirectory( Path.Combine( scope.Vault, "Sub" ) ).FullName;
		_ = scope.WriteVault( "Sub/safe.txt", "safe" );
		string outsideSecret = scope.WriteOutside( "secret.txt", "TOP_SECRET" );
		string outsideNestedDir = Directory.CreateDirectory( Path.Combine( scope.Outside, "Nested" ) ).FullName;
		string outsideNested = Path.Combine( outsideNestedDir, "nested-secret.txt" );
		File.WriteAllText( outsideNested, "NESTED_SECRET" );

		FileOps.SetReadOnly( outsideSecret, true );
		FileOps.SetReadOnly( outsideNested, true );

		scope.RequireLinkFile( "Sub/link-secret.txt", outsideSecret );
		scope.RequireLinkDir( "EscapeDir", scope.Outside );

		EntryFileService service = new();
		List<FileInfo> withSymlinks = service.FindLocalFiles(
			subDir,
			[
				new EntryRow { Name = "safe.txt" },
				new EntryRow { Name = "link-secret.txt" },
			] );
		Assert.Single( withSymlinks );
		Assert.Empty( service.FindLocalFiles(
			Path.Combine( scope.Vault, "EscapeDir" ),
			[ new EntryRow { Name = "secret.txt" } ] ) );
		Assert.Empty( service.FindLocalFiles(
			Path.Combine( scope.Vault, "EscapeDir", "Nested" ),
			[ new EntryRow { Name = "nested-secret.txt" } ] ) );

		service.DeleteFiles(
		[
			new FileInfo( Path.Combine( scope.Vault, "Sub", "link-secret.txt" ) ),
			new FileInfo( Path.Combine( scope.Vault, "EscapeDir", "secret.txt" ) ),
			new FileInfo( Path.Combine( scope.Vault, "EscapeDir", "Nested", "nested-secret.txt" ) ),
		] );

		Assert.True( File.Exists( outsideSecret ) );
		Assert.True( new FileInfo( outsideSecret ).IsReadOnly );
		Assert.True( File.Exists( outsideNested ) );
		Assert.True( new FileInfo( outsideNested ).IsReadOnly );
	}

	[Fact]
	public async Task ReleaseCheckoutsAsync_MissingExpectedChecksum_KeepsLocalFileWritable()
	{
		await using OdooTestHost host = OdooMock.Create()
			.OnRows( HpVersion.ModelName, "read",
				new { id = 20, name = "no_sha.txt", checksum = false, file_size = 12, windows_complete_name = @"root\no_sha.txt" },
				new { id = 21, name = "clean.txt", checksum = TestKit.Sha1Hex( "clean"u8 ), file_size = 5, windows_complete_name = @"root\clean.txt" } )
			.On( HpEntry.ModelName, "write", true )
			.Host();

		string noShaPath = host.WriteVaultText( "no_sha.txt", "local-edits!" );
		string cleanPath = host.WriteVaultText( "clean.txt", "clean" );
		FileOps.SetReadOnly( noShaPath, false );
		FileOps.SetReadOnly( cleanPath, false );

		HpEntry missingShaEntry = new()
		{
			id = 2,
			name = "no_sha.txt",
			checkout_user = 10,
			is_checked_out = true,
			latest_version_id = 20,
			windows_complete_name = @"root\no_sha.txt",
		};
		HpEntry cleanEntry = new()
		{
			id = 3,
			name = "clean.txt",
			checkout_user = 10,
			is_checked_out = true,
			latest_version_id = 21,
			windows_complete_name = @"root\clean.txt",
		};

		(int releasedCount, int keptModifiedCount) = await VersionFileService.ReleaseCheckoutsAsync(
			[ missingShaEntry, cleanEntry ], currentUserId: 10, verifyLocalChanges: true, revertLocalChanges: false );

		Assert.Equal( 2, releasedCount );
		Assert.Equal( 1, keptModifiedCount );
		Assert.Null( missingShaEntry.checkout_user );
		Assert.Null( cleanEntry.checkout_user );
		Assert.False( new FileInfo( noShaPath ).IsReadOnly );
		Assert.True( new FileInfo( cleanPath ).IsReadOnly );
	}

	[Fact]
	public async Task ReleaseCheckoutsAsync_MidLoopCancellationDuringRevert_PreservesAccurateStateForReleasedEntries()
	{
		byte[] serverBytes1 = "server-v1"u8.ToArray();
		byte[] serverBytes2 = "server-v2"u8.ToArray();
		byte[] serverBytes3 = "server-v3"u8.ToArray();
		using CancellationTokenSource cts = new();

		await using OdooTestHost host = OdooMock.Create()
			.On( HpVersion.ModelName, "read", call =>
			{
				bool wantsContents = call.FieldsJson.Contains( nameof( HpVersion.file_contents ), StringComparison.Ordinal );
				if( wantsContents ) {
					cts.Cancel();
					return JsonRpc.Error( "UserError", "cancelled during revert" );
				}
				return new object[]
				{
					OdooRows.Version( 301, "mod1.txt", serverBytes1, includeContents: false, wcn: @"root\mod1.txt" ),
					OdooRows.Version( 302, "clean2.txt", serverBytes2, includeContents: false, wcn: @"root\clean2.txt" ),
					OdooRows.Version( 303, "mod3.txt", serverBytes3, includeContents: false, wcn: @"root\mod3.txt" ),
				};
			} )
			.On( HpEntry.ModelName, "write", true )
			.Host();

		string mod1Path = host.WriteVaultText( "mod1.txt", "dirty-1" );
		string clean2Path = host.WriteVaultText( "clean2.txt", "server-v2" );
		string mod3Path = host.WriteVaultText( "mod3.txt", "dirty-3" );
		FileOps.SetReadOnly( mod1Path, false );
		FileOps.SetReadOnly( clean2Path, false );
		FileOps.SetReadOnly( mod3Path, false );

		HpEntry[] entries =
		[
			new() { id = 11, name = "mod1.txt", checkout_user = 10, is_checked_out = true, latest_version_id = 301, windows_complete_name = @"root\mod1.txt" },
			new() { id = 12, name = "clean2.txt", checkout_user = 10, is_checked_out = true, latest_version_id = 302, windows_complete_name = @"root\clean2.txt" },
			new() { id = 13, name = "mod3.txt", checkout_user = 10, is_checked_out = true, latest_version_id = 303, windows_complete_name = @"root\mod3.txt" },
		];

		await Assert.ThrowsAnyAsync<OperationCanceledException>( () => VersionFileService.ReleaseCheckoutsAsync(
			entries, currentUserId: 10, verifyLocalChanges: true, revertLocalChanges: true, token: cts.Token ) );

		// Server write succeeded for all 3 in the chunk, so all 3 must have cleared checkout state and accurate local read-only flags.
		Assert.All( entries, e =>
		{
			Assert.Null( e.checkout_user );
			Assert.False( e.is_checked_out );
		} );
		Assert.False( new FileInfo( mod1Path ).IsReadOnly );
		Assert.True( new FileInfo( clean2Path ).IsReadOnly );
		Assert.False( new FileInfo( mod3Path ).IsReadOnly );
		Assert.Equal( "dirty-1", File.ReadAllText( mod1Path ) );
		Assert.Equal( "dirty-3", File.ReadAllText( mod3Path ) );
	}

	private sealed class InternalCancelOnProgressReporter( CancellationToken internalCanceledToken ) : IOperationReporter
	{
		public OperationPauseController? PauseController { get; private set; }
		public void Log( StatusMessage status, string message ) { }
		public void ShowWindow() { }
		public CancellationTokenSource BeginOperation() => this.BeginOperation( canPause: false );
		public CancellationTokenSource BeginOperation( bool canPause )
		{
			this.PauseController = canPause ? new OperationPauseController() : null;
			return new CancellationTokenSource();
		}
		public void Cancel() { }
		public void SetTotal( int total ) { }
		public void Advance( int processed, int skipped = 0 ) { }
		public void SetProcessed( int processed ) { }
		public void AddDownloadedBytes( long bytes ) { }
		public void AddUploadedBytes( long bytes ) { }
		public void BeginDownloadTransfer() => throw new OperationCanceledException( internalCanceledToken );
		public void Complete() => this.PauseController?.ResetForCompletion();
		public Task NotifyAsync( string message, string caption = "Status" ) => Task.CompletedTask;
	}

	private sealed class TrackingOp( Action onRollback ) : IOp<Func<Task>, Func<Task>, int, int>
	{
		public ValueTask<Func<Task>> PrepAsync( Func<Task> request, OpContext context ) => ValueTask.FromResult( request );

		public async Task<int> ExecuteAsync( Func<Task> plan, OpContext context )
		{
			await plan().ConfigureAwait( false );
			return 0;
		}

		public ValueTask<int> FinishAsync( int outcome, OpContext context ) => ValueTask.FromResult( outcome );

		public Task RollbackAsync( Func<Task> plan, OpContext context )
		{
			onRollback();
			return Task.CompletedTask;
		}
	}
}