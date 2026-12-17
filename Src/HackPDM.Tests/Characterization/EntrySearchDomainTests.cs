namespace HackPDM.Tests.Characterization;

/// <summary>Golden values for the Odoo search domain the search window sends over the wire.</summary>
[Collection( SharedStateCollection.Name )]
public class EntrySearchDomainTests
{
	private static EntrySearchQuery Query(
		string fileName = "", string comparer = "ilike", bool mine = false, bool deleted = false, bool localOnly = false )
		=> new( fileName, comparer, mine, deleted, localOnly, MaxResults: 100, Properties: [] );

	private static object?[] Term( string field, string op, object? val ) => [ field, op, val ];
	private static async Task<object?[]> DomainOf( EntrySearchQuery query )
		=> [ .. ( await QuerySearch.BuildDomainWithStatusAsync( query ) ).Domain.ToRpc() ];

	[Fact]
	public async Task EmptyQuery_ExcludesDeletedEntriesAndDirectories()
		=> Assert.Equal( [ Term( "deleted", "=", false ), Term( "dir_id.deleted", "=", false ) ], await DomainOf( Query() ) );

	[Fact]
	public async Task Name_UsesChosenComparer()
		=> Assert.Equal(
			[ Term( "name", "ilike", "brack" ), Term( "deleted", "=", false ), Term( "dir_id.deleted", "=", false ) ],
			await DomainOf( Query( "brack" ) ) );

	[Fact]
	public async Task AllRemoteFilters_InOrder()
		=> Assert.Equal(
			[
				Term( "name", "=", "bracket.txt" ),
				Term( "checkout_user", "=", OdooDefaults.Instance.OdooId ),
				Term( "deleted", "=", true ),
			],
			await DomainOf( Query( "bracket.txt", "=", mine: true, deleted: true ) ) );

	[Fact]
	public async Task LocalOnly_IgnoresRemoteFilters()
		=> Assert.Equal(
			[ Term( "name", "ilike", "x" ) ],
			await DomainOf( Query( "x", mine: true, deleted: true, localOnly: true ) ) );

	[Fact]
	public void TreeSegmentsBelowRoot_Remote_SplitsCompleteName()
	{
		SearchRow row = new() { Id = 42, Name = "bracket.txt", Directory = "root / Projects / Parts" };
		Assert.Equal( [ "Projects", "Parts" ], new QuerySearch().TreeSegmentsBelowRoot( row ) );
	}

	[Fact]
	public void TreeSegmentsBelowRoot_Local_IsRelativeToWorkingFolder()
	{
		using PwaScope pwa = new();
		QuerySearch service = new();
		Assert.Equal( [ "Projects", "Parts" ],
			service.TreeSegmentsBelowRoot( new SearchRow { Directory = Path.Combine( pwa.Absolute, "Projects", "Parts" ) } ) );
		Assert.Empty( service.TreeSegmentsBelowRoot( new SearchRow { Directory = pwa.Absolute } ) );
	}

	[Fact]
	public void TreeSegmentsBelowRoot_RemoteSlashAndBackslash_MatchesPwaPaths()
	{
		QuerySearch service = new();
		foreach( string remotePath in new[] { "root / Sub / Nested", "root/Sub/Nested", @"root\Sub\Nested", "root", "" } )
		{
			SearchRow row = new() { Id = 77, Name = "part.sldprt", Directory = remotePath };
			Assert.Equal( PwaPaths.SegmentsBelowRoot( remotePath ), service.TreeSegmentsBelowRoot( row ) );
		}
	}

	[Fact]
	public void TryBuildPropertyFilterTerm_NormalizesDateAndRejectsInvalidTypedValues()
	{
		OdooLookupCache previousLookups = OdooDefaults.Instance.Lookups;
		try {
			OdooDefaults.Instance.Lookups = TestKit.PropCache(
				( 1, "Mass", "number" ), ( 2, "Approved", "yesno" ), ( 3, "ReleasedOn", "date" ), ( 4, "Material", "text" ) );

			Assert.True( QuerySearch.TryBuildPropertyFilterTerm(
				new SearchPropertiesRow { ID = 3, Value = " 12/31/2026 " },
				out string dateField, out object? dateVal, out string? dateErr ) );
			Assert.Equal( nameof( HpVersionProperty.date_value ), dateField );
			Assert.Equal( "2026-12-31 00:00:00", dateVal );
			Assert.Null( dateErr );

			Assert.True( QuerySearch.TryBuildPropertyFilterTerm(
				new SearchPropertiesRow { ID = 3, Value = "2026-07-04 15:30:45" },
				out _, out object? dtVal, out _ ) );
			Assert.Equal( "2026-07-04 15:30:45", dtVal );

			static void AssertFails( int propId, string? val, string expectedErr )
			{
				Assert.False( QuerySearch.TryBuildPropertyFilterTerm(
					new SearchPropertiesRow { ID = propId, Value = val }, out _, out object? outVal, out string? err ) );
				Assert.Null( outVal );
				Assert.Contains( expectedErr, err );
			}

			foreach( string? badDate in new[] { null, "", "   ", "31/12/2026", "not-a-date" } ) {
				AssertFails( 3, badDate, "valid date" );
			}
			AssertFails( 1, "NaN", "valid number" );
			AssertFails( 2, "perhaps", "true/false" );
		} finally {
			OdooDefaults.Instance.Lookups = previousLookups;
		}
	}
}