using System.ComponentModel;

namespace HackPDM.Core.Pdm;

/// <summary>Identifies a folder selected in the directory tree without holding UI types.</summary>
[Bindable( true )]
public sealed record DirectoryRef( string Name, int DirectoryId, string TreePath, bool IsRemoteOnly );

/// <summary>One folder in the merged remote + local directory tree.</summary>
[Bindable( true )]
public sealed class DirectoryNode( string name, int directoryId = 0 )
{
	private static readonly Comparison<DirectoryNode> ByNameIgnoreCase =
		static ( a, b ) => StringComparer.OrdinalIgnoreCase.Compare( a.Name, b.Name );
	private static readonly IComparer<DirectoryNode> NameComparer = Comparer<DirectoryNode>.Create( ByNameIgnoreCase );

	public string Name { get; } = name;
	public int DirectoryId { get; } = directoryId;
	public bool ExistsLocally { get; set; }
	public bool ChildrenLoaded { get; set; }
	public bool HasChildrenHint { get; set; }
	public List<DirectoryNode> Children { get; } = [];
	public bool IsRemote => this.DirectoryId != 0;
	public bool HasSubfolders => this.Children.Count > 0 || ( !this.ChildrenLoaded && this.HasChildrenHint );

	public DirectoryNode? FindChild( string childName )
	{
		DirectoryNode? fallback = null;
		bool checkIgnoreCase = !OperatingSystem.IsWindows();
		foreach( DirectoryNode child in Children )
		{
			if( string.Equals( child.Name, childName, PwaPaths.PathComparison ) )
				return child;
			if( checkIgnoreCase && fallback is null
				&& string.Equals( child.Name, childName, StringComparison.OrdinalIgnoreCase ) )
				fallback = child;
		}
		return fallback;
	}

	public DirectoryNode? FindBySegments( ReadOnlySpan<string> segmentsBelowRoot )
	{
		DirectoryNode current = this;
		foreach( string segment in segmentsBelowRoot )
		{
			if( current.FindChild( segment ) is not { } next )
				return null;
			current = next;
		}
		return current;
	}

	public bool EnsureLocalPath( ReadOnlySpan<string> segmentsBelowRoot )
	{
		bool changed = !ExistsLocally;
		ExistsLocally = true;
		DirectoryNode current = this;
		foreach( string segment in segmentsBelowRoot )
		{
			DirectoryNode? child = current.FindChild( segment );
			if( child is null )
			{
				child = new DirectoryNode( segment ) { ExistsLocally = true };
				int idx = current.Children.BinarySearch( child, NameComparer );
				current.Children.Insert( idx < 0 ? ~idx : idx, child );
				current.HasChildrenHint = true;
				changed = true;
			}
			else if( !child.ExistsLocally )
			{
				child.ExistsLocally = true;
				changed = true;
			}
			current = child;
		}
		return changed;
	}

	public bool MarkLocalDeleted( ReadOnlySpan<string> segmentsBelowRoot )
	{
		if( segmentsBelowRoot.IsEmpty )
			return false;
		DirectoryNode? parent = FindBySegments( segmentsBelowRoot[ ..^1 ] );
		DirectoryNode? target = parent?.FindChild( segmentsBelowRoot[ ^1 ] );
		if( parent is null || target is null )
			return false;
		if( !target.IsRemote ) {
			bool removed = parent.Children.Remove( target );
			if( removed && ( parent.ChildrenLoaded || ( !parent.IsRemote && parent.Children.Count == 0 ) ) ) {
				parent.HasChildrenHint = parent.Children.Count > 0;
			}
			return removed;
		}
		return ClearLocalRecursive( target );
	}

	/// <summary>
	/// Replaces this node's direct child layer with <paramref name="freshChildren"/> while preserving
	/// already-loaded subtrees for matching children, sorting case-insensitively, and marking this layer loaded.
	/// </summary>
	public bool MergeChildrenLayer( IReadOnlyList<DirectoryNode> freshChildren )
	{
		ArgumentNullException.ThrowIfNull( freshChildren );

		bool wasLoaded = this.ChildrenLoaded;
		bool wasHasChildrenHint = this.HasChildrenHint;
		List<DirectoryNode> previousChildren = [ .. this.Children ];

		Dictionary<int, DirectoryNode> existingById = new();
		Dictionary<string, DirectoryNode> existingByExactName = new( previousChildren.Count, PwaPaths.PathComparer );
		Dictionary<string, DirectoryNode> existingByIgnoreCase = new( previousChildren.Count, StringComparer.OrdinalIgnoreCase );
		foreach( DirectoryNode existing in previousChildren ) {
			if( existing.IsRemote ) {
				existingById.TryAdd( existing.DirectoryId, existing );
			}
			existingByExactName.TryAdd( existing.Name, existing );
			existingByIgnoreCase.TryAdd( existing.Name, existing );
		}

		bool changed = !wasLoaded;
		List<DirectoryNode> merged = new( freshChildren.Count );
		HashSet<DirectoryNode> consumed = new( ReferenceEqualityComparer.Instance );

		for( int i = 0; i < freshChildren.Count; i++ ) {
			DirectoryNode fresh = freshChildren[ i ];
			DirectoryNode? existing = MatchExistingChild( fresh, existingById, existingByExactName, existingByIgnoreCase, consumed );
			if( existing is not null ) {
				consumed.Add( existing );
				merged.Add( MergeMatchedChild( existing, fresh, ref changed ) );
			} else {
				merged.Add( fresh );
				changed = true;
			}
		}

		merged.Sort( ByNameIgnoreCase );
		if( !changed ) {
			changed = HasLayerMembershipChanged( previousChildren, merged );
		}

		this.Children.Clear();
		this.Children.AddRange( merged );
		this.HasChildrenHint = this.Children.Count > 0;
		this.ChildrenLoaded = true;
		return changed || wasHasChildrenHint != this.HasChildrenHint;
	}

	private static DirectoryNode? MatchExistingChild(
		DirectoryNode fresh,
		Dictionary<int, DirectoryNode> existingById,
		Dictionary<string, DirectoryNode> existingByExactName,
		Dictionary<string, DirectoryNode> existingByIgnoreCase,
		HashSet<DirectoryNode> consumed )
	{
		if( fresh.IsRemote && existingById.TryGetValue( fresh.DirectoryId, out DirectoryNode? byId ) && !consumed.Contains( byId ) ) {
			return byId;
		}
		if( existingByExactName.TryGetValue( fresh.Name, out DirectoryNode? byExact ) && !consumed.Contains( byExact ) ) {
			return byExact;
		}
		if( existingByIgnoreCase.TryGetValue( fresh.Name, out DirectoryNode? byCi )
			&& !consumed.Contains( byCi )
			&& ( fresh.IsRemote || byCi.IsRemote ) ) {
			return byCi;
		}
		return null;
	}

	private static DirectoryNode MergeMatchedChild( DirectoryNode existing, DirectoryNode fresh, ref bool changed )
	{
		bool existingChildrenLoaded = existing.ChildrenLoaded;
		if( existingChildrenLoaded && existing.Children.Count == 0 && fresh.HasChildrenHint ) {
			existingChildrenLoaded = false;
			changed = true;
		}
		bool nextHasChildrenHint = existingChildrenLoaded
			? existing.Children.Count > 0
			: fresh.HasChildrenHint;

		if( existing.DirectoryId == fresh.DirectoryId
			&& string.Equals( existing.Name, fresh.Name, StringComparison.Ordinal ) ) {
			if( existing.ChildrenLoaded != existingChildrenLoaded ) {
				existing.ChildrenLoaded = existingChildrenLoaded;
				changed = true;
			}
			if( existing.ExistsLocally != fresh.ExistsLocally ) {
				existing.ExistsLocally = fresh.ExistsLocally;
				changed = true;
			}
			if( existing.HasChildrenHint != nextHasChildrenHint ) {
				existing.HasChildrenHint = nextHasChildrenHint;
				changed = true;
			}
			return existing;
		}

		// Directory ID or canonical name casing changed (e.g., local-only folder promoted to remote).
		DirectoryNode promoted = new( fresh.Name, fresh.DirectoryId )
		{
			ExistsLocally = fresh.ExistsLocally,
			ChildrenLoaded = existingChildrenLoaded,
			HasChildrenHint = nextHasChildrenHint,
		};
		if( existing.Children.Count > 0 ) {
			promoted.Children.AddRange( existing.Children );
		}
		changed = true;
		return promoted;
	}

	private static bool HasLayerMembershipChanged( List<DirectoryNode> previous, List<DirectoryNode> next )
	{
		if( previous.Count != next.Count ) {
			return true;
		}
		for( int i = 0; i < previous.Count; i++ ) {
			if( !ReferenceEquals( previous[ i ], next[ i ] ) ) {
				return true;
			}
		}
		return false;
	}

	public void SortRecursive()
	{
		Children.Sort( ByNameIgnoreCase );
		foreach( DirectoryNode child in Children )
			child.SortRecursive();
	}

	public int CountRecursive() => 1 + Children.Sum( static c => c.CountRecursive() );

	public DirectoryNode? Filter( string? query )
	{
		string term = query?.Trim() ?? "";
		return term.Length == 0 ? this : FilterNode( this, term, isRoot: true );
	}

	private static bool ClearLocalRecursive( DirectoryNode node )
	{
		bool changed = node.ExistsLocally;
		node.ExistsLocally = false;
		for( int i = node.Children.Count - 1; i >= 0; i-- )
		{
			DirectoryNode child = node.Children[ i ];
			if( !child.IsRemote )
			{
				node.Children.RemoveAt( i );
				changed = true;
			}
			else
			{
				changed |= ClearLocalRecursive( child );
			}
		}
		if( node.ChildrenLoaded && node.Children.Count == 0 ) {
			node.HasChildrenHint = false;
		}
		return changed;
	}

	private static DirectoryNode? FilterNode( DirectoryNode node, string term, bool isRoot )
	{
		List<DirectoryNode>? matched = null;
		foreach( DirectoryNode child in node.Children )
		{
			if( FilterNode( child, term, isRoot: false ) is { } kept )
				( matched ??= [] ).Add( kept );
		}
		if( matched is not null )
		{
			DirectoryNode copy = Clone( node, deep: false );
			copy.Children.AddRange( matched );
			return copy;
		}
		return ( !isRoot || node.Children.Count == 0 ) && node.Name.Contains( term, StringComparison.OrdinalIgnoreCase )
			? Clone( node, deep: true )
			: null;
	}

	private static DirectoryNode Clone( DirectoryNode node, bool deep )
	{
		DirectoryNode copy = new( node.Name, node.DirectoryId )
		{
			ExistsLocally = node.ExistsLocally,
			ChildrenLoaded = node.ChildrenLoaded,
			HasChildrenHint = node.HasChildrenHint,
		};
		if( deep )
		{
			foreach( DirectoryNode child in node.Children )
				copy.Children.Add( Clone( child, deep: true ) );
		}
		return copy;
	}
}

/// <summary>Merges local-only folders into a server directory tree.</summary>
public static class DirectoryTreeMerger
{
	public static void AddLocalDirectories( DirectoryNode root, IEnumerable<string> localTreePaths )
	{
		Dictionary<DirectoryNode, (Dictionary<string, DirectoryNode> Exact, Dictionary<string, DirectoryNode> RemoteCi)>
			childMaps = [];
		foreach( string path in localTreePaths )
		{
			DirectoryNode node = root;
			string[] segments = path.Split( PwaPaths.AnySeparator, StringSplitOptions.RemoveEmptyEntries );
			for( int i = 1; i < segments.Length; i++ )
			{
				string segment = segments[ i ];
				if( !childMaps.TryGetValue( node, out var pair ) )
				{
					Dictionary<string, DirectoryNode> exactMap = new( node.Children.Count, PwaPaths.PathComparer );
					Dictionary<string, DirectoryNode> remoteMap = new( StringComparer.OrdinalIgnoreCase );
					foreach( DirectoryNode existing in node.Children )
					{
						exactMap.TryAdd( existing.Name, existing );
						if( existing.IsRemote )
							remoteMap.TryAdd( existing.Name, existing );
					}
					pair = childMaps[ node ] = ( exactMap, remoteMap );
				}
				if( !pair.Exact.TryGetValue( segment, out DirectoryNode? child )
					&& !pair.RemoteCi.TryGetValue( segment, out child ) )
				{
					child = new DirectoryNode( segment );
					node.Children.Add( child );
					node.HasChildrenHint = true;
					pair.Exact[ segment ] = child;
				}
				child.ExistsLocally = true;
				node = child;
			}
		}
	}
}