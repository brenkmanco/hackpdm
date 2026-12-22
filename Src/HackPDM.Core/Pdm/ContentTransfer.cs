using System.Buffers;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Odoo.Models;
using HackPDM.Core.Services;

namespace HackPDM.Core.Pdm;

/// <summary>Chunked upload (hp.upload) and download (hp.version.read_contents) for large files.</summary>
public static class ContentTransfer
{
	private const string UploadModel = "hp.upload";
	private const string NotBase64Error = "the server sent data that is not base64";
	private const int MinTimeoutMs = 90_000;
	private const int MaxTimeoutMs = 30 * 60_000;
	public const int DefaultChunkBytes = 4 * 1024 * 1024;

	public static long InlineLimitBytes { get; set; } = 4L * 1024 * 1024;
	public static long MinThroughputBytesPerSecond { get; set; } = 256 * 1024;
	public static int ChunkBytes { get; set; } = DefaultChunkBytes;
	public static int MaxAttempts { get; set; } = 3;
	internal static int RetryDelayBaseMs { get; set; } = 250;

	public static bool IsLarge( long? size ) => size > InlineLimitBytes;

	public static int TimeoutMs( long bytes, int attempt = 1 )
	{
		double ms = 30_000 + bytes * 4.0 / 3.0 / MinThroughputBytesPerSecond * 1000;
		return (int)Math.Clamp( ms * Math.Max( 1, attempt ), MinTimeoutMs, MaxTimeoutMs );
	}

	public static async Task<Result<int>> UploadFileAsync(
		string path, CancellationToken token = default, Action<long>? onBytes = null,
		string? precomputedSha1 = null, OperationPauseController? pause = null )
	{
		try {
			FileStream stream = new(
				path,
				FileMode.Open,
				FileAccess.Read,
				FileShare.Read,
				bufferSize: 1 << 16,
				options: FileOptions.Asynchronous );
			await using( stream.ConfigureAwait( false ) )
				return await UploadAsync( stream, token, onBytes, precomputedSha1, pause ).ConfigureAwait( false );
		} catch( Exception e ) when( e is IOException or UnauthorizedAccessException ) {
			return Result<int>.Fail( $"could not read {path}: {e.Message}" );
		}
	}

	public static async Task<Result<int>> UploadAsync(
		Stream stream, CancellationToken token = default, Action<long>? onBytes = null,
		string? precomputedSha1 = null, OperationPauseController? pause = null )
	{
		await OperationPauseController.WaitIfPausedAsync( pause, token ).ConfigureAwait( false );
		long size = stream.Length;
		stream.Position = 0;
		string sha1 = precomputedSha1 is not null && Checksums.IsHexDigest( precomputedSha1.AsSpan().Trim(), 40 )
			? precomputedSha1.Trim().ToLowerInvariant()
			: Convert.ToHexStringLower( await SHA1.HashDataAsync( stream, token ).ConfigureAwait( false ) );

		Result<OdooRow> begun = await OperationPauseController.RunScopedAsync( pause,
			() => OdooRpc.ExecuteAsync<OdooRow>( UploadModel, "upload_begin", [ size, sha1 ], OdooRpc.LongTimeout, token ),
			token ).ConfigureAwait( false );
		if( !begun.Ok )
			return Result<int>.Fail( $"upload refused: {begun.Error}" );
		int id = begun.Value?.Int( nameof( HpRecordBase.id ) ) ?? 0;
		if( id == 0 )
			return Result<int>.Fail( "upload refused: the server returned no upload id" );
		int chunk = begun.Value?.Int( "chunk_size" ) is int serverChunk and > 0
			? Math.Min( ChunkBytes, serverChunk ) : ChunkBytes;

		for( int round = 1; round <= 2; round++ )
		{
			if( await SendChunksAsync( id, stream, size, chunk, token, onBytes, pause ).ConfigureAwait( false )
				is { Ok: false } sent )
				return Result<int>.Fail( sent.Error );
			Result<bool> finished = await OperationPauseController.RunScopedAsync( pause,
				() => OdooRpc.ExecuteAsync<bool>( UploadModel, "upload_finish", [ id ], TimeoutMs( size ), token ),
				token ).ConfigureAwait( false );
			if( !finished.Ok )
				return Result<int>.Fail( $"upload not completed: {finished.Error}" );
			if( finished.Value )
				return Result<int>.Success( id );
		}
		return Result<int>.Fail( "the file arrived damaged twice (did it change while it was being sent?)" );
	}

	public static async Task<Result<string>> DownloadAsync(
		int versionId, long size, Stream destination, CancellationToken token = default,
		Action<long>? onBytes = null, TransferThrottle? controller = null, OperationPauseController? pause = null )
	{
		using IncrementalHash sha1 = IncrementalHash.CreateHash( HashAlgorithmName.SHA1 );
		byte[]?[] scratch = [ null ];
		try
		{
			long offset = 0;
			int failures = 0;
			while( offset < size )
			{
				int retryDelayMs = 0;
				using( OperationPauseController.WorkScope _ = await OperationPauseController
					.EnterScopeAsync( pause, token ).ConfigureAwait( false ) ) {
					int chunkLimit = controller is null
						? ChunkBytes
						: controller.GetChunkBytes( ChunkBytes < DefaultChunkBytes ? ChunkBytes : null );
					int wanted = (int)Math.Min( Math.Max( 1, chunkLimit ), size - offset );
					long rpcStart = Stopwatch.GetTimestamp();
					Result<(byte[]?, int, string?)> reply = await OdooRpc.ExecuteAndParseAsync(
						HpVersion.ModelName, "read_contents", [ versionId, offset, wanted ],
						el => DecodeReadContents( el, ref scratch[ 0 ] ),
						TimeoutMs( wanted, failures + 1 ), token ).ConfigureAwait( false );
					TimeSpan rpcElapsed = Stopwatch.GetElapsedTime( rpcStart );
					if( !reply.Ok ) {
						if( ++failures >= MaxAttempts )
							return Result<string>.Fail( $"download failed at byte {offset} of {size}: {reply.Error}" );
						retryDelayMs = RetryDelayBaseMs > 0 ? ( failures == 1 ? RetryDelayBaseMs : RetryDelayBaseMs * 3 ) : 0;
					} else {
						(byte[]? chunkBytes, int written, string? decodeError) = reply.Value;
						if( decodeError is not null )
							return Result<string>.Fail( decodeError );
						if( written == 0 || chunkBytes is null )
							return Result<string>.Fail( $"the server's file ended at byte {offset} of {size}" );

						controller?.RecordRpcSample( written, fileCount: 1, rpcElapsed );
						await destination.WriteAsync( chunkBytes.AsMemory( 0, written ), token ).ConfigureAwait( false );
						if( pause is { State: OperationPauseState.Pausing } )
							await destination.FlushAsync( token ).ConfigureAwait( false );
						sha1.AppendData( chunkBytes.AsSpan( 0, written ) );
						offset += written;
						failures = 0;
						onBytes?.Invoke( written );
					}
				}
				if( retryDelayMs > 0 )
					await Task.Delay( retryDelayMs, token ).ConfigureAwait( false );
			}
			return Result<string>.Success( Convert.ToHexStringLower( sha1.GetHashAndReset() ) );
		}
		finally
		{
			if( scratch[ 0 ] is { } buf )
				ArrayPool<byte>.Shared.Return( buf );
		}
	}

	public static async Task<Result<byte[]>> DownloadBytesAsync(
		HpVersion version, CancellationToken token = default, Action<long>? onBytes = null,
		TransferThrottle? controller = null, OperationPauseController? pause = null )
	{
		using MemoryStream memory = new( (int)Math.Clamp( version.file_size ?? 0, 0, int.MaxValue ) );
		Result<string> got = await DownloadAsync(
			version.id ?? 0, version.file_size ?? 0, memory, token, onBytes, controller, pause ).ConfigureAwait( false );
		string? error = got.Ok ? Mismatch( version, got.Value ) : got.Error;
		return error is null ? Result<byte[]>.Success( memory.ToByteArrayZeroCopy() ) : Result<byte[]>.Fail( error );
	}

	public static Task<Result<string>> DownloadToTempFileAsync(
		HpVersion version, CancellationToken token = default, Action<long>? onBytes = null,
		TransferThrottle? controller = null, OperationPauseController? pause = null )
	{
		return DownloadToTempFileAsync( version, stagingDirectory: null, token, onBytes, controller, pause );
	}

	public static async Task<Result<string>> DownloadToTempFileAsync(
		HpVersion version, string? stagingDirectory, CancellationToken token = default, Action<long>? onBytes = null,
		TransferThrottle? controller = null, OperationPauseController? pause = null )
	{
		ArgumentNullException.ThrowIfNull( version );
		string tempDir = !string.IsNullOrWhiteSpace( stagingDirectory )
			? stagingDirectory
			: Path.GetTempPath();
		string temp = Path.Combine( tempDir, $"hackpdm-{Guid.NewGuid():N}.part" );
		Result<string> got;
		try {
			Directory.CreateDirectory( tempDir );
			FileStream file = new(
				temp,
				FileMode.CreateNew,
				FileAccess.Write,
				FileShare.None,
				bufferSize: 1 << 16,
				options: FileOptions.Asynchronous );
			await using( file.ConfigureAwait( false ) ) {
				got = await DownloadAsync(
					version.id ?? 0, version.file_size ?? 0, file, token, onBytes, controller, pause )
					.ConfigureAwait( false );
				await file.FlushAsync( token ).ConfigureAwait( false );
			}
		} catch( Exception e ) when( e is IOException or UnauthorizedAccessException ) {
			got = Result<string>.Fail( $"could not write a temporary file: {e.Message}" );
		} catch {
			AtomicFileStore.TryDelete( temp );
			throw;
		}

		string? error = got.Ok ? Mismatch( version, got.Value ) : got.Error;
		if( error is null )
			return Result<string>.Success( temp );
		AtomicFileStore.TryDelete( temp );
		return Result<string>.Fail( error );
	}

	internal static bool TryDecodeBase64Bytes( JsonElement element, out byte[]? bytes, out string? error )
	{
		byte[]? scratch = null;
		try
		{
			if( !TryDecodeBase64Json( element, ref scratch, out byte[]? raw, out int length, out error ) )
			{
				bytes = null;
				return false;
			}
			bytes = raw is not null && ReferenceEquals( raw, scratch ) ? raw[ ..length ] : raw;
			return true;
		}
		finally
		{
			if( scratch is not null )
				ArrayPool<byte>.Shared.Return( scratch );
		}
	}

	internal static bool TryDecodeBase64Json(
		JsonElement element, ref byte[]? scratch, out byte[]? bytes, out int length, out string? error )
	{
		bytes = null;
		length = 0;
		error = null;
		if( element.ValueKind is JsonValueKind.Null or JsonValueKind.False )
			return true;
		if( element.ValueKind != JsonValueKind.String )
		{
			error = NotBase64Error;
			return false;
		}
		if( element.TryGetBytesFromBase64( out byte[]? direct ) )
		{
			bytes = direct;
			length = direct.Length;
			return true;
		}

		string b64 = element.GetString() ?? "";
		if( b64.Length == 0 )
		{
			bytes = [];
			return true;
		}
		int maxDecoded = ( ( b64.Length * 3 ) >> 2 ) + 4;
		if( scratch is null || scratch.Length < maxDecoded )
		{
			if( scratch is not null )
				ArrayPool<byte>.Shared.Return( scratch );
			scratch = ArrayPool<byte>.Shared.Rent( Math.Max( maxDecoded, 4096 ) );
		}
		if( !Convert.TryFromBase64String( b64, scratch, out length ) )
		{
			error = NotBase64Error;
			return false;
		}
		bytes = scratch;
		return true;
	}

	private static Result<(byte[]?, int, string?)> DecodeReadContents(
		JsonElement root, ref byte[]? scratch )
	{
		if( root.ValueKind != JsonValueKind.Object || !root.TryGetProperty( "data", out JsonElement dataElem ) )
			return Result<(byte[]?, int, string?)>.Success( ( null, 0, null ) );
		return TryDecodeBase64Json( dataElem, ref scratch, out byte[]? bytes, out int written, out string? error )
			? Result<(byte[]?, int, string?)>.Success( ( bytes, written, null ) )
			: Result<(byte[]?, int, string?)>.Success( ( null, 0, error ) );
	}

	private static async Task<Result<bool>> SendChunksAsync(
		int id, Stream stream, long size, int chunk, CancellationToken token,
		Action<long>? onBytes, OperationPauseController? pause )
	{
		int bufferSize = (int)Math.Min( chunk, Math.Max( size, 1 ) );
		byte[] buffer = ArrayPool<byte>.Shared.Rent( bufferSize );
		try
		{
			long offset = 0;
			int failures = 0;
			string? lastError = null;
			while( offset < size )
			{
				token.ThrowIfCancellationRequested();
				if( failures >= MaxAttempts )
					return Result<bool>.Fail( $"upload failed at byte {offset} of {size}: {lastError}" );

				using OperationPauseController.WorkScope _ = await OperationPauseController
					.EnterScopeAsync( pause, token ).ConfigureAwait( false );
				stream.Position = offset;
				int wanted = (int)Math.Min( bufferSize, size - offset );
				int read = await stream.ReadAtLeastAsync(
					buffer.AsMemory( 0, wanted ), wanted, throwOnEndOfStream: false, token ).ConfigureAwait( false );
				if( read < wanted )
					return Result<bool>.Fail( "the file got shorter while it was being sent" );

				Result<long> reply = await OdooRpc.ExecuteAndParseAsync(
					UploadModel, "upload_chunk", [ id, offset, new ReadOnlyMemory<byte>( buffer, 0, read ) ],
					ParseInt64Result, TimeoutMs( read, failures + 1 ), token ).ConfigureAwait( false );
				if( !reply.Ok ) {
					failures++;
					lastError = reply.Error;
					if( failures < MaxAttempts ) {
						int delayMs = RetryDelayBaseMs > 0 ? ( failures == 1 ? RetryDelayBaseMs : RetryDelayBaseMs * 3 ) : 0;
						if( delayMs > 0 )
							await Task.Delay( delayMs, token ).ConfigureAwait( false );
					}
					continue;
				}
				if( reply.Value > offset )
					failures = 0;
				else {
					failures++;
					lastError = $"the server is at byte {reply.Value}";
				}
				long next = Math.Clamp( reply.Value, 0, size );
				if( next > offset )
					onBytes?.Invoke( next - offset );
				offset = next;
			}
			return Result<bool>.Success( true );
		}
		finally
		{
			ArrayPool<byte>.Shared.Return( buffer );
		}
	}

	private static Result<long> ParseInt64Result( JsonElement json )
	{
		try {
			return Result<long>.Success( json.ValueKind == JsonValueKind.Number ? json.GetInt64() : 0L );
		} catch( Exception e ) when( e is JsonException or InvalidOperationException or FormatException or OverflowException ) {
			return Result<long>.Fail( $"unexpected result for Int64: {e.Message}" );
		}
	}

	private static string? Mismatch( HpVersion version, string? actual )
		=> version.checksum is { Length: > 0 } expected
			&& !string.Equals( expected, actual, StringComparison.OrdinalIgnoreCase )
			? "the downloaded file does not match the vault's checksum"
			: null;
}