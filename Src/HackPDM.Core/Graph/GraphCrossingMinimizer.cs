namespace HackPDM.Core.Graph;

/// <summary>Stage 4 (DFS initial ordering, weighted median/barycenter sweeps, transpose, and BIT crossing count).</summary>
internal static class GraphCrossingMinimizer
{
	private const int MaxCrossingSweeps = 24;
	private const int MaxNoImproveSweeps = 4;

	public static List<int>[] BuildInitialColumnOrder( ComponentGraph g, LayoutContext ctx )
	{
		int CompareVerts( int a, int b )
		{
			bool da = g.IsDummy[ a ];
			bool db = g.IsDummy[ b ];
			if( da != db )
				return da ? 1 : -1;
			if( !da )
			{
				int idA = g.RealIds[ a ];
				int idB = g.RealIds[ b ];
				int ra = ctx.RootOrder.GetValueOrDefault( idA, int.MaxValue );
				int rb = ctx.RootOrder.GetValueOrDefault( idB, int.MaxValue );
				if( ra != rb )
					return ra.CompareTo( rb );
				int nameCmp = StringComparer.OrdinalIgnoreCase.Compare( ctx.Nodes[ idA ].Name, ctx.Nodes[ idB ].Name );
				if( nameCmp != 0 )
					return nameCmp;
			}
			int keyA = da ? int.MaxValue - a : g.RealIds[ a ];
			int keyB = db ? int.MaxValue - b : g.RealIds[ b ];
			return keyA.CompareTo( keyB );
		}

		// DFS pre-order starting from roots (gives 0 crossings immediately on trees and readable sibling order)
		List<int> startOrder = [ .. Enumerable.Range( 0, g.VertCount ) ];
		int? zeroLocal = ctx.Direction == GraphDirection.Both && ctx.LayerToCol.TryGetValue( 0, out int zeroGlobal )
			? zeroGlobal - g.MinGlobalCol
			: null;
		startOrder.Sort( ( a, b ) =>
		{
			int colA = zeroLocal is int zA
				? Math.Abs( g.VertCol[ a ] - zA )
				: ctx.Direction == GraphDirection.Parents ? -g.VertCol[ a ] : g.VertCol[ a ];
			int colB = zeroLocal is int zB
				? Math.Abs( g.VertCol[ b ] - zB )
				: ctx.Direction == GraphDirection.Parents ? -g.VertCol[ b ] : g.VertCol[ b ];
			int cmp = colA.CompareTo( colB );
			return cmp != 0 ? cmp : CompareVerts( a, b );
		} );

		bool[] visited = new bool[ g.VertCount ];
		List<int>[] columns = [ .. Enumerable.Range( 0, g.NumCols ).Select( _ => new List<int>() ) ];
		bool parentsFirst = ctx.Direction == GraphDirection.Parents;
		Stack<int> stack = new();
		List<int> next = [];
		foreach( int start in startOrder )
		{
			if( visited[ start ] )
				continue;
			stack.Push( start );
			while( stack.Count > 0 )
			{
				int u = stack.Pop();
				if( visited[ u ] )
					continue;
				visited[ u ] = true;
				columns[ g.VertCol[ u ] ].Add( u );

				next.Clear();
				next.AddRange( parentsFirst ? g.LeftAdj[ u ] : g.RightAdj[ u ] );
				next.AddRange( parentsFirst ? g.RightAdj[ u ] : g.LeftAdj[ u ] );
				next.Sort( CompareVerts );
				for( int i = next.Count - 1; i >= 0; i-- )
				{
					if( !visited[ next[ i ] ] )
						stack.Push( next[ i ] );
				}
			}
		}
		return columns;
	}

	public static void MinimizeCrossings( ComponentGraph g, List<int>[] columns, GraphDirection direction )
	{
		if( columns.Length <= 1 )
			return;

		int[] pos = new int[ g.VertCount ];
		SyncPositions( columns, pos );

		int maxColLen = columns.Max( c => c.Count );
		int[] bitScratch = new int[ maxColLen + 1 ];
		List<int> targetsScratch = [];

		long bestCrossings = CountAllCrossings( columns, g.RightAdj, pos, bitScratch, targetsScratch );
		if( bestCrossings == 0 )
			return;

		List<int>[] bestOrder = [ .. columns.Select( c => new List<int>( c ) ) ];
		bool startRightward = direction != GraphDirection.Parents;
		int staleSweeps = 0;

		List<(int Vert, double Median, double Mean, int OrigIdx)> movableScratch = new( maxColLen );
		List<int> slotsScratch = new( maxColLen );
		List<int> neighborScratch = [];

		for( int sweep = 0; sweep < MaxCrossingSweeps; sweep++ )
		{
			bool rightward = ( sweep % 2 == 0 ) == startRightward;
			int start = rightward ? 1 : columns.Length - 2;
			int end = rightward ? columns.Length : -1;
			int step = rightward ? 1 : -1;
			List<List<int>> refAdj = rightward ? g.LeftAdj : g.RightAdj;
			for( int c = start; c != end; c += step )
				ReorderColumnByMedian( columns[ c ], refAdj, pos, movableScratch, slotsScratch, neighborScratch );

			TransposePass( columns, g.RightAdj, g.LeftAdj, pos );

			long crossings = CountAllCrossings( columns, g.RightAdj, pos, bitScratch, targetsScratch );
			if( crossings < bestCrossings )
			{
				bestCrossings = crossings;
				CopyColumnsInto( columns, bestOrder );
				staleSweeps = 0;
				if( bestCrossings == 0 )
					break;
			}
			else if( ++staleSweeps >= MaxNoImproveSweeps )
			{
				break;
			}
		}

		Array.Copy( bestOrder, columns, columns.Length );
	}

	internal static void SyncPositions( List<int>[] columns, int[] pos )
	{
		for( int c = 0; c < columns.Length; c++ )
		{
			List<int> col = columns[ c ];
			for( int i = 0; i < col.Count; i++ )
				pos[ col[ i ] ] = i;
		}
	}

	private static void ReorderColumnByMedian(
		List<int> column,
		List<List<int>> refAdj,
		int[] pos,
		List<(int Vert, double Median, double Mean, int OrigIdx)> movable,
		List<int> movableSlots,
		List<int> neighborPositions )
	{
		int n = column.Count;
		if( n <= 1 )
			return;

		// Only reorder nodes that actually have neighbors in the reference column; unlinked nodes stay pinned in place
		movable.Clear();
		movableSlots.Clear();

		for( int i = 0; i < n; i++ )
		{
			int v = column[ i ];
			List<int> adj = refAdj[ v ];
			if( adj.Count == 0 )
				continue;

			neighborPositions.Clear();
			double sum = 0;
			for( int j = 0; j < adj.Count; j++ )
			{
				int p = pos[ adj[ j ] ];
				neighborPositions.Add( p );
				sum += p;
			}
			neighborPositions.Sort();

			double median = WeightedMedian( neighborPositions );
			double mean = sum / neighborPositions.Count;
			movable.Add( (v, median, mean, i) );
			movableSlots.Add( i );
		}

		if( movable.Count <= 1 )
			return;

		movable.Sort( static ( a, b ) => (a.Median, a.Mean, a.OrigIdx).CompareTo( (b.Median, b.Mean, b.OrigIdx) ) );

		for( int k = 0; k < movable.Count; k++ )
		{
			int slot = movableSlots[ k ];
			int vert = movable[ k ].Vert;
			column[ slot ] = vert;
			pos[ vert ] = slot;
		}
	}

	/// <summary>Gansner et al. (1993) weighted median over sorted neighbor positions.</summary>
	private static double WeightedMedian( List<int> sorted )
	{
		int k = sorted.Count;
		int m = k / 2;
		if( k == 1 )
			return sorted[ 0 ];
		if( k % 2 == 1 )
			return sorted[ m ];
		if( k == 2 )
			return ( sorted[ 0 ] + sorted[ 1 ] ) * 0.5;

		double left = sorted[ m - 1 ] - sorted[ 0 ];
		double right = sorted[ k - 1 ] - sorted[ m ];
		double denom = left + right;
		return denom <= 0
			? ( sorted[ m - 1 ] + sorted[ m ] ) * 0.5
			: ( sorted[ m - 1 ] * right + sorted[ m ] * left ) / denom;
	}

	/// <summary>Local adjacent-swap refinement checking crossings against both adjacent columns simultaneously.</summary>
	private static void TransposePass( List<int>[] columns, List<List<int>> rightAdj, List<List<int>> leftAdj, int[] pos )
	{
		bool improved = true;
		int maxRounds = 4;
		while( improved && maxRounds-- > 0 )
		{
			improved = false;
			for( int c = 0; c < columns.Length; c++ )
			{
				List<int> col = columns[ c ];
				for( int i = 0; i + 1 < col.Count; i++ )
				{
					int u = col[ i ];
					int v = col[ i + 1 ];
					( long curL, long swapL ) = PairCrossingsBoth( leftAdj[ u ], leftAdj[ v ], pos );
					( long curR, long swapR ) = PairCrossingsBoth( rightAdj[ u ], rightAdj[ v ], pos );
					if( swapL + swapR < curL + curR )
					{
						col[ i ] = v;
						col[ i + 1 ] = u;
						pos[ v ] = i;
						pos[ u ] = i + 1;
						improved = true;
					}
				}
			}
		}
	}

	private static (long Current, long Swapped) PairCrossingsBoth( List<int> upperAdj, List<int> lowerAdj, int[] pos )
	{
		if( upperAdj.Count == 0 || lowerAdj.Count == 0 )
			return ( 0, 0 );
		long cur = 0;
		long swapped = 0;
		for( int i = 0; i < upperAdj.Count; i++ )
		{
			int pa = pos[ upperAdj[ i ] ];
			for( int j = 0; j < lowerAdj.Count; j++ )
			{
				int pb = pos[ lowerAdj[ j ] ];
				if( pa > pb )
					cur++;
				else if( pa < pb )
					swapped++;
			}
		}
		return ( cur, swapped );
	}

	private static void CopyColumnsInto( List<int>[] source, List<int>[] target )
	{
		for( int c = 0; c < source.Length; c++ )
		{
			target[ c ].Clear();
			target[ c ].AddRange( source[ c ] );
		}
	}

	/// <summary>Exact bilayer crossing count across all column pairs via Fenwick tree (BIT) in O(E log V).</summary>
	private static long CountAllCrossings( List<int>[] columns, List<List<int>> rightAdj, int[] pos, int[] bit, List<int> targets )
	{
		long total = 0;
		for( int c = 0; c + 1 < columns.Length; c++ )
			total += CountBilayerCrossings( columns[ c ], columns[ c + 1 ].Count, rightAdj, pos, bit, targets );
		return total;
	}

	private static long CountBilayerCrossings( List<int> leftCol, int rightCount, List<List<int>> rightAdj, int[] pos, int[] bit, List<int> targets )
	{
		if( leftCol.Count <= 1 || rightCount <= 1 )
			return 0;

		Array.Clear( bit, 0, rightCount + 1 );
		long crossings = 0;
		int inserted = 0;

		for( int i = 0; i < leftCol.Count; i++ )
		{
			List<int> adj = rightAdj[ leftCol[ i ] ];
			if( adj.Count == 0 )
				continue;
			targets.Clear();
			for( int j = 0; j < adj.Count; j++ )
				targets.Add( pos[ adj[ j ] ] );
			targets.Sort();

			// Query in ascending target order so edges sharing left endpoint u don't count as crossing each other
			for( int j = 0; j < targets.Count; j++ )
			{
				int leq = 0;
				for( int idx = targets[ j ] + 1; idx > 0; idx -= idx & -idx )
					leq += bit[ idx ];
				crossings += inserted - leq;
			}
			for( int j = 0; j < targets.Count; j++ )
			{
				for( int idx = targets[ j ] + 1; idx <= rightCount; idx += idx & -idx )
					bit[ idx ]++;
				inserted++;
			}
		}

		return crossings;
	}
}
