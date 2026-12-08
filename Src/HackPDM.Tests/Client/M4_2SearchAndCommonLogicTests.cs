using HackPDM.Controls;
using HackPDM.Search;

namespace HackPDM.Tests.Client;

public sealed class M4_2SearchAndCommonLogicTests
{
	[Theory]
	[InlineData( false, true, "1", "number", false )]
	[InlineData( true, false, "1", "number", false )]
	[InlineData( true, true, "abc", "number", false )]
	[InlineData( true, true, "NaN", "number", false )]
	[InlineData( true, true, "12.5", "number", true )]
	[InlineData( true, true, "maybe", "yesno", false )]
	[InlineData( true, true, "Yes", "yesno", true )]
	[InlineData( true, true, "0", "yesno", true )]
	[InlineData( true, true, "not-a-date", "date", false )]
	[InlineData( true, true, "2026-12-03", "date", true )]
	public void ValidatePropertyFilter_ValidatesTypedValues(
		bool hasProp, bool hasOp, string value, string propType, bool expectedValid )
	{
		SearchPropertiesRow? prop = hasProp ? new SearchPropertiesRow { ID = 7, Name = "Weight" } : null;
		OperatorsRow? op = hasOp ? new OperatorsRow { Operator = Operators.Equal } : null;
		Assert.Equal( expectedValid, SearchRules.ValidatePropertyFilter( prop, op, value, propType ).IsValid );
	}

	[Fact]
	public void SearchQueryLogic_ParsesMaxResultsBuildsQueryFormatsStatusAndTracksSession()
	{
		Assert.True( SearchRules.TryParseMaxResults( "250", out int max ) );
		Assert.Equal( 250, max );
		Assert.False( SearchRules.TryParseMaxResults( "0", out _ ) );

		SearchPropertiesRow[] active = [ new SearchPropertiesRow { ID = 7, Comparer = Operators.Equal, Value = "12.5" } ];
		var localQuery = SearchRules.BuildQuery( "*.sldprt", "ilike", false, false, localOnly: true, 100, active );
		Assert.Empty( localQuery.Properties );

		Assert.Equal( "Search failed: RPC timeout", SearchRules.FormatSearchStatusText( Result<List<SearchRow>>.Fail( "RPC timeout" ) ) );
		Assert.Equal( "No matching files found.", SearchRules.FormatSearchStatusText( Result<List<SearchRow>>.Success( [] ) ) );
		Assert.Equal( "1 file found", SearchRules.FormatSearchStatusText( Result<List<SearchRow>>.Success( [ new SearchRow { Name = "a" } ] ) ) );

		object lookupsA = new();
		object lookupsB = new();
		Assert.False( SearchRules.HasSessionOrLookupsChanged( "u1@db1", "U1@DB1", lookupsA, lookupsA ) );
		Assert.True( SearchRules.HasSessionOrLookupsChanged( "u1@db1", "u2@db1", lookupsA, lookupsA ) );
		Assert.True( SearchRules.HasSessionOrLookupsChanged( "u1@db1", "u1@db1", lookupsA, lookupsB ) );
	}

	[Fact]
	public void TreeBranchGeometry_ComputesTrunkActivationAndPassThroughSegments()
	{
		object root = new();
		object parentA = new();
		object parentB = new();
		object childSelected = new();
		BranchAncestorNode[] rowAncestors = [ new( root, null, 0 ), new( parentA, root, 0 ) ];
		BranchAncestorNode[] selectedAncestors =
		[
			new( root, null, 0 ),
			new( parentB, root, 2 ),
			new( childSelected, parentB, 0 ),
		];

		Assert.True( TreeBranchGeometry.IsTrunkActive( rowAncestors, colDepth: 0, selectedAncestors ) );
		Assert.Equal( 1, TreeBranchGeometry.ComputeActiveTrunkMask( depth: 2, [ true ], rowAncestors, selectedAncestors ) );

		List<BranchRectSpec> output = [];
		BranchRowGeometryInput input = new(
			Depth: 2, SiblingIndex: 0, IsLastSibling: false, HasSubfolders: true, IsExpanded: true,
			AncestorContinuations: [ true ], RowHeight: 28, ContentStartX: 48, TopOffsetY: 0,
			BaseChevronCenterX: 14, IndentWidth: 16, IsSelected: false, IsSelectedAncestor: true );
		TreeBranchGeometry.ComputeSegments( in input, rowAncestors, selectedAncestors, output );

		Assert.Equal( 5, output.Count );
		Assert.True( output[ 0 ].IsActive );
		Assert.Equal( 28, output[ 0 ].Height );
	}

	[Fact]
	public void EntrySelectionLogic_PlansShiftCtrlAndToggleSelectionsAccurately()
	{
		object[] items = [ "A", "B", "C", "D" ];
		var (shiftTarget, nextAnchor) = EntrySelectionRules.ComputeExtendedSelection(
			items, currentSelected: [ "A" ], anchorIndex: 1, clickedIndex: 3, clickedItem: "D", ctrl: false, shift: true );
		Assert.Equal( 1, nextAnchor );
		Assert.Equal( [ "B", "C", "D" ], shiftTarget );

		var (ctrlTarget, _) = EntrySelectionRules.ComputeExtendedSelection(
			items, currentSelected: [ "A" ], anchorIndex: 1, clickedIndex: 2, clickedItem: "C",
			ctrl: true, shift: false, justAddedByControl: new HashSet<object> { "C" } );
		Assert.Equal( [ "A", "C" ], ctrlTarget );

		var (removed, changed, wasBefore) = EntrySelectionRules.ComputeToggleSelection( [ "A", "B" ], "B" );
		Assert.True( changed );
		Assert.True( wasBefore );
		Assert.Equal( [ "A" ], removed );
	}

	[Theory]
	[InlineData( new[] { "A", "B" }, new[] { "B", "A" }, true )]
	[InlineData( new[] { "A" }, new[] { "B" }, false )]
	[InlineData( new[] { "A", "B" }, new[] { "A", "A" }, false )]
	[InlineData( new[] { "A", "A" }, new[] { "A", "B" }, false )]
	[InlineData( new[] { "A", "A", "B" }, new[] { "B", "A", "A" }, true )]
	public void EntrySelectionLogic_SelectionMatches_ComparesMultisets( string[] left, string[] right, bool expected )
		=> Assert.Equal( expected, EntrySelectionRules.SelectionMatches( left, right ) );
}
