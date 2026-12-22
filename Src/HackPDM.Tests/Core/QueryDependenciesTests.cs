using HackPDM.Tests.Operations;

namespace HackPDM.Tests.Core;

[Collection( SharedStateCollection.Name )]
public sealed class QueryDependenciesTests
{
	[Fact]
	public void BuildILikeOrDomain_EscapesWildcardsAndChainsWithOr()
	{
		OdooDomain single = QueryDependencies.BuildILikeOrDomain( "name", [ "part_100%.sldprt" ] );
		string singleJson = JsonSerializer.Serialize( single.ToArray() );
		Assert.Contains( "=ilike", singleJson );
		Assert.Contains( @"part\\_100\\%", singleJson );

		OdooDomain multi = QueryDependencies.BuildILikeOrDomain( "name", [ "a.txt", "b_c.txt" ] );
		object[] clauses = multi.ToArray();
		Assert.Equal( "|", clauses[ 0 ] );
		Assert.Equal( 3, clauses.Length );
	}

	[Fact]
	public void ShapeCheckoutOwnership_PopulatesOnlyMissingVersionCheckoutUser()
	{
		HpVersion missingCheckout = new() { id = 1, entry_id = new Many2One { id = 10 }, checkout_user = null };
		HpVersion explicitCheckout = new()
		{
			id = 2,
			entry_id = new Many2One { id = 11 },
			checkout_user = new Many2One { id = 99 },
			IsEntryCheckedOutToCurrentUser = false,
		};
		HpVersion otherHolder = new() { id = 3, entry_id = new Many2One { id = 12 }, checkout_user = null };

		HpEntry[] entries =
		[
			new() { id = 10, checkout_user = new Many2One { id = 42 } },
			new() { id = 11, checkout_user = new Many2One { id = 42 } },
			new() { id = 12, checkout_user = new Many2One { id = 77 } },
		];

		QueryDependencies.ShapeCheckoutOwnership( [ missingCheckout, explicitCheckout, otherHolder ], entries, currentUserId: 42 );

		Assert.True( missingCheckout.IsEntryCheckedOutToCurrentUser );
		Assert.False( explicitCheckout.IsEntryCheckedOutToCurrentUser );
		Assert.False( otherHolder.IsEntryCheckedOutToCurrentUser );
	}

	[Fact]
	public async Task FetchVersionsMapAsync_MapsOnlyPositiveVersionIds()
	{
		await using OdooTestHost host = OdooMock.Create()
			.OnRows( HpVersion.ModelName, "read",
				new { id = 101, name = "v101" },
				new { id = 0, name = "ignored-zero" },
				new { id = -5, name = "ignored-negative" },
				new { id = 102, name = "v102" } )
			.Default( Array.Empty<object>() )
			.Host();

		Dictionary<int, HpVersion> map = await QueryDependencies.FetchVersionsMapAsync(
			[ 101, 102 ],
			[ nameof( HpVersion.id ), nameof( HpVersion.name ) ],
			chunkSize: 10,
			pause: null,
			maxParallelism: 1,
			throwErrorPrefix: null,
			CancellationToken.None );

		Assert.Equal( 2, map.Count );
		Assert.Equal( "v101", map[ 101 ].name );
		Assert.Equal( "v102", map[ 102 ].name );
		Assert.False( map.ContainsKey( 0 ) );
		Assert.False( map.ContainsKey( -5 ) );
	}

	[Fact]
	public async Task SearchEntriesByIdChunksAsync_HandlesEmptyAndPropagatesRpcFailure()
	{
		Result<List<HpEntry>> empty = await QueryDependencies.SearchEntriesByIdChunksAsync(
			[], extraFilter: null, FieldSelection.Only( nameof( HpEntry.id ) ), CancellationToken.None );
		Assert.True( empty.Ok );
		Assert.Empty( empty.Value! );

		await using OdooTestHost host = OdooMock.Create()
			.On( HpEntry.ModelName, "search_read", _ => JsonRpc.Error( "odoo.exceptions.AccessError", "denied" ) )
			.Host();

		Result<List<HpEntry>> failed = await QueryDependencies.SearchEntriesByIdChunksAsync(
			[ 1, 2 ],
			OdooDomain.Where( nameof( HpEntry.deleted ), Operators.Equal, false ),
			FieldSelection.Only( nameof( HpEntry.id ) ),
			CancellationToken.None );

		Assert.False( failed.Ok );
		Assert.Contains( "denied", failed.Error );
	}

	[Fact]
	public async Task ExpandWithDependenciesAsync_EmptyInput_ReturnsEmptyWithoutRpc()
	{
		List<string> logs = [];
		IReadOnlyList<int> ids = await QueryDependencies.ExpandWithDependenciesAsync(
			[], ( _, msg ) => logs.Add( msg ), CancellationToken.None );

		Assert.Empty( ids );
		Assert.Empty( logs );
	}

	[Fact]
	public async Task ExpandWithDependenciesAsync_DirectMethodSuccess_UnionsDependencies()
	{
		await using OdooTestHost host = OdooMock.Create()
			.On( HpVersion.ModelName, "get_recursive_dependency_entries_by_entries", new[] { 20, 30 } )
			.Host();

		List<string> logs = [];
		IReadOnlyList<int> ids = await QueryDependencies.ExpandWithDependenciesAsync(
			[ 10, 20 ], ( _, msg ) => logs.Add( msg ), CancellationToken.None );

		Assert.Equal( [ 10, 20, 30 ], [ .. ids.OrderBy( static id => id ) ] );
		Assert.Empty( logs );
	}

	[Fact]
	public async Task ExpandWithDependenciesAsync_MissingDirectMethod_FallsBackToLatestVersionIds()
	{
		await using OdooTestHost host = OdooMock.Create()
			.On( HpVersion.ModelName, "get_recursive_dependency_entries_by_entries",
				_ => JsonRpc.Error( "builtins.AttributeError", "'hp.version' object has no attribute 'get_recursive_dependency_entries_by_entries'" ) )
			.On( HpEntry.ModelName, "read", new object[]
			{
				new { id = 10, latest_version_id = new object[] { 1001, "v1" } },
				new { id = 11, latest_version_id = 1002 },
				new { id = 12, latest_version_id = false },
			} )
			.On( HpVersion.ModelName, "get_recursive_dependency_entries", call =>
			{
				Assert.Equal( [ 1001, 1002 ], call.IntArrayArg( 5 ) );
				return new[] { 10, 11, 99 };
			} )
			.Host();

		List<string> logs = [];
		IReadOnlyList<int> ids = await QueryDependencies.ExpandWithDependenciesAsync(
			[ 10, 11, 12 ], ( _, msg ) => logs.Add( msg ), CancellationToken.None );

		Assert.Equal( [ 10, 11, 12, 99 ], [ .. ids.OrderBy( static id => id ) ] );
		Assert.Empty( logs );
	}
}