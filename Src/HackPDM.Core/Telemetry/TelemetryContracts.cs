using System.Collections.Immutable;

using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;

namespace HackPDM.Core.Telemetry;

public enum TelemetryMode
{
	Off = 0,
	CrashesOnly = 1,
	Errors = 2,
}

public enum LocalTelemetryPreference
{
	FollowServer = 0,
	CrashesOnly = 1,
	Off = 2,
}

public enum TelemetryEventLevel
{
	Error = 0,
	Critical = 1,
	Crash = 2,
}

/// <summary>Immutable, redacted telemetry rollup event payload sent to Odoo <c>hp.error.group.ingest_batch</c>.</summary>
public sealed record TelemetryEvent(
	string Fingerprint,
	TelemetryEventLevel Level,
	string Category,
	string ClientVersion,
	string? ExceptionType,
	string? Message,
	string? StackTrace,
	int Count,
	DateTimeOffset FirstSeenUtc,
	DateTimeOffset LastSeenUtc,
	string? CorrelationId,
	string? Rid,
	string? OsDescription,
	string? RuntimeDescription,
	ImmutableDictionary<string, string>? Context );

/// <summary>Result payload returned by Odoo <c>hp.error.group.ingest_batch</c>.</summary>
public readonly record struct TelemetryIngestResponse(
	int Accepted,
	int Dropped,
	bool Disabled,
	bool RateLimited,
	string Mode,
	ImmutableArray<int> GroupIds );

/// <summary>Progress report emitted during diagnostics bundle export and chunked upload.</summary>
public readonly record struct DiagnosticsUploadProgress(
	string Stage,
	long BytesSent,
	long TotalBytes,
	string? Message = null );

/// <summary>Completed diagnostics bundle upload summary returned by <c>hp.diagnostics.bundle.bundle_finish</c>.</summary>
public readonly record struct DiagnosticsUploadResult(
	int BundleId,
	long SizeBytes,
	string Sha256,
	string State,
	string FileName );

/// <summary>Point-in-time snapshot of telemetry policy, pending counts, and delivery health.</summary>
public readonly record struct TelemetryRuntimeSnapshot(
	TelemetryMode ServerMode,
	LocalTelemetryPreference LocalPreference,
	bool EnvDisabled,
	TelemetryMode EffectiveMode,
	bool IsAuthenticated,
	int PendingRollupCount,
	int PendingOutboxCount,
	long TotalAccepted,
	long TotalDropped,
	DateTimeOffset? LastFlushUtc,
	string? LastError,
	bool RateLimited,
	bool DiagnosticsUploadEnabled,
	int MaxBundleMb,
	int RetentionDays );

/// <summary>Low-level sink receiving error, critical, and crash notifications from <see cref="HackLogger"/>.</summary>
public interface ITelemetrySink
{
	void RecordLog( HackLogLevel level, string category, string message, Exception? exception, string? correlationId );
	void RecordCrash( string source, Exception? exception, string? clientVersion, string? context );
}

/// <summary>Transport abstraction for uploading error rollup batches to Odoo.</summary>
public interface ITelemetryTransport
{
	Task<Result<TelemetryIngestResponse>> SendBatchAsync(
		IReadOnlyList<TelemetryEvent> events,
		string? nodeName,
		CancellationToken cancellationToken = default );
}

/// <summary>Result returned by <c>hp.diagnostics.bundle.bundle_begin</c>.</summary>
internal readonly record struct BundleBeginResult( int BundleId, int ChunkSize );

/// <summary>Result returned by <c>hp.diagnostics.bundle.bundle_finish</c>.</summary>
internal readonly record struct BundleFinishResult(
	bool Ok,
	int BundleId,
	string? State,
	long Size,
	string? Sha256,
	string? Reason );

/// <summary>Narrow transport abstraction for chunked diagnostics bundle uploads.</summary>
internal interface IDiagnosticsBundleTransport
{
	Task<Result<BundleBeginResult>> BeginAsync(
		long size,
		string sha256,
		string fileName,
		string? nodeName,
		string? clientVersion,
		string? rid,
		string? osDescription,
		string? notes,
		string? errorGroupFingerprint,
		CancellationToken cancellationToken = default );

	Task<Result<long>> SendChunkAsync(
		int bundleId,
		long offset,
		ReadOnlyMemory<byte> data,
		CancellationToken cancellationToken = default );

	Task<Result<BundleFinishResult>> FinishAsync(
		int bundleId,
		CancellationToken cancellationToken = default );
}

/// <summary>Exports a redacted diagnostics ZIP bundle and uploads it to Odoo in verified chunks.</summary>
public interface IDiagnosticsBundleUploader
{
	Task<Result<DiagnosticsUploadResult>> ExportAndUploadAsync(
		string? notes = null,
		string? errorGroupFingerprint = null,
		DiagnosticsBundleOptions? bundleOptions = null,
		IProgress<DiagnosticsUploadProgress>? progress = null,
		CancellationToken cancellationToken = default );
}

/// <summary>Rollup telemetry collector, outbox manager, and policy-aware background uploader.</summary>
public interface IErrorTelemetryService : ITelemetrySink, IAsyncDisposable
{
	TelemetryRuntimeSnapshot GetSnapshot();
	void RefreshPolicy();
	void OnSessionAuthenticated();
	void OnSessionSignedOut();
	Task<bool> FlushAsync( CancellationToken cancellationToken = default );
}