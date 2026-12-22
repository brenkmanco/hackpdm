namespace HackPDM.Tests.Core;

[Collection( SharedStateCollection.Name )]
public sealed class HackLoggerTests : IDisposable
{
	private readonly TempDir _tempDir = new( "log-test" );

	public HackLoggerTests()
	{
		HackLogger.FlushAsync().GetAwaiter().GetResult();
		HackLogger.Configure( _tempDir.Path, HackLogLevel.Debug, maxFileBytes: 4096, maxRetainedFiles: 3 );
	}

	public void Dispose()
	{
		TestKit.TryIgnore( () => HackLogger.FlushAsync().GetAwaiter().GetResult() );
		HackLogger.ResetToDefaults();
		_tempDir.Dispose();
	}

	private string[] LogFiles() => Directory.GetFiles( _tempDir.Path, "hackpdm-*.log" );
	private string ReadAllLogs( out string[] files )
	{
		files = LogFiles();
		Assert.NotEmpty( files );
		return string.Concat( files.Select( File.ReadAllText ) );
	}

	[Fact]
	public void LogRedactor_RedactsPasswordsTokensCookiesAndBase64Payloads()
	{
		string fakeBase64 = new( 'A', 300 );
		string urlSafeBase64 = new( '-', 260 );
		string multilineBase64 = string.Join( "\n", Enumerable.Repeat( new string( 'C', 76 ), 4 ) ) + "==";
		string raw = "Login failed: "
			+ "{\"password\": \"SuperSecret!123\", \"api_key\": \"ak_live_999\", \"swdocmgr_key\": \"SWK_999\", "
			+ "\"SwLicenseKey\": \"LIC_1\", \"pwd\": \"P4ss\"} "
			+ "url=https://alice:urlSecret99@odoo.example.com:8069/xmlrpc Authorization: Bearer eyJhbGciOiJIUzI1NiJ9 "
			+ $"cookie=sess_abc123 body={fakeBase64} urlb64={urlSafeBase64} pem={multilineBase64}";

		string redacted = LogRedactor.Redact( raw );
		string[] forbidden = [ "SuperSecret!123", "ak_live_999", "SWK_999", "LIC_1", "P4ss", "urlSecret99",
			"alice:urlSecret99", "eyJhbGciOiJIUzI1NiJ9", "sess_abc123", fakeBase64, urlSafeBase64, new string( 'C', 76 ) ];
		Assert.All( forbidden, secret => Assert.DoesNotContain( secret, redacted ) );
		Assert.Contains( "https://[REDACTED]@odoo.example.com:8069/xmlrpc", redacted );
		Assert.Contains( "[REDACTED]", redacted );
		Assert.Contains( "[REDACTED_BASE64:300chars]", redacted );
		Assert.Contains( "[REDACTED_BASE64:260chars]", redacted );
	}

	[Fact]
	public void BuildDiagnosticSummary_RedactsUrlCredentials()
	{
		string summary = HackLogger.BuildDiagnosticSummary(
			"1.2.3", "https://svc:MyTopSecret@pdm.company.org:8069", "prod", "Windows Credential Manager" );
		Assert.DoesNotContain( "MyTopSecret", summary );
		Assert.Contains( "https://[REDACTED]@pdm.company.org:8069", summary );
	}

	[Fact]
	public async Task HackLogger_WritesRedactedRollingLogsAndPrunesOldFiles()
	{
		for( int i = 0; i < 120; i++ )
			HackLogger.Info( "TestCat", $"Entry {i}: password=MySecretPassword{i} payload={new string( 'B', 260 )}" );
		await HackLogger.FlushAsync();

		string combined = ReadAllLogs( out string[] logFiles );
		Assert.True( logFiles.Length <= 3, $"Expected <= maxRetainedFiles (3), got {logFiles.Length}" );
		Assert.DoesNotContain( "MySecretPassword", combined );
		Assert.Contains( "[REDACTED]", combined );
		Assert.Contains( "[REDACTED_BASE64:260chars]", combined );
	}

	[Fact]
	public async Task PruneOldLogs_BreaksEqualTimestampTiesNumerically_AndKeepsNewestTenPlusActive()
	{
		string day = DateTimeOffset.UtcNow.ToString( "yyyyMMdd" );
		DateTime stamp = new( 2026, 11, 24, 12, 0, 0, DateTimeKind.Utc );
		for( int n = 1; n <= 11; n++ )
			File.SetLastWriteTimeUtc( _tempDir.WriteText( $"hackpdm-{day}.{n}.log", $"rot-{n}" ), stamp );

		HackLogger.Configure( _tempDir.Path, HackLogLevel.Information, maxFileBytes: 1024 * 1024, maxRetainedFiles: 3 );
		HackLogger.Info( "Tie", "active-line" );
		await HackLogger.FlushAsync();

		string[] remaining = [ .. LogFiles().Select( Path.GetFileName ).Order( StringComparer.Ordinal )! ];
		Assert.Equal( 3, remaining.Length );
		Assert.Contains( $"hackpdm-{day}.log", remaining );
		Assert.Contains( $"hackpdm-{day}.11.log", remaining );
		Assert.Contains( $"hackpdm-{day}.10.log", remaining );
	}

	[Fact]
	public void WriteCrashDump_CreatesRedactedCrashFileWithDiagnostics_AndDoesNotOverwriteBackToBack()
	{
		Exception ex1 = new InvalidOperationException( "RPC failed with password=TopSecretPass42" );
		Exception ex2 = new InvalidOperationException( "Second crash with pwd=SecondSecret99" );
		string? dump1 = HackLogger.WriteCrashDump( "TestCrash1", ex1, appVersion: "1.1.0", context: "Page=FileManager" );
		string? dump2 = HackLogger.WriteCrashDump( "TestCrash2", ex2, appVersion: "1.1.0", context: "Page=Graph" );
		Assert.NotNull( dump1 );
		Assert.NotNull( dump2 );
		Assert.NotEqual( dump1, dump2 );
		Assert.True( File.Exists( dump1 ) );
		Assert.True( File.Exists( dump2 ) );

		string text1 = File.ReadAllText( dump1! );
		Assert.Contains( "ClientVersion: 1.1.0", text1 );
		Assert.Contains( "Page=FileManager", text1 );
		Assert.DoesNotContain( "TopSecretPass42", text1 );
		Assert.Contains( "[REDACTED]", text1 );

		for( int i = 0; i < 4; i++ )
			_ = HackLogger.WriteCrashDump( $"Crash{i}", ex1 );
		Assert.True( Directory.GetFiles( _tempDir.Path, "crash-*.log" ).Length <= 3 );
	}

	[Fact]
	public async Task LocalFileWriter_AtomicWriteLeavesNoTempFilesBehind()
	{
		using PwaScope pwa = new( _tempDir.Path );
		HackFile file = new() { Name = "bracket.txt", DirectoryName = "Sub", Owner = true };
		string target = _tempDir.Combine( "Sub", "bracket.txt" );
		foreach( string content in new[] { "initial content", "updated content" } )
		{
			file.FileContents = Encoding.UTF8.GetBytes( content );
			Assert.True( await LocalFileWriter.WriteAsync( file ) );
			Assert.Equal( content, File.ReadAllText( target ) );
			Assert.Empty( Directory.GetFiles( _tempDir.Combine( "Sub" ), "*.tmp" ) );
		}
	}

	[Fact]
	public async Task HackLogger_FlushAsync_WritesQueuedBatchesWithoutBlockingCaller()
	{
		for( int i = 0; i < 40; i++ )
			HackLogger.Info( "AsyncBatch", $"Queued line {i}" );
		await HackLogger.FlushAsync();
		string combined = ReadAllLogs( out _ );
		Assert.Contains( "Queued line 0", combined );
		Assert.Contains( "Queued line 39", combined );
	}

	[Fact]
	public async Task RotateLogFile_WhenMoveFails_FallsBackToAppendWithoutDroppingBatch()
	{
		if( OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable( "USER" ) == "root" )
			return;
		string day = DateTimeOffset.UtcNow.ToString( "yyyyMMdd" );
		string activePath = _tempDir.WriteText( $"hackpdm-{day}.log", new string( 'X', 5000 ) );
		File.SetUnixFileMode( activePath, UnixFileMode.UserRead | UnixFileMode.UserWrite );
		File.SetUnixFileMode( _tempDir.Path, UnixFileMode.UserRead | UnixFileMode.UserExecute );
		try
		{
			HackLogger.Configure( _tempDir.Path, HackLogLevel.Information, maxFileBytes: 1024, maxRetainedFiles: 3 );
			HackLogger.Info( "RotFallback", "must-not-be-dropped-1" );
			HackLogger.Info( "RotFallback", "must-not-be-dropped-2" );
			await HackLogger.FlushAsync();

			string contents = await File.ReadAllTextAsync( activePath );
			Assert.Contains( "must-not-be-dropped-1", contents );
			Assert.Contains( "must-not-be-dropped-2", contents );
		}
		finally
		{
			File.SetUnixFileMode( _tempDir.Path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute );
		}
	}

	private sealed class ThrowingToStringException : Exception
	{
		public override string ToString() => throw new InvalidOperationException( "boom in ToString" );
	}

	[Fact]
	public async Task HackLogger_ThrowingExceptionToString_WritesFallbackAndDoesNotHangFlush()
	{
		HackLogger.Error( "BadExCat", "entry-before-throw", new ThrowingToStringException() );
		HackLogger.Info( "GoodCat", "entry-after-throw" );

		await HackLogger.FlushAsync().WaitAsync( TimeSpan.FromSeconds( 5 ) );

		HackLogger.Info( "GoodCat", "entry-second-flush" );
		await HackLogger.FlushAsync().WaitAsync( TimeSpan.FromSeconds( 5 ) );

		string combined = this.ReadAllLogs( out _ );
		Assert.Contains( "entry-before-throw", combined );
		Assert.Contains( "Exception formatting failed: InvalidOperationException", combined );
		Assert.Contains( "entry-after-throw", combined );
		Assert.Contains( "entry-second-flush", combined );
	}

	[Fact]
	public void DefaultPolicy_GeneralLoggingDisabled_DefaultsToErrorOnly()
	{
		string? previousEnv = Environment.GetEnvironmentVariable( HackLogger.LogLevelEnvVar );
		try {
			Environment.SetEnvironmentVariable( HackLogger.LogLevelEnvVar, null );
			HackLogger.ResetToDefaults();

			Assert.Equal( HackLogLevel.Error, HackLogger.MinimumLevel );
			Assert.False( HackLogger.IsGeneralLoggingEnabled );

			HackDefaults defaults = new();
			Assert.False( defaults.GeneralLoggingEnabled );
		} finally {
			Environment.SetEnvironmentVariable( HackLogger.LogLevelEnvVar, previousEnv );
		}
	}

	[Fact]
	public async Task OptInDisabled_SuppressesGeneralLogs_ButAlwaysLogsErrorsCriticalAndCrashDump()
	{
		string? previousEnv = Environment.GetEnvironmentVariable( HackLogger.LogLevelEnvVar );
		try {
			Environment.SetEnvironmentVariable( HackLogger.LogLevelEnvVar, null );
			HackLogger.Configure( this._tempDir.Path, HackLogLevel.None, maxFileBytes: 1024 * 1024, maxRetainedFiles: 3 );
			Assert.False( HackLogger.IsGeneralLoggingEnabled );

			HackLogger.Debug( "General", "debug-suppressed" );
			HackLogger.Info( "General", "info-suppressed" );
			HackLogger.Warn( "General", "warn-suppressed" );
			HackLogger.Error( "AlwaysOn", "error-always-written" );
			HackLogger.Critical( "AlwaysOn", "critical-always-written" );
			string? dumpPath = HackLogger.WriteCrashDump( "CrashAlwaysOn", new InvalidOperationException( "crash-always-body" ), appVersion: "1.2.3" );
			await HackLogger.FlushAsync();

			Assert.NotNull( dumpPath );
			Assert.True( File.Exists( dumpPath ) );

			string combined = this.ReadAllLogs( out _ );
			Assert.DoesNotContain( "debug-suppressed", combined );
			Assert.DoesNotContain( "info-suppressed", combined );
			Assert.DoesNotContain( "warn-suppressed", combined );
			Assert.Contains( "error-always-written", combined );
			Assert.Contains( "critical-always-written", combined );
			Assert.Contains( "crash-always-body", combined );
		} finally {
			Environment.SetEnvironmentVariable( HackLogger.LogLevelEnvVar, previousEnv );
		}
	}

	[Fact]
	public void ApplyGeneralLoggingOptIn_HonorsEnvOverrideAndTogglesInformationWhenUnset()
	{
		string? previousEnv = Environment.GetEnvironmentVariable( HackLogger.LogLevelEnvVar );
		try {
			Environment.SetEnvironmentVariable( HackLogger.LogLevelEnvVar, null );
			HackLogger.ApplyGeneralLoggingOptIn( enabled: false );
			Assert.Equal( HackLogLevel.Error, HackLogger.MinimumLevel );
			Assert.False( HackLogger.IsGeneralLoggingEnabled );

			HackLogger.ApplyGeneralLoggingOptIn( enabled: true );
			Assert.Equal( HackLogLevel.Information, HackLogger.MinimumLevel );
			Assert.True( HackLogger.IsGeneralLoggingEnabled );

			Environment.SetEnvironmentVariable( HackLogger.LogLevelEnvVar, "Warning" );
			HackLogger.ApplyGeneralLoggingOptIn( enabled: true );
			Assert.Equal( HackLogLevel.Warning, HackLogger.MinimumLevel );

			Environment.SetEnvironmentVariable( HackLogger.LogLevelEnvVar, "Debug" );
			HackLogger.ApplyGeneralLoggingOptIn( enabled: false );
			Assert.Equal( HackLogLevel.Debug, HackLogger.MinimumLevel );
		} finally {
			Environment.SetEnvironmentVariable( HackLogger.LogLevelEnvVar, previousEnv );
		}
	}

	[Fact]
	public void BuildDiagnosticSummary_IncludesGeneralLoggingState()
	{
		HackLogger.Configure( this._tempDir.Path, HackLogLevel.Error );
		string disabledSummary = HackLogger.BuildDiagnosticSummary( clientVersion: "1.0.0" );
		Assert.Contains( "General Logging: Disabled", disabledSummary );

		HackLogger.Configure( this._tempDir.Path, HackLogLevel.Information );
		string enabledSummary = HackLogger.BuildDiagnosticSummary( clientVersion: "1.0.0" );
		Assert.Contains( "General Logging: Enabled", enabledSummary );
	}
}