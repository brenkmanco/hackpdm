using HackPDM.Core.Graph;

namespace HackPDM.Tests.Core;

public class GraphFilterTests
{
	private static GraphNode Node( int id ) => GraphTestKit.Node( id, name: $"f{id:D2}.sldprt" );

	// trunk from 1 is 1-3-7-9-10; branches 2->(5->8, 6) and 4 hang off root 1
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
		=> Assert.Equal( [ 1, 2, 5, 8 ], Ids( GraphFilter.Limit( Tree(), GraphDirection.Children, new GraphLimits { MaxBreadth = 1 } ) ) );

	[Fact]
	public void Breadth_HidesExtraLinksToFilesShownElsewhere()
	{
		DependencyGraph g = new( [ 1 ], [ Node( 1 ), Node( 2 ), Node( 3 ) ], [ new( 1, 2 ), new( 1, 3 ), new( 2, 3 ) ], false );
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
		DependencyGraph g = new( [ 1 ], [ Node( 1 ), Node( 2 ), Node( 3 ), Node( 4 ), Node( 5 ) ],
			[ new( 1, 2 ), new( 1, 3 ), new( 2, 4 ), new( 3, 4 ), new( 1, 5 ) ], false );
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
		DependencyGraph g = new( [ 1 ], [ Node( 0 ), Node( 1 ), Node( 2 ), Node( 3 ) ], [ new( 0, 1 ), new( 1, 2 ), new( 2, 3 ) ], false );
		Assert.Equal( [ 0, 1, 2 ], Ids( GraphFilter.Limit( g, GraphDirection.Both, new GraphLimits { MaxDepth = 1 } ) ) );
	}

	[Fact]
	public void Both_SharedDescendantAndAncestorWithCycles_AppliesBothSidesIndependently()
	{
		DependencyGraph g = new(
			[ 10 ],
			[ Node( 0 ), Node( 1 ), Node( 10 ), Node( 20 ), Node( 30 ) ],
			[ new( 0, 1 ), new( 1, 10 ), new( 10, 20 ), new( 20, 30 ), new( 30, 10 ) ],
			false );
		FilteredGraph limited = GraphFilter.Apply( g, GraphDirection.Both, new GraphLimits { MaxDepth = 1 } );
		Assert.Equal( [ 1, 10, 20, 30 ], Ids( limited.Graph ) );
		Assert.Equal( 1, limited.HiddenNodes );
		Assert.Equal( [ 10, 20, 30 ], Ids( GraphFilter.PathsTo( g, GraphDirection.Both, [ 30 ] ) ) );
	}
}
