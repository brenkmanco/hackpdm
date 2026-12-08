namespace HackPDM.Core.Graph;

/// <summary>
/// Lays a dependency graph out in columns using a Sugiyama-style pipeline:
/// <list type="number">
/// <item>Deterministic DFS cycle breaking and longest-path layering (with dependent multi-root relaxation).</item>
/// <item>Weakly connected component separation with a shared global column X grid.</item>
/// <item>Dummy-node insertion for long-span edges so multi-column links route through clean corridors.</item>
/// <item>DFS initial ordering + weighted median/barycenter + adjacent transpose crossing minimization.</item>
/// <item>Variable-height 4-direction Brandes–Köpf vertical alignment with DAG block compaction and hub centering.</item>
/// <item>Waypoint routing for multi-layer forward links and cycle back-edges.</item>
/// </list>
/// </summary>
public static class GraphLayout
{
	private const int MaxDummyNodes = 10_000;

	/// <summary>How big a file's box is, from 0 (10 KB or less) to 1 (100 MB or more), on a log scale.</summary>
	public static double SizeFactor( long bytes ) => Math.Clamp( ( Math.Log10( Math.Max( bytes, 1 ) ) - 4 ) / 4, 0, 1 );

	/// <summary>The box size for a file of <paramref name="bytes"/>.</summary>
	public static (double Width, double Height) BoxSize( long bytes, LayoutOptions? options = null )
	{
		options ??= LayoutOptions.Default;
		double t = SizeFactor( bytes );
		return (options.MinWidth + ( options.MaxWidth - options.MinWidth ) * t, options.MinHeight + ( options.MaxHeight - options.MinHeight ) * t);
	}

	/// <summary>Lays <paramref name="graph"/> out for <paramref name="direction"/>.</summary>
	/// <param name="graph">The graph; edges to files not in <see cref="DependencyGraph.Nodes"/> are ignored.</param>
	/// <param name="direction">Which side of the selected files the other files go.</param>
	/// <param name="options">Spacing and sizes; the defaults when null.</param>
	/// <returns>The boxes and links; empty for an empty graph.</returns>
	public static GraphLayoutResult Arrange( DependencyGraph graph, GraphDirection direction, LayoutOptions? options = null )
		=> Arrange( graph, direction, options, MaxDummyNodes );

	internal static GraphLayoutResult Arrange( DependencyGraph graph, GraphDirection direction, LayoutOptions? options, int maxDummyNodes )
	{
		options ??= LayoutOptions.Default;
		Dictionary<int, GraphNode> nodes = graph.Nodes.DistinctBy( n => n.Id ).ToDictionary( n => n.Id );
		if( nodes.Count == 0 )
			return GraphLayoutResult.Empty;

		List<GraphEdge> edges =
		[
			.. graph.Edges
				.Where( e => e.Parent != e.Child && nodes.ContainsKey( e.Parent ) && nodes.ContainsKey( e.Child ) )
				.Distinct()
				.OrderBy( e => e.Parent )
				.ThenBy( e => e.Child ),
		];
		ILookup<int, int> childrenOf = edges.ToLookup( e => e.Parent, e => e.Child );
		ILookup<int, int> parentsOf = edges.ToLookup( e => e.Child, e => e.Parent );
		List<int> roots = [ .. graph.Roots.Where( nodes.ContainsKey ).Distinct() ];
		HashSet<int> rootSet = [ .. roots ];
		Dictionary<int, int> rootOrder = roots.Select( ( id, idx ) => (id, idx) ).ToDictionary( p => p.id, p => p.idx );

		// Stage 1: Cycle-safe longest-path layer assignment and shared global column X grid
		Dictionary<int, int> layer = GraphLayerAssigner.AssignLayers( nodes, roots, rootSet, childrenOf, parentsOf, direction );
		Dictionary<int, (double Width, double Height)> sizes = nodes.ToDictionary( p => p.Key, p => BoxSize( p.Value.Size, options ) );
		(Dictionary<int, int> layerToCol, double[] colLeft, double[] colRight, double[] colWidth, double baseWidth) =
			BuildColumnGrid( layer, sizes, options );
		LayoutContext ctx = new(
			nodes, sizes, layer, layerToCol, colLeft, colRight, colWidth, rootSet, rootOrder, direction, options, maxDummyNodes );

		// Stage 2: Weakly connected components (multi-node components first, singletons grouped cleanly)
		List<List<int>> components = GraphLayerAssigner.PartitionComponents( nodes, edges, rootOrder );
		List<GraphEdge>?[] compEdgeBuckets = BucketEdgesByComponent( components, edges, nodes.Count );

		List<NodeBox> allBoxes = new( nodes.Count );
		Dictionary<int, NodeBox> boxesById = new( nodes.Count );
		List<EdgeRoute> allRoutes = new( edges.Count );

		double cursorY = options.Margin;
		double maxX = baseWidth;
		double maxY = options.Margin;
		double componentGap = Math.Max( options.RowGap * 2.0, 48.0 );
		bool prevWasSingleton = false;

		for( int compIndex = 0; compIndex < components.Count; compIndex++ )
		{
			List<int> compNodes = components[ compIndex ];
			bool isSingleton = compNodes.Count == 1;
			if( compIndex > 0 )
				cursorY += isSingleton && prevWasSingleton ? options.RowGap : componentGap;
			prevWasSingleton = isSingleton;

			if( isSingleton )
			{
				int id = compNodes[ 0 ];
				NodeBox box = CreateBox( id, ctx.LayerToCol[ ctx.Layer[ id ] ], cursorY, ctx );
				allBoxes.Add( box );
				boxesById[ id ] = box;
				cursorY += box.Height;
				maxX = Math.Max( maxX, box.X + box.Width + options.Margin );
				maxY = Math.Max( maxY, box.Y + box.Height + options.Margin );
				continue;
			}

			// Stages 3-6 for this component
			(List<NodeBox> compBoxes, List<EdgeRoute> compRoutes, double compHeight, double compMaxX, double compMaxY) =
				LayoutComponent( compNodes, compEdgeBuckets[ compIndex ] ?? [], ctx, cursorY );

			foreach( NodeBox box in compBoxes )
			{
				allBoxes.Add( box );
				boxesById[ box.Node.Id ] = box;
			}
			allRoutes.AddRange( compRoutes );
			cursorY += compHeight;
			maxX = Math.Max( maxX, compMaxX + options.Margin );
			maxY = Math.Max( maxY, compMaxY + options.Margin );
		}

		return new GraphLayoutResult( allBoxes, allRoutes, maxX, Math.Max( cursorY + options.Margin, maxY ), boxesById );
	}

	private static (Dictionary<int, int> LayerToCol, double[] Left, double[] Right, double[] Width, double BaseWidth)
		BuildColumnGrid( Dictionary<int, int> layer, Dictionary<int, (double Width, double Height)> sizes, LayoutOptions options )
	{
		List<int> distinctLayers = [ .. layer.Values.Distinct().Order() ];
		Dictionary<int, int> layerToCol = distinctLayers.Select( ( l, idx ) => (l, idx) ).ToDictionary( p => p.l, p => p.idx );
		int colCount = distinctLayers.Count;

		double[] colWidth = new double[ colCount ];
		foreach( (int id, int l) in layer )
		{
			int c = layerToCol[ l ];
			colWidth[ c ] = Math.Max( colWidth[ c ], sizes[ id ].Width );
		}

		double[] colLeft = new double[ colCount ];
		double[] colRight = new double[ colCount ];
		double curX = options.Margin;
		for( int c = 0; c < colCount; c++ )
		{
			colLeft[ c ] = curX;
			colRight[ c ] = curX + colWidth[ c ];
			curX += colWidth[ c ] + options.ColumnGap;
		}
		return (layerToCol, colLeft, colRight, colWidth, curX - options.ColumnGap + options.Margin);
	}

	private static List<GraphEdge>?[] BucketEdgesByComponent( List<List<int>> components, List<GraphEdge> edges, int nodeCount )
	{
		Dictionary<int, int> nodeToComp = new( nodeCount );
		for( int compIndex = 0; compIndex < components.Count; compIndex++ )
		{
			foreach( int id in components[ compIndex ] )
				nodeToComp[ id ] = compIndex;
		}

		List<GraphEdge>?[] buckets = new List<GraphEdge>?[ components.Count ];
		foreach( GraphEdge e in edges )
			( buckets[ nodeToComp[ e.Parent ] ] ??= [] ).Add( e );
		return buckets;
	}

	private static NodeBox CreateBox( int id, int gc, double y, LayoutContext ctx )
	{
		(double w, double h) = ctx.Sizes[ id ];
		double x = ctx.ColLeft[ gc ] + ( ctx.ColWidth[ gc ] - w ) * 0.5;
		return new NodeBox( ctx.Nodes[ id ], ctx.Layer[ id ], x, y, w, h, ctx.RootSet.Contains( id ) );
	}

	private static (List<NodeBox> Boxes, List<EdgeRoute> Routes, double Height, double MaxX, double MaxY) LayoutComponent(
		List<int> compNodes,
		List<GraphEdge> compEdges,
		LayoutContext ctx,
		double offsetY )
	{
		ComponentGraph g = new( compNodes, ctx );

		// Stage 3: Insert dummy nodes for multi-column edges
		List<GraphEdgeRouter.EdgeChain> chains = GraphEdgeRouter.InsertDummyNodes( g, compEdges, ctx.MaxDummyNodes );

		// Stage 4: Crossing minimization (DFS initial order + median/barycenter + transpose)
		List<int>[] columns = GraphCrossingMinimizer.BuildInitialColumnOrder( g, ctx );
		GraphCrossingMinimizer.MinimizeCrossings( g, columns, ctx.Direction );

		// Stage 5: Variable-height 4-direction Brandes–Köpf + safe hub centering
		double[] centerY = GraphCoordinateAssigner.AssignYCoordinates( g, columns, ctx.Direction, ctx.Options );

		// Shift component so its minimum top edge sits at offsetY
		(double minTop, double maxBottom) = g.VerticalBounds( centerY );
		if( double.IsInfinity( minTop ) )
			minTop = 0;

		double shiftY = offsetY - minTop;
		for( int v = 0; v < g.VertCount; v++ )
			centerY[ v ] += shiftY;

		double compHeight = Math.Max( 0, maxBottom - minTop );

		// Build real NodeBoxes and track column Y envelopes for edge routing
		List<NodeBox> boxes = new( g.RealIds.Count );
		Dictionary<int, NodeBox> byId = new( g.RealIds.Count );
		double[] colMinY = new double[ ctx.ColLeft.Length ];
		double[] colMaxY = new double[ ctx.ColLeft.Length ];
		Array.Fill( colMinY, double.PositiveInfinity );
		Array.Fill( colMaxY, double.NegativeInfinity );
		double maxX = 0;
		double maxY = offsetY + compHeight;

		for( int v = 0; v < g.RealIds.Count; v++ )
		{
			int id = g.RealIds[ v ];
			int gc = g.GlobalCol( v );
			NodeBox box = CreateBox( id, gc, centerY[ v ] - ctx.Sizes[ id ].Height * 0.5, ctx );
			boxes.Add( box );
			byId[ id ] = box;
			colMinY[ gc ] = Math.Min( colMinY[ gc ], box.Y );
			colMaxY[ gc ] = Math.Max( colMaxY[ gc ], box.Y + box.Height );
			maxX = Math.Max( maxX, box.X + box.Width );
			maxY = Math.Max( maxY, box.Y + box.Height );
		}

		// Stage 6: Build EdgeRoutes with BendPoints for multi-layer forward links and cycle back-edges
		List<EdgeRoute> routes = GraphEdgeRouter.BuildEdgeRoutes(
			g, chains, byId, centerY, colMinY, colMaxY, ctx, ref maxX, ref maxY );

		return (boxes, routes, Math.Max( compHeight, maxY - offsetY ), maxX, maxY);
	}
}

internal sealed record LayoutContext(
	Dictionary<int, GraphNode> Nodes,
	Dictionary<int, (double Width, double Height)> Sizes,
	Dictionary<int, int> Layer,
	Dictionary<int, int> LayerToCol,
	double[] ColLeft,
	double[] ColRight,
	double[] ColWidth,
	HashSet<int> RootSet,
	Dictionary<int, int> RootOrder,
	GraphDirection Direction,
	LayoutOptions Options,
	int MaxDummyNodes );

internal sealed class ComponentGraph
{
	public int MinGlobalCol { get; }
	public int NumCols { get; }
	public int RootLocalCol { get; }
	public List<int> RealIds { get; }
	public Dictionary<int, int> NodeToVert { get; } = [];
	public List<int> VertCol { get; } = [];
	public List<double> VertHeight { get; } = [];
	public List<bool> IsDummy { get; } = [];
	public List<List<int>> RightAdj { get; } = [];
	public List<List<int>> LeftAdj { get; } = [];
	public int VertCount => VertCol.Count;

	public ComponentGraph( List<int> compNodes, LayoutContext ctx )
	{
		int minCol = int.MaxValue;
		int maxCol = int.MinValue;
		foreach( int id in compNodes )
		{
			int gc = ctx.LayerToCol[ ctx.Layer[ id ] ];
			minCol = Math.Min( minCol, gc );
			maxCol = Math.Max( maxCol, gc );
		}
		MinGlobalCol = minCol;
		NumCols = maxCol - minCol + 1;
		RootLocalCol = ctx.LayerToCol.TryGetValue( 0, out int gZero )
			? Math.Clamp( gZero - minCol, 0, NumCols - 1 )
			: NumCols / 2;

		RealIds = [ .. compNodes ];
		for( int i = 0; i < RealIds.Count; i++ )
		{
			int id = RealIds[ i ];
			NodeToVert[ id ] = i;
			AddVertex( ctx.LayerToCol[ ctx.Layer[ id ] ] - minCol, ctx.Sizes[ id ].Height, isDummy: false );
		}
	}

	public int GlobalCol( int vert ) => MinGlobalCol + VertCol[ vert ];

	public int AddDummy( int col ) => AddVertex( col, 0.0, isDummy: true );

	private int AddVertex( int col, double height, bool isDummy )
	{
		int v = VertCol.Count;
		VertCol.Add( col );
		VertHeight.Add( height );
		IsDummy.Add( isDummy );
		RightAdj.Add( [] );
		LeftAdj.Add( [] );
		return v;
	}

	public void AddUnitEdge( int leftV, int rightV )
	{
		RightAdj[ leftV ].Add( rightV );
		LeftAdj[ rightV ].Add( leftV );
	}

	public (double MinTop, double MaxBottom) VerticalBounds( double[] centerY )
	{
		double minTop = double.PositiveInfinity;
		double maxBottom = double.NegativeInfinity;
		for( int v = 0; v < VertCount; v++ )
		{
			double half = VertHeight[ v ] * 0.5;
			minTop = Math.Min( minTop, centerY[ v ] - half );
			maxBottom = Math.Max( maxBottom, centerY[ v ] + half );
		}
		return (minTop, maxBottom);
	}
}
