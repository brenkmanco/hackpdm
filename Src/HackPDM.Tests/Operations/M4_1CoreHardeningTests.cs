using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Automation;
using HackPDM.Tests.Characterization;
using HackPDM.Tests.Integration;

using static HackPDM.Tests.Operations.JsonRpc;

using Xunit;

namespace HackPDM.Tests.Operations;

[Collection( SharedStateCollection.Name )]
public sealed class M4_1CoreHardeningTests
{
	private static string Sha1Hex( byte[] bytes ) => Convert.ToHexStringLower( SHA1.HashData( bytes ) );

	[Fact]
	public void OdooConnectionSettings_OdooDbSetter_UpdatesBackingFieldWhenSettingsIsNull()
	{
		OdooConnectionSettings settings = new( null ) { OdooDb = "odoopdm" };
		Assert.Equal( "odoopdm", settings.OdooDb );
	}

	[Fact]
	public async Task OdooDefaults_InitializeAsync_RespectsCancellationToken()
	{
		await using MockOdooServer server = new( _ => Array.Empty<object>() );
		using ScopedOdooEnvironment env = new( server.BaseUrl );
		OdooDefaults.Instance.OdooId = 0;

		using CancellationTokenSource cts = new();
		await cts.CancelAsync();

		await Assert.ThrowsAnyAsync<OperationCanceledException>( () => OdooDefaults.Instance.InitializeAsync( cts.Token ) );
		Assert.Empty( server.Calls );
	}

	[Fact]
	public async Task CommitAsync_SetsNewlyCommittedAndUpdatedFilesReadOnlyLocally()
	{
		int nextStagedId = 500;
		await using MockOdooServer server = new( call =>
		{
			if( call.Model == HpEntry.ModelName && call.ModelMethod == "search_read" )
				return Array.Empty<object>();
			if( call.Model == HpPDMCommit.ModelName && call.ModelMethod == "create" )
				return 910;
			if( call.Model == HpDirectory.ModelName && call.ModelMethod == "last_available_directory" )
				return new Dictionary<string, object?> { [ "index" ] = 0, [ "dir_id" ] = 1 };
			if( call.Model == HpDirectory.ModelName && call.ModelMethod == "read" )
				return new object[] { new Dictionary<string, object?> { [ "id" ] = 1, [ "name" ] = "root" } };
			if( call.Model == HpRecordStaged.ModelName && call.ModelMethod == "create" )
				return Interlocked.Increment( ref nextStagedId );
			if( call.Model == HpPDMCommit.ModelName && call.ModelMethod == "start_commit" )
				return new object[] { new Dictionary<string, object?> { [ "id" ] = 910, [ "committed" ] = true, [ "errored" ] = false } };
			return Array.Empty<object>();
		} );

		using ScopedOdooEnvironment env = new( server.BaseUrl );
		string filePath = Path.Combine( env.Vault, "committed.txt" );
		await File.WriteAllTextAsync( filePath, "committed payload" );
		Assert.False( new FileInfo( filePath ).IsReadOnly );

		RecordingReporter reporter = new();
		PdmWorkflowService service = new( reporter, resumeStore: env.ResumeStore );
		await service.CommitAsync( [ HackFile.GetFromPath( filePath )! ] );

		Assert.True( new FileInfo( filePath ).IsReadOnly );
	}

	[Fact]
	public async Task CheckoutAndUnCheckout_DefaultToSelectedOnly_AndExpandOnlyWhenRequested()
	{
		List<int[]> checkoutVersionCalls = [];
		List<int[]> uncheckoutEntryIds = [];
		await using MockOdooServer server = new( call =>
		{
			if( call.Model == HpVersion.ModelName && call.ModelMethod == "get_recursive_dependency_entries_by_entries" )
				return new[] { 10, 20, 30 };
			if( call.Model == HpEntry.ModelName && call.ModelMethod == "search_read" )
			{
				// Inspect requested id filter (call.Args[5] is domain because ExecuteAsync spreads args)
				string domainJson = call.Args[ 5 ].GetRawText();
				List<Dictionary<string, object?>> rows = [];
				if( domainJson.Contains( "10" ) )
					rows.Add( new Dictionary<string, object?> { [ "id" ] = 10, [ "name" ] = "asm.sldasm", [ "deleted" ] = false, [ "latest_version_id" ] = new object[] { 110, "v1" }, [ "windows_complete_name" ] = @"root\asm.sldasm", [ "checkout_user" ] = domainJson.Contains( "checkout_user" ) ? new object[] { 10, "test" } : null } );
				if( domainJson.Contains( "20" ) )
					rows.Add( new Dictionary<string, object?> { [ "id" ] = 20, [ "name" ] = "part.sldprt", [ "deleted" ] = false, [ "latest_version_id" ] = new object[] { 120, "v1" }, [ "windows_complete_name" ] = @"root\part.sldprt", [ "checkout_user" ] = domainJson.Contains( "checkout_user" ) ? new object[] { 10, "test" } : null } );
				if( domainJson.Contains( "30" ) )
					rows.Add( new Dictionary<string, object?> { [ "id" ] = 30, [ "name" ] = "bolt.sldprt", [ "deleted" ] = false, [ "latest_version_id" ] = new object[] { 130, "v1" }, [ "windows_complete_name" ] = @"root\bolt.sldprt", [ "checkout_user" ] = domainJson.Contains( "checkout_user" ) ? new object[] { 10, "test" } : null } );
				return rows;
			}
			if( call.Model == HpVersion.ModelName && call.ModelMethod == "checkout_entry" )
			{
				int verId = call.Args[ 5 ].GetInt32();
				lock( checkoutVersionCalls )
					checkoutVersionCalls.Add( [ verId ] );
				return true;
			}
			if( call.Model == HpEntry.ModelName && call.ModelMethod == "write" )
			{
				int[] ids = [ .. call.Args[ 5 ].EnumerateArray().Select( e => e.GetInt32() ) ];
				lock( uncheckoutEntryIds )
					uncheckoutEntryIds.Add( ids );
				return true;
			}
			return Array.Empty<object>();
		} );

		using ScopedOdooEnvironment env = new( server.BaseUrl );
		OdooDefaults.Instance.Lookups = new OdooLookupCache { MyNode = new HpNode { id = 5, name = "pc" } };
		PdmWorkflowService service = new( new RecordingReporter(), resumeStore: env.ResumeStore );

		// Default CheckoutAsync checks out only selected [10], NOT dependencies [20, 30]
		await service.CheckoutAsync( [ 10 ] );
		Assert.Equal( [ 110 ], checkoutVersionCalls.SelectMany( x => x ).Order().ToArray() );

		// Explicit includeDependencies: true checks out [10, 20, 30]
		checkoutVersionCalls.Clear();
		await service.CheckoutAsync( [ 10 ], includeDependencies: true );
		Assert.Equal( [ 110, 120, 130 ], checkoutVersionCalls.SelectMany( x => x ).Order().ToArray() );

		// Default UnCheckoutAsync releases only [10]
		await service.UnCheckoutAsync( [ 10 ] );
		Assert.Equal( [ 10 ], uncheckoutEntryIds.SelectMany( x => x ).Order().ToArray() );

		// PlanCheckoutAsync discovers dependencies when requested
		CheckoutPlan plan = await service.PlanCheckoutAsync( [ 10 ], checkout: true, includeDependencies: true );
		Assert.Equal( [ 10 ], plan.SelectedEntryIds );
		Assert.Equal( [ 20, 30 ], plan.DependencyEntryIds.Order().ToArray() );
	}

	[Fact]
	public async Task UnCheckoutAsync_KeepsLocallyModifiedFilesWritableWithWarning_AndRevertsWhenRequested()
	{
		byte[] serverBytes = "server-v1"u8.ToArray();
		string serverSha = Sha1Hex( serverBytes );
		byte[] localEditedBytes = "local-uncommitted-edit"u8.ToArray();

		await using MockOdooServer server = new( call =>
		{
			if( call.Model == HpEntry.ModelName && call.ModelMethod == "search_read" )
			{
				string domain = call.Args[ 5 ].GetRawText();
				if( domain.Contains( "!=" ) )
					return Array.Empty<object>();
				return new object[]
				{
					new Dictionary<string, object?>
					{
						[ "id" ] = 10,
						[ "name" ] = "edited.txt",
						[ "deleted" ] = false,
						[ "latest_version_id" ] = new object[] { 110, "v1" },
						[ "windows_complete_name" ] = @"root\edited.txt",
						[ "checkout_user" ] = new object[] { 10, "test" },
					},
				};
			}
			if( call.Model == HpVersion.ModelName && call.ModelMethod == "read" )
			{
				return new object[]
				{
					new Dictionary<string, object?>
					{
						[ "id" ] = 110,
						[ "name" ] = "edited.txt",
						[ "checksum" ] = serverSha,
						[ "file_size" ] = serverBytes.Length,
						[ "windows_complete_name" ] = @"root\edited.txt",
						[ "file_contents" ] = Convert.ToBase64String( serverBytes ),
					},
				};
			}
			if( call.Model == HpEntry.ModelName && call.ModelMethod == "write" )
				return true;
			return Array.Empty<object>();
		} );

		using ScopedOdooEnvironment env = new( server.BaseUrl );
		string localPath = Path.Combine( env.Vault, "edited.txt" );
		await File.WriteAllBytesAsync( localPath, localEditedBytes );

		RecordingReporter reporter = new();
		PdmWorkflowService service = new( reporter, resumeStore: env.ResumeStore );

		// PlanCheckoutAsync reports modified local file
		CheckoutPlan plan = await service.PlanCheckoutAsync( [ 10 ], checkout: false );
		Assert.Equal( [ localPath ], plan.ModifiedLocalPaths );

		// Default UnCheckout preserves local edit as writable + logs warning
		await service.UnCheckoutAsync( [ 10 ] );
		Assert.False( new FileInfo( localPath ).IsReadOnly );
		Assert.Equal( localEditedBytes, await File.ReadAllBytesAsync( localPath ) );
		Assert.Contains( reporter.Logs, l => l.Status == StatusMessage.WARNING && l.Message.Contains( "writable" ) );

		// With revertLocalChanges: true, restores server version and sets read-only
		await service.UnCheckoutAsync( [ 10 ], includeDependencies: false, revertLocalChanges: true );
		Assert.True( new FileInfo( localPath ).IsReadOnly );
		Assert.Equal( serverBytes, await File.ReadAllBytesAsync( localPath ) );
	}

	[Fact]
	public async Task InlineDownload_RejectsChecksumMismatch_InDownloadOperationsAndVersionFileService()
	{
		byte[] goodBytes = "expected-content"u8.ToArray();
		byte[] corruptBytes = "corrupted-content"u8.ToArray();
		string expectedSha = Sha1Hex( goodBytes );

		await using MockOdooServer server = new( call =>
		{
			if( call.Model == HpVersion.ModelName && call.ModelMethod == "read" )
			{
				return new object[]
				{
					new Dictionary<string, object?>
					{
						[ "id" ] = 701,
						[ "name" ] = "check.txt",
						[ "checksum" ] = expectedSha,
						[ "file_size" ] = goodBytes.Length,
						[ "windows_complete_name" ] = @"root\check.txt",
						[ "file_contents" ] = Convert.ToBase64String( corruptBytes ),
					},
				};
			}
			return Array.Empty<object>();
		} );

		using ScopedOdooEnvironment env = new( server.BaseUrl );
		HpVersion ver = new()
		{
			id = 701,
			name = "check.txt",
			checksum = expectedSha,
			file_size = goodBytes.Length,
			windows_complete_name = @"root\check.txt",
		};

		Assert.Null( await ver.DownloadContentsAsync() );

		DownloadOperations.DownloadSummary summary = new();
		await DownloadOperations.DownloadAdaptiveAsync( [ ver ], CancellationToken.None, summary );
		Assert.Equal( 0, summary.Downloaded );
		Assert.Single( summary.Failed );
		Assert.Contains( "checksum", summary.Failed.First(), StringComparison.OrdinalIgnoreCase );
		Assert.False( File.Exists( Path.Combine( env.Vault, "check.txt" ) ) );
	}

	[Fact]
	public async Task HistoricalDownload_KeepsFileWritableOnlyWhenParentEntryCheckedOutToCurrentUser()
	{
		byte[] v1Owned = "v1-owned"u8.ToArray();
		byte[] v1Unowned = "v1-unowned"u8.ToArray();

		await using MockOdooServer server = new( call =>
		{
			if( call.Model == HpVersion.ModelName && call.ModelMethod == "read" )
			{
				int[] ids = [ .. call.Args[ 5 ].EnumerateArray().Select( e => e.GetInt32() ) ];
				List<Dictionary<string, object?>> rows = [];
				foreach( int vid in ids )
				{
					byte[] data = vid == 101 ? v1Owned : v1Unowned;
					int eid = vid == 101 ? 11 : 12;
					string name = vid == 101 ? "owned.txt" : "unowned.txt";
					rows.Add( new Dictionary<string, object?>
					{
						[ "id" ] = vid,
						[ "name" ] = name,
						[ "entry_id" ] = new object[] { eid, name },
						[ "checkout_user" ] = false, // historical versions have checkout_user=false
						[ "checksum" ] = Sha1Hex( data ),
						[ "file_size" ] = data.Length,
						[ "windows_complete_name" ] = $@"root\{name}",
						[ "file_contents" ] = Convert.ToBase64String( data ),
					} );
				}
				return rows;
			}
			if( call.Model == HpEntry.ModelName && ( call.ModelMethod == "search_read" || call.ModelMethod == "read" ) )
			{
				string argsJson = call.Args[ 5 ].GetRawText();
				List<Dictionary<string, object?>> entryRows = [];
				if( argsJson.Contains( "11" ) )
					entryRows.Add( new Dictionary<string, object?> { [ "id" ] = 11, [ "checkout_user" ] = new object[] { 10, "me" } } );
				if( argsJson.Contains( "12" ) )
					entryRows.Add( new Dictionary<string, object?> { [ "id" ] = 12, [ "checkout_user" ] = false } );
				return entryRows;
			}
			return Array.Empty<object>();
		} );

		using ScopedOdooEnvironment env = new( server.BaseUrl );
		PdmWorkflowService wf = new( new RecordingReporter(), resumeStore: env.ResumeStore );
		IReadOnlyList<int> failed = await wf.DownloadVersionsAsync( [ 101, 102 ] );
		Assert.Empty( failed );

		string ownedPath = Path.Combine( env.Vault, "owned.txt" );
		string unownedPath = Path.Combine( env.Vault, "unowned.txt" );
		Assert.False( new FileInfo( ownedPath ).IsReadOnly );
		Assert.True( new FileInfo( unownedPath ).IsReadOnly );

		// Also verify EntryFileService.GetVersionAsync + ExecuteMoveAsync from temp
		EntryFileService entryFiles = new();
		HpVersion? histOwned = await entryFiles.GetVersionAsync( 101 );
		Assert.NotNull( histOwned );
		await entryFiles.DownloadVersionAsync( histOwned!, toTemp: true );
		FileOps.TryDelete( ownedPath );
		await entryFiles.ExecuteMoveAsync( histOwned!, entryFiles.PlanMove( histOwned!, toTemp: false ) );
		Assert.False( new FileInfo( ownedPath ).IsReadOnly );

		HpVersion? histUnowned = await entryFiles.GetVersionAsync( 102 );
		Assert.NotNull( histUnowned );
		await entryFiles.DownloadVersionAsync( histUnowned!, toTemp: true );
		FileOps.TryDelete( unownedPath );
		await entryFiles.ExecuteMoveAsync( histUnowned!, entryFiles.PlanMove( histUnowned!, toTemp: false ) );
		Assert.True( new FileInfo( unownedPath ).IsReadOnly );
	}

	[Fact]
	public async Task EntrySearchService_SurfacesErrors_ValidatesPropertyTypes_UsesVersionId_AndFiltersDeletedFalse()
	{
		await using MockOdooServer server = new( call =>
		{
			if( call.Model == HpVersionProperty.ModelName && call.ModelMethod == "search_read" )
			{
				string domain = call.Args[ 5 ].GetRawText();
				// Prop 7 (Mass > 1) matches version 101 (entry 55 v1) and version 202 (entry 66 v2)
				if( domain.Contains( "[7]" ) || domain.Contains( ",7]" ) )
				{
					return new object[]
					{
						new Dictionary<string, object?> { [ "id" ] = 1, [ nameof( HpVersionProperty.version_id ) ] = new object[] { 101, "v1" }, [ nameof( HpVersionProperty.entry_id ) ] = new object[] { 55, "A.txt" } },
						new Dictionary<string, object?> { [ "id" ] = 2, [ nameof( HpVersionProperty.version_id ) ] = new object[] { 202, "v2" }, [ nameof( HpVersionProperty.entry_id ) ] = new object[] { 66, "B.txt" } },
					};
				}
				// Prop 8 (Approved == true) matches version 102 (entry 55 v2) and version 202 (entry 66 v2)
				return new object[]
				{
					new Dictionary<string, object?> { [ "id" ] = 3, [ nameof( HpVersionProperty.version_id ) ] = new object[] { 102, "v2" }, [ nameof( HpVersionProperty.entry_id ) ] = new object[] { 55, "A.txt" } },
					new Dictionary<string, object?> { [ "id" ] = 4, [ nameof( HpVersionProperty.version_id ) ] = new object[] { 202, "v2" }, [ nameof( HpVersionProperty.entry_id ) ] = new object[] { 66, "B.txt" } },
				};
			}
			if( call.Model == HpEntry.ModelName && call.ModelMethod == "search_read" )
			{
				string domain = call.Args[ 5 ].GetRawText();
				if( domain.Contains( "202" ) && !domain.Contains( "101" ) )
				{
					return new object[]
					{
						new Dictionary<string, object?> { [ "id" ] = 66, [ "name" ] = "B.txt", [ "directory_complete_name" ] = "root / Parts" },
					};
				}
				if( domain.Contains( "\"deleted\", \"=\", false" ) || domain.Contains( "\"deleted\",\"=\",false" ) )
				{
					return new object[]
					{
						new Dictionary<string, object?> { [ "id" ] = 1, [ "name" ] = "active.txt", [ "directory_complete_name" ] = "root" },
					};
				}
				return new object[]
				{
					new Dictionary<string, object?> { [ "id" ] = 1, [ "name" ] = "active.txt", [ "directory_complete_name" ] = "root" },
					new Dictionary<string, object?> { [ "id" ] = 2, [ "name" ] = "deleted.txt", [ "directory_complete_name" ] = "root" },
				};
			}
			return Array.Empty<object>();
		} );

		using ScopedOdooEnvironment env = new( server.BaseUrl );
		OdooDefaults.Instance.Lookups = new OdooLookupCache
		{
			IdToProp = new()
			{
				[ 7 ] = new HpProperty { id = 7, name = "Mass", prop_type = "number" },
				[ 8 ] = new HpProperty { id = 8, name = "Approved", prop_type = "yesno" },
				[ 9 ] = new HpProperty { id = 9, name = "CreatedOn", prop_type = "date" },
			},
		};

		EntrySearchService search = new();

		// Invalid number / yesno / date inputs fail cleanly before issuing RPCs
		Result<List<SearchRow>> badNum = await search.SearchWithStatusAsync( new EntrySearchQuery( "", "ilike", false, false, false, 50, [ new SearchPropertiesRow { ID = 7, Comparer = Operators.Equal, Value = "not-a-number" } ] ) );
		Assert.False( badNum.Ok );
		Assert.Contains( "number", badNum.Error );
		Result<List<SearchRow>> badBool = await search.SearchWithStatusAsync( new EntrySearchQuery( "", "ilike", false, false, false, 50, [ new SearchPropertiesRow { ID = 8, Comparer = Operators.Equal, Value = "maybe" } ] ) );
		Assert.False( badBool.Ok );
		Result<List<SearchRow>> badDate = await search.SearchWithStatusAsync( new EntrySearchQuery( "", "ilike", false, false, false, 50, [ new SearchPropertiesRow { ID = 9, Comparer = Operators.Equal, Value = "not-a-date" } ] ) );
		Assert.False( badDate.Ok );
		Assert.Empty( server.Calls );

		// Same-version multi-property intersection (S6-22) + normalized "Yes" (S4-05)
		Result<List<SearchRow>> multiProp = await search.SearchWithStatusAsync( new EntrySearchQuery(
			"",
			"ilike",
			false,
			false,
			false,
			50,
			[
				new SearchPropertiesRow { ID = 7, Comparer = Operators.GreaterThan, Value = "1.0" },
				new SearchPropertiesRow { ID = 8, Comparer = Operators.Equal, Value = "Yes" },
			] ) );
		Assert.True( multiProp.Ok, multiProp.Error );
		SearchRow matched = Assert.Single( multiProp.Value! );
		Assert.Equal( 66, matched.Id );

		// deleted=False filters out deleted entries & deleted parent directories via search.entries
		server.ClearCalls();
		AutomationRegistry registry = new() { IsLoggedIn = static () => true };
		CoreAutomationCommands.Register( registry, new CoreAutomationServices { Workflow = () => new PdmWorkflowService( new RecordingReporter() ), Search = search } );
		AutomationResult activeOnly = await registry.InvokeAsync( "search.entries", """{"file_name":"","deleted":false}""" );
		Assert.True( activeOnly.Ok, activeOnly.ErrorMessage );
		Assert.Single( activeOnly.Value!.AsArray() );
		RpcCall entryCall = Assert.Single( server.Calls, c => c.Model == HpEntry.ModelName );
		string sentDomain = entryCall.Args[ 5 ].GetRawText();
		Assert.Contains( "deleted", sentDomain );
		Assert.Contains( "dir_id.deleted", sentDomain );
	}

	[Fact]
	public async Task EntrySearchService_ServerFailure_IsNotSwallowed_AndLocalScanIsCaseInsensitive()
	{
		await using MockOdooServer server = new( call =>
		{
			if( call.Model == HpEntry.ModelName && call.ModelMethod == "search_read" )
				return new MockHttpResponse( 200, "OK", JsonRpcErrorBody( "AccessError", "search denied" ) );
			return Array.Empty<object>();
		} );

		using ScopedOdooEnvironment env = new( server.BaseUrl );
		EntrySearchService search = new();

		Result<List<SearchRow>> failed = await search.SearchWithStatusAsync( new EntrySearchQuery( "x", "ilike", false, false, false, 50, [] ) );
		Assert.False( failed.Ok );
		Assert.Contains( "search denied", failed.Error );
		await Assert.ThrowsAsync<InvalidOperationException>( () => search.SearchAsync( new EntrySearchQuery( "x", "ilike", false, false, false, 50, [] ) ) );

		// Case-insensitive local scan (S1-13)
		await File.WriteAllTextAsync( Path.Combine( env.Vault, "UPPER_Case_Part.txt" ), "local" );
		await using MockOdooServer emptyRemote = new( _ => Array.Empty<object>() );
		OdooDefaults.Instance.OdooAddress = emptyRemote.BaseUrl;
		OdooDefaults.Instance.OdooUrl = emptyRemote.BaseUrl;
		List<SearchRow> localHits = await search.SearchAsync( new EntrySearchQuery( "case_part", "ilike", false, false, LocalOnly: true, 50, [] ) );
		SearchRow hit = Assert.Single( localHits );
		Assert.Equal( "UPPER_Case_Part.txt", hit.Name );
	}

	[Fact]
	public async Task EntryFileService_AndEntryListService_PropagateCancellationToken()
	{
		using ScopedOdooEnvironment env = new();
		using CancellationTokenSource cts = new();
		await cts.CancelAsync();

		EntryFileService fileSvc = new();
		await Assert.ThrowsAnyAsync<OperationCanceledException>( () => fileSvc.OpenLatestRemoteAsync( 1, cts.Token ) );
		await Assert.ThrowsAnyAsync<OperationCanceledException>( () => fileSvc.OpenEntriesAsync( [ new EntryRow { Id = 1, Name = "a.txt", Status = FileStatus.Ro } ], EntryOpenMode.LatestRemote, cts.Token ) );

		EntryListService listSvc = new();
		await Assert.ThrowsAnyAsync<OperationCanceledException>( () => listSvc.RefreshRowAsync( null, Path.Combine( env.Vault, "a.txt" ), false, cts.Token ) );
	}

	[Fact]
	public async Task SearchEntries_DeletedTrue_QueriesServerDirectly_EvenWhenLocalVaultEmpty()
	{
		await using MockOdooServer server = new( call =>
		{
			if( call.Model == HpEntry.ModelName && call.ModelMethod == "search_read" )
			{
				return new object[]
				{
					new Dictionary<string, object?>
					{
						[ "id" ] = 901,
						[ "name" ] = "retired_part.txt",
						[ "directory_complete_name" ] = "root / Projects / Archive",
					},
				};
			}
			return Array.Empty<object>();
		} );

		using ScopedOdooEnvironment env = new( server.BaseUrl );
		Assert.Empty( Directory.GetFiles( env.Vault ) );

		EntrySearchService search = new();
		AutomationRegistry registry = new() { IsLoggedIn = static () => true };
		CoreAutomationCommands.Register( registry, new CoreAutomationServices
		{
			Workflow = () => new PdmWorkflowService( new RecordingReporter() ),
			Search = search,
		} );

		AutomationResult res = await registry.InvokeAsync( "search.entries", """{"file_name":"retired_part","deleted":true}""" );
		Assert.True( res.Ok, res.ErrorMessage );

		var hits = res.Value!.AsArray();
		var hit = Assert.Single( hits )!.AsObject();
		Assert.Equal( 901L, hit[ "id" ]!.GetValue<long>() );
		Assert.Equal( "retired_part.txt", hit[ "name" ]!.GetValue<string>() );
		Assert.Equal( "root / Projects / Archive", hit[ "directory" ]!.GetValue<string>() );
		Assert.Equal( [ "Projects", "Archive" ], hit[ "treeSegments" ]!.AsArray().Select( n => n!.GetValue<string>() ).ToArray() );

		RpcCall entryCall = Assert.Single( server.Calls, c => c.Model == HpEntry.ModelName );
		string sentDomain = entryCall.Args[ 5 ].GetRawText();
		Assert.Contains( "\"deleted\",\"=\",true", sentDomain );
	}
}
