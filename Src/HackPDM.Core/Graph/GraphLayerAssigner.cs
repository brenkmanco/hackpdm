namespace HackPDM.Core.Graph;

/// <summary>Stage 1 (cycle-safe longest-path layering) and Stage 2 (weakly connected components) for <see cref="GraphLayout"/>.</summary>
internal static class GraphLayerAssigner
{
	public static Dictionary<int, int> AssignLayers(
		Dictionary<int, GraphNode> nodes,
		List<int> roots,
		HashSet<int> rootSet,
		ILookup<int, int> childrenOf,
		ILookup<int, int> parentsOf,
		GraphDirection direction )
	{
		Dictionary<int, int> layer = roots.ToDictionary( r => r, _ => 0 );
		HashSet<int> down = [];

		if( direction != GraphDirection.Parents )
		{
			down = Reach( roots, childrenOf );
			HashSet<int> pinnedDownRoots = FindIndependentRoots( roots, down, parentsOf );
			AssignDirectionLayers( down, pinnedDownRoots, roots, childrenOf, layer, step: +1 );
		}

		if( direction != GraphDirection.Children )
		{
			HashSet<int> up = Reach( roots, parentsOf );
			// In Both mode, keep downstream non-roots and pushed roots (layer > 0) out of upstream layering
			up.ExceptWith( down.Where( id => !rootSet.Contains( id ) ) );
			up.ExceptWith( roots.Where( r => layer.TryGetValue( r, out int l ) && l > 0 ) );

			List<int> upRoots = [ .. roots.Where( up.Contains ) ];
			HashSet<int> pinnedUpRoots = FindIndependentRoots( upRoots, up, childrenOf );
			AssignDirectionLayers( up, pinnedUpRoots, upRoots, parentsOf, layer, step: -1 );
		}

		// Anything not linked to a selected file joins layer 0
		foreach( int id in nodes.Keys.Order() )
			layer.TryAdd( id, 0 );

		return layer;
	}

	public static List<List<int>> PartitionComponents(
		Dictionary<int, GraphNode> nodes,
		List<GraphEdge> edges,
		Dictionary<int, int> rootOrder )
	{
		Dictionary<int, List<int>> undirected = new( nodes.Count );
		foreach( int id in nodes.Keys )
			undirected[ id ] = [];
		foreach( GraphEdge e in edges )
		{
			undirected[ e.Parent ].Add( e.Child );
			undirected[ e.Child ].Add( e.Parent );
		}

		HashSet<int> visited = new( nodes.Count );
		List<List<int>> components = [];
		foreach( int start in nodes.Keys.OrderBy( id => rootOrder.GetValueOrDefault( id, int.MaxValue ) ).ThenBy( id => id ) )
		{
			if( !visited.Add( start ) )
				continue;
			List<int> comp = [];
			Queue<int> q = new();
			q.Enqueue( start );
			while( q.TryDequeue( out int u ) )
			{
				comp.Add( u );
				foreach( int v in undirected[ u ] )
					if( visited.Add( v ) )
						q.Enqueue( v );
			}
			components.Add( comp );
		}

		// Multi-node components first (by earliest root, then size desc, then min id), then singletons
		return
		[
			.. components
				.OrderBy( c => c.Count == 1 ? 1 : 0 )
				.ThenBy( c => c.Min( id => rootOrder.GetValueOrDefault( id, int.MaxValue ) ) )
				.ThenByDescending( c => c.Count )
				.ThenBy( c => c.Min() ),
		];
	}

	private static HashSet<int> Reach( List<int> roots, ILookup<int, int> next )
	{
		HashSet<int> seen = [ .. roots ];
		Queue<int> queue = new( roots );
		while( queue.TryDequeue( out int id ) )
			foreach( int n in next[ id ] )
				if( seen.Add( n ) )
					queue.Enqueue( n );
		return seen;
	}

	/// <summary>
	/// Roots that have no incoming edge from another node in <paramref name="subset"/> stay anchored at layer 0;
	/// dependent roots (e.g. when selecting an assembly and its parts via "Select all") are allowed to relax
	/// into downstream/upstream columns. If all roots form a cycle, anchor the earliest root(s).
	/// </summary>
	private static HashSet<int> FindIndependentRoots( List<int> roots, HashSet<int> subset, ILookup<int, int> incoming )
	{
		HashSet<int> independent = [ .. roots.Where( r => !incoming[ r ].Any( p => subset.Contains( p ) && p != r ) ) ];
		if( independent.Count == 0 && roots.Count > 0 )
			independent.Add( roots[ 0 ] );
		return independent;
	}

	/// <summary>Deterministic DFS cycle breaking followed by Kahn topological longest-path layering in O(V + E).</summary>
	private static void AssignDirectionLayers(
		HashSet<int> subset,
		HashSet<int> pinnedRoots,
		List<int> rootOrder,
		ILookup<int, int> forward,
		Dictionary<int, int> layer,
		int step )
	{
		if( subset.Count == 0 )
			return;

		// Deterministic start order: pinned roots, remaining roots, then remaining subset
		List<int> starts =
		[
			.. rootOrder.Where( pinnedRoots.Contains )
				.Concat( rootOrder.Where( subset.Contains ) )
				.Concat( subset.Order() )
				.Distinct(),
		];
		HashSet<(int From, int To)> backEdges = FindCycleBackEdges( starts, subset, forward );

		// Build DAG adjacency and in-degrees (excluding back-edges and edges targeting pinned roots)
		Dictionary<int, List<int>> dag = subset.ToDictionary( u => u, _ => new List<int>() );
		Dictionary<int, int> inDeg = subset.ToDictionary( u => u, _ => 0 );
		foreach( int u in subset )
		{
			foreach( int v in forward[ u ] )
			{
				if( !subset.Contains( v ) || pinnedRoots.Contains( v ) || backEdges.Contains( (u, v) ) )
					continue;
				dag[ u ].Add( v );
				inDeg[ v ]++;
			}
		}

		// Initialize zero-in-degree anchors to 0 and run Kahn topological longest-path
		Queue<int> queue = new();
		foreach( int u in starts.Where( u => inDeg[ u ] == 0 ) )
		{
			layer[ u ] = 0;
			queue.Enqueue( u );
		}

		while( queue.TryDequeue( out int u ) )
		{
			int want = layer.GetValueOrDefault( u, 0 ) + step;
			foreach( int v in dag[ u ] )
			{
				if( !layer.TryGetValue( v, out int current ) || ( step > 0 ? want > current : want < current ) )
					layer[ v ] = want;
				if( --inDeg[ v ] == 0 )
					queue.Enqueue( v );
			}
		}
	}

	private static HashSet<(int From, int To)> FindCycleBackEdges(
		List<int> starts,
		HashSet<int> subset,
		ILookup<int, int> forward )
	{
		Dictionary<int, int> state = new( subset.Count ); // 0 = unvisited, 1 = on stack, 2 = done
		HashSet<(int From, int To)> backEdges = [];
		Stack<(int Node, List<int> Neighbors, int Index)> stack = new();

		foreach( int start in starts )
		{
			if( state.GetValueOrDefault( start ) != 0 )
				continue;
			state[ start ] = 1;
			stack.Push( (start, [ .. forward[ start ].Where( subset.Contains ).Order() ], 0) );

			while( stack.Count > 0 )
			{
				(int u, List<int> neighbors, int idx) = stack.Pop();
				if( idx >= neighbors.Count )
				{
					state[ u ] = 2;
					continue;
				}
				stack.Push( (u, neighbors, idx + 1) );
				int v = neighbors[ idx ];
				int vState = state.GetValueOrDefault( v );
				if( vState == 1 )
				{
					backEdges.Add( (u, v) );
				}
				else if( vState == 0 )
				{
					state[ v ] = 1;
					stack.Push( (v, [ .. forward[ v ].Where( subset.Contains ).Order() ], 0) );
				}
			}
		}
		return backEdges;
	}
}
