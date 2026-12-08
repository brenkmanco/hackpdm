namespace HackPDM.Tests.Characterization;

/// <summary>Golden values for the Odoo search domain the search window sends over the wire.</summary>
[Collection( SharedStateCollection.Name )]
public class EntrySearchDomainTests
{
	private static EntrySearchQuery Query(
		string fileName = "", string comparer = "ilike", bool mine = false, bool deleted = false, bool localOnly = false )
		=> new( fileName, comparer, mine, deleted, localOnly, MaxResults: 100, Properties: [] );

	private static async Task<object?[]> DomainOf( EntrySearchQuery query )
		=> [ .. ( await QuerySearch.BuildDomainWithStatusAsync( query ) ).Domain.ToRpc() ];

	[Fact]
	public async Task EmptyQuery_ExcludesDeletedEntriesAndDirectories()
		=> Assert.Equal(
			[ new object[] { "deleted", "=", false }, new object[] { "dir_id.deleted", "=", false } ],
			await DomainOf( Query() ) );

	[Fact]
	public async Task Name_UsesChosenComparer()
		=> Assert.Equal(
			[
				new object[] { "name", "ilike", "brack" },
				new object[] { "deleted", "=", false },
				new object[] { "dir_id.deleted", "=", false },
			],
			await DomainOf( Query( "brack" ) ) );

	[Fact]
	public async Task AllRemoteFilters_InOrder()
		=> Assert.Equal(
			[
				new object[] { "name", "=", "bracket.txt" },
				new object?[] { "checkout_user", "=", OdooDefaults.Instance.OdooId },
				new object[] { "deleted", "=", true },
			],
			await DomainOf( Query( "bracket.txt", "=", mine: true, deleted: true ) ) );

	[Fact]
	public async Task LocalOnly_IgnoresRemoteFilters()
		=> Assert.Equal(
			[ new object[] { "name", "ilike", "x" } ],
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
		Assert.Equal( [ "Projects", "Parts" ], service.TreeSegmentsBelowRoot( new SearchRow { Directory = Path.Combine( pwa.Absolute, "Projects", "Parts" ) } ) );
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
		OdooDefaults.Instance.Lookups = new OdooLookupCache
		{
			IdToProp = new()
			{
				[ 1 ] = new HpProperty { id = 1, name = "Mass", prop_type = "number" },
				[ 2 ] = new HpProperty { id = 2, name = "Approved", prop_type = "yesno" },
				[ 3 ] = new HpProperty { id = 3, name = "ReleasedOn", prop_type = "date" },
				[ 4 ] = new HpProperty { id = 4, name = "Material", prop_type = "text" },
			},
		};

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

		foreach( string? badDate in new[] { null, "", "   ", "31/12/2026", "not-a-date" } )
		{
			Assert.False( QuerySearch.TryBuildPropertyFilterTerm(
				new SearchPropertiesRow { ID = 3, Value = badDate }, out _, out object? val, out string? err ) );
			Assert.Null( val );
			Assert.Contains( "valid date", err );
		}

		Assert.False( QuerySearch.TryBuildPropertyFilterTerm(
			new SearchPropertiesRow { ID = 1, Value = "NaN" }, out _, out _, out string? numErr ) );
		Assert.Contains( "valid number", numErr );
		Assert.False( QuerySearch.TryBuildPropertyFilterTerm(
			new SearchPropertiesRow { ID = 2, Value = "perhaps" }, out _, out _, out string? boolErr ) );
		Assert.Contains( "true/false", boolErr );
	}
}
