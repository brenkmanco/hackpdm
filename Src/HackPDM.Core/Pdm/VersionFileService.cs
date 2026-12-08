using System.Diagnostics;
using System.Text.Json;

using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Odoo.Models;
using HackPDM.Core.Services;

namespace HackPDM.Core.Pdm;

internal sealed class DeltaProgressCoalescer( Action<int, int>? target, int itemThreshold = 16, long intervalMs = 80 )
{
	private readonly Lock _gate = new();
	private int _processed;
	private int _skipped;
	private long _lastFlushTick = Environment.TickCount64;

	public void Report( int processed, int skipped = 0 )
	{
		if( target is null || ( processed == 0 && skipped == 0 ) )
			return;
		int flushProcessed = 0;
		int flushSkipped = 0;
		lock( _gate )
		{
			_processed += processed;
			_skipped += skipped;
			if( _processed + _skipped >= itemThreshold || Environment.TickCount64 - _lastFlushTick >= intervalMs )
				DrainLocked( out flushProcessed, out flushSkipped );
		}
		EmitIfNonZero( flushProcessed, flushSkipped );
	}

	public void Flush()
	{
		if( target is null )
			return;
		int flushProcessed;
		int flushSkipped;
		lock( _gate )
			DrainLocked( out flushProcessed, out flushSkipped );
		EmitIfNonZero( flushProcessed, flushSkipped );
	}

	private void DrainLocked( out int processed, out int skipped )
	{
		processed = _processed;
		skipped = _skipped;
		_processed = 0;
		_skipped = 0;
		_lastFlushTick = Environment.TickCount64;
	}

	private void EmitIfNonZero( int processed, int skipped )
	{
		if( processed != 0 || skipped != 0 )
			target!( processed, skipped );
	}
}

/// <summary>Single-version downloads, previews, local lookup, and shared transfer/checkout primitives.</summary>
public static class VersionFileService
{
	private const string FileContents = nameof( HpVersion.file_contents );
	private const int VaultChecksumLookupChunkSize = 500;
	private const int VaultChecksumLookupTimeoutMs = 60_000;
	private const int UnCheckoutBatchSize = 500;
	private static readonly string[] ContentFields =
	[
		nameof( HpVersion.file_contents ),
		nameof( HpVersion.dir_id ),
		nameof( HpVersion.name ),
		nameof( HpVersion.checksum ),
		nameof( HpVersion.file_modify_stamp ),
		nameof( HpVersion.file_size ),
		nameof( HpVersion.checkout_user ),
		nameof( HpVersion.windows_complete_name ),
	];
	private static readonly string[] LargeFileFields = [ .. ContentFields.Where( f => f != nameof( HpVersion.file_contents ) ) ];
	private static readonly string[] VersionChecksumFields =
	[
		nameof( HpVersion.id ),
		nameof( HpVersion.name ),
		nameof( HpVersion.checksum ),
		nameof( HpVersion.file_size ),
		nameof( HpVersion.windows_complete_name ),
		nameof( HpVersion.file_modify_stamp ),
		nameof( HpVersion.checkout_user ),
	];
	private static readonly Dictionary<string, object?> ClearCheckoutValues = new()
	{
		[ nameof( HpEntry.checkout_user ) ] = null,
		[ nameof( HpEntry.checkout_date ) ] = null,
		[ nameof( HpEntry.checkout_node ) ] = null,
		[ nameof( HpEntry.is_checked_out ) ] = false,
	};

	internal static bool IsEmptyInlineVersion( HpVersion version )
		=> version.file_size == 0 && ( string.IsNullOrEmpty( version.checksum ) || version.checksum == "False" );

	internal static string? ExpectedChecksum( HpVersion version )
		=> IsEmptyInlineVersion( version )
			? Checksums.EmptySha1
			: ( !string.IsNullOrEmpty( version.checksum ) && version.checksum != "False" ? version.checksum : null );

	internal static string DisplayPath( HpVersion version )
		=> Path.Combine( version.WinPathway ?? "", version.name ?? $"version {version.id}" );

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
		if( ExpectedChecksum( version ) is { } expected )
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
		=> version.windows_complete_name is { Length: > 0 } full
			? ( PwaPaths.ToAbsolute( full ) is { } abs && Path.GetDirectoryName( abs ) is { Length: > 0 } dir ? dir : null )
			: PwaPaths.ResolveVaultSubpath( version.WinPathway ?? "", fileName: null, allowRoot: true );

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
				AtomicFileStore.TryDelete( temp.Value );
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
						string? expectedChecksum = ExpectedChecksum( version );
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
			List<HpVersion> ready = [];
			List<(HpVersion Version, string LocalPath, string LocalChecksum)> conflictList = [];
			for( int i = 0; i < versionList.Length; i++ )
			{
				if( failedSlots[ i ] is { } f )
					failed.Add( f );
				else if( readySlots[ i ] is { } r )
					ready.Add( r );
				else if( conflictSlots[ i ] is { } c )
					conflictList.Add( c );
			}

			if( conflictList.Count > 0 )
			{
				await OperationPauseController.WaitIfPausedAsync( pause, token ).ConfigureAwait( false );
				HashSet<string> known;
				try
				{
					using OperationPauseController.WorkScope _ = OperationPauseController.EnterScope( pause );
					known = await FetchVaultChecksumsForPathsAsync(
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
					HashSet<int> failedIdSet = [];
					Lock failedGate = new();
					await DownloadAdaptiveCoreAsync(
						remoteReady,
						token,
						onSucceeded: ( ver, bytes ) =>
						{
							if( ver.id is int id and > 0 )
								onVersionCompleted?.Invoke( id, bytes );
						},
						onFailed: ( ver, _ ) =>
						{
							if( ver.id is int id and > 0 )
							{
								lock( failedGate )
									failedIdSet.Add( id );
							}
						},
						maxBatchCount: Math.Clamp( OdooDefaults.Instance?.DownloadBatchSize ?? OdooLookupCache.DefaultBatchSize, 1, TransferThrottle.MaxAdaptiveBatchCount ),
						maxConcurrency: concurrency,
						maxAttempts: ContentTransfer.MaxAttempts,
						log: log,
						onProgress: onProgress,
						onBytesDownloaded: onBytesDownloaded,
						pause: pause ).ConfigureAwait( false );
					if( failedIdSet.Count > 0 )
					{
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

	internal static async Task<HashSet<string>> FetchVaultChecksumsForPathsAsync(
		List<(HpVersion Version, string LocalChecksum, string? ServerPath)> candidates,
		CancellationToken cToken,
		Action<StatusMessage, string>? log )
	{
		HashSet<string> known = new( StringComparer.OrdinalIgnoreCase );
		string[] paths = [ .. candidates.Select( c => c.ServerPath ).OfType<string>().Distinct( StringComparer.OrdinalIgnoreCase ) ];
		if( paths.Length == 0 )
			return known;

		HpVersion[][] pages = await OdooRpc.FetchChunksAsync(
			paths,
			VaultChecksumLookupChunkSize,
			pause: null,
			async ( chunk, ct ) =>
			{
				Result<HpVersion[]> versions = await Repository<HpVersion>.SearchReadAsync(
					OdooDomain.Where( $"{nameof( HpVersion.entry_id )}.{nameof( HpEntry.windows_complete_name )}", Operators.In, chunk ),
					FieldSelection.Only( nameof( HpVersion.checksum ), nameof( HpVersion.windows_complete_name ), nameof( HpVersion.file_size ) ),
					timeoutMs: VaultChecksumLookupTimeoutMs,
					token: ct ).ConfigureAwait( false );
				if( !versions.Ok || versions.Value is null )
				{
					string reason = versions.Error ?? "no data returned";
					log?.Invoke( StatusMessage.ERROR, $"Could not verify vault version history for {chunk.Count} local file(s): {reason}" );
					throw new OdooException( $"Could not verify vault version history: {reason}" );
				}
				return versions.Value;
			},
			cToken ).ConfigureAwait( false );

		for( int p = 0; p < pages.Length; p++ )
		{
			foreach( HpVersion v in pages[ p ] )
			{
				if( v.windows_complete_name is not { Length: > 0 } path )
					continue;
				if( v.checksum is { Length: > 0 } checksum )
					known.Add( $"{path}\0{checksum}" );
				else if( v.file_size == 0 )
					known.Add( $"{path}\0{Checksums.EmptySha1}" );
			}
		}
		return known;
	}

	internal static async Task DownloadAdaptiveCoreAsync(
		IReadOnlyList<HpVersion> versions,
		CancellationToken cToken,
		Action<HpVersion, long>? onSucceeded = null,
		Action<HpVersion, string>? onFailed = null,
		int maxBatchCount = TransferThrottle.MaxAdaptiveBatchCount,
		int maxConcurrency = 2,
		int maxAttempts = 3,
		Action<StatusMessage, string>? log = null,
		Action<int, int>? onProgress = null,
		Action<long>? onBytesDownloaded = null,
		TransferThrottle? controller = null,
		OperationPauseController? pause = null )
	{
		if( versions.Count == 0 )
			return;

		controller ??= new TransferThrottle( maxBatchCount );
		InterleavedDownloadQueue queue = new( versions );
		DeltaProgressCoalescer progress = new( onProgress );

		int effectiveConcurrency = TransferThrottle.EffectiveConcurrency( maxConcurrency );
		if( effectiveConcurrency < Math.Max( 1, maxConcurrency ) )
			log?.Invoke( StatusMessage.INFO, $"Memory pressure detected; throttling concurrent downloads from {maxConcurrency} to {effectiveConcurrency}." );

		long lastLogTick = 0;
		using SemaphoreSlim highMemoryGate = new( 1, 1 );
		int workerCount = Math.Min( effectiveConcurrency, versions.Count );
		Task[] workers = new Task[ workerCount ];
		for( int i = 0; i < workerCount; i++ )
		{
			workers[ i ] = Task.Run( async () =>
			{
				while( true )
				{
					await OperationPauseController.WaitIfPausedAsync( pause, cToken ).ConfigureAwait( false );
					if( !queue.TryDequeue( controller, out List<HpVersion> batch, out _ ) )
						break;

					cToken.ThrowIfCancellationRequested();
					bool serialized = false;
					if( TransferThrottle.IsMemoryPressureHigh() )
					{
						await highMemoryGate.WaitAsync( cToken ).ConfigureAwait( false );
						serialized = true;
					}
					try
					{
						if( log is not null )
						{
							long now = Environment.TickCount64;
							if( versions.Count <= 20 || now - Volatile.Read( ref lastLogTick ) >= 100 )
							{
								Volatile.Write( ref lastLogTick, now );
								string msg = batch.Count == 1
									? $"Downloading {DisplayPath( batch[ 0 ] )}"
									: $"Downloading batch of {batch.Count} file(s)...";
								log( StatusMessage.PROCESSING, msg );
							}
						}
						await DownloadAndWriteBatchAsync( batch, cToken, maxAttempts, log, progress, onBytesDownloaded, controller, pause, onSucceeded, onFailed ).ConfigureAwait( false );
					}
					finally
					{
						if( serialized )
							highMemoryGate.Release();
					}
				}
			}, cToken );
		}

		try
		{
			await Task.WhenAll( workers ).ConfigureAwait( false );
		}
		finally
		{
			progress.Flush();
		}
	}

	private static async Task DownloadAndWriteBatchAsync(
		List<HpVersion> versions,
		CancellationToken cToken,
		int maxAttempts,
		Action<StatusMessage, string>? log,
		DeltaProgressCoalescer progress,
		Action<long>? onBytesDownloaded,
		TransferThrottle? controller,
		OperationPauseController? pause,
		Action<HpVersion, long>? onSucceeded,
		Action<HpVersion, string>? onFailed )
	{
		Dictionary<int, HpVersion> pending = new( versions.Count );
		for( int i = 0; i < versions.Count; i++ )
		{
			HpVersion v = versions[ i ];
			if( v.id is int id and > 0 )
				pending.TryAdd( id, v );
		}
		Dictionary<int, string> lastError = [];

		List<HpVersion>? largeVersions = null;
		foreach( HpVersion v in pending.Values )
		{
			if( ContentTransfer.IsLarge( v.file_size ) )
				( largeVersions ??= [] ).Add( v );
		}
		if( largeVersions is not null )
		{
			foreach( HpVersion large in largeVersions )
			{
				await OperationPauseController.WaitIfPausedAsync( pause, cToken ).ConfigureAwait( false );
				cToken.ThrowIfCancellationRequested();
				pending.Remove( large.id!.Value );
				if( await DownloadLargeAsync( large, cToken, onBytesDownloaded, controller, pause ).ConfigureAwait( false ) is { } error )
				{
					Fail( large, error );
				}
				else
				{
					onSucceeded?.Invoke( large, large.file_size ?? 0 );
					progress.Report( 1, 0 );
				}
			}
		}

		for( int attempt = 1; attempt <= maxAttempts && pending.Count > 0; attempt++ )
		{
			cToken.ThrowIfCancellationRequested();
			if( attempt > 1 )
				log?.Invoke( StatusMessage.INFO, $"Retrying {pending.Count} file(s) individually (attempt {attempt} of {maxAttempts})" );

			List<List<HpVersion>> groups = attempt == 1
				? [ [ .. pending.Values ] ]
				: [ .. pending.Values.Select( static v => new List<HpVersion> { v } ) ];

			foreach( List<HpVersion> group in groups )
			{
				await OperationPauseController.WaitIfPausedAsync( pause, cToken ).ConfigureAwait( false );
				cToken.ThrowIfCancellationRequested();

				using OperationPauseController.WorkScope _ = OperationPauseController.EnterScope( pause );
				long bytes = 0;
				for( int i = 0; i < group.Count; i++ )
					bytes += group[ i ].file_size ?? 0;
				int timeout = ContentTransfer.TimeoutMs( bytes, attempt );

				long rpcStart = Stopwatch.GetTimestamp();
				Result<HpVersion[]> read = await Repository<HpVersion>.ReadAsync(
					group.Ids(),
					FieldSelection.Only( ContentFields ),
					timeout,
					token: cToken ).ConfigureAwait( false );
				TimeSpan rpcElapsed = Stopwatch.GetElapsedTime( rpcStart );
				string rpcError = read.Error ?? "no data returned";
				HpVersion[] readRecords = read.ValueOr( [] );
				Dictionary<int, HpVersion> byId = new( readRecords.Length );
				long receivedBatchBytes = 0;
				int receivedBatchFiles = 0;
				for( int i = 0; i < readRecords.Length; i++ )
				{
					HpVersion rec = readRecords[ i ];
					if( rec?.id is int recId and > 0 )
					{
						byId[ recId ] = rec;
						receivedBatchFiles++;
						receivedBatchBytes += rec.file_contents?.Length ?? Math.Max( 0, rec.file_size ?? 0 );
					}
				}
				if( read.Ok && receivedBatchFiles > 0 )
					controller?.RecordRpcSample( receivedBatchBytes, receivedBatchFiles, rpcElapsed );

				foreach( HpVersion requested in group )
				{
					int id = requested.id!.Value;
					if( !byId.Remove( id, out HpVersion? got )
						|| ( got.file_contents is not { Length: > 0 } && ( got.file_size ?? requested.file_size ) is not 0 ) )
					{
						lastError[ id ] = !read.Ok
							? $"{rpcError} ({ByteSize.Format( bytes )} request, {timeout / 1000}s timeout)"
							: "contents missing from the server response";
						continue;
					}

					long downloadedSize = got.file_contents?.Length ?? ( got.file_size ?? 0 );
					if( downloadedSize > 0 )
						onBytesDownloaded?.Invoke( downloadedSize );

					string? expectedChecksum = ExpectedChecksum( got ) ?? ExpectedChecksum( requested );
					if( expectedChecksum is not null )
					{
						string actualChecksum = Checksums.OfBytes( got.file_contents ?? [] );
						if( !string.Equals( actualChecksum, expectedChecksum, StringComparison.OrdinalIgnoreCase ) )
						{
							got.file_contents = null;
							lastError[ id ] = "the downloaded file does not match the vault's checksum";
							continue;
						}
					}

					got.name ??= requested.name;
					got.WinPathway ??= requested.WinPathway;
					got.windows_complete_name ??= requested.windows_complete_name;
					got.IsEntryCheckedOutToCurrentUser ??= requested.IsEntryCheckedOutToCurrentUser;
					bool safePath = got.windows_complete_name is not { Length: > 0 } wcn || PwaPaths.ToAbsolute( wcn ) is not null;
					bool wroteOk = safePath && await LocalFileWriter.WriteAsync( got.ToHackFile() ).ConfigureAwait( false );
					got.file_contents = null;

					if( !wroteOk )
					{
						pending.Remove( id );
						Fail( requested, "could not write the file locally" );
						continue;
					}

					pending.Remove( id );
					onSucceeded?.Invoke( requested, downloadedSize );
					progress.Report( 1, 0 );
				}
			}
		}

		foreach( HpVersion version in pending.Values )
			Fail( version, lastError.GetValueOrDefault( version.id ?? 0, "unknown error" ) );

		void Fail( HpVersion version, string reason )
		{
			onFailed?.Invoke( version, reason );
			log?.Invoke( StatusMessage.ERROR, $"Failed to download {DisplayPath( version )} after {maxAttempts} attempt(s): {reason}" );
			progress.Report( 1, 0 );
		}
	}

	private static async Task<string?> DownloadLargeAsync(
		HpVersion requested,
		CancellationToken cToken,
		Action<long>? onBytesDownloaded,
		TransferThrottle? controller,
		OperationPauseController? pause )
	{
		Result<HpVersion[]> read;
		using( OperationPauseController.EnterScope( pause ) )
		{
			read = await Repository<HpVersion>.ReadAsync(
				[ requested.id!.Value ],
				FieldSelection.Only( LargeFileFields ),
				OdooRpc.LongTimeout,
				token: cToken ).ConfigureAwait( false );
		}
		if( read.Value is not [ { } version, .. ] )
			return read.Error ?? "the version could not be read";
		version.IsEntryCheckedOutToCurrentUser ??= requested.IsEntryCheckedOutToCurrentUser;
		if( version.windows_complete_name is { Length: > 0 } wcn && PwaPaths.ToAbsolute( wcn ) is null )
			return "the version path is invalid or points outside the vault";
		Result<string> temp = await ContentTransfer.DownloadToTempFileAsync( version, cToken, onBytesDownloaded, controller, pause ).ConfigureAwait( false );
		if( !temp.Ok )
			return temp.Error;
		using( OperationPauseController.EnterScope( pause ) )
		{
			if( await LocalFileWriter.WriteFromFileAsync( version.ToHackFile( contentsInFile: true ), temp.Value! ).ConfigureAwait( false ) )
				return null;
		}
		AtomicFileStore.TryDelete( temp.Value );
		return "could not write the file locally";
	}

	internal static async Task<(int ReleasedCount, int KeptModifiedCount)> ReleaseCheckoutsAsync(
		HpEntry[] entries,
		int currentUserId,
		Action<StatusMessage, string>? log = null,
		Action<int, int>? progress = null,
		bool verifyLocalChanges = true,
		bool revertLocalChanges = false,
		CancellationToken token = default )
	{
		List<HpEntry> eligible = [ .. entries.Where( entry => entry.CanUnCheckOut( currentUserId ) ) ];
		log?.Invoke( StatusMessage.INFO, $"{eligible.Count} uncheck outs" );
		if( eligible.Count == 0 )
			return ( 0, 0 );

		Dictionary<int, HpVersion> latestVersionsById = ( verifyLocalChanges || revertLocalChanges )
			? await FetchLatestVersionsForExistingLocalsAsync( eligible, token ).ConfigureAwait( false )
			: [];

		int releasedCount = 0;
		int keptModifiedCount = 0;
		int processed = 0;
		for( int offset = 0; offset < eligible.Count; offset += UnCheckoutBatchSize )
		{
			token.ThrowIfCancellationRequested();
			HpEntry[] chunk = OdooRpc.SliceChunk( eligible, offset, UnCheckoutBatchSize );
			List<HpEntry> valid = new( chunk.Length );
			List<int> ids = new( chunk.Length );
			for( int i = 0; i < chunk.Length; i++ )
			{
				HpEntry entry = chunk[ i ];
				if( entry.id is int id and not 0 )
				{
					valid.Add( entry );
					ids.Add( id );
				}
			}

			if( ids.Count > 0 )
			{
				log?.Invoke( StatusMessage.PROCESSING, $"Unchecking out {ids.Count} entry(ies)..." );
				Result<bool> written = await OdooRpc.WriteAsync( HpEntry.ModelName, ids, ClearCheckoutValues, OdooRpc.BulkTimeout, token ).ConfigureAwait( false );
				bool ok = written.ValueOr( false );
				foreach( HpEntry entry in valid )
				{
					entry.LastError = written.Error;
					if( ok )
					{
						releasedCount++;
						entry.checkout_user = null;
						entry.checkout_date = null;
						entry.checkout_node = null;
						entry.is_checked_out = false;

						if( await HandlePostUnCheckoutLocalFileAsync( entry, latestVersionsById, revertLocalChanges, log, token ).ConfigureAwait( false ) )
							keptModifiedCount++;
					}
					else
					{
						log?.Invoke( StatusMessage.ERROR, $"Could not undo the check out of {entry.name}: {written.Error ?? "refused by the server"}" );
					}
				}
			}

			processed += chunk.Length;
			progress?.Invoke( processed, eligible.Count );
		}

		return ( releasedCount, keptModifiedCount );
	}

	internal static async Task<Dictionary<int, HpVersion>> FetchLatestVersionsForExistingLocalsAsync( IReadOnlyList<HpEntry> entries, CancellationToken token )
	{
		Dictionary<int, HpVersion> map = [];
		List<int> versionIds = [];
		HashSet<int> seenIds = [];
		for( int i = 0; i < entries.Count; i++ )
		{
			HpEntry entry = entries[ i ];
			if( entry.latest_version_id?.id is not int vid || vid <= 0 || !seenIds.Add( vid ) )
				continue;
			string? localPath = string.IsNullOrEmpty( entry.windows_complete_name ) ? null : PwaPaths.ToAbsolute( entry.windows_complete_name );
			if( localPath is not null && File.Exists( localPath ) )
				versionIds.Add( vid );
		}
		if( versionIds.Count == 0 )
			return map;

		HpVersion[]?[] pages = await OdooRpc.FetchChunksAsync(
			versionIds,
			UnCheckoutBatchSize,
			pause: null,
			async ( chunk, ct ) => await HpVersion.GetRecordsByIdsAsync( chunk, includedFields: VersionChecksumFields, token: ct ).ConfigureAwait( false ),
			token ).ConfigureAwait( false );
		foreach( HpVersion v in OdooRpc.Flatten( pages ) )
		{
			if( v.id is int vid and > 0 )
				map[ vid ] = v;
		}
		return map;
	}

	private static async Task<bool> HandlePostUnCheckoutLocalFileAsync(
		HpEntry entry,
		Dictionary<int, HpVersion> latestVersionsById,
		bool revertLocalChanges,
		Action<StatusMessage, string>? log,
		CancellationToken token )
	{
		string? localPath = string.IsNullOrEmpty( entry.windows_complete_name ) ? null : PwaPaths.ToAbsolute( entry.windows_complete_name );
		if( localPath is null || !File.Exists( localPath ) )
			return false;

		if( entry.latest_version_id?.id is int vid
			&& latestVersionsById.TryGetValue( vid, out HpVersion? latestVer )
			&& ExpectedChecksum( latestVer ) is { } expectedChecksum )
		{
			string? localChecksum = Checksums.OfFile( localPath );
			if( localChecksum is not null && !string.Equals( localChecksum, expectedChecksum, StringComparison.OrdinalIgnoreCase ) )
			{
				if( revertLocalChanges )
				{
					latestVer.IsEntryCheckedOutToCurrentUser = false;
					if( await latestVer.DownloadFileAsync( token ).ConfigureAwait( false ) )
					{
						FileOps.SetReadOnly( localPath, true );
						return false;
					}
				}

				FileOps.SetReadOnly( localPath, false );
				log?.Invoke( StatusMessage.WARNING, revertLocalChanges
					? $"Kept uncommitted local changes to {entry.name} writable after failing to revert."
					: $"Kept uncommitted local changes to {entry.name} writable after releasing checkout." );
				return true;
			}
		}

		FileOps.SetReadOnly( localPath, true );
		return false;
	}
}
