using System.Collections.Concurrent;

using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Odoo.Models;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;

namespace HackPDM.Core.Queries;

public readonly record struct EntryLoadProgress( string Phase, int Completed = 0, int Total = 0 );

/// <summary>Combines Odoo entries with local files in a directory and resolves each file's sync status (LoadAsync -> Shape).</summary>
public interface IQueryEntryList
{
	Task<EntryListResult> LoadAsync(
		int? directoryId, string? treePath, bool includeDeleted, bool filterUnknownTypes, CancellationToken token );

	Task<EntryListResult> LoadAsync(
		int? directoryId, string? treePath, bool includeDeleted, bool filterUnknownTypes,
		IProgress<EntryLoadProgress>? progress, CancellationToken token )
		=> LoadAsync( directoryId, treePath, includeDeleted, filterUnknownTypes, token );

	Task<EntryRow?> RefreshRowAsync(
		EntryRow? existing, string localPath, bool filterUnknownTypes, CancellationToken token = default );
}

public sealed class QueryEntryList : IQueryEntryList
{
	private const int MaxCachedChecksums = 10_000;
	private static readonly int[] RetryDelaysMs = [ 200, 400, 800 ];

	private readonly record struct CachedChecksum( long Length, long LastWriteUtcTicks, string Sha1 );
	private readonly ConcurrentDictionary<string, CachedChecksum> _checksumCache = new( PwaPaths.PathComparer );

	public Task<EntryListResult> LoadAsync(
		int? directoryId, string? treePath, bool includeDeleted, bool filterUnknownTypes, CancellationToken token )
		=> LoadAsync( directoryId, treePath, includeDeleted, filterUnknownTypes, progress: null, token );

	public async Task<EntryListResult> LoadAsync(
		int? directoryId, string? treePath, bool includeDeleted, bool filterUnknownTypes,
		IProgress<EntryLoadProgress>? progress, CancellationToken token )
	{
		string? localFolder = treePath is null ? PwaPaths.Vault : PwaPaths.ToAbsolute( treePath );
		Task<Dictionary<string, FileInfo>> localScanTask = treePath is not null && localFolder is not null
			? Task.Run( () => ScanLocalDirectory( localFolder ), token )
			: Task.FromResult( new Dictionary<string, FileInfo>( PwaPaths.PathComparer ) );

		IReadOnlyList<RemoteEntryDto>? remote = await FetchRemoteEntriesAsync(
			directoryId, includeDeleted, progress, token ).ConfigureAwait( false );
		Dictionary<string, FileInfo> localFilesByPath = await localScanTask.ConfigureAwait( false );
		token.ThrowIfCancellationRequested();

		string? folderRelPath = localFolder is not null && ( remote is { Count: > 0 } || localFilesByPath.Count > 0 )
			? PwaPaths.ToTreeFolderPath( localFolder ) : null;

		HashSet<string> matchedPaths = new( PwaPaths.PathComparer );
		HackFile?[]? resolvedLocals = remote is { Count: > 0 } && localFilesByPath.Count > 0 && localFolder is not null
			? await MatchAndHashLocalsAsync( remote, localFolder, localFilesByPath, matchedPaths, folderRelPath, progress, token )
				.ConfigureAwait( false )
			: null;

		token.ThrowIfCancellationRequested();
		List<HackFile> localOnlyFiles = localFilesByPath.Count > matchedPaths.Count
			? [ .. localFilesByPath.Where( kv => !matchedPaths.Contains( kv.Key ) )
				.Select( kv => CreateHackFile( kv.Value, folderRelPath, computeChecksum: false ) ) ]
			: [];

		progress?.Report( new EntryLoadProgress( "Preparing entry list…" ) );
		return Shape( remote, resolvedLocals, localOnlyFiles, OdooDefaults.Instance, filterUnknownTypes );
	}

	public async Task<EntryRow?> RefreshRowAsync(
		EntryRow? existing, string localPath, bool filterUnknownTypes, CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		RemoteEntryDto? remote = existing?.Remote;
		HackFile? local = await ReadLocalFileWithRetryAsync( localPath, remote, token ).ConfigureAwait( false );
		OdooDefaults defaults = OdooDefaults.Instance;
		if( remote is not null )
			return ShapeRemoteRow( remote, local, defaults );
		return local is null ? null : ShapeLocalRow( local, filterUnknownTypes, defaults );
	}

	/// <summary>Pure projection converting loaded remote entries and local files into display rows.</summary>
	internal static EntryListResult Shape(
		IReadOnlyList<RemoteEntryDto>? remote, HackFile?[]? resolvedLocals, IReadOnlyList<HackFile> localOnlyFiles,
		OdooDefaults defaults, bool filterUnknownTypes )
	{
		int remoteCount = remote?.Count ?? 0;
		List<EntryRow> rows = new( remoteCount + localOnlyFiles.Count );
		int matchedCount = 0;

		if( remote is { Count: > 0 } )
		{
			for( int i = 0; i < remote.Count; i++ )
			{
				HackFile? local = resolvedLocals is not null && i < resolvedLocals.Length ? resolvedLocals[ i ] : null;
				if( local is not null )
					matchedCount++;
				rows.Add( ShapeRemoteRow( remote[ i ], local, defaults ) );
			}
		}

		for( int i = 0; i < localOnlyFiles.Count; i++ )
			rows.Add( ShapeLocalRow( localOnlyFiles[ i ], filterUnknownTypes, defaults ) );

		return new EntryListResult( rows, remoteCount, localOnlyFiles.Count, matchedCount );
	}

	internal static EntryRow ShapeRemoteRow( RemoteEntryDto entry, HackFile? local, OdooDefaults defaults )
	{
		OdooLookupCache lookups = defaults.Lookups;
		HpUser? checkout = entry.CheckoutUserId is int userId ? lookups.IdToUser.GetValueOrDefault( userId ) : null;
		object latestChecksum = (object?)ResolveRemoteChecksum( entry ) ?? false;
		FileStatus status = EntryStatusResolver.ResolveRemote(
			entry.Deleted, entry.CheckoutUserId, defaults.OdooId, latestChecksum,
			local?.Checksum, entry.LatestDate ?? default, local?.ModifiedDate );

		return new EntryRow
		{
			Id = entry.Id,
			Name = entry.Name,
			Type = entry.Type,
			Size = entry.Size,
			Checkout = checkout,
			ReprType = local?.Exists is true ? EntryReprType.Both : EntryReprType.Remote,
			LatestReleaseId = entry.LatestReleaseId,
			LatestId = entry.LatestVersionId,
			RemoteDate = entry.LatestDate,
			LocalDate = local?.ModifiedDate.Year is null or 1 ? null : local?.ModifiedDate,
			Status = status,
			Category = ResolveCategory( entry.Category, lookups ),
			FullName = entry.FullName,
			LocalFile = local?.Exists is true ? local.Info : null,
			Remote = entry,
		};
	}

	internal static EntryRow ShapeLocalRow( HackFile file, bool filterUnknownTypes, OdooDefaults defaults )
	{
		OdooLookupCache lookups = defaults.Lookups;
		string extension = file.TypeExt?.ToLowerInvariant() ?? "";
		FileStatus status = EntryStatusResolver.ResolveLocal(
			lookups.RestrictTypes is true, filterUnknownTypes,
			lookups.ExtToType.ContainsKey( extension ), EntryStatusResolver.IsFilteredName( file.Name ) );

		return new EntryRow
		{
			Id = null,
			Name = file.Name,
			Type = extension.TrimStart( '.' ),
			Size = file.FileSize,
			LocalDate = file.ModifiedDate,
			RemoteDate = null,
			Status = status,
			Checkout = null,
			Category = lookups.ExtToCat.GetValueOrDefault( extension ),
			FullName = file.FullPath,
			LocalFile = file.Exists is true ? file.Info : null,
			ReprType = EntryReprType.Local,
		};
	}

	private static string? ResolveRemoteChecksum( RemoteEntryDto entry )
		=> entry.LatestChecksum ?? ( entry.LatestVersionId is > 0 && entry.Size == 0 ? Checksums.EmptySha1 : null );

	private static async Task<IReadOnlyList<RemoteEntryDto>?> FetchRemoteEntriesAsync(
		int? directoryId, bool includeDeleted, IProgress<EntryLoadProgress>? progress, CancellationToken token )
	{
		if( directoryId is not int id || id == 0 )
			return null;
		progress?.Report( new EntryLoadProgress( "Fetching entries from Odoo…" ) );
		Result<IReadOnlyList<RemoteEntryDto>> entries = await HpDirectory
			.GetEntriesAsync( id, includeDeleted, token ).ConfigureAwait( false );
		token.ThrowIfCancellationRequested();
		if( !entries.Ok )
		{
			HackLogger.Error( "EntryList", $"Entries of directory {id} could not be read: {entries.Error}" );
			throw new OdooException( $"Could not load directory entries: {entries.Error}" );
		}
		return entries.Value;
	}

	private static bool TryFastChecksum( RemoteEntryDto? entry, long localLength, out string? checksum )
	{
		if( entry is not { Deleted: false, CheckoutUserId: null or 0 } || ResolveRemoteChecksum( entry ) is null )
			checksum = null;
		else if( localLength == 0 )
			checksum = Checksums.EmptySha1;
		else if( entry.Size > 0 && localLength != entry.Size )
			checksum = "!";
		else
		{
			checksum = null;
			return false;
		}
		return true;
	}

	private async Task<HackFile?[]> MatchAndHashLocalsAsync(
		IReadOnlyList<RemoteEntryDto> remote, string localFolder, Dictionary<string, FileInfo> localFilesByPath,
		HashSet<string> matchedPaths, string? folderRelPath, IProgress<EntryLoadProgress>? progress, CancellationToken token )
	{
		HackFile?[] resolved = new HackFile?[ remote.Count ];
		List<(int Index, FileInfo Info)> toHash = [];
		Dictionary<string, FileInfo>? byNameCi = null;

		for( int i = 0; i < remote.Count; i++ )
		{
			RemoteEntryDto entry = remote[ i ];
			if( entry.FullName is not { } remotePath || PwaPaths.ContainsTraversalSegment( remotePath )
				|| !LocalFileWriter.IsSingleSafeFileName( entry.Name ) )
				continue;

			if( !localFilesByPath.TryGetValue( Path.Combine( localFolder, entry.Name ), out FileInfo? localInfo ) )
			{
				byNameCi ??= BuildCaseInsensitiveNameMap( localFilesByPath );
				if( !byNameCi.TryGetValue( entry.Name, out localInfo ) || matchedPaths.Contains( localInfo.FullName ) )
					continue;
			}

			matchedPaths.Add( localInfo.FullName );
			if( TryFastChecksum( entry, localInfo.Length, out string? fastChecksum ) )
				resolved[ i ] = CreateHackFile( localInfo, folderRelPath, checksum: fastChecksum );
			else
				toHash.Add( ( i, localInfo ) );
		}

		if( toHash.Count > 0 )
		{
			int total = toHash.Count;
			int done = 0;
			progress?.Report( new EntryLoadProgress(
				$"Comparing {total} local file{( total == 1 ? "" : "s" )}…", 0, total ) );

			ParallelOptions opts = AsyncHelper.ParallelOptions( FileOps.DiskParallelism, token );
			await Parallel.ForEachAsync( toHash, opts, ( item, ct ) =>
			{
				ct.ThrowIfCancellationRequested();
				resolved[ item.Index ] = CreateHackFile( item.Info, folderRelPath, computeChecksum: true );
				int current = Interlocked.Increment( ref done );
				if( current == total || current % 16 == 0 )
					progress?.Report( new EntryLoadProgress(
						$"Comparing local files ({current} / {total})…", current, total ) );
				return ValueTask.CompletedTask;
			} ).ConfigureAwait( false );
		}
		return resolved;
	}

	private static HpCategory? ResolveCategory( string? category, OdooLookupCache lookups )
	{
		if( category is null )
			return null;
		if( lookups.NameToCategory.TryGetValue( category, out HpCategory? found ) )
			return found;
		return lookups.NameToCategory.Count == 0 && lookups.HpCategories is { } cats
			? Array.Find( cats, c => string.Equals( c.name, category, StringComparison.Ordinal ) ) : null;
	}

	private static Dictionary<string, FileInfo> BuildCaseInsensitiveNameMap( Dictionary<string, FileInfo> filesByPath )
	{
		Dictionary<string, FileInfo> map = new( filesByPath.Count, StringComparer.OrdinalIgnoreCase );
		foreach( FileInfo file in filesByPath.Values.OrderBy( static f => f.Name, StringComparer.Ordinal ) )
			map.TryAdd( file.Name, file );
		return map;
	}

	private static Dictionary<string, FileInfo> ScanLocalDirectory( string folderPath )
	{
		Dictionary<string, FileInfo> files = new( PwaPaths.PathComparer );
		if( string.IsNullOrEmpty( folderPath ) || !Directory.Exists( folderPath ) )
			return files;
		DirectoryInfo dir = new( Path.GetFullPath( folderPath ) );
		foreach( FileInfo file in dir.EnumerateFiles( "*", FileOps.ShallowEnumOptions ) )
			files[ file.FullName ] = file;
		return files;
	}

	private HackFile CreateHackFile(
		FileInfo fileInfo, string? relativeFolder, bool computeChecksum = false, string? checksum = null )
	{
		HackFile hack = new( fileInfo, computeChecksum: false );
		if( checksum is not null )
			hack.Checksum = checksum;
		else if( computeChecksum && fileInfo.Exists )
			hack.Checksum = GetOrComputeChecksum( fileInfo );
		if( relativeFolder is not null )
			hack.RelativePath = relativeFolder;
		return hack;
	}

	private string? GetOrComputeChecksum( FileInfo fileInfo )
	{
		long length = fileInfo.Length;
		long ticks = fileInfo.LastWriteTimeUtc.Ticks;
		string path = fileInfo.FullName;
		if( _checksumCache.TryGetValue( path, out CachedChecksum cached )
			&& cached.Length == length && cached.LastWriteUtcTicks == ticks )
			return cached.Sha1;

		string? sha1 = Checksums.OfFile( path );
		if( sha1 is not null )
		{
			if( _checksumCache.Count >= MaxCachedChecksums )
				_checksumCache.Clear();
			_checksumCache[ path ] = new CachedChecksum( length, ticks, sha1 );
		}
		return sha1;
	}

	private Task<HackFile?> ReadLocalFileWithRetryAsync( string localPath, RemoteEntryDto? remote, CancellationToken token )
		=> Task.Run( async () =>
		{
			for( int attempt = 0; ; attempt++ )
			{
				token.ThrowIfCancellationRequested();
				if( !File.Exists( localPath ) )
					return null;
				HackFile? local = HackFile.GetFromPath( localPath, computeChecksum: false ) is { Exists: true } hack ? hack : null;
				if( local is null )
					return null;
				if( TryFastChecksum( remote, local.FileSize ?? 0, out string? fastChecksum ) )
				{
					local.Checksum = fastChecksum;
					return local;
				}
				local.Checksum = local.Info is { } info ? GetOrComputeChecksum( info ) : Checksums.OfFile( localPath );
				if( local.Checksum is not null || attempt >= RetryDelaysMs.Length || !File.Exists( localPath ) )
					return local;
				await Task.Delay( RetryDelaysMs[ attempt ], token ).ConfigureAwait( false );
			}
		}, token );
}
