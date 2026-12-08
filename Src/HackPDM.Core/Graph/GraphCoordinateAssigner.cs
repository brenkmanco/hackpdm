namespace HackPDM.Core.Graph;

/// <summary>Stage 5 (variable-height 4-direction Brandes–Köpf Y assignment and safe hub centering).</summary>
internal static class GraphCoordinateAssigner
{
	public static double[] AssignYCoordinates(
		ComponentGraph g,
		List<int>[] columns,
		GraphDirection direction,
		LayoutOptions o )
	{
		int vertCount = g.VertCount;
		int[] pos = new int[ vertCount ];
		GraphCrossingMinimizer.SyncPositions( columns, pos );

		// Sort adjacency lists by neighbor column position ascending (required for BK median selection)
		Comparison<int> byPos = ( a, b ) => pos[ a ].CompareTo( pos[ b ] );
		for( int v = 0; v < vertCount; v++ )
		{
			if( g.LeftAdj[ v ].Count > 1 )
				g.LeftAdj[ v ].Sort( byPos );
			if( g.RightAdj[ v ].Count > 1 )
				g.RightAdj[ v ].Sort( byPos );
		}

		double Gap( int u, int v ) => (g.IsDummy[ u ], g.IsDummy[ v ]) switch
		{
			(false, false ) => o.RowGap,
			(true, true ) => Math.Max( 12.0, o.RowGap * 0.5 ),
			_ => Math.Max( 16.0, o.RowGap * 0.65 ),
		};
		double Sep( int u, int v ) => ( g.VertHeight[ u ] + g.VertHeight[ v ] ) * 0.5 + Gap( u, v );

		// Mark Type-1 conflicts (non-inner segment crossing a dummy-to-dummy inner segment)
		HashSet<(int Left, int Right)> type1Conflicts = MarkType1Conflicts( g, columns, pos );

		// Compute and normalize the 4 Brandes-Köpf directional layouts
		double[][] layouts = new double[ 4 ][];
		double[] heights = new double[ 4 ];
		double minHeight = double.PositiveInfinity;
		for( int k = 0; k < 4; k++ )
		{
			bool leftToRight = ( k & 1 ) == 0;
			bool topToBottom = k < 2;
			int[] root = AlignBlocks( g, columns, pos, type1Conflicts, leftToRight, topToBottom );
			double[] yk = CompactBlocks( g, columns, root, Sep, topToBottom );
			(double minT, double maxB) = g.VerticalBounds( yk );
			for( int v = 0; v < vertCount; v++ )
				yk[ v ] -= minT;
			heights[ k ] = maxB - minT;
			minHeight = Math.Min( minHeight, heights[ k ] );
			layouts[ k ] = yk;
		}

		// Align UL/UR (bottom-up layouts) to the bottom of the tightest layout
		for( int k = 2; k < 4; k++ )
		{
			double shift = minHeight - heights[ k ];
			double[] yk = layouts[ k ];
			for( int v = 0; v < vertCount; v++ )
				yk[ v ] += shift;
		}

		// Combine by average median: provably preserves y[i+1] - y[i] >= Sep(i, i+1) for variable heights
		double[] y = new double[ vertCount ];
		double[] y0 = layouts[ 0 ], y1 = layouts[ 1 ], y2 = layouts[ 2 ], y3 = layouts[ 3 ];
		for( int v = 0; v < vertCount; v++ )
			y[ v ] = AverageMedian4( y0[ v ], y1[ v ], y2[ v ], y3[ v ] );

		// 1-pass safe hub centering (fixes median bias on asymmetric 3+ child/parent fan-outs while preserving all separations)
		CenterHubsSafely( g, columns, y, direction, Sep );
		return y;
	}

	private static double AverageMedian4( double a, double b, double c, double d )
	{
		OrderPair( ref a, ref b );
		OrderPair( ref c, ref d );
		OrderPair( ref a, ref c );
		OrderPair( ref b, ref d );
		return ( b + c ) * 0.5;
	}

	private static void OrderPair( ref double lo, ref double hi )
	{
		if( lo > hi )
			( lo, hi ) = ( hi, lo );
	}

	/// <summary>
	/// Sweeps inward toward the roots and centers multi-branch real hubs between their extremal neighbors,
	/// strictly clamped inside neighbor separation bounds so zero overlaps are guaranteed.
	/// </summary>
	private static void CenterHubsSafely(
		ComponentGraph g,
		List<int>[] columns,
		double[] y,
		GraphDirection direction,
		Func<int, int, double> sep )
	{
		if( columns.Length <= 1 )
			return;

		void CenterColumn( int c, bool useRight, bool useLeft )
		{
			List<int> col = columns[ c ];
			for( int i = 0; i < col.Count; i++ )
			{
				int v = col[ i ];
				if( g.IsDummy[ v ] )
					continue;

				double? rightMid = useRight && g.RightAdj[ v ].Count > 0 ? ExtremalMidpoint( g.RightAdj[ v ], y ) : null;
				double? leftMid = useLeft && g.LeftAdj[ v ].Count > 0 ? ExtremalMidpoint( g.LeftAdj[ v ], y ) : null;
				if( ( rightMid ?? leftMid ) is not { } fallback )
					continue;
				double target = rightMid is { } rm && leftMid is { } lm ? ( rm + lm ) * 0.5 : fallback;

				double lo = i > 0 ? y[ col[ i - 1 ] ] + sep( col[ i - 1 ], v ) : double.NegativeInfinity;
				double hi = i + 1 < col.Count ? y[ col[ i + 1 ] ] - sep( v, col[ i + 1 ] ) : double.PositiveInfinity;
				if( lo <= hi )
					y[ v ] = Math.Clamp( target, lo, hi );
			}
		}

		// Sweep inward from outer columns toward the root column, then center the root column once
		int mid = direction switch
		{
			GraphDirection.Parents => columns.Length - 1,
			GraphDirection.Children => 0,
			_ => Math.Clamp( g.RootLocalCol, 0, columns.Length - 1 ),
		};
		for( int c = columns.Length - 2; c > mid; c-- )
			CenterColumn( c, useRight: true, useLeft: false );
		for( int c = 1; c < mid; c++ )
			CenterColumn( c, useRight: false, useLeft: true );
		CenterColumn( mid, useRight: mid + 1 < columns.Length, useLeft: mid > 0 );
	}

	private static HashSet<(int Left, int Right)> MarkType1Conflicts( ComponentGraph g, List<int>[] columns, int[] pos )
	{
		HashSet<(int Left, int Right)> conflicts = [];
		for( int c = 1; c + 1 < columns.Length - 1; c++ )
		{
			List<int> col = columns[ c ];
			int n = col.Count;
			if( n == 0 )
				continue;

			bool hasInner = false;
			int[] minRvAt = new int[ n ];
			int[] maxRvAt = new int[ n ];
			Array.Fill( minRvAt, int.MaxValue );
			Array.Fill( maxRvAt, -1 );

			for( int i = 0; i < n; i++ )
			{
				int u = col[ i ];
				if( !g.IsDummy[ u ] )
					continue;
				foreach( int v in g.RightAdj[ u ] )
				{
					if( !g.IsDummy[ v ] )
						continue;
					int rv = pos[ v ];
					minRvAt[ i ] = Math.Min( minRvAt[ i ], rv );
					maxRvAt[ i ] = Math.Max( maxRvAt[ i ], rv );
					hasInner = true;
				}
			}
			if( !hasInner )
				continue;

			// Prefix max of inner rv for lu < pa; suffix min of inner rv for lu > pa -> O(1) conflict test per edge
			int[] prefixMaxRv = new int[ n ];
			int[] suffixMinRv = new int[ n ];
			int runningMax = -1;
			int runningMin = int.MaxValue;
			for( int i = 0; i < n; i++ )
			{
				prefixMaxRv[ i ] = runningMax;
				runningMax = Math.Max( runningMax, maxRvAt[ i ] );
				int j = n - 1 - i;
				suffixMinRv[ j ] = runningMin;
				runningMin = Math.Min( runningMin, minRvAt[ j ] );
			}

			for( int i = 0; i < n; i++ )
			{
				int a = col[ i ];
				bool aDummy = g.IsDummy[ a ];
				int pMax = prefixMaxRv[ i ];
				int sMin = suffixMinRv[ i ];
				foreach( int b in g.RightAdj[ a ] )
				{
					if( aDummy && g.IsDummy[ b ] )
						continue;
					int pb = pos[ b ];
					if( pb > sMin || pb < pMax )
						conflicts.Add( ( a, b ) );
				}
			}
		}
		return conflicts;
	}

	private static int[] AlignBlocks(
		ComponentGraph g,
		List<int>[] columns,
		int[] pos,
		HashSet<(int Left, int Right)> type1Conflicts,
		bool leftToRight,
		bool topToBottom )
	{
		int vertCount = g.VertCount;
		int[] root = new int[ vertCount ];
		int[] align = new int[ vertCount ];
		for( int v = 0; v < vertCount; v++ )
		{
			root[ v ] = v;
			align[ v ] = v;
		}

		int colStart = leftToRight ? 1 : columns.Length - 2;
		int colEnd = leftToRight ? columns.Length : -1;
		int colStep = leftToRight ? 1 : -1;
		List<List<int>> refAdj = leftToRight ? g.LeftAdj : g.RightAdj;

		for( int c = colStart; c != colEnd; c += colStep )
		{
			List<int> col = columns[ c ];
			int r = topToBottom ? -1 : int.MaxValue;
			int iStart = topToBottom ? 0 : col.Count - 1;
			int iEnd = topToBottom ? col.Count : -1;
			int iStep = topToBottom ? 1 : -1;

			for( int i = iStart; i != iEnd; i += iStep )
			{
				int v = col[ i ];
				List<int> neighbors = refAdj[ v ];
				int d = neighbors.Count;
				if( align[ v ] != v || d == 0 )
					continue;

				int step = topToBottom ? 1 : -1;
				int start = topToBottom ? ( d - 1 ) / 2 : d / 2;
				int count = ( d & 1 ) == 1 ? 1 : 2;
				for( int a = 0; a < count; a++ )
				{
					int u = neighbors[ start + a * step ];
					if( !type1Conflicts.Contains( leftToRight ? (u, v) : (v, u) ) && ( topToBottom ? r < pos[ u ] : r > pos[ u ] ) )
					{
						align[ u ] = v;
						root[ v ] = root[ u ];
						align[ v ] = root[ v ];
						r = pos[ u ];
						break;
					}
				}
			}
		}
		return root;
	}

	private static double[] CompactBlocks(
		ComponentGraph g,
		List<int>[] columns,
		int[] root,
		Func<int, int, double> sep,
		bool topToBottom )
	{
		int vertCount = g.VertCount;
		List<int> blocks = [ .. Enumerable.Range( 0, vertCount ).Where( v => root[ v ] == v ) ];

		List<(int To, double Weight)>?[] blockEdges = new List<(int To, double Weight)>?[ vertCount ];
		int[] inDeg = new int[ vertCount ];
		foreach( List<int> col in columns )
		{
			for( int i = 0; i + 1 < col.Count; i++ )
			{
				int a = col[ i ];
				int b = col[ i + 1 ];
				int ba = root[ a ];
				int bb = root[ b ];
				if( ba == bb )
					continue;
				AddMaxWeightEdge( blockEdges, inDeg, topToBottom ? ba : bb, topToBottom ? bb : ba, sep( a, b ) );
			}
		}

		// Longest-path on the block DAG in the requested vertical direction, then tighten hanging roots/sinks
		List<int> topo = TopoSortDense( blocks, blockEdges, inDeg, vertCount );
		double[] blockY = new double[ vertCount ];
		foreach( int a in topo )
		{
			if( blockEdges[ a ] is not { } outs )
				continue;
			double ya = blockY[ a ];
			foreach( (int b, double w) in outs )
				blockY[ b ] = Math.Max( blockY[ b ], ya + w );
		}
		for( int i = topo.Count - 1; i >= 0; i-- )
		{
			int a = topo[ i ];
			if( blockEdges[ a ] is not { Count: > 0 } outs )
				continue;
			double limit = double.PositiveInfinity;
			foreach( (int b, double w) in outs )
				limit = Math.Min( limit, blockY[ b ] - w );
			blockY[ a ] = Math.Max( blockY[ a ], limit );
		}
		if( !topToBottom )
		{
			foreach( int b in blocks )
				blockY[ b ] = -blockY[ b ];
		}

		double[] y = new double[ vertCount ];
		for( int v = 0; v < vertCount; v++ )
			y[ v ] = blockY[ root[ v ] ];
		return y;
	}

	private static void AddMaxWeightEdge(
		List<(int To, double Weight)>?[] blockEdges, int[] inDeg, int from, int to, double weight )
	{
		List<(int To, double Weight)> outs = blockEdges[ from ] ??= [];
		for( int i = 0; i < outs.Count; i++ )
		{
			if( outs[ i ].To != to )
				continue;
			if( weight > outs[ i ].Weight )
				outs[ i ] = (to, weight);
			return;
		}
		outs.Add( (to, weight) );
		inDeg[ to ]++;
	}

	private static List<int> TopoSortDense(
		List<int> sortedBlocks,
		List<(int To, double Weight)>?[] adj,
		int[] inDeg,
		int vertCount )
	{
		Queue<int> q = new( sortedBlocks.Where( u => inDeg[ u ] == 0 ) );
		List<int> order = new( sortedBlocks.Count );
		bool[] placed = new bool[ vertCount ];
		while( q.TryDequeue( out int u ) )
		{
			order.Add( u );
			placed[ u ] = true;
			if( adj[ u ] is not { } outs )
				continue;
			foreach( (int v, _) in outs )
			{
				if( --inDeg[ v ] == 0 )
					q.Enqueue( v );
			}
		}

		// Safety fallback if any cycle ever appeared
		if( order.Count < sortedBlocks.Count )
			order.AddRange( sortedBlocks.Where( u => !placed[ u ] ) );
		return order;
	}

	private static double ExtremalMidpoint( List<int> neighbors, double[] y )
	{
		double minY = double.PositiveInfinity;
		double maxY = double.NegativeInfinity;
		foreach( int n in neighbors )
		{
			minY = Math.Min( minY, y[ n ] );
			maxY = Math.Max( maxY, y[ n ] );
		}
		return ( minY + maxY ) * 0.5;
	}
}
