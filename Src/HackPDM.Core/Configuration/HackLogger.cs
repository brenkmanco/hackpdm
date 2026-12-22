using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;

using HackPDM.Core.Telemetry;

namespace HackPDM.Core.Configuration;

public enum HackLogLevel
{
	Trace = 0,
	Debug = 1,
	Information = 2,
	Warning = 3,
	Error = 4,
	Critical = 5,
	None = 6,
}

/// <summary>Redacts secrets and large base64 payloads from log text.</summary>
public static partial class LogRedactor
{
	public const int Base64RedactionThreshold = 256;

	[GeneratedRegex(
		@"(?<prefix>[""']?(?:password|passwd|pass|pwd|odoo_?pass|admin_passwd|api_?key|secret|token|authorization|cookie|session_?id|swdocmgr_key|sw_?license_?key)[""']?\s*[:=]\s*)(?:""(?<qval>(?:\\.|[^""\\])*)""|'(?<sval>(?:\\.|[^'\\])*)'|(?<uval>[^\s,;\]\}""']+))",
		RegexOptions.IgnoreCase | RegexOptions.CultureInvariant )]
	private static partial Regex SecretFieldRegex();

	[GeneratedRegex(
		@"(?<prefix>\b(?:Bearer|Basic)\s+)[A-Za-z0-9\-._~+/]+=*",
		RegexOptions.IgnoreCase | RegexOptions.CultureInvariant )]
	private static partial Regex AuthHeaderRegex();

	[GeneratedRegex(
		@"://[^/\s:@]+:[^/\s@]+@",
		RegexOptions.CultureInvariant )]
	private static partial Regex UrlCredentialsRegex();

	[GeneratedRegex(
		@"(?:[A-Za-z0-9+/\-_]{256,}|(?:[A-Za-z0-9+/\-_]{64,}\r?\n)+[A-Za-z0-9+/\-_]+)={0,2}",
		RegexOptions.CultureInvariant )]
	private static partial Regex LargeBase64Regex();

	public static string Redact( string? input )
	{
		if( string.IsNullOrEmpty( input ) )
			return string.Empty;

		string result = UrlCredentialsRegex().Replace( input, "://[REDACTED]@" );
		result = AuthHeaderRegex().Replace( result, "${prefix}[REDACTED]" );
		result = SecretFieldRegex().Replace( result, static m =>
		{
			string prefix = m.Groups[ "prefix" ].Value;
			if( m.Groups[ "qval" ].Success )
				return $"{prefix}\"[REDACTED]\"";
			if( m.Groups[ "sval" ].Success )
				return $"{prefix}'[REDACTED]'";
			return $"{prefix}[REDACTED]";
		} );
		return result.Length >= Base64RedactionThreshold
			? LargeBase64Regex().Replace( result, static m =>
				m.Length >= Base64RedactionThreshold ? $"[REDACTED_BASE64:{m.Length}chars]" : m.Value )
			: result;
	}
}

/// <summary>Thread-safe rolling-file logger with secret redaction and crash dumps.</summary>
public static class HackLogger
{
	public const long DefaultMaxFileBytes = 10L * 1024 * 1024;
	public const int DefaultMaxRetainedFiles = 10;
	public const int DefaultChannelCapacity = 8_192;
	public const string LogLevelEnvVar = "HACKPDM_LOG_LEVEL";

	private readonly record struct PendingLogEntry(
		long Epoch,
		DateTimeOffset TimestampUtc = default,
		HackLogLevel Level = HackLogLevel.None,
		string Category = "",
		string Message = "",
		Exception? Exception = null,
		string? CorrelationId = null,
		TaskCompletionSource? FlushBarrier = null );

	private const int MaxBatchLines = 64;
	private const long DroppedNoticeIntervalMs = 1000;

	private static readonly Lock s_gate = new();
	private static readonly Channel<PendingLogEntry> LogChannel = Channel.CreateBounded<PendingLogEntry>(
		new BoundedChannelOptions( DefaultChannelCapacity )
		{
			SingleReader = true,
			SingleWriter = false,
			AllowSynchronousContinuations = false,
			FullMode = BoundedChannelFullMode.Wait,
		} );
	private static readonly Task WriterTask = StartWriterLoop();
	private static TaskCompletionSource? s_testPauseTcs;
	private static ITelemetrySink? s_telemetrySink;
	private static string? _logDirectoryOverride;
	private static string? _cachedLogDir;
	private static int _cachedDayKey;
	private static string? _cachedBasePath;
	private static long _cachedFileBytes;
	private static long _maxFileBytes = DefaultMaxFileBytes;
	private static int _maxRetainedFiles = DefaultMaxRetainedFiles;
	private static long _configEpoch;
	private static int _recentErrorCount;
	private static long _droppedEntryCount;
	private static long _pendingDroppedCount;
	private static bool _prunedOnStart;

	public static HackLogLevel MinimumLevel { get; set; } = ResolveDefaultLevel();
	public static bool IsGeneralLoggingEnabled => MinimumLevel < HackLogLevel.Error;
	public static string LogDirectory => _logDirectoryOverride ?? Path.Combine( AppDataPaths.Data, "logs" );
	public static int RecentErrorCount => Volatile.Read( ref _recentErrorCount );
	public static long DroppedEntryCount => Volatile.Read( ref _droppedEntryCount );

	public static void SetTelemetrySink( ITelemetrySink? sink )
		=> Volatile.Write( ref s_telemetrySink, sink );

	public static void ApplyGeneralLoggingOptIn( bool enabled )
	{
		if( TryParseEnvLogLevel( out HackLogLevel envLevel ) ) {
			MinimumLevel = envLevel;
			return;
		}

		MinimumLevel = enabled ? HackLogLevel.Information : HackLogLevel.Error;
	}

	public static void Configure(
		string? logDirectory = null,
		HackLogLevel? minimumLevel = null,
		long maxFileBytes = DefaultMaxFileBytes,
		int maxRetainedFiles = DefaultMaxRetainedFiles )
	{
		lock( s_gate ) {
			ResetConfigLocked( logDirectory, Math.Max( 1024, maxFileBytes ), Math.Max( 1, maxRetainedFiles ), minimumLevel );
		}
	}

	public static void ResetToDefaults()
	{
		lock( s_gate ) {
			ResetConfigLocked( null, DefaultMaxFileBytes, DefaultMaxRetainedFiles, ResolveDefaultLevel() );
			Volatile.Write( ref _recentErrorCount, 0 );
			Interlocked.Exchange( ref _droppedEntryCount, 0 );
			Interlocked.Exchange( ref _pendingDroppedCount, 0 );
			Volatile.Write( ref s_telemetrySink, null );
		}
	}

	internal static IDisposable PauseWriterForTests()
	{
		TaskCompletionSource tcs = new( TaskCreationOptions.RunContinuationsAsynchronously );
		TaskCompletionSource? previous = Interlocked.Exchange( ref s_testPauseTcs, tcs );
		previous?.TrySetResult();
		return new WriterPauseScope( tcs );
	}

	private sealed class WriterPauseScope( TaskCompletionSource tcs ) : IDisposable
	{
		public void Dispose()
		{
			Interlocked.CompareExchange( ref s_testPauseTcs, null, tcs );
			tcs.TrySetResult();
		}
	}

	private static void ResetConfigLocked( string? logDirectory, long maxFileBytes, int maxRetainedFiles, HackLogLevel? minimumLevel )
	{
		_logDirectoryOverride = logDirectory;
		InvalidateFileCache();
		_maxFileBytes = maxFileBytes;
		_maxRetainedFiles = maxRetainedFiles;
		_prunedOnStart = false;
		Volatile.Write( ref _configEpoch, _configEpoch + 1 );
		if( minimumLevel is { } level )
			MinimumLevel = level;
	}

	private static void InvalidateFileCache()
	{
		_cachedLogDir = null;
		_cachedDayKey = 0;
		_cachedBasePath = null;
		_cachedFileBytes = 0;
	}

	public static Task FlushAsync( CancellationToken token = default )
	{
		long epoch = Volatile.Read( ref _configEpoch );
		TaskCompletionSource barrier = new( TaskCreationOptions.RunContinuationsAsynchronously );
		PendingLogEntry marker = new( epoch, FlushBarrier: barrier );
		if( LogChannel.Writer.TryWrite( marker ) ) {
			return token.CanBeCanceled ? barrier.Task.WaitAsync( token ) : barrier.Task;
		}
		return FlushSlowAsync( marker, barrier, token );
	}

	private static async Task FlushSlowAsync( PendingLogEntry marker, TaskCompletionSource barrier, CancellationToken token )
	{
		await LogChannel.Writer.WriteAsync( marker, token ).ConfigureAwait( false );
		if( token.CanBeCanceled ) {
			await barrier.Task.WaitAsync( token ).ConfigureAwait( false );
		} else {
			await barrier.Task.ConfigureAwait( false );
		}
	}

	public static void Debug( string category, string message, Exception? ex = null, string? correlationId = null )
		=> Write( HackLogLevel.Debug, category, message, ex, correlationId );

	public static void Info( string category, string message, Exception? ex = null, string? correlationId = null )
		=> Write( HackLogLevel.Information, category, message, ex, correlationId );

	public static void Warn( string category, string message, Exception? ex = null, string? correlationId = null )
		=> Write( HackLogLevel.Warning, category, message, ex, correlationId );

	public static void Error( string category, string message, Exception? ex = null, string? correlationId = null )
		=> Write( HackLogLevel.Error, category, message, ex, correlationId );

	public static void Critical( string category, string message, Exception? ex = null, string? correlationId = null )
		=> Write( HackLogLevel.Critical, category, message, ex, correlationId );

	public static void Write(
		HackLogLevel level,
		string category,
		string message,
		Exception? ex = null,
		string? correlationId = null )
	{
		if( level >= HackLogLevel.Error ) {
			Interlocked.Increment( ref _recentErrorCount );
		} else if( level < MinimumLevel || MinimumLevel == HackLogLevel.None ) {
			return;
		}

		PendingLogEntry entry = new(
			Volatile.Read( ref _configEpoch ),
			DateTimeOffset.UtcNow,
			level,
			category,
			message,
			ex,
			correlationId );
		if( !LogChannel.Writer.TryWrite( entry ) ) {
			Interlocked.Increment( ref _droppedEntryCount );
			Interlocked.Increment( ref _pendingDroppedCount );
		}

		if( level >= HackLogLevel.Error
			&& !string.Equals( category, ErrorTelemetryService.TelemetryCategory, StringComparison.OrdinalIgnoreCase )
			&& Volatile.Read( ref s_telemetrySink ) is { } sink ) {
			try {
				sink.RecordLog( level, category, message, ex, correlationId );
			} catch {
			}
		}
	}

	public static string? WriteCrashDump( string source, Exception? exception, string? appVersion = null, string? context = null )
	{
		DateTimeOffset now = DateTimeOffset.UtcNow;
		StringBuilder sb = new();
		sb.AppendLine( "=== HackPDM Crash Dump ===" );
		sb.AppendLine( $"TimestampUtc: {now:O}" );
		sb.AppendLine( $"Source: {LogRedactor.Redact( source )}" );
		AppendIf( sb, "ClientVersion", appVersion );
		sb.AppendLine( $"OS: {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})" );
		sb.AppendLine( $"Runtime: {RuntimeInformation.FrameworkDescription}" );
		AppendIf( sb, "Context", context, redact: true );
		sb.AppendLine( $"RecentErrorCount: {RecentErrorCount}" );
		sb.AppendLine();
		sb.AppendLine( "Exception:" );
		sb.AppendLine( FormatExceptionForCrashDump( exception ) );

		Interlocked.Increment( ref _recentErrorCount );
		string crashMessage = $"Unhandled exception: {exception?.Message ?? "unknown"}";
		string line;
		try {
			line = FormatLine( now, HackLogLevel.Critical, source, crashMessage, exception, null );
		} catch( Exception formatEx ) {
			PendingLogEntry fallbackEntry = new(
				Volatile.Read( ref _configEpoch ),
				now,
				HackLogLevel.Critical,
				source,
				crashMessage,
				exception );
			line = FormatFallbackLine( fallbackEntry, formatEx );
		}
		string criticalPayload = line + Environment.NewLine;
		long criticalPayloadBytes = Encoding.UTF8.GetByteCount( criticalPayload );

		string? writtenPath = null;
		lock( s_gate ) {
			AppendPayloadLocked( now, Volatile.Read( ref _configEpoch ), criticalPayload, criticalPayloadBytes );
			try {
				string dir = LogDirectory;
				Directory.CreateDirectory( dir );
				string path = Path.Combine( dir, $"crash-{now:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid().ToString( "N" )[ ..8 ]}.log" );
				File.WriteAllText( path, sb.ToString(), Encoding.UTF8 );
				PruneCrashDumps( dir );
				writtenPath = path;
			} catch {
				writtenPath = null;
			}
		}

		if( !string.Equals( source, ErrorTelemetryService.TelemetryCategory, StringComparison.OrdinalIgnoreCase )
			&& Volatile.Read( ref s_telemetrySink ) is { } sink ) {
			try {
				sink.RecordCrash( source, exception, appVersion, context );
			} catch {
			}
		}

		return writtenPath;
	}

	private static string FormatExceptionForCrashDump( Exception? exception )
	{
		if( exception is null ) {
			return "(none)";
		}
		try {
			return LogRedactor.Redact( exception.ToString() );
		} catch( Exception formatEx ) {
			return $"[Exception formatting failed: {formatEx.GetType().Name}]";
		}
	}

	public static string BuildDiagnosticSummary(
		string? clientVersion = null,
		string? odooUrl = null,
		string? odooDb = null,
		string? credentialStore = null )
	{
		StringBuilder sb = new();
		sb.AppendLine( "HackPDM Diagnostic Summary" );
		sb.AppendLine( $"Timestamp (UTC): {DateTimeOffset.UtcNow:O}" );
		AppendIf( sb, "Client Version", clientVersion );
		sb.AppendLine( $"OS: {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})" );
		sb.AppendLine( $"Runtime: {RuntimeInformation.FrameworkDescription}" );
		sb.AppendLine( $"Log Level: {MinimumLevel}" );
		sb.AppendLine( $"General Logging: {( IsGeneralLoggingEnabled ? "Enabled" : "Disabled (errors/crashes only)" )}" );
		sb.AppendLine( $"Logs Directory: {LogDirectory}" );
		sb.AppendLine( $"Session Errors Logged: {RecentErrorCount}" );
		long dropped = DroppedEntryCount;
		if( dropped > 0 ) {
			sb.AppendLine( $"Dropped Log Entries: {dropped}" );
		}
		AppendIf( sb, "Credential Store", credentialStore );
		AppendIf( sb, "Odoo URL", odooUrl, redact: true );
		AppendIf( sb, "Odoo DB", odooDb );
		return sb.ToString().TrimEnd();
	}

	private static void AppendIf( StringBuilder sb, string label, string? value, bool redact = false )
	{
		if( !string.IsNullOrWhiteSpace( value ) )
			sb.AppendLine( $"{label}: {( redact ? LogRedactor.Redact( value ) : value )}" );
	}

	internal static string FormatLine(
		DateTimeOffset timestampUtc,
		HackLogLevel level,
		string category,
		string message,
		Exception? ex,
		string? correlationId )
	{
		string header = FormatHeader( timestampUtc, level, category, message, correlationId );
		return ex is null
			? header
			: $"{header}{Environment.NewLine}  {LogRedactor.Redact( ex.ToString() ).Replace( "\n", "\n  " )}";
	}

	private static string FormatHeader(
		DateTimeOffset timestampUtc,
		HackLogLevel level,
		string category,
		string message,
		string? correlationId )
	{
		string safeCategory = string.IsNullOrWhiteSpace( category ) ? "General" : category;
		string safeMessage = LogRedactor.Redact( message );
		string corr = string.IsNullOrWhiteSpace( correlationId ) ? "-" : correlationId;
		return string.Create( CultureInfo.InvariantCulture,
			$"[{timestampUtc:yyyy-MM-ddTHH:mm:ss.fffZ}] [{LevelTag( level )}] [{safeCategory}] [{corr}] {safeMessage}" );
	}

	private static string FormatFallbackLine( PendingLogEntry entry, Exception formatEx )
	{
		string exType = formatEx.GetType().Name;
		try {
			string header = FormatHeader( entry.TimestampUtc, entry.Level, entry.Category, entry.Message, entry.CorrelationId );
			return $"{header}{Environment.NewLine}  [Exception formatting failed: {exType}]";
		} catch {
			return string.Create( CultureInfo.InvariantCulture,
				$"[{entry.TimestampUtc:yyyy-MM-ddTHH:mm:ss.fffZ}] [{LevelTag( entry.Level )}] [Logger] [-] [Log formatting failed: {exType}]" );
		}
	}

	private static string LevelTag( HackLogLevel level ) => level switch {
		HackLogLevel.Trace => "TRC",
		HackLogLevel.Debug => "DBG",
		HackLogLevel.Information => "INF",
		HackLogLevel.Warning => "WRN",
		HackLogLevel.Error => "ERR",
		HackLogLevel.Critical => "CRT",
		_ => "LOG",
	};

	private static Task StartWriterLoop()
		=> Task.Factory.StartNew(
			ProcessQueueAsync,
			CancellationToken.None,
			TaskCreationOptions.LongRunning,
			TaskScheduler.Default ).Unwrap();

	private static async Task ProcessQueueAsync()
	{
		ChannelReader<PendingLogEntry> reader = LogChannel.Reader;
		StringBuilder batch = new( 4096 );
		int batchLines = 0;
		long batchByteCount = 0;
		DateTimeOffset batchTimestamp = default;
		long batchEpoch = -1;
		long lastDropNoticeTick = 0;

		void FlushBatch()
		{
			if( batchLines == 0 ) {
				return;
			}
			string payload = batch.ToString();
			long payloadBytes = batchByteCount;
			batch.Clear();
			if( batch.Capacity > 64 * 1024 ) {
				batch.Capacity = 4096;
			}
			batchLines = 0;
			batchByteCount = 0;
			AppendPayloadSafe( batchTimestamp, batchEpoch, payload, payloadBytes );
		}

		void MaybeAppendDroppedNotice( bool force )
		{
			if( Volatile.Read( ref _pendingDroppedCount ) <= 0 ) {
				return;
			}
			long nowTick = Environment.TickCount64;
			if( !force && nowTick - lastDropNoticeTick < DroppedNoticeIntervalMs ) {
				return;
			}
			long dropped = Interlocked.Exchange( ref _pendingDroppedCount, 0 );
			if( dropped <= 0 ) {
				return;
			}
			lastDropNoticeTick = nowTick;
			DateTimeOffset noticeTime = DateTimeOffset.UtcNow;
			long totalDropped = Volatile.Read( ref _droppedEntryCount );
			string noticeLine = FormatLine(
				noticeTime,
				HackLogLevel.Warning,
				nameof( HackLogger ),
				$"Log queue full (capacity {DefaultChannelCapacity}); dropped {dropped} log entries (total dropped: {totalDropped}).",
				null,
				null );
			string noticePayload = noticeLine + Environment.NewLine;
			AppendPayloadSafe(
				noticeTime,
				Volatile.Read( ref _configEpoch ),
				noticePayload,
				Encoding.UTF8.GetByteCount( noticePayload ) );
		}

		while( await reader.WaitToReadAsync().ConfigureAwait( false ) ) {
			if( Volatile.Read( ref s_testPauseTcs ) is { } pause ) {
				await pause.Task.ConfigureAwait( false );
			}
			while( reader.TryRead( out PendingLogEntry entry ) ) {
				if( entry.FlushBarrier is { } barrier ) {
					try {
						FlushBatch();
						MaybeAppendDroppedNotice( force: true );
					} finally {
						barrier.TrySetResult();
					}
					continue;
				}
				if( entry.Epoch != Volatile.Read( ref _configEpoch ) ) {
					continue;
				}

				try {
					string line;
					try {
						line = FormatLine( entry.TimestampUtc, entry.Level, entry.Category, entry.Message, entry.Exception, entry.CorrelationId );
					} catch( Exception formatEx ) {
						line = FormatFallbackLine( entry, formatEx );
					}
					int lineBytes = Encoding.UTF8.GetByteCount( line ) + Encoding.UTF8.GetByteCount( Environment.NewLine );

					if( batchLines > 0
						&& ( batchEpoch != entry.Epoch
							|| DayKey( batchTimestamp ) != DayKey( entry.TimestampUtc )
							|| batchLines >= MaxBatchLines
							|| ( _cachedFileBytes + batchByteCount + lineBytes > Volatile.Read( ref _maxFileBytes ) && batchByteCount > 0 ) ) ) {
						FlushBatch();
						MaybeAppendDroppedNotice( force: false );
					}

					if( batchLines == 0 ) {
						batchTimestamp = entry.TimestampUtc;
						batchEpoch = entry.Epoch;
					}
					batch.Append( line ).AppendLine();
					batchLines++;
					batchByteCount += lineBytes;
				} catch {
					batch.Clear();
					batchLines = 0;
					batchByteCount = 0;
				}

				if( Volatile.Read( ref s_testPauseTcs ) is { } midPause ) {
					await midPause.Task.ConfigureAwait( false );
				}
			}
			FlushBatch();
			MaybeAppendDroppedNotice( force: true );
		}
	}

	private static void AppendPayloadSafe( DateTimeOffset nowUtc, long epoch, string payload, long payloadBytes )
	{
		lock( s_gate ) {
			AppendPayloadLocked( nowUtc, epoch, payload, payloadBytes );
		}
	}

	private static void AppendPayloadLocked( DateTimeOffset nowUtc, long epoch, string payload, long payloadBytes )
	{
		if( epoch != Volatile.Read( ref _configEpoch ) ) {
			return;
		}
		try {
			string dir = LogDirectory;
			bool dirChanged = !string.Equals( _cachedLogDir, dir, StringComparison.Ordinal );
			if( dirChanged ) {
				Directory.CreateDirectory( dir );
				InvalidateFileCache();
				_cachedLogDir = dir;
			}
			bool needsPrune = false;
			if( !_prunedOnStart ) {
				_prunedOnStart = true;
				needsPrune = true;
			}

			int dayKey = DayKey( nowUtc );
			if( _cachedDayKey != dayKey || _cachedBasePath is null ) {
				_cachedDayKey = dayKey;
				_cachedBasePath = Path.Combine( dir, $"hackpdm-{nowUtc:yyyyMMdd}.log" );
				FileInfo info = new( _cachedBasePath );
				_cachedFileBytes = info.Exists ? info.Length : 0;
				if( !info.Exists ) {
					needsPrune = true;
				}
			}

			if( _cachedFileBytes >= _maxFileBytes && TryRotateLogFile( dir, _cachedBasePath ) ) {
				_cachedFileBytes = 0;
				needsPrune = true;
			}

			File.AppendAllText( _cachedBasePath, payload, Encoding.UTF8 );
			_cachedFileBytes += payloadBytes;

			if( needsPrune ) {
				PruneOldLogs( dir );
			}
		} catch {
			InvalidateFileCache();
		}
	}

	private static bool TryRotateLogFile( string dir, string basePath )
	{
		string stem = Path.GetFileNameWithoutExtension( basePath );
		int suffix = 1;
		for( int attempt = 0; attempt < 16; attempt++ )
		{
			string rotated;
			do
			{
				rotated = Path.Combine( dir, $"{stem}.{suffix++}.log" );
			}
			while( File.Exists( rotated ) );

			try
			{
				File.Move( basePath, rotated );
				return true;
			}
			catch( IOException ) when( File.Exists( rotated ) )
			{
				// Another writer/process claimed that suffix; try the next one.
			}
			catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException )
			{
				return false;
			}
		}
		return false;
	}

	private static int DayKey( DateTimeOffset ts ) => ( ts.Year * 10000 ) + ( ts.Month * 100 ) + ts.Day;

	private static void PruneOldLogs( string dir )
		=> PruneFiles( new DirectoryInfo( dir )
			.GetFiles( "hackpdm-*.log" )
			.OrderByDescending( static f => f.LastWriteTimeUtc )
			.ThenByDescending( static f => ParseLogSortKey( f.Name ) )
			.ThenByDescending( static f => f.Name, StringComparer.Ordinal ) );

	private static void PruneCrashDumps( string dir )
		=> PruneFiles( new DirectoryInfo( dir )
			.GetFiles( "crash-*.log" )
			.OrderByDescending( static f => f.LastWriteTimeUtc )
			.ThenByDescending( static f => f.Name, StringComparer.Ordinal ) );

	private static void PruneFiles( IEnumerable<FileInfo> orderedFiles )
	{
		foreach( FileInfo file in orderedFiles.Skip( _maxRetainedFiles ) )
			AtomicFileStore.TryDelete( file.FullName );
	}

	private static (int DateKey, int Rotation) ParseLogSortKey( string fileName )
	{
		const string prefix = "hackpdm-";
		const string ext = ".log";
		if( !fileName.StartsWith( prefix, StringComparison.Ordinal ) || !fileName.EndsWith( ext, StringComparison.Ordinal ) )
			return (0, 0);

		ReadOnlySpan<char> stem = fileName.AsSpan( prefix.Length, fileName.Length - prefix.Length - ext.Length );
		int dot = stem.IndexOf( '.' );
		if( dot < 0 )
			return int.TryParse( stem, NumberStyles.None, CultureInfo.InvariantCulture, out int day ) ? (day, int.MaxValue) : (0, 0);

		ReadOnlySpan<char> dayPart = stem[ ..dot ];
		ReadOnlySpan<char> rotPart = stem[ ( dot + 1 ).. ];
		if( int.TryParse( dayPart, NumberStyles.None, CultureInfo.InvariantCulture, out int d )
			&& int.TryParse( rotPart, NumberStyles.None, CultureInfo.InvariantCulture, out int r ) )
			return (d, r);
		return (0, 0);
	}

	private static bool TryParseEnvLogLevel( out HackLogLevel parsed )
	{
		if( Environment.GetEnvironmentVariable( LogLevelEnvVar ) is { Length: > 0 } env
			&& Enum.TryParse( env.Trim(), ignoreCase: true, out parsed )
			&& Enum.IsDefined( parsed ) ) {
			return true;
		}
		parsed = HackLogLevel.Error;
		return false;
	}

	private static HackLogLevel ResolveDefaultLevel()
		=> TryParseEnvLogLevel( out HackLogLevel parsed ) ? parsed : HackLogLevel.Error;
}