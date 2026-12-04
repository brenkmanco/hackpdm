using System.Linq;

using HackPDM.Core.Graph;

using Xunit;

namespace HackPDM.Tests.Core;

public class GraphFilterTests
{
	private static GraphNode Node( int id ) => new( id, $"f{id:D2}.sldprt", "sldprt", 1000, "", id * 10, false, false, $@"root\f{id:D2}.sldprt" );

	//            1 (root)
	//         /  |   \
	//        2   3    4
	//       / \  |
	//      5   6 7
	//      |     |
	//      8     9
	//            |
	//            10
	// trunk from 1 is 1-3-7-9-10 (the tallest chain); 2 and 4 hang off it
	private static DependencyGraph Tree() => new(
		[ 1 ],
		[ .. Enumerable.Range( 1, 10 ).Select( Node ) ],
		[ new( 1, 2 ), new( 1, 3 ), new( 1, 4 ), new( 2, 5 ), new( 2, 6 ), new( 3, 7 ), new( 5, 8 ), new( 7, 9 ), new( 9, 10 ) ],
		false );

	private static int[] Ids( DependencyGraph g ) => [ .. g.Nodes.Select( n => n.Id ).Order() ];

	[Fact]
	public void NoLimits_ReturnsSameGraph()
	{
		DependencyGraph g = Tree();
		FilteredGraph r = GraphFilter.Apply( g, GraphDirection.Children, GraphLimits.None );
		Assert.Same( g, r.Graph );
		Assert.Equal( 0, r.HiddenNodes );
	}

	[Fact]
	public void Depth_KeepsFilesWithinSteps()
	{
		FilteredGraph r = GraphFilter.Apply( Tree(), GraphDirection.Children, new GraphLimits { MaxDepth = 2 } );
		Assert.Equal( [ 1, 2, 3, 4, 5, 6, 7 ], Ids( r.Graph ) );
		Assert.Equal( 3, r.HiddenNodes );
		Assert.All( r.Graph.Edges, e => Assert.True( e.Child <= 7 ) );
	}

	[Fact]
	public void Breadth_KeepsFirstChildrenByName()
	{
		DependencyGraph r = GraphFilter.Limit( Tree(), GraphDirection.Children, new GraphLimits { MaxBreadth = 1 } );
		// 1 -> 2 (first by name) -> 5 -> 8
		Assert.Equal( [ 1, 2, 5, 8 ], Ids( r ) );
	}

	[Fact]
	public void Breadth_HidesExtraLinksToFilesShownElsewhere()
	{
		// 1 -> 2, 1 -> 3, 2 -> 3: with breadth 1, 1 shows only 2, and 3 appears through 2
		DependencyGraph g = new( [ 1 ], [ Node( 1 ), Node( 2 ), Node( 3 ) ], [ new( 1, 2 ), new( 1, 3 ), new( 2, 3 ) ], false );
		DependencyGraph r = GraphFilter.Limit( g, GraphDirection.Children, new GraphLimits { MaxBreadth = 1 } );
		Assert.Equal( [ 1, 2, 3 ], Ids( r ) );
		Assert.DoesNotContain( new GraphEdge( 1, 3 ), r.Edges );
	}

	[Fact]
	public void BranchLimitOne_TrunkWithNubs()
	{
		DependencyGraph r = GraphFilter.Limit( Tree(), GraphDirection.Children, new GraphLimits { MaxBranchDepth = 1 } );
		// trunk 1-3-7-9-10, nubs 2 and 4 off the root; 2's own children are a second level and are cut
		Assert.Equal( [ 1, 2, 3, 4, 7, 9, 10 ], Ids( r ) );
	}

	[Fact]
	public void BranchLimitTwo_NubsGrowOneStep()
	{
		DependencyGraph r = GraphFilter.Limit( Tree(), GraphDirection.Children, new GraphLimits { MaxBranchDepth = 2 } );
		Assert.Equal( [ 1, 2, 3, 4, 5, 6, 7, 9, 10 ], Ids( r ) );
	}

	[Fact]
	public void Parents_WalksUpward()
	{
		// reverse the tree: 10 is used by 9, ... ; selecting 10 and walking parents
		DependencyGraph g = Tree() with { Roots = [ 10 ] };
		DependencyGraph r = GraphFilter.Limit( g, GraphDirection.Parents, new GraphLimits { MaxDepth = 2 } );
		Assert.Equal( [ 7, 9, 10 ], Ids( r ) );
	}

	[Fact]
	public void PathsTo_KeepsOnlyChainsToTargets()
	{
		DependencyGraph r = GraphFilter.PathsTo( Tree(), GraphDirection.Children, [ 8, 4 ] );
		Assert.Equal( [ 1, 2, 4, 5, 8 ], Ids( r ) );
		Assert.Equal( 4, r.Edges.Count );
	}

	[Fact]
	public void PathsTo_DiamondKeepsBothRoutes()
	{
		DependencyGraph g = new( [ 1 ], [ Node( 1 ), Node( 2 ), Node( 3 ), Node( 4 ), Node( 5 ) ],
			[ new( 1, 2 ), new( 1, 3 ), new( 2, 4 ), new( 3, 4 ), new( 1, 5 ) ], false );
		DependencyGraph r = GraphFilter.PathsTo( g, GraphDirection.Children, [ 4 ] );
		Assert.Equal( [ 1, 2, 3, 4 ], Ids( r ) );
	}

	[Fact]
	public void PathsTo_UnknownTargets_Unchanged()
	{
		DependencyGraph g = Tree();
		Assert.Same( g, GraphFilter.PathsTo( g, GraphDirection.Children, [ 99 ] ) );
	}

	[Fact]
	public void Both_LimitsEachSide()
	{
		// 0 uses 1 (root) which uses 2 which uses 3
		DependencyGraph g = new( [ 1 ], [ Node( 0 ), Node( 1 ), Node( 2 ), Node( 3 ) ], [ new( 0, 1 ), new( 1, 2 ), new( 2, 3 ) ], false );
		DependencyGraph r = GraphFilter.Limit( g, GraphDirection.Both, new GraphLimits { MaxDepth = 1 } );
		Assert.Equal( [ 0, 1, 2 ], Ids( r ) );
	}

	[Fact]
	public void Both_SharedDescendantAndAncestorWithCycles_AppliesBothSidesIndependently()
	{
		// S7-18: 10 (root) has parent 1, child 20 -> 30, plus cycle 30 -> 10, and parent-side 1 <- 0
		DependencyGraph g = new(
			[ 10 ],
			[ Node( 0 ), Node( 1 ), Node( 10 ), Node( 20 ), Node( 30 ) ],
			[ new( 0, 1 ), new( 1, 10 ), new( 10, 20 ), new( 20, 30 ), new( 30, 10 ) ],
			false );
		FilteredGraph limited = GraphFilter.Apply( g, GraphDirection.Both, new GraphLimits { MaxDepth = 1 } );
		Assert.Equal( [ 1, 10, 20, 30 ], Ids( limited.Graph ) );
		Assert.Equal( 1, limited.HiddenNodes );

		DependencyGraph toLeaf = GraphFilter.PathsTo( g, GraphDirection.Both, [ 30 ] );
		Assert.Equal( [ 10, 20, 30 ], Ids( toLeaf ) );
	}
}
