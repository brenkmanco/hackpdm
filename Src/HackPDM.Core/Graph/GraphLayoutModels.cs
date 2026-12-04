namespace HackPDM.Core.Graph;

/// <summary>Spacing and node sizes for <see cref="GraphLayout"/>, in device-independent pixels.</summary>
public sealed record LayoutOptions
{
	public static LayoutOptions Default { get; } = new();

	public double ColumnGap { get; init; } = 120;
	public double RowGap { get; init; } = 28;
	public double Margin { get; init; } = 40;
	/// <summary>The size of the smallest file's box (10 KB and below).</summary>
	public double MinWidth { get; init; } = 170;
	public double MinHeight { get; init; } = 60;
	/// <summary>The size of the largest file's box (100 MB and above).</summary>
	public double MaxWidth { get; init; } = 290;
	public double MaxHeight { get; init; } = 128;
}

/// <summary>Where one file's box is drawn.</summary>
/// <param name="Node">The file.</param>
/// <param name="Layer">Its column: 0 for the selected files, positive for children, negative for parents.</param>
/// <param name="IsRoot">Whether it is one of the selected files.</param>
public sealed record NodeBox( GraphNode Node, int Layer, double X, double Y, double Width, double Height, bool IsRoot )
{
	/// <summary>The input port: the middle of the left side (where links from parents arrive).</summary>
	public (double X, double Y) InPort => (X, Y + Height / 2);
	/// <summary>The output port: the middle of the right side (where links to children leave).</summary>
	public (double X, double Y) OutPort => (X + Width, Y + Height / 2);
}

/// <summary>
/// A link drawn from a parent's output port to a child's input port, optionally passing through
/// intermediate <see cref="BendPoints"/> that route multi-layer or cycle links around intervening boxes.
/// </summary>
public sealed record EdgeRoute( GraphEdge Edge, double FromX, double FromY, double ToX, double ToY )
{
	/// <summary>Optional intermediate waypoints (empty for direct adjacent-column links).</summary>
	public IReadOnlyList<(double X, double Y)> BendPoints { get; init; } = [];
}

/// <summary>A laid-out graph: boxes, links and the size of the area they cover.</summary>
public sealed record GraphLayoutResult( IReadOnlyList<NodeBox> Nodes, IReadOnlyList<EdgeRoute> Edges, double Width, double Height )
{
	private Dictionary<int, NodeBox>? _byId;

	internal GraphLayoutResult(
		IReadOnlyList<NodeBox> nodes,
		IReadOnlyList<EdgeRoute> edges,
		double width,
		double height,
		Dictionary<int, NodeBox> byId )
		: this( nodes, edges, width, height ) => _byId = byId;

	public static GraphLayoutResult Empty { get; } = new( [], [], 0, 0 );

	/// <summary>The box of file <paramref name="id"/>; null when it is not in the graph.</summary>
	public NodeBox? Find( int id )
	{
		if( Nodes.Count == 0 )
			return null;
		if( _byId is null )
		{
			Dictionary<int, NodeBox> map = new( Nodes.Count );
			for( int i = 0; i < Nodes.Count; i++ )
				map.TryAdd( Nodes[ i ].Node.Id, Nodes[ i ] );
			_byId = map;
		}
		return _byId.GetValueOrDefault( id );
	}

	public bool Equals( GraphLayoutResult? other )
		=> other is not null
			&& ReferenceEquals( Nodes, other.Nodes )
			&& ReferenceEquals( Edges, other.Edges )
			&& Width.Equals( other.Width )
			&& Height.Equals( other.Height );

	public override int GetHashCode() => HashCode.Combine( Nodes, Edges, Width, Height );
}
