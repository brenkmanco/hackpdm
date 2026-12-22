using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Text.Json;

using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;

namespace HackPDM.Core.Telemetry;

/// <summary>
/// Thread-safe error/crash rollup sink with crash-safe disk outbox, recursion prevention,
/// policy gating, operation-lock deferral, exponential backoff, and owned background flush loop.
/// </summary>
public sealed class ErrorTelemetryService : IErrorTelemetryService
{
	public const string TelemetryCategory = "Telemetry";
	public const int MaxRollupGroups = 256;
	public static readonly TimeSpan DefaultFlushInterval = TimeSpan.FromSeconds( 30 );
	public static readonly TimeSpan DefaultBaseBackoff = TimeSpan.FromSeconds( 15 );
	private static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes( 10 );

	private static readonly AsyncLocal<bool> s_inTelemetryCall = new();

	private readonly Lock _gate = new();
	private readonly SemaphoreSlim _flushGate = new( 1, 1 );
	private readonly Dictionary<(string Fingerprint, string ClientVersion), TelemetryEvent> _rollups = [];
	private readonly ITelemetryTransport _transport;
	private readonly TelemetryOutboxStore _outbox;
	private readonly IPdmOperationLock? _operationLock;
	private readonly Func<TelemetryMode> _serverModeProvider;
	private readonly Func<LocalTelemetryPreference> _localPreferenceProvider;
	private readonly Func<bool> _envDisabledProvider;
	private readonly Func<bool> _isAuthenticatedProvider;
	private readonly Func<string?> _nodeNameProvider;
	private readonly Func<string> _clientVersionProvider;
	private readonly Func<bool> _diagnosticsUploadEnabledProvider;
	private readonly Func<int> _maxBundleMbProvider;
	private readonly Func<int> _retentionDaysProvider;
	private readonly Func<string?> _vaultPathProvider;
	private readonly TimeProvider _timeProvider;
	private readonly TimeSpan _flushInterval;
	private readonly TimeSpan _baseBackoff;

	private TelemetryMode _serverMode = TelemetryMode.Off;
	private LocalTelemetryPreference _localPreference = LocalTelemetryPreference.FollowServer;
	private bool _envDisabled;
	private TelemetryMode _effectiveMode = TelemetryMode.Off;
	private bool _isAuthenticated;
	private long _totalAccepted;
	private long _totalDropped;
	private DateTimeOffset? _lastFlushUtc;
	private string? _lastError;
	private bool _rateLimited;
	private int _consecutiveFailures;
	private DateTimeOffset _nextAttemptUtc = DateTimeOffset.MinValue;
	private bool _disposed;

	private CancellationTokenSource? _loopCts;
	private Task? _loopTask;

	public ErrorTelemetryService(
		ITelemetryTransport? transport = null,
		TelemetryOutboxStore? outbox = null,
		IPdmOperationLock? operationLock = null,
		Func<TelemetryMode>? serverModeProvider = null,
		Func<LocalTelemetryPreference>? localPreferenceProvider = null,
		Func<bool>? envDisabledProvider = null,
		Func<bool>? isAuthenticatedProvider = null,
		Func<string?>? nodeNameProvider = null,
		Func<string>? clientVersionProvider = null,
		Func<bool>? diagnosticsUploadEnabledProvider = null,
		Func<int>? maxBundleMbProvider = null,
		Func<int>? retentionDaysProvider = null,
		Func<string?>? vaultPathProvider = null,
		TimeProvider? timeProvider = null,
		TimeSpan? flushInterval = null,
		TimeSpan? baseBackoff = null )
	{
		this._transport = transport ?? new OdooTelemetryTransport();
		this._outbox = outbox ?? new TelemetryOutboxStore();
		this._operationLock = operationLock;
		this._serverModeProvider = serverModeProvider
			?? ( static () => TelemetryPolicy.ParseServerMode( OdooDefaults.Instance?.ClientTelemetryMode ) );
		this._localPreferenceProvider = localPreferenceProvider
			?? ( static () => HackDefaults.Instance?.TelemetryPreference ?? LocalTelemetryPreference.FollowServer );
		this._envDisabledProvider = envDisabledProvider
			?? ( static () => TelemetryPolicy.IsEnvDisabled( Environment.GetEnvironmentVariable( TelemetryPolicy.TelemetryEnvVar ) ) );
		this._isAuthenticatedProvider = isAuthenticatedProvider
			?? ( static () => ( OdooDefaults.Instance?.OdooId ?? 0 ) > 0 );
		this._nodeNameProvider = nodeNameProvider
			?? ( static () => OdooDefaults.Instance?.MyNode?.name );
		this._clientVersionProvider = clientVersionProvider
			?? ( static () => ClientUpdate.CurrentText );
		this._diagnosticsUploadEnabledProvider = diagnosticsUploadEnabledProvider
			?? ( static () => OdooDefaults.Instance?.ClientDiagnosticsUploadEnabled ?? false );
		this._maxBundleMbProvider = maxBundleMbProvider
			?? ( static () => TelemetryPolicy.ClampMaxBundleMb( OdooDefaults.Instance?.TelemetryMaxBundleMb ) );
		this._retentionDaysProvider = retentionDaysProvider
			?? ( static () => TelemetryPolicy.ClampRetentionDays( OdooDefaults.Instance?.TelemetryRetentionDays ) );
		this._vaultPathProvider = vaultPathProvider
			?? ( static () => HackDefaults.Instance?.PwaPathAbsolute );
		this._timeProvider = timeProvider ?? TimeProvider.System;
		this._flushInterval = flushInterval is { } fi && fi > TimeSpan.Zero ? fi : DefaultFlushInterval;
		this._baseBackoff = baseBackoff is { } bb && bb >= TimeSpan.Zero ? bb : DefaultBaseBackoff;

		this.RefreshPolicy();
	}

	public TelemetryRuntimeSnapshot GetSnapshot()
	{
		int outboxCount = this._outbox.GetPendingEventCount();
		bool diagnosticsEnabled = this._diagnosticsUploadEnabledProvider();
		int maxBundleMb = TelemetryPolicy.ClampMaxBundleMb( this._maxBundleMbProvider() );
		int retentionDays = TelemetryPolicy.ClampRetentionDays( this._retentionDaysProvider() );

		lock( this._gate ) {
			return new TelemetryRuntimeSnapshot(
				this._serverMode,
				this._localPreference,
				this._envDisabled,
				this._effectiveMode,
				this._isAuthenticated,
				this._rollups.Count,
				outboxCount,
				this._totalAccepted,
				this._totalDropped,
				this._lastFlushUtc,
				this._lastError,
				this._rateLimited,
				diagnosticsEnabled,
				maxBundleMb,
				retentionDays );
		}
	}

	public void RefreshPolicy()
		=> this.RefreshPolicyCore( isAuthenticatedOverride: null );

	public void OnSessionAuthenticated()
	{
		this.RefreshPolicyCore( isAuthenticatedOverride: true );

		bool startLoop;
		lock( this._gate ) {
			this._consecutiveFailures = 0;
			this._nextAttemptUtc = DateTimeOffset.MinValue;
			this._rateLimited = false;
			startLoop = !this._disposed && this._loopCts is null;
		}

		if( startLoop ) {
			this.StartBackgroundLoop();
		}
	}

	private void RefreshPolicyCore( bool? isAuthenticatedOverride )
	{
		TelemetryMode serverMode = this._serverModeProvider();
		LocalTelemetryPreference localPref = this._localPreferenceProvider();
		bool envDisabled = this._envDisabledProvider();
		bool isAuth = isAuthenticatedOverride ?? this._isAuthenticatedProvider();
		TelemetryMode effectiveMode = TelemetryPolicy.ResolveEffectiveMode( serverMode, localPref, envDisabled );

		bool shouldClearAll = false;
		lock( this._gate ) {
			this._serverMode = serverMode;
			this._localPreference = localPref;
			this._envDisabled = envDisabled;
			this._effectiveMode = effectiveMode;
			this._isAuthenticated = isAuth;

			if( envDisabled || localPref == LocalTelemetryPreference.Off || ( isAuth && serverMode == TelemetryMode.Off ) ) {
				this._rollups.Clear();
				shouldClearAll = true;
			} else if( effectiveMode == TelemetryMode.CrashesOnly ) {
				this.PruneNonCrashRollupsLocked();
			}
		}

		if( shouldClearAll ) {
			this._outbox.ClearAll();
		}
	}

	public void OnSessionSignedOut()
	{
		bool shouldClear = false;
		lock( this._gate ) {
			this._isAuthenticated = false;
			this._serverMode = TelemetryMode.Off;
			this._effectiveMode = TelemetryMode.Off;
			this._rollups.Clear();
			shouldClear = true;
		}

		if( shouldClear ) {
			this._outbox.ClearAll();
		}
	}

	public void RecordLog( HackLogLevel level, string category, string message, Exception? exception, string? correlationId )
	{
		if( s_inTelemetryCall.Value || level < HackLogLevel.Error ) {
			return;
		}
		if( string.Equals( category, TelemetryCategory, StringComparison.OrdinalIgnoreCase ) ) {
			return;
		}

		TelemetryEventLevel eventLevel = level >= HackLogLevel.Critical
			? TelemetryEventLevel.Critical
			: TelemetryEventLevel.Error;

		lock( this._gate ) {
			if( this._disposed || !TelemetryPolicy.ShouldCapture( this._effectiveMode, eventLevel ) ) {
				return;
			}
		}

		s_inTelemetryCall.Value = true;
		try {
			TelemetryEvent ev = this.BuildEvent( eventLevel, category, message, exception, correlationId, clientVersionOverride: null, rawContext: null );
			this.AddToRollup( ev );
		} finally {
			s_inTelemetryCall.Value = false;
		}
	}

	public void RecordCrash( string source, Exception? exception, string? clientVersion, string? context )
	{
		if( s_inTelemetryCall.Value ) {
			return;
		}
		if( string.Equals( source, TelemetryCategory, StringComparison.OrdinalIgnoreCase ) ) {
			return;
		}

		bool envDisabled = this._envDisabledProvider();
		LocalTelemetryPreference localPref = this._localPreferenceProvider();
		if( envDisabled || localPref == LocalTelemetryPreference.Off ) {
			return;
		}

		bool isAuthenticated;
		TelemetryMode effectiveMode;
		lock( this._gate ) {
			if( this._disposed ) {
				return;
			}
			isAuthenticated = this._isAuthenticated;
			effectiveMode = this._effectiveMode;
		}

		if( isAuthenticated && !TelemetryPolicy.ShouldCapture( effectiveMode, TelemetryEventLevel.Crash ) ) {
			return;
		}

		s_inTelemetryCall.Value = true;
		try {
			string message = exception?.Message ?? $"Unhandled crash in {source}";
			ImmutableDictionary<string, string>? rawCtx = string.IsNullOrWhiteSpace( context )
				? null
				: ImmutableDictionary<string, string>.Empty.Add( "context", context );
			TelemetryEvent crashEvent = this.BuildEvent(
				TelemetryEventLevel.Crash,
				source,
				message,
				exception,
				correlationId: null,
				clientVersionOverride: clientVersion,
				rawContext: rawCtx );

			this._outbox.TryEnqueueCrash( crashEvent );
		} finally {
			s_inTelemetryCall.Value = false;
		}
	}

	public async Task<bool> FlushAsync( CancellationToken cancellationToken = default )
	{
		if( cancellationToken.IsCancellationRequested ) {
			return false;
		}

		if( this._operationLock?.IsLocked == true ) {
			return false;
		}

		if( !await this._flushGate.WaitAsync( 0, cancellationToken ).ConfigureAwait( false ) ) {
			return false;
		}

		bool prevGuard = s_inTelemetryCall.Value;
		s_inTelemetryCall.Value = true;
		try {
			return await this.FlushCoreAsync( cancellationToken ).ConfigureAwait( false );
		} finally {
			s_inTelemetryCall.Value = prevGuard;
			this._flushGate.Release();
		}
	}

	public async ValueTask DisposeAsync()
	{
		CancellationTokenSource? cts;
		Task? loopTask;
		List<TelemetryEvent>? pendingToPersist = null;

		lock( this._gate ) {
			if( this._disposed ) {
				return;
			}
			this._disposed = true;
			cts = this._loopCts;
			loopTask = this._loopTask;
			this._loopCts = null;
			this._loopTask = null;

			if( this._effectiveMode != TelemetryMode.Off && this._rollups.Count > 0 ) {
				pendingToPersist = [ .. this._rollups.Values ];
				this._rollups.Clear();
			} else {
				this._rollups.Clear();
			}
		}

		if( cts is not null ) {
			try {
				await cts.CancelAsync().ConfigureAwait( false );
			} catch {
			}
		}

		if( loopTask is not null ) {
			try {
				await loopTask.ConfigureAwait( false );
			} catch( OperationCanceledException ) {
			} catch {
			}
		}

		cts?.Dispose();

		if( pendingToPersist is { Count: > 0 } ) {
			foreach( List<TelemetryEvent> batch in ChunkByLimits( pendingToPersist ) ) {
				this._outbox.TryEnqueue( batch, flushToDisk: true, isCrash: false );
			}
		}

		this._flushGate.Dispose();
	}

	private async Task<bool> FlushCoreAsync( CancellationToken cancellationToken )
	{
		this.RefreshPolicy();

		TelemetryMode effectiveMode;
		bool isAuth;
		DateTimeOffset nextAttempt;
		lock( this._gate ) {
			if( this._disposed ) {
				return false;
			}
			effectiveMode = this._effectiveMode;
			isAuth = this._isAuthenticated;
			nextAttempt = this._nextAttemptUtc;
		}

		if( !isAuth || effectiveMode == TelemetryMode.Off ) {
			return false;
		}

		DateTimeOffset now = this._timeProvider.GetUtcNow();
		if( now < nextAttempt ) {
			return false;
		}

		if( this._operationLock?.IsLocked == true ) {
			return false;
		}

		this.SpillRollupsToOutbox( effectiveMode );

		IReadOnlyList<OutboxBatchFile> pendingFiles = this._outbox.PeekBatches( maxBatches: 10 );
		if( pendingFiles.Count == 0 ) {
			return true;
		}

		string? nodeName = this._nodeNameProvider();
		bool allSucceeded = true;

		foreach( OutboxBatchFile batchFile in pendingFiles ) {
			if( cancellationToken.IsCancellationRequested || this._operationLock?.IsLocked == true ) {
				return false;
			}

			List<TelemetryEvent> eligible = [ .. batchFile.Events.Where( ev => TelemetryPolicy.ShouldCapture( effectiveMode, ev.Level ) ) ];
			if( eligible.Count == 0 ) {
				this._outbox.DeleteBatch( batchFile.FilePath );
				continue;
			}

			List<List<TelemetryEvent>> chunks = ChunkByLimits( eligible );
			bool fileComplete = true;
			for( int i = 0; i < chunks.Count; i++ ) {
				List<TelemetryEvent> chunk = chunks[ i ];
				Result<TelemetryIngestResponse> result = await this._transport
					.SendBatchAsync( chunk, nodeName, cancellationToken )
					.ConfigureAwait( false );

				if( !result.Ok ) {
					this.RecordFailure( result.Error, rateLimited: false );
					this.PersistUnsentRemainder( batchFile.FilePath, chunks, i );
					return false;
				}

				TelemetryIngestResponse response = result.Value;
				this.RecordSuccess( response );

				TelemetryMode serverMode = TelemetryPolicy.ParseServerMode( response.Mode );
				if( response.Disabled || serverMode == TelemetryMode.Off ) {
					lock( this._gate ) {
						this._serverMode = TelemetryMode.Off;
						this._effectiveMode = TelemetryMode.Off;
						this._rollups.Clear();
					}
					this._outbox.ClearAll();
					return false;
				}

				if( response.RateLimited ) {
					this.RecordFailure( "server rate limited telemetry batch", rateLimited: true );
					this.PersistUnsentRemainder( batchFile.FilePath, chunks, i );
					return false;
				}

				if( i == chunks.Count - 1 ) {
					fileComplete = true;
				}
			}

			if( fileComplete ) {
				this._outbox.DeleteBatch( batchFile.FilePath );
			} else {
				allSucceeded = false;
			}
		}

		return allSucceeded;
	}

	private void PersistUnsentRemainder( string filePath, List<List<TelemetryEvent>> chunks, int startIndex )
	{
		if( startIndex == 0 && chunks.Count == 1 ) {
			return;
		}

		List<TelemetryEvent> remaining = [];
		for( int i = startIndex; i < chunks.Count; i++ ) {
			remaining.AddRange( chunks[ i ] );
		}

		this._outbox.RewriteBatch( filePath, remaining );
	}

	private void SpillRollupsToOutbox( TelemetryMode effectiveMode )
	{
		List<TelemetryEvent> snapshot;
		lock( this._gate ) {
			if( this._rollups.Count == 0 ) {
				return;
			}

			snapshot = [ .. this._rollups.Values.Where( ev => TelemetryPolicy.ShouldCapture( effectiveMode, ev.Level ) ) ];
			this._rollups.Clear();
		}

		foreach( List<TelemetryEvent> chunk in ChunkByLimits( snapshot ) ) {
			this._outbox.TryEnqueue( chunk, flushToDisk: false, isCrash: false );
		}
	}

	private void AddToRollup( TelemetryEvent ev )
	{
		(string Fingerprint, string ClientVersion) key = (ev.Fingerprint, ev.ClientVersion);
		lock( this._gate ) {
			if( this._rollups.TryGetValue( key, out TelemetryEvent? existing ) ) {
				int mergedCount = Math.Min( TelemetrySanitizer.MaxCount, existing.Count + ev.Count );
				this._rollups[ key ] = existing with {
					Count = mergedCount,
					LastSeenUtc = ev.LastSeenUtc > existing.LastSeenUtc ? ev.LastSeenUtc : existing.LastSeenUtc,
					CorrelationId = ev.CorrelationId ?? existing.CorrelationId,
				};
				return;
			}

			if( this._rollups.Count >= MaxRollupGroups ) {
				this._totalDropped++;
				return;
			}

			this._rollups[ key ] = ev;
		}
	}

	private void PruneNonCrashRollupsLocked()
	{
		List<(string, string)> toRemove = [];
		foreach( KeyValuePair<(string Fingerprint, string ClientVersion), TelemetryEvent> pair in this._rollups ) {
			if( pair.Value.Level != TelemetryEventLevel.Crash ) {
				toRemove.Add( pair.Key );
			}
		}

		foreach( (string, string) key in toRemove ) {
			this._rollups.Remove( key );
		}
	}

	private void RecordSuccess( TelemetryIngestResponse response )
	{
		DateTimeOffset now = this._timeProvider.GetUtcNow();
		lock( this._gate ) {
			this._totalAccepted += Math.Max( 0, response.Accepted );
			this._totalDropped += Math.Max( 0, response.Dropped );
			this._lastFlushUtc = now;
			this._lastError = null;
			this._rateLimited = false;
			this._consecutiveFailures = 0;
			this._nextAttemptUtc = DateTimeOffset.MinValue;
		}
	}

	private void RecordFailure( string? error, bool rateLimited )
	{
		DateTimeOffset now = this._timeProvider.GetUtcNow();
		lock( this._gate ) {
			this._consecutiveFailures = Math.Min( 10, this._consecutiveFailures + 1 );
			double multiplier = Math.Pow( 2, Math.Max( 0, this._consecutiveFailures - 1 ) );
			TimeSpan delay = TimeSpan.FromTicks( Math.Min( MaxBackoff.Ticks, (long)( this._baseBackoff.Ticks * multiplier ) ) );
			this._nextAttemptUtc = now + delay;
			this._rateLimited = rateLimited;
			this._lastError = string.IsNullOrWhiteSpace( error ) ? "telemetry delivery failed" : LogRedactor.Redact( error );
		}
	}

	private TelemetryEvent BuildEvent(
		TelemetryEventLevel level,
		string category,
		string message,
		Exception? exception,
		string? correlationId,
		string? clientVersionOverride,
		IReadOnlyDictionary<string, string>? rawContext )
	{
		string? vaultPath = this._vaultPathProvider();
		string? userProfile = Environment.GetFolderPath( Environment.SpecialFolder.UserProfile );
		string safeCategory = TelemetrySanitizer.NormalizeCategory( category );
		string safeVersion = TelemetrySanitizer.NormalizeClientVersion( clientVersionOverride ?? this._clientVersionProvider() );
		string? exceptionType = exception is null
			? null
			: TelemetrySanitizer.SanitizeOptional( exception.GetType().FullName ?? exception.GetType().Name, TelemetrySanitizer.MaxExceptionTypeLength, vaultPath, userProfile );
		string safeMessage = TelemetrySanitizer.SanitizeText(
			string.IsNullOrWhiteSpace( message ) ? exception?.Message : message,
			TelemetrySanitizer.MaxMessageLength,
			vaultPath,
			userProfile );
		string? stackTrace = exception?.StackTrace is { Length: > 0 } st
			? TelemetrySanitizer.SanitizeOptional( st, TelemetrySanitizer.MaxStackTraceLength, vaultPath, userProfile )
			: null;
		string fingerprint = TelemetrySanitizer.ComputeFingerprint(
			level,
			safeCategory,
			exceptionType,
			safeMessage,
			stackTrace,
			vaultPath,
			userProfile );
		DateTimeOffset now = this._timeProvider.GetUtcNow();

		return new TelemetryEvent(
			fingerprint,
			level,
			safeCategory,
			safeVersion,
			exceptionType,
			string.IsNullOrWhiteSpace( safeMessage ) ? null : safeMessage,
			stackTrace,
			Count: 1,
			FirstSeenUtc: now,
			LastSeenUtc: now,
			TelemetrySanitizer.SanitizeOptional( correlationId, TelemetrySanitizer.MaxCorrelationIdLength, vaultPath, userProfile ),
			TelemetrySanitizer.SanitizeOptional( ClientUpdate.CurrentRuntimeIdentifier(), TelemetrySanitizer.MaxRidLength, vaultPath, userProfile ),
			TelemetrySanitizer.SanitizeOptional( $"{RuntimeInformation.OSDescription.Trim()} ({RuntimeInformation.OSArchitecture})", TelemetrySanitizer.MaxOsDescriptionLength, vaultPath, userProfile ),
			TelemetrySanitizer.SanitizeOptional( RuntimeInformation.FrameworkDescription, TelemetrySanitizer.MaxRuntimeDescriptionLength, vaultPath, userProfile ),
			TelemetrySanitizer.SanitizeContext( rawContext, vaultPath, userProfile ) );
	}

	private void StartBackgroundLoop()
	{
		CancellationTokenSource cts = new();
		lock( this._gate ) {
			if( this._disposed || this._loopCts is not null ) {
				cts.Dispose();
				return;
			}
			this._loopCts = cts;
			this._loopTask = this.RunBackgroundLoopAsync( cts.Token );
		}
	}

	private async Task RunBackgroundLoopAsync( CancellationToken cancellationToken )
	{
		using PeriodicTimer timer = new( this._flushInterval, this._timeProvider );
		try {
			while( await timer.WaitForNextTickAsync( cancellationToken ).ConfigureAwait( false ) ) {
				await this.FlushAsync( cancellationToken ).ConfigureAwait( false );
			}
		} catch( OperationCanceledException ) when( cancellationToken.IsCancellationRequested ) {
		} catch( Exception ex ) {
			HackLogger.Warn( TelemetryCategory, $"Telemetry background loop stopped: {ex.Message}" );
		}
	}

	internal static List<List<TelemetryEvent>> ChunkByLimits( IReadOnlyList<TelemetryEvent> events )
	{
		List<List<TelemetryEvent>> batches = [];
		if( events.Count == 0 ) {
			return batches;
		}

		List<TelemetryEvent> current = [];
		int currentBytes = 2;

		foreach( TelemetryEvent ev in events ) {
			int evBytes = EstimateSerializedBytes( ev );
			if( current.Count > 0
				&& ( current.Count >= TelemetrySanitizer.MaxBatchEvents
					|| currentBytes + evBytes + 1 > TelemetrySanitizer.MaxBatchPayloadBytes ) ) {
				batches.Add( current );
				current = [];
				currentBytes = 2;
			}

			current.Add( ev );
			currentBytes += evBytes + 1;
		}

		if( current.Count > 0 ) {
			batches.Add( current );
		}

		return batches;
	}

	private static int EstimateSerializedBytes( TelemetryEvent ev )
	{
		Dictionary<string, object?> dict = OdooTelemetryTransport.ToRpcDictionary( ev );
		return JsonSerializer.SerializeToUtf8Bytes( dict ).Length;
	}
}