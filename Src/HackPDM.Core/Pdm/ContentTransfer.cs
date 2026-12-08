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
	private const int MinTimeoutMs = 90_000;
	private const int MaxTimeoutMs = 30 * 60_000;
	public const int DefaultChunkBytes = 4 * 1024 * 1024;

	public static long InlineLimitBytes { get; set; } = 4L * 1024 * 1024;
	public static long MinThroughputBytesPerSecond { get; set; } = 256 * 1024;
	public static int ChunkBytes { get; set; } = DefaultChunkBytes;
	public static int MaxAttempts { get; set; } = 3;

	public static bool IsLarge( long? size ) => size > InlineLimitBytes;

	public static int TimeoutMs( long bytes, int attempt = 1 )
	{
		double wireBytes = bytes * 4.0 / 3.0;
		double ms = ( 30_000 + wireBytes / MinThroughputBytesPerSecond * 1000 ) * Math.Max( 1, attempt );
		return (int)Math.Clamp( ms, MinTimeoutMs, MaxTimeoutMs );
	}

	public static async Task<Result<int>> UploadFileAsync(
		string path,
		CancellationToken token = default,
		Action<long>? onBytes = null,
		string? precomputedSha1 = null,
		OperationPauseController? pause = null )
	{
		try
		{
			FileStream stream = new( path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true );
			await using( stream.ConfigureAwait( false ) )
				return await UploadAsync( stream, token, onBytes, precomputedSha1, pause ).ConfigureAwait( false );
		}
		catch( Exception e ) when( e is IOException or UnauthorizedAccessException )
		{
			return Result<int>.Fail( $"could not read {path}: {e.Message}" );
		}
	}

	public static async Task<Result<int>> UploadAsync(
		Stream stream,
		CancellationToken token = default,
		Action<long>? onBytes = null,
		string? precomputedSha1 = null,
		OperationPauseController? pause = null )
	{
		await OperationPauseController.WaitIfPausedAsync( pause, token ).ConfigureAwait( false );

		long size = stream.Length;
		stream.Position = 0;
		string sha1 = precomputedSha1 is not null && Checksums.IsHexDigest( precomputedSha1.AsSpan().Trim(), 40 )
			? precomputedSha1.Trim().ToLowerInvariant()
			: Convert.ToHexStringLower( await SHA1.HashDataAsync( stream, token ).ConfigureAwait( false ) );

		Result<OdooRow> begun;
		using( OperationPauseController.EnterScope( pause ) )
			begun = await OdooRpc.ExecuteAsync<OdooRow>( UploadModel, "upload_begin", [ size, sha1 ], OdooRpc.LongTimeout, token ).ConfigureAwait( false );
		if( !begun.Ok )
			return Result<int>.Fail( $"upload refused: {begun.Error}" );
		int id = begun.Value?.Int( nameof( HpRecordBase.id ) ) ?? 0;
		if( id == 0 )
			return Result<int>.Fail( "upload refused: the server returned no upload id" );
		int chunk = begun.Value?.Int( "chunk_size" ) is int serverChunk and > 0
			? Math.Min( ChunkBytes, serverChunk )
			: ChunkBytes;

		for( int round = 1; round <= 2; round++ )
		{
			if( await SendChunksAsync( id, stream, size, chunk, token, onBytes, pause ).ConfigureAwait( false ) is { Ok: false } sent )
				return Result<int>.Fail( sent.Error );
			await OperationPauseController.WaitIfPausedAsync( pause, token ).ConfigureAwait( false );
			Result<bool> finished;
			using( OperationPauseController.EnterScope( pause ) )
				finished = await OdooRpc.ExecuteAsync<bool>( UploadModel, "upload_finish", [ id ], TimeoutMs( size ), token ).ConfigureAwait( false );
			if( !finished.Ok )
				return Result<int>.Fail( $"upload not completed: {finished.Error}" );
			if( finished.Value )
				return Result<int>.Success( id );
		}
		return Result<int>.Fail( "the file arrived damaged twice (did it change while it was being sent?)" );
	}

	private static async Task<Result<bool>> SendChunksAsync(
		int id,
		Stream stream,
		long size,
		int chunk,
		CancellationToken token,
		Action<long>? onBytes,
		OperationPauseController? pause = null )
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
				await OperationPauseController.WaitIfPausedAsync( pause, token ).ConfigureAwait( false );
				token.ThrowIfCancellationRequested();
				if( failures >= MaxAttempts )
					return Result<bool>.Fail( $"upload failed at byte {offset} of {size}: {lastError}" );

				using OperationPauseController.WorkScope _ = OperationPauseController.EnterScope( pause );
				stream.Position = offset;
				int wanted = (int)Math.Min( bufferSize, size - offset );
				int read = await stream.ReadAtLeastAsync( buffer.AsMemory( 0, wanted ), wanted, throwOnEndOfStream: false, token ).ConfigureAwait( false );
				if( read < wanted )
					return Result<bool>.Fail( "the file got shorter while it was being sent" );

				Result<int> reply = await OdooRpc.ExecuteAsync<int>(
					UploadModel,
					"upload_chunk",
					[ id, offset, Convert.ToBase64String( buffer, 0, read ) ],
					TimeoutMs( read, failures + 1 ),
					token ).ConfigureAwait( false );
				if( !reply.Ok )
				{
					failures++;
					lastError = reply.Error;
					continue;
				}
				if( reply.Value > offset )
					failures = 0;
				else
				{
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

	public static async Task<Result<string>> DownloadAsync(
		int versionId,
		long size,
		Stream destination,
		CancellationToken token = default,
		Action<long>? onBytes = null,
		TransferThrottle? controller = null,
		OperationPauseController? pause = null )
	{
		using IncrementalHash sha1 = IncrementalHash.CreateHash( HashAlgorithmName.SHA1 );
		byte[]? decodeBuffer = null;
		try
		{
			long offset = 0;
			int failures = 0;

			while( offset < size )
			{
				await OperationPauseController.WaitIfPausedAsync( pause, token ).ConfigureAwait( false );
				token.ThrowIfCancellationRequested();

				using OperationPauseController.WorkScope _ = OperationPauseController.EnterScope( pause );
				int chunkLimit = controller is null
					? ChunkBytes
					: controller.GetChunkBytes( ChunkBytes < DefaultChunkBytes ? ChunkBytes : null );
				int wanted = (int)Math.Min( Math.Max( 1, chunkLimit ), size - offset );
				long rpcStart = Stopwatch.GetTimestamp();
				Result<JsonElement> reply = await OdooRpc.ExecuteAsync<JsonElement>(
					HpVersion.ModelName,
					"read_contents",
					[ versionId, offset, wanted ],
					TimeoutMs( wanted, failures + 1 ),
					token ).ConfigureAwait( false );
				TimeSpan rpcElapsed = Stopwatch.GetElapsedTime( rpcStart );
				if( !reply.Ok )
				{
					if( ++failures >= MaxAttempts )
						return Result<string>.Fail( $"download failed at byte {offset} of {size}: {reply.Error}" );
					continue;
				}

				byte[]? chunkBytes = null;
				int written = 0;
				if( reply.Value.ValueKind == JsonValueKind.Object
					&& reply.Value.TryGetProperty( "data", out JsonElement dataElem ) )
				{
					if( dataElem.ValueKind == JsonValueKind.String )
					{
						if( dataElem.TryGetBytesFromBase64( out byte[]? direct ) )
						{
							chunkBytes = direct;
							written = direct.Length;
						}
						else
						{
							string b64 = dataElem.GetString() ?? "";
							int maxDecoded = ( ( b64.Length * 3 ) >> 2 ) + 4;
							if( decodeBuffer is null || decodeBuffer.Length < maxDecoded )
							{
								if( decodeBuffer is not null )
									ArrayPool<byte>.Shared.Return( decodeBuffer );
								decodeBuffer = ArrayPool<byte>.Shared.Rent( Math.Max( maxDecoded, 4096 ) );
							}
							if( !Convert.TryFromBase64String( b64, decodeBuffer, out written ) )
								return Result<string>.Fail( "the server sent data that is not base64" );
							chunkBytes = decodeBuffer;
						}
					}
					else if( dataElem.ValueKind is not ( JsonValueKind.Null or JsonValueKind.False ) )
					{
						return Result<string>.Fail( "the server sent data that is not base64" );
					}
				}
				if( written == 0 || chunkBytes is null )
					return Result<string>.Fail( $"the server's file ended at byte {offset} of {size}" );

				controller?.RecordRpcSample( written, fileCount: 1, rpcElapsed );
				await destination.WriteAsync( chunkBytes.AsMemory( 0, written ), token ).ConfigureAwait( false );
				sha1.AppendData( chunkBytes.AsSpan( 0, written ) );
				offset += written;
				failures = 0;
				onBytes?.Invoke( written );
			}
			return Result<string>.Success( Convert.ToHexStringLower( sha1.GetHashAndReset() ) );
		}
		finally
		{
			if( decodeBuffer is not null )
				ArrayPool<byte>.Shared.Return( decodeBuffer );
		}
	}

	public static async Task<Result<byte[]>> DownloadBytesAsync(
		HpVersion version,
		CancellationToken token = default,
		Action<long>? onBytes = null,
		TransferThrottle? controller = null,
		OperationPauseController? pause = null )
	{
		int capacity = (int)Math.Clamp( version.file_size ?? 0, 0, int.MaxValue );
		using MemoryStream memory = new( capacity );
		Result<string> got = await DownloadAsync( version.id ?? 0, version.file_size ?? 0, memory, token, onBytes, controller, pause ).ConfigureAwait( false );
		if( !got.Ok )
			return Result<byte[]>.Fail( got.Error );
		if( Mismatch( version, got.Value ) is { } error )
			return Result<byte[]>.Fail( error );
		return Result<byte[]>.Success( memory.ToByteArrayZeroCopy() );
	}

	public static async Task<Result<string>> DownloadToTempFileAsync(
		HpVersion version,
		CancellationToken token = default,
		Action<long>? onBytes = null,
		TransferThrottle? controller = null,
		OperationPauseController? pause = null )
	{
		string temp = Path.Combine( Path.GetTempPath(), $"hackpdm-{Guid.NewGuid():N}.part" );
		Result<string> got;
		try
		{
			FileStream file = new( temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true );
			await using( file.ConfigureAwait( false ) )
				got = await DownloadAsync( version.id ?? 0, version.file_size ?? 0, file, token, onBytes, controller, pause ).ConfigureAwait( false );
		}
		catch( Exception e ) when( e is IOException or UnauthorizedAccessException )
		{
			got = Result<string>.Fail( $"could not write a temporary file: {e.Message}" );
		}
		catch
		{
			AtomicFileStore.TryDelete( temp );
			throw;
		}

		string? error = got.Ok ? Mismatch( version, got.Value ) : got.Error;
		if( error is null )
			return Result<string>.Success( temp );
		AtomicFileStore.TryDelete( temp );
		return Result<string>.Fail( error );
	}

	private static string? Mismatch( HpVersion version, string? actual )
		=> version.checksum is { Length: > 0 } expected && !string.Equals( expected, actual, StringComparison.OrdinalIgnoreCase )
			? "the downloaded file does not match the vault's checksum"
			: null;
}
