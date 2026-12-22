namespace HackPDM.Tests.Operations;

public class DeleteOperationsValidationTests
{
	public static TheoryData<string> Operations =>
		[ nameof( OpDelete.PermanentDeleteEntry ), "LogicalDeleteEntries", "LogicalUnDeleteEntries" ];

	private static Task<bool> Invoke( string operation, bool useNull, MockStatusLogger logger ) => operation switch
	{
		nameof( OpDelete.PermanentDeleteEntry ) => OpDelete.PermanentDeleteEntry( useNull ? null : [], logger ),
		"LogicalDeleteEntries" => OpDelete.SetDeletedAsync( useNull ? null : [], true, logger ),
		"LogicalUnDeleteEntries" => OpDelete.SetDeletedAsync( useNull ? null : [], false, logger ),
		_ => throw new ArgumentOutOfRangeException( nameof( operation ), operation, null ),
	};

	[Theory]
	[MemberData( nameof( Operations ) )]
	public async Task NullOrEmptyIds_ReturnsFalseImmediately( string operation )
	{
		MockStatusLogger logger = new();
		Assert.False( await Invoke( operation, true, logger ) );
		Assert.False( await Invoke( operation, false, logger ) );
		Assert.Equal( 0, logger.Count );
	}

	[Fact]
	public async Task DirectoryOperations_NullOrEmptyIds_FailImmediatelyWithoutLogging()
	{
		MockStatusLogger logger = new();
		Assert.False( ( await OpDelete.LogicalDeleteDirectoriesAsync( null, logger ) ).Ok );
		Assert.False( ( await OpDelete.LogicalDeleteDirectoriesAsync( [], logger ) ).Ok );
		Assert.False( ( await OpDelete.PermanentDeleteDirectoriesAsync( null, false, logger ) ).Ok );
		Assert.False( ( await OpDelete.PermanentDeleteDirectoriesAsync( [ 0, -5 ], false, logger ) ).Ok );
		Assert.False( ( await OpDelete.RestoreDirectoriesAsync( null, true, logger ) ).Ok );
		Assert.False( ( await OpDelete.RestoreDirectoriesAsync( [], true, logger ) ).Ok );
		Assert.Equal( 0, logger.Count );
	}

	[Theory]
	[InlineData( "Cannot permanently delete released entries (part.sldprt); unrelease them first or pass force_released=True.", true )]
	[InlineData( "Cannot delete, rename, or move 'part.sldprt' because it has released versions.", true )]
	[InlineData( "Cannot delete 'assy.sldasm' because it has released versions.", true )]
	[InlineData( "Admin rights required.", false )]
	[InlineData( "", false )]
	[InlineData( null, false )]
	public void IsReleasedImmutabilityError_ClassifiesServerErrors( string? message, bool expected )
		=> Assert.Equal( expected, OpDelete.IsReleasedImmutabilityError( message ) );
}

[Collection( SharedStateCollection.Name )]
public sealed class PdmDeleteOperationsValidationTests
{
	[Fact]
	public async Task PermanentDeleteEntry_WhenServerRefuses_LogsErrorAndReturnsFalse()
	{
		await using OdooTestHost host = OdooMock.Create()
			.OnError( HpEntry.ModelName, "permanent_delete", "AccessError", "Admin rights required." )
			.Default( false ).Host();
		MockStatusLogger logger = new();
		Assert.False( await OpDelete.PermanentDeleteEntry( [ 101, 102 ], logger ) );
		Assert.True( logger.HasMessageContaining( "Admin rights required" ) );
	}

	[Fact]
	public async Task PermanentDeleteEntry_SupportsForceReleasedParameterAndReleasedImmutabilityGuidance()
	{
		await using OdooTestHost host = OdooMock.Create()
			.On( HpEntry.ModelName, "permanent_delete", call =>
			{
				bool force = call.Args.GetArrayLength() > 6 && call.Args[ 6 ].ValueKind == JsonValueKind.True;
				return force
					? (object)true
					: JsonRpc.Error( "UserError", "Cannot permanently delete released entries (part.sldprt); unrelease them first or pass force_released=True." );
			} )
			.Host();

		MockStatusLogger blockedLog = new();
		Assert.False( await OpDelete.PermanentDeleteEntry( [ 101 ], blockedLog ) );
		Assert.True( blockedLog.HasMessageContaining( "protected from permanent deletion" ) );
		Assert.True( blockedLog.HasMessageContaining( "part.sldprt" ) );

		RpcCall defaultCall = Assert.Single( host.Calls, c => c.Is( HpEntry.ModelName, "permanent_delete" ) );
		Assert.Equal( 6, defaultCall.Args.GetArrayLength() );

		host.ClearCalls();
		MockStatusLogger forcedLog = new();
		Assert.True( await OpDelete.PermanentDeleteEntry( [ 101 ], forceReleased: true, forcedLog ) );
		RpcCall forcedCall = Assert.Single( host.Calls, c => c.Is( HpEntry.ModelName, "permanent_delete" ) );
		Assert.Equal( 7, forcedCall.Args.GetArrayLength() );
		Assert.Equal( JsonValueKind.True, forcedCall.Args[ 6 ].ValueKind );
	}

	[Fact]
	public async Task SetDeletedAsync_WhenServerRejectsReleasedEntry_LogsImmutabilityGuidance()
	{
		await using OdooTestHost host = OdooMock.Create()
			.OnError( HpEntry.ModelName, "write", "UserError", "Cannot delete, rename, or move 'part.sldprt' because it has released versions." )
			.Host();
		MockStatusLogger logger = new();
		HpEntry entry = new() { id = 301, name = "part.sldprt", deleted = false };

		Assert.False( await OpDelete.SetDeletedAsync( [ entry ], deleted: true, logger ) );
		Assert.NotNull( entry.LastError );
		Assert.Contains( "released versions", entry.LastError );
		Assert.True( logger.HasMessageContaining( "Released items cannot be deleted" ) );
		Assert.True( logger.HasMessageContaining( "part.sldprt" ) );
	}

	[Fact]
	public async Task SetDeletedAsync_WhenBatchFails_FallsBackPerEntryAndSetsLastErrorOnlyOnFailures()
	{
		await using OdooTestHost host = OdooMock.Create()
			.On( HpEntry.ModelName, "write", call => call.IntArrayArg( 5 ) is int[] ids && ( ids.Length > 1 || ids.Contains( 202 ) )
				? JsonRpc.Error( "UserError", "Directory has been deleted." ) : true )
			.Default( false ).Host();
		MockStatusLogger logger = new();
		HpEntry okEntry = new() { id = 201, name = "ok.txt", deleted = true };
		HpEntry badEntry = new() { id = 202, name = "orphaned.txt", deleted = true };

		Assert.False( await OpDelete.SetDeletedAsync( [ okEntry, badEntry ], deleted: false, logger ) );
		Assert.False( okEntry.deleted );
		Assert.Null( okEntry.LastError );
		Assert.True( badEntry.deleted );
		Assert.Contains( "Directory has been deleted", badEntry.LastError );
		Assert.True( logger.HasMessageContaining( "orphaned.txt" ) );
	}

	[Fact]
	public async Task SetDeletedAsync_EntriesWithoutPositiveIds_ReturnsTrueWithoutRpc()
	{
		await using OdooTestHost host = OdooMock.Create()
			.Default( _ => throw new InvalidOperationException( "No RPC expected" ) ).Host();
		bool result = await OpDelete.SetDeletedAsync(
			[ new HpEntry { id = 0, name = "local.txt" }, new HpEntry { id = null, name = "untracked.txt" } ],
			deleted: true, new MockStatusLogger() );
		Assert.True( result );
		Assert.Empty( host.Calls );
	}

	[Fact]
	public async Task SetDeletedAsync_RespectsCancellationTokenDuringBatchFallback()
	{
		using CancellationTokenSource cts = new();
		await using OdooTestHost host = OdooMock.Create()
			.On( HpEntry.ModelName, "write", _ =>
			{
				cts.Cancel();
				return JsonRpc.Error( "UserError", "batch failed" );
			} )
			.Default( false ).Host();
		HpEntry[] entries = [ new HpEntry { id = 1, name = "a.txt" }, new HpEntry { id = 2, name = "b.txt" } ];
		await Assert.ThrowsAnyAsync<OperationCanceledException>( () =>
			OpDelete.SetDeletedAsync( entries, deleted: true, token: cts.Token ) );
	}

	[Fact]
	public async Task HpDirectory_LogicalDeletePermanentDeleteAndRestore_CallServerRpcsAndParseResults()
	{
		await using OdooTestHost host = OdooMock.Create()
			.On( HpDirectory.ModelName, "logical_delete", new { deleted_dir_ids = new[] { 10, 11 }, deleted_entry_ids = new[] { 100, 101 } } )
			.On( HpDirectory.ModelName, "permanent_delete", new { deleted_dir_ids = new[] { 10, 11 }, deleted_entry_ids = new[] { 100 } } )
			.On( HpDirectory.ModelName, "restore", new { restored_dir_ids = new[] { 10, 11 } } )
			.Host();

		Result<DirectoryDeleteResult> logical = await HpDirectory.LogicalDeleteAsync( [ 10, 10, 0, -1 ] );
		Assert.True( logical.Ok, logical.Error );
		Assert.Equal( [ 10, 11 ], logical.Value!.DeletedDirectoryIds );
		Assert.Equal( [ 100, 101 ], logical.Value.DeletedEntryIds );
		RpcCall logicalCall = Assert.Single( host.Calls, c => c.Is( HpDirectory.ModelName, "logical_delete" ) );
		Assert.Equal( [ 10 ], logicalCall.IntArrayArg( 5 ) );

		Result<DirectoryDeleteResult> permanent = await HpDirectory.PermanentDeleteAsync( [ 10 ], forceReleased: true );
		Assert.True( permanent.Ok, permanent.Error );
		Assert.Equal( [ 10, 11 ], permanent.Value!.DeletedDirectoryIds );
		Assert.Equal( [ 100 ], permanent.Value.DeletedEntryIds );
		RpcCall permCall = Assert.Single( host.Calls, c => c.Is( HpDirectory.ModelName, "permanent_delete" ) );
		Assert.Equal( [ 10 ], permCall.IntArrayArg( 5 ) );
		Assert.Equal( JsonValueKind.True, permCall.Args[ 6 ].ValueKind );

		Result<IReadOnlyList<int>> restored = await HpDirectory.RestoreAsync( [ 10 ], recursive: false );
		Assert.True( restored.Ok, restored.Error );
		Assert.Equal( [ 10, 11 ], restored.Value! );
		RpcCall restoreCall = Assert.Single( host.Calls, c => c.Is( HpDirectory.ModelName, "restore" ) );
		Assert.Equal( [ 10 ], restoreCall.IntArrayArg( 5 ) );
		Assert.Equal( JsonValueKind.False, restoreCall.Args[ 6 ].ValueKind );
	}

	[Fact]
	public async Task OpDelete_DirectoryLogicalAndPermanentDelete_FormatReleasedImmutabilityErrors()
	{
		await using OdooTestHost host = OdooMock.Create()
			.OnError( HpDirectory.ModelName, "logical_delete", "UserError", "Cannot delete 'assy.sldasm' because it has released versions." )
			.OnError( HpDirectory.ModelName, "permanent_delete", "UserError", "Cannot permanently delete released entries (assy.sldasm); unrelease them first or pass force_released=True." )
			.Host();

		MockStatusLogger log = new();
		Result<DirectoryDeleteResult> logical = await OpDelete.LogicalDeleteDirectoriesAsync( [ 20 ], log );
		Assert.False( logical.Ok );
		Assert.NotNull( logical.Error );
		Assert.Contains( "Released items cannot be deleted", logical.Error );
		Assert.Contains( "assy.sldasm", logical.Error );
		Assert.True( log.HasMessageContaining( "Released items cannot be deleted" ) );

		Result<DirectoryDeleteResult> permanent = await OpDelete.PermanentDeleteDirectoriesAsync( [ 20 ], forceReleased: false, log );
		Assert.False( permanent.Ok );
		Assert.NotNull( permanent.Error );
		Assert.Contains( "protected from permanent deletion", permanent.Error );
		Assert.Contains( "assy.sldasm", permanent.Error );
		Assert.True( log.HasMessageContaining( "protected from permanent deletion" ) );
	}

	[Fact]
	public async Task RestoreDirectoryAsync_CallsHpDirectoryRestoreRpc_ThenRestoresEntries()
	{
		await using OdooTestHost host = OdooMock.Create()
			.On( HpDirectory.ModelName, "restore", new { restored_dir_ids = new[] { 10, 11 } } )
			.On( HpDirectory.ModelName, "get_all_entry_ids", new[] { 101 } )
			.OnRows( HpEntry.ModelName, "search_read", new { id = 101, name = "part.txt", deleted = true } )
			.On( HpEntry.ModelName, "write", true )
			.Host();

		MockStatusLogger logger = new();
		OpContext ctx = new( new RecordingReporter(), logger.Log );
		Assert.True( await OpDelete.RestoreDirectoryAsync( 10, withSubdirectories: true, ctx ) );
		Assert.Contains( host.Calls, c => c.Is( HpDirectory.ModelName, "restore" ) );
		Assert.Contains( host.Calls, c => c.Is( HpEntry.ModelName, "write" ) );
	}

	[Fact]
	public async Task RestoreDirectoryAsync_EmptyDeletedDirectory_ReturnsTrueWhenDirectoryRestored()
	{
		await using OdooTestHost host = OdooMock.Create()
			.On( HpDirectory.ModelName, "restore", new { restored_dir_ids = new[] { 15 } } )
			.OnRows( HpEntry.ModelName, "search_read" )
			.Host();

		OpContext ctx = new( new RecordingReporter() );
		Assert.True( await OpDelete.RestoreDirectoryAsync( 15, withSubdirectories: false, ctx ) );
		Assert.Contains( host.Calls, c => c.Is( HpDirectory.ModelName, "restore" ) );
	}

	[Fact]
	public async Task RestoreDirectoryAsync_WhenDirectoryRestoreFails_LogsErrorAndDoesNotWriteEntries()
	{
		await using OdooTestHost host = OdooMock.Create()
			.OnError( HpDirectory.ModelName, "restore", "UserError", "Parent directory 'root / archive' has been deleted." )
			.Host();

		MockStatusLogger logger = new();
		OpContext ctx = new( new RecordingReporter(), logger.Log );
		Assert.False( await OpDelete.RestoreDirectoryAsync( 15, withSubdirectories: true, ctx ) );
		Assert.True( logger.HasMessageContaining( "Parent directory" ) );
		Assert.DoesNotContain( host.Calls, c => c.Is( HpEntry.ModelName, "write" ) );
	}
}