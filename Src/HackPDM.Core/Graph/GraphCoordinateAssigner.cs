namespace HackPDM.Core.Graph;

/// <summary>Stage 5 (variable-height 4-direction Brandes–Köpf Y assignment and safe hub centering).</summary>
internal static class GraphCoordinateAssigner
{
	public static double[] AssignYCoordinates(
		List<int>[] columns,
		int vertCount,
		List<double> vertHeight,
		List<bool> isDummy,
		List<List<int>> rightAdj,
		List<List<int>> leftAdj,
		GraphDirection direction,
		int rootLocalCol,
		LayoutOptions o )
	{
		int[] pos = new int[ vertCount ];
		GraphCrossingMinimizer.SyncPositions( columns, pos );

		// Sort adjacency lists by neighbor column position ascending (required for BK median selection)
		for( int v = 0; v < vertCount; v++ )
		{
			if( leftAdj[ v ].Count > 1 ) leftAdj[ v ].Sort( ( a, b ) => pos[ a ].CompareTo( pos[ b ] ) );
			if( rightAdj[ v ].Count > 1 ) rightAdj[ v ].Sort( ( a, b ) => pos[ a ].CompareTo( pos[ b ] ) );
		}

		double Gap( int u, int v ) => (isDummy[ u ], isDummy[ v ]) switch
		{
			(false, false ) => o.RowGap,
			(true, true ) => Math.Max( 12.0, o.RowGap * 0.5 ),
			_ => Math.Max( 16.0, o.RowGap * 0.65 ),
		};

		double Sep( int u, int v ) => vertHeight[ u ] / 2.0 + Gap( u, v ) + vertHeight[ v ] / 2.0;

		// Mark Type-1 conflicts (non-inner segment crossing a dummy-to-dummy inner segment)
		HashSet<(int Left, int Right)> type1Conflicts = MarkType1Conflicts( columns, isDummy, rightAdj, pos );

		// Compute the 4 Brandes–Köpf directional layouts
		double[][] layouts =
		[
			ComputeBkLayout( columns, vertCount, leftAdj, rightAdj, pos, type1Conflicts, Sep, leftToRight: true, topToBottom: true ),
			ComputeBkLayout( columns, vertCount, leftAdj, rightAdj, pos, type1Conflicts, Sep, leftToRight: false, topToBottom: true ),
			ComputeBkLayout( columns, vertCount, leftAdj, rightAdj, pos, type1Conflicts, Sep, leftToRight: true, topToBottom: false ),
			ComputeBkLayout( columns, vertCount, leftAdj, rightAdj, pos, type1Conflicts, Sep, leftToRight: false, topToBottom: false ),
		];

		// Normalize each layout to start at top = 0 and find the tightest (minimum-height) one
		double[] heights = new double[ 4 ];
		int smallestIdx = 0;
		for( int k = 0; k < 4; k++ )
		{
			double[] yk = layouts[ k ];
			double minT = double.PositiveInfinity;
			double maxB = double.NegativeInfinity;
			for( int v = 0; v < vertCount; v++ )
			{
				double half = vertHeight[ v ] / 2.0;
				if( yk[ v ] - half < minT ) minT = yk[ v ] - half;
				if( yk[ v ] + half > maxB ) maxB = yk[ v ] + half;
			}
			for( int v = 0; v < vertCount; v++ )
				yk[ v ] -= minT;
			heights[ k ] = maxB - minT;
			if( heights[ k ] < heights[ smallestIdx ] )
				smallestIdx = k;
		}

		// Align UL/UR (bottom-up layouts) to the bottom of the tightest layout
		double targetHeight = heights[ smallestIdx ];
		for( int k = 2; k < 4; k++ )
		{
			double shift = targetHeight - heights[ k ];
			double[] yk = layouts[ k ];
			for( int v = 0; v < vertCount; v++ )
				yk[ v ] += shift;
		}

		// Combine by average median: provably preserves y[i+1] - y[i] >= Sep(i, i+1) for variable heights
		double[] y = new double[ vertCount ];
		double[] y0 = layouts[ 0 ], y1 = layouts[ 1 ], y2 = layouts[ 2 ], y3 = layouts[ 3 ];
		for( int v = 0; v < vertCount; v++ )
		{
			// 4-element sorting network (5 comparisons) for zero-allocation median
			double a = y0[ v ], b = y1[ v ], c = y2[ v ], d = y3[ v ];
			if( a > b ) ( a, b ) = ( b, a );
			if( c > d ) ( c, d ) = ( d, c );
			if( a > c ) ( a, c ) = ( c, a );
			if( b > d ) ( b, d ) = ( d, b );
			y[ v ] = ( b + c ) / 2.0;
		}

		// 1-pass safe hub centering (fixes median bias on asymmetric 3+ child/parent fan-outs while preserving all separations)
		CenterHubsSafely( columns, y, isDummy, leftAdj, rightAdj, direction, rootLocalCol, Sep );

		return y;
	}

	private static HashSet<(int Left, int Right)> MarkType1Conflicts(
		List<int>[] columns,
		List<bool> isDummy,
		List<List<int>> rightAdj,
		int[] pos )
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
				if( !isDummy[ u ] )
					continue;
				List<int> adj = rightAdj[ u ];
				for( int j = 0; j < adj.Count; j++ )
				{
					int v = adj[ j ];
					if( !isDummy[ v ] )
						continue;
					int rv = pos[ v ];
					if( rv < minRvAt[ i ] ) minRvAt[ i ] = rv;
					if( rv > maxRvAt[ i ] ) maxRvAt[ i ] = rv;
					hasInner = true;
				}
			}
			if( !hasInner )
				continue;

			// Prefix max of inner rv for lu < pa; suffix min of inner rv for lu > pa -> O(1) conflict test per edge
			int[] prefixMaxRv = new int[ n ];
			int runningMax = -1;
			for( int i = 0; i < n; i++ )
			{
				prefixMaxRv[ i ] = runningMax;
				if( maxRvAt[ i ] > runningMax )
					runningMax = maxRvAt[ i ];
			}

			int[] suffixMinRv = new int[ n ];
			int runningMin = int.MaxValue;
			for( int i = n - 1; i >= 0; i-- )
			{
				suffixMinRv[ i ] = runningMin;
				if( minRvAt[ i ] < runningMin )
					runningMin = minRvAt[ i ];
			}

			for( int i = 0; i < n; i++ )
			{
				int a = col[ i ];
				List<int> adj = rightAdj[ a ];
				bool aDummy = isDummy[ a ];
				int pMax = prefixMaxRv[ i ];
				int sMin = suffixMinRv[ i ];
				for( int j = 0; j < adj.Count; j++ )
				{
					int b = adj[ j ];
					if( aDummy && isDummy[ b ] )
						continue;
					int pb = pos[ b ];
					if( pb > sMin || pb < pMax )
						conflicts.Add( ( a, b ) );
				}
			}
		}
		return conflicts;
	}

	private static double[] ComputeBkLayout(
		List<int>[] columns,
		int vertCount,
		List<List<int>> leftAdj,
		List<List<int>> rightAdj,
		int[] pos,
		HashSet<(int Left, int Right)> type1Conflicts,
		Func<int, int, double> sep,
		bool leftToRight,
		bool topToBottom )
	{
		int[] root = new int[ vertCount ];
		int[] align = new int[ vertCount ];
		for( int v = 0; v < vertCount; v++ )
		{
			root[ v ] = v;
			align[ v ] = v;
		}

		// Step A: Vertical alignment (forming horizontal chains / blocks)
		int colStart = leftToRight ? 1 : columns.Length - 2;
		int colEnd = leftToRight ? columns.Length : -1;
		int colStep = leftToRight ? 1 : -1;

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
				List<int> neighbors = leftToRight ? leftAdj[ v ] : rightAdj[ v ];
				int d = neighbors.Count;
				if( d == 0 )
					continue;

				int m1 = ( d - 1 ) / 2;
				int m2 = d / 2;
				int first = topToBottom ? m1 : m2;
				int second = topToBottom ? m2 : m1;

				for( int attempt = 0; attempt < 2; attempt++ )
				{
					int m = attempt == 0 ? first : second;
					if( attempt == 1 && first == second )
						break;
					int u = neighbors[ m ];
					var conflictEdge = leftToRight ? (u, v) : (v, u);
					if( align[ v ] == v && !type1Conflicts.Contains( conflictEdge ) )
					{
						bool orderOk = topToBottom ? r < pos[ u ] : r > pos[ u ];
						if( orderOk )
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
		}

		// Step B: 2-Pass DAG block compaction using dense arrays indexed by block root (0..vertCount-1)
		// A block is named by its root, the one vertex that is its own root
		List<int> blocks = [];
		for( int v = 0; v < vertCount; v++ )
		{
			if( root[ v ] == v )
				blocks.Add( v );
		}

		List<(int To, double Weight)>?[] blockEdges = new List<(int To, double Weight)>?[ vertCount ];
		int[] inDeg = new int[ vertCount ];

		for( int c = 0; c < columns.Length; c++ )
		{
			List<int> col = columns[ c ];
			for( int i = 0; i + 1 < col.Count; i++ )
			{
				int a = col[ i ];
				int b = col[ i + 1 ];
				int ba = root[ a ];
				int bb = root[ b ];
				if( ba == bb )
					continue;
				double s = sep( a, b );
				int from = topToBottom ? ba : bb;
				int to = topToBottom ? bb : ba;

				// one edge per block pair, keeping the largest separation
				List<(int To, double Weight)> outs = blockEdges[ from ] ??= [];
				int existing = 0;
				while( existing < outs.Count && outs[ existing ].To != to )
					existing++;
				if( existing == outs.Count )
				{
					outs.Add( ( to, s ) );
					inDeg[ to ]++;
				}
				else if( s > outs[ existing ].Weight )
				{
					outs[ existing ] = ( to, s );
				}
			}
		}

		// Solve longest-path on the block DAG in the requested vertical direction, then tighten hanging roots/sinks
		List<int> topo = TopoSortDense( blocks, blockEdges, inDeg, vertCount );
		double[] blockY = new double[ vertCount ];

		for( int i = 0; i < topo.Count; i++ )
		{
			int a = topo[ i ];
			List<(int To, double Weight)>? outs = blockEdges[ a ];
			if( outs is null )
				continue;
			double ya = blockY[ a ];
			for( int j = 0; j < outs.Count; j++ )
			{
				var (b, w) = outs[ j ];
				if( ya + w > blockY[ b ] )
					blockY[ b ] = ya + w;
			}
		}
		for( int i = topo.Count - 1; i >= 0; i-- )
		{
			int a = topo[ i ];
			List<(int To, double Weight)>? outs = blockEdges[ a ];
			if( outs is null || outs.Count == 0 )
				continue;
			double limit = double.PositiveInfinity;
			for( int j = 0; j < outs.Count; j++ )
			{
				var (b, w) = outs[ j ];
				if( blockY[ b ] - w < limit )
					limit = blockY[ b ] - w;
			}
			if( limit > blockY[ a ] )
				blockY[ a ] = limit;
		}
		if( !topToBottom )
		{
			for( int i = 0; i < blocks.Count; i++ )
				blockY[ blocks[ i ] ] = -blockY[ blocks[ i ] ];
		}

		double[] y = new double[ vertCount ];
		for( int v = 0; v < vertCount; v++ )
			y[ v ] = blockY[ root[ v ] ];
		return y;
	}

	private static List<int> TopoSortDense(
		List<int> sortedBlocks,
		List<(int To, double Weight)>?[] adj,
		int[] inDeg,
		int vertCount )
	{
		Queue<int> q = new();
		for( int i = 0; i < sortedBlocks.Count; i++ )
		{
			int u = sortedBlocks[ i ];
			if( inDeg[ u ] == 0 )
				q.Enqueue( u );
		}

		List<int> order = new( sortedBlocks.Count );
		bool[] placed = new bool[ vertCount ];
		while( q.TryDequeue( out int u ) )
		{
			order.Add( u );
			placed[ u ] = true;
			List<(int To, double Weight)>? outs = adj[ u ];
			if( outs is null )
				continue;
			for( int j = 0; j < outs.Count; j++ )
			{
				int v = outs[ j ].To;
				if( --inDeg[ v ] == 0 )
					q.Enqueue( v );
			}
		}

		// Safety fallback if any cycle ever appeared
		if( order.Count < sortedBlocks.Count )
		{
			for( int i = 0; i < sortedBlocks.Count; i++ )
			{
				int u = sortedBlocks[ i ];
				if( !placed[ u ] )
					order.Add( u );
			}
		}
		return order;
	}

	/// <summary>
	/// Sweeps inward toward the roots and centers multi-branch real hubs between their extremal neighbors,
	/// strictly clamped inside neighbor separation bounds so zero overlaps are guaranteed.
	/// </summary>
	private static void CenterHubsSafely(
		List<int>[] columns,
		double[] y,
		List<bool> isDummy,
		List<List<int>> leftAdj,
		List<List<int>> rightAdj,
		GraphDirection direction,
		int rootLocalCol,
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
				if( isDummy[ v ] )
					continue;

				double? rightMid = useRight && rightAdj[ v ].Count > 0 ? ExtremalMidpoint( rightAdj[ v ], y ) : null;
				double? leftMid = useLeft && leftAdj[ v ].Count > 0 ? ExtremalMidpoint( leftAdj[ v ], y ) : null;

				double target;
				if( rightMid is { } rm && leftMid is { } lm )
					target = ( rm + lm ) / 2.0;
				else if( rightMid is { } rOnly )
					target = rOnly;
				else if( leftMid is { } lOnly )
					target = lOnly;
				else
					continue;

				double lo = i > 0 ? y[ col[ i - 1 ] ] + sep( col[ i - 1 ], v ) : double.NegativeInfinity;
				double hi = i + 1 < col.Count ? y[ col[ i + 1 ] ] - sep( v, col[ i + 1 ] ) : double.PositiveInfinity;
				if( lo <= hi )
					y[ v ] = Math.Clamp( target, lo, hi );
			}
		}

		if( direction == GraphDirection.Parents )
		{
			for( int c = 1; c < columns.Length; c++ )
				CenterColumn( c, useRight: false, useLeft: true );
		}
		else if( direction == GraphDirection.Children )
		{
			for( int c = columns.Length - 2; c >= 0; c-- )
				CenterColumn( c, useRight: true, useLeft: false );
		}
		else
		{
			// Both: sweep inward from right and left toward the layer-0 root column, then center the root column once
			int mid = Math.Clamp( rootLocalCol, 0, columns.Length - 1 );
			for( int c = columns.Length - 2; c > mid; c-- )
				CenterColumn( c, useRight: true, useLeft: false );
			for( int c = 1; c < mid; c++ )
				CenterColumn( c, useRight: false, useLeft: true );
			CenterColumn( mid, useRight: mid + 1 < columns.Length, useLeft: mid > 0 );
		}
	}

	private static double ExtremalMidpoint( List<int> neighbors, double[] y )
	{
		double minY = double.PositiveInfinity;
		double maxY = double.NegativeInfinity;
		foreach( int n in neighbors )
		{
			if( y[ n ] < minY ) minY = y[ n ];
			if( y[ n ] > maxY ) maxY = y[ n ];
		}
		return ( minY + maxY ) / 2.0;
	}
}
