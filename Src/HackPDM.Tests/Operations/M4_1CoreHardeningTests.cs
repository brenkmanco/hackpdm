using HackPDM.Core.Automation;
using HackPDM.Tests.Characterization;

namespace HackPDM.Tests.Operations;

[Collection( SharedStateCollection.Name )]
public sealed class M4_1CoreHardeningTests
{
	private static AutomationRegistry CreateSearchRegistry( QuerySearch search )
	{
		AutomationRegistry registry = new() { IsLoggedIn = static () => true };
		CoreAutomationCommands.Register( registry, new CoreAutomationServices
		{
			Workflow = static () => new PdmWorkflowService( new RecordingReporter() ),
			Search = search,
		} );
		return registry;
	}

	private static EntrySearchQuery PropQuery( params SearchPropertiesRow[] props )
		=> new( "", "ilike", false, false, false, 50, props );

	[Fact]
	public void OdooConnectionSettings_OdooDbSetter_UpdatesBackingFieldWhenSettingsIsNull()
	{
		OdooConnectionSettings settings = new( null ) { OdooDb = "odoopdm" };
		Assert.Equal( "odoopdm", settings.OdooDb );
	}

	[Fact]
	public async Task OdooDefaults_InitializeAsync_RespectsCancellationToken()
	{
		await using OdooTestHost host = new( _ => Array.Empty<object>() );
		OdooDefaults.Instance.OdooId = 0;

		using CancellationTokenSource cts = new();
		await cts.CancelAsync();

		await Assert.ThrowsAnyAsync<OperationCanceledException>( () => OdooDefaults.Instance.InitializeAsync( cts.Token ) );
		Assert.Empty( host.Calls );
	}

	[Fact]
	public async Task CommitAsync_SetsNewlyCommittedAndUpdatedFilesReadOnlyLocally()
	{
		await using OdooTestHost host = new( MockOdooServer.CreateCommitServer( 910 ) );
		string filePath = host.WriteVaultText( "committed.txt", "committed payload" );
		Assert.False( new FileInfo( filePath ).IsReadOnly );

		await new PdmWorkflowService( new RecordingReporter(), resumeStore: host.ResumeStore )
			.CommitAsync( [ HackFile.GetFromPath( filePath )! ] );
		Assert.True( new FileInfo( filePath ).IsReadOnly );
	}

	[Fact]
	public async Task CheckoutAndUnCheckout_DefaultToSelectedOnly_AndExpandOnlyWhenRequested()
	{
		List<int[]> checkoutVersionCalls = [];
		List<int[]> uncheckoutEntryIds = [];
		(int Id, string Name, int VerId)[] catalog =
			[ ( 10, "asm.sldasm", 110 ), ( 20, "part.sldprt", 120 ), ( 30, "bolt.sldprt", 130 ) ];

		await using OdooTestHost host = new( call =>
		{
			if( call.Is( HpVersion.ModelName, "get_recursive_dependency_entries_by_entries" ) )
				return new[] { 10, 20, 30 };
			if( call.Is( HpEntry.ModelName, "search_read" ) )
			{
				string domainJson = call.Args[ 5 ].GetRawText();
				object? coUser = domainJson.Contains( "checkout_user" ) ? OdooRows.M2O( 10, "test" ) : null;
				return catalog
					.Where( c => domainJson.Contains( c.Id.ToString() ) )
					.Select( c => OdooRows.Entry( c.Id, c.Name, c.VerId, $@"root\{c.Name}", coUser ) )
					.ToList();
			}
			if( call.Is( HpVersion.ModelName, "checkout_entry" ) )
			{
				lock( checkoutVersionCalls ) checkoutVersionCalls.Add( [ call.Args[ 5 ].GetInt32() ] );
				return true;
			}
			if( call.Is( HpEntry.ModelName, "write" ) )
			{
				lock( uncheckoutEntryIds ) uncheckoutEntryIds.Add( call.IntArrayArg( 5 ) );
				return true;
			}
			return Array.Empty<object>();
		} );

		OdooDefaults.Instance.Lookups = new OdooLookupCache { MyNode = new HpNode { id = 5, name = "pc" } };
		PdmWorkflowService service = new( new RecordingReporter(), resumeStore: host.ResumeStore );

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

		await using OdooTestHost host = new( call =>
		{
			if( call.Is( HpEntry.ModelName, "search_read" ) )
				return call.Args[ 5 ].GetRawText().Contains( "!=" )
					? Array.Empty<object>()
					: new object[] { OdooRows.Entry( 10, "edited.txt", 110, @"root\edited.txt", OdooRows.M2O( 10, "test" ) ) };
			if( call.Is( HpVersion.ModelName, "read" ) )
				return new object[] { OdooRows.Version( 110, "edited.txt", serverBytes, includeContents: true ) };
			return call.Is( HpEntry.ModelName, "write" ) ? true : Array.Empty<object>();
		} );

		string localPath = host.WriteVaultBytes( "edited.txt", localEditedBytes );
		RecordingReporter reporter = new();
		PdmWorkflowService service = new( reporter, resumeStore: host.ResumeStore );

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

		await using OdooTestHost host = new( call =>
		{
			if( !call.Is( HpVersion.ModelName, "read" ) )
				return Array.Empty<object>();
			Dictionary<string, object?> row = OdooRows.Version( 701, "check.txt", checksum: expectedSha, size: goodBytes.Length );
			row[ "file_contents" ] = Convert.ToBase64String( corruptBytes );
			return new object[] { row };
		} );

		HpVersion ver = new()
		{
			id = 701, name = "check.txt", checksum = expectedSha,
			file_size = goodBytes.Length, windows_complete_name = @"root\check.txt",
		};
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

		await using OdooTestHost host = new( call =>
		{
			if( call.Is( HpVersion.ModelName, "read" ) )
			{
				return call.IntArrayArg( 5 ).Select( vid =>
				{
					bool owned = vid == 101;
					return OdooRows.Version( vid, owned ? "owned.txt" : "unowned.txt", owned ? v1Owned : v1Unowned,
						includeContents: true, entryId: owned ? 11 : 12, checkoutUser: false );
				} ).ToList();
			}
			if( call.Model == HpEntry.ModelName && call.ModelMethod is "search_read" or "read" )
			{
				string argsJson = call.Args[ 5 ].GetRawText();
				List<Dictionary<string, object?>> entryRows = [];
				if( argsJson.Contains( "11" ) )
					entryRows.Add( new() { [ "id" ] = 11, [ "checkout_user" ] = OdooRows.M2O( 10, "me" ) } );
				if( argsJson.Contains( "12" ) )
					entryRows.Add( new() { [ "id" ] = 12, [ "checkout_user" ] = false } );
				return entryRows;
			}
			return Array.Empty<object>();
		} );

		PdmWorkflowService wf = new( new RecordingReporter(), resumeStore: host.ResumeStore );
		Assert.Empty( await wf.DownloadVersionsAsync( [ 101, 102 ] ) );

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
		static Dictionary<string, object?> PropHit( int id, int verId, string verLabel, int entryId, string entryName ) => new()
		{
			[ "id" ] = id,
			[ nameof( HpVersionProperty.version_id ) ] = OdooRows.M2O( verId, verLabel ),
			[ nameof( HpVersionProperty.entry_id ) ] = OdooRows.M2O( entryId, entryName ),
		};

		await using OdooTestHost host = new( call =>
		{
			if( call.Is( HpVersionProperty.ModelName, "search_read" ) )
			{
				string domain = call.Args[ 5 ].GetRawText();
				return domain.Contains( "[7]" ) || domain.Contains( ",7]" )
					? new object[] { PropHit( 1, 101, "v1", 55, "A.txt" ), PropHit( 2, 202, "v2", 66, "B.txt" ) }
					: new object[] { PropHit( 3, 102, "v2", 55, "A.txt" ), PropHit( 4, 202, "v2", 66, "B.txt" ) };
			}
			if( call.Is( HpEntry.ModelName, "search_read" ) )
			{
				string domain = call.Args[ 5 ].GetRawText();
				if( domain.Contains( "202" ) && !domain.Contains( "101" ) )
					return new object[] { OdooRows.Entry( 66, "B.txt", dirCompleteName: "root / Parts" ) };
				if( domain.Contains( "\"deleted\", \"=\", false" ) || domain.Contains( "\"deleted\",\"=\",false" ) )
					return new object[] { OdooRows.Entry( 1, "active.txt", dirCompleteName: "root" ) };
				return new object[]
				{
					OdooRows.Entry( 1, "active.txt", dirCompleteName: "root" ),
					OdooRows.Entry( 2, "deleted.txt", dirCompleteName: "root" ),
				};
			}
			return Array.Empty<object>();
		} );

		OdooDefaults.Instance.Lookups = new OdooLookupCache
		{
			IdToProp = new()
			{
				[ 7 ] = new HpProperty { id = 7, name = "Mass", prop_type = "number" },
				[ 8 ] = new HpProperty { id = 8, name = "Approved", prop_type = "yesno" },
				[ 9 ] = new HpProperty { id = 9, name = "CreatedOn", prop_type = "date" },
			},
		};

		QuerySearch search = new();
		Result<List<SearchRow>> badNum = await search.SearchWithStatusAsync(
			PropQuery( new SearchPropertiesRow { ID = 7, Comparer = Operators.Equal, Value = "not-a-number" } ) );
		Assert.False( badNum.Ok );
		Assert.Contains( "number", badNum.Error );
		Assert.False( ( await search.SearchWithStatusAsync(
			PropQuery( new SearchPropertiesRow { ID = 8, Comparer = Operators.Equal, Value = "maybe" } ) ) ).Ok );
		Assert.False( ( await search.SearchWithStatusAsync(
			PropQuery( new SearchPropertiesRow { ID = 9, Comparer = Operators.Equal, Value = "not-a-date" } ) ) ).Ok );
		Assert.Empty( host.Calls );

		Result<List<SearchRow>> multiProp = await search.SearchWithStatusAsync( PropQuery(
			new SearchPropertiesRow { ID = 7, Comparer = Operators.GreaterThan, Value = "1.0" },
			new SearchPropertiesRow { ID = 8, Comparer = Operators.Equal, Value = "Yes" } ) );
		Assert.True( multiProp.Ok, multiProp.Error );
		Assert.Equal( 66, Assert.Single( multiProp.Value! ).Id );

		host.ClearCalls();
		AutomationResult activeOnly = await CreateSearchRegistry( search )
			.InvokeAsync( "search.entries", """{"file_name":"","deleted":false}""" );
		Assert.True( activeOnly.Ok, activeOnly.ErrorMessage );
		Assert.Single( activeOnly.Value!.AsArray() );
		string sentDomain = Assert.Single( host.Calls, c => c.Model == HpEntry.ModelName ).Args[ 5 ].GetRawText();
		Assert.Contains( "deleted", sentDomain );
		Assert.Contains( "dir_id.deleted", sentDomain );
	}

	[Fact]
	public async Task EntrySearchService_ServerFailure_IsNotSwallowed_AndLocalScanIsCaseInsensitive()
	{
		await using OdooTestHost host = new( call => call.Is( HpEntry.ModelName, "search_read" )
			? JsonRpc.Error( "AccessError", "search denied" )
			: Array.Empty<object>() );
		QuerySearch search = new();
		EntrySearchQuery query = new( "x", "ilike", false, false, false, 50, [] );

		Result<List<SearchRow>> failed = await search.SearchWithStatusAsync( query );
		Assert.False( failed.Ok );
		Assert.Contains( "search denied", failed.Error );
		await Assert.ThrowsAsync<InvalidOperationException>( () => search.SearchAsync( query ) );

		host.WriteVaultText( "UPPER_Case_Part.txt", "local" );
		await using MockOdooServer emptyRemote = new( _ => Array.Empty<object>() );
		OdooDefaults.Instance.OdooAddress = emptyRemote.BaseUrl;
		OdooDefaults.Instance.OdooUrl = emptyRemote.BaseUrl;
		List<SearchRow> localHits = await search.SearchAsync( new EntrySearchQuery( "case_part", "ilike", false, false, LocalOnly: true, 50, [] ) );
		Assert.Equal( "UPPER_Case_Part.txt", Assert.Single( localHits ).Name );
	}

	[Fact]
	public async Task EntryFileService_AndEntryListService_PropagateCancellationToken()
	{
		using ScopedOdooEnvironment env = new();
		using CancellationTokenSource cts = new();
		await cts.CancelAsync();

		EntryFileService fileSvc = new();
		await Assert.ThrowsAnyAsync<OperationCanceledException>( () => fileSvc.OpenLatestRemoteAsync( 1, cts.Token ) );
		EntryRow[] remoteRows = [ new EntryRow { Id = 1, Name = "a.txt", Status = FileStatus.Ro } ];
		await Assert.ThrowsAnyAsync<OperationCanceledException>( () =>
			fileSvc.OpenEntriesAsync( remoteRows, EntryOpenMode.LatestRemote, cts.Token ) );
		await Assert.ThrowsAnyAsync<OperationCanceledException>( () =>
			new QueryEntryList().RefreshRowAsync( null, Path.Combine( env.Vault, "a.txt" ), false, cts.Token ) );
	}

	[Fact]
	public async Task SearchEntries_DeletedTrue_QueriesServerDirectly_EvenWhenLocalVaultEmpty()
	{
		await using OdooTestHost host = new( call => call.Is( HpEntry.ModelName, "search_read" )
			? new object[] { OdooRows.Entry( 901, "retired_part.txt", dirCompleteName: "root / Projects / Archive" ) }
			: Array.Empty<object>() );
		Assert.Empty( Directory.GetFiles( host.Vault ) );

		AutomationResult res = await CreateSearchRegistry( new QuerySearch() )
			.InvokeAsync( "search.entries", """{"file_name":"retired_part","deleted":true}""" );
		Assert.True( res.Ok, res.ErrorMessage );

		var hit = Assert.Single( res.Value!.AsArray() )!.AsObject();
		Assert.Equal( 901L, hit[ "id" ]!.GetValue<long>() );
		Assert.Equal( "retired_part.txt", hit[ "name" ]!.GetValue<string>() );
		Assert.Equal( "root / Projects / Archive", hit[ "directory" ]!.GetValue<string>() );
		Assert.Equal( [ "Projects", "Archive" ], hit[ "treeSegments" ]!.AsArray().Select( n => n!.GetValue<string>() ).ToArray() );
		Assert.Contains( "\"deleted\",\"=\",true", Assert.Single( host.Calls, c => c.Model == HpEntry.ModelName ).Args[ 5 ].GetRawText() );
	}
}
