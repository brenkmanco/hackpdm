using System.ComponentModel;

using HackPDM.Core.Odoo;

namespace HackPDM.Core.Graph;

/// <summary>Which dependencies a graph shows, from the selected files.</summary>
public enum GraphDirection
{
	/// <summary>The files the selected files use; the selected files are on the left.</summary>
	Children,
	/// <summary>The files that use the selected files; the selected files are on the right.</summary>
	Parents,
	/// <summary>Both; the selected files are in the middle.</summary>
	Both,
}

/// <summary>One file in a dependency graph.</summary>
/// <param name="Id">The hp.entry id.</param>
/// <param name="Name">The file name, with its extension.</param>
/// <param name="Ext">The extension, lower case, without the dot.</param>
/// <param name="Size">The latest version's size in bytes.</param>
/// <param name="Category">The file type's category name; empty when none.</param>
/// <param name="VersionId">The latest hp.version id; 0 when none.</param>
/// <param name="Deleted">Whether the file is logically deleted.</param>
/// <param name="CheckedOut">Whether someone has it checked out.</param>
/// <param name="Path">The server path ("root\a\b.sldprt").</param>
[Bindable( true )]
public sealed record GraphNode( int Id, string Name, string Ext, long Size, string Category, int VersionId, bool Deleted, bool CheckedOut, string Path )
{
	/// <summary>Who has it checked out; empty when nobody.</summary>
	public string CheckoutUser { get; init; } = "";
	/// <summary>The file type's description ("SolidWorks part"); empty when unknown.</summary>
	public string TypeName { get; init; } = "";
	/// <summary>When the latest version's file was last changed, as the server writes it (UTC, "yyyy-MM-dd HH:mm:ss"); empty when unknown.</summary>
	public string Modified { get; init; } = "";
	/// <summary>How many versions the file has.</summary>
	public int Versions { get; init; }
}

/// <summary>A dependency: <paramref name="Parent"/>'s latest version uses <paramref name="Child"/>.</summary>
[Bindable( true )]
public readonly record struct GraphEdge( int Parent, int Child );

/// <summary>The files around the selected ones (<see cref="Roots"/>) and how they depend on each other.</summary>
/// <param name="Roots">The selected files' ids, in selection order.</param>
/// <param name="Nodes">Every file in the graph, the roots included.</param>
/// <param name="Edges">Parent-to-child dependencies between those files.</param>
/// <param name="Truncated">Whether the server stopped early (too deep or too many files).</param>
[Bindable( true )]
public sealed record DependencyGraph( IReadOnlyList<int> Roots, IReadOnlyList<GraphNode> Nodes, IReadOnlyList<GraphEdge> Edges, bool Truncated )
{
	/// <summary>A graph with nothing in it.</summary>
	public static DependencyGraph Empty { get; } = new( [], [], [], false );
}

/// <summary>Loads dependency graphs from the server (<c>hp.entry.dependency_graph</c>).</summary>
public static class DependencyGraphLoader
{
	/// <summary>The files the selected files use, are used by, or both.</summary>
	/// <param name="entryIds">The selected files (hp.entry ids).</param>
	/// <param name="direction">Which dependencies to follow.</param>
	/// <param name="token">Cancels the call.</param>
	/// <returns>The graph (empty for no files); or the server's error.</returns>
	/// <exception cref="OperationCanceledException"><paramref name="token"/> was cancelled.</exception>
	public static ValueTask<Result<DependencyGraph>> LoadAsync( IReadOnlyList<int> entryIds, GraphDirection direction, CancellationToken token = default )
		=> entryIds.Count == 0
			? ValueTask.FromResult( Result<DependencyGraph>.Success( DependencyGraph.Empty ) )
			: LoadSlowAsync( entryIds, direction, token );

	private static async ValueTask<Result<DependencyGraph>> LoadSlowAsync( IReadOnlyList<int> entryIds, GraphDirection direction, CancellationToken token )
	{
		string dir = direction switch
		{
			GraphDirection.Children => "children",
			GraphDirection.Parents => "parents",
			_ => "both",
		};
		Result<OdooRow> reply = await OdooRpc.ExecuteAsync<OdooRow>( "hp.entry", "dependency_graph",
			[ entryIds, dir ], OdooRpc.LongTimeout * 3, token ).ConfigureAwait( false );
		return reply.Ok && reply.Value is not null
			? Result<DependencyGraph>.Success( Parse( reply.Value ) )
			: Result<DependencyGraph>.Fail( reply.Error ?? "empty dependency graph response" );
	}

	/// <summary>Builds a <see cref="DependencyGraph"/> from the server's reply; missing or malformed parts are left out.</summary>
	public static DependencyGraph Parse( IReadOnlyDictionary<string, object?> reply )
	{
		IEnumerable<object?>? rawNodes = reply.GetValueOrDefault( "nodes" ) as IEnumerable<object?>;
		List<GraphNode> nodes = rawNodes is ICollection<object?> nodeCol ? new( nodeCol.Count ) : [];
		if( rawNodes is not null )
		{
			foreach( object? row in rawNodes )
			{
				if( row is not IReadOnlyDictionary<string, object?> n || n.Int( "id" ) is not int id )
					continue;
				string ext = ( n.Text( "ext" ) ?? "" ).ToLowerInvariant();
				nodes.Add( new GraphNode( id, n.Text( "name" ) ?? "", ext, n.Long( "size" ),
					n.Text( "category" ) ?? "", n.Int( "version_id" ) ?? 0, n.Bool( "deleted" ), n.Bool( "checked_out" ), n.Text( "path" ) ?? "" )
				{
					CheckoutUser = n.Text( "checkout_user" ) ?? "",
					TypeName = n.Text( "type" ) ?? "",
					Modified = n.Text( "modified" ) ?? "",
					Versions = n.Int( "versions" ) ?? 0,
				} );
			}
		}

		IEnumerable<object?>? rawEdges = reply.GetValueOrDefault( "edges" ) as IEnumerable<object?>;
		List<GraphEdge> edges = rawEdges is ICollection<object?> edgeCol ? new( edgeCol.Count ) : [];
		if( rawEdges is not null )
		{
			foreach( object? pair in rawEdges )
			{
				if( pair is IList<object?> { Count: 2 } p && OdooValues.AsInt( p[ 0 ] ) is int parent && OdooValues.AsInt( p[ 1 ] ) is int child )
					edges.Add( new GraphEdge( parent, child ) );
			}
		}
		return new DependencyGraph( OdooValues.Ids( reply.GetValueOrDefault( "roots" ) ), nodes, edges, reply.GetValueOrDefault( "truncated" ) is true );
	}
}
