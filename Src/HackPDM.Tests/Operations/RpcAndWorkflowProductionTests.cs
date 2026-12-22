using System.Collections.Concurrent;
using System.Security.Cryptography;

using HackPDM.Tests.Core;

namespace HackPDM.Tests.Operations;

[Collection( SharedStateCollection.Name )]
public sealed class RpcAndWorkflowProductionTests
{
	private static EntrySearchQuery SearchQ(
		string term = "", string op = "ilike", bool localOnly = false, params SearchPropertiesRow[] props )
		=> new( term, op, false, false, localOnly, 50, props );

	[Fact]
	public async Task OdooLookupCache_LoadAsync_DoesNotCreateDuplicateNode_WhenNodeReadFails()
	{
		await using OdooTestHost host = OdooMock.Create()
			.OnError( HpNode.ModelName, "search_read", "AccessError", "transient node error" )
			.OnRows( HpSetting.ModelName, "search_read",
				new { id = 1, name = "restrict_types", type = "bool", bool_value = true } )
			.Host();

		OdooLookupCache cache = await OdooLookupCache.LoadAsync();
		Assert.Null( cache.HpNodes );
		Assert.NotNull( cache.HpSettings );
		Assert.DoesNotContain( host.Calls, c => c.Is( HpNode.ModelName, "create" ) );
	}

	[Fact]
	public async Task OdooDefaults_InitializeAsync_FailsAndClearsSession_WhenHpSettingsReadFails()
	{
		await using OdooTestHost host = OdooMock.Create()
			.WithLogin( 42 )
			.Default( call => call.Model == HpSetting.ModelName
				? JsonRpc.Error( "UserError", "settings blocked" ) : Array.Empty<object>() )
			.Host();
		OdooDefaults.Instance.OdooId = 0;

		InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(
			() => OdooDefaults.Instance.InitializeAsync() );
		Assert.Contains( "settings blocked", ex.Message );
		Assert.Equal( 0, OdooDefaults.Instance.OdooId );
		Assert.Null( OdooDefaults.Instance.HpSettings );
	}

	[Fact]
	public async Task OdooDefaults_InitializeLoginAsync_ConcurrentCalls_LoginOnlyOnce()
	{
		using RpcGate gate = new();
		int loginCount = 0;
		await using OdooTestHost host = OdooMock.Create()
			.On( "common", "login", _ => {
				Interlocked.Increment( ref loginCount );
				return gate.Enter<int>( 77 );
			} )
			.Default( (object?)null )
			.Host();
		OdooDefaults.Instance.OdooId = 0;

		Task[] loginTasks = [ .. Enumerable.Range( 0, 3 ).Select( _ => OdooDefaults.Instance.InitializeLoginAsync().AsTask() ) ];
		try {
			gate.WaitStarted();
			Assert.All( loginTasks, static t => Assert.False( t.IsCompleted ) );
		} finally {
			gate.Release();
		}
		await Task.WhenAll( loginTasks );
		Assert.Equal( 1, loginCount );
		Assert.Equal( 77, OdooDefaults.Instance.OdooId );
	}

	[Fact]
	public async Task OdooRpc_LoginAsync_ClearsStaleOdooId_OnFailure()
	{
		await using OdooTestHost host = OdooMock.Create().Default( false ).Host();
		OdooDefaults.Instance.OdooId = 99;

		Result<int> result = await OdooRpc.LoginAsync();
		Assert.False( result.Ok );
		Assert.Equal( 0, OdooDefaults.Instance.OdooId );
	}

	[Fact]
	public async Task OdooRpc_CallAsync_RetriesIdempotentCalls_OnTruncatedHttpBody()
	{
		int attempts = 0;
		await using OdooTestHost host = new( _ => Interlocked.Increment( ref attempts ) == 1
			? new MockHttpResponse( 200, "OK", "{\"jsonrpc\":\"2.0\",\"result\":", TruncateBody: true )
			: new MockHttpResponse( 200, "OK", JsonRpc.SerializeJsonRpcResult( 5 ) ) );

		Result<int> count = await OdooRpc.SearchCountAsync( HpEntry.ModelName );
		Assert.True( count.Ok, count.Error );
		Assert.Equal( 5, count.Value );
		Assert.Equal( 2, attempts );
	}

	[Fact]
	public async Task OdooTransport_And_Convert_WorkWithoutReflection()
	{
		JsonRpcRequest req = new()
		{
			Params = new()
			{
				Service = "object", Method = "execute",
				Args = [ "db", 1, "pw", "hp.entry", "search_read",
					OdooDomain.Where( "name", Operators.Unset, null ).ToRpc(),
					new Dictionary<string, object?> { [ "k" ] = new[] { 1, 2 } } ],
			},
		};
		using HttpContent content = OdooTransport.SerializeRequest( req );
		string json = await content.ReadAsStringAsync();
		Assert.Contains( "\"=\"", json );
		Assert.Contains( "false", json );

		const string errJson = """
			{"jsonrpc":"2.0","id":"7","error":{"code":200,"message":"err",
			 "data":{"name":"UserError","message":"bad","arguments":["a",2],"context":{"lang":"en_US"}}}}
			""";
		using JsonDocument respDoc = JsonDocument.Parse( errJson );
		JsonRpcResponse? parsed = OdooTransport.ParseResponse( respDoc.RootElement );
		Assert.NotNull( parsed?.Error?.Data );
		Assert.Equal( "UserError: bad", parsed!.Error!.Describe() );
		Assert.Equal( "en_US", parsed.Error.Data!.Context![ "lang" ].GetString() );

		using JsonDocument strDoc = JsonDocument.Parse( "\"hello\"" );
		Assert.Equal( "hello", OdooRpc.Convert<string>( strDoc.RootElement ).Value );
		Result<Uri> unsupported = OdooRpc.Convert<Uri>( strDoc.RootElement );
		Assert.False( unsupported.Ok );
		Assert.Contains( "unsupported", unsupported.Error );
	}

	[Fact]
	public void HpPDMCommit_AllFields_ExcludesNonExistentServerFields()
	{
		foreach( string excluded in new[] { "job_uuid", "committing", "progress_total", "duration_seconds" } )
			Assert.DoesNotContain( excluded, HpPDMCommit.AllFields );
		Assert.Contains( nameof( HpPDMCommit.committed ), HpPDMCommit.AllFields );
		Assert.Contains( nameof( HpPDMCommit.node_by ), HpPDMCommit.AllFields );
	}

	[Fact]
	public async Task OdooRpc_CreateCommitAsync_OmitsZeroNodeBy_WhenMyNodeIsNull()
	{
		await using OdooTestHost host = OdooMock.Create().Default( 123 ).Host();
		OdooDefaults.Instance.Lookups = OdooLookupCache.Empty;

		Result<int> created = await OdooRpc.CreateCommitAsync();
		Assert.True( created.Ok, created.Error );
		Assert.Equal( 123, created.Value );
		JsonElement values = Assert.Single( host.Calls ).Args[ 5 ];
		Assert.Equal( JsonValueKind.Object, values.ValueKind );
		Assert.False( values.TryGetProperty( nameof( HpPDMCommit.node_by ), out _ ) );
	}

	[Fact]
	public void HpRecord_PreStageRec_RejectsMany2OneWithNullId()
	{
		HpEntry entry = new() { name = "part.txt", commit_id = new Many2One { id = null, name = "unfinished" } };
		Assert.Null( entry.PreStageRec() );
		Assert.False( entry.ComputeValues( includeEmpty: false ).ContainsKey( nameof( HpRecordBase.commit_id ) ) );
	}

	[Fact]
	public async Task CommitOperations_SegmentCommitFiles_MatchesCaseInsensitively_AndRejectsDeletedCollisions()
	{
		await using OdooTestHost host = OdooMock.Create()
			.OnRows( HpEntry.ModelName, "search_read",
				OdooRows.Entry( 11, "Existing_Part.TXT", 101, @"root\Sub\Existing_Part.TXT",
					OdooRows.M2O( 10, "Alice" ), false, OdooRows.M2O( 5, "root / Sub" ) ),
				OdooRows.Entry( 12, "deleted_part.txt", 102, @"root\Sub\deleted_part.txt",
					false, true, OdooRows.M2O( 5, "root / Sub" ) ) )
			.OnRows( HpVersion.ModelName, "read", new { id = 101, checksum = new string( 'a', 40 ), file_size = 12 } )
			.Host();
		string existingPath = host.WriteVaultText( "Sub/existing_part.txt", "modified content" );
		string deletedPath = host.WriteVaultText( "Sub/Deleted_Part.txt", "collides with deleted" );
		string freshPath = host.WriteVaultText( "Sub/fresh.txt", "brand new" );

		MockStatusLogger logger = new();
		var (localOnly, remoteExisting, unchanged, _) = await OpCommit.SegmentCommitFilesAsync(
			[ HackFile.GetFromPath( existingPath )!, HackFile.GetFromPath( deletedPath )!, HackFile.GetFromPath( freshPath )! ],
			logger );

		Assert.Single( remoteExisting, f => f.Name == "existing_part.txt" );
		Assert.Single( localOnly, f => f.Name == "fresh.txt" );
		Assert.Empty( unchanged );
		Assert.True( logger.HasMessageContaining( "deleted (Dt)" ) );

		string domainJson = Assert.Single( host.Calls, c => c.Model == HpEntry.ModelName ).DomainJson;
		Assert.Contains( "=ilike", domainJson );
		Assert.Contains( @"root\\\\Sub\\\\existing\\_part.txt", domainJson );
		Assert.DoesNotContain( "\"deleted\"", domainJson );
	}

	[Fact]
	public async Task CommitOperations_SegmentCommitFiles_ThrowsOdooException_WhenRpcFails()
	{
		await using OdooTestHost host = OdooMock.Create().Default( JsonRpc.Error( "ConnectionError", "rpc down" ) ).Host();
		string path = host.WriteVaultText( "a.txt", "hello" );
		await Assert.ThrowsAsync<OdooException>( () => OpCommit.SegmentCommitFilesAsync( [ HackFile.GetFromPath( path )! ] ) );
	}

	[Fact]
	public async Task CommitStaging_FindRemoteEntry_ThrowsOnDeletedCollision_AndMatchesCaseInsensitively()
	{
		await using OdooTestHost host = OdooMock.Create()
			.Default( new object[] { OdooRows.Entry( 77, "Ghost.txt", deleted: true, dirId: OdooRows.M2O( 2, "root" ) ) } )
			.Host();

		InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(
			() => OpCommitStaging.FindRemoteEntryAsync( new HpEntry { name = "ghost.txt", dir_id = 2 } ) );
		Assert.Contains( "deleted (Dt)", ex.Message );
	}

	[Fact]
	public void Checksums_EmptyFile_ReturnsCanonicalEmptySha1_AndMatches()
	{
		using TempDir dir = new( "empty" );
		string temp = dir.WriteBytes( "empty.txt", [] );
		Assert.Equal( Checksums.EmptySha1, Checksums.OfFile( temp ) );
		Assert.True( Checksums.Matches( temp, Checksums.EmptySha1 ) );
		Assert.False( Checksums.Matches( temp, new string( '0', 40 ) ) );
	}

	[Fact]
	public async Task DownloadOperations_SupportsInlineZeroByteVersions_AndThrowsOnVaultChecksumRpcFailure()
	{
		await using OdooTestHost host = OdooMock.Create()
			.OnRows( HpVersion.ModelName, "read",
				OdooRows.Version( 500, "empty.txt", size: 0, dirId: OdooRows.M2O( 1, "root" ), fileContents: false ) )
			.OnError( HpVersion.ModelName, "search_read", "ServerError", "history unavailable" )
			.Host();

		HpVersion inlineEmpty = TestKit.HpVer( 500, "empty.txt", winPath: "", wcn: @"root\empty.txt" );
		List<HpVersion> filtered = await OpDownload.FilterVersionsToDownloadAsync( [ inlineEmpty ], CancellationToken.None, new() );
		Assert.Single( filtered );

		OpDownload.DownloadSummary dlSummary = new();
		await OpDownload.DownloadAdaptiveAsync( filtered, CancellationToken.None, dlSummary );
		Assert.Equal( 1, dlSummary.Downloaded );
		Assert.Empty( dlSummary.Failed );
		string localPath = Path.Combine( host.Vault, "empty.txt" );
		Assert.True( File.Exists( localPath ) );
		Assert.Empty( File.ReadAllBytes( localPath ) );

		OpDownload.DownloadSummary skipSummary = new();
		Assert.Empty( await OpDownload.FilterVersionsToDownloadAsync( [ inlineEmpty ], CancellationToken.None, skipSummary ) );
		Assert.Equal( 1, skipSummary.Skipped );

		Assert.True( ( File.GetAttributes( localPath ) & FileAttributes.ReadOnly ) != 0 );
		File.SetAttributes( localPath, FileAttributes.Normal );
		File.WriteAllText( localPath, "edited locally" );
		await Assert.ThrowsAsync<OdooException>(
			() => OpDownload.FilterVersionsToDownloadAsync( [ inlineEmpty ], CancellationToken.None, new() ) );
	}

	[Fact]
	public async Task VersionFileService_DownloadContents_And_WinPathwayPreserved()
	{
		await using OdooTestHost host = OdooMock.Create()
			.OnRows( HpVersion.ModelName, "read", new { id = 25, file_contents = "" } ).Host();

		byte[]? emptyBytes = await new HpVersion { id = 25, file_size = null }.DownloadContentsAsync();
		Assert.NotNull( emptyBytes );
		Assert.Empty( emptyBytes! );
		Assert.Null( await new HpVersion { id = 25, file_size = 12 }.DownloadContentsAsync() );

		string expectedPathway = Path.Combine( "Projects", "Parts" );
		HpVersion toTemp = new()
		{
			id = 25, name = "part.txt", WinPathway = expectedPathway,
			dir_id = new Many2One { id = 3, name = "root / Projects / Parts" }, file_contents = "abc"u8.ToArray(),
		};
		EntryFileService files = new();
		Result<string> writtenTempDir = await files.DownloadVersionAsync( toTemp, toTemp: true );
		Assert.True( writtenTempDir.Ok, writtenTempDir.Error );
		Assert.Equal( expectedPathway, toTemp.WinPathway );
		Result<VersionMovePlan> moveToWorking = files.PlanMove( toTemp, toTemp: true );
		Assert.True( moveToWorking.Ok, moveToWorking.Error );
		Assert.Equal( Path.Combine( writtenTempDir.Value!, "part.txt" ), moveToWorking.Value!.To.FullName );
		Assert.True( moveToWorking.Value.To.Exists );
	}

	[Fact]
	public void LocalFileWriter_And_PwaPaths_HandleSameFolderFileName_AndRejectTraversal()
	{
		using ScopedOdooEnvironment env = new();

		Assert.Equal( Path.Combine( env.Vault, "README", "README" ),
			LocalFileWriter.LocalTargetPath( TestKit.StubFile( "README", "README", "hi" ) ) );

		HackFile traversalName = TestKit.StubFile( "../evil.txt", env.Vault, "bad" );
		Assert.Null( LocalFileWriter.LocalTargetPath( traversalName ) );
		Assert.Null( LocalFileWriter.Write( traversalName ) );
		Assert.Null( LocalFileWriter.Write(
			TestKit.StubFile( "evil.txt", Path.Combine( Path.GetDirectoryName( env.Vault )!, "Outside" ), "bad" ) ) );
		Assert.Null( PwaPaths.ToAbsolute( @"root\..\..\outside.txt" ) );
		Assert.Null( PwaPaths.ToAbsolute( "root / .. / outside.txt" ) );
	}

	[Fact]
	public async Task PdmWorkflowService_CheckoutLatestAsync_SkipsCheckout_WhenDownloadAborts()
	{
		await using OdooTestHost host = OdooMock.Create()
			.On( HpVersion.ModelName, "get_recursive_dependency_entries", new[] { 10 } )
			.On( HpEntry.ModelName, "get_recursive_dependency_entries_by_entries", new[] { 10 } )
			.OnRows( HpEntry.ModelName, "related_browse",
				OdooRows.Version( 100, "part.txt", checksum: new string( '1', 40 ), size: 5 ) )
			.OnError( HpVersion.ModelName, "read", "IOError", "download failed" )
			.Host().WithNode();
		RecordingReporter reporter = new();

		await new PdmWorkflowService( reporter ).CheckoutLatestAsync( [ 10 ] );
		Assert.DoesNotContain( host.Calls, c => c.ModelMethod == "checkout_entry" );
		Assert.Contains( reporter.Notices, n => n.Message.Contains( "NOT downloaded" ) );
	}

	[Fact]
	public async Task PdmWorkflowService_ChangeCheckoutAsync_LogsErrorAndNotifies_WhenEntrySearchReadFails()
	{
		bool failFirst = true;
		bool failOthers = false;
		await using OdooTestHost host = OdooMock.Create()
			.On( HpEntry.ModelName, "get_recursive_dependency_entries_by_entries", new[] { 10 } )
			.On( HpEntry.ModelName, "search_read", call => failFirst
				? JsonRpc.Error( "AccessError", "entry lookup denied" )
				: failOthers && call.DomainJson.Contains( "\"!=\"" )
					? JsonRpc.Error( "UserError", "holder lookup failed" )
					: Array.Empty<object>() )
			.Host();

		async Task RunCaseAsync(
			Func<PdmWorkflowService, Task> invoke, string caption, string snippet, Predicate<RpcCall> forbidden )
		{
			RecordingReporter rep = new();
			await invoke( new PdmWorkflowService( rep ) );
			Assert.DoesNotContain( host.Calls, forbidden );
			Assert.Contains( rep.Logs, l => l.Status == StatusMessage.ERROR && l.Message.Contains( snippet ) );
			Assert.Contains( rep.Notices, n => n.Caption == caption && n.Message.Contains( snippet ) );
		}

		await RunCaseAsync( s => s.CheckoutAsync( [ 10 ] ), "Checkout Files", "entry lookup denied",
			c => c.Is( HpEntry.ModelName, "read" ) || c.ModelMethod == "checkout_entry" );
		Assert.Contains( host.Calls, c => c.Is( HpEntry.ModelName, "search_read" ) );
		await RunCaseAsync( s => s.UnCheckoutAsync( [ 10 ] ), "UnCheckout Files", "entry lookup denied",
			c => c.ModelMethod == "write" );
		failFirst = false;
		failOthers = true;
		await RunCaseAsync( s => s.UnCheckoutAsync( [ 10 ] ), "UnCheckout Files", "holder lookup failed",
			c => c.ModelMethod == "write" );
	}

	[Fact]
	public async Task PdmWorkflowService_CommitAsync_CatchesOdooException_AndNotifiesOnFailure()
	{
		await using OdooTestHost host = OdooMock.Create()
			.OnError( HpPDMCommit.ModelName, "create", "AccessError", "cannot create commit" ).Host();
		string path = host.WriteVaultText( "file.txt", "content" );
		RecordingReporter reporter = new();

		await new PdmWorkflowService( reporter ).CommitAsync( [ HackFile.GetFromPath( path )! ] );
		Assert.Contains( reporter.Logs, l => l.Status == StatusMessage.ERROR && l.Message.Contains( "cannot create commit" ) );
		Assert.Contains( reporter.Notices, n => n.Message.Contains( "Commit failed" ) );
	}

	[Fact]
	public async Task PdmWorkflowService_CollectCommitFilesAsync_TerminatesAll_WhenAnySolidWorksFileBroken()
	{
		using ScopedOdooEnvironment env = new();
		string goodTxt = env.WriteVaultText( "good.txt", "ok" );
		string brokenAsm = env.WriteVaultText( "broken.SLDASM", "corrupt sldasm" );
		RecordingReporter reporter = new();

		HashSet<HackFile> files = await new PdmWorkflowService( reporter ).CollectCommitFilesAsync(
		[
			new EntryRow { Name = "good.txt", FullName = goodTxt, Type = "txt", ReprType = EntryReprType.Local },
			new EntryRow { Name = "broken.SLDASM", FullName = brokenAsm, Type = "sldasm", ReprType = EntryReprType.Local },
		] );
		Assert.Empty( files );
		Assert.Contains( reporter.Logs, l => l.Status == StatusMessage.ERROR && l.Message == "Commit Terminated" );
	}

	[Fact]
	public async Task DependencyScanner_ScanFolder_HandlesMissingFolder_OutOfPwaNonSw_AndDeduplicatesBroken()
	{
		using ScopedOdooEnvironment env = new();
		var (missingFiles, missingBroken) = await DependencyScanner.GetFolderWithDependenciesAsync(
			Path.Combine( env.Vault, "DoesNotExist" ) );
		Assert.Empty( missingFiles );
		Assert.Empty( missingBroken );

		string outsideDir = Directory.CreateDirectory( Path.Combine( Path.GetDirectoryName( env.Vault )!, "OutsideFolder" ) ).FullName;
		File.WriteAllText( Path.Combine( outsideDir, "note.txt" ), "outside" );
		var (outFiles, outBroken) = await DependencyScanner.GetFolderWithDependenciesAsync( outsideDir );
		Assert.Empty( outFiles );
		Assert.Equal( HackResult.OutOfPWA, Assert.Single( outBroken ).Reason );

		string swDir = Directory.CreateDirectory( Path.Combine( env.Vault, "SwDup" ) ).FullName;
		foreach( string sample in new[] { "new.SLDASM", "old.SLDASM", "new.SLDPRT" } )
			File.Copy( SwSamples.Old( sample ), Path.Combine( swDir, sample ) );
		var (_, swBroken) = await DependencyScanner.GetFolderWithDependenciesAsync( swDir );
		Assert.Equal( 1, swBroken.Count( b => b.FullPath?.EndsWith( "tmp engine 2.SLDPRT", StringComparison.OrdinalIgnoreCase ) is true ) );
	}

	[Fact]
	public async Task CheckoutOperations_SetsExplicitLastError_WhenNodeOrVersionMissing_AndUpdatesReadOnly()
	{
		byte[] partBytes = "hello"u8.ToArray();
		await using OdooTestHost host = new( call => call.Is( HpVersion.ModelName, "read" )
			? (object)new object[] { OdooRows.Version( 20, "part.txt", partBytes, wcn: @"root\part.txt", includeContents: false ) }
			: call.ModelMethod is "checkout_entry" or "write" );
		string local = host.WriteVaultBytes( "part.txt", partBytes );

		HpEntry missingVersion = new() { id = 1, name = "no_ver.txt", deleted = false };
		Assert.False( await OpCheckout.CheckOutEntryAsync( missingVersion ) );
		Assert.Contains( "no committed version", missingVersion.LastError );

		HpEntry valid = new() { id = 2, name = "part.txt", deleted = false, latest_version_id = 20, windows_complete_name = @"root\part.txt" };
		host.WithLookups( OdooLookupCache.Empty );
		Assert.False( await OpCheckout.CheckOutEntryAsync( valid ) );
		Assert.Contains( "hp.node", valid.LastError );

		host.WithNode();
		await OpCheckout.CheckOutEntriesAsync( [ valid ] );
		Assert.Equal( 10, valid.checkout_user?.id );
		Assert.False( new FileInfo( local ).IsReadOnly );

		await OpCheckout.UnCheckOutEntriesAsync( [ valid ], currentUserId: 10 );
		Assert.Null( valid.checkout_user );
		Assert.True( new FileInfo( local ).IsReadOnly );
	}

	[Fact]
	public async Task DeleteOperations_SetDeletedAsync_FallsBackPerEntry_AndPermanentDeleteExecutesChain()
	{
		await using OdooTestHost host = OdooMock.Create()
			.On( HpEntry.ModelName, "write", call => call.IntArrayArg( 5 ) switch
			{
				{ Length: > 1 } => JsonRpc.Error( "UserError", "checked out to another user" ),
				[ 2 ] => JsonRpc.Error( "UserError", "held by Alice" ),
				_ => true,
			} )
			.OnRows( HpEntry.ModelName, "related_browse", new { id = 301 } )
			.Default( call => call.ModelMethod == "search" ? new[] { 901 } : true )
			.Host();

		HpEntry e1 = new() { id = 1, name = "ok.txt" };
		HpEntry e2 = new() { id = 2, name = "held.txt" };
		MockStatusLogger log = new();

		Assert.False( await OpDelete.SetDeletedAsync( [ e1, e2 ], deleted: true, log ) );
		Assert.True( e1.deleted );
		Assert.Null( e2.deleted );
		Assert.Contains( "held by Alice", e2.LastError );
		Assert.False( log.HasMessageContaining( "Could not mark ok.txt" ) );
		Assert.True( log.HasMessageContaining( "Could not mark held.txt" ) );

		Assert.True( await OpDelete.PermanentDeleteEntry( [ 1 ], log ) );
		Assert.Contains( host.Calls, c => c.Is( HpEntry.ModelName, "permanent_delete" ) );
		Assert.DoesNotContain( host.Calls, c => c.ModelMethod == "unlink" );
	}

	[Fact]
	public async Task ServerCommit_FailedStartCall_RetriesUntilTheServerReportsTheOutcome()
	{
		int starts = 0;
		await using OdooTestHost host = OdooMock.Create()
			.On( HpPDMCommit.ModelName, "start_commit", _ => Interlocked.Increment( ref starts ) == 1
				? new MockHttpResponse( 502, "Bad Gateway", "upstream timed out" )
				: OdooRows.CommitOutcome( 900, committed: true, errored: false ) )
			.On( HpPDMCommit.ModelName, "read", OdooRows.CommitOutcome( 900, committed: false, errored: false ) )
			.Default( true ).Host();
		int[] savedDelays = HpPDMCommit.OutcomeRetryDelaysMs;
		HpPDMCommit.OutcomeRetryDelaysMs = [ 1, 1 ];
		try
		{
			HpPDMCommit commit = new() { id = 900 };
			(bool committed, string? error) = await commit.ServerCommit();
			Assert.True( committed, error );
			Assert.True( commit.committed );
			Assert.Equal( 2, starts );
		}
		finally
		{
			HpPDMCommit.OutcomeRetryDelaysMs = savedDelays;
		}
	}

	[Fact]
	public async Task ServerCommit_FailedStartCall_ReportsTheServersErrorOnceDecided()
	{
		await using OdooTestHost host = OdooMock.Create()
			.On( HpPDMCommit.ModelName, "start_commit", new MockHttpResponse( 502, "Bad Gateway", "upstream timed out" ) )
			.On( HpPDMCommit.ModelName, "read",
				OdooRows.CommitOutcome( 901, committed: false, errored: true, "duplicate entry" ) )
			.Default( true ).Host();

		(bool committed, string? error) = await new HpPDMCommit { id = 901 }.ServerCommit();
		Assert.False( committed );
		Assert.Equal( "duplicate entry", error );
		Assert.Single( host.Calls, c => c.ModelMethod == "start_commit" );
	}

	[Fact]
	public async Task ContentTransfer_UploadAndDownload_RoundTripChunked()
	{
		await using OdooTestHost host = OdooMock.UploadStore().Host();
		byte[] payload = RandomNumberGenerator.GetBytes( 2500 );
		using MemoryStream uploadStream = new( payload );
		Result<int> up = await ContentTransfer.UploadAsync( uploadStream );
		Assert.True( up.Ok, up.Error );
		Assert.Equal( 77, up.Value );

		Result<byte[]> dl = await ContentTransfer.DownloadBytesAsync( TestKit.HpVer( 88, "big.bin", payload ) );
		Assert.True( dl.Ok, dl.Error );
		Assert.Equal( payload, dl.Value );
	}

	[Fact]
	public void HpVersionProperty_GetValueType_HandlesZeroAndFalse_AndExtToPropIsCaseInsensitive()
	{
		using ScopedOdooEnvironment env = new();
		OdooDefaults.Instance.Lookups = TestKit.PropCache( ( 1, "Mass", "number" ), ( 2, "Approved", "yesno" ) );

		Assert.True( OdooDefaults.Instance.ExtToProp.ContainsKey( "MASS" ) );
		Assert.Equal( PropertyType.Number, new HpVersionProperty { prop_id = 1, number_value = 0f, yesno_value = false }.GetValueType() );
		Assert.Equal( PropertyType.Yesno, new HpVersionProperty { prop_id = 2, number_value = 0f, yesno_value = false }.GetValueType() );
		Assert.Equal( PropertyType.Number, new HpVersionProperty { number_value = 0f }.GetValueType() );
		Assert.Equal( PropertyType.Yesno, new HpVersionProperty { yesno_value = false }.GetValueType() );
	}

	[Fact]
	public void EntryStatusResolver_LockedLocalFile_ReturnsUnknownInsteadOfRo()
		=> Assert.Equal( FileStatus.Unknown, EntryStatusResolver.ResolveRemote(
			false, null, 10, "abc", null, DateTime.UtcNow, DateTime.UtcNow ) );

	[Fact]
	public async Task EntryListService_LoadAsync_ThrowsOnRpcFailure_AndReconcilesMixedAndZeroByteEntries()
	{
		await using OdooTestHost host = OdooMock.Create()
			.On( HpDirectory.ModelName, "get_entries", call => call.Args[ 5 ][ 0 ].GetInt32() == 999
				? JsonRpc.Error( "UserError", "dir error" )
				: new Dictionary<string, object?>
				{
					[ "empty.txt" ] = OdooRows.GetEntriesItem( 1, "txt", "root / empty.txt", 0, 11, false ),
					[ "remote.txt" ] = OdooRows.GetEntriesItem( 2, "txt", "root / remote.txt", 5, 12, new string( '1', 40 ) ),
				} )
			.Default( (object?)null ).Host();
		host.WriteVaultBytes( "empty.txt", [] );
		host.WriteVaultText( "local.txt", "local" );

		QueryEntryList listService = new();
		await Assert.ThrowsAsync<OdooException>( () => listService.LoadAsync( 999, "root", false, false, CancellationToken.None ) );

		EntryListResult loaded = await listService.LoadAsync( 1, "root", false, false, CancellationToken.None );
		Assert.Equal( 2, loaded.RemoteCount );
		Assert.Equal( 1, loaded.LocalOnlyCount );
		Assert.Equal( FileStatus.Ok, Assert.Single( loaded.Rows, r => r.Name == "empty.txt" ).Status );
		Assert.Equal( FileStatus.Ro, Assert.Single( loaded.Rows, r => r.Name == "remote.txt" ).Status );
		Assert.Equal( FileStatus.Lo, Assert.Single( loaded.Rows, r => r.Name == "local.txt" ).Status );
	}

	[Fact]
	public async Task EntrySearchService_PropertyFilters_QueryHpVersionPropertyVersionId()
	{
		await using OdooTestHost host = OdooMock.Create()
			.OnRows( HpVersionProperty.ModelName, "search_read", OdooRows.PropHit( 1, 101, 55, "Part.sldprt" ) )
			.OnRows( HpEntry.ModelName, "search_read", OdooRows.Entry( 55, "Part.sldprt", dirCompleteName: "root / Parts" ) )
			.Host().WithProperties( ( 7, "Mass", "number" ) );

		List<SearchRow> rows = await new QuerySearch().SearchAsync(
			SearchQ( props: new SearchPropertiesRow { ID = 7, Comparer = Operators.GreaterThan, Value = "2.5" } ) );

		Assert.Equal( 55, Assert.Single( rows ).Id );
		Assert.Contains( nameof( HpVersionProperty.version_id ),
			Assert.Single( host.Calls, c => c.Model == HpVersionProperty.ModelName ).FieldsJson );
		Assert.Contains( nameof( HpEntry.latest_version_id ),
			Assert.Single( host.Calls, c => c.Model == HpEntry.ModelName ).DomainJson );
	}

	[Fact]
	public async Task EntrySearchService_LocalOnly_MatchesServerByLocalNames_WhateverTheComparer()
	{
		await using OdooTestHost host = OdooMock.Create()
			.OnRows( HpEntry.ModelName, "search_read", OdooRows.Entry( 5, "bracket-a.sldprt", dirCompleteName: "root / Parts" ) )
			.Host();
		host.WriteVaultText( "Parts/Bracket-A.sldprt", "on the server" );
		host.WriteVaultText( "Parts/Local-B.txt", "only here" );

		List<SearchRow> rows = await new QuerySearch().SearchAsync( SearchQ( "-", "=", localOnly: true ) );
		Assert.Equal( "Local-B.txt", Assert.Single( rows ).Name );
		string domain = Assert.Single( host.Calls, c => c.Is( HpEntry.ModelName, "search_read" ) ).DomainJson;
		Assert.Contains( "=ilike", domain );
		Assert.Contains( "Bracket-A.sldprt", domain );
		Assert.DoesNotContain( "\"-\"", domain );
	}

	[Fact]
	public async Task EntrySearchService_LocalOnly_ServerFailure_IsReportedNotTreatedAsNoMatches()
	{
		await using OdooTestHost host = OdooMock.Create()
			.OnError( HpEntry.ModelName, "search_read", "AccessError", "denied" ).Host();
		host.WriteVaultText( "anything.txt", "x" );

		await Assert.ThrowsAsync<InvalidOperationException>(
			() => new QuerySearch().SearchAsync( SearchQ( "", "=", localOnly: true ) ) );
	}

	[Fact]
	public async Task EntryDetailsService_And_DirectoryTreeService_LoadExpectedData()
	{
		await using OdooTestHost host = OdooMock.Create()
			.On( HpEntry.ModelName, "related_browse", call => call.Args[ 6 ].GetString() switch
			{
				"version_ids" => (object[])[ new { id = 200, create_uid = OdooRows.M2O( 10, "Alice" ), file_size = 100 } ],
				"version_ids.version_property_ids" => (object[])[ new
				{
					id = 300, version_id = 200, prop_id = 1, prop_name = "Mass", number_value = 0.0, yesno_value = false,
				} ],
				_ => Array.Empty<object>(),
			} )
			.On( HpDirectory.ModelName, "get_children_directories_by_id",
				OdooRows.DirNode( 1, "root", new() { [ "RemoteOnly" ] = OdooRows.DirNode( 2, "RemoteOnly" ) } ) )
			.Host().WithLookups( new OdooLookupCache
			{
				HpDirectoryRoot = new HpDirectory { id = 1, name = "root", IsRecord = true },
				IdToProp = new() { [ 1 ] = new HpProperty { id = 1, name = "Mass", prop_type = "number" } },
				IdToUser = new() { [ 10 ] = new HpUser { id = 10, name = "Alice" } },
			} );
		Directory.CreateDirectory( Path.Combine( host.Vault, "LocalOnly" ) );

		QueryEntryDetails details = new();
		EntryRow entry = new() { Id = 10, LatestId = 200 };
		Assert.Equal( "Alice", Assert.Single( await details.GetHistoryAsync( entry ) ).ModUser?.name );
		PropertiesRow prop = Assert.Single( await details.GetPropertiesAsync( entry ) );
		Assert.Equal( PropertyType.Number, prop.Type );
		Assert.Equal( 0f, prop.ValueData );

		DirectoryNode? root = await new QueryTree().LoadAsync();
		Assert.NotNull( root );
		Assert.NotNull( root!.FindChild( "RemoteOnly" ) );
		Assert.NotNull( root.FindChild( "LocalOnly" ) );
	}

	[Fact]
	public void EntryFileService_CountFilesIsRecursive_AndDeleteFilesSkipsLockedFiles()
	{
		using ScopedOdooEnvironment env = new();
		string f1 = env.WriteVaultText( "Sub/a.txt", "1" );
		string f2 = env.WriteVaultText( "Sub/Inner/b.txt", "2" );

		EntryFileService files = new();
		Assert.Equal( 2, files.CountFiles( Path.Combine( env.Vault, "Sub" ) ) );

		using FileStream lockHandle = new( f1, FileMode.Open, FileAccess.ReadWrite, FileShare.None );
		files.DeleteFiles( [ new FileInfo( f1 ), new FileInfo( f2 ) ] );
		Assert.False( File.Exists( f2 ) );
	}

	[Fact]
	public async Task ProfileStore_WriteIsAtomic_AndApplyClearsLookupsAndBlankedFields()
	{
		using ScopedOdooEnvironment env = new();
		OdooDefaults.Instance.OdooPort = "8069";
		OdooDefaults.Instance.Lookups = new OdooLookupCache { HpProperties = [ new HpProperty { id = 1, name = "P" } ] };

		string profilePath = Path.Combine( env.TempDir, "nested", "profile.json" );
		SavedProfileData saved = new()
		{
			OdooAddress = "10.0.0.99", OdooPort = "", OdooDb = "newdb", OdooUseHttps = true,
			OdooCredentialTarget = "CustomTarget", PWAPathAbsolute = env.Vault, Username = "bob", Password = "pw",
		};
		await ProfileStore.WriteAsync( profilePath, saved );
		Assert.Empty( Directory.GetFiles( Path.GetDirectoryName( profilePath )!, "*.tmp" ) );

		SavedProfileData? loaded = await ProfileStore.ReadAsync( profilePath );
		Assert.NotNull( loaded );
		ProfileStore.Apply( loaded! );
		Assert.Equal( "10.0.0.99", OdooDefaults.Instance.OdooAddress );
		Assert.Equal( "", OdooDefaults.Instance.OdooPort );
		Assert.Equal( 0, OdooDefaults.Instance.OdooId );
		Assert.Same( OdooLookupCache.Empty, OdooDefaults.Instance.Lookups );
		Assert.Empty( OdooDefaults.Instance.HpProperties ?? [] );
	}

	[Fact]
	public void LoginSession_ObservableRingBuffer_And_TransferRateTracker_ThreadSafetyAndInvariants()
	{
		LoginSession session = new();
		Parallel.For( 0, 100, i => session.LoggedInAs( $"user-{i % 3}" ) );
		Assert.True( session.IsLoggedIn );
		Assert.NotNull( session.Account );

		ObservableRingBuffer<int> ring = new( 4 );
		Assert.Throws<ArgumentNullException>( () => ring.AddRange( null! ) );
		ring.AddRange( [ 1, 2, 3, 4 ] );
		int? countDuringResize = null;
		ring.PropertyChanged += ( _, e ) =>
		{
			if( e.PropertyName == nameof( ring.Capacity ) )
				countDuringResize = ring.Count;
		};
		ring.Resize( 2 );
		Assert.Equal( 2, countDuringResize );
		Parallel.For( 0, 200, i => ring.Add( i ) );
		Assert.Equal( 2, ring.Count );

		TransferRateTracker tracker = new();
		Parallel.For( 0, 100, _ =>
		{
			tracker.BeginTransfer();
			tracker.AddBytes( 1024 );
		} );
		tracker.EndTransfer();
		Assert.Equal( 100 * 1024, tracker.TotalBytes );
	}

	[Fact]
	public async Task ClientUpdate_UsesExeFallback_AndDeletesEmptyTempDirOnFailure()
	{
		using TempDir before = new( "clientupd", create: false );
		Assert.DoesNotContain( "is null", Operators.Unset.ToOdoo() );
		Assert.Equal( "=", Operators.Unset.ToOdoo() );

		HashSet<string> existingDirs = [ .. Directory.GetDirectories( Path.GetTempPath(), "hackpdm-update-*" ) ];
		Result<string> failed = await ClientUpdate.DownloadInstallerAsync( before.Combine( "setup.exe" ), new string( 'a', 64 ) );
		Assert.False( failed.Ok );
		Assert.All( Directory.GetDirectories( Path.GetTempPath(), "hackpdm-update-*" ), d => Assert.Contains( d, existingDirs ) );
	}

	[Fact]
	public async Task LocalFileWatcher_SwitchVault_And_ErrorRecoveryDoesNotRecreateDeletedVault()
	{
		using TempDir root1 = new( "w1", create: false );
		using TempDir root2 = new( "w2", create: false );
		ConcurrentQueue<LocalFileChange> seen = new();
		using LocalFileWatcher watcher = new();
		watcher.Changed += batch =>
		{
			foreach( LocalFileChange c in batch )
				seen.Enqueue( c );
		};

		watcher.Watch( root1.Path );
		Directory.Delete( root1.Path, recursive: true );
		Assert.False( Directory.Exists( root1.Path ) );

		watcher.Watch( root2.Path );
		string freshPath = root2.Combine( "fresh.txt" );
		await File.WriteAllTextAsync( freshPath, "ok" );
		await TestKit.WaitUntilAsync( () => seen.Any( c => string.Equals( c.FullPath, freshPath, PwaPaths.PathComparison ) ) );
		Assert.False( Directory.Exists( root1.Path ) );
		Assert.DoesNotContain( seen, c => c.FullPath.StartsWith( root1.Path, StringComparison.OrdinalIgnoreCase ) );
	}

	[Fact]
	public async Task LocalFileWatcher_ErrorBurstAndStaleWatcherError_DoNotSuppressEventsAfterVaultSwitch()
	{
		using TempDir root1 = new( "wb1", create: false );
		using TempDir root2 = new( "wb2", create: false );
		ConcurrentQueue<LocalFileChange> seen = new();
		int overflowCount = 0;
		using LocalFileWatcher watcher = new();
		watcher.Changed += batch => {
			foreach( LocalFileChange change in batch ) {
				seen.Enqueue( change );
			}
		};
		watcher.Overflowed += () => Interlocked.Increment( ref overflowCount );

		watcher.Watch( root1.Path );
		FileSystemWatcher? firstWatcher = watcher.ActiveWatcher;
		Assert.NotNull( firstWatcher );

		watcher.OnWatcherError( root1.Path, firstWatcher!, new IOException( "vault1 error" ) );
		Assert.Equal( 1, Volatile.Read( ref overflowCount ) );
		Assert.Null( watcher.ActiveWatcher );
		Assert.True( watcher.IsBurstActive );
		Assert.Equal( 1, watcher.ConsecutiveOverflows );
		Directory.Delete( root1.Path, recursive: true );

		watcher.Watch( root2.Path );
		FileSystemWatcher? secondWatcher = watcher.ActiveWatcher;
		Assert.NotNull( secondWatcher );
		Assert.NotSame( firstWatcher, secondWatcher );
		Assert.False( watcher.IsBurstActive );
		Assert.Equal( 0, watcher.ConsecutiveOverflows );

		watcher.OnWatcherError( root1.Path, firstWatcher!, new IOException( "delayed stale error" ) );
		Assert.Same( secondWatcher, watcher.ActiveWatcher );
		Assert.False( watcher.IsBurstActive );
		Assert.Equal( 0, watcher.ConsecutiveOverflows );
		Assert.Equal( 1, Volatile.Read( ref overflowCount ) );

		string freshPath = root2.Combine( "fresh.txt" );
		await File.WriteAllTextAsync( freshPath, "ok" );
		await TestKit.WaitUntilAsync( () => seen.Any( c => string.Equals( c.FullPath, freshPath, PwaPaths.PathComparison ) ) );
		Assert.False( Directory.Exists( root1.Path ) );
		Assert.Equal( 1, Volatile.Read( ref overflowCount ) );
		Assert.DoesNotContain( seen, c => c.FullPath.StartsWith( root1.Path, StringComparison.OrdinalIgnoreCase ) );
	}

	[Fact]
	public async Task EntryFileService_HasConflictingLocalCopyAsync_DetectsMismatchAndMatch()
	{
		using ScopedOdooEnvironment env = new();
		byte[] payload = "bolt v1"u8.ToArray();
		env.WriteVaultBytes( "Parts/bolt.txt", payload );

		EntryFileService svc = new();
		string absDir = Path.Combine( env.Vault, "Parts" );
		Assert.False( await svc.HasConflictingLocalCopyAsync( TestKit.HpVer( 0, "bolt.txt", payload, winPath: absDir ) ) );
		Assert.True( await svc.HasConflictingLocalCopyAsync(
			new HpVersion { name = "bolt.txt", WinPathway = absDir, checksum = new string( '0', 40 ) } ) );
	}

	[Fact]
	public async Task ContentTransfer_UploadAsync_UsesValidPrecomputedSha1_AndRejectsInvalidByRehashing()
	{
		List<string?> sentHashes = [];
		await using OdooTestHost host = OdooMock.UploadStore( onBegin: ( _, hash ) => sentHashes.Add( hash ) ).Host();
		byte[] content = "hello chunked upload"u8.ToArray();
		const string customSha = "ABCDEF0123456789ABCDEF0123456789ABCDEF01";

		await using( MemoryStream s1 = new( content ) )
			Assert.True( ( await ContentTransfer.UploadAsync( s1, precomputedSha1: customSha ) ).Ok );
		Assert.Equal( customSha.ToLowerInvariant(), sentHashes[ 0 ] );

		await using( MemoryStream s2 = new( content ) )
			Assert.True( ( await ContentTransfer.UploadAsync( s2, precomputedSha1: "not-a-valid-sha" ) ).Ok );
		Assert.Equal( TestKit.Sha1Hex( content ), sentHashes[ 1 ] );
	}

	[Fact]
	public async Task ContentTransfer_UploadAsync_ParsesInt64ChunkOffsetsAboveIntMaxValue()
	{
		const long totalSize = (long)int.MaxValue + 1024L;
		const long firstAckOffset = (long)int.MaxValue + 512L;
		List<long> seenOffsets = [];
		await using OdooTestHost host = OdooMock.Create()
			.On( "hp.upload", "upload_begin", new { id = 42, received = 0L } )
			.On( "hp.upload", "upload_chunk", call => {
				long sentOffset = call.Args[ 6 ].GetInt64();
				seenOffsets.Add( sentOffset );
				return sentOffset == 0L ? firstAckOffset : totalSize;
			} )
			.On( "hp.upload", "upload_finish", true )
			.Host();

		using IDisposable _ = TestKit.TransferLimits( chunkBytes: 512 );
		using VirtualSizedStream stream = new( totalSize );
		Result<int> result = await ContentTransfer.UploadAsync(
			stream,
			precomputedSha1: new string( 'a', 40 ) );

		Assert.True( result.Ok, result.Error );
		Assert.Equal( 42, result.Value );
		Assert.Equal<long>( [ 0L, firstAckOffset ], seenOffsets );
	}

	[Fact]
	public async Task ContentTransfer_DownloadToTempFileAsync_StagingDirectoryFailure_ReturnsFailureResult()
	{
		using TempDir temp = new( "ct-staging-fail" );
		string blockingFile = temp.WriteText( "file-instead-of-dir", "blocker" );
		HpVersion version = TestKit.HpVer( 501, "part.bin", "payload"u8.ToArray() );

		Result<string> result = await ContentTransfer.DownloadToTempFileAsync(
			version,
			stagingDirectory: Path.Combine( blockingFile, "nested" ),
			token: CancellationToken.None );

		Assert.False( result.Ok );
		Assert.Contains( "could not write a temporary file", result.Error, StringComparison.OrdinalIgnoreCase );
	}

	[Fact]
	public async Task PdmWorkflowService_CommitAsync_PreTryFailure_ClearsActiveCommitState()
	{
		await using OdooTestHost host = OdooMock.Commit( 910 ).Host();
		string filePath = host.WriteVaultText( "pre-try-fail.txt", "payload" );
		HackFile file = HackFile.GetFromPath( filePath )!;

		PdmWorkflowService failSvc = host.Workflow( new ThrowOnBeginReporter() );
		await Assert.ThrowsAsync<InvalidOperationException>( () => failSvc.CommitAsync( [ file ] ) );

		Assert.False( failSvc.HasActiveCommit );
		await failSvc.WaitActiveCommitCleanupAsync( TimeSpan.FromSeconds( 5 ) ).Wait5s();
	}

	private sealed class VirtualSizedStream( long length ) : Stream
	{
		public override bool CanRead => true;
		public override bool CanSeek => true;
		public override bool CanWrite => false;
		public override long Length => length;
		public override long Position { get; set; }

		public override int Read( byte[] buffer, int offset, int count )
		{
			long remaining = length - this.Position;
			if( remaining <= 0 )
				return 0;
			int take = (int)Math.Min( count, remaining );
			buffer.AsSpan( offset, take ).Fill( 0x5A );
			this.Position += take;
			return take;
		}

		public override long Seek( long offset, SeekOrigin origin )
		{
			this.Position = origin switch {
				SeekOrigin.Begin => offset,
				SeekOrigin.Current => this.Position + offset,
				SeekOrigin.End => length + offset,
				_ => throw new ArgumentOutOfRangeException( nameof( origin ) ),
			};
			return this.Position;
		}

		public override void Flush()
		{
		}

		public override void SetLength( long value ) => throw new NotSupportedException();
		public override void Write( byte[] buffer, int offset, int count ) => throw new NotSupportedException();
	}

	private sealed class ThrowOnBeginReporter : IOperationReporter
	{
		public void Log( StatusMessage status, string message ) { }
		public void ShowWindow() { }
		public CancellationTokenSource BeginOperation() => throw new InvalidOperationException( "begin-failed" );
		public CancellationTokenSource BeginOperation( bool canPause ) => throw new InvalidOperationException( "begin-failed" );
		public void Cancel() { }
		public void SetTotal( int total ) { }
		public void Advance( int processed, int skipped = 0 ) { }
		public void SetProcessed( int processed ) { }
		public void AddDownloadedBytes( long bytes ) { }
		public void AddUploadedBytes( long bytes ) { }
		public void Complete() { }
		public Task NotifyAsync( string message, string caption = "Status" ) => Task.CompletedTask;
	}

	[Fact]
	public async Task VersionFileService_DownloadAllAsync_DownloadsInlineAndRemoteVersionsParallelSafe()
	{
		byte[] inlineData = "inline-data"u8.ToArray();
		byte[] remoteData = "remote-data"u8.ToArray();
		await using OdooTestHost host = OdooMock.Create()
			.OnRows( HpVersion.ModelName, "read",
				OdooRows.Version( 502, "remote.txt", remoteData, wcn: @"root\Sub\remote.txt", includeContents: true ) )
			.Host();

		Assert.Empty( await VersionFileService.DownloadAllAsync(
		[
			TestKit.HpVer( 501, "inline.txt", inlineData, winPath: "Sub", inline: true ),
			TestKit.HpVer( 502, "remote.txt", remoteData, winPath: "Sub" ),
		] ) );
		Assert.Equal( "inline-data", await File.ReadAllTextAsync( Path.Combine( host.Vault, "Sub", "inline.txt" ) ) );
		Assert.Equal( "remote-data", await File.ReadAllTextAsync( Path.Combine( host.Vault, "Sub", "remote.txt" ) ) );
	}

	[Fact]
	public async Task EntryDetailsAndSearch_PropagateCancellationToken_AndPreviewFastPath()
	{
		await using OdooTestHost host = OdooMock.Create().Host();
		QueryEntryDetails details = new();
		Assert.Null( await details.GetPreviewImageAsync( null ) );
		Assert.Null( await details.GetLocalPreviewImageAsync( null ) );

		await Assert.ThrowsAnyAsync<OperationCanceledException>( () =>
			details.GetHistoryAsync( new EntryRow { Id = 1, Name = "a", Status = FileStatus.Ok }, TestKit.Canceled ) );
		await Assert.ThrowsAnyAsync<OperationCanceledException>( () =>
			new QuerySearch().SearchAsync( SearchQ( "a", "=" ), TestKit.Canceled ) );
	}

	[Fact]
	public async Task QueryEntryDetails_NeverRequestsHeavyBlobs_AcrossDetailTabs()
	{
		List<string[]> requestedFieldLists = [];
		string[] ExtractFields( RpcCall call )
		{
			JsonElement fieldsArg = call.ModelMethod == "related_browse" ? call.Args[ 7 ] : call.Args[ 6 ];
			string[] fields = fieldsArg.ValueKind == JsonValueKind.Array
				? [ .. fieldsArg.EnumerateArray().Select( static e => e.GetString() ?? "" ) ]
				: [];
			requestedFieldLists.Add( fields );
			return fields;
		}

		await using OdooTestHost host = OdooMock.Create()
			.On( HpEntry.ModelName, "related_browse", call =>
			{
				ExtractFields( call );
				return call.Args[ 6 ].GetString() switch
				{
					"version_ids" => (object[])[ new { id = 200, create_uid = OdooRows.M2O( 10, "Alice" ), file_size = 178_000_000 } ],
					"version_ids.version_property_ids" => Array.Empty<object>(),
					_ => [ new { id = 200, name = "big.sldasm", file_size = 178_000_000 } ],
				};
			} )
			.On( HpVersion.ModelName, "related_browse", call =>
			{
				ExtractFields( call );
				return Array.Empty<object>();
			} )
			.On( HpVersion.ModelName, "read", call =>
			{
				ExtractFields( call );
				return (object[])[ new { id = 200, name = "big.sldasm", file_size = 178_000_000 } ];
			} )
			.Host();

		QueryEntryDetails details = new();
		EntryRow withLatest = new() { Id = 10, LatestId = 200 };
		EntryRow withoutLatest = new() { Id = 10, LatestId = null };

		Assert.Single( await details.GetHistoryAsync( withLatest ) );
		Assert.Empty( await details.GetParentsAsync( withLatest ) );
		Assert.Empty( await details.GetChildrenAsync( withLatest ) );
		Assert.Empty( await details.GetPropertiesAsync( withLatest ) );
		Assert.Single( await details.GetVersionInfoAsync( withLatest ) );
		Assert.Single( await details.GetVersionInfoAsync( withoutLatest ) );

		Assert.Equal( 6, requestedFieldLists.Count );
		foreach( string[] fields in requestedFieldLists )
		{
			Assert.NotEmpty( fields );
			Assert.DoesNotContain( nameof( HpVersion.file_contents ), fields );
			Assert.DoesNotContain( nameof( HpVersion.preview_image ), fields );
			Assert.DoesNotContain( nameof( HpVersion.parent_ids ), fields );
			Assert.DoesNotContain( nameof( HpVersion.child_ids ), fields );
		}
	}
}