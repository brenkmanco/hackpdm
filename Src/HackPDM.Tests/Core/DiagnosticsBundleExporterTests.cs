using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace HackPDM.Tests.Core;

[Collection( SharedStateCollection.Name )]
public sealed class DiagnosticsBundleExporterTests : IDisposable
{
	private readonly TempDir _tempDir = new( "diag-bundle" );
	private readonly OdooDefaults _prevOdooDefaults;
	private readonly HackDefaults _prevHackDefaults;

	public DiagnosticsBundleExporterTests()
	{
		this._prevOdooDefaults = OdooDefaults.Instance;
		this._prevHackDefaults = HackDefaults.Instance;
		OdooDefaults.Instance = new OdooDefaults();
		HackDefaults.Instance = new HackDefaults();
	}

	public void Dispose()
	{
		TestKit.TryIgnore( () => HackLogger.FlushAsync().GetAwaiter().GetResult() );
		HackLogger.ResetToDefaults();
		OdooDefaults.Instance = this._prevOdooDefaults;
		HackDefaults.Instance = this._prevHackDefaults;
		this._tempDir.Dispose();
	}

	[Theory]
	[InlineData( null )]
	[InlineData( "" )]
	[InlineData( "   " )]
	public async Task ExportAsync_BlankDestination_ThrowsArgumentException( string? destination )
	{
		await Assert.ThrowsAnyAsync<ArgumentException>(
			() => DiagnosticsBundleExporter.ExportAsync( destination! ) );
	}

	[Fact]
	public async Task ExportAsync_MissingLogAndConfigDirectories_ProducesValidZipWithSummary()
	{
		string missingLogs = this._tempDir.Combine( "missing-logs" );
		string missingConfig = this._tempDir.Combine( "missing-config" );
		string zipPath = this._tempDir.Combine( "out", "bundle.zip" );

		DiagnosticsBundleResult result = await DiagnosticsBundleExporter.ExportAsync(
			zipPath,
			new DiagnosticsBundleOptions
			{
				LogDirectory = missingLogs,
				ConfigDirectory = missingConfig,
				FlushLogger = false,
			} );

		Assert.Equal( Path.GetFullPath( zipPath ), result.ArchivePath );
		Assert.Equal( 0, result.LogFilesIncluded );
		Assert.Equal( 0, result.ConfigFilesIncluded );
		Assert.Equal( 0, result.SkippedFiles );
		Assert.True( result.BytesWritten > 0 );
		Assert.True( File.Exists( result.ArchivePath ) );

		using ZipArchive archive = ZipFile.OpenRead( result.ArchivePath );
		ZipArchiveEntry? summaryEntry = archive.GetEntry( "summary.json" );
		Assert.NotNull( summaryEntry );
		Assert.Single( archive.Entries );
	}

	[Fact]
	public async Task ExportAsync_IncludesLogsCrashDumpsConfigAndRedactedSummary()
	{
		string logDir = this._tempDir.SubDir( "logs" );
		string configDir = this._tempDir.SubDir( "config" );
		string vaultDir = this._tempDir.SubDir( "vault" );
		string zipPath = this._tempDir.Combine( "export", "diagnostics.zip" );

		OdooDefaults.Instance.OdooUrl = "https://alice:TopSecretUrlPass@odoo.example.com:8069";
		OdooDefaults.Instance.OdooDb = "prod_pdm";
		OdooDefaults.Instance.OdooUser = "alice";
		OdooDefaults.Instance.OdooPass = "OdooPasswordNeverExported!";
		HackDefaults.Instance.PwaPathAbsolute = vaultDir;

		File.WriteAllText(
			Path.Combine( logDir, "hackpdm-20261216.log" ),
			"2026-12-16 INF login password=LogSecretPass123 url=https://user:secret@host/api" );
		File.WriteAllText(
			Path.Combine( logDir, "crash-20261216-010203-000-deadbeef.log" ),
			"Crash dump api_key=ak_live_crash_999 swdocmgr_key=\"SWK_CRASH_123\"" );
		File.WriteAllText(
			Path.Combine( logDir, "notes.txt" ),
			"Diagnostic note ok" );
		File.WriteAllText(
			Path.Combine( logDir, "ignored.bin" ),
			"binary-data" );

		File.WriteAllText(
			Path.Combine( configDir, "settings.json" ),
			"{\"OdooAddress\":\"odoo.example.com\",\"password\":\"JsonSecretPass\",\"api_key\":\"ak_cfg_777\"}" );
		string nestedConfigDir = Directory.CreateDirectory( Path.Combine( configDir, "themes" ) ).FullName;
		File.WriteAllText(
			Path.Combine( nestedConfigDir, "custom.json" ),
			"{\"swdocmgr_key\":\"SWK_CFG_888\",\"endpoint\":\"https://user:secret@host:8069\"}" );
		File.WriteAllText(
			Path.Combine( configDir, "ignored.txt" ),
			"not-json" );

		DiagnosticsBundleResult result = await DiagnosticsBundleExporter.ExportAsync(
			zipPath,
			new DiagnosticsBundleOptions
			{
				LogDirectory = logDir,
				ConfigDirectory = configDir,
				FlushLogger = false,
				RuntimeMetadata = new Dictionary<string, string?>
				{
					[ "mode" ] = "interactive",
					[ "swdocmgr_key" ] = "SWK_META_SHOULD_REDACT",
					[ "api_key" ] = "ak_meta_secret",
				},
			} );

		Assert.Equal( 3, result.LogFilesIncluded );
		Assert.Equal( 2, result.ConfigFilesIncluded );
		Assert.Equal( 0, result.SkippedFiles );
		Assert.True( result.BytesWritten > 0 );

		using ZipArchive archive = ZipFile.OpenRead( result.ArchivePath );
		Assert.NotNull( archive.GetEntry( "summary.json" ) );
		Assert.NotNull( archive.GetEntry( "logs/hackpdm-20261216.log" ) );
		Assert.NotNull( archive.GetEntry( "logs/crash-20261216-010203-000-deadbeef.log" ) );
		Assert.NotNull( archive.GetEntry( "logs/notes.txt" ) );
		Assert.Null( archive.GetEntry( "logs/ignored.bin" ) );
		Assert.NotNull( archive.GetEntry( "config/settings.json" ) );
		Assert.NotNull( archive.GetEntry( "config/themes/custom.json" ) );
		Assert.Null( archive.GetEntry( "config/ignored.txt" ) );

		string summaryText = ReadEntryText( archive, "summary.json" );
		using JsonDocument summaryDoc = JsonDocument.Parse( summaryText );
		JsonElement root = summaryDoc.RootElement;

		Assert.True( DateTimeOffset.TryParse( root.GetProperty( "timestampUtc" ).GetString(), out _ ) );
		Assert.Equal( ClientUpdate.CurrentText, root.GetProperty( "clientVersion" ).GetString() );
		Assert.Equal( ClientUpdate.CurrentRuntimeIdentifier(), root.GetProperty( "runtimeIdentifier" ).GetString() );
		Assert.Equal( RuntimeInformation.FrameworkDescription, root.GetProperty( "frameworkDescription" ).GetString() );
		Assert.Equal( RuntimeInformation.OSDescription.Trim(), root.GetProperty( "osDescription" ).GetString() );
		Assert.Equal( RuntimeInformation.OSArchitecture.ToString(), root.GetProperty( "osArchitecture" ).GetString() );
		Assert.Equal( CrossPlatformCredentialManager.StoreName, root.GetProperty( "credentialStoreName" ).GetString() );
		Assert.Equal( CrossPlatformCredentialManager.IsDegraded, root.GetProperty( "credentialStoreDegraded" ).GetBoolean() );
		Assert.Equal( HackLogger.LogDirectory, root.GetProperty( "logDirectory" ).GetString() );
		Assert.Equal( HackLogger.RecentErrorCount, root.GetProperty( "recentErrorCount" ).GetInt32() );
		Assert.EndsWith( SingleInstanceGuard.LockFileName, root.GetProperty( "singleInstanceLockPath" ).GetString(), StringComparison.Ordinal );

		JsonElement odooJson = root.GetProperty( "odoo" );
		Assert.Equal( "https://[REDACTED]@odoo.example.com:8069", odooJson.GetProperty( "url" ).GetString() );
		Assert.Equal( "prod_pdm", odooJson.GetProperty( "database" ).GetString() );
		Assert.Equal( "alice", odooJson.GetProperty( "user" ).GetString() );
		Assert.True( odooJson.GetProperty( "enforceSandboxIsolation" ).GetBoolean() );
		Assert.True( odooJson.TryGetProperty( "protocolVersion", out _ ) );
		Assert.True( odooJson.TryGetProperty( "restrictTypes", out _ ) );
		Assert.True( odooJson.TryGetProperty( "restrictProperties", out _ ) );

		JsonElement hackJson = root.GetProperty( "hack" );
		Assert.Equal( vaultDir, hackJson.GetProperty( "vaultPath" ).GetString() );

		JsonElement metaJson = root.GetProperty( "runtimeMetadata" );
		Assert.Equal( "interactive", metaJson.GetProperty( "mode" ).GetString() );
		Assert.Equal( "[REDACTED]", metaJson.GetProperty( "swdocmgr_key" ).GetString() );
		Assert.Equal( "[REDACTED]", metaJson.GetProperty( "api_key" ).GetString() );

		string[] forbiddenSecrets =
		[
			"TopSecretUrlPass",
			"OdooPasswordNeverExported!",
			"LogSecretPass123",
			"user:secret",
			"ak_live_crash_999",
			"SWK_CRASH_123",
			"JsonSecretPass",
			"ak_cfg_777",
			"SWK_CFG_888",
			"SWK_META_SHOULD_REDACT",
			"ak_meta_secret",
		];

		foreach( ZipArchiveEntry entry in archive.Entries ) {
			string content = ReadEntryText( archive, entry.FullName );
			Assert.All( forbiddenSecrets, secret => Assert.DoesNotContain( secret, content, StringComparison.Ordinal ) );
		}

		string archivedLog = ReadEntryText( archive, "logs/hackpdm-20261216.log" );
		Assert.Contains( "https://[REDACTED]@host/api", archivedLog );
		Assert.Contains( "password=[REDACTED]", archivedLog );

		string archivedConfig = ReadEntryText( archive, "config/themes/custom.json" );
		Assert.Contains( "https://[REDACTED]@host:8069", archivedConfig );
		Assert.Contains( "[REDACTED]", archivedConfig );
	}

	[Fact]
	public async Task ExportAsync_LockedActiveLogFileWithFileShareReadWrite_ExportsWithoutThrowing()
	{
		string logDir = this._tempDir.SubDir( "locked-logs" );
		string configDir = this._tempDir.SubDir( "empty-config" );
		string activeLogPath = Path.Combine( logDir, "hackpdm-active.log" );
		string zipPath = this._tempDir.Combine( "locked-bundle.zip" );

		using FileStream activeWriter = new(
			activeLogPath,
			FileMode.OpenOrCreate,
			FileAccess.ReadWrite,
			FileShare.ReadWrite );
		using StreamWriter textWriter = new( activeWriter, Encoding.UTF8, leaveOpen: true );
		await textWriter.WriteLineAsync( "Active line 1 password=ActiveSecret" );
		await textWriter.FlushAsync();

		DiagnosticsBundleResult result = await DiagnosticsBundleExporter.ExportAsync(
			zipPath,
			new DiagnosticsBundleOptions
			{
				LogDirectory = logDir,
				ConfigDirectory = configDir,
				FlushLogger = false,
			} );

		Assert.Equal( 1, result.LogFilesIncluded );
		Assert.Equal( 0, result.SkippedFiles );

		using ZipArchive archive = ZipFile.OpenRead( result.ArchivePath );
		string exportedLog = ReadEntryText( archive, "logs/hackpdm-active.log" );
		Assert.Contains( "Active line 1", exportedLog );
		Assert.DoesNotContain( "ActiveSecret", exportedLog );
		Assert.Contains( "[REDACTED]", exportedLog );
	}

	[Fact]
	public async Task ExportAsync_EnforcesMaxFileBytesAndMaxTotalBytesAndSkipsOverflowingFiles()
	{
		string logDir = this._tempDir.SubDir( "capped-logs" );
		string configDir = this._tempDir.SubDir( "capped-config" );
		string zipPath = this._tempDir.Combine( "capped-bundle.zip" );

		DateTime oldStamp = new( 2026, 12, 10, 12, 0, 0, DateTimeKind.Utc );
		DateTime newStamp = new( 2026, 12, 16, 12, 0, 0, DateTimeKind.Utc );

		string oversizedLog = Path.Combine( logDir, "oversized.log" );
		File.WriteAllText( oversizedLog, new string( 'X', 250 ) );
		File.SetLastWriteTimeUtc( oversizedLog, newStamp );

		string newestSmallLog = Path.Combine( logDir, "newest.log" );
		File.WriteAllText( newestSmallLog, new string( 'N', 60 ) );
		File.SetLastWriteTimeUtc( newestSmallLog, newStamp );

		string olderSmallLog = Path.Combine( logDir, "older.log" );
		File.WriteAllText( olderSmallLog, new string( 'O', 60 ) );
		File.SetLastWriteTimeUtc( olderSmallLog, oldStamp );

		File.WriteAllText( Path.Combine( configDir, "small.json" ), "{\"ok\":true}" );

		DiagnosticsBundleResult result = await DiagnosticsBundleExporter.ExportAsync(
			zipPath,
			new DiagnosticsBundleOptions
			{
				LogDirectory = logDir,
				ConfigDirectory = configDir,
				FlushLogger = false,
				MaxFileBytes = 100,
				MaxTotalBytes = 90,
			} );

		Assert.Equal( 1, result.LogFilesIncluded );
		Assert.Equal( 1, result.ConfigFilesIncluded );
		Assert.Equal( 2, result.SkippedFiles );

		using ZipArchive archive = ZipFile.OpenRead( result.ArchivePath );
		Assert.NotNull( archive.GetEntry( "logs/newest.log" ) );
		Assert.Null( archive.GetEntry( "logs/oversized.log" ) );
		Assert.Null( archive.GetEntry( "logs/older.log" ) );
		Assert.NotNull( archive.GetEntry( "config/small.json" ) );
	}

	[Fact]
	public async Task ExportAsync_DefaultLogDirectory_FlushesHackLoggerAndOverwritesAtomically()
	{
		string logDir = this._tempDir.SubDir( "default-logs" );
		string configDir = this._tempDir.SubDir( "default-config" );
		string outDir = this._tempDir.SubDir( "out" );
		string zipPath = Path.Combine( outDir, "bundle.zip" );
		File.WriteAllText( zipPath, "stale-placeholder" );

		HackLogger.Configure( logDir, HackLogLevel.Information );
		HackLogger.Info( "DiagTest", "Flushed log line password=FlushSecret42" );

		DiagnosticsBundleResult result = await DiagnosticsBundleExporter.ExportAsync(
			zipPath,
			new DiagnosticsBundleOptions
			{
				ConfigDirectory = configDir,
				FlushLogger = true,
			} );

		Assert.True( result.LogFilesIncluded >= 1 );
		Assert.Empty( Directory.GetFiles( outDir, "*.tmp" ) );

		using ZipArchive archive = ZipFile.OpenRead( result.ArchivePath );
		ZipArchiveEntry? logEntry = archive.Entries.FirstOrDefault( static e => e.FullName.StartsWith( "logs/hackpdm-", StringComparison.Ordinal ) );
		Assert.NotNull( logEntry );
		string text = ReadEntryText( archive, logEntry.FullName );
		Assert.Contains( "Flushed log line", text );
		Assert.DoesNotContain( "FlushSecret42", text );
		Assert.Contains( "[REDACTED]", text );
	}

	[Fact]
	public async Task ExportAsync_SkipsSymlinksWhenSupportedByPlatform()
	{
		string logDir = this._tempDir.SubDir( "symlink-logs" );
		string configDir = this._tempDir.SubDir( "symlink-config" );
		string outsideFile = this._tempDir.WriteText( "outside-secret.log", "outside-secret-payload" );
		string linkPath = Path.Combine( logDir, "linked.log" );

		if( !SymlinkVaultScope.TryLinkFile( linkPath, outsideFile ) ) {
			return;
		}

		File.WriteAllText( Path.Combine( logDir, "real.log" ), "real-log-line" );
		string zipPath = this._tempDir.Combine( "symlink-bundle.zip" );

		DiagnosticsBundleResult result = await DiagnosticsBundleExporter.ExportAsync(
			zipPath,
			new DiagnosticsBundleOptions
			{
				LogDirectory = logDir,
				ConfigDirectory = configDir,
				FlushLogger = false,
			} );

		Assert.Equal( 1, result.LogFilesIncluded );
		Assert.Equal( 1, result.SkippedFiles );

		using ZipArchive archive = ZipFile.OpenRead( result.ArchivePath );
		Assert.NotNull( archive.GetEntry( "logs/real.log" ) );
		Assert.Null( archive.GetEntry( "logs/linked.log" ) );
	}

	private static string ReadEntryText( ZipArchive archive, string fullName )
	{
		ZipArchiveEntry? entry = archive.GetEntry( fullName );
		Assert.NotNull( entry );
		using Stream stream = entry.Open();
		using StreamReader reader = new( stream, Encoding.UTF8 );
		return reader.ReadToEnd();
	}
}