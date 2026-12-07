using System.Collections.Concurrent;
using System.Text.Json;

using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Odoo.Models;
using HackPDM.Core.Services;

namespace HackPDM.Core.Pdm;

/// <summary>Single-version downloads, previews, local lookup, and file moves.</summary>
public static class VersionFileService
{
	private const string FileContents = nameof( HpVersion.file_contents );

	public static async Task<byte[]?> DownloadContentsAsync( this HpVersion version, CancellationToken token = default )
	{
		if( version.id is not int id || id == 0 )
			return null;
		if( version.file_size == 0 )
			return [];
		if( ContentTransfer.IsLarge( version.file_size ) )
			return ( await ContentTransfer.DownloadBytesAsync( version, token ).ConfigureAwait( false ) ).Value;

		Result<JsonElement> raw = await OdooRpc.ExecuteAsync<JsonElement>(
			HpVersion.ModelName,
			"read",
			[ new[] { id }, new[] { FileContents } ],
			OdooRpc.BulkTimeout,
			token ).ConfigureAwait( false );
		if( !raw.Ok || raw.Value.ValueKind != JsonValueKind.Array || raw.Value.GetArrayLength() == 0 )
			return null;
		JsonElement first = raw.Value[ 0 ];
		if( first.ValueKind != JsonValueKind.Object
			|| !first.TryGetProperty( FileContents, out JsonElement data )
			|| data.ValueKind != JsonValueKind.String )
			return null;
		byte[]? decodedBytes = null;
		if( data.TryGetBytesFromBase64( out byte[]? decoded ) )
		{
			decodedBytes = decoded.Length > 0 || ( version.file_size ?? 0 ) == 0 ? decoded : null;
		}
		else
		{
			string? b64 = data.GetString();
			if( b64 is null )
				return null;
			if( b64.Length == 0 )
			{
				decodedBytes = ( version.file_size ?? 0 ) == 0 ? [] : null;
			}
			else
			{
				try
				{
					decodedBytes = Convert.FromBase64String( b64 );
				}
				catch( FormatException ex )
				{
					HackLogger.Warn( nameof( VersionFileService ), $"Invalid base64 payload for version {id}: {ex.Message}", ex );
					return null;
				}
			}
		}

		if( decodedBytes is null )
			return null;
		if( DownloadOperations.ExpectedChecksum( version ) is { } expected )
		{
			string actual = Checksums.OfBytes( decodedBytes );
			if( !string.Equals( actual, expected, StringComparison.OrdinalIgnoreCase ) )
			{
				HackLogger.Warn( nameof( VersionFileService ), $"Inline download checksum mismatch for version {id} (expected {expected}, got {actual})." );
				return null;
			}
		}
		return decodedBytes;
	}

	public static string? LocalDirectory( this HpVersion version )
	{
		if( version.windows_complete_name is { Length: > 0 } full )
		{
			string? abs = PwaPaths.ToAbsolute( full );
			return abs is not null && Path.GetDirectoryName( abs ) is { Length: > 0 } dir ? dir : null;
		}
		string vault = PwaPaths.Vault;
		if( string.IsNullOrWhiteSpace( vault ) )
			return null;
		string rel = ( version.WinPathway ?? "" )
			.Replace( '\\', Path.DirectorySeparatorChar )
			.Replace( '/', Path.DirectorySeparatorChar )
			.TrimStart( Path.DirectorySeparatorChar );
		if( Path.IsPathRooted( rel ) || PwaPaths.ContainsTraversalSegment( rel ) )
			return null;
		return PwaPaths.ResolveRelativeInRoot( vault, rel, matchExistingCase: true, allowRoot: true );
	}

	public static async Task<bool> DownloadFileAsync( this HpVersion version, CancellationToken token = default )
		=> version.LocalDirectory() is { } localDir
			&& await version.DownloadFileAsync( localDir, token ).ConfigureAwait( false );

	public static async Task<bool> DownloadFileAsync( this HpVersion version, string? toPath, CancellationToken token = default )
	{
		if( !LocalFileWriter.IsSingleSafeFileName( version.name ) || string.IsNullOrWhiteSpace( toPath ) )
			return false;
		if( version.windows_complete_name is { Length: > 0 } full && PwaPaths.ToAbsolute( full ) is null )
			return false;

		string? allowedRoot = null;
		string vault = PwaPaths.Vault;
		string tempRoot = PdmConstants.TemporaryPath;
		if( !string.IsNullOrWhiteSpace( vault ) && PwaPaths.IsInsideDirectory( toPath, vault, allowRoot: true ) )
			allowedRoot = vault;
		else if( !string.IsNullOrWhiteSpace( tempRoot ) && PwaPaths.IsInsideDirectory( toPath, tempRoot, allowRoot: true ) )
			allowedRoot = tempRoot;
		if( allowedRoot is null )
			return false;

		token.ThrowIfCancellationRequested();

		if( version.file_contents is null && ContentTransfer.IsLarge( version.file_size ) )
		{
			Result<string> temp = await ContentTransfer.DownloadToTempFileAsync( version, token ).ConfigureAwait( false );
			if( !temp.Ok || string.IsNullOrEmpty( temp.Value ) )
				return false;
			HackFile large = version.ToHackFile( contentsInFile: true );
			large.DirectoryName = toPath;
			bool moved = await LocalFileWriter.WriteFromFileInRootAsync( large, temp.Value, allowedRoot ).ConfigureAwait( false );
			if( !moved )
			{
				FileOps.TryDelete( temp.Value );
				return false;
			}
			return true;
		}

		byte[]? contents = version.file_contents ?? ( version.file_size == 0 ? [] : await version.DownloadContentsAsync( token ).ConfigureAwait( false ) );
		if( contents is null )
			return false;
		HackFile hack = new( version.name, null )
		{
			FileContents = contents,
			DirectoryName = toPath,
			Owner = version.IsEntryCheckedOutToCurrentUser ?? ( version.checkout_user?.id is not null ? OdooDefaults.Instance?.OdooId == version.checkout_user.id : null ),
		};
		hack.SetModifiedDate( version.file_modify_stamp ?? default );
		bool wrote = await LocalFileWriter.WriteInRootAsync( hack, allowedRoot, token ).ConfigureAwait( false ) is not null;
		version.file_contents = null;
		return wrote;
	}

	public static Task<List<HpVersion>> DownloadAllAsync(
		this IEnumerable<HpVersion> versions,
		CancellationToken token = default,
		OperationPauseController? pause = null,
		Action<int, long>? onVersionCompleted = null,
		Action<int, int>? onProgress = null,
		Action<long>? onBytesDownloaded = null,
		Action<StatusMessage, string>? log = null )
	{
		HpVersion[] versionList = versions as HpVersion[] ?? [ .. versions ];
		if( versionList.Length == 0 )
			return Task.FromResult<List<HpVersion>>( [] );

		return Task.Run( async () =>
		{
			HpVersion?[] failedSlots = new HpVersion?[ versionList.Length ];
			(HpVersion Version, string LocalPath, string LocalChecksum)?[] conflictSlots = new (HpVersion, string, string)?[ versionList.Length ];
			HpVersion?[] readySlots = new HpVersion?[ versionList.Length ];

			int diskParallelism = Math.Clamp( Environment.ProcessorCount, 2, 8 );
			Parallel.For(
				0,
				versionList.Length,
				new ParallelOptions { MaxDegreeOfParallelism = diskParallelism, CancellationToken = token },
				i =>
				{
					HpVersion version = versionList[ i ];
					string? localDir = version.LocalDirectory();
					string? localPath = localDir is not null && LocalFileWriter.IsSingleSafeFileName( version.name )
						? PwaPaths.ResolveInsideRoot( localDir, version.name, allowRoot: false )
						: null;
					if( localPath is null )
					{
						failedSlots[ i ] = version;
						onProgress?.Invoke( 1, 0 );
						return;
					}

					if( File.Exists( localPath ) )
					{
						string? expectedChecksum = DownloadOperations.ExpectedChecksum( version );
						string? localChecksum = Checksums.OfFile( localPath );
						if( expectedChecksum is { Length: > 0 } && string.Equals( localChecksum, expectedChecksum, StringComparison.OrdinalIgnoreCase ) )
						{
							if( version.id is int id and > 0 )
								onVersionCompleted?.Invoke( id, 0 );
							onProgress?.Invoke( 0, 1 );
							return;
						}
						if( localChecksum is null )
						{
							failedSlots[ i ] = version;
							onProgress?.Invoke( 1, 0 );
							return;
						}
						conflictSlots[ i ] = ( version, localPath, localChecksum );
					}
					else
					{
						readySlots[ i ] = version;
					}
				} );

			List<HpVersion> failed = [];
			for( int i = 0; i < failedSlots.Length; i++ )
			{
				if( failedSlots[ i ] is { } f )
					failed.Add( f );
			}

			List<HpVersion> ready = [];
			for( int i = 0; i < readySlots.Length; i++ )
			{
				if( readySlots[ i ] is { } r )
					ready.Add( r );
			}

			List<(HpVersion Version, string LocalPath, string LocalChecksum)> conflictList = [];
			for( int i = 0; i < conflictSlots.Length; i++ )
			{
				if( conflictSlots[ i ] is { } c )
					conflictList.Add( c );
			}

			if( conflictList.Count > 0 )
			{
				await OperationPauseController.WaitIfPausedAsync( pause, token ).ConfigureAwait( false );
				HashSet<string> known;
				try
				{
					using OperationPauseController.WorkScope _ = OperationPauseController.EnterScope( pause );
					known = await DownloadOperations.FetchVaultChecksumsForPathsAsync(
						conflictList.Select( static c => ( c.Version, c.LocalChecksum, c.Version.windows_complete_name ?? PwaPaths.ToServerName( c.LocalPath ) ) ).ToList(),
						token,
						log ).ConfigureAwait( false );
				}
				catch( Exception ex ) when( ex is not OperationCanceledException )
				{
					HackLogger.Warn( nameof( VersionFileService ), $"Could not verify local file modifications before version download: {ex.Message}", ex );
					foreach( var c in conflictList )
					{
						failed.Add( c.Version );
						onProgress?.Invoke( 1, 0 );
					}
					known = [];
					conflictList.Clear();
				}

				foreach( var (version, localPath, localChecksum) in conflictList )
				{
					string? serverPath = version.windows_complete_name ?? PwaPaths.ToServerName( localPath );
					string key = $"{serverPath}\0{localChecksum}";
					if( serverPath is null || !known.Contains( key ) )
					{
						HackLogger.Warn( nameof( VersionFileService ), $"Kept local changes to '{localPath}' instead of overwriting with historical version {version.id}." );
						log?.Invoke( StatusMessage.WARNING, $"Kept local changes to {localPath} instead of overwriting with version {version.id}." );
						failed.Add( version );
						onProgress?.Invoke( 0, 1 );
						continue;
					}
					ready.Add( version );
				}
			}

			if( ready.Count > 0 )
			{
				List<HpVersion> remoteReady = [];
				List<HpVersion> inlineReady = [];
				foreach( HpVersion version in ready )
				{
					if( version.file_contents is null && version.id is > 0 )
						remoteReady.Add( version );
					else
						inlineReady.Add( version );
				}

				int concurrency = Math.Clamp( OdooDefaults.Instance?.ConcurrencySize ?? OdooLookupCache.DefaultConcurrency, 1, 4 );
				if( remoteReady.Count > 0 )
				{
					DownloadOperations.DownloadSummary summary = new();
					await DownloadOperations.DownloadAdaptiveAsync(
						remoteReady,
						token,
						summary,
						maxBatchCount: Math.Clamp( OdooDefaults.Instance?.DownloadBatchSize ?? OdooLookupCache.DefaultBatchSize, 1, AdaptiveTransferController.MaxAdaptiveBatchCount ),
						maxConcurrency: concurrency,
						log: log,
						onProgress: onProgress,
						onBytesDownloaded: onBytesDownloaded,
						pause: pause,
						onVersionCompleted: onVersionCompleted ).ConfigureAwait( false );
					if( !summary.FailedIds.IsEmpty )
					{
						HashSet<int> failedIdSet = [ .. summary.FailedIds ];
						for( int i = 0; i < remoteReady.Count; i++ )
						{
							if( remoteReady[ i ].id is int id && failedIdSet.Contains( id ) )
								failed.Add( remoteReady[ i ] );
						}
					}
				}

				if( inlineReady.Count > 0 )
				{
					bool[] inlineFailed = new bool[ inlineReady.Count ];
					await Parallel.ForEachAsync(
						Enumerable.Range( 0, inlineReady.Count ),
						new ParallelOptions { MaxDegreeOfParallelism = concurrency, CancellationToken = token },
						async ( idx, ct ) =>
						{
							HpVersion version = inlineReady[ idx ];
							await OperationPauseController.WaitIfPausedAsync( pause, ct ).ConfigureAwait( false );
							bool ok;
							using( OperationPauseController.EnterScope( pause ) )
								ok = await version.DownloadFileAsync( ct ).ConfigureAwait( false );
							if( !ok )
								inlineFailed[ idx ] = true;
							else if( version.id is int id and > 0 )
								onVersionCompleted?.Invoke( id, version.file_size ?? 0 );
							onProgress?.Invoke( 1, 0 );
						} ).ConfigureAwait( false );
					for( int i = 0; i < inlineFailed.Length; i++ )
					{
						if( inlineFailed[ i ] )
							failed.Add( inlineReady[ i ] );
					}
				}
			}

			return failed;
		}, token );
	}

	public static HackFile ToHackFile( this HpVersion version, bool contentsInFile = false )
	{
		HackFile hack = new( version.name!, null )
		{
			Owner = version.IsEntryCheckedOutToCurrentUser ?? ( version.checkout_user?.id is not null ? OdooDefaults.Instance?.OdooId == version.checkout_user.id : null ),
		};
		if( version.file_contents is not { Length: > 0 } && !contentsInFile && ( version.file_size ?? 0 ) > 0 )
			return hack;
		hack.FileContents = version.file_contents ?? ( contentsInFile ? null : [] );
		hack.DirectoryName = version.WinPathway;
		hack.SetModifiedDate( version.file_modify_stamp ?? default );
		hack.FileSize = version.file_size;
		return hack;
	}
}
