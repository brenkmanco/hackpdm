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
	public async Task SetDeletedAsync_WhenBatchFails_FallsBackPerEntryAndSetsLastErrorOnlyOnFailures()
	{
		await using OdooTestHost host = OdooMock.Create()
			.On( HpEntry.ModelName, "write", call => call.IntArrayArg( 5 ) is var ids && ( ids.Length > 1 || ids.Contains( 202 ) )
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
}
