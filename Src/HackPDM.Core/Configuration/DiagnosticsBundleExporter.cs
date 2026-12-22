using System.Globalization;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

using HackPDM.Core.Credentials;
using HackPDM.Core.Odoo;
using HackPDM.Core.Pdm;

namespace HackPDM.Core.Configuration;

/// <summary>Configuration options for exporting a redacted HackPDM diagnostics bundle.</summary>
public sealed record DiagnosticsBundleOptions
{
	public const long DefaultMaxFileBytes = 25L * 1024 * 1024;
	public const long DefaultMaxTotalBytes = 50L * 1024 * 1024;

	public string? LogDirectory { get; init; }
	public string? ConfigDirectory { get; init; }
	public bool FlushLogger { get; init; } = true;
	public long MaxFileBytes { get; init; } = DefaultMaxFileBytes;
	public long MaxTotalBytes { get; init; } = DefaultMaxTotalBytes;
	public IReadOnlyDictionary<string, string?>? RuntimeMetadata { get; init; }
}

/// <summary>Result summary produced by <see cref="DiagnosticsBundleExporter.ExportAsync"/>.</summary>
public readonly record struct DiagnosticsBundleResult(
	string ArchivePath,
	int LogFilesIncluded,
	int ConfigFilesIncluded,
	int SkippedFiles,
	long BytesWritten );

/// <summary>Creates atomic, secret-redacted ZIP bundles of logs, crash dumps, configuration JSON, and runtime summary.</summary>
public static class DiagnosticsBundleExporter
{
	private sealed class ArchiveBudget( long maxTotalBytes )
	{
		public long RemainingBytes { get; private set; } = maxTotalBytes;
		public int SkippedFiles { get; set; }

		public void Consume( long bytes ) => this.RemainingBytes = Math.Max( 0L, this.RemainingBytes - bytes );
	}

	private readonly record struct CandidateFile(
		string FullPath,
		string RelativePath,
		long Length,
		DateTime LastWriteTimeUtc );

	private static readonly string[] s_logExtensions = [ ".log", ".txt" ];
	private static readonly string[] s_configExtensions = [ ".json" ];
	private static readonly JsonWriterOptions s_jsonWriterOptions = new() { Indented = true };
	private static readonly string[] s_sensitiveMetadataTokens =
	[
		"password",
		"passwd",
		"pwd",
		"pass",
		"api_key",
		"apikey",
		"swdocmgr_key",
		"license_key",
		"secret",
		"token",
		"authorization",
		"cookie",
		"session_id",
		"credential",
	];

	/// <summary>Exports a redacted diagnostics ZIP archive atomically to <paramref name="destinationZipPath"/>.</summary>
	public static async Task<DiagnosticsBundleResult> ExportAsync(
		string destinationZipPath,
		DiagnosticsBundleOptions? options = null,
		CancellationToken token = default )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( destinationZipPath );
		token.ThrowIfCancellationRequested();

		DiagnosticsBundleOptions resolved = options ?? new DiagnosticsBundleOptions();
		ArgumentOutOfRangeException.ThrowIfNegativeOrZero( resolved.MaxFileBytes );
		ArgumentOutOfRangeException.ThrowIfNegativeOrZero( resolved.MaxTotalBytes );

		string logDirectory = string.IsNullOrWhiteSpace( resolved.LogDirectory )
			? HackLogger.LogDirectory
			: resolved.LogDirectory;
		string configDirectory = string.IsNullOrWhiteSpace( resolved.ConfigDirectory )
			? AppDataPaths.Config
			: resolved.ConfigDirectory;

		bool usingDefaultLogs = string.IsNullOrWhiteSpace( resolved.LogDirectory )
			|| PathsEqual( logDirectory, HackLogger.LogDirectory );
		if( resolved.FlushLogger && usingDefaultLogs ) {
			await HackLogger.FlushAsync( token ).ConfigureAwait( false );
		}

		string fullDestinationPath = Path.GetFullPath( destinationZipPath );
		AtomicFileStore.EnsureDirectory( fullDestinationPath );
		string parentDir = Path.GetDirectoryName( fullDestinationPath )!;
		string tempPath = Path.Combine(
			parentDir,
			$".{Path.GetFileName( fullDestinationPath )}.{Guid.NewGuid():N}.tmp" );

		int logCount = 0;
		int configCount = 0;
		ArchiveBudget budget = new( resolved.MaxTotalBytes );

		try {
			FileStream zipStream = new(
				tempPath,
				FileMode.CreateNew,
				FileAccess.Write,
				FileShare.None,
				bufferSize: 65536,
				options: FileOptions.Asynchronous );
			await using( zipStream.ConfigureAwait( false ) ) {
				using ZipArchive archive = new( zipStream, ZipArchiveMode.Create, leaveOpen: false );

				await WriteSummaryEntryAsync( archive, logDirectory, configDirectory, resolved, token ).ConfigureAwait( false );

				logCount = await ArchiveDirectoryFilesAsync(
					archive,
					logDirectory,
					"logs",
					s_logExtensions,
					newestFirst: true,
					resolved.MaxFileBytes,
					budget,
					token ).ConfigureAwait( false );

				configCount = await ArchiveDirectoryFilesAsync(
					archive,
					configDirectory,
					"config",
					s_configExtensions,
					newestFirst: false,
					resolved.MaxFileBytes,
					budget,
					token ).ConfigureAwait( false );
			}

			token.ThrowIfCancellationRequested();
			File.Move( tempPath, fullDestinationPath, overwrite: true );
			long bytesWritten = new FileInfo( fullDestinationPath ).Length;

			return new DiagnosticsBundleResult(
				fullDestinationPath,
				logCount,
				configCount,
				budget.SkippedFiles,
				bytesWritten );
		} catch {
			AtomicFileStore.TryDelete( tempPath );
			throw;
		}
	}

	private static async Task WriteSummaryEntryAsync(
		ZipArchive archive,
		string logDirectory,
		string configDirectory,
		DiagnosticsBundleOptions options,
		CancellationToken token )
	{
		byte[] summaryBytes = BuildSummaryJson( logDirectory, configDirectory, options );
		ZipArchiveEntry entry = archive.CreateEntry( "summary.json", CompressionLevel.Optimal );
		Stream entryStream = entry.Open();
		await using( entryStream.ConfigureAwait( false ) ) {
			await entryStream.WriteAsync( summaryBytes, token ).ConfigureAwait( false );
		}
	}

	private static byte[] BuildSummaryJson(
		string logDirectory,
		string configDirectory,
		DiagnosticsBundleOptions options )
	{
		OdooDefaults? odoo = OdooDefaults.Instance;
		HackDefaults? hack = HackDefaults.Instance;
		string defaultLockPath = Path.Combine(
			Path.TrimEndingDirectorySeparator( Path.GetFullPath( AppDataPaths.Data ) ),
			SingleInstanceGuard.LockFileName );

		using MemoryStream memory = new( 1024 );
		using( Utf8JsonWriter writer = new( memory, s_jsonWriterOptions ) ) {
			writer.WriteStartObject();
			writer.WriteString( "timestampUtc", DateTimeOffset.UtcNow.ToString( "O", CultureInfo.InvariantCulture ) );
			writer.WriteString( "clientVersion", ClientUpdate.CurrentText );
			writer.WriteString( "runtimeIdentifier", ClientUpdate.CurrentRuntimeIdentifier() );
			writer.WriteString( "frameworkDescription", RuntimeInformation.FrameworkDescription );
			writer.WriteString( "osDescription", RuntimeInformation.OSDescription.Trim() );
			writer.WriteString( "osArchitecture", RuntimeInformation.OSArchitecture.ToString() );
			writer.WriteString( "processArchitecture", RuntimeInformation.ProcessArchitecture.ToString() );
			writer.WriteString( "credentialStoreName", CrossPlatformCredentialManager.StoreName );
			writer.WriteBoolean( "credentialStoreDegraded", CrossPlatformCredentialManager.IsDegraded );
			writer.WriteString( "logDirectory", LogRedactor.Redact( HackLogger.LogDirectory ) );
			writer.WriteString( "exportedLogDirectory", LogRedactor.Redact( logDirectory ) );
			writer.WriteString( "configDirectory", LogRedactor.Redact( configDirectory ) );
			writer.WriteBoolean( "generalLoggingEnabled", HackLogger.IsGeneralLoggingEnabled );
			writer.WriteNumber( "recentErrorCount", HackLogger.RecentErrorCount );
			writer.WriteString( "singleInstanceLockPath", LogRedactor.Redact( defaultLockPath ) );

			writer.WriteStartObject( "odoo" );
			WriteNullableString( writer, "url", RedactOrNull( odoo?.OdooUrl ) );
			WriteNullableString( writer, "database", RedactOrNull( odoo?.OdooDb ) );
			WriteNullableString( writer, "user", RedactOrNull( odoo?.OdooUser ) );
			writer.WriteBoolean( "enforceSandboxIsolation", odoo?.EnforceSandboxIsolation ?? true );
			WriteNullableString( writer, "protocolVersion", RedactOrNull( odoo?.ProtocolVersion ) );
			WriteNullableBoolean( writer, "restrictTypes", odoo?.RestrictTypes );
			WriteNullableBoolean( writer, "restrictProperties", odoo?.RestrictProperties );
			writer.WriteEndObject();

			writer.WriteStartObject( "hack" );
			WriteNullableString( writer, "vaultPath", RedactOrNull( hack?.PwaPathAbsolute ) );
			writer.WriteEndObject();

			if( options.RuntimeMetadata is { Count: > 0 } metadata ) {
				writer.WriteStartObject( "runtimeMetadata" );
				foreach( KeyValuePair<string, string?> kv in metadata.OrderBy( static pair => pair.Key, StringComparer.Ordinal ) ) {
					if( string.IsNullOrWhiteSpace( kv.Key ) ) {
						continue;
					}
					string? safeValue = IsSensitiveMetadataKey( kv.Key )
						? "[REDACTED]"
						: RedactOrNull( kv.Value );
					WriteNullableString( writer, kv.Key, safeValue );
				}
				writer.WriteEndObject();
			}

			writer.WriteEndObject();
		}

		return memory.ToArray();
	}

	private static async Task<int> ArchiveDirectoryFilesAsync(
		ZipArchive archive,
		string directoryPath,
		string archivePrefix,
		string[] allowedExtensions,
		bool newestFirst,
		long maxFileBytes,
		ArchiveBudget budget,
		CancellationToken token )
	{
		if( !Directory.Exists( directoryPath ) || PwaPaths.IsReparsePointOrSymlink( directoryPath ) ) {
			return 0;
		}

		List<CandidateFile> candidates = CollectCandidateFiles( directoryPath, allowedExtensions, newestFirst, budget );
		int included = 0;

		foreach( CandidateFile candidate in candidates ) {
			token.ThrowIfCancellationRequested();

			if( candidate.Length > maxFileBytes || candidate.Length > budget.RemainingBytes ) {
				budget.SkippedFiles++;
				continue;
			}

			byte[]? redactedBytes = await TryReadRedactedBytesAsync( candidate.FullPath, token ).ConfigureAwait( false );
			if( redactedBytes is null ) {
				budget.SkippedFiles++;
				continue;
			}

			if( redactedBytes.Length > maxFileBytes || redactedBytes.Length > budget.RemainingBytes ) {
				budget.SkippedFiles++;
				continue;
			}

			ZipArchiveEntry entry = archive.CreateEntry(
				$"{archivePrefix}/{candidate.RelativePath}",
				CompressionLevel.Optimal );
			Stream entryStream = entry.Open();
			await using( entryStream.ConfigureAwait( false ) ) {
				await entryStream.WriteAsync( redactedBytes, token ).ConfigureAwait( false );
			}

			budget.Consume( redactedBytes.Length );
			included++;
		}

		return included;
	}

	private static List<CandidateFile> CollectCandidateFiles(
		string rootDirectory,
		string[] allowedExtensions,
		bool newestFirst,
		ArchiveBudget budget )
	{
		List<CandidateFile> candidates = [];
		string fullRoot = Path.GetFullPath( rootDirectory );
		Stack<string> pendingDirs = new();
		pendingDirs.Push( fullRoot );

		while( pendingDirs.Count > 0 ) {
			string currentDir = pendingDirs.Pop();

			try {
				foreach( string subDir in Directory.EnumerateDirectories( currentDir ) ) {
					if( PwaPaths.IsReparsePointOrSymlink( subDir ) ) {
						continue;
					}
					pendingDirs.Push( subDir );
				}

				foreach( string filePath in Directory.EnumerateFiles( currentDir ) ) {
					if( !HasAllowedExtension( filePath, allowedExtensions ) ) {
						continue;
					}

					if( PwaPaths.IsReparsePointOrSymlink( filePath ) ) {
						budget.SkippedFiles++;
						continue;
					}

					try {
						FileInfo info = new( filePath );
						string relativePath = Path.GetRelativePath( fullRoot, filePath ).Replace( '\\', '/' );
						candidates.Add( new CandidateFile( filePath, relativePath, info.Length, info.LastWriteTimeUtc ) );
					} catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException ) {
						budget.SkippedFiles++;
					}
				}
			} catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException ) {
				// Best-effort traversal: skip unreadable subdirectories without failing the bundle.
			}
		}

		candidates.Sort( newestFirst
			? static ( left, right ) =>
			{
				int timeCmp = right.LastWriteTimeUtc.CompareTo( left.LastWriteTimeUtc );
				return timeCmp != 0 ? timeCmp : StringComparer.Ordinal.Compare( left.RelativePath, right.RelativePath );
			}
			: static ( left, right ) => StringComparer.Ordinal.Compare( left.RelativePath, right.RelativePath ) );

		return candidates;
	}

	private static async Task<byte[]?> TryReadRedactedBytesAsync( string filePath, CancellationToken token )
	{
		try {
			FileStream stream = new(
				filePath,
				FileMode.Open,
				FileAccess.Read,
				FileShare.ReadWrite | FileShare.Delete,
				bufferSize: 16384,
				options: FileOptions.Asynchronous | FileOptions.SequentialScan );
			await using( stream.ConfigureAwait( false ) ) {
				using StreamReader reader = new( stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true );
				string raw = await reader.ReadToEndAsync( token ).ConfigureAwait( false );
				string redacted = LogRedactor.Redact( raw );
				return Encoding.UTF8.GetBytes( redacted );
			}
		} catch( OperationCanceledException ) when( token.IsCancellationRequested ) {
			throw;
		} catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException ) {
			return null;
		}
	}

	private static bool HasAllowedExtension( string filePath, string[] allowedExtensions )
	{
		string ext = Path.GetExtension( filePath );
		foreach( string allowed in allowedExtensions ) {
			if( string.Equals( ext, allowed, StringComparison.OrdinalIgnoreCase ) ) {
				return true;
			}
		}
		return false;
	}

	private static bool IsSensitiveMetadataKey( string key )
	{
		foreach( string token in s_sensitiveMetadataTokens ) {
			if( key.Contains( token, StringComparison.OrdinalIgnoreCase ) ) {
				return true;
			}
		}
		return false;
	}

	private static string? RedactOrNull( string? value )
		=> string.IsNullOrWhiteSpace( value ) ? null : LogRedactor.Redact( value );

	private static void WriteNullableString( Utf8JsonWriter writer, string propertyName, string? value )
	{
		if( value is null ) {
			writer.WriteNull( propertyName );
		} else {
			writer.WriteString( propertyName, value );
		}
	}

	private static void WriteNullableBoolean( Utf8JsonWriter writer, string propertyName, bool? value )
	{
		if( value is { } flag ) {
			writer.WriteBoolean( propertyName, flag );
		} else {
			writer.WriteNull( propertyName );
		}
	}

	private static bool PathsEqual( string left, string right )
	{
		string normalizedLeft = Path.TrimEndingDirectorySeparator( Path.GetFullPath( left ) );
		string normalizedRight = Path.TrimEndingDirectorySeparator( Path.GetFullPath( right ) );
		return string.Equals( normalizedLeft, normalizedRight, PwaPaths.PathComparison );
	}
}