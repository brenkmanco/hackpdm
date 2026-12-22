using System.Buffers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Pdm;

namespace HackPDM.Core.Telemetry;

/// <summary>Exports a redacted diagnostics ZIP archive and uploads it to Odoo in verified 4 MiB chunks.</summary>
public sealed class DiagnosticsBundleUploader : IDiagnosticsBundleUploader
{
	public const int DefaultChunkBytes = 4 * 1024 * 1024;
	private const int MaxFinishRounds = 2;

	private readonly IDiagnosticsBundleTransport _transport;
	private readonly Func<bool> _isEnabledProvider;
	private readonly Func<int> _maxBundleMbProvider;
	private readonly Func<bool> _isAuthenticatedProvider;
	private readonly Func<string?> _nodeNameProvider;
	private readonly Func<string> _clientVersionProvider;
	private readonly Func<string, DiagnosticsBundleOptions?, CancellationToken, Task<DiagnosticsBundleResult>> _exporter;

	public DiagnosticsBundleUploader(
		Func<bool>? isEnabledProvider = null,
		Func<int>? maxBundleMbProvider = null,
		Func<bool>? isAuthenticatedProvider = null,
		Func<string?>? nodeNameProvider = null,
		Func<string>? clientVersionProvider = null )
		: this(
			new OdooDiagnosticsBundleTransport(),
			isEnabledProvider,
			maxBundleMbProvider,
			isAuthenticatedProvider,
			nodeNameProvider,
			clientVersionProvider,
			exporter: null )
	{
	}

	internal DiagnosticsBundleUploader(
		IDiagnosticsBundleTransport transport,
		Func<bool>? isEnabledProvider = null,
		Func<int>? maxBundleMbProvider = null,
		Func<bool>? isAuthenticatedProvider = null,
		Func<string?>? nodeNameProvider = null,
		Func<string>? clientVersionProvider = null,
		Func<string, DiagnosticsBundleOptions?, CancellationToken, Task<DiagnosticsBundleResult>>? exporter = null )
	{
		ArgumentNullException.ThrowIfNull( transport );
		this._transport = transport;
		this._isEnabledProvider = isEnabledProvider
			?? ( static () => OdooDefaults.Instance?.ClientDiagnosticsUploadEnabled ?? false );
		this._maxBundleMbProvider = maxBundleMbProvider
			?? ( static () => TelemetryPolicy.ClampMaxBundleMb( OdooDefaults.Instance?.TelemetryMaxBundleMb ) );
		this._isAuthenticatedProvider = isAuthenticatedProvider
			?? ( static () => ( OdooDefaults.Instance?.OdooId ?? 0 ) > 0 );
		this._nodeNameProvider = nodeNameProvider
			?? ( static () => OdooDefaults.Instance?.MyNode?.name );
		this._clientVersionProvider = clientVersionProvider
			?? ( static () => ClientUpdate.CurrentText );
		this._exporter = exporter ?? DiagnosticsBundleExporter.ExportAsync;
	}

	public async Task<Result<DiagnosticsUploadResult>> ExportAndUploadAsync(
		string? notes = null,
		string? errorGroupFingerprint = null,
		DiagnosticsBundleOptions? bundleOptions = null,
		IProgress<DiagnosticsUploadProgress>? progress = null,
		CancellationToken cancellationToken = default )
	{
		if( !this._isAuthenticatedProvider() ) {
			return Result<DiagnosticsUploadResult>.Fail( "sign in to Odoo before uploading diagnostics" );
		}

		if( !this._isEnabledProvider() ) {
			return Result<DiagnosticsUploadResult>.Fail( "diagnostics bundle uploads are disabled on the server" );
		}

		int maxMb = TelemetryPolicy.ClampMaxBundleMb( this._maxBundleMbProvider() );
		long maxBytes = maxMb * 1024L * 1024L;
		string fileName = $"hackpdm-diagnostics-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}.zip";
		string tempDir = Path.Combine( PdmConstants.TemporaryPath, "diagnostics" );
		string tempZipPath = Path.Combine( tempDir, $"{Guid.NewGuid():N}-{fileName}" );

		try {
			progress?.Report( new DiagnosticsUploadProgress( "exporting", 0, 0, "Exporting redacted diagnostics bundle…" ) );

			DiagnosticsBundleOptions resolvedOptions = ( bundleOptions ?? new DiagnosticsBundleOptions() ) with
			{
				MaxTotalBytes = Math.Min( bundleOptions?.MaxTotalBytes ?? maxBytes, maxBytes ),
			};

			DiagnosticsBundleResult exported = await this._exporter( tempZipPath, resolvedOptions, cancellationToken )
				.ConfigureAwait( false );

			FileInfo info = new( exported.ArchivePath );
			if( !info.Exists || info.Length <= 0 ) {
				return Result<DiagnosticsUploadResult>.Fail( "exported diagnostics bundle is empty or missing" );
			}

			long size = info.Length;
			if( size > maxBytes ) {
				return Result<DiagnosticsUploadResult>.Fail(
					$"diagnostics bundle ({ByteSize.Format( size )}) exceeds the server limit of {maxMb} MB" );
			}

			string sha256 = await ComputeSha256Async( exported.ArchivePath, cancellationToken ).ConfigureAwait( false );
			string? safeNotes = TelemetrySanitizer.SanitizeOptional( notes, 2000, HackDefaults.Instance?.PwaPathAbsolute );
			string? safeFingerprint = IsValidSha256Hex( errorGroupFingerprint )
				? errorGroupFingerprint!.Trim().ToLowerInvariant()
				: null;

			Result<BundleBeginResult> begun = await this._transport.BeginAsync(
				size,
				sha256,
				fileName,
				this._nodeNameProvider(),
				TelemetrySanitizer.NormalizeClientVersion( this._clientVersionProvider() ),
				TelemetrySanitizer.SanitizeOptional( ClientUpdate.CurrentRuntimeIdentifier(), TelemetrySanitizer.MaxRidLength ),
				TelemetrySanitizer.SanitizeOptional( $"{RuntimeInformation.OSDescription.Trim()} ({RuntimeInformation.OSArchitecture})", TelemetrySanitizer.MaxOsDescriptionLength ),
				safeNotes,
				safeFingerprint,
				cancellationToken ).ConfigureAwait( false );

			if( !begun.Ok ) {
				return Result<DiagnosticsUploadResult>.Fail( $"bundle upload refused: {begun.Error}" );
			}

			int bundleId = begun.Value.BundleId;
			int chunkSize = begun.Value.ChunkSize > 0
				? Math.Min( DefaultChunkBytes, begun.Value.ChunkSize )
				: DefaultChunkBytes;

			for( int round = 1; round <= MaxFinishRounds; round++ ) {
				Result<bool> uploadOk = await this.UploadChunksAsync(
					bundleId,
					exported.ArchivePath,
					size,
					chunkSize,
					round,
					progress,
					cancellationToken ).ConfigureAwait( false );
				if( !uploadOk.Ok ) {
					return Result<DiagnosticsUploadResult>.Fail( uploadOk.Error );
				}

				progress?.Report( new DiagnosticsUploadProgress( "verifying", size, size, "Verifying uploaded bundle checksum…" ) );
				Result<BundleFinishResult> finished = await this._transport
					.FinishAsync( bundleId, cancellationToken )
					.ConfigureAwait( false );
				if( !finished.Ok ) {
					return Result<DiagnosticsUploadResult>.Fail( $"bundle upload failed to finalize: {finished.Error}" );
				}

				BundleFinishResult finishRes = finished.Value;
				if( finishRes.Ok ) {
					string state = string.IsNullOrWhiteSpace( finishRes.State ) ? "stored" : finishRes.State;
					progress?.Report( new DiagnosticsUploadProgress( "completed", size, size, $"Uploaded bundle #{finishRes.BundleId} ({ByteSize.Format( size )})" ) );
					return Result<DiagnosticsUploadResult>.Success(
						new DiagnosticsUploadResult(
							finishRes.BundleId > 0 ? finishRes.BundleId : bundleId,
							finishRes.Size > 0 ? finishRes.Size : size,
							string.IsNullOrWhiteSpace( finishRes.Sha256 ) ? sha256 : finishRes.Sha256,
							state,
							fileName ) );
				}

				if( !string.Equals( finishRes.Reason, "checksum_mismatch", StringComparison.OrdinalIgnoreCase ) || round == MaxFinishRounds ) {
					return Result<DiagnosticsUploadResult>.Fail(
						$"bundle verification failed: {finishRes.Reason ?? "unknown reason"}" );
				}
			}

			return Result<DiagnosticsUploadResult>.Fail( "bundle checksum verification failed after retry" );
		} finally {
			AtomicFileStore.TryDelete( tempZipPath );
		}
	}

	private async Task<Result<bool>> UploadChunksAsync(
		int bundleId,
		string archivePath,
		long totalSize,
		int chunkSize,
		int round,
		IProgress<DiagnosticsUploadProgress>? progress,
		CancellationToken cancellationToken )
	{
		byte[] buffer = ArrayPool<byte>.Shared.Rent( chunkSize );
		try {
			FileStream stream = new(
				archivePath,
				FileMode.Open,
				FileAccess.Read,
				FileShare.Read,
				bufferSize: 65536,
				options: FileOptions.Asynchronous | FileOptions.SequentialScan );
			await using( stream.ConfigureAwait( false ) ) {
				long offset = 0;
				while( offset < totalSize ) {
					cancellationToken.ThrowIfCancellationRequested();
					stream.Position = offset;
					int toRead = (int)Math.Min( chunkSize, totalSize - offset );
					int read = await stream.ReadAsync( buffer.AsMemory( 0, toRead ), cancellationToken ).ConfigureAwait( false );
					if( read <= 0 ) {
						return Result<bool>.Fail( "unexpected end of diagnostics bundle while reading" );
					}

					Result<long> chunkRes = await this._transport
						.SendChunkAsync( bundleId, offset, buffer.AsMemory( 0, read ), cancellationToken )
						.ConfigureAwait( false );
					if( !chunkRes.Ok ) {
						return Result<bool>.Fail( $"chunk upload failed at offset {offset}: {chunkRes.Error}" );
					}

					long nextOffset = chunkRes.Value;
					if( nextOffset < 0 || nextOffset > totalSize ) {
						return Result<bool>.Fail( $"server returned invalid chunk offset {nextOffset}" );
					}
					if( nextOffset == offset ) {
						return Result<bool>.Fail( $"server did not advance chunk offset beyond {offset}" );
					}

					offset = nextOffset;
					string label = round > 1
						? $"Retrying upload ({ByteSize.Format( offset )} / {ByteSize.Format( totalSize )})…"
						: $"Uploading ({ByteSize.Format( offset )} / {ByteSize.Format( totalSize )})…";
					progress?.Report( new DiagnosticsUploadProgress( "uploading", offset, totalSize, label ) );
				}
			}

			return Result<bool>.Success( true );
		} finally {
			ArrayPool<byte>.Shared.Return( buffer, clearArray: true );
		}
	}

	private static async Task<string> ComputeSha256Async( string path, CancellationToken cancellationToken )
	{
		FileStream stream = new(
			path,
			FileMode.Open,
			FileAccess.Read,
			FileShare.Read,
			bufferSize: 65536,
			options: FileOptions.Asynchronous | FileOptions.SequentialScan );
		await using( stream.ConfigureAwait( false ) ) {
			byte[] hash = await SHA256.HashDataAsync( stream, cancellationToken ).ConfigureAwait( false );
			return Convert.ToHexStringLower( hash );
		}
	}

	private static bool IsValidSha256Hex( string? value )
		=> !string.IsNullOrWhiteSpace( value ) && Checksums.IsHexDigest( value.AsSpan().Trim(), 64 );
}