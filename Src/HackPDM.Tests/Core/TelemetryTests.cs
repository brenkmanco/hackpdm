using System.Collections.Immutable;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using HackPDM.Core.Telemetry;

namespace HackPDM.Tests.Core;

public sealed class TelemetryTests
{
	private sealed class FakeTimeProvider( DateTimeOffset initialUtc ) : TimeProvider
	{
		private DateTimeOffset _now = initialUtc;

		public override DateTimeOffset GetUtcNow() => this._now;

		public void Advance( TimeSpan delta ) => this._now += delta;
	}

	private sealed class FakeTelemetryTransport : ITelemetryTransport
	{
		public List<IReadOnlyList<TelemetryEvent>> SentBatches { get; } = [];
		public List<string?> SentNodes { get; } = [];
		public Func<IReadOnlyList<TelemetryEvent>, string?, Result<TelemetryIngestResponse>>? Handler { get; set; }

		public Task<Result<TelemetryIngestResponse>> SendBatchAsync(
			IReadOnlyList<TelemetryEvent> events,
			string? nodeName,
			CancellationToken cancellationToken = default )
		{
			this.SentBatches.Add( [ .. events ] );
			this.SentNodes.Add( nodeName );
			if( this.Handler is { } handler ) {
				return Task.FromResult( handler( events, nodeName ) );
			}

			return Task.FromResult( Result<TelemetryIngestResponse>.Success(
				new TelemetryIngestResponse( events.Count, 0, false, false, TelemetryPolicy.ServerModeErrors, [ 1 ] ) ) );
		}
	}

	private sealed class FakeBundleTransport : IDiagnosticsBundleTransport
	{
		public List<(long Offset, byte[] Data)> Chunks { get; } = [];
		public int BeginCalls { get; private set; }
		public int FinishCalls { get; private set; }
		public int ChunkSize { get; set; } = 16;
		public string? LastFileName { get; private set; }
		public string? LastSha256 { get; private set; }
		public string? LastNotes { get; private set; }
		public string? LastFingerprint { get; private set; }
		public Queue<Result<BundleFinishResult>> FinishResponses { get; } = new();
		public long ReceivedBytes { get; private set; }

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
			this.BeginCalls++;
			this.LastFileName = fileName;
			this.LastSha256 = sha256;
			this.LastNotes = notes;
			this.LastFingerprint = errorGroupFingerprint;
			this.ReceivedBytes = 0;
			return Task.FromResult( Result<BundleBeginResult>.Success( new BundleBeginResult( 42, this.ChunkSize ) ) );
		}

		public Task<Result<long>> SendChunkAsync(
			int bundleId,
			long offset,
			ReadOnlyMemory<byte> data,
			CancellationToken cancellationToken = default )
		{
			if( offset == this.ReceivedBytes ) {
				byte[] copy = data.ToArray();
				this.Chunks.Add( (offset, copy) );
				this.ReceivedBytes += copy.Length;
			}
			return Task.FromResult( Result<long>.Success( this.ReceivedBytes ) );
		}

		public Task<Result<BundleFinishResult>> FinishAsync( int bundleId, CancellationToken cancellationToken = default )
		{
			this.FinishCalls++;
			if( this.FinishResponses.TryDequeue( out Result<BundleFinishResult> queued ) ) {
				if( queued.Ok && !queued.Value.Ok && queued.Value.Reason == "checksum_mismatch" ) {
					this.ReceivedBytes = 0;
				}
				return Task.FromResult( queued );
			}

			return Task.FromResult( Result<BundleFinishResult>.Success(
				new BundleFinishResult( true, bundleId, "stored", this.ReceivedBytes, this.LastSha256, null ) ) );
		}
	}

	private sealed class SyncProgress<T>( Action<T> report ) : IProgress<T>
	{
		public void Report( T value ) => report( value );
	}

	private sealed class FakeTelemetrySink : ITelemetrySink
	{
		public List<(HackLogLevel Level, string Category, string Message)> Logs { get; } = [];
		public List<(string Source, string? Message)> Crashes { get; } = [];

		public void RecordLog( HackLogLevel level, string category, string message, Exception? exception, string? correlationId )
			=> this.Logs.Add( (level, category, message) );

		public void RecordCrash( string source, Exception? exception, string? clientVersion, string? context )
			=> this.Crashes.Add( (source, exception?.Message) );
	}

	private static TelemetryEvent MakeEvent(
		string fingerprint,
		TelemetryEventLevel level = TelemetryEventLevel.Error,
		string category = "TestCat",
		string? message = "boom" )
		=> new(
			fingerprint,
			level,
			category,
			"1.2.3",
			"System.InvalidOperationException",
			message,
			null,
			1,
			DateTimeOffset.UtcNow,
			DateTimeOffset.UtcNow,
			null,
			"win-x64",
			"Windows",
			".NET 10",
			null );

	[Theory]
	[InlineData( null, TelemetryMode.Off )]
	[InlineData( "", TelemetryMode.Off )]
	[InlineData( "off", TelemetryMode.Off )]
	[InlineData( "CRASHES_ONLY", TelemetryMode.CrashesOnly )]
	[InlineData( " errors ", TelemetryMode.Errors )]
	[InlineData( "unexpected", TelemetryMode.Off )]
	public void TelemetryPolicy_ParseServerMode_ReturnsExpectedMode( string? raw, TelemetryMode expected )
	{
		Assert.Equal( expected, TelemetryPolicy.ParseServerMode( raw ) );
	}

	[Theory]
	[InlineData( TelemetryMode.Off, LocalTelemetryPreference.FollowServer, false, TelemetryMode.Off )]
	[InlineData( TelemetryMode.Errors, LocalTelemetryPreference.Off, false, TelemetryMode.Off )]
	[InlineData( TelemetryMode.Errors, LocalTelemetryPreference.FollowServer, true, TelemetryMode.Off )]
	[InlineData( TelemetryMode.Errors, LocalTelemetryPreference.CrashesOnly, false, TelemetryMode.CrashesOnly )]
	[InlineData( TelemetryMode.CrashesOnly, LocalTelemetryPreference.FollowServer, false, TelemetryMode.CrashesOnly )]
	[InlineData( TelemetryMode.Errors, LocalTelemetryPreference.FollowServer, false, TelemetryMode.Errors )]
	public void TelemetryPolicy_ResolveEffectiveMode_AppliesStrictestRule(
		TelemetryMode server,
		LocalTelemetryPreference local,
		bool envDisabled,
		TelemetryMode expected )
	{
		Assert.Equal( expected, TelemetryPolicy.ResolveEffectiveMode( server, local, envDisabled ) );
	}

	[Theory]
	[InlineData( "0", true )]
	[InlineData( "false", true )]
	[InlineData( "OFF", true )]
	[InlineData( "disabled", true )]
	[InlineData( "1", false )]
	[InlineData( null, false )]
	public void TelemetryPolicy_IsEnvDisabled_ParsesValues( string? value, bool expected )
	{
		Assert.Equal( expected, TelemetryPolicy.IsEnvDisabled( value ) );
	}

	[Fact]
	public void TelemetryPolicy_ShouldCaptureAndClampLimits()
	{
		Assert.False( TelemetryPolicy.ShouldCapture( TelemetryMode.Off, TelemetryEventLevel.Crash ) );
		Assert.True( TelemetryPolicy.ShouldCapture( TelemetryMode.CrashesOnly, TelemetryEventLevel.Crash ) );
		Assert.False( TelemetryPolicy.ShouldCapture( TelemetryMode.CrashesOnly, TelemetryEventLevel.Critical ) );
		Assert.False( TelemetryPolicy.ShouldCapture( TelemetryMode.CrashesOnly, TelemetryEventLevel.Error ) );
		Assert.True( TelemetryPolicy.ShouldCapture( TelemetryMode.Errors, TelemetryEventLevel.Error ) );
		Assert.Equal( 1, TelemetryPolicy.ClampRetentionDays( -5 ) );
		Assert.Equal( 3650, TelemetryPolicy.ClampRetentionDays( 99999 ) );
		Assert.Equal( 1, TelemetryPolicy.ClampMaxBundleMb( 0 ) );
		Assert.Equal( 200, TelemetryPolicy.ClampMaxBundleMb( 500 ) );
	}

	[Fact]
	public void TelemetrySanitizer_RedactsSecretsAndUserOrVaultPaths_AndNormalizesFingerprint()
	{
		string vault = @"D:\CorpVault\Eng";
		string winMsg = @"Failed reading D:\CorpVault\Eng\part.sldprt for C:\Users\alice\docs password=TopSecret42 id=99182";
		string unixMsg = "Failed reading /home/bob/work/part.sldprt token=SecretTok99 id=44551";

		string sanitizedWin = TelemetrySanitizer.SanitizeText( winMsg, 500, vaultPath: vault );
		Assert.DoesNotContain( "TopSecret42", sanitizedWin );
		Assert.DoesNotContain( "alice", sanitizedWin );
		Assert.DoesNotContain( "CorpVault", sanitizedWin );
		Assert.Contains( "<vault>", sanitizedWin );
		Assert.Contains( "<user>", sanitizedWin );

		string sanitizedUnix = TelemetrySanitizer.SanitizeText( unixMsg, 500 );
		Assert.DoesNotContain( "SecretTok99", sanitizedUnix );
		Assert.DoesNotContain( "bob", sanitizedUnix );
		Assert.Contains( "/home/<user>/", sanitizedUnix );

		string fp1 = TelemetrySanitizer.ComputeFingerprint(
			TelemetryEventLevel.Error,
			"Sync",
			"System.IO.IOException",
			"Cannot open C:\\Users\\alice\\a.txt request 550e8400-e29b-41d4-a716-446655440000 id=1234",
			"   at Foo.Bar() in C:\\Users\\alice\\Foo.cs:line 42" );
		string fp2 = TelemetrySanitizer.ComputeFingerprint(
			TelemetryEventLevel.Error,
			"Sync",
			"System.IO.IOException",
			"Cannot open C:\\Users\\bob\\a.txt request 11111111-2222-3333-4444-555555555555 id=9876",
			"   at Foo.Bar() in /home/bob/Foo.cs:line 99" );

		Assert.Equal( 64, fp1.Length );
		Assert.Equal( fp1, fp2 );
		Assert.Matches( "^[0-9a-f]{64}$", fp1 );
	}

	[Fact]
	public void TelemetrySanitizer_SanitizeContext_RedactsSensitiveKeysAndCapsSize()
	{
		Dictionary<string, string> ctx = new()
		{
			[ "password" ] = "PlainSecret",
			[ "api_key" ] = "ak_123",
			[ "safe_key" ] = "ok value",
		};

		ImmutableDictionary<string, string>? sanitized = TelemetrySanitizer.SanitizeContext( ctx );
		Assert.NotNull( sanitized );
		Assert.Equal( "[REDACTED]", sanitized[ "password" ] );
		Assert.Equal( "[REDACTED]", sanitized[ "api_key" ] );
		Assert.Equal( "ok value", sanitized[ "safe_key" ] );
	}

	[Fact]
	public void TelemetryOutboxStore_WritesAtomically_EnforcesFifoQuota_AndSupportsCrashSyncWrite()
	{
		using TempDir dir = new( "telemetry-outbox" );
		TelemetryOutboxStore store = new( dir.Path, maxBytes: 1200 );

		TelemetryEvent ev1 = MakeEvent( new string( 'a', 64 ), message: new string( 'x', 350 ) );
		TelemetryEvent ev2 = MakeEvent( new string( 'b', 64 ), message: new string( 'y', 350 ) );
		TelemetryEvent ev3 = MakeEvent( new string( 'c', 64 ), TelemetryEventLevel.Crash, message: new string( 'z', 350 ) );

		Assert.True( store.TryEnqueue( [ ev1 ] ) );
		Assert.True( store.TryEnqueue( [ ev2 ] ) );
		Assert.True( store.TryEnqueueCrash( ev3 ) );
		Assert.Empty( Directory.GetFiles( dir.Path, "*.tmp" ) );

		IReadOnlyList<OutboxBatchFile> remaining = store.PeekBatches( 10 );
		Assert.NotEmpty( remaining );
		long totalBytes = Directory.GetFiles( dir.Path, "*.json" ).Sum( static p => new FileInfo( p ).Length );
		Assert.True( totalBytes <= 1200 );
		Assert.Contains( remaining, b => b.Events.Any( e => e.Fingerprint == ev3.Fingerprint ) );
	}

	[Fact]
	public void TelemetryOutboxStore_EnforcesFifoOrder_WhenTimestampsTieBetweenEventsAndCrashes()
	{
		using TempDir dir = new( "telemetry-fifo-tie" );
		TelemetryOutboxStore orderStore = new( dir.Path, maxBytes: 100_000 );

		TelemetryEvent ev1 = MakeEvent( new string( '1', 64 ), message: new string( 'a', 350 ) );
		TelemetryEvent ev2 = MakeEvent( new string( '2', 64 ), message: new string( 'b', 350 ) );
		TelemetryEvent ev3 = MakeEvent( new string( '3', 64 ), TelemetryEventLevel.Crash, message: new string( 'c', 350 ) );

		Assert.True( orderStore.TryEnqueue( [ ev1 ] ) );
		Assert.True( orderStore.TryEnqueue( [ ev2 ] ) );
		Assert.True( orderStore.TryEnqueueCrash( ev3 ) );

		DateTime tiedTime = new( 2026, 12, 22, 12, 0, 0, DateTimeKind.Utc );
		foreach( string path in Directory.GetFiles( dir.Path, "*.json" ) ) {
			File.SetLastWriteTimeUtc( path, tiedTime );
		}

		IReadOnlyList<OutboxBatchFile> ordered = orderStore.PeekBatches( 10 );
		Assert.Equal( 3, ordered.Count );
		Assert.Equal( ev1.Fingerprint, ordered[ 0 ].Events[ 0 ].Fingerprint );
		Assert.Equal( ev2.Fingerprint, ordered[ 1 ].Events[ 0 ].Fingerprint );
		Assert.Equal( ev3.Fingerprint, ordered[ 2 ].Events[ 0 ].Fingerprint );

		long twoBatchCap = ordered[ 1 ].SizeBytes + ordered[ 2 ].SizeBytes;
		using TempDir quotaDir = new( "telemetry-fifo-quota" );
		TelemetryOutboxStore quotaStore = new( quotaDir.Path, maxBytes: twoBatchCap );

		Assert.True( quotaStore.TryEnqueue( [ ev1 ] ) );
		Assert.True( quotaStore.TryEnqueue( [ ev2 ] ) );
		foreach( string path in Directory.GetFiles( quotaDir.Path, "*.json" ) ) {
			File.SetLastWriteTimeUtc( path, tiedTime );
		}
		Assert.True( quotaStore.TryEnqueueCrash( ev3 ) );

		IReadOnlyList<OutboxBatchFile> kept = quotaStore.PeekBatches( 10 );
		Assert.Equal( 2, kept.Count );
		Assert.Equal( ev2.Fingerprint, kept[ 0 ].Events[ 0 ].Fingerprint );
		Assert.Equal( ev3.Fingerprint, kept[ 1 ].Events[ 0 ].Fingerprint );
	}

	[SymlinkFact]
	public void TelemetryOutboxStore_SkipsSymlinkedFiles()
	{
		using TempDir dir = new( "telemetry-symlink" );
		string outboxDir = dir.SubDir( "outbox" );
		string outside = dir.WriteText( "outside.json", "[]" );
		string link = Path.Combine( outboxDir, "evil.json" );
		SymlinkVaultScope.RequireFileLink( link, outside );

		TelemetryOutboxStore store = new( outboxDir );
		Assert.Equal( 0, store.GetPendingEventCount() );
		Assert.Empty( store.PeekBatches( 10 ) );
	}

	[Fact]
	public async Task ErrorTelemetryService_RollsUpDuplicates_IgnoresTelemetryCategory_AndDefersWhenLocked()
	{
		using TempDir dir = new( "telemetry-svc" );
		FakeTelemetryTransport transport = new();
		TelemetryOutboxStore outbox = new( dir.Path );
		PdmOperationLock opLock = new();
		FakeTimeProvider time = new( DateTimeOffset.UtcNow );

		await using ErrorTelemetryService svc = new(
			transport: transport,
			outbox: outbox,
			operationLock: opLock,
			serverModeProvider: static () => TelemetryMode.Errors,
			localPreferenceProvider: static () => LocalTelemetryPreference.FollowServer,
			envDisabledProvider: static () => false,
			isAuthenticatedProvider: static () => true,
			nodeNameProvider: static () => "WS-01",
			clientVersionProvider: static () => "1.5.0",
			timeProvider: time );

		svc.RecordLog( HackLogLevel.Error, "Sync", "Disk full on item 101", null, "corr-1" );
		svc.RecordLog( HackLogLevel.Error, "Sync", "Disk full on item 202", null, "corr-2" );
		svc.RecordLog( HackLogLevel.Error, "Telemetry", "Must be ignored to avoid recursion", null, null );

		TelemetryRuntimeSnapshot snap = svc.GetSnapshot();
		Assert.Equal( 1, snap.PendingRollupCount );

		using( opLock.AcquireOrThrow( "Commit" ) ) {
			Assert.False( await svc.FlushAsync() );
			Assert.Empty( transport.SentBatches );
		}

		Assert.True( await svc.FlushAsync() );
		Assert.Single( transport.SentBatches );
		Assert.Single( transport.SentBatches[ 0 ] );
		Assert.Equal( 2, transport.SentBatches[ 0 ][ 0 ].Count );
		Assert.Equal( "WS-01", transport.SentNodes[ 0 ] );
	}

	[Fact]
	public async Task ErrorTelemetryService_PreLoginCrash_SpoolsThenFlushesOrDiscardsOnLogin()
	{
		using TempDir dir1 = new( "telemetry-prelogin-send" );
		FakeTelemetryTransport transport1 = new();
		TelemetryOutboxStore outbox1 = new( dir1.Path );
		bool authed1 = false;
		TelemetryMode serverMode1 = TelemetryMode.Off;

		await using( ErrorTelemetryService svc1 = new(
			transport: transport1,
			outbox: outbox1,
			serverModeProvider: () => serverMode1,
			localPreferenceProvider: static () => LocalTelemetryPreference.FollowServer,
			envDisabledProvider: static () => false,
			isAuthenticatedProvider: () => authed1,
			nodeNameProvider: static () => "NODE-A" ) ) {
			svc1.RecordCrash( "AppDomain", new InvalidOperationException( "fatal boot" ), "1.0.0", "startup" );
			Assert.Equal( 1, outbox1.GetPendingEventCount() );

			authed1 = true;
			serverMode1 = TelemetryMode.CrashesOnly;
			svc1.OnSessionAuthenticated();
			Assert.True( await svc1.FlushAsync() );
			Assert.Single( transport1.SentBatches );
			Assert.Equal( TelemetryEventLevel.Crash, transport1.SentBatches[ 0 ][ 0 ].Level );
			Assert.Equal( 0, outbox1.GetPendingEventCount() );
		}

		using TempDir dir2 = new( "telemetry-prelogin-drop" );
		FakeTelemetryTransport transport2 = new();
		TelemetryOutboxStore outbox2 = new( dir2.Path );
		bool authed2 = false;

		await using( ErrorTelemetryService svc2 = new(
			transport: transport2,
			outbox: outbox2,
			serverModeProvider: static () => TelemetryMode.Off,
			localPreferenceProvider: static () => LocalTelemetryPreference.FollowServer,
			envDisabledProvider: static () => false,
			isAuthenticatedProvider: () => authed2 ) ) {
			svc2.RecordCrash( "AppDomain", new InvalidOperationException( "fatal boot" ), "1.0.0", "startup" );
			Assert.Equal( 1, outbox2.GetPendingEventCount() );

			authed2 = true;
			svc2.OnSessionAuthenticated();
			Assert.Equal( 0, outbox2.GetPendingEventCount() );
			Assert.False( await svc2.FlushAsync() );
			Assert.Empty( transport2.SentBatches );
		}
	}

	[Fact]
	public async Task ErrorTelemetryService_AppliesExponentialBackoffOnFailure()
	{
		using TempDir dir = new( "telemetry-backoff" );
		FakeTelemetryTransport transport = new()
		{
			Handler = static ( _, _ ) => Result<TelemetryIngestResponse>.FailTransport( "offline" ),
		};
		TelemetryOutboxStore outbox = new( dir.Path );
		FakeTimeProvider time = new( new DateTimeOffset( 2026, 12, 22, 12, 0, 0, TimeSpan.Zero ) );

		await using ErrorTelemetryService svc = new(
			transport: transport,
			outbox: outbox,
			serverModeProvider: static () => TelemetryMode.Errors,
			localPreferenceProvider: static () => LocalTelemetryPreference.FollowServer,
			envDisabledProvider: static () => false,
			isAuthenticatedProvider: static () => true,
			timeProvider: time,
			baseBackoff: TimeSpan.FromSeconds( 10 ) );

		svc.RecordLog( HackLogLevel.Error, "Rpc", "timeout", null, null );
		Assert.False( await svc.FlushAsync() );
		Assert.Single( transport.SentBatches );

		time.Advance( TimeSpan.FromSeconds( 5 ) );
		Assert.False( await svc.FlushAsync() );
		Assert.Single( transport.SentBatches );

		time.Advance( TimeSpan.FromSeconds( 6 ) );
		Assert.False( await svc.FlushAsync() );
		Assert.Equal( 2, transport.SentBatches.Count );
	}

	[Fact]
	public async Task DiagnosticsBundleUploader_ChunksRetriesChecksumMismatch_AndReportsProgress()
	{
		using TempDir dir = new( "diag-upload" );
		string sourceZip = dir.Combine( "sample.zip" );
		byte[] payload = CreateSampleZip( sourceZip );
		string expectedSha = Convert.ToHexStringLower( SHA256.HashData( payload ) );

		FakeBundleTransport transport = new() { ChunkSize = 32 };
		transport.FinishResponses.Enqueue( Result<BundleFinishResult>.Success(
			new BundleFinishResult( false, 42, "uploading", 0, null, "checksum_mismatch" ) ) );
		transport.FinishResponses.Enqueue( Result<BundleFinishResult>.Success(
			new BundleFinishResult( true, 42, "stored", payload.Length, expectedSha, null ) ) );

		List<DiagnosticsUploadProgress> reports = [];
		IProgress<DiagnosticsUploadProgress> progress = new SyncProgress<DiagnosticsUploadProgress>( reports.Add );
		DiagnosticsBundleUploader uploader = new(
			transport,
			isEnabledProvider: static () => true,
			maxBundleMbProvider: static () => 10,
			isAuthenticatedProvider: static () => true,
			nodeNameProvider: static () => "WS-99",
			clientVersionProvider: static () => "2.0.0",
			exporter: ( dest, _, _ ) => {
				Directory.CreateDirectory( Path.GetDirectoryName( dest )! );
				File.Copy( sourceZip, dest, overwrite: true );
				return Task.FromResult( new DiagnosticsBundleResult( dest, 1, 0, 0, payload.Length ) );
			} );

		string fp = new( 'a', 64 );
		Result<DiagnosticsUploadResult> res = await uploader.ExportAndUploadAsync(
			notes: "Testing password=HiddenSecret",
			errorGroupFingerprint: fp,
			progress: progress );

		Assert.True( res.Ok, res.Error );
		Assert.Equal( 42, res.Value.BundleId );
		Assert.Equal( "stored", res.Value.State );
		Assert.Equal( expectedSha, res.Value.Sha256 );
		Assert.Equal( 1, transport.BeginCalls );
		Assert.Equal( 2, transport.FinishCalls );
		Assert.DoesNotContain( "HiddenSecret", transport.LastNotes ?? "" );
		Assert.Equal( fp, transport.LastFingerprint );
		Assert.Contains( reports, r => r.Stage == "exporting" );
		Assert.Contains( reports, r => r.Stage == "uploading" );
		Assert.Contains( reports, r => r.Stage == "verifying" );
		Assert.Contains( reports, r => r.Stage == "completed" );
	}

	[Fact]
	public async Task DiagnosticsBundleUploader_RejectsOversizedOrDisabledBundles()
	{
		using TempDir dir = new( "diag-upload-limits" );
		string sourceZip = dir.Combine( "big.zip" );
		byte[] big = new byte[ ( 1024 * 1024 ) + 10 ];
		File.WriteAllBytes( sourceZip, big );

		FakeBundleTransport transport = new();
		DiagnosticsBundleUploader disabledUploader = new(
			transport,
			isEnabledProvider: static () => false,
			maxBundleMbProvider: static () => 1,
			isAuthenticatedProvider: static () => true );
		Result<DiagnosticsUploadResult> disabledRes = await disabledUploader.ExportAndUploadAsync();
		Assert.False( disabledRes.Ok );
		Assert.Equal( 0, transport.BeginCalls );

		DiagnosticsBundleUploader sizeUploader = new(
			transport,
			isEnabledProvider: static () => true,
			maxBundleMbProvider: static () => 1,
			isAuthenticatedProvider: static () => true,
			exporter: ( dest, _, _ ) => {
				Directory.CreateDirectory( Path.GetDirectoryName( dest )! );
				File.Copy( sourceZip, dest, overwrite: true );
				return Task.FromResult( new DiagnosticsBundleResult( dest, 1, 0, 0, big.Length ) );
			} );
		Result<DiagnosticsUploadResult> sizeRes = await sizeUploader.ExportAndUploadAsync();
		Assert.False( sizeRes.Ok );
		Assert.Contains( "exceeds", sizeRes.Error, StringComparison.OrdinalIgnoreCase );
		Assert.Equal( 0, transport.BeginCalls );
	}

	private static byte[] CreateSampleZip( string path )
	{
		using( FileStream fs = File.Create( path ) )
		using( ZipArchive zip = new( fs, ZipArchiveMode.Create ) ) {
			ZipArchiveEntry entry = zip.CreateEntry( "summary.json" );
			using Stream s = entry.Open();
			byte[] data = Encoding.UTF8.GetBytes( "{\"ok\":true,\"padding\":\"" + new string( 'x', 200 ) + "\"}" );
			s.Write( data );
		}

		return File.ReadAllBytes( path );
	}
}

[Collection( SharedStateCollection.Name )]
public sealed class TelemetrySharedStateTests : IDisposable
{
	private sealed class FakeTelemetrySink : ITelemetrySink
	{
		public List<(HackLogLevel Level, string Category, string Message)> Logs { get; } = [];
		public List<(string Source, string? Message)> Crashes { get; } = [];

		public void RecordLog( HackLogLevel level, string category, string message, Exception? exception, string? correlationId )
			=> this.Logs.Add( (level, category, message) );

		public void RecordCrash( string source, Exception? exception, string? clientVersion, string? context )
			=> this.Crashes.Add( (source, exception?.Message) );
	}

	public void Dispose()
	{
		TestKit.TryIgnore( () => HackLogger.FlushAsync().GetAwaiter().GetResult() );
		HackLogger.ResetToDefaults();
	}

	[Fact]
	public void HackLogger_SkipsTelemetryCategoryWhenForwardingToSink()
	{
		using TempDir dir = new( "telemetry-loop" );
		HackLogger.Configure( dir.Path, HackLogLevel.Error );
		FakeTelemetrySink sink = new();
		HackLogger.SetTelemetrySink( sink );

		HackLogger.Error( "Telemetry", "should-not-loop" );
		HackLogger.Error( "Sync", "should-forward" );
		HackLogger.WriteCrashDump( "Telemetry", new InvalidOperationException( "skip-crash" ) );
		HackLogger.WriteCrashDump( "App", new InvalidOperationException( "forward-crash" ) );

		Assert.Single( sink.Logs );
		Assert.Equal( "Sync", sink.Logs[ 0 ].Category );
		Assert.Single( sink.Crashes );
		Assert.Equal( "App", sink.Crashes[ 0 ].Source );
	}
}