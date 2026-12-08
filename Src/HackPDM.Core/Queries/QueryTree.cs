using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Odoo.Models;
using HackPDM.Core.Pdm;

namespace HackPDM.Core.Queries;

/// <summary>Builds the directory tree shown in the file manager: Odoo folders merged with local-only folders (LoadAsync -> Shape).</summary>
public interface IQueryTree
{
	Task<DirectoryNode?> LoadAsync();
	Task<DirectoryNode?> LoadAsync( IProgress<string>? progress, CancellationToken token = default ) => LoadAsync();
}

public sealed class QueryTree : IQueryTree
{
	public Task<DirectoryNode?> LoadAsync() => LoadAsync( progress: null, token: CancellationToken.None );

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
		return root;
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
