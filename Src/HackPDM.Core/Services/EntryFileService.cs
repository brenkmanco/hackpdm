using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Odoo.Models;
using HackPDM.Core.Pdm;

namespace HackPDM.Core.Services;

public enum EntryOpenMode
{
	Open,
	LatestLocal,
	LatestRemote,
}

public sealed record VersionMovePlan( FileInfo From, FileInfo To, bool ToTemp );

/// <summary>Local file-system actions for the file manager: opening files, deleting local copies, and historical version downloads/moves.</summary>
public interface IEntryFileService
{
	string? ResolveLocalDirectory( string? nodePath );
	Task<IReadOnlyList<string>> OpenEntriesAsync( IEnumerable<EntryRow> entries, EntryOpenMode mode, CancellationToken token = default );
	void OpenContainingFolders( IEnumerable<EntryRow> entries );
	bool OpenFolder( string path );
	bool OpenFile( string path );
	Task OpenLatestRemoteAsync( int entryId, CancellationToken token = default );
	List<FileInfo> FindLocalFiles( string directory, IEnumerable<EntryRow> entries );
	void DeleteFiles( IEnumerable<FileInfo> files );
	int? CountFiles( string directory );
	void DeleteDirectory( string directory );
	Task<HpVersion?> GetVersionAsync( int versionId );
	bool HasConflictingLocalCopy( HpVersion version );
	Task<bool> HasConflictingLocalCopyAsync( HpVersion version, CancellationToken token = default )
		=> Task.Run( () => HasConflictingLocalCopy( version ), token );
	Task<string> DownloadVersionAsync( HpVersion version, bool toTemp );
	VersionMovePlan PlanMove( HpVersion version, bool toTemp );
	Task ExecuteMoveAsync( HpVersion version, VersionMovePlan plan );
}

public sealed class EntryFileService( IPdmOperationLock? operationLock = null ) : IEntryFileService
{
	private readonly IPdmOperationLock? _operationLock = operationLock;

	public string? ResolveLocalDirectory( string? nodePath ) => PwaPaths.ToAbsolute( nodePath );

	public async Task<IReadOnlyList<string>> OpenEntriesAsync( IEnumerable<EntryRow> entries, EntryOpenMode mode, CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		_operationLock?.ThrowIfLockedByOther( mode == EntryOpenMode.LatestRemote ? "Preview Latest Remote" : "Open" );
		List<string> errors = [];
		List<string> localPaths = [];
		List<int> remoteIds = [];
		foreach( EntryRow entry in entries )
		{
			bool hasRemoteId = entry.Id is not ( null or 0 );
			EntryOpenTarget target = mode switch
			{
				EntryOpenMode.LatestLocal => FileStatusPolicy.ForLatestLocal( hasRemoteId, entry.Status ),
				EntryOpenMode.LatestRemote => FileStatusPolicy.ForLatestRemote( hasRemoteId, entry.Status ),
				_ => FileStatusPolicy.ForOpen( hasRemoteId, entry.Status ),
			};

			switch( target )
			{
				case EntryOpenTarget.Local when entry.FullName is not null:
					string? localTarget = hasRemoteId ? PwaPaths.ToAbsolute( entry.FullName ) : entry.FullName;
					if( localTarget is not null )
						localPaths.Add( localTarget );
					break;
				case EntryOpenTarget.Remote:
					remoteIds.Add( entry.Id ?? 0 );
					break;
				case EntryOpenTarget.None when mode is EntryOpenMode.LatestLocal:
					errors.Add( $"can't open remote only file locally {entry.Name}" );
					break;
				case EntryOpenTarget.None when mode is EntryOpenMode.LatestRemote:
					errors.Add( $"can't open local only file remotely {entry.Name}" );
					break;
			}
		}

		for( int i = 0; i < localPaths.Count; i++ )
			OpenFile( localPaths[ i ] );

		if( remoteIds.Count == 1 )
		{
			await OpenLatestRemoteAsync( remoteIds[ 0 ], token ).ConfigureAwait( false );
		}
		else if( remoteIds.Count > 1 )
		{
			int parallelism = Math.Clamp( OdooDefaults.Instance?.ConcurrencySize ?? OdooLookupCache.DefaultConcurrency, 2, 4 );
			await Parallel.ForEachAsync(
				remoteIds,
				new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = token },
				async ( id, ct ) => await OpenLatestRemoteAsync( id, ct ).ConfigureAwait( false ) ).ConfigureAwait( false );
		}
		return errors;
	}

	public async Task OpenLatestRemoteAsync( int entryId, CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		_operationLock?.ThrowIfLockedByOther( "Preview Latest Remote" );
		HpVersion? version = ( await HpEntry.GetRelatedRecordByIdsAsync<HpVersion>(
			[ entryId ], nameof( HpEntry.latest_version_id ), excludedFields: HpVersion.UsualExcludedFields, token: token ).ConfigureAwait( false ) )?.FirstOrDefault();
		if( version is null || !LocalFileWriter.IsSingleSafeFileName( version.name ) )
			return;

		string tempDir = PdmConstants.TemporaryPath;
		if( await version.DownloadFileAsync( tempDir, token ).ConfigureAwait( false ) )
			OpenFile( Path.Combine( tempDir, version.name ) );
	}

	public void OpenContainingFolders( IEnumerable<EntryRow> entries )
	{
		_operationLock?.ThrowIfLockedByOther( "Open Containing Folder" );
		HashSet<string> opened = new( PwaPaths.PathComparer );
		foreach( EntryRow entry in entries )
		{
			try
			{
				string? path = entry.Id is not ( null or 0 )
					? PwaPaths.ToAbsolute( entry.FullName )
					: entry.FullName;
				if( path is null )
					continue;

				if( File.Exists( path ) && Path.GetDirectoryName( path ) is { Length: > 0 } dir && opened.Add( dir ) )
					ShellLauncher.OpenFolder( dir );
			}
			catch
			{
				// Ignore a bad path on one entry so the others still open.
			}
		}
	}

	public bool OpenFolder( string path )
	{
		_operationLock?.ThrowIfLockedByOther( "Open Folder" );
		return Directory.Exists( path ) && ShellLauncher.OpenFolder( path );
	}

	public bool OpenFile( string path )
	{
		_operationLock?.ThrowIfLockedByOther( "Open File" );
		return ShellLauncher.OpenFile( path );
	}

	public List<FileInfo> FindLocalFiles( string directory, IEnumerable<EntryRow> entries )
	{
		List<FileInfo> result = entries is ICollection<EntryRow> col ? new( col.Count ) : [];
		foreach( EntryRow entry in entries )
		{
			FileInfo file = new( Path.Combine( directory, entry.Name ?? "" ) );
			if( file.Exists )
				result.Add( file );
		}
		return result;
	}

	private static readonly EnumerationOptions RecursiveFileOptions = new()
	{
		RecurseSubdirectories = true,
		IgnoreInaccessible = true,
		AttributesToSkip = FileAttributes.ReparsePoint,
	};

	public void DeleteFiles( IEnumerable<FileInfo> files )
	{
		_operationLock?.ThrowIfLockedByOther( "Delete Local Files" );
		foreach( FileInfo file in files )
		{
			try
			{
				FileOps.ClearReadOnlyIfPresent( file.FullName );
				file.Delete();
			}
			catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException )
			{
				HackLogger.Warn( nameof( EntryFileService ), $"Could not delete '{file.FullName}': {ex.Message}", ex );
			}
		}
	}

	public int? CountFiles( string directory )
	{
		if( string.IsNullOrWhiteSpace( directory ) || PwaPaths.IsReparsePointOrSymlink( directory ) || !Directory.Exists( directory ) )
			return null;
		try
		{
			int count = 0;
			foreach( string _ in Directory.EnumerateFiles( directory, "*", RecursiveFileOptions ) )
				count++;
			return count;
		}
		catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException )
		{
			HackLogger.Warn( nameof( EntryFileService ), $"Could not count files in '{directory}': {ex.Message}", ex );
			return null;
		}
	}

	public void DeleteDirectory( string directory )
	{
		_operationLock?.ThrowIfLockedByOther( "Delete Local Directory" );
		if( string.IsNullOrWhiteSpace( directory ) || PwaPaths.IsReparsePointOrSymlink( directory ) )
			return;
		try
		{
			FileOps.ClearReadOnlyRecursive( directory );
			Directory.Delete( directory, true );
		}
		catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException )
		{
			HackLogger.Warn( nameof( EntryFileService ), $"Could not delete directory '{directory}': {ex.Message}", ex );
		}
	}

	private static string? ResolveWorkingDirectory( HpVersion version )
	{
		if( version.windows_complete_name is { Length: > 0 } full )
		{
			string? abs = PwaPaths.ToAbsolute( full );
			return abs is not null && Path.GetDirectoryName( abs ) is { Length: > 0 } dir ? dir : null;
		}
		string vault = PwaPaths.Vault;
		if( string.IsNullOrWhiteSpace( vault ) )
			return null;
		if( version.WinPathway is { Length: > 0 } wp )
		{
			if( Path.IsPathFullyQualified( wp ) )
				return PwaPaths.IsInsideDirectory( wp, vault, allowRoot: true )
					? Path.TrimEndingDirectorySeparator( Path.GetFullPath( wp ) )
					: null;
			string rel = wp
				.Replace( '\\', Path.DirectorySeparatorChar )
				.Replace( '/', Path.DirectorySeparatorChar )
				.TrimStart( Path.DirectorySeparatorChar );
			if( Path.IsPathRooted( rel ) || PwaPaths.ContainsTraversalSegment( rel ) )
				return null;
			return PwaPaths.ResolveRelativeInRoot( vault, rel, matchExistingCase: true, allowRoot: true );
		}
		return PwaPaths.ResolveRelativeInRoot( vault, "", matchExistingCase: true, allowRoot: true );
	}

	public async Task<HpVersion?> GetVersionAsync( int versionId )
	{
		if( versionId is 0 )
			return null;

		HpVersion? version = await HpVersion.GetRecordByIdAsync( versionId, HpVersion.UsualExcludedFields ).ConfigureAwait( false );
		if( version is null )
			return null;

		if( version.checkout_user?.id is null && version.entry_id?.id is int entryId and > 0 )
		{
			HpEntry? parentEntry = await HpEntry.GetRecordByIdAsync(
				entryId,
				includedFields: [ nameof( HpEntry.id ), nameof( HpEntry.checkout_user ) ] ).ConfigureAwait( false );
			if( parentEntry is not null )
				version.IsEntryCheckedOutToCurrentUser = parentEntry.checkout_user?.id is int holder && holder == OdooDefaults.Instance?.OdooId;
		}

		string? resolvedDir = ResolveWorkingDirectory( version );
		if( resolvedDir is null )
			return null;
		version.WinPathway = resolvedDir;
		return version;
	}

	public bool HasConflictingLocalCopy( HpVersion version )
	{
		if( !LocalFileWriter.IsSingleSafeFileName( version.name ) )
			return false;
		string? workingDir = ResolveWorkingDirectory( version );
		if( workingDir is null )
			return false;
		string? targetPath = PwaPaths.ResolveInsideRoot( workingDir, version.name, allowRoot: false );
		if( targetPath is null )
			return false;
		FileInfo file = new( targetPath );
		if( !file.Exists )
			return false;
		string? expectedChecksum = DownloadOperations.ExpectedChecksum( version );
		return expectedChecksum is null || !Checksums.Matches( file.FullName, expectedChecksum );
	}

	public Task<bool> HasConflictingLocalCopyAsync( HpVersion version, CancellationToken token = default )
		=> Task.Run( () => HasConflictingLocalCopy( version ), token );

	internal static string TempDirectoryFor( HpVersion version )
	{
		string relative;
		if( !string.IsNullOrEmpty( version.dir_id?.name ) )
		{
			relative = PwaPaths.ToRelative( version.dir_id.name );
		}
		else if( !string.IsNullOrEmpty( version.windows_complete_name ) )
		{
			relative = PwaPaths.FolderOf( version.windows_complete_name );
		}
		else if( !string.IsNullOrEmpty( version.WinPathway ) )
		{
			string? serverDir = Path.IsPathFullyQualified( version.WinPathway )
				? PwaPaths.ToServerDirectory( version.WinPathway )
				: version.WinPathway;
			relative = PwaPaths.ToRelative( serverDir );
		}
		else
		{
			relative = "";
		}

		if( string.IsNullOrEmpty( relative ) || PwaPaths.ContainsTraversalSegment( relative ) )
			return PdmConstants.TemporaryPath;
		return PwaPaths.ResolveInsideRoot( PdmConstants.TemporaryPath, relative, allowRoot: true )
			?? PdmConstants.TemporaryPath;
	}

	public async Task<string> DownloadVersionAsync( HpVersion version, bool toTemp )
	{
		using IDisposable? operationLease = _operationLock?.AcquireOrThrow( "Download Version" );
		if( !toTemp )
		{
			string? workingDir = ResolveWorkingDirectory( version );
			if( workingDir is null )
				return "";
			return await version.DownloadFileAsync( workingDir ).ConfigureAwait( false ) ? workingDir : "";
		}

		string tempPath = TempDirectoryFor( version );
		return await version.DownloadFileAsync( tempPath ).ConfigureAwait( false ) ? tempPath : "";
	}

	public VersionMovePlan PlanMove( HpVersion version, bool toTemp )
	{
		string safeName = LocalFileWriter.IsSingleSafeFileName( version.name ) ? version.name : "__invalid__";
		string tempDir = TempDirectoryFor( version );
		string? workingDir = ResolveWorkingDirectory( version );
		FileInfo temp = new( Path.Combine( tempDir, safeName ) );
		FileInfo working = new( Path.Combine( workingDir ?? Path.Combine( PdmConstants.TemporaryPath, "__invalid__" ), safeName ) );
		return toTemp ? new( working, temp, true ) : new( temp, working, false );
	}

	public async Task ExecuteMoveAsync( HpVersion version, VersionMovePlan plan )
	{
		using IDisposable? operationLease = _operationLock?.AcquireOrThrow( "Move Version" );
		if( !LocalFileWriter.IsSingleSafeFileName( version.name ) )
			return;
		if( version.windows_complete_name is { Length: > 0 } full && PwaPaths.ToAbsolute( full ) is null )
			return;
		if( !plan.ToTemp && ResolveWorkingDirectory( version ) is null )
			return;

		string allowedSourceRoot = plan.ToTemp ? PwaPaths.Vault : PdmConstants.TemporaryPath;
		string allowedDestRoot = plan.ToTemp ? PdmConstants.TemporaryPath : PwaPaths.Vault;
		string destinationDir = plan.To.DirectoryName ?? "";
		if( !PwaPaths.IsInsideDirectory( plan.To.FullName, allowedDestRoot, allowRoot: false )
			|| PwaPaths.IsReparsePointOrSymlink( plan.To.FullName ) )
			return;

		if( plan.From.Exists )
		{
			if( plan.ToTemp && ResolveWorkingDirectory( version ) is null )
				return;
			MoveFile( plan.From, destinationDir, allowedSourceRoot, allowedDestRoot );
			if( !plan.ToTemp )
			{
				bool isOwner = version.IsEntryCheckedOutToCurrentUser
					?? ( version.checkout_user?.id is int holder && holder == OdooDefaults.Instance?.OdooId );
				if( !isOwner )
					CheckoutOperations.SetLocalReadOnly( plan.To.FullName, true );
			}
		}
		else
		{
			await version.DownloadFileAsync( destinationDir ).ConfigureAwait( false );
		}
	}

	private static void MoveFile( FileInfo source, string destinationDir, string allowedSourceRoot, string allowedDestRoot )
	{
		try
		{
			if( !LocalFileWriter.IsSingleSafeFileName( source.Name )
				|| string.IsNullOrWhiteSpace( destinationDir )
				|| !PwaPaths.IsInsideDirectory( source.FullName, allowedSourceRoot, allowRoot: false )
				|| PwaPaths.IsReparsePointOrSymlink( source.FullName )
				|| !PwaPaths.IsInsideDirectory( destinationDir, allowedDestRoot, allowRoot: true )
				|| PwaPaths.IsReparsePointOrSymlink( destinationDir ) )
			{
				HackLogger.Warn( nameof( EntryFileService ), $"Refused moving '{source.FullName}' to unsafe or symlinked destination '{destinationDir}'" );
				return;
			}
			string rawTarget = Path.Combine( destinationDir, source.Name );
			if( !PwaPaths.IsInsideDirectory( rawTarget, allowedDestRoot, allowRoot: false )
				|| PwaPaths.IsReparsePointOrSymlink( rawTarget ) )
			{
				HackLogger.Warn( nameof( EntryFileService ), $"Refused moving '{source.FullName}' outside allowed root '{allowedDestRoot}'" );
				return;
			}
			if( !Directory.Exists( destinationDir ) && !Directory.CreateDirectory( destinationDir ).Exists )
				return;
			string target = Path.GetFullPath( rawTarget );
			FileOps.ClearReadOnlyIfPresent( target );
			File.Move( source.FullName, target, overwrite: true );
		}
		catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException or ArgumentException )
		{
			HackLogger.Warn( nameof( EntryFileService ), $"Could not move '{source.FullName}' to '{destinationDir}': {ex.Message}", ex );
		}
	}
}
