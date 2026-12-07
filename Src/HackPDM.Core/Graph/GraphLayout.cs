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

		// Stage 1: Cycle-safe longest-path layer assignment
		Dictionary<int, int> layer = GraphLayerAssigner.AssignLayers( nodes, roots, rootSet, childrenOf, parentsOf, direction );

		// Global column X grid shared across all components so Layer k aligns vertically
		Dictionary<int, (double Width, double Height)> sizes = nodes.ToDictionary( p => p.Key, p => BoxSize( p.Value.Size, options ) );
		List<int> distinctLayers = [ .. layer.Values.Distinct().Order() ];
		Dictionary<int, int> layerToCol = distinctLayers.Select( ( l, idx ) => (l, idx) ).ToDictionary( p => p.l, p => p.idx );
		int globalColCount = distinctLayers.Count;

		double[] colWidth = new double[ globalColCount ];
		foreach( (int id, int l) in layer )
		{
			int c = layerToCol[ l ];
			double w = sizes[ id ].Width;
			if( w > colWidth[ c ] )
				colWidth[ c ] = w;
		}
		double[] colLeft = new double[ globalColCount ];
		double[] colRight = new double[ globalColCount ];
		double curX = options.Margin;
		for( int c = 0; c < globalColCount; c++ )
		{
			colLeft[ c ] = curX;
			colRight[ c ] = curX + colWidth[ c ];
			curX += colWidth[ c ] + options.ColumnGap;
		}
		double baseWidth = curX - options.ColumnGap + options.Margin;

		// Stage 2: Weakly connected components (multi-node components first, singletons grouped cleanly)
		List<List<int>> components = GraphLayerAssigner.PartitionComponents( nodes, edges, rootOrder );

		// Pre-bucket edges by component in O(V + E) instead of O(K * E)
		Dictionary<int, int> nodeToComp = new( nodes.Count );
		for( int compIndex = 0; compIndex < components.Count; compIndex++ )
		{
			List<int> comp = components[ compIndex ];
			for( int i = 0; i < comp.Count; i++ )
				nodeToComp[ comp[ i ] ] = compIndex;
		}
		List<GraphEdge>?[] compEdgeBuckets = new List<GraphEdge>?[ components.Count ];
		for( int i = 0; i < edges.Count; i++ )
		{
			GraphEdge e = edges[ i ];
			int ci = nodeToComp[ e.Parent ];
			( compEdgeBuckets[ ci ] ??= [] ).Add( e );
		}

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
				cursorY += ( isSingleton && prevWasSingleton ) ? options.RowGap : componentGap;
			prevWasSingleton = isSingleton;

			if( isSingleton )
			{
				int id = compNodes[ 0 ];
				int c = layerToCol[ layer[ id ] ];
				(double w, double h) = sizes[ id ];
				double x = colLeft[ c ] + ( colWidth[ c ] - w ) / 2.0;
				NodeBox box = new( nodes[ id ], layer[ id ], x, cursorY, w, h, rootSet.Contains( id ) );
				allBoxes.Add( box );
				boxesById[ id ] = box;
				cursorY += h;
				maxX = Math.Max( maxX, box.X + box.Width + options.Margin );
				maxY = Math.Max( maxY, box.Y + box.Height + options.Margin );
				continue;
			}

			List<GraphEdge> compEdges = compEdgeBuckets[ compIndex ] ?? [];

			// Stages 3-6 for this component
			(List<NodeBox> compBoxes, List<EdgeRoute> compRoutes, double compHeight, double compMaxX, double compMaxY) = LayoutComponent(
				compNodes, compEdges, nodes, sizes, layer, layerToCol, colLeft, colRight, colWidth,
				rootSet, rootOrder, direction, options, cursorY, maxDummyNodes );

			for( int i = 0; i < compBoxes.Count; i++ )
			{
				NodeBox box = compBoxes[ i ];
				allBoxes.Add( box );
				boxesById[ box.Node.Id ] = box;
			}
			allRoutes.AddRange( compRoutes );

			cursorY += compHeight;
			maxX = Math.Max( maxX, compMaxX + options.Margin );
			maxY = Math.Max( maxY, compMaxY + options.Margin );
		}

		double finalHeight = Math.Max( cursorY + options.Margin, maxY );
		return new GraphLayoutResult( allBoxes, allRoutes, maxX, finalHeight, boxesById );
	}

	private static (List<NodeBox> Boxes, List<EdgeRoute> Routes, double Height, double MaxX, double MaxY) LayoutComponent(
		List<int> compNodes,
		List<GraphEdge> compEdges,
		Dictionary<int, GraphNode> allNodes,
		Dictionary<int, (double Width, double Height)> sizes,
		Dictionary<int, int> layer,
		Dictionary<int, int> globalLayerToCol,
		double[] globalColLeft,
		double[] globalColRight,
		double[] globalColWidth,
		HashSet<int> rootSet,
		Dictionary<int, int> rootOrder,
		GraphDirection direction,
		LayoutOptions o,
		double offsetY,
		int maxDummyNodes )
	{
		// Local dense column index range spanned by this component
		int minGlobalCol = int.MaxValue;
		int maxGlobalCol = int.MinValue;
		for( int i = 0; i < compNodes.Count; i++ )
		{
			int gc = globalLayerToCol[ layer[ compNodes[ i ] ] ];
			if( gc < minGlobalCol )
				minGlobalCol = gc;
			if( gc > maxGlobalCol )
				maxGlobalCol = gc;
		}
		int numCols = maxGlobalCol - minGlobalCol + 1;
		int rootLocalCol = globalLayerToCol.TryGetValue( 0, out int gZero )
			? Math.Clamp( gZero - minGlobalCol, 0, numCols - 1 )
			: numCols / 2;

		// Vertex indexing: 0..realCount-1 are real nodes; realCount..totalVerts-1 are dummy nodes
		List<int> realIds = [ .. compNodes ];
		Dictionary<int, int> nodeIdToVert = new( realIds.Count );
		List<int> vertCol = new( realIds.Count );
		List<double> vertHeight = new( realIds.Count );
		List<bool> isDummy = new( realIds.Count );
		List<List<int>> rightAdj = new( realIds.Count );
		List<List<int>> leftAdj = new( realIds.Count );

		for( int i = 0; i < realIds.Count; i++ )
		{
			int id = realIds[ i ];
			nodeIdToVert[ id ] = i;
			vertCol.Add( globalLayerToCol[ layer[ id ] ] - minGlobalCol );
			vertHeight.Add( sizes[ id ].Height );
			isDummy.Add( false );
			rightAdj.Add( [] );
			leftAdj.Add( [] );
		}

		// Stage 3: Insert dummy nodes for multi-column edges
		List<GraphEdgeRouter.EdgeChain> chains = GraphEdgeRouter.InsertDummyNodes(
			compEdges, nodeIdToVert, vertCol, vertHeight, isDummy, rightAdj, leftAdj, maxDummyNodes );

		int vertCount = vertCol.Count;

		// Stage 4: Crossing minimization (DFS initial order + median/barycenter + transpose)
		List<int>[] columns = GraphCrossingMinimizer.BuildInitialColumnOrder(
			vertCount, numCols, realIds, vertCol, isDummy, rightAdj, leftAdj, allNodes, rootOrder, direction, minGlobalCol, globalLayerToCol );

		GraphCrossingMinimizer.MinimizeCrossings( columns, rightAdj, leftAdj, direction );

		// Stage 5: Variable-height 4-direction Brandes–Köpf + safe hub centering
		double[] centerY = GraphCoordinateAssigner.AssignYCoordinates(
			columns, vertCount, vertHeight, isDummy, rightAdj, leftAdj, direction, rootLocalCol, o );

		// Shift component so its minimum top edge sits at offsetY
		double minTop = double.PositiveInfinity;
		double maxBottom = double.NegativeInfinity;
		for( int v = 0; v < vertCount; v++ )
		{
			double half = vertHeight[ v ] / 2.0;
			double top = centerY[ v ] - half;
			double bottom = centerY[ v ] + half;
			if( top < minTop ) minTop = top;
			if( bottom > maxBottom ) maxBottom = bottom;
		}
		if( double.IsInfinity( minTop ) )
			minTop = 0;

		double shiftY = offsetY - minTop;
		for( int v = 0; v < vertCount; v++ )
			centerY[ v ] += shiftY;

		double compHeight = Math.Max( 0, maxBottom - minTop );

		// Build real NodeBoxes
		List<NodeBox> boxes = new( realIds.Count );
		Dictionary<int, NodeBox> byId = new( realIds.Count );
		double[] colMinY = new double[ globalColLeft.Length ];
		double[] colMaxY = new double[ globalColLeft.Length ];
		Array.Fill( colMinY, double.PositiveInfinity );
		Array.Fill( colMaxY, double.NegativeInfinity );
		double maxX = 0;
		double maxY = offsetY + compHeight;

		for( int v = 0; v < realIds.Count; v++ )
		{
			int id = realIds[ v ];
			int gc = minGlobalCol + vertCol[ v ];
			(double w, double h) = sizes[ id ];
			double x = globalColLeft[ gc ] + ( globalColWidth[ gc ] - w ) / 2.0;
			double y = centerY[ v ] - h / 2.0;
			NodeBox box = new( allNodes[ id ], layer[ id ], x, y, w, h, rootSet.Contains( id ) );
			boxes.Add( box );
			byId[ id ] = box;
			if( y < colMinY[ gc ] ) colMinY[ gc ] = y;
			if( y + h > colMaxY[ gc ] ) colMaxY[ gc ] = y + h;
			if( x + w > maxX ) maxX = x + w;
			if( y + h > maxY ) maxY = y + h;
		}

		// Stage 6: Build EdgeRoutes with BendPoints for multi-layer forward links and cycle back-edges
		List<EdgeRoute> routes = GraphEdgeRouter.BuildEdgeRoutes(
			chains, byId, nodeIdToVert, vertCol, centerY, minGlobalCol, globalColLeft, globalColRight, colMinY, colMaxY, o, ref maxX, ref maxY );

		compHeight = Math.Max( compHeight, maxY - offsetY );
		return (boxes, routes, compHeight, maxX, maxY);
	}
}
