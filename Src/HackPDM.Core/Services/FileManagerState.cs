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
		GraphDirection Direction,
		IReadOnlyList<int> Roots,
		IReadOnlyList<int> PathTargets,
		string? SelectedFolderPath,
		DependencyGraph? Graph )
	{
		this.Direction = Direction;
		this.Roots = Roots;
		this.PathTargets = PathTargets;
		this.SelectedFolderPath = SelectedFolderPath;
		this.Graph = Graph;
	}

	public GraphDirection Direction { get; init; }

	public IReadOnlyList<int> Roots
	{
		get => _roots;
		init => _roots = CopyIds( value );
	}

	public IReadOnlyList<int> PathTargets
	{
		get => _pathTargets;
		init => _pathTargets = CopyIds( value );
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

	public DirectoryNode? Tree { get; set; }
	public DirectoryRef? SelectedDirectory { get; set; }
	public string? SelectedPath { get; set; }
	public HashSet<string> ExpandedPaths { get; } = new( StringComparer.OrdinalIgnoreCase );

	private EntryListResult? _entries;
	private string? _entriesPath;
	private bool _entriesIncludeDeleted;
	private int _staleVersion;

	public IReadOnlyList<string> SelectedEntryNames { get; set; } = [];
	public string? SelectedDetailTab { get; set; }
	public bool ShowInactive { get; set; }
	public bool IsGroupingEnabled { get; set; }
	public string? GroupField { get; set; }
	public (string Field, bool Descending)? Sort { get; set; }
	public FileManagerRefresh Stale { get; private set; }
	public int StaleVersion => Volatile.Read( ref _staleVersion );
	public int LivePages { get; set; }

	private sealed record PendingLocateRequest( IReadOnlyList<string> Segments, string? FileName, bool NotifyOnFailure );

	public event Func<IReadOnlyList<string>, string?, Task>? LocateRequested;
	public event Func<IReadOnlyList<string>, string?, bool, Task>? LocateWithOptionsRequested;
	private PendingLocateRequest? _pendingLocate;

	public (IReadOnlyList<string> Segments, string? FileName)? PendingLocate
		=> Volatile.Read( ref _pendingLocate ) is { } pending
			? ( pending.Segments, pending.FileName )
			: null;

	/// <summary>Files the dependency graph should open with selected ("Show in Dependency Graph"); taken once by the graph page.</summary>
	public IReadOnlyList<int>? PendingGraphRoots { get; set; }

	/// <summary>Session-scoped dependency graph selection and cached graph preserved across <c>nav.back</c>.</summary>
	public GraphViewSnapshot? SavedGraph { get; set; }

	public IReadOnlyList<int>? TakePendingGraphRoots()
	{
		IReadOnlyList<int>? pending = PendingGraphRoots;
		PendingGraphRoots = null;
		return pending;
	}

	public void RememberEntries( string? treePath, bool includeDeleted, EntryListResult result )
	{
		bool small = result.Rows.Count <= MaxCachedEntries;
		_entries = small ? result : null;
		_entriesPath = small ? treePath : null;
		_entriesIncludeDeleted = includeDeleted;
		Stale &= ~FileManagerRefresh.Entries;
	}

	public bool TryGetEntries( string? treePath, bool includeDeleted, [MaybeNullWhen( false )] out EntryListResult result )
	{
		result = _entries;
		return _entries is not null
			&& ( Stale & FileManagerRefresh.Entries ) == 0
			&& _entriesIncludeDeleted == includeDeleted
			&& PwaPaths.SameTreePath( _entriesPath, treePath );
	}

	public void MarkStale( FileManagerRefresh what )
	{
		if( what != FileManagerRefresh.None )
			Interlocked.Increment( ref _staleVersion );
		Stale |= what;
		if( ( what & FileManagerRefresh.Entries ) != 0 )
			_entries = null;
		if( what != FileManagerRefresh.None && SavedGraph is { Graph: not null } saved )
			SavedGraph = saved with { Graph = null };
	}

	public void TreeRefreshed( DirectoryNode tree )
	{
		Tree = tree;
		Stale &= ~FileManagerRefresh.Tree;
	}

	public void LocalFilesChanged( IReadOnlyList<LocalFileChange>? changes )
	{
		if( LivePages > 0 )
			return;
		if( changes is null || changes.Count > 250 )
		{
			MarkStale( FileManagerRefresh.All );
			return;
		}

		bool treeStale = false;
		bool entriesStale = false;
		for( int i = 0; i < changes.Count; i++ )
		{
			LocalFileChange change = changes[ i ];
			string? itemPath = PwaPaths.ToServerName( change.FullPath );
			bool isDir = change.IsDirectory
				|| ( change.Kind != LocalChangeKind.Deleted && Directory.Exists( change.FullPath ) )
				|| ( change.Kind == LocalChangeKind.Deleted
					&& Tree is not null
					&& PwaPaths.Segments( itemPath ) is { Length: > 0 } itemSegments
					&& Tree.FindBySegments( itemSegments ) is not null );

			if( isDir )
			{
				treeStale = true;
				if( !entriesStale && _entriesPath is not null && PwaPaths.IsSameOrAncestorTreePath( itemPath, _entriesPath ) )
					entriesStale = true;
			}
			else if( !entriesStale && _entriesPath is not null )
			{
				string? parentPath = PwaPaths.ToServerName( Path.GetDirectoryName( change.FullPath ) );
				if( PwaPaths.SameTreePath( parentPath, _entriesPath ) )
					entriesStale = true;
			}

			if( treeStale && entriesStale )
				break;
		}

		FileManagerRefresh what = ( treeStale ? FileManagerRefresh.Tree : FileManagerRefresh.None )
			| ( entriesStale ? FileManagerRefresh.Entries : FileManagerRefresh.None );
		if( what != FileManagerRefresh.None )
			MarkStale( what );
	}

	public void Reset()
	{
		Tree = null;
		SelectedDirectory = null;
		SelectedPath = null;
		ExpandedPaths.Clear();
		_entries = null;
		_entriesPath = null;
		SelectedEntryNames = [];
		Interlocked.Exchange( ref _pendingLocate, null );
		PendingGraphRoots = null;
		SavedGraph = null;
		Stale = FileManagerRefresh.None;
	}

	public Task RequestLocateAsync( IReadOnlyList<string> segmentsBelowRoot, string? fileName, bool notifyOnFailure = true )
	{
		if( LocateWithOptionsRequested is { } optionsHandler )
			return optionsHandler( segmentsBelowRoot, fileName, notifyOnFailure );
		if( LocateRequested is { } handler )
			return handler( segmentsBelowRoot, fileName );
		IReadOnlyList<string> segmentsCopy = segmentsBelowRoot is null or { Count: 0 }
			? ImmutableArray<string>.Empty
			: ImmutableArray.CreateRange( segmentsBelowRoot );
		Interlocked.Exchange( ref _pendingLocate, new PendingLocateRequest( segmentsCopy, fileName, notifyOnFailure ) );
		return Task.CompletedTask;
	}

	public (IReadOnlyList<string> Segments, string? FileName)? TakePendingLocate()
		=> Interlocked.Exchange( ref _pendingLocate, null ) is { } pending
			? ( pending.Segments, pending.FileName )
			: null;

	public (IReadOnlyList<string> Segments, string? FileName, bool NotifyOnFailure)? TakePendingLocateWithOptions()
		=> Interlocked.Exchange( ref _pendingLocate, null ) is { } pending
			? ( pending.Segments, pending.FileName, pending.NotifyOnFailure )
			: null;
}
