using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace HackPDM.Tests.Operations;

public class ClientUpdateTests : IDisposable
{
	private const string ValidSha = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
	private static readonly string s_dummySha = new( 'a', 64 );
	private readonly TempDir _dir = new( "update-test" );
	public void Dispose() => this._dir.Dispose();

	[Theory]
	[InlineData( "1.1.0.0", "1.0.0.27", false )]
	[InlineData( "1.1.0.0", "1.1", false )]
	[InlineData( "1.1.0.0", "1.1.0", false )]
	[InlineData( "1.1.0.0", "1.1.0.1", true )]
	[InlineData( "1.1.0.0", "1.2", true )]
	[InlineData( "1.1.0.0", "2.0.0", true )]
	[InlineData( "1.1.0.0", "", false )]
	[InlineData( "1.1.0.0", null, false )]
	[InlineData( "1.1.0.0", "not a version", false )]
	[InlineData( "1.1.0.0", " 1.2.0 ", true )]
	[InlineData( "1.2.0.0", "1.2.0-rc.1", false )]
	[InlineData( "1.1.0.0", "1.2.0-rc.1", true )]
	public void IsOutdated_ComparesWithTheServersMinimum( string current, string? required, bool outdated )
		=> Assert.Equal( outdated, ClientUpdate.IsOutdated( Version.Parse( current ), required ) );

	[Theory]
	[InlineData( "1.2.0-alpha.1", "1.2.0-alpha.2", true )]
	[InlineData( "1.2.0-alpha.2", "1.2.0-beta.1", true )]
	[InlineData( "1.2.0-beta.2", "1.2.0-beta.11", true )]
	[InlineData( "1.2.0-beta.11", "1.2.0-rc.1", true )]
	[InlineData( "1.2.0-rc.1", "1.2.0", true )]
	[InlineData( "1.2.0", "1.2.0-rc.1", false )]
	[InlineData( "1.2.0-1", "1.2.0-alpha", true )]
	[InlineData( "1.2.0-alpha", "1.2.0-alpha.1", true )]
	[InlineData( "1.2.0-rc.1+sha.111", "1.2.0-rc.1+sha.222", false )]
	[InlineData( "1.2.0+sha.111", "1.2.0", false )]
	public void IsOutdated_StringOverload_PreservesPrereleaseSemVerOrdering( string current, string candidate, bool outdated )
		=> Assert.Equal( outdated, ClientUpdate.IsOutdated( current, candidate ) );

	[Theory]
	[InlineData( "1.1.0.0", "1.1.0", true )]
	[InlineData( "1.1.0.0", "1.1", true )]
	[InlineData( "1.1.0.0", "==1.1.0", true )]
	[InlineData( "1.1.0.0", "1.0.0.27", false )]
	[InlineData( "1.1.0.0", "1.2.0", false )]
	[InlineData( "1.1.0.0", ">=1.1.0", true )]
	[InlineData( "1.1.0.0", ">= 1.0.0", true )]
	[InlineData( "1.1.0.0", ">1.1.0", false )]
	[InlineData( "1.2.0.0", ">1.1.0", true )]
	[InlineData( "1.1.0.0", "<=1.1.0", true )]
	[InlineData( "1.1.0.0", "<=1.3.0", true )]
	[InlineData( "1.1.0.0", "<1.1.0", false )]
	[InlineData( "2.0.0.0", "<2.0.0", false )]
	[InlineData( "1.1.0.0", ">=1.1.0, <2.0.0", true )]
	[InlineData( "1.9.5.0", ">=1.1.0, <2.0.0", true )]
	[InlineData( "1.0.9.0", ">=1.1.0, <2.0.0", false )]
	[InlineData( "2.0.0.0", ">=1.1.0, <2.0.0", false )]
	[InlineData( "1.2.0.0", ">=1.1.0 <=1.3.0", true )]
	[InlineData( "1.4.0.0", ">=1.1.0 <=1.3.0", false )]
	[InlineData( "1.1.0.0", "1.1.0 - 1.3.0", true )]
	[InlineData( "1.3.0.0", "1.1.0 - 1.3.0", true )]
	[InlineData( "1.0.9.0", "1.1.0 - 1.3.0", false )]
	[InlineData( "1.3.1.0", "1.1.0 - 1.3.0", false )]
	[InlineData( "1.1.0.0", "", true )]
	[InlineData( "1.1.0.0", null, true )]
	[InlineData( "1.1.0.0", "not-a-version", false )]
	[InlineData( "1.1.0.0", "2.0.0 - 1.0.0", false )]
	public void CheckVersion_SupportsExactAndWorkableRanges( string current, string? requirement, bool expectedAllowed )
	{
		Version v = Version.Parse( current );
		VersionCheckResult result = ClientUpdate.CheckVersion( v, requirement );
		Assert.Equal( expectedAllowed, result.IsAllowed );
		Assert.Equal( !expectedAllowed, ClientUpdate.IsVersionMismatch( v, requirement ) );
		if( !expectedAllowed ) {
			Assert.False( string.IsNullOrWhiteSpace( result.Reason ) );
		}
	}

	[Fact]
	public void CheckVersion_StringOverload_EnforcesPrereleaseBounds()
	{
		Assert.False( ClientUpdate.CheckVersion( "1.2.0-rc.1", ">=1.2.0" ).IsAllowed );
		Assert.True( ClientUpdate.CheckVersion( "1.2.0-rc.1", ">=1.2.0-beta.1" ).IsAllowed );
		Assert.True( ClientUpdate.CheckVersion( "1.2.0", ">=1.2.0-rc.1" ).IsAllowed );
	}

	[Fact]
	public void Current_IsTheBuildVersion()
	{
		Assert.True( ClientUpdate.Current >= new Version( 1, 1 ), ClientUpdate.Current.ToString() );
		Assert.StartsWith( $"{ClientUpdate.Current.Major}.{ClientUpdate.Current.Minor}.", ClientUpdate.CurrentText );
	}

	[Fact]
	public void CurrentRuntimeIdentifier_ReturnsSupportedRid()
	{
		string rid = ClientUpdate.CurrentRuntimeIdentifier();
		Assert.Contains( rid, new[] { "win-x64", "linux-x64", "osx-arm64", "osx-x64" } );
	}

	[Theory]
	[InlineData( "https://github.com/moonxbears/wyrmpdm/releases/tag/v1.3.0", true )]
	[InlineData( "http://intranet.local/releases/v1.3.0", true )]
	[InlineData( "file:///C:/Windows/System32/calc.exe", false )]
	[InlineData( @"\\evil\share\run.exe", false )]
	[InlineData( "javascript:alert(1)", false )]
	[InlineData( "ms-msdt:/id", false )]
	[InlineData( "cmd.exe", false )]
	[InlineData( "", false )]
	[InlineData( null, false )]
	public void TryNormalizeHttpUrl_AllowsStrictlyHttpAndHttps( string? raw, bool expectedAllowed )
	{
		bool ok = ClientUpdate.TryNormalizeHttpUrl( raw, out string? safeUrl );
		Assert.Equal( expectedAllowed, ok );
		if( expectedAllowed ) {
			Assert.NotNull( safeUrl );
		} else {
			Assert.Null( safeUrl );
		}
	}

	[Theory]
	[InlineData( "1.0.0", ">=2.0.0", "1.2.0", "https://example.com/hackpdm-1.2.0.exe", ValidSha, true, null, true )]
	[InlineData( "1.0.0", ">=2.0.0", "not-a-version", "https://example.com/hackpdm.exe", ValidSha, true, null, true )]
	[InlineData( "1.0.0", ">=2.0.0", "2.1 .0", "https://example.com/hackpdm-2.1.0.exe", ValidSha, true, null, true )]
	[InlineData( "1.0.0", ">=2.0.0", "2.1.0", "https://example.com/hackpdm-2.1.0.exe", ValidSha, true, "2.1.0", false )]
	[InlineData( "1.0.0", ">=2.0.0", null, "https://example.com/hackpdm-2.0.0.exe", ValidSha, true, ">=2.0.0", false )]
	[InlineData( "1.2.0", ">=1.1.0, <2.0.0", "2.0.0", "https://example.com/hackpdm-2.0.0.exe", ValidSha, false, null, true )]
	[InlineData( "1.0.0", ">=1.0.0", "1.1.0", null, ValidSha, false, null, false )]
	[InlineData( "1.0.0", ">=1.0.0", "1.1.0", "https://example.com/a.exe", "bad-sha", false, null, false )]
	[InlineData( "1.0.0", ">=1.0.0", "1.1.0", "http://example.com/a.exe", ValidSha, false, null, true )]
	[InlineData( "1.0.0", ">=1.0.0", "1.1.0", "https://example.com/a.bat", ValidSha, false, null, true )]
	public void ResolveServerUpdateInfo_LegacyScalar_ValidatesCompatibilityAndMetadata(
		string currentVersion, string requirement, string? latestVersion, string? downloadUrl,
		string rawSha256, bool isMandatory, string? expectedVersion, bool expectReason )
	{
		UpdateInfo? info = ClientUpdate.ResolveServerUpdateInfo(
			Version.Parse( currentVersion ), requirement, latestVersion,
			downloadUrl, rawSha256, isMandatory, out string? reason );

		if( expectedVersion is not null ) {
			Assert.Null( reason );
			Assert.NotNull( info );
			Assert.Equal( isMandatory, info.IsMandatory );
			Assert.Equal( expectedVersion, info.Version );
		} else {
			Assert.Null( info );
			if( expectReason ) {
				Assert.NotNull( reason );
			}
		}
	}

	[Theory]
	[InlineData( "win-x64", "https://example.com/HackPDM-1.3.0-win-x64-setup.exe" )]
	[InlineData( "linux-x64", "https://example.com/HackPDM-1.3.0-linux-x64.tar.gz" )]
	[InlineData( "osx-arm64", "https://example.com/HackPDM-1.3.0-osx-arm64.tar.gz" )]
	[InlineData( "osx-x64", "https://example.com/HackPDM-1.3.0-osx-x64.tar.gz" )]
	public void ResolveServerUpdateInfo_ClientReleasesJson_SelectsPerRidPackage( string rid, string expectedUrl )
	{
		const string manifestJson = $$"""
			{
			  "schema": 1,
			  "required_version": ">=1.1.0, <2.0.0",
			  "editions": {
			    "lite": {
			      "latest_version": "1.3.0",
			      "release_notes_url": "https://github.com/moonxbears/wyrmpdm/releases/tag/v1.3.0",
			      "packages": {
			        "win-x64": { "url": "https://example.com/HackPDM-1.3.0-win-x64-setup.exe", "sha256": "{{ValidSha}}" },
			        "linux-x64": { "url": "https://example.com/HackPDM-1.3.0-linux-x64.tar.gz", "sha256": "{{ValidSha}}" },
			        "osx-arm64": { "url": "https://example.com/HackPDM-1.3.0-osx-arm64.tar.gz", "sha256": "{{ValidSha}}" },
			        "osx-x64": { "url": "https://example.com/HackPDM-1.3.0-osx-x64.tar.gz", "sha256": "{{ValidSha}}" }
			      }
			    }
			  }
			}
			""";

		UpdateInfo? info = ClientUpdate.ResolveServerUpdateInfo(
			new Version( 1, 1, 0 ),
			requiredRequirement: null,
			clientReleasesJson: manifestJson,
			legacyLatestVersion: "1.2.0",
			legacyDownloadUrl: "https://example.com/legacy.exe",
			legacyRawSha256: ValidSha,
			isMandatory: false,
			out string? rejectionReason,
			runtimeIdentifier: rid );

		Assert.Null( rejectionReason );
		Assert.NotNull( info );
		Assert.Equal( "1.3.0", info.Version );
		Assert.Equal( expectedUrl, info.DownloadUrl );
		Assert.Equal( ValidSha, info.Sha256 );
		Assert.Equal( "https://github.com/moonxbears/wyrmpdm/releases/tag/v1.3.0", info.ReleaseNotesUrl );
		Assert.False( info.IsMandatory );
	}

	[Fact]
	public void ResolveServerUpdateInfo_ClientReleasesJson_PrefersLiteAndFallsBackToFullOrLegacy()
	{
		const string fullOnlyManifest = $$"""
			{
			  "schema": 1,
			  "required_version": ">=1.0.0",
			  "editions": {
			    "lite": {
			      "latest_version": "",
			      "packages": {}
			    },
			    "full": {
			      "latest_version": "1.4.0",
			      "packages": {
			        "linux-x64": { "url": "https://example.com/full-1.4.0-linux-x64.tar.gz", "sha256": "{{ValidSha}}" }
			      }
			    }
			  }
			}
			""";

		// Default edition (null) tries "lite" first, sees empty packages, falls back to "full".
		UpdateInfo? fallbackFull = ClientUpdate.ResolveServerUpdateInfo(
			new Version( 1, 1, 0 ),
			requiredRequirement: null,
			clientReleasesJson: fullOnlyManifest,
			legacyLatestVersion: "1.2.0",
			legacyDownloadUrl: "https://example.com/legacy.exe",
			legacyRawSha256: ValidSha,
			isMandatory: false,
			out string? fullReason,
			edition: null,
			runtimeIdentifier: "linux-x64" );

		Assert.Null( fullReason );
		Assert.NotNull( fallbackFull );
		Assert.Equal( "1.4.0", fallbackFull.Version );
		Assert.Equal( "https://example.com/full-1.4.0-linux-x64.tar.gz", fallbackFull.DownloadUrl );

		// When RID has no package in any edition, falls back seamlessly to legacy scalar hp.settings keys.
		UpdateInfo? fallbackLegacy = ClientUpdate.ResolveServerUpdateInfo(
			new Version( 1, 1, 0 ),
			requiredRequirement: ">=1.0.0",
			clientReleasesJson: fullOnlyManifest,
			legacyLatestVersion: "1.2.5",
			legacyDownloadUrl: "https://example.com/legacy-win.exe",
			legacyRawSha256: ValidSha,
			isMandatory: false,
			out string? legacyReason,
			edition: null,
			runtimeIdentifier: "win-x64" );

		Assert.Null( legacyReason );
		Assert.NotNull( fallbackLegacy );
		Assert.Equal( "1.2.5", fallbackLegacy.Version );
		Assert.Equal( "https://example.com/legacy-win.exe", fallbackLegacy.DownloadUrl );
	}

	[Fact]
	public void ResolveServerUpdateInfo_ClientReleasesJson_UpToDateEditionDoesNotFallBackToLegacy()
	{
		const string manifestJson = $$"""
			{
			  "schema": 1,
			  "required_version": ">=1.0.0",
			  "editions": {
			    "lite": {
			      "latest_version": "1.2.0",
			      "packages": {
			        "win-x64": { "url": "https://example.com/lite-1.2.0-win-x64.exe", "sha256": "{{ValidSha}}" }
			      }
			    },
			    "full": {
			      "latest_version": "1.5.0",
			      "packages": {
			        "win-x64": { "url": "https://example.com/full-1.5.0-win-x64.exe", "sha256": "{{ValidSha}}" }
			      }
			    }
			  }
			}
			""";

		UpdateInfo? info = ClientUpdate.ResolveServerUpdateInfo(
			new Version( 1, 2, 0 ),
			requiredRequirement: ">=1.0.0",
			clientReleasesJson: manifestJson,
			legacyLatestVersion: "1.9.0",
			legacyDownloadUrl: "https://example.com/legacy-1.9.0.exe",
			legacyRawSha256: ValidSha,
			isMandatory: false,
			out string? rejectionReason,
			edition: null,
			runtimeIdentifier: "win-x64" );

		Assert.Null( rejectionReason );
		Assert.Null( info );
	}

	[Fact]
	public void ResolveServerUpdateInfo_ClientReleasesJson_FallsBackToLegacyOnSeededEmptyOrMissingManifest()
	{
		const string seededEmptyManifest = """
			{"schema":1,"required_version":">=1.2.0, <2.0.0","editions":{"lite":{"latest_version":"","release_notes_url":"https://github.com/moonxbears/wyrmpdm/releases","packages":{}},"full":{"latest_version":"","release_notes_url":"https://github.com/moonxbears/wyrmpdm-full/releases","packages":{}}}}
			""";

		foreach( string? rawManifest in new string?[] { null, "", seededEmptyManifest } ) {
			UpdateInfo? info = ClientUpdate.ResolveServerUpdateInfo(
				new Version( 1, 1, 0 ),
				requiredRequirement: ">=1.1.0, <2.0.0",
				clientReleasesJson: rawManifest,
				legacyLatestVersion: "1.2.0",
				legacyDownloadUrl: "https://example.com/HackPDM-1.2.0-win-x64-setup.exe",
				legacyRawSha256: ValidSha,
				isMandatory: false,
				out string? rejectionReason,
				runtimeIdentifier: "win-x64" );

			Assert.Null( rejectionReason );
			Assert.NotNull( info );
			Assert.Equal( "1.2.0", info.Version );
			Assert.Equal( "https://example.com/HackPDM-1.2.0-win-x64-setup.exe", info.DownloadUrl );
		}
	}

	[Fact]
	public void ResolveServerUpdateInfo_ClientReleasesJson_DropsUnsafeReleaseNotesAndRejectsBadSchemaOrJson()
	{
		const string unsafeNotesManifest = $$"""
			{
			  "schema": 1,
			  "required_version": ">=1.0.0",
			  "release_notes_url": "file:///C:/Windows/System32/calc.exe",
			  "editions": {
			    "lite": {
			      "latest_version": "1.3.0",
			      "packages": {
			        "linux-x64": { "url": "https://example.com/lite-linux-1.3.0.tar.gz", "sha256": "{{ValidSha}}" }
			      }
			    }
			  }
			}
			""";

		UpdateInfo? safeInfo = ClientUpdate.ResolveServerUpdateInfo(
			new Version( 1, 1, 0 ),
			requiredRequirement: null,
			clientReleasesJson: unsafeNotesManifest,
			legacyLatestVersion: null,
			legacyDownloadUrl: null,
			legacyRawSha256: null,
			isMandatory: false,
			out string? safeReason,
			edition: "lite",
			runtimeIdentifier: "linux-x64" );

		Assert.Null( safeReason );
		Assert.NotNull( safeInfo );
		Assert.Equal( ClientUpdate.DefaultReleaseNotesUrl, safeInfo.ReleaseNotesUrl );

		UpdateInfo? badJson = ClientUpdate.ResolveServerUpdateInfo(
			new Version( 1, 1, 0 ),
			requiredRequirement: ">=1.0.0",
			clientReleasesJson: "{not-json",
			legacyLatestVersion: null,
			legacyDownloadUrl: null,
			legacyRawSha256: null,
			isMandatory: false,
			out string? badJsonReason,
			runtimeIdentifier: "win-x64" );

		Assert.Null( badJson );
		Assert.NotNull( badJsonReason );
		Assert.Contains( "invalid JSON", badJsonReason, StringComparison.OrdinalIgnoreCase );

		const string unsupportedSchema = $$"""
			{
			  "schema": 2,
			  "editions": {
			    "lite": {
			      "latest_version": "1.3.0",
			      "packages": {
			        "win-x64": { "url": "https://example.com/setup.exe", "sha256": "{{ValidSha}}" }
			      }
			    }
			  }
			}
			""";

		UpdateInfo? badSchema = ClientUpdate.ResolveServerUpdateInfo(
			new Version( 1, 1, 0 ),
			requiredRequirement: ">=1.0.0",
			clientReleasesJson: unsupportedSchema,
			legacyLatestVersion: null,
			legacyDownloadUrl: null,
			legacyRawSha256: null,
			isMandatory: false,
			out string? badSchemaReason,
			runtimeIdentifier: "win-x64" );

		Assert.Null( badSchema );
		Assert.NotNull( badSchemaReason );
		Assert.Contains( "Unsupported", badSchemaReason, StringComparison.OrdinalIgnoreCase );

		// Malformed manifest still allows legacy scalar fallback when configured.
		UpdateInfo? legacyFallback = ClientUpdate.ResolveServerUpdateInfo(
			new Version( 1, 1, 0 ),
			requiredRequirement: ">=1.0.0",
			clientReleasesJson: "{not-json",
			legacyLatestVersion: "1.3.0",
			legacyDownloadUrl: "https://example.com/legacy.exe",
			legacyRawSha256: ValidSha,
			isMandatory: false,
			out string? fallbackReason,
			runtimeIdentifier: "win-x64" );

		Assert.Null( fallbackReason );
		Assert.NotNull( legacyFallback );
		Assert.Equal( "1.3.0", legacyFallback.Version );
	}

	[Fact]
	public void ResolveRequiredVersion_And_ResolveLatestVersion_SupportManifestAndLegacyScalars()
	{
		const string manifestJson = $$"""
			{
			  "schema": 1,
			  "required_version": ">=1.2.0, <2.0.0",
			  "editions": {
			    "lite": {
			      "latest_version": "1.3.2",
			      "packages": {
			        "win-x64": { "url": "https://example.com/setup.exe", "sha256": "{{ValidSha}}" }
			      }
			    }
			  }
			}
			""";

		Assert.Equal( ">=1.1.0", ClientUpdate.ResolveRequiredVersion( ">=1.1.0", manifestJson ) );
		Assert.Equal( ">=1.2.0, <2.0.0", ClientUpdate.ResolveRequiredVersion( null, manifestJson ) );
		Assert.Equal( "1.3.2", ClientUpdate.ResolveLatestVersion( "1.2.0", manifestJson, runtimeIdentifier: "win-x64" ) );
		Assert.Equal( "1.2.0", ClientUpdate.ResolveLatestVersion( "1.2.0", null, runtimeIdentifier: "win-x64" ) );
	}

	private static string PlatformFileName( string stem = "HackPDM-setup" )
		=> OperatingSystem.IsWindows() ? $"{stem}.exe" : $"{stem}.tar.gz";

	private static HttpResponseMessage Redirect( HttpStatusCode code, string location )
	{
		HttpResponseMessage resp = new( code );
		resp.Headers.TryAddWithoutValidation( "Location", location );
		return resp;
	}

	private static HttpResponseMessage JsonResponse( string json )
		=> new( HttpStatusCode.OK ) { Content = new StringContent( json, Encoding.UTF8, "application/json" ) };

	private sealed class StubHttpMessageHandler( Func<HttpRequestMessage, HttpResponseMessage> responder ) : HttpMessageHandler
	{
		public int RequestCount;
		protected override Task<HttpResponseMessage> SendAsync( HttpRequestMessage request, CancellationToken cancellationToken )
		{
			Interlocked.Increment( ref this.RequestCount );
			return Task.FromResult( responder( request ) );
		}
	}

	private sealed class ChunkedNoLengthStream( byte[] data, int chunkSize ) : Stream
	{
		private int _offset;
		public override bool CanRead => true;
		public override bool CanSeek => false;
		public override bool CanWrite => false;
		public override long Length => throw new NotSupportedException();
		public override long Position { get => this._offset; set => throw new NotSupportedException(); }
		public override void Flush() { }
		public override long Seek( long offset, SeekOrigin origin ) => throw new NotSupportedException();
		public override void SetLength( long value ) => throw new NotSupportedException();
		public override void Write( byte[] buffer, int offset, int count ) => throw new NotSupportedException();
		public override int Read( byte[] buffer, int offset, int count )
		{
			int take = Math.Min( Math.Min( count, chunkSize ), data.Length - this._offset );
			if( take <= 0 )
				return 0;
			Array.Copy( data, this._offset, buffer, offset, take );
			this._offset += take;
			return take;
		}
	}

	[Fact]
	public async Task CopyVerifyAndCommitAsync_ChecksHashSizeAndSymlink()
	{
		byte[] payload = RandomNumberGenerator.GetBytes( 70_000 );
		string expectedSha = Convert.ToHexStringLower( SHA256.HashData( payload ) );
		string fileName = PlatformFileName();

		string okTarget = this._dir.Combine( "copy-ok" );
		using( MemoryStream okStream = new( payload ) )
		{
			Result<string> ok = await ClientUpdate.CopyVerifyAndCommitAsync(
				okStream, fileName, expectedSha.ToUpperInvariant(), okTarget, maxBytes: 100_000, "https://example.com/" + fileName, CancellationToken.None );
			Assert.True( ok.Ok, ok.Error );
			Assert.Equal( Path.Combine( okTarget, fileName ), ok.Value );
			Assert.Equal( payload, File.ReadAllBytes( ok.Value! ) );
		}

		string badHashTarget = this._dir.Combine( "copy-bad" );
		using( MemoryStream badStream = new( payload ) )
		{
			Result<string> bad = await ClientUpdate.CopyVerifyAndCommitAsync(
				badStream, fileName, s_dummySha, badHashTarget, maxBytes: 100_000, "https://example.com/" + fileName, CancellationToken.None );
			Assert.False( bad.Ok );
			Assert.Contains( "does not match", bad.Error );
			Assert.Empty( Directory.EnumerateFileSystemEntries( badHashTarget ) );
		}

		string overCapTarget = this._dir.Combine( "copy-cap" );
		using( MemoryStream capStream = new( payload ) )
		{
			Result<string> over = await ClientUpdate.CopyVerifyAndCommitAsync(
				capStream, fileName, expectedSha, overCapTarget, maxBytes: 1024, "https://example.com/" + fileName, CancellationToken.None );
			Assert.False( over.Ok );
			Assert.Contains( "maximum allowed size", over.Error );
			Assert.Empty( Directory.EnumerateFileSystemEntries( overCapTarget ) );
		}

		if( !OperatingSystem.IsWindows() )
		{
			using( MemoryStream autoStream = new( payload ) )
			{
				Result<string> auto = await ClientUpdate.CopyVerifyAndCommitAsync(
					autoStream, fileName, expectedSha, targetDirectory: null, maxBytes: 100_000, "https://example.com/" + fileName, CancellationToken.None );
				Assert.True( auto.Ok, auto.Error );
				string tempDir = Path.GetDirectoryName( auto.Value! )!;
				try
				{
					UnixFileMode mode = File.GetUnixFileMode( tempDir );
					Assert.Equal( UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, mode );
				}
				finally
				{
					Directory.Delete( tempDir, recursive: true );
				}
			}

			string outside = this._dir.WriteBytes( "outside.bin", "KEEP"u8.ToArray() );
			string symDir = Directory.CreateDirectory( this._dir.Combine( "sym-out" ) ).FullName;
			string symTarget = Path.Combine( symDir, fileName );
			try
			{
				File.CreateSymbolicLink( symTarget, outside );
				using MemoryStream symStream = new( payload );
				Result<string> symRes = await ClientUpdate.CopyVerifyAndCommitAsync(
					symStream, fileName, expectedSha, symDir, maxBytes: 100_000, "https://example.com/" + fileName, CancellationToken.None );
				Assert.False( symRes.Ok );
				Assert.Equal( "KEEP"u8.ToArray(), File.ReadAllBytes( outside ) );
			}
			catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException )
			{
			}
		}
	}

	[Theory]
	[InlineData( null, "x" )]
	[InlineData( "", "x" )]
	[InlineData( "https://example.com/setup.exe", null )]
	[InlineData( "https://example.com/setup.exe", "" )]
	[InlineData( "https://example.com/setup.exe", "abc" )]
	[InlineData( "https://example.com/setup.exe", "zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz" )]
	public async Task Download_NeedsAPlaceAndAHash( string? source, string? sha256 )
		=> Assert.False( ( await ClientUpdate.DownloadInstallerAsync( source, sha256, this._dir.Combine( "out" ) ) ).Ok );

	[Theory]
	[InlineData( "http://example.com/HackPDM-setup.exe" )]
	[InlineData( "http://127.0.0.1:8080/HackPDM-setup.exe" )]
	[InlineData( "http://intranet.local/releases/HackPDM-setup.exe" )]
	[InlineData( "file:///tmp/HackPDM-setup.exe" )]
	[InlineData( "ftp://example.com/HackPDM-setup.exe" )]
	[InlineData( @"C:\temp\HackPDM-setup.exe" )]
	[InlineData( "/tmp/HackPDM-setup.exe" )]
	[InlineData( @"\\server\share\HackPDM-setup.exe" )]
	[InlineData( "https://user:pass@example.com/HackPDM-setup.exe" )]
	public async Task DownloadInstallerAsync_RejectsNonHttpsLocalAndDefaultUncSources( string source )
	{
		string target = this._dir.Combine( "rejected" );
		Result<string> got = await ClientUpdate.DownloadInstallerAsync( source, ValidSha, target );
		Assert.False( got.Ok );
		Assert.False( Directory.Exists( target ) );
	}

	[Fact]
	public async Task DownloadInstallerAsync_RejectsLocalPathWithoutCreatingTempDir()
	{
		string fileName = PlatformFileName();
		byte[] bytes = [ 1, 2, 3, 4 ];
		string localFile = this._dir.WriteBytes( fileName, bytes );
		string sha = Convert.ToHexStringLower( SHA256.HashData( bytes ) );

		HashSet<string> before = [ .. Directory.GetDirectories( Path.GetTempPath(), "hackpdm-update-*" ) ];
		Result<string> fromPath = await ClientUpdate.DownloadInstallerAsync( localFile, sha );
		Result<string> fromFileUri = await ClientUpdate.DownloadInstallerAsync( new Uri( localFile ).AbsoluteUri, sha );
		HashSet<string> after = [ .. Directory.GetDirectories( Path.GetTempPath(), "hackpdm-update-*" ) ];

		Assert.False( fromPath.Ok );
		Assert.False( fromFileUri.Ok );
		Assert.All( after, d => Assert.Contains( d, before ) );
	}

	[Theory]
	[InlineData( "https://example.com/HackPDM-1.2.0-win-x64-setup.exe", false, true )]
	[InlineData( "https://example.com/HackPDM-1.2.0-linux-x64.tar.gz", false, true )]
	[InlineData( "http://example.com/HackPDM-1.2.0-win-x64-setup.exe", false, false )]
	[InlineData( "file:///tmp/HackPDM-1.2.0-win-x64-setup.exe", false, false )]
	[InlineData( "https://user:pass@example.com/HackPDM-1.2.0-win-x64-setup.exe", false, false )]
	[InlineData( @"https://example.com\@evil.com/HackPDM-1.2.0-win-x64-setup.exe", false, false )]
	[InlineData( "https://example.com/setup.bat", false, false )]
	[InlineData( "https://example.com/CON.exe", false, false )]
	[InlineData( "https://example.com/setup%201.exe", false, false )]
	[InlineData( "https://example.com/setup:1.exe", false, false )]
	[InlineData( @"\\server\share\HackPDM-1.2.0-win-x64-setup.exe", false, false )]
	[InlineData( @"\\server\share\HackPDM-1.2.0-win-x64-setup.exe", true, true )]
	[InlineData( @"\\server\share\releases\HackPDM-1.2.0-linux-x64.tar.gz", true, true )]
	[InlineData( @"\\?\C:\Windows\HackPDM-setup.exe", true, false )]
	[InlineData( @"\\server\share\..\HackPDM-setup.exe", true, false )]
	[InlineData( @"\\server\C$\HackPDM-setup.exe", true, false )]
	[InlineData( @"\\server\share\setup.bat", true, false )]
	[InlineData( "//server/share/HackPDM-setup.exe", true, false )]
	[InlineData( @"C:\HackPDM-setup.exe", true, false )]
	[InlineData( "/tmp/HackPDM-setup.tar.gz", true, false )]
	[InlineData( "file:///server/share/HackPDM-setup.exe", true, false )]
	public void ValidateDownloadSource_EnforcesHttpsAndOptInUncRules( string source, bool allowUnc, bool expectedValid )
		=> Assert.Equal( expectedValid, ClientUpdate.ValidateDownloadSource( source, allowUnc ) is null );

	[Theory]
	[InlineData( "HackPDM-setup.exe", true, true )]
	[InlineData( "HackPDM-setup.msi", true, true )]
	[InlineData( "HackPDM-setup.tar.gz", true, false )]
	[InlineData( "HackPDM-setup.tar.gz", false, true )]
	[InlineData( "HackPDM-setup.exe", false, false )]
	[InlineData( "HackPDM-setup.msi", false, false )]
	[InlineData( ".exe", true, false )]
	[InlineData( ".msi", true, false )]
	[InlineData( ".tar.gz", false, false )]
	[InlineData( "setup.bat", true, false )]
	[InlineData( "setup.ps1", true, false )]
	[InlineData( "CON.exe", true, false )]
	[InlineData( "nul.tar.gz", false, false )]
	[InlineData( "foo:bar.exe", true, false )]
	[InlineData( "foo%20bar.exe", true, false )]
	[InlineData( "setup.exe.", true, false )]
	[InlineData( "setup.exe ", true, false )]
	[InlineData( "../setup.exe", true, false )]
	[InlineData( "bad\nname.exe", true, false )]
	public void IsSafeInstallerFileName_ValidatesCharsReservedNamesAndExtensions( string name, bool isWindows, bool expected )
		=> Assert.Equal( expected, ClientUpdate.IsSafeInstallerFileName( name, isWindows ) );

	[Theory]
	[InlineData( "https://github.com/moonxbears/wyrmpdm/releases", true )]
	[InlineData( "https://evil.github.com/moonxbears/wyrmpdm/releases", false )]
	[InlineData( "http://github.com/moonxbears/wyrmpdm/releases", false )]
	[InlineData( "https://user:pass@github.com/moonxbears/wyrmpdm/releases", false )]
	[InlineData( "https://evil.com/moonxbears/wyrmpdm/releases", false )]
	[InlineData( "https://github.com/a\r\nb", false )]
	public void IsSafeHttpsUrl_ChecksExactGitHubWebHost( string url, bool expected )
		=> Assert.Equal( expected, ClientUpdate.IsSafeHttpsUrl( url, out _, ClientUpdate.AllowedGitHubWebHosts ) );

	[Theory]
	[InlineData( "http://example.com/downgrade" )]
	[InlineData( "https://127.0.0.1/secret" )]
	[InlineData( "https://10.0.0.1/internal" )]
	[InlineData( "https://169.254.169.254/latest/meta-data" )]
	[InlineData( "https://user:pass@cdn.example.com/next" )]
	[InlineData( "file:///etc/passwd" )]
	public async Task DownloadInstallerWithHandler_RejectsUnsafeRedirects( string location )
	{
		string fileName = PlatformFileName();
		using StubHttpMessageHandler handler = new( _ => Redirect( HttpStatusCode.Found, location ) );
		Result<string> got = await ClientUpdate.DownloadInstallerWithHandlerAsync(
			"https://example.com/" + fileName, ValidSha, handler, this._dir.Combine( "bad-redirect" ) );
		Assert.False( got.Ok );
		Assert.Equal( 1, handler.RequestCount );
	}

	[Fact]
	public async Task DownloadInstallerWithHandler_RejectsMoreThan5Redirects()
	{
		string fileName = PlatformFileName();
		int hop = 0;
		using StubHttpMessageHandler handler = new( _ => Redirect( HttpStatusCode.Found, $"https://example.com/hop{++hop}/{fileName}" ) );
		Result<string> got = await ClientUpdate.DownloadInstallerWithHandlerAsync(
			"https://example.com/start/" + fileName, ValidSha, handler, this._dir.Combine( "too-many" ) );
		Assert.False( got.Ok );
		Assert.Contains( "Too many redirects", got.Error );
		Assert.Equal( 6, handler.RequestCount );
	}

	[Fact]
	public async Task DownloadInstallerWithHandler_EnforcesContentLengthAndStreamingCaps()
	{
		string fileName = PlatformFileName();
		byte[] big = new byte[ 4096 ];
		string sha = Convert.ToHexStringLower( SHA256.HashData( big ) );

		using StubHttpMessageHandler headerCapHandler = new( _ =>
		{
			ByteArrayContent content = new( big );
			content.Headers.ContentLength = big.Length;
			return new HttpResponseMessage( HttpStatusCode.OK ) { Content = content };
		} );
		Result<string> headerResult = await ClientUpdate.DownloadInstallerWithHandlerAsync(
			"https://example.com/" + fileName, sha, headerCapHandler, this._dir.Combine( "header-cap" ), maxBytes: 1024 );
		Assert.False( headerResult.Ok );
		Assert.Contains( "maximum allowed size", headerResult.Error );

		using StubHttpMessageHandler streamCapHandler = new( _ =>
			new HttpResponseMessage( HttpStatusCode.OK ) { Content = new StreamContent( new ChunkedNoLengthStream( big, 512 ) ) } );
		string streamTarget = this._dir.Combine( "stream-cap" );
		Result<string> streamResult = await ClientUpdate.DownloadInstallerWithHandlerAsync(
			"https://example.com/" + fileName, sha, streamCapHandler, streamTarget, maxBytes: 1024 );
		Assert.False( streamResult.Ok );
		Assert.Contains( "maximum allowed size", streamResult.Error );
		Assert.Empty( Directory.EnumerateFileSystemEntries( streamTarget ) );
	}

	[Theory]
	[InlineData( "../evil/repo" )]
	[InlineData( "owner/.." )]
	[InlineData( "owner/repo/extra" )]
	[InlineData( "owner/repo?foo=bar" )]
	[InlineData( "" )]
	public async Task CheckGitHubLatestRelease_RejectsInvalidOwnerRepo( string ownerRepo )
	{
		using StubHttpMessageHandler handler = new( _ => throw new InvalidOperationException( "Should not send HTTP request" ) );
		Result<UpdateInfo?> res = await ClientUpdate.CheckGitHubLatestReleaseWithHandlerAsync( ownerRepo, handler );
		Assert.False( res.Ok );
		Assert.Equal( 0, handler.RequestCount );
	}

	[Theory]
	[InlineData( true, false )]
	[InlineData( false, true )]
	public async Task CheckGitHubLatestRelease_SkipsDraftAndPrerelease( bool draft, bool prerelease )
	{
		string json = $$"""{"tag_name":"v99.0.0","draft":{{draft.ToString().ToLowerInvariant()}},"prerelease":{{prerelease.ToString().ToLowerInvariant()}},"assets":[]}""";
		using StubHttpMessageHandler handler = new( _ => JsonResponse( json ) );
		Result<UpdateInfo?> res = await ClientUpdate.CheckGitHubLatestReleaseWithHandlerAsync( "moonxbears/wyrmpdm", handler );
		Assert.True( res.Ok, res.Error );
		Assert.Null( res.Value );
	}

	[Fact]
	public async Task CheckGitHubLatestRelease_EnforcesBoundsHostAllowlistPairingAndHtmlUrl()
	{
		string fileName = "HackPDM-99.0.0" + ClientUpdate.GetPlatformAssetSuffix();
		string json = $$"""
		{
			"tag_name": "v99.0.0",
			"html_url": "https://github.com/moonxbears/wyrmpdm/releases/tag/v99.0.0",
			"assets": [
				{"name": "{{fileName}}", "browser_download_url": "https://github.com/moonxbears/wyrmpdm/releases/download/v99.0.0/{{fileName}}"},
				{"name": "{{fileName}}.sha256", "browser_download_url": "https://github.com/moonxbears/wyrmpdm/releases/download/v99.0.0/{{fileName}}.sha256"}
			]
		}
		""";

		using StubHttpMessageHandler bigJsonHandler = new( _ => JsonResponse( json ) );
		Assert.False( ( await ClientUpdate.CheckGitHubLatestReleaseWithHandlerAsync(
			"moonxbears/wyrmpdm", bigJsonHandler, maxMetadataBytes: 64 ) ).Ok );

		using StubHttpMessageHandler bigShaHandler = new( req =>
			req.RequestUri!.Host == "api.github.com"
				? JsonResponse( json )
				: new HttpResponseMessage( HttpStatusCode.OK ) { Content = new StringContent( new string( 'a', 65 ) ) } );
		Assert.False( ( await ClientUpdate.CheckGitHubLatestReleaseWithHandlerAsync(
			"moonxbears/wyrmpdm", bigShaHandler, maxChecksumBytes: 32 ) ).Ok );

		string mismatchJson = $$"""
		{
			"tag_name": "v99.0.0",
			"assets": [
				{"name": "{{fileName}}", "browser_download_url": "https://github.com/moonxbears/wyrmpdm/releases/download/v99.0.0/{{fileName}}"},
				{"name": "other{{ClientUpdate.GetPlatformAssetSuffix()}}.sha256", "browser_download_url": "https://github.com/moonxbears/wyrmpdm/releases/download/v99.0.0/other.sha256"}
			]
		}
		""";
		using StubHttpMessageHandler mismatchHandler = new( _ => JsonResponse( mismatchJson ) );
		Result<UpdateInfo?> mismatchRes = await ClientUpdate.CheckGitHubLatestReleaseWithHandlerAsync( "moonxbears/wyrmpdm", mismatchHandler );
		Assert.False( mismatchRes.Ok );
		Assert.Contains( "matching checksum", mismatchRes.Error );

		string badHostJson = $$"""
		{
			"tag_name": "v99.0.0",
			"assets": [
				{"name": "{{fileName}}", "browser_download_url": "https://evil.com/{{fileName}}"},
				{"name": "{{fileName}}.sha256", "browser_download_url": "https://evil.com/{{fileName}}.sha256"}
			]
		}
		""";
		using StubHttpMessageHandler badHostHandler = new( _ => JsonResponse( badHostJson ) );
		Assert.False( ( await ClientUpdate.CheckGitHubLatestReleaseWithHandlerAsync( "moonxbears/wyrmpdm", badHostHandler ) ).Ok );
		Assert.Equal( 1, badHostHandler.RequestCount );

		string dupJson = $$"""
		{
			"tag_name": "v99.0.0",
			"assets": [
				{"name": "{{fileName}}", "browser_download_url": "https://github.com/moonxbears/wyrmpdm/releases/download/v99.0.0/{{fileName}}"},
				{"name": "Alt-{{fileName}}", "browser_download_url": "https://github.com/moonxbears/wyrmpdm/releases/download/v99.0.0/Alt-{{fileName}}"},
				{"name": "{{fileName}}.sha256", "browser_download_url": "https://github.com/moonxbears/wyrmpdm/releases/download/v99.0.0/{{fileName}}.sha256"}
			]
		}
		""";
		using StubHttpMessageHandler dupHandler = new( _ => JsonResponse( dupJson ) );
		Result<UpdateInfo?> dupRes = await ClientUpdate.CheckGitHubLatestReleaseWithHandlerAsync( "moonxbears/wyrmpdm", dupHandler );
		Assert.False( dupRes.Ok );
		Assert.Contains( "ambiguous", dupRes.Error );

		string goodAssetsBadHtml = $$"""
		{
			"tag_name": "v99.0.0",
			"html_url": "https://evil.example/phish",
			"assets": [
				{"name": "{{fileName}}", "browser_download_url": "https://github.com/moonxbears/wyrmpdm/releases/download/v99.0.0/{{fileName}}"},
				{"name": "{{fileName}}.sha256", "browser_download_url": "https://github.com/moonxbears/wyrmpdm/releases/download/v99.0.0/{{fileName}}.sha256"}
			]
		}
		""";
		using StubHttpMessageHandler okHandler = new( req =>
		{
			if( req.RequestUri!.Host == "api.github.com" )
				return JsonResponse( goodAssetsBadHtml );
			if( req.RequestUri!.Host == "github.com" )
				return Redirect( HttpStatusCode.Found, $"https://objects.githubusercontent.com/{fileName}.sha256" );
			return new HttpResponseMessage( HttpStatusCode.OK ) { Content = new StringContent( $"{ValidSha}  {fileName}\n" ) };
		} );
		Result<UpdateInfo?> okRes = await ClientUpdate.CheckGitHubLatestReleaseWithHandlerAsync( "moonxbears/wyrmpdm", okHandler );
		Assert.True( okRes.Ok, okRes.Error );
		Assert.Null( okRes.Value!.ReleaseNotesUrl );
		Assert.Equal( ValidSha, okRes.Value.Sha256 );

		using StubHttpMessageHandler badRedirectHandler = new( req =>
			req.RequestUri!.Host == "api.github.com"
				? JsonResponse( goodAssetsBadHtml )
				: Redirect( HttpStatusCode.Found, "https://evil.com/checksum.sha256" ) );
		Assert.False( ( await ClientUpdate.CheckGitHubLatestReleaseWithHandlerAsync( "moonxbears/wyrmpdm", badRedirectHandler ) ).Ok );
	}

	[Theory]
	[InlineData( "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef  HackPDM-1.2.0-win-x64-setup.exe\n", "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef" )]
	[InlineData( "ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789", "abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789" )]
	[InlineData( "", null )]
	[InlineData( "not-a-hash  file.exe", null )]
	public void ParseSha256File_ExtractsValidDigest( string content, string? expected )
		=> Assert.Equal( expected, ClientUpdate.ParseSha256File( content ) );

	[Fact]
	public void CleanupStaleUpdateDirectories_RemovesOldAndPreservesRecentAndUnrelated()
	{
		string root = this._dir.Combine( "cleanup-root" );
		Directory.CreateDirectory( root );

		string oldDirWithFile = Path.Combine( root, "hackpdm-update-old1" );
		Directory.CreateDirectory( oldDirWithFile );
		File.WriteAllText( Path.Combine( oldDirWithFile, "setup.exe.download" ), "partial" );
		Directory.SetLastWriteTimeUtc( oldDirWithFile, DateTime.UtcNow.AddHours( -2 ) );

		string oldEmptyDir = Path.Combine( root, "hackpdm-update-old2" );
		Directory.CreateDirectory( oldEmptyDir );
		Directory.SetLastWriteTimeUtc( oldEmptyDir, DateTime.UtcNow.AddHours( -3 ) );

		string recentDir = Path.Combine( root, "hackpdm-update-recent" );
		Directory.CreateDirectory( recentDir );
		File.WriteAllText( Path.Combine( recentDir, "setup.exe.download" ), "active" );

		string unrelatedDir = Path.Combine( root, "other-temp-dir" );
		Directory.CreateDirectory( unrelatedDir );
		Directory.SetLastWriteTimeUtc( unrelatedDir, DateTime.UtcNow.AddDays( -5 ) );

		int removed = ClientUpdate.CleanupStaleUpdateDirectories( root );

		Assert.Equal( 2, removed );
		Assert.False( Directory.Exists( oldDirWithFile ) );
		Assert.False( Directory.Exists( oldEmptyDir ) );
		Assert.True( Directory.Exists( recentDir ) );
		Assert.True( Directory.Exists( unrelatedDir ) );
		Assert.Equal( 0, ClientUpdate.CleanupStaleUpdateDirectories( Path.Combine( root, "missing" ) ) );
		Assert.Throws<ArgumentOutOfRangeException>( () => ClientUpdate.CleanupStaleUpdateDirectories( root, TimeSpan.FromMinutes( -1 ) ) );
	}

	[Theory]
	[InlineData( null, true )]
	[InlineData( "", true )]
	[InlineData( "   ", true )]
	[InlineData( "1", true )]
	[InlineData( "1.0", true )]
	[InlineData( "1.2", true )]
	[InlineData( " 1.2 ", true )]
	[InlineData( "0", false )]
	[InlineData( "2", false )]
	[InlineData( "2.0", false )]
	[InlineData( "invalid", false )]
	[InlineData( "1.2.3", false )]
	[InlineData( "1.", false )]
	[InlineData( ".1", false )]
	[InlineData( "-1", false )]
	public void CheckProtocolVersion_EnforcesSupportedMajorVersion( string? serverProtocolVersion, bool expectedAllowed )
	{
		Assert.Equal( 1, ClientUpdate.SupportedProtocolVersion );
		VersionCheckResult result = ClientUpdate.CheckProtocolVersion( serverProtocolVersion );
		Assert.Equal( expectedAllowed, result.IsAllowed );
		if( expectedAllowed ) {
			Assert.Null( result.Reason );
		} else {
			Assert.False( string.IsNullOrWhiteSpace( result.Reason ) );
		}
	}
}

[Collection( SharedStateCollection.Name )]
public sealed class OdooServerSettingsParityTests
{
	[Fact]
	public async Task OdooLookupCache_LoadAsync_ReadsNewServerSettingsAndPreservesDefaults()
	{
		const string manifestJson = """{"schema":1,"required_version":">=1.2.0","editions":{"lite":{"latest_version":"1.2.0","packages":{}}}}""";
		await using OdooTestHost host = OdooMock.Create()
			.OnRows( HpDirectory.ModelName, "read", new { id = 1, name = "root" } )
			.OnRows( HpNode.ModelName, "search_read", new { id = 1, name = Environment.MachineName.ToLowerInvariant() } )
			.OnRows( HpSetting.ModelName, "search_read",
				new { id = 1, name = PdmConstants.RestrictTypesKey, bool_value = true },
				new { id = 2, name = PdmConstants.RestrictPropKey, bool_value = false },
				new { id = 3, name = PdmConstants.EnforceSandboxIsolationKey, bool_value = false },
				new { id = 4, name = PdmConstants.ProtocolVersionKey, char_value = "1" },
				new { id = 5, name = PdmConstants.ClientReleasesJsonKey, char_value = manifestJson },
				new { id = 6, name = PdmConstants.SwKeyName, char_value = "sw-key-123" } )
			.Default( Array.Empty<object>() )
			.Host();

		OdooLookupCache cache = await OdooLookupCache.LoadAsync( CancellationToken.None );
		OdooDefaults.Instance.Lookups = cache;

		Assert.False( cache.EnforceSandboxIsolation );
		Assert.False( OdooDefaults.Instance.EnforceSandboxIsolation );
		Assert.Equal( "1", cache.ProtocolVersion );
		Assert.Equal( "1", OdooDefaults.Instance.ProtocolVersion );
		Assert.Equal( manifestJson, cache.ClientReleasesJson );
		Assert.Equal( manifestJson, OdooDefaults.Instance.ClientReleasesJson );
		Assert.Equal( "sw-key-123", OdooDefaults.Instance.SwApi );
		Assert.True( OdooDefaults.Instance.RestrictTypes );
		Assert.False( OdooDefaults.Instance.RestrictProperties );
	}

	[Fact]
	public async Task OdooLookupCache_LoadAsync_DefaultsEnforceSandboxIsolationTrueWhenAbsent()
	{
		await using OdooTestHost host = OdooMock.Create()
			.OnRows( HpDirectory.ModelName, "read", new { id = 1, name = "root" } )
			.OnRows( HpNode.ModelName, "search_read", new { id = 1, name = Environment.MachineName.ToLowerInvariant() } )
			.OnRows( HpSetting.ModelName, "search_read",
				new { id = 1, name = PdmConstants.RestrictTypesKey, bool_value = true } )
			.Default( Array.Empty<object>() )
			.Host();

		OdooLookupCache cache = await OdooLookupCache.LoadAsync( CancellationToken.None );
		OdooDefaults.Instance.Lookups = cache;

		Assert.True( cache.EnforceSandboxIsolation );
		Assert.True( OdooDefaults.Instance.EnforceSandboxIsolation );
		Assert.Null( OdooDefaults.Instance.ProtocolVersion );
		Assert.Null( OdooDefaults.Instance.ClientReleasesJson );
	}
}