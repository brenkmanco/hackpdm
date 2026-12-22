namespace HackPDM.Core.Graph;

/// <summary>
/// Cutoffs for how much of a loaded dependency graph is drawn. Zero means "no limit" for every value.
/// The graph is walked outward from the selected files (<see cref="DependencyGraph.Roots"/>) in the
/// graph's direction; in <see cref="GraphDirection.Both"/> the children side and the parents side are
/// walked separately.
/// </summary>
public sealed record GraphLimits
{
	/// <summary>No cutoffs: the whole graph.</summary>
	public static GraphLimits None { get; } = new();

	/// <summary>How many steps away from a selected file a file may be (1 = only the files it uses directly).</summary>
	public int MaxDepth { get; init; }

	/// <summary>How many files each file may show beneath it (the first ones by name).</summary>
	public int MaxBreadth { get; init; }

	/// <summary>
	/// How far side branches may grow off each selected file's main trunk (its longest chain of dependencies).
	/// 1 keeps the trunk with single-file nubs on it, 2 lets each nub have one more step, and so on.
	/// </summary>
	public int MaxBranchDepth { get; init; }

	/// <summary>Whether any cutoff is set.</summary>
	public bool Any => MaxDepth > 0 || MaxBreadth > 0 || MaxBranchDepth > 0;
}

/// <summary>A graph cut down by <see cref="GraphFilter"/> and how many files were left out.</summary>
/// <param name="Graph">The files and links to draw.</param>
/// <param name="HiddenNodes">How many of the loaded files are not in <paramref name="Graph"/>.</param>
public sealed record FilteredGraph( DependencyGraph Graph, int HiddenNodes );

/// <summary>Cuts a loaded dependency graph down to what the user asked to see; no server call.</summary>
public static class GraphFilter
{
	/// <summary>
	/// Applies <paramref name="limits"/>, then, when <paramref name="pathTargets"/> has files in the result,
	/// keeps only the files on a path from a selected file to one of them.
	/// </summary>
	public static FilteredGraph Apply( DependencyGraph graph, GraphDirection direction, GraphLimits? limits, IReadOnlyCollection<int>? pathTargets = null )
	{
		DependencyGraph result = graph;
		if( limits is { Any: true } )
			result = Limit( result, direction, limits );
		if( pathTargets is { Count: > 0 } )
			result = PathsTo( result, direction, pathTargets );
		return new FilteredGraph( result, graph.Nodes.Count - result.Nodes.Count );
	}

	/// <summary>Keeps the files within <paramref name="limits"/> of the selected files.</summary>
	public static DependencyGraph Limit( DependencyGraph graph, GraphDirection direction, GraphLimits limits )
	{
		if( !limits.Any || graph.Nodes.Count == 0 )
			return graph;

		Dictionary<int, GraphNode> byId = Index( graph );
		HashSet<int> keep = [];
		HashSet<GraphEdge> allowed = [];
		foreach( (Dictionary<int, List<int>> outward, bool forward) in Sides( graph, direction, byId ) )
			WalkSide( graph.Roots, outward, forward, limits, byId, keep, allowed );

		return FilterGraph( graph, keep, limits.MaxBreadth > 0 ? allowed : null );
	}

	/// <summary>
	/// Keeps the files on a path from a selected file to one of <paramref name="targets"/> (the targets and
	/// the selected files that reach them included). Targets not in the graph are ignored; when none is in
	/// it the graph is returned unchanged.
	/// </summary>
	public static DependencyGraph PathsTo( DependencyGraph graph, GraphDirection direction, IReadOnlyCollection<int> targets )
	{
		Dictionary<int, GraphNode> byId = Index( graph );
		List<int> present = [ .. targets.Where( byId.ContainsKey ).Distinct() ];
		if( present.Count == 0 )
			return graph;

		HashSet<int> keep = [];
		foreach( (Dictionary<int, List<int>> outward, bool _) in Sides( graph, direction, byId ) )
		{
			HashSet<int> fromRoots = Reach( graph.Roots.Where( byId.ContainsKey ), outward );
			Dictionary<int, List<int>> inward = Reverse( outward );
			HashSet<int> toTargets = Reach( present, inward );
			foreach( int id in fromRoots )
				if( toTargets.Contains( id ) )
					keep.Add( id );
		}
		// a target always stays, even when no selected file reaches it on this side
		foreach( int id in present )
			keep.Add( id );

		return FilterGraph( graph, keep );
	}

	// ------------------------------------------------------------------ phase steps

	/// <summary>
	/// Walks one side breadth first from the roots, building a spanning tree (each file hangs under the file
	/// that reached it first, so its depth is its shortest distance), honoring the depth and breadth cutoffs;
	/// then cuts side branches that grow too far off each root's trunk.
	/// </summary>
	private static void WalkSide(
		IReadOnlyList<int> roots,
		Dictionary<int, List<int>> outward,
		bool forward,
		GraphLimits limits,
		Dictionary<int, GraphNode> byId,
		HashSet<int> keep,
		HashSet<GraphEdge> allowed )
	{
		(Dictionary<int, int> depth, Dictionary<int, List<int>> treeChildren, List<int> order) = BuildSpanningTree( roots, outward, forward, limits, byId, allowed );
		if( limits.MaxBranchDepth <= 0 ) {
			keep.UnionWith( order );
			return;
		}
		PruneSideBranches( roots, depth, treeChildren, order, limits.MaxBranchDepth, keep );
	}

	private static (Dictionary<int, int> Depth, Dictionary<int, List<int>> Children, List<int> Order) BuildSpanningTree(
		IReadOnlyList<int> roots,
		Dictionary<int, List<int>> outward,
		bool forward,
		GraphLimits limits,
		Dictionary<int, GraphNode> byId,
		HashSet<GraphEdge> allowed )
	{
		Dictionary<int, int> depth = [];
		Dictionary<int, List<int>> treeChildren = [];
		List<int> order = [];
		Queue<int> queue = new();
		foreach( int root in roots )
		{
			if( byId.ContainsKey( root ) && depth.TryAdd( root, 0 ) )
			{
				queue.Enqueue( root );
				order.Add( root );
			}
		}

		while( queue.TryDequeue( out int id ) )
		{
			int d = depth[ id ];
			if( ( limits.MaxDepth > 0 && d >= limits.MaxDepth ) || !outward.TryGetValue( id, out List<int>? next ) )
				continue;
			int take = limits.MaxBreadth > 0 ? Math.Min( limits.MaxBreadth, next.Count ) : next.Count;
			for( int i = 0; i < take; i++ )
			{
				int n = next[ i ];
				allowed.Add( forward ? new GraphEdge( id, n ) : new GraphEdge( n, id ) );
				if( !depth.TryAdd( n, d + 1 ) )
					continue;
				AddAdj( treeChildren, id, n );
				queue.Enqueue( n );
				order.Add( n );
			}
		}
		return ( depth, treeChildren, order );
	}

	private static void PruneSideBranches(
		IReadOnlyList<int> roots,
		Dictionary<int, int> depth,
		Dictionary<int, List<int>> treeChildren,
		List<int> order,
		int maxBranchDepth,
		HashSet<int> keep )
	{
		// height of each spanning-tree subtree (longest chain below it), leaves first
		Dictionary<int, int> height = new( order.Count );
		for( int i = order.Count - 1; i >= 0; i-- )
		{
			int id = order[ i ];
			int h = 0;
			if( treeChildren.TryGetValue( id, out List<int>? kids ) )
			{
				foreach( int k in kids )
					h = Math.Max( h, height[ k ] + 1 );
			}
			height[ id ] = h;
		}

		// the trunk follows the tallest child from each root (ties: first by name); everything else is a
		// branch, kept while it is no more than maxBranchDepth steps off the trunk
		Stack<(int Id, int OffTrunk)> stack = new();
		HashSet<int> visited = [];
		foreach( int root in roots ) {
			if( depth.TryGetValue( root, out int d ) && d == 0 ) {
				stack.Push( ( root, 0 ) );
			}
		}
		while( stack.TryPop( out (int Id, int OffTrunk) item ) ) {
			(int id, int off) = item;
			if( !visited.Add( id ) ) {
				continue;
			}
			keep.Add( id );
			if( !treeChildren.TryGetValue( id, out List<int>? kids ) || kids.Count == 0 ) {
				continue;
			}
			int trunkChild = off == 0 ? kids.MaxBy( k => height[ k ] ) : -1;
			foreach( int k in kids ) {
				int kOff = k == trunkChild ? 0 : off + 1;
				if( kOff <= maxBranchDepth ) {
					stack.Push( ( k, kOff ) );
				}
			}
		}
	}

	private static DependencyGraph FilterGraph( DependencyGraph graph, HashSet<int> keep, HashSet<GraphEdge>? allowedEdges = null )
		=> graph with
		{
			Nodes = [ .. graph.Nodes.Where( n => keep.Contains( n.Id ) ) ],
			Edges =
			[
				.. graph.Edges.Where( e =>
					keep.Contains( e.Parent )
					&& keep.Contains( e.Child )
					&& ( allowedEdges is null || allowedEdges.Contains( e ) ) ),
			],
		};

	// ------------------------------------------------------------------ helpers

	private static Dictionary<int, GraphNode> Index( DependencyGraph graph )
	{
		Dictionary<int, GraphNode> byId = new( graph.Nodes.Count );
		for( int i = 0; i < graph.Nodes.Count; i++ )
			byId[ graph.Nodes[ i ].Id ] = graph.Nodes[ i ];
		return byId;
	}

	/// <summary>The outward adjacency per side (neighbors sorted by name), and whether outward follows parent → child.</summary>
	private static IEnumerable<(Dictionary<int, List<int>> Outward, bool Forward)> Sides( DependencyGraph graph, GraphDirection direction, Dictionary<int, GraphNode> byId )
	{
		if( direction is GraphDirection.Children or GraphDirection.Both )
			yield return (Adjacency( graph, byId, forward: true ), true);
		if( direction is GraphDirection.Parents or GraphDirection.Both )
			yield return (Adjacency( graph, byId, forward: false ), false);
	}

	private static void AddAdj( Dictionary<int, List<int>> map, int key, int value, bool dedup = false )
	{
		if( !map.TryGetValue( key, out List<int>? list ) )
			map[ key ] = list = [];
		if( !dedup || !list.Contains( value ) )
			list.Add( value );
	}

	private static Dictionary<int, List<int>> Adjacency( DependencyGraph graph, Dictionary<int, GraphNode> byId, bool forward )
	{
		Dictionary<int, List<int>> adj = [];
		for( int i = 0; i < graph.Edges.Count; i++ )
		{
			GraphEdge e = graph.Edges[ i ];
			if( e.Parent == e.Child || !byId.ContainsKey( e.Parent ) || !byId.ContainsKey( e.Child ) )
				continue;
			AddAdj( adj, forward ? e.Parent : e.Child, forward ? e.Child : e.Parent, dedup: true );
		}
		foreach( List<int> list in adj.Values )
			list.Sort( ( a, b ) =>
			{
				int byName = StringComparer.OrdinalIgnoreCase.Compare( byId[ a ].Name, byId[ b ].Name );
				return byName != 0 ? byName : a.CompareTo( b );
			} );
		return adj;
	}

	private static Dictionary<int, List<int>> Reverse( Dictionary<int, List<int>> adj )
	{
		Dictionary<int, List<int>> rev = [];
		foreach( (int from, List<int> tos) in adj )
		{
			foreach( int to in tos )
				AddAdj( rev, to, from );
		}
		return rev;
	}

	private static HashSet<int> Reach( IEnumerable<int> starts, Dictionary<int, List<int>> adj )
	{
		HashSet<int> seen = [];
		Stack<int> stack = new();
		foreach( int s in starts )
			if( seen.Add( s ) )
				stack.Push( s );
		while( stack.Count > 0 )
		{
			int id = stack.Pop();
			if( !adj.TryGetValue( id, out List<int>? next ) )
				continue;
			foreach( int n in next )
				if( seen.Add( n ) )
					stack.Push( n );
		}
		return seen;
	}
}