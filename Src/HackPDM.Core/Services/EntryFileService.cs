using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Odoo.Models;
using HackPDM.Core.Pdm;
using HackPDM.Core.Queries;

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
	Task<IReadOnlyList<string>> OpenEntriesAsync(
		IEnumerable<EntryRow> entries, EntryOpenMode mode, CancellationToken token = default );
	IReadOnlyList<string> OpenContainingFolders( IEnumerable<EntryRow> entries );
	bool OpenFolder( string path );
	bool OpenFile( string path );
	Task<Result<bool>> OpenLatestRemoteAsync( int entryId, CancellationToken token = default );
	List<FileInfo> FindLocalFiles( string directory, IEnumerable<EntryRow> entries );
	void DeleteFiles( IEnumerable<FileInfo> files );
	int? CountFiles( string directory );
	void DeleteDirectory( string directory );
	Task<HpVersion?> GetVersionAsync( int versionId );
	bool HasConflictingLocalCopy( HpVersion version );
	Task<bool> HasConflictingLocalCopyAsync( HpVersion version, CancellationToken token = default )
		=> Task.Run( () => HasConflictingLocalCopy( version ), token );
	Task<Result<string>> DownloadVersionAsync( HpVersion version, bool toTemp, CancellationToken token = default );
	Result<VersionMovePlan> PlanMove( HpVersion version, bool toTemp );
	Task<Result<bool>> ExecuteMoveAsync( HpVersion version, VersionMovePlan plan, CancellationToken token = default );
}

public sealed class EntryFileService( IPdmOperationLock? operationLock = null ) : IEntryFileService
{
	public string? ResolveLocalDirectory( string? nodePath ) => PwaPaths.ToAbsolute( nodePath );

	public async Task<IReadOnlyList<string>> OpenEntriesAsync(
		IEnumerable<EntryRow> entries, EntryOpenMode mode, CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		operationLock?.ThrowIfLockedByOther( mode == EntryOpenMode.LatestRemote ? "Preview Latest Remote" : "Open" );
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
				case EntryOpenTarget.Local:
					if( TryResolveEntryLocalFile( entry, out string? localTarget, out string? resolveErr ) ) {
						if( !SafeOpenPolicy.CanOpenFile( localTarget, out string safeLocal, out string openErr ) )
							errors.Add( $"can't open {entry.Name ?? localTarget}: {openErr}" );
						else
							localPaths.Add( safeLocal );
					} else {
						errors.Add( resolveErr ?? $"can't open {entry.Name}: missing local path" );
					}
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
				case EntryOpenTarget.None:
					errors.Add( $"can't open {entry.Name}" );
					break;
			}
		}

		foreach( string path in localPaths )
		{
			if( !OpenFile( path ) )
				errors.Add( $"could not open {Path.GetFileName( path )}" );
		}

		if( remoteIds.Count == 1 )
		{
			Result<bool> res = await OpenLatestRemoteAsync( remoteIds[ 0 ], token ).ConfigureAwait( false );
			if( !res.Ok || !res.Value )
				errors.Add( res.Error ?? $"could not open entry {remoteIds[ 0 ]}" );
		}
		else if( remoteIds.Count > 1 )
		{
			ParallelOptions options = AsyncHelper.ParallelOptions( OdooRpc.ChunkParallelism, token );
			string?[] remoteErrors = new string?[ remoteIds.Count ];
			await Parallel.ForEachAsync(
				Enumerable.Range( 0, remoteIds.Count ), options, async ( idx, ct ) =>
				{
					int id = remoteIds[ idx ];
					Result<bool> res = await OpenLatestRemoteAsync( id, ct ).ConfigureAwait( false );
					if( !res.Ok || !res.Value )
						remoteErrors[ idx ] = res.Error ?? $"could not open entry {id}";
				} ).ConfigureAwait( false );
			foreach( string? err in remoteErrors )
			{
				if( err is not null )
					errors.Add( err );
			}
		}
		return errors;
	}

	public async Task<Result<bool>> OpenLatestRemoteAsync( int entryId, CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		operationLock?.ThrowIfLockedByOther( "Preview Latest Remote" );
		HpVersion? version = ( await HpEntry.GetRelatedRecordByIdsAsync<HpVersion>(
			[ entryId ], nameof( HpEntry.latest_version_id ),
			excludedFields: HpVersion.UsualExcludedFields, token: token ).ConfigureAwait( false ) )?.FirstOrDefault();
		if( version is null )
			return Result<bool>.Fail( $"No latest version found for entry {entryId}." );
		if( !LocalFileWriter.IsSingleSafeFileName( version.name ) )
			return Result<bool>.Fail( $"Refused opening unsafe remote file name for entry {entryId}." );
		if( SafeOpenPolicy.IsBlockedExtension( version.name ) )
			return Result<bool>.Fail( $"Refused opening executable or launcher file type '{Path.GetExtension( version.name.TrimEnd( ' ', '.' ) )}'." );

		string tempDir = PdmConstants.TemporaryPath;
		if( !await version.DownloadFileAsync( tempDir, token ).ConfigureAwait( false ) )
			return Result<bool>.Fail( $"Could not download latest version of '{version.name}'." );

		string? targetPath = PwaPaths.ResolveInsideRoot( tempDir, version.name, allowRoot: false );
		if( targetPath is null )
			return Result<bool>.Fail( $"Refused opening '{version.name}' outside temporary folder." );
		if( !SafeOpenPolicy.CanOpenFile( targetPath, out string safePath, out string openError ) )
			return Result<bool>.Fail( $"Refused opening '{version.name}': {openError}" );
		return OpenFile( safePath )
			? Result<bool>.Success( true )
			: Result<bool>.Fail( $"Could not open '{version.name}'." );
	}

	public IReadOnlyList<string> OpenContainingFolders( IEnumerable<EntryRow> entries )
	{
		operationLock?.ThrowIfLockedByOther( "Open Containing Folder" );
		List<string> errors = [];
		HashSet<string> opened = new( PwaPaths.PathComparer );
		foreach( EntryRow entry in entries )
		{
			try
			{
				if( !TryResolveEntryLocalFile( entry, out string? path, out string? resolveErr ) )
				{
					errors.Add( resolveErr ?? $"could not resolve folder for {entry.Name ?? "(unknown)"}" );
					continue;
				}
				if( File.Exists( path )
					&& Path.GetDirectoryName( path ) is { Length: > 0 } dir && opened.Add( dir ) )
				{
					if( !OpenFolder( dir ) )
						errors.Add( $"could not open folder '{dir}'" );
				}
			}
			catch( Exception ex )
			{
				HackLogger.Warn( nameof( EntryFileService ), $"Could not open containing folder for '{entry.Name ?? entry.FullName}': {ex.Message}", ex );
				errors.Add( $"could not open folder for {entry.Name ?? entry.FullName}: {ex.Message}" );
			}
		}
		return errors;
	}

	public bool OpenFolder( string path )
	{
		operationLock?.ThrowIfLockedByOther( "Open Folder" );
		if( !SafeOpenPolicy.CanOpenFolder( path, out string safePath, out string error ) )
		{
			HackLogger.Warn( nameof( EntryFileService ), $"Refused opening folder '{path}': {error}" );
			return false;
		}
		return Directory.Exists( safePath ) && ShellLauncher.OpenFolder( safePath );
	}

	public bool OpenFile( string path )
	{
		operationLock?.ThrowIfLockedByOther( "Open File" );
		if( !SafeOpenPolicy.CanOpenFile( path, out string safePath, out string error ) )
		{
			HackLogger.Warn( nameof( EntryFileService ), $"Refused opening file '{path}': {error}" );
			return false;
		}
		return ShellLauncher.OpenFile( safePath );
	}

	public List<FileInfo> FindLocalFiles( string directory, IEnumerable<EntryRow> entries )
	{
		ArgumentNullException.ThrowIfNull( entries );
		if( string.IsNullOrWhiteSpace( directory )
			|| !PwaPaths.IsInsideDirectory( directory, PwaPaths.Vault, allowRoot: true ) )
		{
			HackLogger.Warn( nameof( EntryFileService ), $"Refused enumerating local files outside vault or via symlink: '{directory}'." );
			return [];
		}

		List<FileInfo> found = [];
		foreach( EntryRow entry in entries ) {
			if( !LocalFileWriter.IsSingleSafeFileName( entry.Name ) )
				continue;
			string? resolved = PwaPaths.ResolveInsideRoot( directory, entry.Name, allowRoot: false );
			if( resolved is null || PwaPaths.IsReparsePointOrSymlink( resolved ) )
				continue;
			FileInfo info = new( resolved );
			if( info.Exists )
				found.Add( info );
		}
		return found;
	}

	public void DeleteFiles( IEnumerable<FileInfo> files )
	{
		ArgumentNullException.ThrowIfNull( files );
		operationLock?.ThrowIfLockedByOther( "Delete Local Files" );
		foreach( FileInfo file in files ) {
			if( file is null )
				continue;
			string fullPath = file.FullName;
			string? parentDir = file.DirectoryName;
			if( PwaPaths.IsReparsePointOrSymlink( fullPath )
				|| ( parentDir is { Length: > 0 } && PwaPaths.IsReparsePointOrSymlink( parentDir ) )
				|| !PwaPaths.IsInsideDirectory( fullPath, PwaPaths.Vault, allowRoot: false ) ) {
				HackLogger.Warn( nameof( EntryFileService ), $"Refused deleting symlink or unsafe path '{fullPath}'." );
				continue;
			}
			TryIo( $"delete '{fullPath}'", () => {
				FileOps.ClearReadOnlyIfPresent( fullPath );
				file.Delete();
			} );
		}
	}

	public int? CountFiles( string directory )
	{
		if( string.IsNullOrWhiteSpace( directory )
			|| !PwaPaths.IsInside( directory )
			|| PwaPaths.IsReparsePointOrSymlink( directory )
			|| !Directory.Exists( directory ) )
			return null;
		int? count = null;
		TryIo( $"count files in '{directory}'",
			() => count = Directory.EnumerateFiles( directory, "*", FileOps.RecursiveEnumOptions ).Count() );
		return count;
	}

	public void DeleteDirectory( string directory )
	{
		operationLock?.ThrowIfLockedByOther( "Delete Local Directory" );
		if( string.IsNullOrWhiteSpace( directory ) )
			return;
		if( !PwaPaths.IsInside( directory ) || PwaPaths.IsReparsePointOrSymlink( directory ) ) {
			HackLogger.Warn( nameof( EntryFileService ), $"Refused deleting directory outside vault or via symlink '{directory}'." );
			return;
		}
		TryIo( $"delete directory '{directory}'", () => {
			FileOps.ClearReadOnlyRecursive( directory );
			Directory.Delete( directory, true );
		} );
	}

	public async Task<HpVersion?> GetVersionAsync( int versionId )
	{
		if( versionId is 0
			|| await HpVersion.GetRecordByIdAsync( versionId, HpVersion.UsualExcludedFields )
				.ConfigureAwait( false ) is not { } version )
			return null;
		await QueryDependencies.PopulateEntryCheckoutOwnershipAsync( [ version ], CancellationToken.None )
			.ConfigureAwait( false );
		if( ResolveWorkingDirectory( version ) is not { } resolvedDir )
			return null;
		version.WinPathway = resolvedDir;
		return version;
	}

	public bool HasConflictingLocalCopy( HpVersion version )
	{
		if( !LocalFileWriter.IsSingleSafeFileName( version.name )
			|| ResolveWorkingDirectory( version ) is not { } workingDir
			|| PwaPaths.ResolveInsideRoot( workingDir, version.name, allowRoot: false ) is not { } targetPath
			|| !File.Exists( targetPath ) )
			return false;
		string? expectedChecksum = VersionFileService.ExpectedChecksum( version );
		return expectedChecksum is null || !Checksums.Matches( targetPath, expectedChecksum );
	}

	public Task<bool> HasConflictingLocalCopyAsync( HpVersion version, CancellationToken token = default )
		=> Task.Run( () => HasConflictingLocalCopy( version ), token );

	public async Task<Result<string>> DownloadVersionAsync( HpVersion version, bool toTemp, CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		using IDisposable? operationLease = operationLock?.AcquireOrThrow( "Download Version" );
		if( !LocalFileWriter.IsSingleSafeFileName( version.name ) )
			return Result<string>.Fail( "Refused downloading version with unsafe file name." );
		if( VersionFileService.HasUnsafeServerPath( version ) )
			return Result<string>.Fail( $"Refused downloading '{version.name}': invalid server path." );

		string? targetDir = toTemp ? TempDirectoryFor( version ) : ResolveWorkingDirectory( version );
		if( targetDir is null )
			return Result<string>.Fail( $"Could not resolve a safe target folder for '{version.name}'." );
		string allowedRoot = toTemp ? PdmConstants.TemporaryPath : PwaPaths.Vault;
		string? targetPath = PwaPaths.ResolveInsideRoot( targetDir, version.name, allowRoot: false );
		if( !PwaPaths.IsInsideDirectory( targetDir, allowedRoot, allowRoot: true )
			|| targetPath is null
			|| !PwaPaths.IsInsideDirectory( targetPath, allowedRoot, allowRoot: false ) )
			return Result<string>.Fail( $"Refused downloading '{version.name}' outside allowed directory." );

		return await version.DownloadFileAsync( targetDir, token ).ConfigureAwait( false )
			? Result<string>.Success( targetDir )
			: Result<string>.Fail( $"Could not download '{version.name}'." );
	}

	public Result<VersionMovePlan> PlanMove( HpVersion version, bool toTemp )
	{
		if( !LocalFileWriter.IsSingleSafeFileName( version.name ) )
			return Result<VersionMovePlan>.Fail( "Refused planning move for version with unsafe file name." );
		if( VersionFileService.HasUnsafeServerPath( version ) )
			return Result<VersionMovePlan>.Fail( $"Refused planning move for '{version.name}': invalid server path." );
		if( ResolveWorkingDirectory( version ) is not { } workingDir )
			return Result<VersionMovePlan>.Fail( $"Could not resolve a safe working folder for '{version.name}'." );

		string tempDir = TempDirectoryFor( version );
		string? tempTarget = PwaPaths.ResolveInsideRoot( tempDir, version.name, allowRoot: false );
		if( tempTarget is null || !PwaPaths.IsInsideDirectory( tempTarget, PdmConstants.TemporaryPath, allowRoot: false ) )
			return Result<VersionMovePlan>.Fail( $"Could not resolve a safe temporary path for '{version.name}'." );
		string? workingTarget = PwaPaths.ResolveInsideRoot( workingDir, version.name, allowRoot: false );
		if( workingTarget is null || !PwaPaths.IsInsideDirectory( workingTarget, PwaPaths.Vault, allowRoot: false ) )
			return Result<VersionMovePlan>.Fail( $"Could not resolve a safe working path for '{version.name}'." );

		FileInfo temp = new( tempTarget );
		FileInfo working = new( workingTarget );
		return Result<VersionMovePlan>.Success( toTemp ? new( working, temp, true ) : new( temp, working, false ) );
	}

	public async Task<Result<bool>> ExecuteMoveAsync( HpVersion version, VersionMovePlan plan, CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		using IDisposable? operationLease = operationLock?.AcquireOrThrow( "Move Version" );
		if( !LocalFileWriter.IsSingleSafeFileName( version.name ) )
			return Result<bool>.Fail( "Refused moving version with unsafe file name." );
		if( VersionFileService.HasUnsafeServerPath( version ) )
			return Result<bool>.Fail( $"Refused moving '{version.name}': invalid server path." );
		if( !plan.ToTemp && ResolveWorkingDirectory( version ) is null )
			return Result<bool>.Fail( $"Refused moving '{version.name}': could not resolve a safe working folder." );

		string allowedSourceRoot = plan.ToTemp ? PwaPaths.Vault : PdmConstants.TemporaryPath;
		string allowedDestRoot = plan.ToTemp ? PdmConstants.TemporaryPath : PwaPaths.Vault;
		string destinationDir = plan.To.DirectoryName ?? "";
		if( !IsSafePathInRoot( plan.To.FullName, allowedDestRoot, allowRoot: false ) )
			return Result<bool>.Fail( $"Refused moving '{version.name}' to unsafe or symlinked destination." );

		if( !plan.From.Exists )
		{
			return await version.DownloadFileAsync( destinationDir, token ).ConfigureAwait( false )
				? Result<bool>.Success( true )
				: Result<bool>.Fail( $"Could not download '{version.name}' to destination folder." );
		}
		if( plan.ToTemp && ResolveWorkingDirectory( version ) is null )
			return Result<bool>.Fail( $"Refused moving '{version.name}': could not resolve a safe working folder." );

		Result<bool> moved = MoveFile( plan.From, destinationDir, allowedSourceRoot, allowedDestRoot );
		if( !moved.Ok || !moved.Value )
			return moved;

		if( !plan.ToTemp && VersionFileService.ResolveOwnerFlag( version ) is not true )
			FileOps.SetReadOnly( plan.To.FullName, true );
		return Result<bool>.Success( true );
	}

	private static Result<bool> MoveFile( FileInfo source, string destinationDir, string allowedSourceRoot, string allowedDestRoot )
	{
		try
		{
			string target = !string.IsNullOrWhiteSpace( destinationDir ) && LocalFileWriter.IsSingleSafeFileName( source.Name )
				? PwaPaths.ResolveInsideRoot( destinationDir, source.Name, allowRoot: false ) ?? ""
				: "";
			if( target.Length == 0
				|| !IsSafePathInRoot( source.FullName, allowedSourceRoot, allowRoot: false )
				|| !IsSafePathInRoot( destinationDir, allowedDestRoot, allowRoot: true )
				|| !IsSafePathInRoot( target, allowedDestRoot, allowRoot: false ) )
			{
				HackLogger.Warn( nameof( EntryFileService ),
					$"Refused moving '{source.FullName}' to unsafe or symlinked destination '{destinationDir}'" );
				return Result<bool>.Fail( $"Refused moving '{source.Name}' to unsafe or symlinked destination." );
			}
			if( !Directory.Exists( destinationDir ) && !Directory.CreateDirectory( destinationDir ).Exists )
				return Result<bool>.Fail( $"Could not create destination directory '{destinationDir}'." );
			if( !IsSafePathInRoot( destinationDir, allowedDestRoot, allowRoot: true )
				|| !IsSafePathInRoot( target, allowedDestRoot, allowRoot: false ) )
				return Result<bool>.Fail( $"Refused moving '{source.Name}' to unsafe or symlinked destination." );
			string fullTarget = Path.GetFullPath( target );
			FileOps.ClearReadOnlyIfPresent( fullTarget );
			File.Move( source.FullName, fullTarget, overwrite: true );
			return Result<bool>.Success( true );
		}
		catch( Exception ex ) when(
			ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException or ArgumentException )
		{
			HackLogger.Warn( nameof( EntryFileService ), $"Could not move '{source.FullName}' to '{destinationDir}': {ex.Message}", ex );
			return Result<bool>.Fail( $"Could not move '{source.Name}': {ex.Message}" );
		}
	}

	internal static string TempDirectoryFor( HpVersion version )
	{
		string relative = !string.IsNullOrEmpty( version.dir_id?.name )
			? PwaPaths.ToRelative( version.dir_id.name )
			: !string.IsNullOrEmpty( version.windows_complete_name )
				? PwaPaths.FolderOf( version.windows_complete_name )
				: !string.IsNullOrEmpty( version.WinPathway )
					? PwaPaths.ToRelative( Path.IsPathFullyQualified( version.WinPathway )
						? PwaPaths.ToServerDirectory( version.WinPathway ) : version.WinPathway )
					: "";

		return string.IsNullOrEmpty( relative ) || PwaPaths.ContainsTraversalSegment( relative )
			? PdmConstants.TemporaryPath
			: PwaPaths.ResolveInsideRoot( PdmConstants.TemporaryPath, relative, allowRoot: true )
				?? PdmConstants.TemporaryPath;
	}

	private static bool TryResolveEntryLocalFile( EntryRow entry, out string? resolvedPath, out string? error )
	{
		resolvedPath = null;
		if( entry.FullName is null )
		{
			error = $"can't resolve {entry.Name ?? "(unknown)"}: missing local path";
			return false;
		}
		if( !string.IsNullOrEmpty( entry.Name ) && !LocalFileWriter.IsSingleSafeFileName( entry.Name ) )
		{
			error = $"refused unsafe file name '{entry.Name}'";
			return false;
		}
		bool hasRemoteId = entry.Id is not ( null or 0 );
		string? candidate = hasRemoteId ? PwaPaths.ToAbsolute( entry.FullName ) : entry.FullName;
		if( candidate is null
			|| !Path.IsPathFullyQualified( candidate )
			|| ( !hasRemoteId && ( !PwaPaths.IsInside( candidate ) || PwaPaths.IsReparsePointOrSymlink( candidate ) ) ) )
		{
			error = $"refused path outside vault or symlink: {entry.Name ?? entry.FullName}";
			return false;
		}
		string? dir = Path.GetDirectoryName( candidate );
		string fileName = Path.GetFileName( candidate );
		if( string.IsNullOrEmpty( dir )
			|| !LocalFileWriter.IsSingleSafeFileName( fileName )
			|| PwaPaths.ResolveInsideRoot( dir, fileName, allowRoot: false ) is not { } safePath
			|| !PwaPaths.IsInsideDirectory( safePath, PwaPaths.Vault, allowRoot: false )
			|| PwaPaths.IsReparsePointOrSymlink( safePath ) )
		{
			error = $"refused unsafe local path for {entry.Name ?? entry.FullName}";
			return false;
		}
		resolvedPath = safePath;
		error = null;
		return true;
	}

	private static string? ResolveWorkingDirectory( HpVersion version )
	{
		if( version.windows_complete_name is not { Length: > 0 }
			&& version.WinPathway is { Length: > 0 } wp && Path.IsPathFullyQualified( wp ) )
			return !string.IsNullOrWhiteSpace( PwaPaths.Vault )
				&& PwaPaths.IsInsideDirectory( wp, PwaPaths.Vault, allowRoot: true )
				? PwaPaths.NormalizeFull( wp ) : null;
		return version.LocalDirectory();
	}

	private static bool IsSafePathInRoot( string path, string root, bool allowRoot )
		=> PwaPaths.IsInsideDirectory( path, root, allowRoot ) && !PwaPaths.IsReparsePointOrSymlink( path );

	private static void TryIo( string action, Action work )
	{
		try
		{
			work();
		}
		catch( Exception ex ) when(
			ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException or ArgumentException )
		{
			HackLogger.Warn( nameof( EntryFileService ), $"Could not {action}: {ex.Message}", ex );
		}
	}
}