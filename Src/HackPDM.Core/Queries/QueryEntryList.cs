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
	Task<EntryListResult> LoadAsync( int? directoryId, string? treePath, bool includeDeleted, bool filterUnknownTypes, CancellationToken token );

	Task<EntryListResult> LoadAsync(
		int? directoryId,
		string? treePath,
		bool includeDeleted,
		bool filterUnknownTypes,
		IProgress<EntryLoadProgress>? progress,
		CancellationToken token )
		=> LoadAsync( directoryId, treePath, includeDeleted, filterUnknownTypes, token );

	Task<EntryRow?> RefreshRowAsync( EntryRow? existing, string localPath, bool filterUnknownTypes, CancellationToken token = default );
}

public sealed class QueryEntryList : IQueryEntryList
{
	private const int MaxCachedChecksums = 10_000;
	private static readonly int HashConcurrency = Math.Clamp( Environment.ProcessorCount, 2, 8 );
	private static readonly int[] RetryDelaysMs = [ 200, 400, 800 ];
	private static readonly EnumerationOptions LocalFilesOptions = new()
	{
		RecurseSubdirectories = false,
		IgnoreInaccessible = true,
		ReturnSpecialDirectories = false,
		AttributesToSkip = FileAttributes.ReparsePoint,
	};

	private readonly record struct CachedChecksum( long Length, long LastWriteUtcTicks, string Sha1 );
	private readonly ConcurrentDictionary<string, CachedChecksum> _checksumCache = new( PwaPaths.PathComparer );

	public Task<EntryListResult> LoadAsync( int? directoryId, string? treePath, bool includeDeleted, bool filterUnknownTypes, CancellationToken token )
		=> LoadAsync( directoryId, treePath, includeDeleted, filterUnknownTypes, progress: null, token );

	public async Task<EntryListResult> LoadAsync(
		int? directoryId,
		string? treePath,
		bool includeDeleted,
		bool filterUnknownTypes,
		IProgress<EntryLoadProgress>? progress,
		CancellationToken token )
	{
		var (remote, resolvedLocals, localOnlyFiles) = await LoadRawAsync( directoryId, treePath, includeDeleted, progress, token ).ConfigureAwait( false );
		progress?.Report( new EntryLoadProgress( "Preparing entry list…" ) );
		return Shape( remote, resolvedLocals, localOnlyFiles, OdooDefaults.Instance, filterUnknownTypes );
	}

	public async Task<EntryRow?> RefreshRowAsync( EntryRow? existing, string localPath, bool filterUnknownTypes, CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		HackFile? local = await ReadLocalFileWithRetryAsync( localPath, token ).ConfigureAwait( false );
		OdooDefaults defaults = OdooDefaults.Instance;
		if( existing?.Remote is { } remote )
			return ShapeRemoteRow( remote, local, defaults );
		return local is null ? null : ShapeLocalRow( local, filterUnknownTypes, defaults );
	}

	private async Task<(IReadOnlyList<RemoteEntryDto>? Remote, HackFile?[]? ResolvedLocals, List<HackFile> LocalOnlyFiles)> LoadRawAsync(
		int? directoryId,
		string? treePath,
		bool includeDeleted,
		IProgress<EntryLoadProgress>? progress,
		CancellationToken token )
	{
		string? localFolder = treePath is null ? PwaPaths.Vault : PwaPaths.ToAbsolute( treePath );
		Task<Dictionary<string, FileInfo>> localScanTask = treePath is not null && localFolder is not null
			? Task.Run( () => ScanLocalDirectory( localFolder ), token )
			: Task.FromResult( new Dictionary<string, FileInfo>( PwaPaths.PathComparer ) );

		IReadOnlyList<RemoteEntryDto>? remote = null;
		if( directoryId is int id and not 0 )
		{
			progress?.Report( new EntryLoadProgress( "Fetching entries from Odoo…" ) );
			Result<IReadOnlyList<RemoteEntryDto>> entries = await HpDirectory.GetEntriesAsync( id, includeDeleted, token ).ConfigureAwait( false );
			token.ThrowIfCancellationRequested();
			if( !entries.Ok )
			{
				HackLogger.Error( "EntryList", $"Entries of directory {id} could not be read: {entries.Error}" );
				throw new OdooException( $"Could not load directory entries: {entries.Error}" );
			}
			remote = entries.Value;
		}

		Dictionary<string, FileInfo> localFilesByPath = await localScanTask.ConfigureAwait( false );
		token.ThrowIfCancellationRequested();

		HashSet<string> matchedLocalPaths = new( PwaPaths.PathComparer );
		HackFile?[]? resolvedLocals = null;
		string? folderRelPath = localFolder is not null && ( remote is { Count: > 0 } || localFilesByPath.Count > 0 )
			? PwaPaths.ToTreeFolderPath( localFolder )
			: null;

		if( remote is { Count: > 0 } )
		{
			resolvedLocals = new HackFile?[ remote.Count ];
			List<(int Index, FileInfo Info)> toHash = [];
			Dictionary<string, FileInfo>? localFilesByNameIgnoreCase = null;

			for( int i = 0; i < remote.Count; i++ )
			{
				RemoteEntryDto entry = remote[ i ];
				if( entry.FullName is not { } remotePath || PwaPaths.ToAbsolute( remotePath ) is not { } candidate )
					continue;

				string fullLocalPath = Path.GetFullPath( candidate );
				if( !localFilesByPath.TryGetValue( fullLocalPath, out FileInfo? localInfo ) )
				{
					localFilesByNameIgnoreCase ??= BuildCaseInsensitiveNameMap( localFilesByPath );
					string targetName = entry.Name ?? Path.GetFileName( fullLocalPath );
					if( !localFilesByNameIgnoreCase.TryGetValue( targetName, out localInfo ) || matchedLocalPaths.Contains( localInfo.FullName ) )
						continue;
				}

				matchedLocalPaths.Add( localInfo.FullName );
				bool hasVersionChecksum = entry.LatestChecksum is string || ( entry.LatestVersionId is > 0 && entry.Size == 0 );
				bool needsChecksum = !entry.Deleted && entry.CheckoutUserId is null or 0 && hasVersionChecksum;
				if( needsChecksum )
					toHash.Add( ( i, localInfo ) );
				else
					resolvedLocals[ i ] = CreateHackFileFromInfo( localInfo, folderRelPath, computeChecksum: false );
			}

			if( toHash.Count > 0 )
			{
				int total = toHash.Count;
				int done = 0;
				progress?.Report( new EntryLoadProgress( $"Comparing {total} local file{( total == 1 ? "" : "s" )}…", 0, total ) );

				await Parallel.ForEachAsync(
					toHash,
					new ParallelOptions { MaxDegreeOfParallelism = HashConcurrency, CancellationToken = token },
					( item, ct ) =>
					{
						ct.ThrowIfCancellationRequested();
						resolvedLocals[ item.Index ] = CreateHackFileFromInfo( item.Info, folderRelPath, computeChecksum: true );
						int current = Interlocked.Increment( ref done );
						if( current == total || current % 16 == 0 )
							progress?.Report( new EntryLoadProgress( $"Comparing local files ({current} / {total})…", current, total ) );
						return ValueTask.CompletedTask;
					} ).ConfigureAwait( false );
			}
		}

		token.ThrowIfCancellationRequested();
		List<HackFile> localOnlyFiles = [];
		if( localFilesByPath.Count > matchedLocalPaths.Count )
		{
			foreach( var (fullPath, fileInfo) in localFilesByPath )
			{
				if( !matchedLocalPaths.Contains( fullPath ) )
					localOnlyFiles.Add( CreateHackFileFromInfo( fileInfo, folderRelPath, computeChecksum: false ) );
			}
		}

		return ( remote, resolvedLocals, localOnlyFiles );
	}

	/// <summary>Pure projection converting loaded remote entries and local files into display rows.</summary>
	internal static EntryListResult Shape(
		IReadOnlyList<RemoteEntryDto>? remote,
		HackFile?[]? resolvedLocals,
		IReadOnlyList<HackFile> localOnlyFiles,
		OdooDefaults defaults,
		bool filterUnknownTypes )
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
		HpUser? checkout = entry.CheckoutUserId is int userId ? defaults.IdToUser.GetValueOrDefault( userId ) : null;
		object latestChecksum = entry.LatestChecksum
			?? ( entry.LatestVersionId is > 0 && entry.Size == 0 ? (object)Checksums.EmptySha1 : false );
		FileStatus status = EntryStatusResolver.ResolveRemote(
			deleted: entry.Deleted,
			checkoutUserId: entry.CheckoutUserId,
			myUserId: defaults.OdooId,
			latestChecksum: latestChecksum,
			localChecksum: local?.Checksum,
			remoteDate: entry.LatestDate ?? default,
			localModified: local?.ModifiedDate );

		HpCategory? resolvedCategory = null;
		if( entry.Category is string category )
		{
			if( !defaults.NameToCategory.TryGetValue( category, out resolvedCategory )
				&& defaults.NameToCategory.Count == 0
				&& defaults.HpCategories is { } cats )
			{
				for( int i = 0; i < cats.Length; i++ )
				{
					if( string.Equals( cats[ i ].name, category, StringComparison.Ordinal ) )
					{
						resolvedCategory = cats[ i ];
						break;
					}
				}
			}
		}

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
			Category = resolvedCategory,
			FullName = entry.FullName,
			LocalFile = local?.Exists is true ? local.Info : null,
			Remote = entry,
		};
	}

	internal static EntryRow ShapeLocalRow( HackFile file, bool filterUnknownTypes, OdooDefaults defaults )
	{
		string extension = file.TypeExt?.ToLowerInvariant() ?? "";
		FileStatus status = EntryStatusResolver.ResolveLocal(
			restrictTypes: defaults.RestrictTypes is true,
			filtered: filterUnknownTypes,
			knownType: defaults.ExtToType.ContainsKey( extension ),
			ignored: EntryStatusResolver.IsFilteredName( file.Name ) );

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
			Category = defaults.ExtToCat.GetValueOrDefault( extension ),
			FullName = file.FullPath,
			LocalFile = file.Exists is true ? file.Info : null,
			ReprType = EntryReprType.Local,
		};
	}

	private static Dictionary<string, FileInfo> BuildCaseInsensitiveNameMap( Dictionary<string, FileInfo> localFilesByPath )
	{
		Dictionary<string, FileInfo> map = new( localFilesByPath.Count, StringComparer.OrdinalIgnoreCase );
		foreach( FileInfo file in localFilesByPath.Values.OrderBy( static f => f.Name, StringComparer.Ordinal ) )
			map.TryAdd( file.Name, file );
		return map;
	}

	private static Dictionary<string, FileInfo> ScanLocalDirectory( string folderPath )
	{
		Dictionary<string, FileInfo> files = new( PwaPaths.PathComparer );
		if( string.IsNullOrEmpty( folderPath ) || !Directory.Exists( folderPath ) )
			return files;

		DirectoryInfo dir = new( Path.GetFullPath( folderPath ) );
		foreach( FileInfo file in dir.EnumerateFiles( "*", LocalFilesOptions ) )
			files[ file.FullName ] = file;
		return files;
	}

	private HackFile CreateHackFileFromInfo( FileInfo fileInfo, string? relativeFolder, bool computeChecksum )
	{
		HackFile hack;
		if( !computeChecksum || !fileInfo.Exists )
		{
			hack = new( fileInfo, computeChecksum: false );
		}
		else
		{
			long length = fileInfo.Length;
			long ticks = fileInfo.LastWriteTimeUtc.Ticks;
			string path = fileInfo.FullName;
			if( _checksumCache.TryGetValue( path, out CachedChecksum cached )
				&& cached.Length == length
				&& cached.LastWriteUtcTicks == ticks )
			{
				hack = new( fileInfo, computeChecksum: false ) { Checksum = cached.Sha1 };
			}
			else
			{
				hack = new( fileInfo, computeChecksum: true );
				if( hack.Checksum is { } sha1 )
				{
					if( _checksumCache.Count >= MaxCachedChecksums )
						_checksumCache.Clear();
					_checksumCache[ path ] = new CachedChecksum( length, ticks, sha1 );
				}
			}
		}

		if( relativeFolder is not null )
			hack.RelativePath = relativeFolder;
		return hack;
	}

	private static Task<HackFile?> ReadLocalFileWithRetryAsync( string localPath, CancellationToken token )
		=> Task.Run( async () =>
		{
			for( int attempt = 0; ; attempt++ )
			{
				token.ThrowIfCancellationRequested();
				if( !File.Exists( localPath ) )
					return null;
				HackFile? local = HackFile.GetFromPath( localPath ) is { Exists: true } hack ? hack : null;
				if( local is null || local.Checksum is not null || attempt >= RetryDelaysMs.Length || !File.Exists( localPath ) )
					return local;
				await Task.Delay( RetryDelaysMs[ attempt ], token ).ConfigureAwait( false );
			}
		}, token );
}
