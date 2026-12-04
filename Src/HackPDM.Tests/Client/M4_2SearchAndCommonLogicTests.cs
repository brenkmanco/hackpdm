using HackPDM.Common;
using HackPDM.Search;

namespace HackPDM.Tests.Client;

public sealed class M4_2SearchAndCommonLogicTests
{
	[Fact]
	public void SearchQueryLogic_ValidatesTypedPropertyFiltersAndBuildsStatusText()
	{
		var prop = new SearchPropertiesRow { ID = 7, Name = "Weight" };
		var op = new OperatorsRow { Operator = Operators.Equal };

		Assert.False( SearchQueryLogic.ValidatePropertyFilter( null, op, "1", "number" ).IsValid );
		Assert.False( SearchQueryLogic.ValidatePropertyFilter( prop, null, "1", "number" ).IsValid );
		Assert.False( SearchQueryLogic.ValidatePropertyFilter( prop, op, "abc", "number" ).IsValid );
		Assert.False( SearchQueryLogic.ValidatePropertyFilter( prop, op, "NaN", "number" ).IsValid );
		Assert.True( SearchQueryLogic.ValidatePropertyFilter( prop, op, "12.5", "number" ).IsValid );

		Assert.False( SearchQueryLogic.ValidatePropertyFilter( prop, op, "maybe", "yesno" ).IsValid );
		Assert.True( SearchQueryLogic.ValidatePropertyFilter( prop, op, "Yes", "yesno" ).IsValid );
		Assert.True( SearchQueryLogic.ValidatePropertyFilter( prop, op, "0", "yesno" ).IsValid );

		Assert.False( SearchQueryLogic.ValidatePropertyFilter( prop, op, "not-a-date", "date" ).IsValid );
		Assert.True( SearchQueryLogic.ValidatePropertyFilter( prop, op, "2026-12-03", "date" ).IsValid );

		Assert.True( SearchQueryLogic.TryParseMaxResults( "250", out int max ) );
		Assert.Equal( 250, max );
		Assert.False( SearchQueryLogic.TryParseMaxResults( "0", out _ ) );

		var active = new[] { new SearchPropertiesRow { ID = 7, Comparer = Operators.Equal, Value = "12.5" } };
		var localQuery = SearchQueryLogic.BuildQuery( "*.sldprt", "ilike", false, false, localOnly: true, 100, active );
		Assert.Empty( localQuery.Properties ); // local-only ignores remote property filters

		Assert.Equal( "Search failed: RPC timeout", SearchQueryLogic.FormatSearchStatusText( Result<List<SearchRow>>.Fail( "RPC timeout" ) ) );
		Assert.Equal( "No matching files found.", SearchQueryLogic.FormatSearchStatusText( Result<List<SearchRow>>.Success( [] ) ) );
		Assert.Equal( "1 file found", SearchQueryLogic.FormatSearchStatusText( Result<List<SearchRow>>.Success( [ new SearchRow { Name = "a" } ] ) ) );

		object lookupsA = new();
		object lookupsB = new();
		Assert.False( SearchQueryLogic.HasSessionOrLookupsChanged( "u1@db1", "U1@DB1", lookupsA, lookupsA ) );
		Assert.True( SearchQueryLogic.HasSessionOrLookupsChanged( "u1@db1", "u2@db1", lookupsA, lookupsA ) );
		Assert.True( SearchQueryLogic.HasSessionOrLookupsChanged( "u1@db1", "u1@db1", lookupsA, lookupsB ) );
	}

	[Fact]
	public void TreeBranchGeometry_ComputesTrunkActivationAndPassThroughSegments()
	{
		object root = new();
		object parentA = new();
		object parentB = new();
		object childSelected = new();

		var rowAncestors = new[]
		{
			new BranchAncestorNode( root, null, 0 ),
			new BranchAncestorNode( parentA, root, 0 ),
		};
		var selectedAncestors = new[]
		{
			new BranchAncestorNode( root, null, 0 ),
			new BranchAncestorNode( parentB, root, 2 ),
			new BranchAncestorNode( childSelected, parentB, 0 ),
		};

		Assert.True( TreeBranchGeometry.IsTrunkActive( rowAncestors, colDepth: 0, selectedAncestors ) );
		Assert.Equal( 1, TreeBranchGeometry.ComputeActiveTrunkMask( depth: 2, [ true ], rowAncestors, selectedAncestors ) );

		var output = new List<BranchRectSpec>();
		var input = new BranchRowGeometryInput(
			Depth: 2,
			SiblingIndex: 0,
			IsLastSibling: false,
			HasSubfolders: true,
			IsExpanded: true,
			AncestorContinuations: [ true ],
			RowHeight: 28,
			ContentStartX: 48,
			TopOffsetY: 0,
			BaseChevronCenterX: 14,
			IndentWidth: 16,
			IsSelected: false,
			IsSelectedAncestor: true );
		TreeBranchGeometry.ComputeSegments( in input, rowAncestors, selectedAncestors, output );

		// Expected: 1 pass-through vertical line + top stem + bottom stem + horizontal arm + expanded stub = 5 segments
		Assert.Equal( 5, output.Count );
		Assert.True( output[ 0 ].IsActive );
		Assert.Equal( 28, output[ 0 ].Height );
	}

	[Fact]
	public void EntrySelectionLogic_PlansShiftCtrlAndToggleSelectionsAccurately()
	{
		object[] items = [ "A", "B", "C", "D" ];
		var (shiftTarget, nextAnchor) = EntrySelectionLogic.ComputeExtendedSelection(
			items,
			currentSelected: [ "A" ],
			anchorIndex: 1,
			clickedIndex: 3,
			clickedItem: "D",
			ctrl: false,
			shift: true );
		Assert.Equal( 1, nextAnchor );
		Assert.Equal( [ "B", "C", "D" ], shiftTarget );

		var justAdded = new HashSet<object> { "C" };
		var (ctrlShiftTarget, _) = EntrySelectionLogic.ComputeExtendedSelection(
			items,
			currentSelected: [ "A" ],
			anchorIndex: 1,
			clickedIndex: 2,
			clickedItem: "C",
			ctrl: true,
			shift: false,
			justAddedByControl: justAdded );
		Assert.Equal( [ "A", "C" ], ctrlShiftTarget );

		var (removed, changed, wasBefore) = EntrySelectionLogic.ComputeToggleSelection( [ "A", "B" ], "B" );
		Assert.True( changed );
		Assert.True( wasBefore );
		Assert.Equal( [ "A" ], removed );

		Assert.True( EntrySelectionLogic.SelectionMatches( [ "A", "B" ], [ "B", "A" ] ) );
		Assert.False( EntrySelectionLogic.SelectionMatches( [ "A" ], [ "B" ] ) );
		Assert.False( EntrySelectionLogic.SelectionMatches( [ "A", "B" ], [ "A", "A" ] ) );
		Assert.False( EntrySelectionLogic.SelectionMatches( [ "A", "A" ], [ "A", "B" ] ) );
		Assert.True( EntrySelectionLogic.SelectionMatches( [ "A", "A", "B" ], [ "B", "A", "A" ] ) );
	}
}
