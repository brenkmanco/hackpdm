using System.Collections.Immutable;
using System.Text;
using System.Text.Json;

using HackPDM.Core.Configuration;
using HackPDM.Core.Pdm;

namespace HackPDM.Core.Telemetry;

/// <summary>Persisted batch read from the crash-safe telemetry outbox directory.</summary>
public readonly record struct OutboxBatchFile(
	string FilePath,
	ImmutableArray<TelemetryEvent> Events,
	long SizeBytes );

/// <summary>Crash-safe, size-capped disk outbox for pending error/crash telemetry batches.</summary>
public sealed class TelemetryOutboxStore
{
	public const long DefaultMaxBytes = 5L * 1024 * 1024;
	private const string CrashKind = "crash";
	private const string BatchKind = "evt";
	private const string FileExtension = ".json";

	private static readonly JsonSerializerOptions s_jsonOptions = new()
	{
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
		WriteIndented = false,
	};

	private static readonly UnixFileMode s_privateFileMode =
		UnixFileMode.UserRead | UnixFileMode.UserWrite;

	private readonly Lock _gate = new();
	private readonly string _directory;
	private readonly long _maxBytes;
	private long _sequence;

	public string DirectoryPath => this._directory;
	public long MaxBytes => this._maxBytes;

	public TelemetryOutboxStore( string? directory = null, long maxBytes = DefaultMaxBytes )
	{
		ArgumentOutOfRangeException.ThrowIfNegativeOrZero( maxBytes );
		this._directory = string.IsNullOrWhiteSpace( directory )
			? Path.Combine( AppDataPaths.Data, "telemetry", "outbox" )
			: Path.GetFullPath( directory );
		this._maxBytes = maxBytes;
	}

	public int GetPendingEventCount()
	{
		lock( this._gate ) {
			if( !this.IsDirectorySafe( createIfMissing: false ) ) {
				return 0;
			}

			int total = 0;
			foreach( FileInfo file in this.EnumerateSafeFiles() ) {
				if( this.TryReadEvents( file.FullName, out ImmutableArray<TelemetryEvent> events ) ) {
					total += events.Length;
				}
			}

			return total;
		}
	}

	public bool TryEnqueueCrash( TelemetryEvent crashEvent )
	{
		ArgumentNullException.ThrowIfNull( crashEvent );
		return this.TryEnqueue( [ crashEvent ], flushToDisk: true, isCrash: true );
	}

	public bool TryEnqueue( IReadOnlyList<TelemetryEvent> events, bool flushToDisk = false, bool isCrash = false )
	{
		ArgumentNullException.ThrowIfNull( events );
		if( events.Count == 0 ) {
			return false;
		}

		try {
			byte[] payload = JsonSerializer.SerializeToUtf8Bytes( events, s_jsonOptions );
			if( payload.Length > this._maxBytes ) {
				HackLogger.Warn( "Telemetry", $"Outbox payload ({payload.Length} bytes) exceeds cap ({this._maxBytes} bytes); dropping." );
				return false;
			}

			lock( this._gate ) {
				if( !this.IsDirectorySafe( createIfMissing: true ) ) {
					return false;
				}

				long seq = ++this._sequence;
				string kind = isCrash ? CrashKind : BatchKind;
				DateTimeOffset now = DateTimeOffset.UtcNow;
				string fileName = $"{now:yyyyMMddHHmmssfff}-{seq:D8}-{kind}-{Guid.NewGuid().ToString( "N" )[ ..8 ]}{FileExtension}";
				string filePath = Path.Combine( this._directory, fileName );

				AtomicFileStore.WriteAtomic(
					filePath,
					payload,
					flushToDisk: flushToDisk,
					unixMode: s_privateFileMode );

				this.EnforceQuotaLocked( filePath );
				return true;
			}
		} catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException ) {
			HackLogger.Warn( "Telemetry", $"Failed writing telemetry outbox batch: {ex.Message}" );
			return false;
		}
	}

	public IReadOnlyList<OutboxBatchFile> PeekBatches( int maxBatches )
	{
		if( maxBatches <= 0 ) {
			return [];
		}

		lock( this._gate ) {
			if( !this.IsDirectorySafe( createIfMissing: false ) ) {
				return [];
			}

			List<OutboxBatchFile> batches = [];
			List<FileInfo> files = this.EnumerateSafeFiles();
			files.Sort( CompareOldestFirst );

			foreach( FileInfo file in files ) {
				if( batches.Count >= maxBatches ) {
					break;
				}

				if( this.TryReadEvents( file.FullName, out ImmutableArray<TelemetryEvent> events ) && events.Length > 0 ) {
					batches.Add( new OutboxBatchFile( file.FullName, events, file.Length ) );
				} else {
					AtomicFileStore.TryDelete( file.FullName );
				}
			}

			return batches;
		}
	}

	public void DeleteBatch( string filePath )
	{
		if( string.IsNullOrWhiteSpace( filePath ) ) {
			return;
		}

		lock( this._gate ) {
			if( !this.IsFileInsideOutbox( filePath ) ) {
				return;
			}

			AtomicFileStore.TryDelete( filePath );
		}
	}

	public void RewriteBatch( string filePath, IReadOnlyList<TelemetryEvent> remaining )
	{
		if( string.IsNullOrWhiteSpace( filePath ) ) {
			return;
		}

		lock( this._gate ) {
			if( !this.IsFileInsideOutbox( filePath ) ) {
				return;
			}

			if( remaining.Count == 0 ) {
				AtomicFileStore.TryDelete( filePath );
				return;
			}

			if( !this.IsDirectorySafe( createIfMissing: false ) ) {
				return;
			}

			try {
				byte[] payload = JsonSerializer.SerializeToUtf8Bytes( remaining, s_jsonOptions );
				AtomicFileStore.WriteAtomic( filePath, payload, flushToDisk: false, unixMode: s_privateFileMode );
			} catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException or JsonException ) {
				HackLogger.Warn( "Telemetry", $"Failed updating telemetry outbox batch: {ex.Message}" );
			}
		}
	}

	public void ClearAll()
	{
		lock( this._gate ) {
			if( !this.IsDirectorySafe( createIfMissing: false ) ) {
				return;
			}

			foreach( FileInfo file in this.EnumerateSafeFiles() ) {
				AtomicFileStore.TryDelete( file.FullName );
			}
		}
	}

	private void EnforceQuotaLocked( string? protectedFilePath = null )
	{
		List<FileInfo> files = this.EnumerateSafeFiles();
		long totalBytes = 0;
		foreach( FileInfo file in files ) {
			totalBytes += file.Length;
		}

		if( totalBytes <= this._maxBytes ) {
			return;
		}

		files.Sort( CompareOldestFirst );
		foreach( FileInfo file in files ) {
			if( totalBytes <= this._maxBytes ) {
				break;
			}
			if( protectedFilePath is not null
				&& string.Equals( file.FullName, protectedFilePath, PwaPaths.PathComparison ) ) {
				continue;
			}

			long size = file.Length;
			AtomicFileStore.TryDelete( file.FullName );
			totalBytes = Math.Max( 0L, totalBytes - size );
		}
	}

	private bool IsDirectorySafe( bool createIfMissing )
	{
		try {
			if( PwaPaths.IsReparsePointOrSymlink( this._directory ) ) {
				return false;
			}

			if( !Directory.Exists( this._directory ) ) {
				if( !createIfMissing ) {
					return false;
				}

				Directory.CreateDirectory( this._directory );
				if( !OperatingSystem.IsWindows() ) {
					File.SetUnixFileMode(
						this._directory,
						UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute );
				}
			}

			return !PwaPaths.IsReparsePointOrSymlink( this._directory );
		} catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException ) {
			return false;
		}
	}

	private List<FileInfo> EnumerateSafeFiles()
	{
		List<FileInfo> result = [];
		try {
			foreach( string path in Directory.EnumerateFiles( this._directory, $"*{FileExtension}" ) ) {
				if( PwaPaths.IsReparsePointOrSymlink( path ) ) {
					continue;
				}

				try {
					FileInfo info = new( path );
					if( info.Exists && ( info.Attributes & FileAttributes.ReparsePoint ) == 0 ) {
						result.Add( info );
					}
				} catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException ) {
				}
			}
		} catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException ) {
		}

		return result;
	}

	private bool TryReadEvents( string filePath, out ImmutableArray<TelemetryEvent> events )
	{
		events = [];
		try {
			if( PwaPaths.IsReparsePointOrSymlink( filePath ) ) {
				return false;
			}

			byte[] bytes = File.ReadAllBytes( filePath );
			if( bytes.Length == 0 ) {
				return false;
			}

			TelemetryEvent[]? parsed = JsonSerializer.Deserialize<TelemetryEvent[]>( bytes, s_jsonOptions );
			if( parsed is null || parsed.Length == 0 ) {
				return false;
			}

			events = [ .. parsed ];
			return true;
		} catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException or JsonException or DecoderFallbackException ) {
			return false;
		}
	}

	private bool IsFileInsideOutbox( string filePath )
	{
		try {
			string normalizedDir = Path.TrimEndingDirectorySeparator( Path.GetFullPath( this._directory ) );
			string normalizedFile = Path.GetFullPath( filePath );
			string prefix = normalizedDir + Path.DirectorySeparatorChar;
			return normalizedFile.StartsWith( prefix, PwaPaths.PathComparison )
				&& !PwaPaths.IsReparsePointOrSymlink( normalizedFile );
		} catch {
			return false;
		}
	}

	private static int CompareOldestFirst( FileInfo left, FileInfo right )
	{
		int timeCmp = left.LastWriteTimeUtc.CompareTo( right.LastWriteTimeUtc );
		return timeCmp != 0 ? timeCmp : StringComparer.Ordinal.Compare( left.Name, right.Name );
	}
}