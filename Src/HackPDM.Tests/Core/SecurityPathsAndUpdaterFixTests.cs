using System.Net;
using System.Security.Cryptography;

using HackPDM.Core.Automation;

namespace HackPDM.Tests.Core;

/// <summary>Behavioral regression tests for Critical/High findings #1, #2, #3, and #13.</summary>
[Collection( SharedStateCollection.Name )]
public sealed class SecurityPathsAndUpdaterFixTests : IDisposable
{
	private const string ValidSha = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
	private readonly TempDir _dir = new( "sec-paths-updater" );

	public void Dispose()
	{
		this._dir.Dispose();
	}

	// ------------------------------------------------------------------ #1: PwaPaths containment & traversal

	[Fact]
	public void PwaPaths_ResolveInsideRoot_RejectsRootedRelativePaths()
	{
		using SymlinkVaultScope scope = new( "resolve-rooted" );
		string vaultFile = scope.WriteVault( "inside.txt", "data" );

		Assert.Null( PwaPaths.ResolveInsideRoot( scope.Vault, scope.Vault, allowRoot: true ) );
		Assert.Null( PwaPaths.ResolveInsideRoot( scope.Vault, vaultFile, allowRoot: true ) );
		Assert.Null( PwaPaths.ResolveInsideRoot( scope.Vault, scope.Outside, allowRoot: true ) );
		Assert.Null( PwaPaths.ResolveInsideRoot( scope.Vault, "/etc/passwd", allowRoot: true ) );
		Assert.Null( PwaPaths.ResolveRelativeInRoot( scope.Vault, vaultFile, matchExistingCase: true, allowRoot: true ) );

		if( OperatingSystem.IsWindows() ) {
			Assert.Null( PwaPaths.ResolveInsideRoot( scope.Vault, @"\Windows\win.ini", allowRoot: true ) );
			Assert.Null( PwaPaths.ResolveInsideRoot( scope.Vault, @"C:\Windows\win.ini", allowRoot: true ) );
			Assert.Null( PwaPaths.ResolveInsideRoot( scope.Vault, @"\\server\share\file.txt", allowRoot: true ) );
		}

		Assert.Equal( vaultFile, PwaPaths.ResolveInsideRoot( scope.Vault, "inside.txt", allowRoot: false ) );
	}

	[SymlinkFact]
	public void PwaPaths_ResolveInsideRoot_RejectsDotDotCollapseThroughSymlink()
	{
		using SymlinkVaultScope scope = new( "resolve-sym-dotdot" );
		Directory.CreateDirectory( Path.Combine( scope.Vault, "RealSub" ) );
		string outsideSub = Directory.CreateDirectory( Path.Combine( scope.Outside, "sub" ) ).FullName;
		scope.WriteOutside( "secret.txt", "TOP_SECRET" );
		string normalFile = scope.WriteVault( "normal.txt", "NORMAL" );
		scope.RequireLinkDir( "EscapeSub", outsideSub );

		string escapeSecretRel = Path.Combine( "EscapeSub", "..", "secret.txt" );
		string escapeDirRel = Path.Combine( "EscapeSub", ".." );

		Assert.Null( PwaPaths.ResolveInsideRoot( scope.Vault, escapeSecretRel, allowRoot: false ) );
		Assert.Null( PwaPaths.ResolveInsideRoot( scope.Vault, escapeDirRel, allowRoot: true ) );
		Assert.Null( PwaPaths.ResolveRelativeInRoot( scope.Vault, escapeSecretRel, matchExistingCase: true, allowRoot: false ) );

		string safeRel = Path.Combine( "RealSub", "..", "normal.txt" );
		Assert.Null( PwaPaths.ResolveInsideRoot( scope.Vault, safeRel, allowRoot: false ) );
		Assert.Equal( normalFile, PwaPaths.ResolveInsideRoot( scope.Vault, "normal.txt", allowRoot: false ) );
	}

	[Theory]
	[InlineData( "root / symlink_dir/../secret.txt", true )]
	[InlineData( "root / ../secret.txt", true )]
	[InlineData( "root / a / ./secret.txt", true )]
	[InlineData( "root / a/./b", true )]
	[InlineData( "root / a/.. / secret.txt", true )]
	[InlineData( "root / .. / secret.txt", true )]
	[InlineData( "root / a / b.txt", false )]
	[InlineData( "root / a/b", false )]
	[InlineData( "root / v1.2 / part..sldprt", false )]
	public void PwaPaths_ContainsTraversalSegment_SplitsAllSeparatorsIncludingMixedSpacedAndForwardSlash(
		string serverPath, bool expectedTraversal )
	{
		using PwaScope scope = new();
		Assert.Equal( expectedTraversal, PwaPaths.ContainsTraversalSegment( serverPath ) );
		if( expectedTraversal ) {
			Assert.Null( PwaPaths.ToAbsolute( serverPath ) );
		}
	}

	// ------------------------------------------------------------------ #2: Automation settings.get & session.lookups

	[Theory]
	[InlineData( "SwLicenseKey" )]
	[InlineData( "swdocmgr_key" )]
	[InlineData( "OdooPass" )]
	[InlineData( "SavedProfiles" )]
	[InlineData( "AutomationBridgeEnabled" )]
	[InlineData( "AuthToken" )]
	[InlineData( "ApiKey" )]
	[InlineData( "ClientSecret" )]
	[InlineData( "UserPassword" )]
	[InlineData( "PrivateKey" )]
	[InlineData( "OdooAddress" )]
	[InlineData( "PWAPathAbsolute" )]
	[InlineData( "TemporaryPath" )]
	public async Task SettingsGet_BlocksSecuritySensitiveKeys_EvenInReadOnlyMode( string sensitiveKey )
	{
		InMemorySettingsProvider settings = new();
		settings.Set( sensitiveKey, JsonSerializer.SerializeToElement( "SUPER-SECRET-VALUE" ) );
		settings.Set( "Theme", JsonSerializer.SerializeToElement( "Dark" ) );

		AutomationRegistry registry = AutomationTestKit.CreateCoreRegistry(
			new CoreAutomationServices
			{
				Workflow = static () => new FakeWorkflowService(),
				Settings = settings,
			},
			allowDestructive: false );
		registry.Policy = new AutomationPolicy { ReadOnly = true, AllowDestructive = false };

		await registry.InvokeErrorAsync(
			"settings.get",
			JsonSerializer.Serialize( new { key = sensitiveKey } ),
			AutomationErrorCodes.Disabled );

		JsonNode benign = await registry.InvokeOkAsync(
			"settings.get",
			"""{"key":"Theme"}""" );
		Assert.True( benign[ "exists" ]!.GetValue<bool>() );
		Assert.Equal( "Dark", benign[ "value" ]!.GetValue<string>() );
	}

	[Fact]
	public async Task SessionLookups_FiltersSensitiveHpSettings_WithoutMutatingCache()
	{
		OdooDefaults odoo = OdooDefaults.Instance;
		OdooLookupCache? prevLookups = odoo.Lookups;
		try {
			HpSetting[] rawSettings =
			[
				new HpSetting { id = 1, name = PdmConstants.SwKeyName, char_value = "PLAINTEXT-SW-LICENSE-KEY" },
				new HpSetting { id = 2, name = "external_api_token", char_value = "TOK-999" },
				new HpSetting { id = 3, name = "oauth_client_secret", char_value = "SEC-888" },
				new HpSetting { id = 4, name = PdmConstants.ClientVersionKey, char_value = ">=1.1.0" },
				new HpSetting { id = 5, name = PdmConstants.RestrictTypesKey, bool_value = true },
			];
			odoo.Lookups = new OdooLookupCache {
				HpSettings = rawSettings,
				SwApi = "PLAINTEXT-SW-LICENSE-KEY",
			};

			AutomationRegistry registry = AutomationTestKit.CreateCoreRegistry(
				new CoreAutomationServices { Workflow = static () => new FakeWorkflowService() },
				allowDestructive: false,
				isLoggedIn: true );
			registry.Policy = new AutomationPolicy { ReadOnly = true, AllowDestructive = false };

			JsonNode lookups = await registry.InvokeOkAsync(
				"session.lookups",
				"""{"tables":["settings"]}""" );
			string json = lookups.ToJsonString();

			Assert.DoesNotContain( "PLAINTEXT-SW-LICENSE-KEY", json, StringComparison.Ordinal );
			Assert.DoesNotContain( "TOK-999", json, StringComparison.Ordinal );
			Assert.DoesNotContain( "SEC-888", json, StringComparison.Ordinal );
			Assert.DoesNotContain( PdmConstants.SwKeyName, json, StringComparison.OrdinalIgnoreCase );

			JsonArray settingsArr = lookups[ "settings" ]!.AsArray();
			Assert.Equal( 2, settingsArr.Count );
			string[] returnedNames = settingsArr.Select( static n => n![ "name" ]!.GetValue<string>() ).ToArray();
			Assert.Contains( PdmConstants.ClientVersionKey, returnedNames );
			Assert.Contains( PdmConstants.RestrictTypesKey, returnedNames );

			// Cached server lookups remain intact for internal Core consumers.
			Assert.Equal( 5, odoo.HpSettings!.Length );
			Assert.Equal( "PLAINTEXT-SW-LICENSE-KEY", odoo.SwApi );
		} finally {
			odoo.Lookups = prevLookups;
		}
	}

	// ------------------------------------------------------------------ #3: Automation entries.preview local_path

	[Fact]
	public async Task EntriesPreview_LocalPath_RejectsOffVaultRelativeUncAndDirectory_AllowsVaultFile()
	{
		using SymlinkVaultScope scope = new( "auto-preview-local" );
		string vaultPart = scope.WriteVault( "part.sldprt", "cad-bytes" );
		string vaultSubDir = Directory.CreateDirectory( Path.Combine( scope.Vault, "folder" ) ).FullName;
		string outsidePart = scope.WriteOutside( "outside.sldprt", "secret-cad" );

		RecordingLocalPreviewDetails details = new();
		AutomationRegistry registry = AutomationTestKit.CreateCoreRegistry(
			new CoreAutomationServices
			{
				Workflow = static () => new FakeWorkflowService(),
				EntryDetails = details,
			},
			allowDestructive: false );
		registry.Policy = new AutomationPolicy { ReadOnly = true, AllowDestructive = false };

		string[] blockedPaths =
		[
			outsidePart,
			Path.Combine( scope.Vault, "..", "outside", "outside.sldprt" ),
			"relative/part.sldprt",
			@"\\attacker.invalid\share\part.sldprt",
			"//attacker.invalid/share/part.sldprt",
			vaultSubDir,
		];

		foreach( string blocked in blockedPaths ) {
			await registry.InvokeErrorAsync(
				"entries.preview",
				JsonSerializer.Serialize( new { local_path = blocked } ),
				AutomationErrorCodes.InvalidArguments );
		}
		Assert.Empty( details.RequestedLocalPaths );

		JsonNode ok = await registry.InvokeOkAsync(
			"entries.preview",
			JsonSerializer.Serialize( new { local_path = vaultPart } ) );
		Assert.Equal( "image/png", ok[ "mimeType" ]!.GetValue<string>() );
		Assert.Single( details.RequestedLocalPaths );
		Assert.Equal( vaultPart, details.RequestedLocalPaths[ 0 ] );
	}

	[SymlinkFact]
	public async Task EntriesPreview_LocalPath_RejectsSymlinksAndDotDotThroughSymlink()
	{
		using SymlinkVaultScope scope = new( "auto-preview-local-sym" );
		string outsidePart = scope.WriteOutside( "secret.sldprt", "secret-cad" );
		string outsideSub = Directory.CreateDirectory( Path.Combine( scope.Outside, "sub" ) ).FullName;
		_ = scope.WriteVault( "normal.sldprt", "normal-cad" );
		scope.RequireLinkFile( "linked.sldprt", outsidePart );
		scope.RequireLinkDir( "EscapeDir", outsideSub );

		RecordingLocalPreviewDetails details = new();
		AutomationRegistry registry = AutomationTestKit.CreateCoreRegistry(
			new CoreAutomationServices
			{
				Workflow = static () => new FakeWorkflowService(),
				EntryDetails = details,
			},
			allowDestructive: false );
		registry.Policy = new AutomationPolicy { ReadOnly = true, AllowDestructive = false };

		string[] blockedPaths =
		[
			Path.Combine( scope.Vault, "linked.sldprt" ),
			Path.Combine( scope.Vault, "EscapeDir", "secret.sldprt" ),
			Path.Combine( scope.Vault, "EscapeDir", "..", "normal.sldprt" ),
		];

		foreach( string blocked in blockedPaths ) {
			await registry.InvokeErrorAsync(
				"entries.preview",
				JsonSerializer.Serialize( new { local_path = blocked } ),
				AutomationErrorCodes.InvalidArguments );
		}
		Assert.Empty( details.RequestedLocalPaths );
	}

	// ------------------------------------------------------------------ #13: ClientUpdate semver, clauses & download security

	[Fact]
	public void ResolveServerUpdateInfo_SemVerStringOverloads_DetectStableUpdateFromPrerelease()
	{
		const string manifestJson = $$"""
			{
			  "schema": 1,
			  "required_version": ">=1.2.0-rc1",
			  "editions": {
			    "lite": {
			      "latest_version": "1.2.0",
			      "packages": {
			        "win-x64": { "url": "https://example.com/HackPDM-1.2.0-win-x64-setup.exe", "sha256": "{{ValidSha}}" }
			      }
			    }
			  }
			}
			""";

		// Legacy scalar: 1.2.0-rc1 sees stable 1.2.0 as newer.
		UpdateInfo? scalarUpdate = ClientUpdate.ResolveServerUpdateInfo(
			"1.2.0-rc1",
			">=1.2.0-rc1",
			"1.2.0",
			"https://example.com/HackPDM-1.2.0-win-x64-setup.exe",
			ValidSha,
			isMandatory: false,
			out string? scalarReason );
		Assert.Null( scalarReason );
		Assert.NotNull( scalarUpdate );
		Assert.Equal( "1.2.0", scalarUpdate.Version );

		// Manifest: 1.2.0-rc1 sees stable 1.2.0 as newer.
		UpdateInfo? manifestUpdate = ClientUpdate.ResolveServerUpdateInfo(
			"1.2.0-rc1",
			requiredRequirement: null,
			clientReleasesJson: manifestJson,
			legacyLatestVersion: null,
			legacyDownloadUrl: null,
			legacyRawSha256: null,
			isMandatory: false,
			out string? manifestReason,
			runtimeIdentifier: "win-x64" );
		Assert.Null( manifestReason );
		Assert.NotNull( manifestUpdate );
		Assert.Equal( "1.2.0", manifestUpdate.Version );

		// Prerelease ordering: 1.2.0-rc.1 -> 1.2.0-rc.2 is newer; stable 1.2.0 -> 1.2.0-rc.1 is not.
		UpdateInfo? nextRc = ClientUpdate.ResolveServerUpdateInfo(
			"1.2.0-rc.1", ">=1.2.0-rc.1", "1.2.0-rc.2",
			"https://example.com/rc2.exe", ValidSha, isMandatory: false, out string? rcReason );
		Assert.Null( rcReason );
		Assert.NotNull( nextRc );
		Assert.Equal( "1.2.0-rc.2", nextRc.Version );

		UpdateInfo? stableToRc = ClientUpdate.ResolveServerUpdateInfo(
			"1.2.0", ">=1.2.0-rc.1", "1.2.0-rc.1",
			"https://example.com/rc1.exe", ValidSha, isMandatory: false, out string? stableReason );
		Assert.Null( stableReason );
		Assert.Null( stableToRc );

		UpdateInfo? samePre = ClientUpdate.ResolveServerUpdateInfo(
			"1.2.0-rc1", ">=1.2.0-rc1", "1.2.0-rc1",
			"https://example.com/rc1.exe", ValidSha, isMandatory: false, out string? sameReason );
		Assert.Null( sameReason );
		Assert.Null( samePre );

		// Invalid current version fails cleanly with a rejection reason.
		UpdateInfo? invalidCurrent = ClientUpdate.ResolveServerUpdateInfo(
			"not-a-semver", ">=1.0.0", "1.2.0",
			"https://example.com/setup.exe", ValidSha, isMandatory: false, out string? invalidReason );
		Assert.Null( invalidCurrent );
		Assert.NotNull( invalidReason );
	}

	[Theory]
	[InlineData( "," )]
	[InlineData( ";;" )]
	[InlineData( " , ; , " )]
	[InlineData( ";" )]
	public void CheckVersion_SeparatorOnlyRequirement_FailsClosed( string requirement )
	{
		VersionCheckResult verResult = ClientUpdate.CheckVersion( new Version( 1, 2, 0 ), requirement );
		Assert.False( verResult.IsAllowed );
		Assert.False( string.IsNullOrWhiteSpace( verResult.Reason ) );

		VersionCheckResult textResult = ClientUpdate.CheckVersion( "1.2.0", requirement );
		Assert.False( textResult.IsAllowed );
		Assert.False( string.IsNullOrWhiteSpace( textResult.Reason ) );
	}

	[Theory]
	[InlineData( "ftp://example.com/HackPDM-setup.exe" )]
	[InlineData( "javascript:alert(1)" )]
	[InlineData( "data:application/octet-stream;base64,QQ==" )]
	[InlineData( "smb://server.invalid/share/HackPDM-setup.exe" )]
	[InlineData( "ms-msdt:/id" )]
	public async Task DownloadInstallerAsync_RejectsUnsupportedUriSchemesCleanly( string unsupportedUrl )
	{
		string target = this._dir.Combine( $"scheme-{Guid.NewGuid():N}" );
		Result<string> result = await ClientUpdate.DownloadInstallerAsync( unsupportedUrl, ValidSha, target );

		Assert.False( result.Ok );
		Assert.Contains( "unsupported", result.Error, StringComparison.OrdinalIgnoreCase );
		Assert.False( Directory.Exists( target ) );
	}

	[Theory]
	[InlineData( "https://example.invalid/releases/.." )]
	[InlineData( "https://example.invalid/releases/." )]
	[InlineData( "https://example.invalid/releases/%2e%2e" )]
	[InlineData( "https://example.invalid/releases/%2e" )]
	[InlineData( "https://example.invalid/releases/..%2foutside.exe" )]
	[InlineData( "https://example.invalid/releases/..%5coutside.exe" )]
	[InlineData( "https://example.invalid/releases/%20%20" )]
	[InlineData( "file:///C:/temp/%2e%2e" )]
	[InlineData( "relative/.." )]
	[InlineData( ".." )]
	public async Task DownloadInstallerAsync_RejectsUnsafeDerivedFileNames( string badSource )
	{
		string target = this._dir.Combine( $"badname-{Guid.NewGuid():N}" );
		Result<string> result = await ClientUpdate.DownloadInstallerAsync( badSource, ValidSha, target );

		Assert.False( result.Ok );
		Assert.False( string.IsNullOrWhiteSpace( result.Error ) );
		Assert.False( Directory.Exists( target ) );
	}

	[Fact]
	public async Task DownloadInstaller_BlocksHttpsDowngradesUnsupportedSchemesAndPrivatePivots_AllowsHttpsToHttps()
	{
		string installerName = OperatingSystem.IsWindows() ? "HackPDM-setup.exe" : "HackPDM-setup.tar.gz";
		byte[] payload = RandomNumberGenerator.GetBytes( 16_384 );
		string expectedSha = Convert.ToHexStringLower( SHA256.HashData( payload ) );

		// HTTPS -> non-loopback HTTP downgrade must be rejected without contacting the HTTP target.
		RecordingHttpHandler downgradeHandler = new( _ =>
		{
			HttpResponseMessage resp = new( HttpStatusCode.Found );
			resp.Headers.Location = new Uri( $"http://attacker.invalid/{installerName}" );
			return resp;
		} );
		Result<string> downgradeRes = await ClientUpdate.DownloadInstallerWithHandlerAsync(
			$"https://releases.example/{installerName}",
			expectedSha,
			downgradeHandler,
			this._dir.Combine( "downgrade-http" ) );
		Assert.False( downgradeRes.Ok );
		Assert.Contains( "disallowed URL", downgradeRes.Error, StringComparison.OrdinalIgnoreCase );
		Assert.Single( downgradeHandler.Requests );

		// HTTPS -> loopback HTTP downgrade must be blocked.
		RecordingHttpHandler loopbackDowngradeHandler = new( _ =>
		{
			HttpResponseMessage resp = new( HttpStatusCode.MovedPermanently );
			resp.Headers.Location = new Uri( $"http://127.0.0.1:8080/{installerName}" );
			return resp;
		} );
		Result<string> loopbackDowngradeRes = await ClientUpdate.DownloadInstallerWithHandlerAsync(
			$"https://releases.example/{installerName}",
			expectedSha,
			loopbackDowngradeHandler,
			this._dir.Combine( "downgrade-loopback" ) );
		Assert.False( loopbackDowngradeRes.Ok );
		Assert.Contains( "disallowed URL", loopbackDowngradeRes.Error, StringComparison.OrdinalIgnoreCase );
		Assert.Single( loopbackDowngradeHandler.Requests );

		// HTTPS -> file:// scheme redirect must be blocked.
		RecordingHttpHandler schemeHandler = new( static _ =>
		{
			HttpResponseMessage resp = new( HttpStatusCode.Found );
			resp.Headers.Location = new Uri( "file:///C:/Windows/win.ini" );
			return resp;
		} );
		Result<string> schemeRes = await ClientUpdate.DownloadInstallerWithHandlerAsync(
			$"https://releases.example/{installerName}",
			expectedSha,
			schemeHandler,
			this._dir.Combine( "redir-file" ) );
		Assert.False( schemeRes.Ok );
		Assert.Contains( "disallowed URL", schemeRes.Error, StringComparison.OrdinalIgnoreCase );
		Assert.Single( schemeHandler.Requests );

		// HTTPS -> HTTPS private/loopback pivot must be blocked.
		RecordingHttpHandler privatePivotHandler = new( _ =>
		{
			HttpResponseMessage resp = new( HttpStatusCode.Found );
			resp.Headers.Location = new Uri( $"https://127.0.0.1/{installerName}" );
			return resp;
		} );
		Result<string> privatePivotRes = await ClientUpdate.DownloadInstallerWithHandlerAsync(
			$"https://releases.example/{installerName}",
			expectedSha,
			privatePivotHandler,
			this._dir.Combine( "redir-private" ) );
		Assert.False( privatePivotRes.Ok );
		Assert.Contains( "loopback", privatePivotRes.Error, StringComparison.OrdinalIgnoreCase );
		Assert.Single( privatePivotHandler.Requests );

		// HTTPS -> HTTPS redirect to another public host succeeds and verifies SHA-256.
		string okDir = this._dir.Combine( "redir-ok" );
		RecordingHttpHandler okHandler = new( req =>
		{
			if( req.RequestUri!.Host == "releases.example" ) {
				HttpResponseMessage redirect = new( HttpStatusCode.Found );
				redirect.Headers.Location = new Uri( $"https://cdn.example/final/{installerName}" );
				return redirect;
			}
			return new HttpResponseMessage( HttpStatusCode.OK ) { Content = new ByteArrayContent( payload ) };
		} );
		Result<string> okRes = await ClientUpdate.DownloadInstallerWithHandlerAsync(
			$"https://releases.example/{installerName}",
			expectedSha,
			okHandler,
			okDir );
		Assert.True( okRes.Ok, okRes.Error );
		Assert.Equal( Path.Combine( okDir, installerName ), okRes.Value );
		Assert.Equal( payload, File.ReadAllBytes( okRes.Value! ) );
		Assert.Equal( 2, okHandler.Requests.Count );

		// Infinite redirect loop is bounded by MaxRedirects.
		RecordingHttpHandler loopHandler = new( _ =>
		{
			HttpResponseMessage redirect = new( HttpStatusCode.Found );
			redirect.Headers.Location = new Uri( $"https://releases.example/loop/{installerName}" );
			return redirect;
		} );
		Result<string> loopRes = await ClientUpdate.DownloadInstallerWithHandlerAsync(
			$"https://releases.example/{installerName}",
			expectedSha,
			loopHandler,
			this._dir.Combine( "redir-loop" ) );
		Assert.False( loopRes.Ok );
		Assert.Contains( "Too many redirects", loopRes.Error, StringComparison.OrdinalIgnoreCase );

		// Plaintext HTTP (even loopback) is refused by DownloadInstallerAsync.
		string httpDir = this._dir.Combine( "plain-http" );
		Result<string> plainHttpRes = await ClientUpdate.DownloadInstallerAsync(
			$"http://127.0.0.1:8080/{installerName}",
			expectedSha,
			httpDir );
		Assert.False( plainHttpRes.Ok );
		Assert.Contains( "http://", plainHttpRes.Error, StringComparison.OrdinalIgnoreCase );
		Assert.False( Directory.Exists( httpDir ) );
	}

	// ------------------------------------------------------------------ helpers

	private sealed class RecordingLocalPreviewDetails : IQueryEntryDetails
	{
		public List<string> RequestedLocalPaths { get; } = [];

		public Task<List<HistoryRow>> GetHistoryAsync( EntryRow entry, CancellationToken token = default )
			=> Task.FromResult<List<HistoryRow>>( [] );
		public Task<List<ParentRow>> GetParentsAsync( EntryRow entry, CancellationToken token = default )
			=> Task.FromResult<List<ParentRow>>( [] );
		public Task<List<ChildrenRow>> GetChildrenAsync( EntryRow entry, CancellationToken token = default )
			=> Task.FromResult<List<ChildrenRow>>( [] );
		public Task<List<PropertiesRow>> GetPropertiesAsync( EntryRow entry, CancellationToken token = default )
			=> Task.FromResult<List<PropertiesRow>>( [] );
		public Task<List<VersionRow>> GetVersionInfoAsync( EntryRow entry, CancellationToken token = default )
			=> Task.FromResult<List<VersionRow>>( [] );
		public ValueTask<byte[]?> GetPreviewImageAsync( int? versionId, CancellationToken token = default )
			=> ValueTask.FromResult<byte[]?>( null );

		public ValueTask<byte[]?> GetLocalPreviewImageAsync( string? filePath, CancellationToken token = default )
		{
			if( filePath is not null ) {
				this.RequestedLocalPaths.Add( filePath );
			}
			return ValueTask.FromResult<byte[]?>( TestKit.MinimalPng );
		}

		public Task<Result<bool>> UploadPreviewImageAsync( int versionId, byte[] imageBytes, CancellationToken token = default )
			=> Task.FromResult( Result<bool>.Success( true ) );
	}

	private sealed class RecordingHttpHandler( Func<HttpRequestMessage, HttpResponseMessage> responder ) : HttpMessageHandler
	{
		public List<Uri> Requests { get; } = [];

		protected override Task<HttpResponseMessage> SendAsync( HttpRequestMessage request, CancellationToken cancellationToken )
		{
			if( request.RequestUri is { } uri ) {
				this.Requests.Add( uri );
			}
			return Task.FromResult( responder( request ) );
		}
	}
}