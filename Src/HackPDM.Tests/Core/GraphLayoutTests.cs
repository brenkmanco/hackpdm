namespace HackPDM.Tests.Core;

internal static class GraphTestKit
{
	public static TheoryData<PaletteName> PaletteNames => [ .. Enum.GetValues<PaletteName>() ];
	public static TheoryData<FormName> FormNames => [ .. Enum.GetValues<FormName>() ];

	public static GraphNode Node( int id, long size = 1000, string? name = null )
		=> new( id, name ?? $"f{id}.sldprt", "sldprt", size, "", id * 10, false, false, $@"root\{name ?? $"f{id}.sldprt"}" );

	public static DependencyGraph Graph( int[] roots, (int From, int To)[] edges, params GraphNode[] customNodes )
	{
		Dictionary<int, GraphNode> byId = customNodes.ToDictionary( n => n.Id );
		foreach( int id in roots.Concat( edges.SelectMany( e => new[] { e.From, e.To } ) ) )
			byId.TryAdd( id, Node( id ) );
		return new( roots, [ .. byId.Values ], [ .. edges.Select( e => new GraphEdge( e.From, e.To ) ) ], false );
	}

	public static double CenterX( NodeBox b ) => b.X + b.Width / 2;
	public static double CenterY( NodeBox b ) => b.Y + b.Height / 2;

	public static void AssertContrast( string prefix, params (uint Fg, uint Bg, double Min, string What)[] checks )
	{
		foreach( var (fg, bg, min, what) in checks )
			Assert.True( ThemePresets.Contrast( fg, bg ) >= min, prefix.Length > 0 ? $"{prefix}: {what}" : what );
	}

	public static void AssertNoOverlaps( GraphLayoutResult r, bool checkBounds = false )
	{
		for( int i = 0; i < r.Nodes.Count; i++ )
		{
			NodeBox a = r.Nodes[ i ];
			if( checkBounds )
			{
				Assert.True( a.X >= 0 );
				Assert.True( a.Y >= 0 );
				Assert.True( a.X + a.Width <= r.Width );
				Assert.True( a.Y + a.Height <= r.Height );
			}
			for( int j = i + 1; j < r.Nodes.Count; j++ )
			{
				NodeBox b = r.Nodes[ j ];
				Assert.False( a.X < b.X + b.Width && b.X < a.X + a.Width && a.Y < b.Y + b.Height && b.Y < a.Y + a.Height,
					$"{a.Node.Id} overlaps {b.Node.Id}" );
			}
		}
	}
}

public class GraphLayoutTests
{
	private const int Top = 1, Sub = 2, Bolt = 3, Plate = 4, Other = 5;

	private static GraphNode Node( int id, long size = 1000 ) => GraphTestKit.Node( id, size );
	private static DependencyGraph Assembly( params int[] roots )
		=> GraphTestKit.Graph( roots, [ ( Top, Sub ), ( Top, Bolt ), ( Sub, Bolt ), ( Sub, Plate ), ( Other, Plate ) ] );
	private static DependencyGraph FourNodeAssembly( params int[] roots )
		=> GraphTestKit.Graph( roots, [ ( Top, Sub ), ( Top, Bolt ), ( Sub, Bolt ), ( Sub, Plate ) ] );

	private static void AssertLayers( GraphLayoutResult r, params (int Id, int Layer)[] expected )
	{
		foreach( var (id, layer) in expected )
			Assert.Equal( layer, r.Find( id )!.Layer );
	}

	[Fact]
	public void Children_RootLeft_PartAfterItsSubAssembly()
	{
		GraphLayoutResult r = GraphLayout.Arrange( FourNodeAssembly( Top ), GraphDirection.Children );
		AssertLayers( r, ( Top, 0 ), ( Sub, 1 ), ( Bolt, 2 ), ( Plate, 2 ) );
		Assert.True( r.Find( Top )!.IsRoot );
		Assert.All( r.Nodes.Where( n => n.Node.Id != Top ), n => Assert.True( n.X > r.Find( Top )!.X ) );
	}

	[Fact]
	public void Parents_RootRight()
	{
		GraphLayoutResult r = GraphLayout.Arrange( Assembly( Plate ), GraphDirection.Parents );
		AssertLayers( r, ( Plate, 0 ), ( Sub, -1 ), ( Other, -1 ), ( Top, -2 ), ( Bolt, 0 ) );
		double rootX = r.Find( Plate )!.X;
		Assert.All( r.Nodes.Where( n => n.Node.Id is not ( Plate or Bolt ) ), n => Assert.True( n.X < rootX ) );
	}

	[Fact]
	public void Both_RootInTheMiddle()
	{
		DependencyGraph graph = GraphTestKit.Graph( [ Sub ], [ ( Top, Sub ), ( Sub, Bolt ), ( Sub, Plate ) ] );
		GraphLayoutResult r = GraphLayout.Arrange( graph, GraphDirection.Both );
		AssertLayers( r, ( Top, -1 ), ( Sub, 0 ), ( Bolt, 1 ) );
		Assert.True( r.Find( Top )!.X < r.Find( Sub )!.X );
		Assert.True( r.Find( Sub )!.X < r.Find( Bolt )!.X );
	}

	[Fact]
	public void SeveralRoots_ShareTheFirstColumn()
	{
		GraphLayoutResult r = GraphLayout.Arrange( Assembly( Top, Other ), GraphDirection.Children );
		AssertLayers( r, ( Top, 0 ), ( Other, 0 ) );
		Assert.Equal( GraphTestKit.CenterX( r.Find( Top )! ), GraphTestKit.CenterX( r.Find( Other )! ), 3 );
	}

	[Fact]
	public void Links_RunFromParentOutputToChildInput()
	{
		GraphLayoutResult r = GraphLayout.Arrange( Assembly( Top ), GraphDirection.Children );
		foreach( EdgeRoute e in r.Edges )
		{
			Assert.Equal( r.Find( e.Edge.Parent )!.OutPort, ( e.FromX, e.FromY ) );
			Assert.Equal( r.Find( e.Edge.Child )!.InPort, ( e.ToX, e.ToY ) );
			Assert.True( e.FromX < e.ToX );
		}
	}

	[Fact]
	public void Boxes_GrowWithFileSize_AndDoNotOverlap()
	{
		Assert.Equal( 0, GraphLayout.SizeFactor( 0 ) );
		Assert.Equal( 0, GraphLayout.SizeFactor( 10_000 ) );
		Assert.Equal( 0.5, GraphLayout.SizeFactor( 1_000_000 ), 3 );
		Assert.Equal( 1, GraphLayout.SizeFactor( 100_000_000 ) );
		Assert.Equal( 1, GraphLayout.SizeFactor( long.MaxValue ) );

		DependencyGraph graph = GraphTestKit.Graph( [ 1 ], [ ( 1, 2 ), ( 1, 3 ), ( 1, 4 ) ],
			Node( 1 ), Node( 2, 50_000_000 ), Node( 3, 5 ), Node( 4, 200_000 ) );
		GraphLayoutResult r = GraphLayout.Arrange( graph, GraphDirection.Children );
		Assert.True( r.Find( 2 )!.Width > r.Find( 4 )!.Width );
		Assert.True( r.Find( 4 )!.Width > r.Find( 3 )!.Width );
		Assert.True( r.Find( 2 )!.Height > r.Find( 3 )!.Height );
		GraphTestKit.AssertNoOverlaps( r, checkBounds: true );
	}

	[Fact]
	public void Cycles_AndStrayEdges_DoNotHang()
	{
		DependencyGraph graph = new( [ 1 ], [ Node( 1 ), Node( 2 ), Node( 3 ) ],
			[ new( 1, 2 ), new( 2, 3 ), new( 3, 2 ), new( 2, 2 ), new( 3, 99 ) ], false );
		GraphLayoutResult r = GraphLayout.Arrange( graph, GraphDirection.Children );
		Assert.Equal( 3, r.Nodes.Count );
		Assert.Equal( 3, r.Edges.Count );
	}

	[Fact]
	public void Empty_GraphHasNothing()
	{
		GraphLayoutResult r = GraphLayout.Arrange( DependencyGraph.Empty, GraphDirection.Both );
		Assert.Empty( r.Nodes );
		Assert.Equal( 0, r.Width );
	}

	[Fact]
	public void SingleFile_WithoutDependencies()
	{
		GraphLayoutResult r = GraphLayout.Arrange( GraphTestKit.Graph( [ 7 ], [] ), GraphDirection.Children );
		Assert.True( Assert.Single( r.Nodes ).IsRoot );
	}

	[Fact]
	public void DependentMultiRoots_RelaxIntoProperDagLayers()
	{
		GraphLayoutResult r = GraphLayout.Arrange( FourNodeAssembly( Top, Sub, Bolt, Plate ), GraphDirection.Children );
		AssertLayers( r, ( Top, 0 ), ( Sub, 1 ), ( Bolt, 2 ), ( Plate, 2 ) );
		Assert.All( r.Nodes, b => Assert.True( b.IsRoot ) );
		Assert.All( r.Edges, e => Assert.True( e.FromX < e.ToX ) );
	}

	[Fact]
	public void Cycle_StaysAtShallowDepthInsteadOfPumpingToNodeCount()
	{
		(int, int)[] edges = [ ( 1, 2 ), ( 2, 3 ), ( 3, 2 ), .. Enumerable.Range( 4, 17 ).Select( id => ( 1, id ) ) ];
		GraphLayoutResult r = GraphLayout.Arrange( GraphTestKit.Graph( [ 1 ], edges ), GraphDirection.Children );
		AssertLayers( r, ( 1, 0 ), ( 2, 1 ), ( 3, 2 ) );
	}

	[Theory]
	[InlineData( -1 )]
	[InlineData( 0 )]
	public void LongEdge_RoutesAroundIntermediateBoxes_WithOrWithoutDummyBudget( int maxDummyNodes )
	{
		GraphLayoutResult r = maxDummyNodes < 0
			? GraphLayout.Arrange( FourNodeAssembly( Top ), GraphDirection.Children )
			: GraphLayout.Arrange( FourNodeAssembly( Top ), GraphDirection.Children, LayoutOptions.Default, maxDummyNodes );

		EdgeRoute longRoute = r.Edges.Single( e => e.Edge.Parent == Top && e.Edge.Child == Bolt );
		NodeBox subBox = r.Find( Sub )!;
		Assert.NotEmpty( longRoute.BendPoints );
		Assert.All( longRoute.BendPoints, bp =>
			Assert.True( bp.Y < subBox.Y || bp.Y > subBox.Y + subBox.Height,
				$"Long edge bend point Y={bp.Y} intersects Sub box [{subBox.Y}, {subBox.Y + subBox.Height}]" ) );
	}

	[Fact]
	public void AsymmetricSubtrees_AlignParentsWithOwnChildrenAndSeparateComponents()
	{
		(int, int)[] edges =
			[ ( 1, 2 ), ( 1, 3 ), ( 3, 20 ), ( 100, 101 ), .. Enumerable.Range( 10, 8 ).Select( id => ( 2, id ) ) ];
		GraphLayoutResult r = GraphLayout.Arrange( GraphTestKit.Graph( [ 1, 100 ], edges ), GraphDirection.Children );

		Assert.Equal( GraphTestKit.CenterY( r.Find( 100 )! ), GraphTestKit.CenterY( r.Find( 101 )! ), 3 );
		Assert.Equal( GraphTestKit.CenterY( r.Find( 3 )! ), GraphTestKit.CenterY( r.Find( 20 )! ), 3 );

		double comp1MaxY = r.Nodes.Where( n => n.Node.Id < 100 ).Max( n => n.Y + n.Height );
		double comp2MinY = r.Nodes.Where( n => n.Node.Id >= 100 ).Min( n => n.Y );
		Assert.True( comp1MaxY < comp2MinY, $"Components interleaved: comp1MaxY={comp1MaxY}, comp2MinY={comp2MinY}" );
		Assert.Equal( GraphTestKit.CenterX( r.Find( 1 )! ), GraphTestKit.CenterX( r.Find( 100 )! ), 3 );
	}

	[Fact]
	public void Deterministic_AndNoOverlapsOnLargerDag()
	{
		List<GraphNode> nodes = [ .. Enumerable.Range( 1, 120 ).Select( id => Node( id, ( id % 7 + 1 ) * 500_000L ) ) ];
		List<GraphEdge> edges = [ .. Enumerable.Range( 2, 14 ).Select( i => new GraphEdge( 1, i ) ) ];
		for( int i = 16; i <= 120; i++ )
		{
			edges.Add( i <= 60 ? new( 2 + ( i % 14 ), i ) : new( 16 + ( i % 45 ), i ) );
			if( i <= 60 && i % 5 == 0 )
				edges.Add( new( 1, i ) );
			else if( i > 60 && i % 6 == 0 )
				edges.Add( new( 2 + ( i % 14 ), i ) );
		}

		DependencyGraph graph = new( [ 1 ], nodes, edges, false );
		GraphLayoutResult r1 = GraphLayout.Arrange( graph, GraphDirection.Children );
		Assert.Equal( r1.Nodes, GraphLayout.Arrange( graph, GraphDirection.Children ).Nodes );
		GraphTestKit.AssertNoOverlaps( r1, checkBounds: true );
	}

	[Fact]
	public void BackEdge_InMixedWidthColumn_ClearsWidestBoxAndRespectsSmallMargin()
	{
		DependencyGraph graph = GraphTestKit.Graph( [ 1, 4 ], [ ( 1, 2 ), ( 1, 4 ), ( 4, 1 ) ],
			Node( 1, 100 ), Node( 2, 100 ), Node( 4, 100_000_000 ) );
		GraphLayoutResult r = GraphLayout.Arrange( graph, GraphDirection.Children, new LayoutOptions { Margin = 5, ColumnGap = 120 } );

		NodeBox tiny = r.Find( 1 )!;
		NodeBox huge = r.Find( 4 )!;
		double colLeft = Math.Min( tiny.X, huge.X );
		double colRight = Math.Max( tiny.X + tiny.Width, huge.X + huge.Width );
		EdgeRoute back = r.Edges.Single( e => e.Edge.Parent == 4 && e.Edge.Child == 1 );
		Assert.NotEmpty( back.BendPoints );
		Assert.All( back.BendPoints, bp =>
		{
			Assert.True( bp.X >= 0 && bp.Y >= 0, $"Negative bend point ({bp.X}, {bp.Y})" );
			Assert.True( bp.X > colRight || bp.X < colLeft, $"Bend point X={bp.X} cuts into column [{colLeft}, {colRight}]" );
		} );
	}

	[Fact]
	public void Both_AsymmetricChain_CentersLayerZeroRootBetweenParentAndChildren()
	{
		DependencyGraph graph = GraphTestKit.Graph( [ 1 ], [ ( 10, 1 ), ( 1, 2 ), ( 2, 3 ), ( 3, 4 ), ( 1, 5 ), ( 1, 6 ) ] );
		GraphLayoutResult r = GraphLayout.Arrange( graph, GraphDirection.Both );
		AssertLayers( r, ( 10, -1 ), ( 1, 0 ), ( 4, 3 ) );
		GraphTestKit.AssertNoOverlaps( r, checkBounds: true );
	}

	[Fact]
	public void Both_MultiRootWithSharedDescendantAncestorAndCycle_PreservesAllNodesAndEdges()
	{
		DependencyGraph graph = GraphTestKit.Graph( [ 10, 20 ], [ ( 5, 10 ), ( 5, 20 ), ( 10, 20 ), ( 20, 30 ), ( 30, 10 ) ] );
		GraphLayoutResult r = GraphLayout.Arrange( graph, GraphDirection.Both );
		Assert.Equal( 4, r.Nodes.Count );
		Assert.Equal( 5, r.Edges.Count );
		AssertLayers( r, ( 5, -1 ), ( 10, 0 ), ( 20, 1 ), ( 30, 2 ) );
		GraphTestKit.AssertNoOverlaps( r );
	}
}
