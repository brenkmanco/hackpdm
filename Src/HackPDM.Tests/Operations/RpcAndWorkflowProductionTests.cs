using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;

using HackPDM.Tests.Characterization;
using HackPDM.Tests.Core;

namespace HackPDM.Tests.Operations;

[Collection( SharedStateCollection.Name )]
public sealed class RpcAndWorkflowProductionTests
{
	private static MockOdooServer CreateUploadServer( Action<int, string?>? onBegin = null, Action<byte[]>? onFinished = null )
	{
		byte[] store = [];
		int nextId = 76;
		return new MockOdooServer( call =>
		{
			if( call.Is( "hp.upload", "upload_begin" ) )
			{
				store = new byte[ call.Args[ 5 ].GetInt32() ];
				int id = Interlocked.Increment( ref nextId );
				onBegin?.Invoke( id, call.Args.GetArrayLength() > 6 ? call.Args[ 6 ].GetString() : null );
				return new Dictionary<string, object?> { [ "id" ] = id, [ "chunk_size" ] = 1024 };
			}
			if( call.Is( "hp.upload", "upload_chunk" ) )
			{
				int offset = call.Args[ 6 ].GetInt32();
				byte[] chunk = Convert.FromBase64String( call.Args[ 7 ].GetString()! );
				if( store.Length >= offset + chunk.Length )
					Array.Copy( chunk, 0, store, offset, chunk.Length );
				return offset + chunk.Length;
			}
			if( call.Is( "hp.upload", "upload_finish" ) )
			{
				onFinished?.Invoke( store );
				return true;
			}
			if( call.Is( HpVersion.ModelName, "read_contents" ) )
			{
				int offset = call.Args[ 6 ].GetInt32();
				int len = Math.Min( call.Args[ 7 ].GetInt32(), store.Length - offset );
				return new Dictionary<string, object?> { [ "data" ] = Convert.ToBase64String( store, offset, len ), [ "size" ] = store.Length };
			}
			return null;
		} );
	}

	[Fact]
	public async Task OdooLookupCache_LoadAsync_DoesNotCreateDuplicateNode_WhenNodeReadFails()
	{
		await using OdooTestHost host = new( call =>
		{
			if( call.Is( HpNode.ModelName, "search_read" ) )
				return JsonRpc.Error( "AccessError", "transient node error" );
			if( call.Is( HpSetting.ModelName, "search_read" ) )
				return new object[]
				{
					new Dictionary<string, object?>
					{
						[ "id" ] = 1, [ "name" ] = "restrict_types", [ "type" ] = "bool", [ "bool_value" ] = true,
					},
				};
			return Array.Empty<object>();
		} );

		OdooLookupCache cache = await OdooLookupCache.LoadAsync();
		Assert.Null( cache.HpNodes );
		Assert.NotNull( cache.HpSettings );
		Assert.DoesNotContain( host.Calls, c => c.Is( HpNode.ModelName, "create" ) );
	}

	[Fact]
	public async Task OdooDefaults_InitializeAsync_FailsAndClearsSession_WhenHpSettingsReadFails()
	{
		await using OdooTestHost host = new( call =>
		{
			if( call.Service == "common" && call.Method == "login" )
				return 42;
			return call.Model == HpSetting.ModelName ? JsonRpc.Error( "UserError", "settings blocked" ) : Array.Empty<object>();
		} );
		OdooDefaults.Instance.OdooId = 0;

		InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>( () => OdooDefaults.Instance.InitializeAsync() );
		Assert.Contains( "settings blocked", ex.Message );
		Assert.Equal( 0, OdooDefaults.Instance.OdooId );
		Assert.Null( OdooDefaults.Instance.HpSettings );
	}

	[Fact]
	public async Task OdooDefaults_InitializeLoginAsync_ConcurrentCalls_LoginOnlyOnce()
	{
		int loginCount = 0;
		await using OdooTestHost host = new( call =>
		{
			if( call.Service != "common" || call.Method != "login" )
				return null;
			Interlocked.Increment( ref loginCount );
			Thread.Sleep( 60 );
			return 77;
		} );
		OdooDefaults.Instance.OdooId = 0;

		await Task.WhenAll( Enumerable.Range( 0, 3 ).Select( _ => OdooDefaults.Instance.InitializeLoginAsync().AsTask() ) );
		Assert.Equal( 1, loginCount );
		Assert.Equal( 77, OdooDefaults.Instance.OdooId );
	}

	[Fact]
	public async Task OdooRpc_LoginAsync_ClearsStaleOdooId_OnFailure()
	{
		await using OdooTestHost host = new( _ => false );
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
				Args =
				[
					"db", 1, "pw", "hp.entry", "search_read",
					OdooDomain.Where( "name", Operators.Unset, null ).ToRpc(),
					new Dictionary<string, object?> { [ "k" ] = new[] { 1, 2 } },
				],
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
		await using OdooTestHost host = new( _ => 123 );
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
		await using OdooTestHost host = new( call =>
		{
			if( call.Is( HpEntry.ModelName, "search_read" ) )
				return new object[]
				{
					OdooRows.Entry(
						11, "Existing_Part.TXT", 101, @"root\Sub\Existing_Part.TXT",
						OdooRows.M2O( 10, "Alice" ), false, OdooRows.M2O( 5, "root / Sub" ) ),
					OdooRows.Entry(
						12, "deleted_part.txt", 102, @"root\Sub\deleted_part.txt",
						false, true, OdooRows.M2O( 5, "root / Sub" ) ),
				};
			if( call.Is( HpVersion.ModelName, "read" ) )
				return new object[]
				{
					new Dictionary<string, object?> { [ "id" ] = 101, [ "checksum" ] = new string( 'a', 40 ), [ "file_size" ] = 12 },
				};
			return Array.Empty<object>();
		} );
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

		string domainJson = Assert.Single( host.Calls, c => c.Model == HpEntry.ModelName ).Args[ 5 ].GetRawText();
		Assert.Contains( "=ilike", domainJson );
		Assert.Contains( @"root\\\\Sub\\\\existing\\_part.txt", domainJson );
		Assert.DoesNotContain( "\"deleted\"", domainJson );
	}

	[Fact]
	public async Task CommitOperations_SegmentCommitFiles_ThrowsOdooException_WhenRpcFails()
	{
		await using OdooTestHost host = new( _ => JsonRpc.Error( "ConnectionError", "rpc down" ) );
		string path = host.WriteVaultText( "a.txt", "hello" );
		await Assert.ThrowsAsync<OdooException>( () => OpCommit.SegmentCommitFilesAsync( [ HackFile.GetFromPath( path )! ] ) );
	}

	[Fact]
	public async Task CommitStaging_FindRemoteEntry_ThrowsOnDeletedCollision_AndMatchesCaseInsensitively()
	{
		await using OdooTestHost host = new( _ => new object[]
		{
			OdooRows.Entry( 77, "Ghost.txt", deleted: true, dirId: OdooRows.M2O( 2, "root" ) ),
		} );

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
		await using OdooTestHost host = new( call =>
		{
			if( call.Is( HpVersion.ModelName, "read" ) )
			{
				Dictionary<string, object?> row = OdooRows.Version( 500, "empty.txt", size: 0, dirId: OdooRows.M2O( 1, "root" ) );
				row[ "file_contents" ] = false;
				return new object[] { row };
			}
			return call.Is( HpVersion.ModelName, "search_read" )
				? JsonRpc.Error( "ServerError", "history unavailable" )
				: Array.Empty<object>();
		} );

		HpVersion inlineEmpty = new()
		{
			id = 500, name = "empty.txt", file_size = 0, WinPathway = "", windows_complete_name = @"root\empty.txt",
		};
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
		await Assert.ThrowsAsync<OdooException>( () => OpDownload.FilterVersionsToDownloadAsync( [ inlineEmpty ], CancellationToken.None, new() ) );
	}

	[Fact]
	public async Task VersionFileService_DownloadContents_And_WinPathwayPreserved()
	{
		await using OdooTestHost host = new( call => call.Is( HpVersion.ModelName, "read" )
			? new object[] { new Dictionary<string, object?> { [ "id" ] = 25, [ "file_contents" ] = "" } }
			: Array.Empty<object>() );

		byte[]? emptyBytes = await new HpVersion { id = 25, file_size = null }.DownloadContentsAsync();
		Assert.NotNull( emptyBytes );
		Assert.Empty( emptyBytes! );
		Assert.Null( await new HpVersion { id = 25, file_size = 12 }.DownloadContentsAsync() );

		string expectedPathway = Path.Combine( "Projects", "Parts" );
		HpVersion toTemp = new()
		{
			id = 25, name = "part.txt", WinPathway = expectedPathway,
			dir_id = new Many2One { id = 3, name = "root / Projects / Parts" },
			file_contents = "abc"u8.ToArray(),
		};
		EntryFileService files = new();
		string writtenTempDir = await files.DownloadVersionAsync( toTemp, toTemp: true );
		Assert.Equal( expectedPathway, toTemp.WinPathway );
		VersionMovePlan moveToWorking = files.PlanMove( toTemp, toTemp: true );
		Assert.Equal( Path.Combine( writtenTempDir, "part.txt" ), moveToWorking.To.FullName );
		Assert.True( moveToWorking.To.Exists );
	}

	[Fact]
	public void LocalFileWriter_And_PwaPaths_HandleSameFolderFileName_AndRejectTraversal()
	{
		using ScopedOdooEnvironment env = new();

		HackFile sameName = new() { Name = "README", DirectoryName = "README", FileContents = "hi"u8.ToArray() };
		Assert.Equal( Path.Combine( env.Vault, "README", "README" ), LocalFileWriter.LocalTargetPath( sameName ) );

		HackFile traversalName = new() { Name = "../evil.txt", DirectoryName = env.Vault, FileContents = "bad"u8.ToArray() };
		Assert.Null( LocalFileWriter.LocalTargetPath( traversalName ) );
		Assert.Null( LocalFileWriter.Write( traversalName ) );

		HackFile outsideDir = new()
		{
			Name = "evil.txt",
			DirectoryName = Path.Combine( Path.GetDirectoryName( env.Vault )!, "Outside" ),
			FileContents = "bad"u8.ToArray(),
		};
		Assert.Null( LocalFileWriter.Write( outsideDir ) );
		Assert.Null( PwaPaths.ToAbsolute( @"root\..\..\outside.txt" ) );
		Assert.Null( PwaPaths.ToAbsolute( "root / .. / outside.txt" ) );
	}

	[Fact]
	public async Task PdmWorkflowService_CheckoutLatestAsync_SkipsCheckout_WhenDownloadAborts()
	{
		await using OdooTestHost host = new( call =>
		{
			if( call.Is( HpVersion.ModelName, "get_recursive_dependency_entries" )
				|| call.Is( HpEntry.ModelName, "get_recursive_dependency_entries_by_entries" ) )
				return new[] { 10 };
			if( call.Is( HpEntry.ModelName, "related_browse" ) )
				return new object[] { OdooRows.Version( 100, "part.txt", checksum: new string( '1', 40 ), size: 5 ) };
			return call.Is( HpVersion.ModelName, "read" ) ? JsonRpc.Error( "IOError", "download failed" ) : Array.Empty<object>();
		} );
		OdooDefaults.Instance.Lookups = new OdooLookupCache { MyNode = new HpNode { id = 5, name = "pc" } };
		RecordingReporter reporter = new();

		await new PdmWorkflowService( reporter ).CheckoutLatestAsync( [ 10 ] );
		Assert.DoesNotContain( host.Calls, c => c.ModelMethod == "checkout_entry" );
		Assert.Contains( reporter.Notices, n => n.Message.Contains( "NOT downloaded" ) );
	}

	[Fact]
	public async Task PdmWorkflowService_ChangeCheckoutAsync_LogsErrorAndNotifies_WhenEntrySearchReadFails()
	{
		bool failFirstEntrySearch = true;
		bool failSecondUncheckoutSearch = false;
		await using OdooTestHost host = new( call =>
		{
			if( call.Is( HpEntry.ModelName, "get_recursive_dependency_entries_by_entries" ) )
				return new[] { 10 };
			if( call.Is( HpEntry.ModelName, "search_read" ) )
			{
				if( failFirstEntrySearch )
					return JsonRpc.Error( "AccessError", "entry lookup denied" );
				if( failSecondUncheckoutSearch && call.Args[ 5 ].GetRawText().Contains( "\"!=\"" ) )
					return JsonRpc.Error( "UserError", "holder lookup failed" );
			}
			return Array.Empty<object>();
		} );

		static void AssertErrorReported( RecordingReporter rep, string caption, string snippet )
		{
			Assert.Contains( rep.Logs, l => l.Status == StatusMessage.ERROR && l.Message.Contains( snippet ) );
			Assert.Contains( rep.Notices, n => n.Caption == caption && n.Message.Contains( snippet ) );
		}

		RecordingReporter checkoutRep = new();
		await new PdmWorkflowService( checkoutRep ).CheckoutAsync( [ 10 ] );
		Assert.Contains( host.Calls, c => c.Is( HpEntry.ModelName, "search_read" ) );
		Assert.DoesNotContain( host.Calls, c => c.Is( HpEntry.ModelName, "read" ) || c.ModelMethod == "checkout_entry" );
		AssertErrorReported( checkoutRep, "Checkout Files", "entry lookup denied" );

		RecordingReporter uncoPrimary = new();
		await new PdmWorkflowService( uncoPrimary ).UnCheckoutAsync( [ 10 ] );
		Assert.DoesNotContain( host.Calls, c => c.ModelMethod == "write" );
		AssertErrorReported( uncoPrimary, "UnCheckout Files", "entry lookup denied" );

		failFirstEntrySearch = false;
		failSecondUncheckoutSearch = true;
		RecordingReporter uncoOthers = new();
		await new PdmWorkflowService( uncoOthers ).UnCheckoutAsync( [ 10 ] );
		Assert.DoesNotContain( host.Calls, c => c.ModelMethod == "write" );
		AssertErrorReported( uncoOthers, "UnCheckout Files", "holder lookup failed" );
	}

	[Fact]
	public async Task PdmWorkflowService_CommitAsync_CatchesOdooException_AndNotifiesOnFailure()
	{
		await using OdooTestHost host = new( call => call.Is( HpPDMCommit.ModelName, "create" )
			? JsonRpc.Error( "AccessError", "cannot create commit" )
			: Array.Empty<object>() );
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
		var (missingFiles, missingBroken) = await DependencyScanner.GetFolderWithDependenciesAsync( Path.Combine( env.Vault, "DoesNotExist" ) );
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
		await using OdooTestHost host = new( call => call.ModelMethod is "checkout_entry" or "write" );
		string local = host.WriteVaultText( "part.txt", "hello" );

		HpEntry missingVersion = new() { id = 1, name = "no_ver.txt", deleted = false };
		Assert.False( await OpCheckout.CheckOutEntryAsync( missingVersion ) );
		Assert.Contains( "no committed version", missingVersion.LastError );

		HpEntry valid = new() { id = 2, name = "part.txt", deleted = false, latest_version_id = 20, windows_complete_name = @"root\part.txt" };
		OdooDefaults.Instance.Lookups = OdooLookupCache.Empty;
		Assert.False( await OpCheckout.CheckOutEntryAsync( valid ) );
		Assert.Contains( "hp.node", valid.LastError );

		OdooDefaults.Instance.Lookups = new OdooLookupCache { MyNode = new HpNode { id = 5, name = "pc" } };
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
		await using OdooTestHost host = new( call =>
		{
			if( call.Is( HpEntry.ModelName, "write" ) )
			{
				JsonElement ids = call.Args[ 5 ];
				if( ids.GetArrayLength() > 1 )
					return JsonRpc.Error( "UserError", "checked out to another user" );
				return ids[ 0 ].GetInt32() == 2 ? JsonRpc.Error( "UserError", "held by Alice" ) : true;
			}
			if( call.Is( HpEntry.ModelName, "related_browse" ) )
				return new object[] { new Dictionary<string, object?> { [ "id" ] = 301 } };
			return call.ModelMethod == "search" ? new[] { 901 } : true;
		} );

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
		await using OdooTestHost host = new( call =>
		{
			if( call.Is( HpPDMCommit.ModelName, "start_commit" ) )
				return Interlocked.Increment( ref starts ) == 1
					? new MockHttpResponse( 502, "Bad Gateway", "upstream timed out" )
					: OdooRows.CommitOutcome( 900, committed: true, errored: false );
			return call.Is( HpPDMCommit.ModelName, "read" )
				? OdooRows.CommitOutcome( 900, committed: false, errored: false )
				: true;
		} );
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
		await using OdooTestHost host = new( call =>
		{
			if( call.Is( HpPDMCommit.ModelName, "start_commit" ) )
				return new MockHttpResponse( 502, "Bad Gateway", "upstream timed out" );
			return call.Is( HpPDMCommit.ModelName, "read" )
				? OdooRows.CommitOutcome( 901, committed: false, errored: true, "duplicate entry" )
				: true;
		} );

		(bool committed, string? error) = await new HpPDMCommit { id = 901 }.ServerCommit();
		Assert.False( committed );
		Assert.Equal( "duplicate entry", error );
		Assert.Single( host.Calls, c => c.ModelMethod == "start_commit" );
	}

	[Fact]
	public async Task ContentTransfer_UploadAndDownload_RoundTripChunked()
	{
		await using OdooTestHost host = new( CreateUploadServer() );
		byte[] payload = RandomNumberGenerator.GetBytes( 2500 );
		using MemoryStream uploadStream = new( payload );
		Result<int> up = await ContentTransfer.UploadAsync( uploadStream );
		Assert.True( up.Ok, up.Error );
		Assert.Equal( 77, up.Value );

		HpVersion version = new() { id = 88, name = "big.bin", file_size = payload.Length, checksum = TestKit.Sha1Hex( payload ) };
		Result<byte[]> dl = await ContentTransfer.DownloadBytesAsync( version );
		Assert.True( dl.Ok, dl.Error );
		Assert.Equal( payload, dl.Value );
	}

	[Fact]
	public void HpVersionProperty_GetValueType_HandlesZeroAndFalse_AndExtToPropIsCaseInsensitive()
	{
		using ScopedOdooEnvironment env = new();
		HpProperty numProp = new() { id = 1, name = "Mass", prop_type = "number" };
		HpProperty boolProp = new() { id = 2, name = "Approved", prop_type = "yesno" };
		OdooDefaults.Instance.Lookups = new OdooLookupCache
		{
			IdToProp = new() { [ 1 ] = numProp, [ 2 ] = boolProp },
			ExtToProp = new( StringComparer.OrdinalIgnoreCase ) { [ "Mass" ] = numProp, [ "Approved" ] = boolProp },
		};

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
		await using OdooTestHost host = new( call =>
		{
			if( !call.Is( HpDirectory.ModelName, "get_entries" ) )
				return null;
			if( call.Args[ 5 ][ 0 ].GetInt32() == 999 )
				return JsonRpc.Error( "UserError", "dir error" );
			return new Dictionary<string, object?>
			{
				[ "empty.txt" ] = OdooRows.GetEntriesItem( 1, "txt", "root / empty.txt", 0, 11, false ),
				[ "remote.txt" ] = OdooRows.GetEntriesItem( 2, "txt", "root / remote.txt", 5, 12, new string( '1', 40 ) ),
			};
		} );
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
		await using OdooTestHost host = new( call =>
		{
			if( call.Is( HpVersionProperty.ModelName, "search_read" ) )
				return new object[]
				{
					new Dictionary<string, object?>
					{
						[ "id" ] = 1,
						[ nameof( HpVersionProperty.version_id ) ] = OdooRows.M2O( 101, "v1" ),
						[ nameof( HpVersionProperty.entry_id ) ] = OdooRows.M2O( 55, "Part.sldprt" ),
					},
				};
			return call.Is( HpEntry.ModelName, "search_read" )
				? new object[] { OdooRows.Entry( 55, "Part.sldprt", dirCompleteName: "root / Parts" ) }
				: Array.Empty<object>();
		} );
		OdooDefaults.Instance.Lookups = new OdooLookupCache
		{
			IdToProp = new() { [ 7 ] = new HpProperty { id = 7, name = "Mass", prop_type = "number" } },
		};

		List<SearchRow> rows = await new QuerySearch().SearchAsync( new EntrySearchQuery(
			"", "ilike", false, false, false, 50,
			[ new SearchPropertiesRow { ID = 7, Comparer = Operators.GreaterThan, Value = "2.5" } ] ) );

		Assert.Equal( 55, Assert.Single( rows ).Id );
		Assert.Contains( nameof( HpVersionProperty.version_id ),
			Assert.Single( host.Calls, c => c.Model == HpVersionProperty.ModelName ).Args[ 6 ].GetRawText() );
		Assert.Contains( nameof( HpEntry.latest_version_id ),
			Assert.Single( host.Calls, c => c.Model == HpEntry.ModelName ).Args[ 5 ].GetRawText() );
	}

	[Fact]
	public async Task EntrySearchService_LocalOnly_MatchesServerByLocalNames_WhateverTheComparer()
	{
		await using OdooTestHost host = new( call => call.Is( HpEntry.ModelName, "search_read" )
			? new object[] { OdooRows.Entry( 5, "bracket-a.sldprt", dirCompleteName: "root / Parts" ) }
			: Array.Empty<object>() );
		host.WriteVaultText( "Parts/Bracket-A.sldprt", "on the server" );
		host.WriteVaultText( "Parts/Local-B.txt", "only here" );

		List<SearchRow> rows = await new QuerySearch().SearchAsync(
			new EntrySearchQuery( "-", "=", false, false, LocalOnly: true, 50, [] ) );

		Assert.Equal( "Local-B.txt", Assert.Single( rows ).Name );
		string domain = Assert.Single( host.Calls, c => c.Is( HpEntry.ModelName, "search_read" ) ).Args[ 5 ].GetRawText();
		Assert.Contains( "=ilike", domain );
		Assert.Contains( "Bracket-A.sldprt", domain );
		Assert.DoesNotContain( "\"-\"", domain );
	}

	[Fact]
	public async Task EntrySearchService_LocalOnly_ServerFailure_IsReportedNotTreatedAsNoMatches()
	{
		await using OdooTestHost host = new( call => call.Is( HpEntry.ModelName, "search_read" )
			? JsonRpc.Error( "AccessError", "denied" )
			: Array.Empty<object>() );
		host.WriteVaultText( "anything.txt", "x" );

		await Assert.ThrowsAsync<InvalidOperationException>( () => new QuerySearch().SearchAsync(
			new EntrySearchQuery( "", "=", false, false, LocalOnly: true, 50, [] ) ) );
	}

	[Fact]
	public async Task EntryDetailsService_And_DirectoryTreeService_LoadExpectedData()
	{
		await using OdooTestHost host = new( call =>
		{
			if( call.Is( HpEntry.ModelName, "related_browse" ) && call.Args[ 6 ].GetString() == "version_ids" )
				return new object[]
				{
					new Dictionary<string, object?>
					{
						[ "id" ] = 200, [ "create_uid" ] = OdooRows.M2O( 10, "Alice" ),
						[ "file_size" ] = 100, [ "version_property_ids" ] = new[] { 300 },
					},
				};
			if( call.Is( HpVersionProperty.ModelName, "read" ) )
				return new object[]
				{
					new Dictionary<string, object?>
					{
						[ "id" ] = 300, [ "version_id" ] = 200, [ "prop_id" ] = 1,
						[ "prop_name" ] = "Mass", [ "number_value" ] = 0.0, [ "yesno_value" ] = false,
					},
				};
			return call.Is( HpDirectory.ModelName, "get_children_directories_by_id" )
				? OdooRows.DirNode( 1, "root", new() { [ "RemoteOnly" ] = OdooRows.DirNode( 2, "RemoteOnly" ) } )
				: Array.Empty<object>();
		} );
		Directory.CreateDirectory( Path.Combine( host.Vault, "LocalOnly" ) );
		OdooDefaults.Instance.Lookups = new OdooLookupCache
		{
			HpDirectoryRoot = new HpDirectory { id = 1, name = "root", IsRecord = true },
			IdToProp = new() { [ 1 ] = new HpProperty { id = 1, name = "Mass", prop_type = "number" } },
			IdToUser = new() { [ 10 ] = new HpUser { id = 10, name = "Alice" } },
		};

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
		await Task.Delay( 1300 );
		Assert.False( Directory.Exists( root1.Path ) );

		watcher.Watch( root2.Path );
		await File.WriteAllTextAsync( root2.Combine( "fresh.txt" ), "ok" );
		await Task.Delay( 900 );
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
		Assert.False( await svc.HasConflictingLocalCopyAsync(
			new HpVersion { name = "bolt.txt", WinPathway = absDir, checksum = TestKit.Sha1Hex( payload ) } ) );
		Assert.True( await svc.HasConflictingLocalCopyAsync(
			new HpVersion { name = "bolt.txt", WinPathway = absDir, checksum = new string( '0', 40 ) } ) );
	}

	[Fact]
	public async Task ContentTransfer_UploadAsync_UsesValidPrecomputedSha1_AndRejectsInvalidByRehashing()
	{
		List<string?> sentHashes = [];
		await using OdooTestHost host = new( CreateUploadServer( onBegin: ( _, hash ) => sentHashes.Add( hash ) ) );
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
	public async Task VersionFileService_DownloadAllAsync_DownloadsInlineAndRemoteVersionsParallelSafe()
	{
		byte[] inlineData = "inline-data"u8.ToArray();
		byte[] remoteData = "remote-data"u8.ToArray();
		await using OdooTestHost host = new( call => call.Is( HpVersion.ModelName, "read" )
			? new object[] { OdooRows.Version( 502, "remote.txt", remoteData, wcn: @"root\Sub\remote.txt", includeContents: true ) }
			: Array.Empty<object>() );

		HpVersion inlineVer = new()
		{
			id = 501, name = "inline.txt", WinPathway = "Sub", file_contents = inlineData,
			checksum = TestKit.Sha1Hex( inlineData ), file_size = inlineData.Length,
		};
		HpVersion remoteVer = new()
		{
			id = 502, name = "remote.txt", WinPathway = "Sub",
			checksum = TestKit.Sha1Hex( remoteData ), file_size = remoteData.Length,
		};

		Assert.Empty( await VersionFileService.DownloadAllAsync( [ inlineVer, remoteVer ] ) );
		Assert.Equal( "inline-data", await File.ReadAllTextAsync( Path.Combine( host.Vault, "Sub", "inline.txt" ) ) );
		Assert.Equal( "remote-data", await File.ReadAllTextAsync( Path.Combine( host.Vault, "Sub", "remote.txt" ) ) );
	}

	[Fact]
	public async Task EntryDetailsAndSearch_PropagateCancellationToken_AndPreviewFastPath()
	{
		await using OdooTestHost host = new( _ => Array.Empty<object>() );
		QueryEntryDetails details = new();
		Assert.Null( await details.GetPreviewImageAsync( null ) );
		Assert.Null( await details.GetLocalPreviewImageAsync( null ) );

		using CancellationTokenSource cts = new();
		cts.Cancel();

		await Assert.ThrowsAnyAsync<OperationCanceledException>( () =>
			details.GetHistoryAsync( new EntryRow { Id = 1, Name = "a", Status = FileStatus.Ok }, cts.Token ) );
		await Assert.ThrowsAnyAsync<OperationCanceledException>( () =>
			new QuerySearch().SearchAsync( new EntrySearchQuery( "a", "=", false, false, false, 10, [] ), cts.Token ) );
	}
}
