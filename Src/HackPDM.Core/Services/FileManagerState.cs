using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;

using HackPDM.Core.Graph;
using HackPDM.Core.Pdm;

namespace HackPDM.Core.Services;

public sealed record GraphViewSnapshot
{
	private readonly IReadOnlyList<int> _roots = ImmutableArray<int>.Empty;
	private readonly IReadOnlyList<int> _pathTargets = ImmutableArray<int>.Empty;

	public GraphViewSnapshot(
		GraphDirection Direction, IReadOnlyList<int> Roots, IReadOnlyList<int> PathTargets,
		string? SelectedFolderPath, DependencyGraph? Graph )
	{
		this.Direction = Direction;
		this.Roots = Roots;
		this.PathTargets = PathTargets;
		this.SelectedFolderPath = SelectedFolderPath;
		this.Graph = Graph;
	}

	public GraphDirection Direction { get; init; }
	public IReadOnlyList<int> Roots {
		get => this._roots;
		init => this._roots = CopyIds( value );
	}
	public IReadOnlyList<int> PathTargets {
		get => this._pathTargets;
		init => this._pathTargets = CopyIds( value );
	}
	public string? SelectedFolderPath { get; init; }
	public DependencyGraph? Graph { get; init; }

	private static IReadOnlyList<int> CopyIds( IReadOnlyList<int>? ids )
		=> ids is null or { Count: 0 } ? ImmutableArray<int>.Empty : ImmutableArray.CreateRange( ids );
}

[Flags]
public enum FileManagerRefresh
{
	None = 0,
	Entries = 1,
	Tree = 2,
	All = Entries | Tree,
}

/// <summary>Session-scoped file manager context preserved across page navigation.</summary>
public sealed class FileManagerState
{
	public const int MaxCachedEntries = 5000;
	public const int MaxCachedFolders = 32;
	public const int MaxTotalCachedEntries = 25_000;

	private sealed record PendingLocateRequest( IReadOnlyList<string> Segments, string? FileName, bool NotifyOnFailure );
	private readonly record struct EntryCacheKey( string NormalizedPath, bool IncludeDeleted );

	private sealed class EntryCacheKeyComparer : IEqualityComparer<EntryCacheKey>
	{
		public static EntryCacheKeyComparer Instance { get; } = new();

		public bool Equals( EntryCacheKey x, EntryCacheKey y )
			=> x.IncludeDeleted == y.IncludeDeleted
				&& string.Equals( x.NormalizedPath, y.NormalizedPath, StringComparison.OrdinalIgnoreCase );

		public int GetHashCode( EntryCacheKey obj )
			=> HashCode.Combine(
				StringComparer.OrdinalIgnoreCase.GetHashCode( obj.NormalizedPath ),
				obj.IncludeDeleted );
	}

	private sealed class CachedFolderEntry( EntryCacheKey key, EntryListResult result )
	{
		public EntryCacheKey Key { get; } = key;
		public EntryListResult Result { get; set; } = result;
		public bool IsStale { get; set; }
	}

	private readonly Lock _cacheLock = new();
	private readonly LinkedList<CachedFolderEntry> _entryLru = new();
	private readonly Dictionary<EntryCacheKey, LinkedListNode<CachedFolderEntry>> _entryIndex = new( EntryCacheKeyComparer.Instance );
	private int _totalCachedRows;
	private int _stale;
	private int _staleVersion;
	private int _livePages;
	private DirectoryNode? _tree;
	private string? _selectedPath;
	private IReadOnlyList<int>? _pendingGraphRoots;
	private GraphViewSnapshot? _savedGraph;
	private PendingLocateRequest? _pendingLocate;

	public DirectoryNode? Tree {
		get => Volatile.Read( ref this._tree );
		set {
			lock( this.TreeLock ) {
				Volatile.Write( ref this._tree, value );
			}
		}
	}
	public Lock TreeLock { get; } = new();
	public DirectoryRef? SelectedDirectory { get; set; }
	public string? SelectedPath {
		get => Volatile.Read( ref this._selectedPath );
		set => Volatile.Write( ref this._selectedPath, value );
	}
	public HashSet<string> ExpandedPaths { get; } = new( StringComparer.OrdinalIgnoreCase );
	public IReadOnlyList<string> SelectedEntryNames { get; set; } = [];
	public string? SelectedDetailTab { get; set; }
	public bool ShowInactive { get; set; }
	public bool IsGroupingEnabled { get; set; }
	public string? GroupField { get; set; }
	public (string Field, bool Descending)? Sort { get; set; }
	public FileManagerRefresh Stale => ( FileManagerRefresh )Volatile.Read( ref this._stale );
	public int StaleVersion => Volatile.Read( ref this._staleVersion );
	public int LivePages {
		get => Volatile.Read( ref this._livePages );
		set => Volatile.Write( ref this._livePages, value );
	}
	public IReadOnlyList<int>? PendingGraphRoots {
		get => Volatile.Read( ref this._pendingGraphRoots );
		set => Volatile.Write( ref this._pendingGraphRoots, value );
	}
	public GraphViewSnapshot? SavedGraph {
		get => Volatile.Read( ref this._savedGraph );
		set {
			lock( this._cacheLock ) {
				Volatile.Write( ref this._savedGraph, value );
			}
		}
	}

	public event Func<IReadOnlyList<string>, string?, Task>? LocateRequested;
	public event Func<IReadOnlyList<string>, string?, bool, Task>? LocateWithOptionsRequested;

	public (IReadOnlyList<string> Segments, string? FileName)? PendingLocate
		=> Volatile.Read( ref this._pendingLocate ) is { } pending ? (pending.Segments, pending.FileName) : null;

	public IReadOnlyList<int>? TakePendingGraphRoots()
	{
		return Interlocked.Exchange( ref this._pendingGraphRoots, null );
	}

	public void RememberEntries( string? treePath, bool includeDeleted, EntryListResult result )
	{
		this.RememberEntries( treePath, includeDeleted, result, Volatile.Read( ref this._staleVersion ) );
	}

	public void RememberEntries( string? treePath, bool includeDeleted, EntryListResult result, int expectedStaleVersion )
	{
		ArgumentNullException.ThrowIfNull( result );
		string? normalizedPath = NormalizeTreePathKey( treePath );
		lock( this._cacheLock ) {
			bool stillCurrent = Volatile.Read( ref this._staleVersion ) == expectedStaleVersion;
			if( stillCurrent ) {
				this.ClearStaleBitLocked( FileManagerRefresh.Entries );
			}

			if( normalizedPath is null ) {
				return;
			}

			EntryCacheKey key = new( normalizedPath, includeDeleted );
			if( result.Rows.Count > MaxCachedEntries ) {
				if( this._entryIndex.Remove( key, out LinkedListNode<CachedFolderEntry>? oversized ) ) {
					this._entryLru.Remove( oversized );
					this._totalCachedRows -= oversized.Value.Result.Rows.Count;
				}
				return;
			}

			if( this._entryIndex.TryGetValue( key, out LinkedListNode<CachedFolderEntry>? existing ) ) {
				this._totalCachedRows -= existing.Value.Result.Rows.Count;
				existing.Value.Result = result;
				existing.Value.IsStale = !stillCurrent;
				this._totalCachedRows += result.Rows.Count;
				this.MoveToFrontLocked( existing );
			} else {
				CachedFolderEntry cachedEntry = new( key, result ) { IsStale = !stillCurrent };
				LinkedListNode<CachedFolderEntry> created = new( cachedEntry );
				this._entryLru.AddFirst( created );
				this._entryIndex[ key ] = created;
				this._totalCachedRows += result.Rows.Count;
			}

			this.EvictOverflowLocked();
		}
	}

	public bool TryGetEntries( string? treePath, bool includeDeleted, [MaybeNullWhen( false )] out EntryListResult result )
	{
		if( NormalizeTreePathKey( treePath ) is not { } normalizedPath ) {
			result = null;
			return false;
		}

		EntryCacheKey key = new( normalizedPath, includeDeleted );
		lock( this._cacheLock ) {
			if( ( ( FileManagerRefresh )this._stale & FileManagerRefresh.Entries ) == 0
				&& this._entryIndex.TryGetValue( key, out LinkedListNode<CachedFolderEntry>? node )
				&& !node.Value.IsStale ) {
				this.MoveToFrontLocked( node );
				result = node.Value.Result;
				return true;
			}
		}

		result = null;
		return false;
	}

	public bool TryGetCachedEntries(
		string? treePath,
		bool includeDeleted,
		[MaybeNullWhen( false )] out EntryListResult result,
		out bool isStale )
	{
		if( NormalizeTreePathKey( treePath ) is not { } normalizedPath ) {
			result = null;
			isStale = false;
			return false;
		}

		EntryCacheKey key = new( normalizedPath, includeDeleted );
		lock( this._cacheLock ) {
			if( !this._entryIndex.TryGetValue( key, out LinkedListNode<CachedFolderEntry>? node ) ) {
				result = null;
				isStale = false;
				return false;
			}

			this.MoveToFrontLocked( node );
			result = node.Value.Result;
			isStale = node.Value.IsStale;
			return true;
		}
	}

	/// <summary>
	/// Marks cached entry lists for <paramref name="treePath"/> stale without evicting them or affecting siblings.
	/// When <paramref name="includeDescendants"/> is <c>true</c>, also marks cached descendant folders stale.
	/// </summary>
	public void InvalidateEntries( string? treePath, bool includeDescendants = false )
	{
		if( includeDescendants ) {
			if( !string.IsNullOrWhiteSpace( treePath ) ) {
				_ = this.MarkSubtreeEntriesStale( treePath );
			}
			return;
		}
		_ = this.MarkFolderEntriesStale( treePath );
	}

	/// <summary>Marks a single <see cref="DirectoryNode"/> layer in <see cref="Tree"/> unloaded without wiping the tree.</summary>
	public void InvalidateTreeLayer( string? parentTreePath )
	{
		if( string.IsNullOrWhiteSpace( parentTreePath ) ) {
			return;
		}

		lock( this.TreeLock ) {
			DirectoryNode? tree = Volatile.Read( ref this._tree );
			if( tree is null ) {
				return;
			}
			string[] segments = ResolveTreeSegments( tree, parentTreePath );
			if( tree.FindBySegments( segments ) is { } target ) {
				target.ChildrenLoaded = false;
			}
		}
	}

	public void MarkStale( FileManagerRefresh what )
	{
		if( what == FileManagerRefresh.None ) {
			return;
		}

		lock( this._cacheLock ) {
			Interlocked.Increment( ref this._staleVersion );
			this.SetStaleBitsLocked( what );
			if( ( what & FileManagerRefresh.Entries ) != 0 ) {
				for( LinkedListNode<CachedFolderEntry>? node = this._entryLru.First; node is not null; node = node.Next ) {
					node.Value.IsStale = true;
				}
			}
			this.ClearSavedGraphLocked();
		}
	}

	public void TreeRefreshed( DirectoryNode tree )
	{
		lock( this.TreeLock ) {
			Volatile.Write( ref this._tree, tree );
		}
		lock( this._cacheLock ) {
			this.ClearStaleBitLocked( FileManagerRefresh.Tree );
		}
	}

	public void LocalFilesChanged( IReadOnlyList<LocalFileChange>? changes )
	{
		if( this.LivePages > 0 ) {
			return;
		}
		if( changes is null || changes.Count > 250 ) {
			this.MarkStale( FileManagerRefresh.All );
			return;
		}

		bool treeAffected = false;
		bool selectedEntriesAffected = false;
		foreach( LocalFileChange change in changes ) {
			string? selectedPath = this.SelectedPath;
			string? itemPath = PwaPaths.ToServerName( change.FullPath );
			bool isDir = change.IsDirectory
				|| ( change.Kind != LocalChangeKind.Deleted && Directory.Exists( change.FullPath ) )
				|| ( change.Kind == LocalChangeKind.Deleted && this.TreeContainsPath( itemPath ) );

			if( isDir ) {
				treeAffected = true;
				if( itemPath is not null ) {
					this.InvalidateTreeLayer( ParentTreePathOf( itemPath ) );
					bool markedSubtree = this.MarkSubtreeEntriesStale( itemPath );
					if( ( selectedPath is not null && PwaPaths.IsSameOrAncestorTreePath( itemPath, selectedPath ) )
						|| ( selectedPath is null && markedSubtree ) ) {
						selectedEntriesAffected = true;
					}
				}
			} else {
				string? parentPath = PwaPaths.ToServerName( Path.GetDirectoryName( change.FullPath ) );
				if( parentPath is not null ) {
					bool markedFolder = this.MarkFolderEntriesStale( parentPath );
					if( ( selectedPath is not null && PwaPaths.SameTreePath( parentPath, selectedPath ) )
						|| ( selectedPath is null && markedFolder ) ) {
						selectedEntriesAffected = true;
					}
				}
			}
		}

		FileManagerRefresh what = ( treeAffected ? FileManagerRefresh.Tree : FileManagerRefresh.None )
			| ( selectedEntriesAffected ? FileManagerRefresh.Entries : FileManagerRefresh.None );
		if( what != FileManagerRefresh.None ) {
			lock( this._cacheLock ) {
				Interlocked.Increment( ref this._staleVersion );
				this.SetStaleBitsLocked( what );
				this.ClearSavedGraphLocked();
			}
		}
	}

	public void Reset()
	{
		lock( this.TreeLock ) {
			Volatile.Write( ref this._tree, null );
			this.ExpandedPaths.Clear();
		}
		this.SelectedDirectory = null;
		this.SelectedPath = null;
		lock( this._cacheLock ) {
			this._entryLru.Clear();
			this._entryIndex.Clear();
			this._totalCachedRows = 0;
			Interlocked.Increment( ref this._staleVersion );
			Volatile.Write( ref this._stale, ( int )FileManagerRefresh.None );
			Volatile.Write( ref this._savedGraph, null );
		}
		this.SelectedEntryNames = [];
		Interlocked.Exchange( ref this._pendingLocate, null );
		Interlocked.Exchange( ref this._pendingGraphRoots, null );
	}

	private void SetStaleBitsLocked( FileManagerRefresh what )
	{
		Volatile.Write( ref this._stale, this._stale | ( int )what );
	}

	private void ClearStaleBitLocked( FileManagerRefresh bit )
	{
		Volatile.Write( ref this._stale, this._stale & ~( int )bit );
	}

	private void ClearSavedGraphLocked()
	{
		if( this._savedGraph is { Graph: not null } saved ) {
			Volatile.Write( ref this._savedGraph, saved with { Graph = null } );
		}
	}

	private void MoveToFrontLocked( LinkedListNode<CachedFolderEntry> node )
	{
		if( !ReferenceEquals( this._entryLru.First, node ) ) {
			this._entryLru.Remove( node );
			this._entryLru.AddFirst( node );
		}
	}

	private void EvictOverflowLocked()
	{
		while( ( this._entryLru.Count > MaxCachedFolders || this._totalCachedRows > MaxTotalCachedEntries )
			&& this._entryLru.Count > 1
			&& this._entryLru.Last is { } oldest ) {
			this._entryLru.RemoveLast();
			this._entryIndex.Remove( oldest.Value.Key );
			this._totalCachedRows -= oldest.Value.Result.Rows.Count;
		}
	}

	private bool MarkFolderEntriesStale( string? treePath )
	{
		if( NormalizeTreePathKey( treePath ) is not { } normalizedPath ) {
			return false;
		}

		bool marked = false;
		lock( this._cacheLock ) {
			Interlocked.Increment( ref this._staleVersion );
			if( this._entryIndex.TryGetValue( new EntryCacheKey( normalizedPath, false ), out LinkedListNode<CachedFolderEntry>? activeOnly ) ) {
				activeOnly.Value.IsStale = true;
				marked = true;
			}
			if( this._entryIndex.TryGetValue( new EntryCacheKey( normalizedPath, true ), out LinkedListNode<CachedFolderEntry>? withDeleted ) ) {
				withDeleted.Value.IsStale = true;
				marked = true;
			}
		}
		return marked;
	}

	private bool MarkSubtreeEntriesStale( string ancestorTreePath )
	{
		bool marked = false;
		lock( this._cacheLock ) {
			Interlocked.Increment( ref this._staleVersion );
			for( LinkedListNode<CachedFolderEntry>? node = this._entryLru.First; node is not null; node = node.Next ) {
				if( PwaPaths.IsSameOrAncestorTreePath( ancestorTreePath, node.Value.Key.NormalizedPath ) ) {
					node.Value.IsStale = true;
					marked = true;
				}
			}
		}
		return marked;
	}

	private bool TreeContainsPath( string? itemPath )
	{
		string[] segments = PwaPaths.Segments( itemPath );
		if( segments.Length == 0 ) {
			return false;
		}
		lock( this.TreeLock ) {
			return Volatile.Read( ref this._tree )?.FindBySegments( segments ) is not null;
		}
	}

	private static string? NormalizeTreePathKey( string? treePath )
	{
		if( treePath is null ) {
			return null;
		}
		string[] segments = PwaPaths.Segments( treePath );
		return segments.Length == 0 ? PwaPaths.Root : PwaPaths.ToServerName( segments );
	}

	private static string[] ResolveTreeSegments( DirectoryNode root, string treePath )
	{
		string[] segments = PwaPaths.Segments( treePath );
		if( segments.Length > 0 && string.Equals( segments[ 0 ], root.Name, StringComparison.OrdinalIgnoreCase ) ) {
			return segments[ 1.. ];
		}
		return segments;
	}

	private static string ParentTreePathOf( string itemTreePath )
	{
		string[] segments = PwaPaths.Segments( itemTreePath );
		return segments.Length <= 1 ? PwaPaths.Root : PwaPaths.ToServerName( segments[ ..^1 ] );
	}

	public Task RequestLocateAsync( IReadOnlyList<string> segmentsBelowRoot, string? fileName, bool notifyOnFailure = true )
	{
		if( this.LocateWithOptionsRequested is { } optionsHandler ) {
			return optionsHandler( segmentsBelowRoot, fileName, notifyOnFailure );
		}
		if( this.LocateRequested is { } handler ) {
			return handler( segmentsBelowRoot, fileName );
		}
		IReadOnlyList<string> segmentsCopy = segmentsBelowRoot is null or { Count: 0 }
			? ImmutableArray<string>.Empty
			: ImmutableArray.CreateRange( segmentsBelowRoot );
		Interlocked.Exchange( ref this._pendingLocate, new PendingLocateRequest( segmentsCopy, fileName, notifyOnFailure ) );
		return Task.CompletedTask;
	}

	public (IReadOnlyList<string> Segments, string? FileName)? TakePendingLocate()
	{
		return this.TakePendingLocateWithOptions() is { } p ? (p.Segments, p.FileName) : null;
	}

	public (IReadOnlyList<string> Segments, string? FileName, bool NotifyOnFailure)? TakePendingLocateWithOptions()
	{
		return Interlocked.Exchange( ref this._pendingLocate, null ) is { } p ? (p.Segments, p.FileName, p.NotifyOnFailure) : null;
	}
}