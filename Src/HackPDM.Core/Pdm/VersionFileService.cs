using System.Diagnostics;
using System.Text.Json;

using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Odoo.Models;
using HackPDM.Core.Queries;
using HackPDM.Core.Services;

namespace HackPDM.Core.Pdm;

internal enum VersionSkipReason
{
	MissingChecksum,
	BadPath,
	UpToDate,
	UnreadableLocal,
	LocalModified,
	ConflictRpcFailed,
}

internal sealed class DeltaProgressCoalescer( Action<int, int>? target, int itemThreshold = 16, long intervalMs = 80 )
{
	private readonly Lock _gate = new();
	private int _processed;
	private int _skipped;
	private long _lastFlushTick = Environment.TickCount64;

	public void Report( int processed, int skipped = 0 ) => FlushCore( processed, skipped, force: false );
	public void Flush() => FlushCore( 0, 0, force: true );

	private void FlushCore( int addProcessed, int addSkipped, bool force )
	{
		if( target is null || ( !force && addProcessed == 0 && addSkipped == 0 ) )
			return;
		int flushProcessed;
		int flushSkipped;
		lock( _gate )
		{
			_processed += addProcessed;
			_skipped += addSkipped;
			if( !force && _processed + _skipped < itemThreshold && Environment.TickCount64 - _lastFlushTick < intervalMs )
				return;
			flushProcessed = _processed;
			flushSkipped = _skipped;
			_processed = 0;
			_skipped = 0;
			_lastFlushTick = Environment.TickCount64;
		}
		if( flushProcessed != 0 || flushSkipped != 0 )
			target( flushProcessed, flushSkipped );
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
		nameof( HpVersion.file_contents ), nameof( HpVersion.dir_id ), nameof( HpVersion.name ),
		nameof( HpVersion.checksum ), nameof( HpVersion.file_modify_stamp ), nameof( HpVersion.file_size ),
		nameof( HpVersion.checkout_user ), nameof( HpVersion.windows_complete_name ),
	];
	private static readonly string[] LargeFileFields = [ .. ContentFields.Where( f => f != FileContents ) ];
	private static readonly string[] FileContentsOnlyFields = [ FileContents ];
	private static readonly string[] VersionChecksumFields =
	[
		nameof( HpVersion.id ), nameof( HpVersion.name ), nameof( HpVersion.checksum ),
		nameof( HpVersion.file_size ), nameof( HpVersion.windows_complete_name ),
		nameof( HpVersion.file_modify_stamp ), nameof( HpVersion.checkout_user ),
	];
	private static readonly Dictionary<string, object?> ClearCheckoutValues = new()
	{
		[ nameof( HpEntry.checkout_user ) ] = null,
		[ nameof( HpEntry.checkout_date ) ] = null,
		[ nameof( HpEntry.checkout_node ) ] = null,
		[ nameof( HpEntry.is_checked_out ) ] = false,
	};

	private enum FilterSlotKind { Skipped, Ready, Conflict, Failed }
	private readonly record struct FilterSlot(
		FilterSlotKind Kind, string? Path = null, string? ServerPath = null, string? Checksum = null );

	private sealed record BatchTransferContext(
		CancellationToken Token, int MaxAttempts, Action<StatusMessage, string>? Log,
		DeltaProgressCoalescer Progress, Action<long>? OnBytesDownloaded, TransferThrottle Controller,
		OperationPauseController? Pause, Action<HpVersion, long>? OnSucceeded, Action<HpVersion, string>? OnFailed )
	{
		public void Succeed( HpVersion version, long bytes )
		{
			OnSucceeded?.Invoke( version, bytes );
			Progress.Report( 1, 0 );
		}

		public void Fail( HpVersion version, string reason )
		{
			OnFailed?.Invoke( version, reason );
			Log?.Invoke( StatusMessage.ERROR,
				$"Failed to download {DisplayPath( version )} after {MaxAttempts} attempt(s): {reason}" );
			Progress.Report( 1, 0 );
		}
	}

	internal static string? ExpectedChecksum( HpVersion version )
		=> !string.IsNullOrEmpty( version.checksum ) && version.checksum != "False"
			? version.checksum
			: version.file_size == 0 ? Checksums.EmptySha1 : null;

	internal static bool HasUnsafeServerPath( HpVersion version )
		=> version.windows_complete_name is { Length: > 0 } wcn && PwaPaths.ToAbsolute( wcn ) is null;

	internal static int ClampedBatchSize()
		=> Math.Clamp(
			OdooDefaults.Instance?.Lookups.DownloadBatchSize ?? OdooLookupCache.DefaultBatchSize,
			1, TransferThrottle.MaxAdaptiveBatchCount );

	internal static bool TryThrottleTick( ref long lastTick, long intervalMs )
	{
		long now = Environment.TickCount64;
		if( now - Volatile.Read( ref lastTick ) < intervalMs )
			return false;
		Volatile.Write( ref lastTick, now );
		return true;
	}

	internal static string DisplayPath( HpVersion version )
		=> Path.Combine( version.WinPathway ?? "", version.name ?? $"version {version.id}" );

	internal static bool? ResolveOwnerFlag( HpVersion version )
		=> version.IsEntryCheckedOutToCurrentUser
			?? ( version.checkout_user?.id is int holder ? OdooDefaults.Instance?.OdooId == holder : null );

	internal static string? ResolveEntryLocalPath( HpEntry entry )
		=> string.IsNullOrEmpty( entry.windows_complete_name ) ? null : PwaPaths.ToAbsolute( entry.windows_complete_name );

	internal static string? ResolveVersionLocalPath( HpVersion version )
		=> version.windows_complete_name is { Length: > 0 } complete
			? PwaPaths.ToAbsolute( complete )
			: PwaPaths.ResolveVaultSubpath( version.WinPathway, version.name, allowRoot: false );

	public static string? LocalDirectory( this HpVersion version )
		=> version.windows_complete_name is { Length: > 0 } full
			? ( PwaPaths.ToAbsolute( full ) is { } abs && Path.GetDirectoryName( abs ) is { Length: > 0 } dir ? dir : null )
			: PwaPaths.ResolveVaultSubpath( version.WinPathway ?? "", fileName: null, allowRoot: true );

	public static async Task<byte[]?> DownloadContentsAsync( this HpVersion version, CancellationToken token = default )
	{
		if( version.id is not int id || id == 0 )
			return null;
		if( version.file_size == 0 )
			return [];
		if( ContentTransfer.IsLarge( version.file_size ) )
			return ( await ContentTransfer.DownloadBytesAsync( version, token ).ConfigureAwait( false ) ).Value;

		Result<(byte[]?, string?)> raw = await OdooRpc.ExecuteAndParseAsync(
			HpVersion.ModelName, "read", [ new[] { id }, FileContentsOnlyFields ],
			static json =>
			{
				if( json.ValueKind != JsonValueKind.Array || json.GetArrayLength() == 0
					|| json[ 0 ].ValueKind != JsonValueKind.Object
					|| !OdooTransport.TryKind( json[ 0 ], FileContents, JsonValueKind.String, out JsonElement data ) )
					return Result<(byte[]?, string?)>.Success( ( null, null ) );
				return ContentTransfer.TryDecodeBase64Bytes( data, out byte[]? bytes, out string? err )
					? Result<(byte[]?, string?)>.Success( ( bytes, null ) )
					: Result<(byte[]?, string?)>.Success( ( null, err ) );
			},
			OdooRpc.BulkTimeout, token ).ConfigureAwait( false );
		if( !raw.Ok )
			return null;
		(byte[]? decoded, string? error) = raw.Value;
		if( error is not null )
		{
			HackLogger.Warn( nameof( VersionFileService ), $"Invalid base64 payload for version {id}: {error}" );
			return null;
		}
		if( decoded is null || ( decoded.Length == 0 && ( version.file_size ?? 0 ) != 0 ) )
			return null;

		if( ExpectedChecksum( version ) is { } expected )
		{
			string actual = Checksums.OfBytes( decoded );
			if( !string.Equals( actual, expected, StringComparison.OrdinalIgnoreCase ) )
			{
				HackLogger.Warn( nameof( VersionFileService ),
					$"Inline download checksum mismatch for version {id} (expected {expected}, got {actual})." );
				return null;
			}
		}
		return decoded;
	}

	public static async Task<bool> DownloadFileAsync( this HpVersion version, CancellationToken token = default )
		=> version.LocalDirectory() is { } localDir
			&& await version.DownloadFileAsync( localDir, token ).ConfigureAwait( false );

	public static async Task<bool> DownloadFileAsync( this HpVersion version, string? toPath, CancellationToken token = default )
	{
		if( !LocalFileWriter.IsSingleSafeFileName( version.name ) || string.IsNullOrWhiteSpace( toPath )
			|| HasUnsafeServerPath( version )
			|| ResolveAllowedDownloadRoot( toPath ) is not { } allowedRoot )
			return false;

		token.ThrowIfCancellationRequested();
		if( version.file_contents is null && ContentTransfer.IsLarge( version.file_size ) )
			return await PlaceLargeToDiskAsync( version, toPath, allowedRoot, token, null, null, null )
				.ConfigureAwait( false ) is null;

		byte[]? contents = version.file_contents
			?? ( version.file_size == 0 ? [] : await version.DownloadContentsAsync( token ).ConfigureAwait( false ) );
		if( contents is null )
			return false;
		HackFile hack = new( version.name, null )
		{
			FileContents = contents, DirectoryName = toPath, Owner = ResolveOwnerFlag( version ),
		};
		hack.SetModifiedDate( version.file_modify_stamp ?? default );
		bool wrote = await LocalFileWriter.WriteInRootAsync( hack, allowedRoot, token ).ConfigureAwait( false ) is not null;
		version.file_contents = null;
		return wrote;
	}

	public static Task<List<HpVersion>> DownloadAllAsync(
		this IEnumerable<HpVersion> versions, CancellationToken token = default, OperationPauseController? pause = null,
		Action<int, long>? onVersionCompleted = null, Action<int, int>? onProgress = null,
		Action<long>? onBytesDownloaded = null, Action<StatusMessage, string>? log = null )
	{
		HpVersion[] versionList = versions as HpVersion[] ?? [ .. versions ];
		if( versionList.Length == 0 )
			return Task.FromResult<List<HpVersion>>( [] );

		return Task.Run( async () =>
		{
			var (ready, failed) = await FilterVersionsForDownloadAsync(
				versionList, strictLatest: false,
				onSkip: ( reason, v, localPath ) =>
				{
					switch( reason )
					{
						case VersionSkipReason.UpToDate:
							if( v.id is int id and > 0 )
								onVersionCompleted?.Invoke( id, 0 );
							onProgress?.Invoke( 0, 1 );
							break;
						case VersionSkipReason.LocalModified:
							HackLogger.Warn( nameof( VersionFileService ),
								$"Kept local changes to '{localPath}' instead of overwriting with historical version {v.id}." );
							log?.Invoke( StatusMessage.WARNING,
								$"Kept local changes to {localPath} instead of overwriting with version {v.id}." );
							onProgress?.Invoke( 0, 1 );
							break;
						default:
							onProgress?.Invoke( 1, 0 );
							break;
					}
				}, token, pause, log ).ConfigureAwait( false );

			if( ready.Count > 0 )
			{
				Lock failedGate = new();
				int maxBatch = ClampedBatchSize();
				int maxConcurrency = Math.Clamp(
					OdooDefaults.Instance?.Lookups.ConcurrencySize ?? OdooLookupCache.DefaultConcurrency, 1, 4 );
				await DownloadAdaptiveCoreAsync(
					ready, token,
					onSucceeded: ( ver, bytes ) =>
					{
						if( ver.id is int id and > 0 )
							onVersionCompleted?.Invoke( id, bytes );
					},
					onFailed: ( ver, _ ) =>
					{
						lock( failedGate )
							failed.Add( ver );
					},
					maxBatch, maxConcurrency, ContentTransfer.MaxAttempts,
					log, onProgress, onBytesDownloaded, controller: null, pause ).ConfigureAwait( false );
			}
			return failed;
		}, token );
	}

	public static HackFile ToHackFile( this HpVersion version, bool contentsInFile = false )
	{
		HackFile hack = new( version.name!, null ) { Owner = ResolveOwnerFlag( version ) };
		if( version.file_contents is not { Length: > 0 } && !contentsInFile && ( version.file_size ?? 0 ) > 0 )
			return hack;
		hack.FileContents = version.file_contents ?? ( contentsInFile ? null : [] );
		hack.DirectoryName = version.WinPathway;
		hack.SetModifiedDate( version.file_modify_stamp ?? default );
		hack.FileSize = version.file_size;
		return hack;
	}

	internal static async Task<(List<HpVersion> Ready, List<HpVersion> Failed)> FilterVersionsForDownloadAsync(
		IReadOnlyList<HpVersion> versions, bool strictLatest, Action<VersionSkipReason, HpVersion, string?> onSkip,
		CancellationToken token, OperationPauseController? pause = null, Action<StatusMessage, string>? log = null )
	{
		FilterSlot[] slots = new FilterSlot[ versions.Count ];
		Parallel.For( 0, versions.Count, AsyncHelper.ParallelOptions( FileOps.DiskParallelism, token ),
			i => slots[ i ] = ClassifyLocalSlot( versions[ i ], strictLatest, onSkip ) );

		List<HpVersion> ready = new( versions.Count );
		List<(HpVersion Version, string LocalPath, string? ServerPath, string LocalChecksum)> conflicts = [];
		List<HpVersion> failed = [];
		for( int i = 0; i < versions.Count; i++ )
		{
			FilterSlot slot = slots[ i ];
			if( slot.Kind == FilterSlotKind.Ready )
				ready.Add( versions[ i ] );
			else if( slot.Kind == FilterSlotKind.Conflict )
				conflicts.Add( ( versions[ i ], slot.Path!, slot.ServerPath, slot.Checksum! ) );
			else if( slot.Kind == FilterSlotKind.Failed )
				failed.Add( versions[ i ] );
		}

		if( conflicts.Count > 0 )
		{
			HashSet<string>? known = null;
			try
			{
				known = await OperationPauseController.RunScopedAsync( pause,
					() => FetchVaultChecksumsForPathsAsync( conflicts.Select( static c => c.ServerPath ), token, log ),
					token ).ConfigureAwait( false );
			}
			catch( Exception ex ) when( !strictLatest && ex is not OperationCanceledException )
			{
				HackLogger.Warn( nameof( VersionFileService ),
					$"Could not verify local file modifications before version download: {ex.Message}", ex );
				foreach( var c in conflicts )
				{
					failed.Add( c.Version );
					onSkip( VersionSkipReason.ConflictRpcFailed, c.Version, c.LocalPath );
				}
			}

			if( known is not null )
			{
				foreach( var (version, localPath, serverPath, localChecksum) in conflicts )
				{
					token.ThrowIfCancellationRequested();
					if( serverPath is null || !known.Contains( $"{serverPath}\0{localChecksum}" ) )
					{
						onSkip( VersionSkipReason.LocalModified, version, localPath );
						failed.Add( version );
						continue;
					}
					ready.Add( version );
				}
			}
		}
		return ( ready, failed );
	}

	private static FilterSlot ClassifyLocalSlot(
		HpVersion version, bool strictLatest, Action<VersionSkipReason, HpVersion, string?> onSkip )
	{
		string? expectedChecksum = ExpectedChecksum( version );
		if( strictLatest && expectedChecksum is null ) {
			onSkip( VersionSkipReason.MissingChecksum, version, null );
			return new( FilterSlotKind.Failed );
		}
		string? localPath = strictLatest
			? ResolveVersionLocalPath( version )
			: version.LocalDirectory() is { } dir && LocalFileWriter.IsSingleSafeFileName( version.name )
				? PwaPaths.ResolveInsideRoot( dir, version.name, allowRoot: false ) : null;
		if( localPath is null ) {
			onSkip( VersionSkipReason.BadPath, version, null );
			return new( FilterSlotKind.Failed );
		}
		if( !File.Exists( localPath ) )
			return new( FilterSlotKind.Ready );

		string? localChecksum = Checksums.OfFile( localPath );
		if( expectedChecksum is { Length: > 0 } && localChecksum is { Length: > 0 }
			&& string.Equals( localChecksum, expectedChecksum, StringComparison.OrdinalIgnoreCase ) ) {
			onSkip( VersionSkipReason.UpToDate, version, localPath );
			return default;
		}
		if( localChecksum is not null ) {
			string? serverPath = version.windows_complete_name
				?? ( strictLatest ? null : PwaPaths.ToServerName( localPath ) );
			return new( FilterSlotKind.Conflict, localPath, serverPath, localChecksum );
		}
		onSkip( VersionSkipReason.UnreadableLocal, version, localPath );
		return new( FilterSlotKind.Failed );
	}

	internal static async Task<HashSet<string>> FetchVaultChecksumsForPathsAsync(
		IEnumerable<string?> serverPaths, CancellationToken cToken, Action<StatusMessage, string>? log )
	{
		HashSet<string> known = new( StringComparer.OrdinalIgnoreCase );
		string[] paths = [ .. serverPaths.OfType<string>().Distinct( StringComparer.OrdinalIgnoreCase ) ];
		if( paths.Length == 0 )
			return known;

		HpVersion[] versions = await Repository<HpVersion>.SearchReadChunksOrThrowAsync(
			paths, VaultChecksumLookupChunkSize,
			static chunk => OdooDomain.Where(
				$"{nameof( HpVersion.entry_id )}.{nameof( HpEntry.windows_complete_name )}", Operators.In, chunk ),
			FieldSelection.Only(
				nameof( HpVersion.checksum ), nameof( HpVersion.windows_complete_name ), nameof( HpVersion.file_size ) ),
			"Could not verify vault version history", VaultChecksumLookupTimeoutMs,
			onChunkError: ( count, reason ) => log?.Invoke( StatusMessage.ERROR,
				$"Could not verify vault version history for {count} local file(s): {reason}" ),
			token: cToken ).ConfigureAwait( false );

		foreach( HpVersion v in versions )
		{
			if( v.windows_complete_name is { Length: > 0 } path && ExpectedChecksum( v ) is { } checksum )
				known.Add( $"{path}\0{checksum}" );
		}
		return known;
	}

	internal static async Task DownloadAdaptiveCoreAsync(
		IReadOnlyList<HpVersion> versions, CancellationToken cToken,
		Action<HpVersion, long>? onSucceeded = null, Action<HpVersion, string>? onFailed = null,
		int maxBatchCount = TransferThrottle.MaxAdaptiveBatchCount, int maxConcurrency = 2, int maxAttempts = 3,
		Action<StatusMessage, string>? log = null, Action<int, int>? onProgress = null,
		Action<long>? onBytesDownloaded = null, TransferThrottle? controller = null, OperationPauseController? pause = null )
	{
		if( versions.Count == 0 )
			return;

		controller ??= new TransferThrottle( maxBatchCount );
		DeltaProgressCoalescer progress = new( onProgress );
		BatchTransferContext ctx = new(
			cToken, maxAttempts, log, progress, onBytesDownloaded, controller, pause, onSucceeded, onFailed );

		List<HpVersion> remoteVersions = new( versions.Count );
		List<HpVersion>? preloadedInline = null;
		foreach( HpVersion v in versions )
		{
			if( v.file_contents is null && v.id is > 0 )
				remoteVersions.Add( v );
			else
				( preloadedInline ??= [] ).Add( v );
		}

		try
		{
			if( remoteVersions.Count > 0 )
				await RunRemoteDownloadWorkersAsync( remoteVersions, maxConcurrency, ctx ).ConfigureAwait( false );

			if( preloadedInline is { Count: > 0 } )
			{
				ParallelOptions opts = AsyncHelper.ParallelOptions( Math.Max( 1, maxConcurrency ), cToken );
				await Parallel.ForEachAsync( preloadedInline, opts, async ( version, ct ) =>
				{
					bool ok = await OperationPauseController
						.RunScopedAsync( pause, () => version.DownloadFileAsync( ct ), ct ).ConfigureAwait( false );
					if( ok )
						ctx.Succeed( version, version.file_size ?? 0 );
					else
						ctx.Fail( version, "could not write the file locally" );
				} ).ConfigureAwait( false );
			}
		}
		finally
		{
			progress.Flush();
		}
	}

	internal static async Task<(int ReleasedCount, int KeptModifiedCount)> ReleaseCheckoutsAsync(
		HpEntry[] entries, int currentUserId, Action<StatusMessage, string>? log = null,
		Action<int, int>? progress = null, bool verifyLocalChanges = true, bool revertLocalChanges = false,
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
			HpEntry[] valid = [ .. chunk.Where( static e => e.id is not ( null or 0 ) ) ];
			int[] ids = valid.Ids();

			if( ids.Length > 0 )
			{
				log?.Invoke( StatusMessage.PROCESSING, $"Unchecking out {ids.Length} entry(ies)..." );
				Result<bool> written = await OdooRpc.WriteAsync(
					HpEntry.ModelName, ids, ClearCheckoutValues, OdooRpc.BulkTimeout, token ).ConfigureAwait( false );
				bool ok = written.ValueOr( false );
				OperationCanceledException? pendingCancel = null;
				foreach( HpEntry entry in valid )
				{
					entry.LastError = written.Error;
					if( !ok )
					{
						log?.Invoke( StatusMessage.ERROR,
							$"Could not undo the check out of {entry.name}: {written.Error ?? "refused by the server"}" );
						continue;
					}
					releasedCount++;
					entry.checkout_user = null;
					entry.checkout_date = null;
					entry.checkout_node = null;
					entry.is_checked_out = false;
					(bool keptModified, OperationCanceledException? cancelError) = await HandlePostUnCheckoutLocalFileAsync(
						entry, latestVersionsById, verifyLocalChanges || revertLocalChanges,
						revertLocalChanges && pendingCancel is null, log,
						pendingCancel is null ? token : CancellationToken.None ).ConfigureAwait( false );
					if( keptModified )
						keptModifiedCount++;
					pendingCancel ??= cancelError;
				}
				if( pendingCancel is not null ) {
					processed += chunk.Length;
					progress?.Invoke( processed, eligible.Count );
					throw pendingCancel;
				}
			}

			processed += chunk.Length;
			progress?.Invoke( processed, eligible.Count );
		}
		return ( releasedCount, keptModifiedCount );
	}

	internal static Task<Dictionary<int, HpVersion>> FetchLatestVersionsForExistingLocalsAsync(
		IReadOnlyList<HpEntry> entries, CancellationToken token )
	{
		int[] versionIds = [ .. entries
			.Where( static e => e.latest_version_id?.id is > 0 && ResolveEntryLocalPath( e ) is { } p && File.Exists( p ) )
			.Select( static e => e.latest_version_id!.id!.Value )
			.Distinct() ];
		return QueryDependencies.FetchVersionsMapAsync(
			versionIds, VersionChecksumFields, UnCheckoutBatchSize, pause: null,
			maxParallelism: null, throwErrorPrefix: "Could not verify local file modifications", token );
	}

	internal static bool IsLocalFileModified(
		HpEntry entry, IReadOnlyDictionary<int, HpVersion> latestVersionsById,
		out string? localPath, out HpVersion? latestVersion )
	{
		localPath = ResolveEntryLocalPath( entry );
		latestVersion = null;
		if( localPath is null || new FileInfo( localPath ) is not { Exists: true } info )
			return false;
		if( entry.latest_version_id?.id is not int vid
			|| vid <= 0
			|| !latestVersionsById.TryGetValue( vid, out latestVersion ) )
			return true;
		if( ExpectedChecksum( latestVersion ) is not { } expected )
			return true;
		if( latestVersion.file_size is > 0 and long remoteSize && info.Length != remoteSize )
			return true;
		string? actual = info.Length == 0 ? Checksums.EmptySha1 : Checksums.OfFile( localPath );
		return actual is null || !string.Equals( actual, expected, StringComparison.OrdinalIgnoreCase );
	}

	private static string? ResolveAllowedDownloadRoot( string toPath )
	{
		if( !string.IsNullOrWhiteSpace( PwaPaths.Vault )
			&& PwaPaths.IsInsideDirectory( toPath, PwaPaths.Vault, allowRoot: true ) )
			return PwaPaths.Vault;
		return !string.IsNullOrWhiteSpace( PdmConstants.TemporaryPath )
			&& PwaPaths.IsInsideDirectory( toPath, PdmConstants.TemporaryPath, allowRoot: true )
			? PdmConstants.TemporaryPath : null;
	}

	private static async Task RunRemoteDownloadWorkersAsync(
		List<HpVersion> remoteVersions, int maxConcurrency, BatchTransferContext ctx )
	{
		InterleavedDownloadQueue queue = new( remoteVersions );
		int effectiveConcurrency = TransferThrottle.EffectiveConcurrency( maxConcurrency );
		if( effectiveConcurrency < Math.Max( 1, maxConcurrency ) )
			ctx.Log?.Invoke( StatusMessage.INFO,
				$"Memory pressure detected; throttling concurrent downloads from {maxConcurrency} to {effectiveConcurrency}." );

		long lastLogTick = 0;
		using SemaphoreSlim highMemoryGate = new( 1, 1 );
		int workerCount = Math.Min( effectiveConcurrency, remoteVersions.Count );
		Task[] workers = [ .. Enumerable.Range( 0, workerCount ).Select( _ => Task.Run( async () =>
		{
			while( true )
			{
				await OperationPauseController.WaitIfPausedAsync( ctx.Pause, ctx.Token ).ConfigureAwait( false );
				if( !queue.TryDequeue( ctx.Controller, out List<HpVersion> batch, out bool isLarge ) )
					break;
				ctx.Token.ThrowIfCancellationRequested();

				bool serialized = TransferThrottle.IsMemoryPressureHigh();
				if( serialized )
					await highMemoryGate.WaitAsync( ctx.Token ).ConfigureAwait( false );
				try
				{
					LogBatchIfDue( batch, remoteVersions.Count, ref lastLogTick, ctx.Log );
					if( isLarge )
						await DownloadLargeItemAsync( batch[ 0 ], ctx ).ConfigureAwait( false );
					else
						await DownloadInlineBatchAsync( batch, ctx ).ConfigureAwait( false );
				}
				finally
				{
					if( serialized )
						highMemoryGate.Release();
				}
			}
		}, ctx.Token ) ) ];

		await Task.WhenAll( workers ).ConfigureAwait( false );
	}

	private static void LogBatchIfDue(
		List<HpVersion> batch, int totalVersions, ref long lastLogTick, Action<StatusMessage, string>? log )
	{
		if( log is null || ( totalVersions > 20 && !TryThrottleTick( ref lastLogTick, 100 ) ) )
			return;
		log( StatusMessage.PROCESSING, batch.Count == 1
			? $"Downloading {DisplayPath( batch[ 0 ] )}"
			: $"Downloading batch of {batch.Count} file(s)..." );
	}

	private static bool HasDownloadMetadata( HpVersion version )
		=> version.name is { Length: > 0 }
			&& version.file_modify_stamp is not null
			&& ( version.windows_complete_name is { Length: > 0 } || version.WinPathway is { Length: > 0 } )
			&& !string.IsNullOrEmpty( version.checksum )
			&& version.checksum != "False"
			&& version.file_size is not null;

	private static async Task DownloadLargeItemAsync( HpVersion large, BatchTransferContext ctx )
	{
		if( large.id is not int id || id <= 0 )
			return;
		HpVersion version = large;
		if( !HasDownloadMetadata( large ) )
		{
			Result<HpVersion[]> read = await OperationPauseController.RunScopedAsync( ctx.Pause,
				() => Repository<HpVersion>.ReadAsync(
					[ id ], FieldSelection.Only( LargeFileFields ), OdooRpc.LongTimeout, token: ctx.Token ).AsTask(),
				ctx.Token ).ConfigureAwait( false );

			if( read.Value is not [ { } loaded, .. ] )
			{
				ctx.Fail( large, read.Error ?? "the version could not be read" );
				return;
			}
			loaded.IsEntryCheckedOutToCurrentUser ??= large.IsEntryCheckedOutToCurrentUser;
			version = loaded;
		}
		string? error = HasUnsafeServerPath( version )
			? "the version path is invalid or points outside the vault"
			: await PlaceLargeToDiskAsync(
				version, null, null, ctx.Token, ctx.OnBytesDownloaded, ctx.Controller, ctx.Pause )
				.ConfigureAwait( false );
		if( error is not null )
			ctx.Fail( large, error );
		else
			ctx.Succeed( large, version.file_size ?? large.file_size ?? 0 );
	}

	private static async Task DownloadInlineBatchAsync( List<HpVersion> versions, BatchTransferContext ctx )
	{
		Dictionary<int, HpVersion> pending = new( versions.Count );
		foreach( HpVersion v in versions )
		{
			if( v.id is int id and > 0 )
				pending.TryAdd( id, v );
		}

		Dictionary<int, string> lastError = [];
		for( int attempt = 1; attempt <= ctx.MaxAttempts && pending.Count > 0; attempt++ )
		{
			ctx.Token.ThrowIfCancellationRequested();
			if( attempt == 1 )
			{
				await DownloadInlineGroupAsync( [ .. pending.Values ], attempt, pending, lastError, ctx )
					.ConfigureAwait( false );
				continue;
			}
			ctx.Log?.Invoke( StatusMessage.INFO,
				$"Retrying {pending.Count} file(s) individually (attempt {attempt} of {ctx.MaxAttempts})" );
			foreach( HpVersion v in pending.Values.ToArray() )
				await DownloadInlineGroupAsync( [ v ], attempt, pending, lastError, ctx ).ConfigureAwait( false );
		}

		foreach( HpVersion version in pending.Values )
			ctx.Fail( version, lastError.GetValueOrDefault( version.id ?? 0, "unknown error" ) );
	}

	private static async Task DownloadInlineGroupAsync(
		List<HpVersion> group, int attempt, Dictionary<int, HpVersion> pending,
		Dictionary<int, string> lastError, BatchTransferContext ctx )
	{
		using OperationPauseController.WorkScope _ = await OperationPauseController
			.EnterScopeAsync( ctx.Pause, ctx.Token ).ConfigureAwait( false );
		long bytes = group.Sum( static v => v.file_size ?? 0L );
		int timeout = ContentTransfer.TimeoutMs( bytes, attempt );
		long rpcStart = Stopwatch.GetTimestamp();
		string[] fields = group.All( HasDownloadMetadata ) ? FileContentsOnlyFields : ContentFields;
		Result<HpVersion[]> read = await Repository<HpVersion>.ReadAsync(
			group.Ids(), FieldSelection.Only( fields ), timeout, token: ctx.Token ).ConfigureAwait( false );
		TimeSpan rpcElapsed = Stopwatch.GetElapsedTime( rpcStart );

		Dictionary<int, HpVersion> byId = new();
		long receivedBytes = 0;
		foreach( HpVersion rec in read.ValueOr( [] ) )
		{
			if( rec?.id is int recId and > 0 )
			{
				byId[ recId ] = rec;
				receivedBytes += rec.file_contents?.Length ?? Math.Max( 0L, rec.file_size ?? 0L );
			}
		}
		if( read.Ok && byId.Count > 0 )
			ctx.Controller.RecordRpcSample( receivedBytes, byId.Count, rpcElapsed );

		string rpcError = read.Error ?? "no data returned";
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
				ctx.OnBytesDownloaded?.Invoke( downloadedSize );

			if( ( ExpectedChecksum( got ) ?? ExpectedChecksum( requested ) ) is { } expected
				&& !string.Equals( Checksums.OfBytes( got.file_contents ?? [] ), expected, StringComparison.OrdinalIgnoreCase ) )
			{
				got.file_contents = null;
				lastError[ id ] = "the downloaded file does not match the vault's checksum";
				continue;
			}

			got.name ??= requested.name;
			got.WinPathway ??= requested.WinPathway;
			got.windows_complete_name ??= requested.windows_complete_name;
			got.file_modify_stamp ??= requested.file_modify_stamp;
			got.checkout_user ??= requested.checkout_user;
			got.file_size ??= requested.file_size;
			got.IsEntryCheckedOutToCurrentUser ??= requested.IsEntryCheckedOutToCurrentUser;
			bool wroteOk = !HasUnsafeServerPath( got )
				&& await LocalFileWriter.WriteAsync( got.ToHackFile() ).ConfigureAwait( false );
			got.file_contents = null;
			pending.Remove( id );

			if( wroteOk )
				ctx.Succeed( requested, downloadedSize );
			else
				ctx.Fail( requested, "could not write the file locally" );
		}
	}

	private static async Task<string?> PlaceLargeToDiskAsync(
		HpVersion version, string? targetDir, string? allowedRoot, CancellationToken token,
		Action<long>? onBytes, TransferThrottle? controller, OperationPauseController? pause )
	{
		HackFile large = version.ToHackFile( contentsInFile: true );
		if( targetDir is not null )
			large.DirectoryName = targetDir;
		string? targetPath = allowedRoot is not null
			? LocalFileWriter.ResolveTargetInRoot( large.DirectoryName, large.Name, allowedRoot, warnOnReject: false )
			: LocalFileWriter.LocalTargetPath( large );
		if( targetPath is null || Path.GetDirectoryName( targetPath ) is not { Length: > 0 } stagingDirectory )
			return "could not write the file locally";

		Result<string> temp = await ContentTransfer.DownloadToTempFileAsync(
			version, stagingDirectory, token, onBytes, controller, pause ).ConfigureAwait( false );
		if( !temp.Ok || string.IsNullOrEmpty( temp.Value ) )
			return temp.Error ?? "download failed";

		bool placed = false;
		try {
			using( await OperationPauseController.EnterScopeAsync( pause, token ).ConfigureAwait( false ) ) {
				placed = allowedRoot is not null
					? await LocalFileWriter.WriteFromFileInRootAsync( large, temp.Value, allowedRoot ).ConfigureAwait( false )
					: await LocalFileWriter.WriteFromFileAsync( large, temp.Value ).ConfigureAwait( false );
			}
			return placed ? null : "could not write the file locally";
		} finally {
			if( !placed )
				AtomicFileStore.TryDelete( temp.Value );
		}
	}

	private static async Task<(bool KeptModified, OperationCanceledException? CancelError)> HandlePostUnCheckoutLocalFileAsync(
		HpEntry entry, Dictionary<int, HpVersion> latestVersionsById, bool verifyLocalChanges, bool revertLocalChanges,
		Action<StatusMessage, string>? log, CancellationToken token )
	{
		if( ResolveEntryLocalPath( entry ) is not { } localPath || !File.Exists( localPath ) )
			return ( false, null );
		if( !verifyLocalChanges || !IsLocalFileModified( entry, latestVersionsById, out _, out HpVersion? latestVer ) ) {
			FileOps.SetReadOnly( localPath, true );
			return ( false, null );
		}
		OperationCanceledException? cancelError = null;
		if( revertLocalChanges && latestVer is not null ) {
			if( token.IsCancellationRequested ) {
				cancelError = new OperationCanceledException( token );
			} else {
				latestVer.IsEntryCheckedOutToCurrentUser = false;
				try {
					if( await latestVer.DownloadFileAsync( token ).ConfigureAwait( false ) ) {
						FileOps.SetReadOnly( localPath, true );
						return ( false, null );
					}
				} catch( OperationCanceledException ex ) when( token.IsCancellationRequested ) {
					cancelError = ex;
				}
			}
		}
		FileOps.SetReadOnly( localPath, false );
		log?.Invoke( StatusMessage.WARNING, cancelError is not null
			? $"Kept uncommitted local changes to {entry.name} writable after cancellation."
			: revertLocalChanges
				? $"Kept uncommitted local changes to {entry.name} writable after failing to revert."
				: $"Kept uncommitted local changes to {entry.name} writable after releasing checkout." );
		return ( true, cancelError );
	}
}