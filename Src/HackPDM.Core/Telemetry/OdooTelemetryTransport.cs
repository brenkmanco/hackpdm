using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;

using HackPDM.Core.Odoo;

namespace HackPDM.Core.Telemetry;

/// <summary>Odoo JSON-RPC transport for <c>hp.error.group.ingest_batch</c>.</summary>
public sealed class OdooTelemetryTransport : ITelemetryTransport
{
	public const string ErrorGroupModel = "hp.error.group";
	public const string IngestBatchMethod = "ingest_batch";

	public Task<Result<TelemetryIngestResponse>> SendBatchAsync(
		IReadOnlyList<TelemetryEvent> events,
		string? nodeName,
		CancellationToken cancellationToken = default )
	{
		ArgumentNullException.ThrowIfNull( events );
		if( events.Count == 0 ) {
			return Task.FromResult( Result<TelemetryIngestResponse>.Success(
				new TelemetryIngestResponse( 0, 0, false, false, TelemetryPolicy.ServerModeOff, [] ) ) );
		}

		List<Dictionary<string, object?>> payload = new( events.Count );
		foreach( TelemetryEvent ev in events ) {
			payload.Add( ToRpcDictionary( ev ) );
		}

		object nodeArg = string.IsNullOrWhiteSpace( nodeName ) ? false : nodeName.Trim();
		return OdooRpc.ExecuteAndParseAsync(
			ErrorGroupModel,
			IngestBatchMethod,
			[ payload, nodeArg ],
			ParseIngestResponse,
			OdooRpc.LongTimeout,
			cancellationToken );
	}

	internal static Dictionary<string, object?> ToRpcDictionary( TelemetryEvent ev )
	{
		Dictionary<string, object?> dict = new( 15, StringComparer.Ordinal )
		{
			[ "fingerprint" ] = ev.Fingerprint,
			[ "level" ] = TelemetryPolicy.ToServerString( ev.Level ),
			[ "category" ] = ev.Category,
			[ "client_version" ] = ev.ClientVersion,
			[ "count" ] = Math.Clamp( ev.Count, 1, TelemetrySanitizer.MaxCount ),
			[ "first_seen_utc" ] = ev.FirstSeenUtc.ToUniversalTime().ToString( "O", CultureInfo.InvariantCulture ),
			[ "last_seen_utc" ] = ev.LastSeenUtc.ToUniversalTime().ToString( "O", CultureInfo.InvariantCulture ),
		};

		if( !string.IsNullOrWhiteSpace( ev.ExceptionType ) ) {
			dict[ "exception_type" ] = ev.ExceptionType;
		}
		if( !string.IsNullOrWhiteSpace( ev.Message ) ) {
			dict[ "message" ] = ev.Message;
		}
		if( !string.IsNullOrWhiteSpace( ev.StackTrace ) ) {
			dict[ "stack_trace" ] = ev.StackTrace;
		}
		if( !string.IsNullOrWhiteSpace( ev.CorrelationId ) ) {
			dict[ "correlation_id" ] = ev.CorrelationId;
		}
		if( !string.IsNullOrWhiteSpace( ev.Rid ) ) {
			dict[ "rid" ] = ev.Rid;
		}
		if( !string.IsNullOrWhiteSpace( ev.OsDescription ) ) {
			dict[ "os_description" ] = ev.OsDescription;
		}
		if( !string.IsNullOrWhiteSpace( ev.RuntimeDescription ) ) {
			dict[ "runtime_description" ] = ev.RuntimeDescription;
		}
		if( ev.Context is { Count: > 0 } ctx ) {
			Dictionary<string, object?> ctxDict = new( ctx.Count, StringComparer.Ordinal );
			foreach( KeyValuePair<string, string> pair in ctx ) {
				ctxDict[ pair.Key ] = pair.Value;
			}
			dict[ "context" ] = ctxDict;
		}

		return dict;
	}

	internal static Result<TelemetryIngestResponse> ParseIngestResponse( JsonElement element )
	{
		if( element.ValueKind != JsonValueKind.Object ) {
			return Result<TelemetryIngestResponse>.Fail( "unexpected ingest_batch response shape" );
		}

		int accepted = ReadInt( element, "accepted" );
		int dropped = ReadInt( element, "dropped" );
		bool disabled = ReadBool( element, "disabled" );
		bool rateLimited = ReadBool( element, "rate_limited" );
		string mode = element.TryGetProperty( "mode", out JsonElement modeEl ) && modeEl.ValueKind == JsonValueKind.String
			? modeEl.GetString() ?? TelemetryPolicy.ServerModeOff
			: TelemetryPolicy.ServerModeOff;

		ImmutableArray<int>.Builder ids = ImmutableArray.CreateBuilder<int>();
		if( element.TryGetProperty( "group_ids", out JsonElement groupIdsEl ) && groupIdsEl.ValueKind == JsonValueKind.Array ) {
			foreach( JsonElement item in groupIdsEl.EnumerateArray() ) {
				if( item.ValueKind == JsonValueKind.Number && item.TryGetInt32( out int id ) ) {
					ids.Add( id );
				}
			}
		}

		return Result<TelemetryIngestResponse>.Success(
			new TelemetryIngestResponse( accepted, dropped, disabled, rateLimited, mode, ids.ToImmutable() ) );
	}

	private static int ReadInt( JsonElement obj, string name )
		=> obj.TryGetProperty( name, out JsonElement el ) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32( out int val )
			? val
			: 0;

	private static bool ReadBool( JsonElement obj, string name )
		=> obj.TryGetProperty( name, out JsonElement el ) && el.ValueKind == JsonValueKind.True;
}

/// <summary>Odoo JSON-RPC transport for chunked <c>hp.diagnostics.bundle</c> uploads.</summary>
internal sealed class OdooDiagnosticsBundleTransport : IDiagnosticsBundleTransport
{
	public const string BundleModel = "hp.diagnostics.bundle";
	public const string BeginMethod = "bundle_begin";
	public const string ChunkMethod = "bundle_chunk";
	public const string FinishMethod = "bundle_finish";

	public Task<Result<BundleBeginResult>> BeginAsync(
		long size,
		string sha256,
		string fileName,
		string? nodeName,
		string? clientVersion,
		string? rid,
		string? osDescription,
		string? notes,
		string? errorGroupFingerprint,
		CancellationToken cancellationToken = default )
	{
		object[] args =
		[
			size,
			sha256,
			fileName,
			OptionalRpcString( nodeName ),
			OptionalRpcString( clientVersion ),
			OptionalRpcString( rid ),
			OptionalRpcString( osDescription ),
			OptionalRpcString( notes ),
			OptionalRpcString( errorGroupFingerprint ),
		];

		return OdooRpc.ExecuteAndParseAsync(
			BundleModel,
			BeginMethod,
			args,
			ParseBeginResponse,
			OdooRpc.LongTimeout,
			cancellationToken );
	}

	public Task<Result<long>> SendChunkAsync(
		int bundleId,
		long offset,
		ReadOnlyMemory<byte> data,
		CancellationToken cancellationToken = default )
	{
		return OdooRpc.ExecuteAndParseAsync(
			BundleModel,
			ChunkMethod,
			[ bundleId, offset, data ],
			ParseChunkResponse,
			OdooRpc.BulkTimeout,
			cancellationToken );
	}

	public Task<Result<BundleFinishResult>> FinishAsync(
		int bundleId,
		CancellationToken cancellationToken = default )
	{
		return OdooRpc.ExecuteAndParseAsync(
			BundleModel,
			FinishMethod,
			[ bundleId ],
			ParseFinishResponse,
			OdooRpc.BulkTimeout,
			cancellationToken );
	}

	private static object OptionalRpcString( string? value )
		=> string.IsNullOrWhiteSpace( value ) ? false : value.Trim();

	internal static Result<BundleBeginResult> ParseBeginResponse( JsonElement element )
	{
		if( element.ValueKind != JsonValueKind.Object ) {
			return Result<BundleBeginResult>.Fail( "unexpected bundle_begin response shape" );
		}

		int id = element.TryGetProperty( "id", out JsonElement idEl ) && idEl.ValueKind == JsonValueKind.Number && idEl.TryGetInt32( out int parsedId )
			? parsedId
			: 0;
		if( id <= 0 ) {
			return Result<BundleBeginResult>.Fail( "bundle_begin did not return a valid bundle id" );
		}

		int chunkSize = element.TryGetProperty( "chunk_size", out JsonElement chunkEl ) && chunkEl.ValueKind == JsonValueKind.Number && chunkEl.TryGetInt32( out int parsedChunk ) && parsedChunk > 0
			? parsedChunk
			: DiagnosticsBundleUploader.DefaultChunkBytes;

		return Result<BundleBeginResult>.Success( new BundleBeginResult( id, chunkSize ) );
	}

	internal static Result<long> ParseChunkResponse( JsonElement element )
	{
		if( element.ValueKind == JsonValueKind.Number && element.TryGetInt64( out long received ) ) {
			return Result<long>.Success( received );
		}

		return Result<long>.Fail( "unexpected bundle_chunk response shape" );
	}

	internal static Result<BundleFinishResult> ParseFinishResponse( JsonElement element )
	{
		if( element.ValueKind != JsonValueKind.Object ) {
			return Result<BundleFinishResult>.Fail( "unexpected bundle_finish response shape" );
		}

		bool ok = element.TryGetProperty( "ok", out JsonElement okEl ) && okEl.ValueKind == JsonValueKind.True;
		int id = element.TryGetProperty( "id", out JsonElement idEl ) && idEl.ValueKind == JsonValueKind.Number && idEl.TryGetInt32( out int parsedId )
			? parsedId
			: 0;
		string? state = element.TryGetProperty( "state", out JsonElement stateEl ) && stateEl.ValueKind == JsonValueKind.String
			? stateEl.GetString()
			: null;
		long size = element.TryGetProperty( "size", out JsonElement sizeEl ) && sizeEl.ValueKind == JsonValueKind.Number && sizeEl.TryGetInt64( out long parsedSize )
			? parsedSize
			: 0;
		string? sha256 = element.TryGetProperty( "sha256", out JsonElement shaEl ) && shaEl.ValueKind == JsonValueKind.String
			? shaEl.GetString()
			: null;
		string? reason = element.TryGetProperty( "reason", out JsonElement reasonEl ) && reasonEl.ValueKind == JsonValueKind.String
			? reasonEl.GetString()
			: null;

		return Result<BundleFinishResult>.Success( new BundleFinishResult( ok, id, state, size, sha256, reason ) );
	}
}