using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Odoo.Models;
using HackPDM.Core.Pdm;

namespace HackPDM.Core.Queries;

/// <summary>Builds the directory tree shown in the file manager: Odoo folders merged with local-only folders (LoadAsync -> Shape).</summary>
public interface IQueryTree
{
	Task<DirectoryNode?> LoadAsync();
	Task<DirectoryNode?> LoadAsync( IProgress<string>? progress, CancellationToken token = default ) => this.LoadAsync();

	Task<DirectoryNode?> LoadRootLayerAsync( IProgress<string>? progress = null, CancellationToken token = default )
		=> this.LoadAsync( progress, token );

	Task<bool> LoadChildrenLayerAsync(
		DirectoryNode parent,
		string parentTreePath,
		bool forceRemote = false,
		Lock? treeLock = null,
		CancellationToken token = default )
	{
		ArgumentNullException.ThrowIfNull( parent );
		return Task.FromResult( true );
	}

	Task<DirectoryNode?> EnsurePathLoadedAsync(
		DirectoryNode root,
		IReadOnlyList<string> segmentsBelowRoot,
		bool forceRemote = false,
		Lock? treeLock = null,
		CancellationToken token = default )
	{
		ArgumentNullException.ThrowIfNull( root );
		ArgumentNullException.ThrowIfNull( segmentsBelowRoot );
		string[] segments = segmentsBelowRoot is string[] array ? array : [ .. segmentsBelowRoot ];
		if( treeLock is not null ) {
			lock( treeLock ) {
				return Task.FromResult( root.FindBySegments( segments ) );
			}
		}
		return Task.FromResult( root.FindBySegments( segments ) );
	}
}

public sealed class QueryTree : IQueryTree
{
	private readonly record struct LocalChildInfo( string Name, bool HasSubdirectories );

	public Task<DirectoryNode?> LoadAsync() => this.LoadAsync( progress: null, token: CancellationToken.None );

	public async Task<DirectoryNode?> LoadRootLayerAsync( IProgress<string>? progress = null, CancellationToken token = default )
	{
		try {
			token.ThrowIfCancellationRequested();
			if( OdooDefaults.Instance.Lookups.HpDirectoryRoot is not HpDirectory remoteRoot ) {
				return null;
			}

			string rootName = remoteRoot.name is { Length: > 0 } rn ? rn : PwaPaths.Root;
			int rootId = remoteRoot.id ?? 0;
			string pwa = HackDefaults.Instance.PwaPathAbsolute;
			bool rootExists = !string.IsNullOrEmpty( pwa ) && Directory.Exists( pwa );
			DirectoryNode root = new( rootName, rootId ) { ExistsLocally = rootExists };

			progress?.Report( "Fetching top-level folders…" );
			bool loaded = await this.LoadChildrenLayerAsync(
				root,
				rootName,
				forceRemote: true,
				treeLock: null,
				token: token ).ConfigureAwait( false );
			return loaded ? root : null;
		} catch( OperationCanceledException ) {
			return null;
		} catch( Exception exception ) {
			HackLogger.Error( "DirectoryTree", $"Root directory layer failed to load: {exception.Message}", exception );
			return null;
		}
	}

	public async Task<bool> LoadChildrenLayerAsync(
		DirectoryNode parent,
		string parentTreePath,
		bool forceRemote = false,
		Lock? treeLock = null,
		CancellationToken token = default )
	{
		ArgumentNullException.ThrowIfNull( parent );
		ArgumentException.ThrowIfNullOrWhiteSpace( parentTreePath );

		if( token.IsCancellationRequested ) {
			return false;
		}

		bool alreadyLoaded;
		bool isRemote;
		int directoryId;
		if( treeLock is not null ) {
			lock( treeLock ) {
				alreadyLoaded = parent.ChildrenLoaded;
				isRemote = parent.IsRemote;
				directoryId = parent.DirectoryId;
			}
		} else {
			alreadyLoaded = parent.ChildrenLoaded;
			isRemote = parent.IsRemote;
			directoryId = parent.DirectoryId;
		}

		if( !forceRemote && alreadyLoaded ) {
			return true;
		}

		try {
			Task<Result<IReadOnlyList<DirectSubdirectoryDto>>>? remoteTask = isRemote
				? HpDirectory.GetDirectSubdirectoriesAsync( directoryId, token )
				: null;

			string? localPath = ResolveLocalDirectoryPath( parentTreePath );
			(bool parentExistsLocally, List<LocalChildInfo> localChildren) = ScanDirectLocalSubdirectories( localPath, token );

			IReadOnlyList<DirectSubdirectoryDto> remoteChildren = [];
			if( remoteTask is not null ) {
				Result<IReadOnlyList<DirectSubdirectoryDto>> remoteResult = await remoteTask.ConfigureAwait( false );
				token.ThrowIfCancellationRequested();
				if( !remoteResult.Ok ) {
					HackLogger.Error( "DirectoryTree", $"Direct subdirectories for '{parentTreePath}' (id={directoryId}) could not be read: {remoteResult.Error}" );
					return false;
				}
				remoteChildren = remoteResult.Value ?? [];
			}

			List<DirectoryNode> freshChildren = BuildMergedLayerChildren( remoteChildren, localChildren );
			if( treeLock is not null ) {
				lock( treeLock ) {
					parent.ExistsLocally = parentExistsLocally;
					parent.MergeChildrenLayer( freshChildren );
				}
			} else {
				parent.ExistsLocally = parentExistsLocally;
				parent.MergeChildrenLayer( freshChildren );
			}
			return true;
		} catch( OperationCanceledException ) {
			return false;
		} catch( Exception exception ) {
			HackLogger.Error( "DirectoryTree", $"Directory layer '{parentTreePath}' failed to load: {exception.Message}", exception );
			return false;
		}
	}

	public async Task<DirectoryNode?> EnsurePathLoadedAsync(
		DirectoryNode root,
		IReadOnlyList<string> segmentsBelowRoot,
		bool forceRemote = false,
		Lock? treeLock = null,
		CancellationToken token = default )
	{
		ArgumentNullException.ThrowIfNull( root );
		ArgumentNullException.ThrowIfNull( segmentsBelowRoot );

		if( token.IsCancellationRequested ) {
			return null;
		}

		DirectoryNode current = root;
		string currentPath = root.Name;
		if( segmentsBelowRoot.Count == 0 ) {
			if( forceRemote
				&& !await this.LoadChildrenLayerAsync( root, currentPath, forceRemote: true, treeLock: treeLock, token: token ).ConfigureAwait( false ) ) {
				return null;
			}
			return root;
		}

		for( int i = 0; i < segmentsBelowRoot.Count; i++ ) {
			if( token.IsCancellationRequested ) {
				return null;
			}
			string segment = segmentsBelowRoot[ i ];
			if( string.IsNullOrWhiteSpace( segment ) ) {
				continue;
			}
			if( forceRemote || !ReadChildrenLoaded( current, treeLock ) ) {
				bool loaded = await this.LoadChildrenLayerAsync( current, currentPath, forceRemote, treeLock, token ).ConfigureAwait( false );
				if( !loaded ) {
					return null;
				}
			}
			DirectoryNode? next = FindChildLocked( current, segment, treeLock );
			if( next is null ) {
				return null;
			}
			current = next;
			currentPath = $"{currentPath}\\{next.Name}";
		}

		return current;
	}

	private static bool ReadChildrenLoaded( DirectoryNode node, Lock? treeLock )
	{
		if( treeLock is null ) {
			return node.ChildrenLoaded;
		}
		lock( treeLock ) {
			return node.ChildrenLoaded;
		}
	}

	private static DirectoryNode? FindChildLocked( DirectoryNode parent, string segment, Lock? treeLock )
	{
		if( treeLock is null ) {
			return parent.FindChild( segment );
		}
		lock( treeLock ) {
			return parent.FindChild( segment );
		}
	}

	public async Task<DirectoryNode?> LoadAsync( IProgress<string>? progress, CancellationToken token = default )
	{
		try
		{
			if( OdooDefaults.Instance.Lookups.HpDirectoryRoot is not HpDirectory remoteRoot )
				return null;

			string rootName = remoteRoot.name is { Length: > 0 } rn ? rn : PwaPaths.Root;
			Task<(HashSet<string> Paths, bool RootExists)> localScanTask = Task.Run(
				() => LocalTreePathSet( HackDefaults.Instance.PwaPathAbsolute, rootName, token ), token );

			progress?.Report( "Fetching folder structure from Odoo…" );
			Result<SubdirectoryDto> tree = await remoteRoot.GetSubdirectoriesAsync( false, token ).ConfigureAwait( false );
			token.ThrowIfCancellationRequested();
			if( tree.Value is not { } remote )
			{
				HackLogger.Error( "DirectoryTree", $"Directory tree could not be read: {tree.Error}" );
				return null;
			}

			progress?.Report( "Merging local workspace folders…" );
			var (localPaths, rootExists) = await localScanTask.ConfigureAwait( false );
			return await Task.Run( () => Shape( remote, rootName, localPaths, rootExists, token ), token )
				.ConfigureAwait( false );
		}
		catch( OperationCanceledException )
		{
			return null;
		}
		catch( Exception exception )
		{
			HackLogger.Error( "DirectoryTree", $"Directory tree failed to load: {exception.Message}", exception );
			return null;
		}
	}

	/// <summary>Pure in-memory merge of remote directory hierarchy with scanned local folder paths.</summary>
	internal static DirectoryNode Shape(
		SubdirectoryDto remote, string rootName, IReadOnlySet<string> localPaths,
		bool rootExists, CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		_ = rootName;
		HashSet<string> remotePaths = new( StringComparer.OrdinalIgnoreCase );
		HashSet<string> localPathsIgnoreCase = new( localPaths, StringComparer.OrdinalIgnoreCase );

		DirectoryNode BuildRemote( SubdirectoryDto dir, string? parentPath )
		{
			string name = dir.Name is { Length: > 0 } n ? n : PwaPaths.Root;
			string treePath = parentPath is null ? name : $"{parentPath}\\{name}";
			remotePaths.Add( treePath );

			DirectoryNode node = new( name, dir.Id )
			{
				ExistsLocally = parentPath is null
					? rootExists
					: ( localPaths.Contains( treePath ) || localPathsIgnoreCase.Contains( treePath ) ),
			};
			foreach( SubdirectoryDto child in dir.Directories )
				node.Children.Add( BuildRemote( child, treePath ) );
			return node;
		}

		DirectoryNode root = BuildRemote( remote, parentPath: null );
		DirectoryTreeMerger.AddLocalDirectories( root, localPaths.Where( p => !remotePaths.Contains( p ) ) );
		root.SortRecursive();
		MarkAllLoaded( root );
		return root;
	}

	private static void MarkAllLoaded( DirectoryNode node )
	{
		node.ChildrenLoaded = true;
		node.HasChildrenHint = node.Children.Count > 0;
		for( int i = 0; i < node.Children.Count; i++ ) {
			MarkAllLoaded( node.Children[ i ] );
		}
	}

	private static string? ResolveLocalDirectoryPath( string parentTreePath )
	{
		string vault = HackDefaults.Instance.PwaPathAbsolute;
		if( string.IsNullOrWhiteSpace( vault ) ) {
			return null;
		}
		string[] segments = PwaPaths.SegmentsBelowRoot( parentTreePath );
		string relative = segments.Length == 0 ? string.Empty : Path.Combine( segments );
		if( PwaPaths.ContainsTraversalSegment( relative ) ) {
			return null;
		}
		return PwaPaths.ResolveRelativeInRoot( vault, relative, matchExistingCase: true, allowRoot: true );
	}

	private static (bool ParentExistsLocally, List<LocalChildInfo> Children) ScanDirectLocalSubdirectories(
		string? localPath,
		CancellationToken token )
	{
		List<LocalChildInfo> children = [];
		if( string.IsNullOrEmpty( localPath ) || !Directory.Exists( localPath ) ) {
			return ( false, children );
		}

		try {
			foreach( string dir in Directory.EnumerateDirectories( localPath, "*", FileOps.ShallowEnumOptions ) ) {
				token.ThrowIfCancellationRequested();
				string name = Path.GetFileName( dir );
				if( string.IsNullOrEmpty( name ) ) {
					continue;
				}
				children.Add( new LocalChildInfo( name, HasAnyDirectLocalSubdirectory( dir ) ) );
			}
		} catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException ) {
			HackLogger.Warn( "DirectoryTree", $"Shallow local directory scan skipped for '{localPath}': {ex.Message}" );
		}

		return ( true, children );
	}

	private static bool HasAnyDirectLocalSubdirectory( string directoryPath )
	{
		try {
			using IEnumerator<string> enumerator = Directory
				.EnumerateDirectories( directoryPath, "*", FileOps.ShallowEnumOptions )
				.GetEnumerator();
			return enumerator.MoveNext();
		} catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException ) {
			return false;
		}
	}

	private static List<DirectoryNode> BuildMergedLayerChildren(
		IReadOnlyList<DirectSubdirectoryDto> remoteChildren,
		IReadOnlyList<LocalChildInfo> localChildren )
	{
		Dictionary<string, LocalChildInfo> localExact = new( localChildren.Count, PwaPaths.PathComparer );
		Dictionary<string, LocalChildInfo> localIgnoreCase = new( localChildren.Count, StringComparer.OrdinalIgnoreCase );
		for( int i = 0; i < localChildren.Count; i++ ) {
			LocalChildInfo local = localChildren[ i ];
			localExact.TryAdd( local.Name, local );
			localIgnoreCase.TryAdd( local.Name, local );
		}

		HashSet<string> matchedLocalNames = new( PwaPaths.PathComparer );
		List<DirectoryNode> merged = new( remoteChildren.Count + localChildren.Count );

		for( int i = 0; i < remoteChildren.Count; i++ ) {
			DirectSubdirectoryDto remote = remoteChildren[ i ];
			bool hasLocal = localExact.TryGetValue( remote.Name, out LocalChildInfo localMatch )
				|| localIgnoreCase.TryGetValue( remote.Name, out localMatch );
			if( hasLocal ) {
				matchedLocalNames.Add( localMatch.Name );
			}
			merged.Add( new DirectoryNode( remote.Name, remote.Id )
			{
				ExistsLocally = hasLocal,
				HasChildrenHint = remote.HasChildren || ( hasLocal && localMatch.HasSubdirectories ),
			} );
		}

		for( int i = 0; i < localChildren.Count; i++ ) {
			LocalChildInfo local = localChildren[ i ];
			if( matchedLocalNames.Contains( local.Name ) ) {
				continue;
			}
			merged.Add( new DirectoryNode( local.Name, directoryId: 0 )
			{
				ExistsLocally = true,
				HasChildrenHint = local.HasSubdirectories,
			} );
		}

		return merged;
	}

	private static (HashSet<string> Paths, bool RootExists) LocalTreePathSet(
		string pwa, string rootName, CancellationToken token )
	{
		HashSet<string> set = new( PwaPaths.PathComparer );
		if( string.IsNullOrEmpty( pwa ) || !Directory.Exists( pwa ) )
			return ( set, false );

		string normalizedPwa = PwaPaths.NormalizeFull( pwa );
		int prefixLen = normalizedPwa.Length;
		foreach( string dir in Directory.EnumerateDirectories( normalizedPwa, "*", FileOps.RecursiveEnumOptions ) )
		{
			token.ThrowIfCancellationRequested();
			if( dir.Length <= prefixLen )
				continue;
			ReadOnlySpan<char> tail = dir.AsSpan( prefixLen ).Trim( "\\/" );
			if( !tail.IsEmpty )
				set.Add( string.Concat( rootName, "\\", tail ).Replace( '/', '\\' ) );
		}
		return ( set, true );
	}
}