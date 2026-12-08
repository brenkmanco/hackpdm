using HackPDM.Core.Automation;

namespace HackPDM.Tests.Operations;

[Collection( SharedStateCollection.Name )]
public sealed class M4_1CoreHardeningTests
{
	private static AutomationRegistry CreateSearchRegistry( QuerySearch search )
		=> AutomationTestKit.CreateCoreRegistry( new CoreAutomationServices
		{
			Workflow = static () => new PdmWorkflowService( new RecordingReporter() ), Search = search,
		} );

	private static EntrySearchQuery PropQuery( params SearchPropertiesRow[] props )
		=> new( "", "ilike", false, false, false, 50, props );

	[Fact]
	public void OdooConnectionSettings_OdooDbSetter_UpdatesBackingFieldWhenSettingsIsNull()
		=> Assert.Equal( "odoopdm", new OdooConnectionSettings( null ) { OdooDb = "odoopdm" }.OdooDb );

	[Fact]
	public async Task OdooDefaults_InitializeAsync_RespectsCancellationToken()
	{
		await using OdooTestHost host = OdooMock.Create().Host();
		OdooDefaults.Instance.OdooId = 0;
		await Assert.ThrowsAnyAsync<OperationCanceledException>(
			() => OdooDefaults.Instance.InitializeAsync( TestKit.Canceled ) );
		Assert.Empty( host.Calls );
	}

	[Fact]
	public async Task CommitAsync_SetsNewlyCommittedAndUpdatedFilesReadOnlyLocally()
	{
		await using OdooTestHost host = OdooMock.Commit( 910 ).Host();
		string filePath = host.WriteVaultText( "committed.txt", "committed payload" );
		Assert.False( new FileInfo( filePath ).IsReadOnly );

		await host.Workflow().CommitAsync( [ HackFile.GetFromPath( filePath )! ] );
		Assert.True( new FileInfo( filePath ).IsReadOnly );
	}

	[Fact]
	public async Task CheckoutAndUnCheckout_DefaultToSelectedOnly_AndExpandOnlyWhenRequested()
	{
		List<int[]> checkoutVersionCalls = [];
		List<int[]> uncheckoutEntryIds = [];
		(int Id, string Name, int VerId)[] catalog =
			[ ( 10, "asm.sldasm", 110 ), ( 20, "part.sldprt", 120 ), ( 30, "bolt.sldprt", 130 ) ];

		await using OdooTestHost host = OdooMock.Create()
			.On( HpVersion.ModelName, "get_recursive_dependency_entries_by_entries", new[] { 10, 20, 30 } )
			.On( HpEntry.ModelName, "search_read", call =>
			{
				string domainJson = call.DomainJson;
				object? coUser = domainJson.Contains( "checkout_user" ) ? OdooRows.M2O( 10, "test" ) : null;
				return catalog
					.Where( c => domainJson.Contains( c.Id.ToString() ) )
					.Select( c => OdooRows.Entry( c.Id, c.Name, c.VerId, $@"root\{c.Name}", coUser ) ).ToList();
			} )
			.On( HpVersion.ModelName, "checkout_entry", call =>
			{
				lock( checkoutVersionCalls )
					checkoutVersionCalls.Add( [ call.IntArg( 5 ) ] );
				return true;
			} )
			.On( HpEntry.ModelName, "write", call =>
			{
				lock( uncheckoutEntryIds )
					uncheckoutEntryIds.Add( call.IntArrayArg( 5 ) );
				return true;
			} )
			.Host().WithNode();

		PdmWorkflowService service = host.Workflow();
		await service.CheckoutAsync( [ 10 ] );
		Assert.Equal( [ 110 ], checkoutVersionCalls.SelectMany( x => x ).Order().ToArray() );

		checkoutVersionCalls.Clear();
		await service.CheckoutAsync( [ 10 ], includeDependencies: true );
		Assert.Equal( [ 110, 120, 130 ], checkoutVersionCalls.SelectMany( x => x ).Order().ToArray() );

		await service.UnCheckoutAsync( [ 10 ] );
		Assert.Equal( [ 10 ], uncheckoutEntryIds.SelectMany( x => x ).Order().ToArray() );

		CheckoutPlan plan = await service.PlanCheckoutAsync( [ 10 ], checkout: true, includeDependencies: true );
		Assert.Equal( [ 10 ], plan.SelectedEntryIds );
		Assert.Equal( [ 20, 30 ], plan.DependencyEntryIds.Order().ToArray() );
	}

	[Fact]
	public async Task UnCheckoutAsync_KeepsLocallyModifiedFilesWritableWithWarning_AndRevertsWhenRequested()
	{
		byte[] serverBytes = "server-v1"u8.ToArray();
		byte[] localEditedBytes = "local-uncommitted-edit"u8.ToArray();
		await using OdooTestHost host = OdooMock.Create()
			.On( HpEntry.ModelName, "search_read", call => call.DomainJson.Contains( "!=" )
				? Array.Empty<object>()
				: new object[] { OdooRows.Entry( 10, "edited.txt", 110, @"root\edited.txt", OdooRows.M2O( 10, "test" ) ) } )
			.OnRows( HpVersion.ModelName, "read", OdooRows.Version( 110, "edited.txt", serverBytes, includeContents: true ) )
			.On( HpEntry.ModelName, "write", true ).Host();

		string localPath = host.WriteVaultBytes( "edited.txt", localEditedBytes );
		RecordingReporter reporter = new();
		PdmWorkflowService service = host.Workflow( reporter );

		CheckoutPlan plan = await service.PlanCheckoutAsync( [ 10 ], checkout: false );
		Assert.Equal( [ localPath ], plan.ModifiedLocalPaths );

		await service.UnCheckoutAsync( [ 10 ] );
		Assert.False( new FileInfo( localPath ).IsReadOnly );
		Assert.Equal( localEditedBytes, await File.ReadAllBytesAsync( localPath ) );
		Assert.Contains( reporter.Logs, l => l.Status == StatusMessage.WARNING && l.Message.Contains( "writable" ) );

		await service.UnCheckoutAsync( [ 10 ], includeDependencies: false, revertLocalChanges: true );
		Assert.True( new FileInfo( localPath ).IsReadOnly );
		Assert.Equal( serverBytes, await File.ReadAllBytesAsync( localPath ) );
	}

	[Fact]
	public async Task InlineDownload_RejectsChecksumMismatch_InDownloadOperationsAndVersionFileService()
	{
		byte[] goodBytes = "expected-content"u8.ToArray();
		byte[] corruptBytes = "corrupted-content"u8.ToArray();
		string expectedSha = TestKit.Sha1Hex( goodBytes );
		await using OdooTestHost host = OdooMock.Create()
			.OnRows( HpVersion.ModelName, "read", OdooRows.Version( 701, "check.txt", checksum: expectedSha,
				size: goodBytes.Length, fileContents: Convert.ToBase64String( corruptBytes ) ) )
			.Host();

		HpVersion ver = TestKit.HpVer( 701, "check.txt", checksum: expectedSha, size: goodBytes.Length, wcn: @"root\check.txt" );
		Assert.Null( await ver.DownloadContentsAsync() );

		OpDownload.DownloadSummary summary = new();
		await OpDownload.DownloadAdaptiveAsync( [ ver ], CancellationToken.None, summary );
		Assert.Equal( 0, summary.Downloaded );
		Assert.Contains( "checksum", Assert.Single( summary.Failed ), StringComparison.OrdinalIgnoreCase );
		Assert.False( File.Exists( Path.Combine( host.Vault, "check.txt" ) ) );
	}

	[Fact]
	public async Task HistoricalDownload_KeepsFileWritableOnlyWhenParentEntryCheckedOutToCurrentUser()
	{
		byte[] v1Owned = "v1-owned"u8.ToArray();
		byte[] v1Unowned = "v1-unowned"u8.ToArray();
		static object ReadEntryCheckout( RpcCall call )
		{
			List<object> rows = [];
			if( call.DomainJson.Contains( "11" ) )
				rows.Add( new { id = 11, checkout_user = OdooRows.M2O( 10, "me" ) } );
			if( call.DomainJson.Contains( "12" ) )
				rows.Add( new { id = 12, checkout_user = false } );
			return rows;
		}

		await using OdooTestHost host = OdooMock.Create()
			.On( HpVersion.ModelName, "read", call => call.IntArrayArg( 5 ).Select( vid =>
			{
				bool owned = vid == 101;
				return OdooRows.Version( vid, owned ? "owned.txt" : "unowned.txt", owned ? v1Owned : v1Unowned,
					includeContents: true, entryId: owned ? 11 : 12, checkoutUser: false );
			} ).ToList() )
			.On( HpEntry.ModelName, "search_read", ReadEntryCheckout )
			.On( HpEntry.ModelName, "read", ReadEntryCheckout ).Host();

		Assert.Empty( await host.Workflow().DownloadVersionsAsync( [ 101, 102 ] ) );

		string ownedPath = Path.Combine( host.Vault, "owned.txt" );
		string unownedPath = Path.Combine( host.Vault, "unowned.txt" );
		Assert.False( new FileInfo( ownedPath ).IsReadOnly );
		Assert.True( new FileInfo( unownedPath ).IsReadOnly );

		EntryFileService entryFiles = new();
		async Task VerifyTempMoveReadOnlyAsync( int versionId, string path, bool expectReadOnly )
		{
			HpVersion? hist = await entryFiles.GetVersionAsync( versionId );
			Assert.NotNull( hist );
			await entryFiles.DownloadVersionAsync( hist!, toTemp: true );
			FileOps.TryDelete( path );
			await entryFiles.ExecuteMoveAsync( hist!, entryFiles.PlanMove( hist!, toTemp: false ) );
			Assert.Equal( expectReadOnly, new FileInfo( path ).IsReadOnly );
		}
		await VerifyTempMoveReadOnlyAsync( 101, ownedPath, expectReadOnly: false );
		await VerifyTempMoveReadOnlyAsync( 102, unownedPath, expectReadOnly: true );
	}

	[Fact]
	public async Task EntrySearchService_SurfacesErrors_ValidatesPropertyTypes_UsesVersionId_AndFiltersDeletedFalse()
	{
		await using OdooTestHost host = OdooMock.Create()
			.On( HpVersionProperty.ModelName, "search_read", call =>
				call.DomainJson.Contains( "[7]" ) || call.DomainJson.Contains( ",7]" )
					? [ OdooRows.PropHit( 1, 101, 55, "A.txt" ), OdooRows.PropHit( 2, 202, 66, "B.txt", "v2" ) ]
					: (object[])[ OdooRows.PropHit( 3, 102, 55, "A.txt", "v2" ), OdooRows.PropHit( 4, 202, 66, "B.txt", "v2" ) ] )
			.On( HpEntry.ModelName, "search_read", call =>
			{
				string domain = call.DomainJson;
				if( domain.Contains( "202" ) && !domain.Contains( "101" ) )
					return new object[] { OdooRows.Entry( 66, "B.txt", dirCompleteName: "root / Parts" ) };
				if( domain.Contains( "\"deleted\", \"=\", false" ) || domain.Contains( "\"deleted\",\"=\",false" ) )
					return new object[] { OdooRows.Entry( 1, "active.txt", dirCompleteName: "root" ) };
				return new object[]
				{
					OdooRows.Entry( 1, "active.txt", dirCompleteName: "root" ),
					OdooRows.Entry( 2, "deleted.txt", dirCompleteName: "root" ),
				};
			} )
			.Host().WithProperties( ( 7, "Mass", "number" ), ( 8, "Approved", "yesno" ), ( 9, "CreatedOn", "date" ) );

		QuerySearch search = new();
		foreach( var (id, badVal, expectedErr) in new (int, string, string?)[]
		{
			( 7, "not-a-number", "number" ), ( 8, "maybe", null ), ( 9, "not-a-date", null ),
		} )
		{
			Result<List<SearchRow>> bad = await search.SearchWithStatusAsync(
				PropQuery( new SearchPropertiesRow { ID = id, Comparer = Operators.Equal, Value = badVal } ) );
			Assert.False( bad.Ok );
			if( expectedErr is not null )
				Assert.Contains( expectedErr, bad.Error );
		}
		Assert.Empty( host.Calls );

		Result<List<SearchRow>> multiProp = await search.SearchWithStatusAsync( PropQuery(
			new SearchPropertiesRow { ID = 7, Comparer = Operators.GreaterThan, Value = "1.0" },
			new SearchPropertiesRow { ID = 8, Comparer = Operators.Equal, Value = "Yes" } ) );
		Assert.True( multiProp.Ok, multiProp.Error );
		Assert.Equal( 66, Assert.Single( multiProp.Value! ).Id );

		host.ClearCalls();
		JsonNode activeOnly = await CreateSearchRegistry( search )
			.InvokeOkAsync( "search.entries", """{"file_name":"","deleted":false}""" );
		Assert.Single( activeOnly.AsArray() );
		string sentDomain = Assert.Single( host.Calls, c => c.Model == HpEntry.ModelName ).DomainJson;
		Assert.Contains( "deleted", sentDomain );
		Assert.Contains( "dir_id.deleted", sentDomain );
	}

	[Fact]
	public async Task EntrySearchService_ServerFailure_IsNotSwallowed_AndLocalScanIsCaseInsensitive()
	{
		await using OdooTestHost host = OdooMock.Create()
			.OnError( HpEntry.ModelName, "search_read", "AccessError", "search denied" ).Host();
		QuerySearch search = new();
		EntrySearchQuery query = new( "x", "ilike", false, false, false, 50, [] );

		Result<List<SearchRow>> failed = await search.SearchWithStatusAsync( query );
		Assert.False( failed.Ok );
		Assert.Contains( "search denied", failed.Error );
		await Assert.ThrowsAsync<InvalidOperationException>( () => search.SearchAsync( query ) );

		host.WriteVaultText( "UPPER_Case_Part.txt", "local" );
		await using MockOdooServer emptyRemote = OdooMock.Create().Server();
		OdooDefaults.Instance.OdooAddress = emptyRemote.BaseUrl;
		OdooDefaults.Instance.OdooUrl = emptyRemote.BaseUrl;
		List<SearchRow> localHits = await search.SearchAsync(
			new EntrySearchQuery( "case_part", "ilike", false, false, LocalOnly: true, 50, [] ) );
		Assert.Equal( "UPPER_Case_Part.txt", Assert.Single( localHits ).Name );
	}

	[Fact]
	public async Task EntryFileService_AndEntryListService_PropagateCancellationToken()
	{
		using ScopedOdooEnvironment env = new();
		EntryFileService fileSvc = new();
		await Assert.ThrowsAnyAsync<OperationCanceledException>( () => fileSvc.OpenLatestRemoteAsync( 1, TestKit.Canceled ) );
		EntryRow[] remoteRows = [ new EntryRow { Id = 1, Name = "a.txt", Status = FileStatus.Ro } ];
		await Assert.ThrowsAnyAsync<OperationCanceledException>( () =>
			fileSvc.OpenEntriesAsync( remoteRows, EntryOpenMode.LatestRemote, TestKit.Canceled ) );
		await Assert.ThrowsAnyAsync<OperationCanceledException>( () =>
			new QueryEntryList().RefreshRowAsync( null, Path.Combine( env.Vault, "a.txt" ), false, TestKit.Canceled ) );
	}

	[Fact]
	public async Task SearchEntries_DeletedTrue_QueriesServerDirectly_EvenWhenLocalVaultEmpty()
	{
		await using OdooTestHost host = OdooMock.Create()
			.OnRows( HpEntry.ModelName, "search_read",
				OdooRows.Entry( 901, "retired_part.txt", dirCompleteName: "root / Projects / Archive" ) )
			.Host();
		Assert.Empty( Directory.GetFiles( host.Vault ) );

		JsonNode res = await CreateSearchRegistry( new QuerySearch() )
			.InvokeOkAsync( "search.entries", """{"file_name":"retired_part","deleted":true}""" );
		var hit = Assert.Single( res.AsArray() )!.AsObject();
		Assert.Equal( 901L, hit[ "id" ]!.GetValue<long>() );
		Assert.Equal( "retired_part.txt", hit[ "name" ]!.GetValue<string>() );
		Assert.Equal( "root / Projects / Archive", hit[ "directory" ]!.GetValue<string>() );
		Assert.Equal( [ "Projects", "Archive" ], hit[ "treeSegments" ]!.AsArray().Select( n => n!.GetValue<string>() ).ToArray() );
		Assert.Contains( "\"deleted\",\"=\",true", Assert.Single( host.Calls, c => c.Model == HpEntry.ModelName ).DomainJson );
	}
}
