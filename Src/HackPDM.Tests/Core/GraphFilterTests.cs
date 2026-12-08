namespace HackPDM.Tests.Core;

public class GraphFilterTests
{
	private static GraphNode Node( int id ) => GraphTestKit.Node( id, name: $"f{id:D2}.sldprt" );

	// trunk from 1 is 1-3-7-9-10; branches 2->(5->8, 6) and 4 hang off root 1
	private static DependencyGraph Tree() => GraphTestKit.Graph(
		[ 1 ],
		[ ( 1, 2 ), ( 1, 3 ), ( 1, 4 ), ( 2, 5 ), ( 2, 6 ), ( 3, 7 ), ( 5, 8 ), ( 7, 9 ), ( 9, 10 ) ],
		[ .. Enumerable.Range( 1, 10 ).Select( Node ) ] );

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
		=> Assert.Equal( [ 1, 2, 5, 8 ], Ids( GraphFilter.Limit( Tree(), GraphDirection.Children, new GraphLimits { MaxBreadth = 1 } ) ) );

	[Fact]
	public void Breadth_HidesExtraLinksToFilesShownElsewhere()
	{
		DependencyGraph g = GraphTestKit.Graph( [ 1 ], [ ( 1, 2 ), ( 1, 3 ), ( 2, 3 ) ], Node( 1 ), Node( 2 ), Node( 3 ) );
		DependencyGraph r = GraphFilter.Limit( g, GraphDirection.Children, new GraphLimits { MaxBreadth = 1 } );
		Assert.Equal( [ 1, 2, 3 ], Ids( r ) );
		Assert.DoesNotContain( new GraphEdge( 1, 3 ), r.Edges );
	}

	[Theory]
	[InlineData( 1, new[] { 1, 2, 3, 4, 7, 9, 10 } )]
	[InlineData( 2, new[] { 1, 2, 3, 4, 5, 6, 7, 9, 10 } )]
	public void BranchLimit_TrimsNonTrunkSubtrees( int maxBranchDepth, int[] expectedIds )
		=> Assert.Equal(
			expectedIds,
			Ids( GraphFilter.Limit( Tree(), GraphDirection.Children, new GraphLimits { MaxBranchDepth = maxBranchDepth } ) ) );

	[Fact]
	public void Parents_WalksUpward()
		=> Assert.Equal(
			[ 7, 9, 10 ],
			Ids( GraphFilter.Limit( Tree() with { Roots = [ 10 ] }, GraphDirection.Parents, new GraphLimits { MaxDepth = 2 } ) ) );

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
		DependencyGraph g = GraphTestKit.Graph( [ 1 ], [ ( 1, 2 ), ( 1, 3 ), ( 2, 4 ), ( 3, 4 ), ( 1, 5 ) ] );
		Assert.Equal( [ 1, 2, 3, 4 ], Ids( GraphFilter.PathsTo( g, GraphDirection.Children, [ 4 ] ) ) );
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
		DependencyGraph g = GraphTestKit.Graph( [ 1 ], [ ( 0, 1 ), ( 1, 2 ), ( 2, 3 ) ] );
		Assert.Equal( [ 0, 1, 2 ], Ids( GraphFilter.Limit( g, GraphDirection.Both, new GraphLimits { MaxDepth = 1 } ) ) );
	}

	[Fact]
	public void Both_SharedDescendantAndAncestorWithCycles_AppliesBothSidesIndependently()
	{
		DependencyGraph g = GraphTestKit.Graph( [ 10 ], [ ( 0, 1 ), ( 1, 10 ), ( 10, 20 ), ( 20, 30 ), ( 30, 10 ) ] );
		FilteredGraph limited = GraphFilter.Apply( g, GraphDirection.Both, new GraphLimits { MaxDepth = 1 } );
		Assert.Equal( [ 1, 10, 20, 30 ], Ids( limited.Graph ) );
		Assert.Equal( 1, limited.HiddenNodes );
		Assert.Equal( [ 10, 20, 30 ], Ids( GraphFilter.PathsTo( g, GraphDirection.Both, [ 30 ] ) ) );
	}
}
