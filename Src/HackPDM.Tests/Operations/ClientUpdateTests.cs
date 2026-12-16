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

	private (string Path, string Sha256) Installer( string name = "HackPDM-setup.exe" )
	{
		byte[] bytes = RandomNumberGenerator.GetBytes( 70_000 );
		return ( this._dir.WriteBytes( $"published/{name}", bytes ), Convert.ToHexStringLower( SHA256.HashData( bytes ) ) );
	}

	private async Task AssertDownloadFailsEmptyAsync( string source, string expectedError )
	{
		string target = this._dir.Combine( "out" );
		Result<string> got = await ClientUpdate.DownloadInstallerAsync( source, s_dummySha, target );
		Assert.False( got.Ok );
		Assert.Contains( expectedError, got.Error );
		Assert.Empty( Directory.EnumerateFileSystemEntries( target ) );
	}

	[Fact]
	public async Task Download_FromAPathOrFileUri_ChecksTheHash()
	{
		(string published, string sha) = this.Installer();
		foreach( string source in new[] { published, new Uri( published ).AbsoluteUri } ) {
			string target = this._dir.Combine( Guid.NewGuid().ToString( "N" ) );
			Result<string> got = await ClientUpdate.DownloadInstallerAsync( source, sha.ToUpperInvariant(), target );
			Assert.True( got.Ok, got.Error );
			Assert.Equal( Path.Combine( target, "HackPDM-setup.exe" ), got.Value );
			Assert.Equal( File.ReadAllBytes( published ), File.ReadAllBytes( got.Value! ) );
		}
	}

	[Fact]
	public Task Download_WithTheWrongHash_LeavesNothing()
		=> this.AssertDownloadFailsEmptyAsync( this.Installer().Path, "does not match" );

	[Theory]
	[InlineData( null, "x" )]
	[InlineData( "", "x" )]
	[InlineData( "C:/setup.exe", null )]
	[InlineData( "C:/setup.exe", "" )]
	[InlineData( "C:/setup.exe", "abc" )]
	[InlineData( "C:/setup.exe", "zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz" )]
	public async Task Download_NeedsAPlaceAndAHash( string? source, string? sha256 )
		=> Assert.False( ( await ClientUpdate.DownloadInstallerAsync( source, sha256, this._dir.Combine( "out" ) ) ).Ok );

	[Fact]
	public Task Download_OfAMissingFile_FailsCleanly()
		=> this.AssertDownloadFailsEmptyAsync( this._dir.Combine( "nope.exe" ), "could not download" );

	[Theory]
	[InlineData( "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef  HackPDM-1.2.0-win-x64-setup.exe\n", "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef" )]
	[InlineData( "ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789", "abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789" )]
	[InlineData( "", null )]
	[InlineData( "not-a-hash  file.exe", null )]
	public void ParseSha256File_ExtractsValidDigest( string content, string? expected )
		=> Assert.Equal( expected, ClientUpdate.ParseSha256File( content ) );

	[Theory]
	[InlineData( "http://example.com/HackPDM-setup.exe" )]
	[InlineData( "http://intranet.local/releases/HackPDM-setup.exe" )]
	[InlineData( "http://10.0.0.5/HackPDM-setup.exe" )]
	public async Task Download_RejectsNonLoopbackHttpUrls( string insecureUrl )
	{
		string target = this._dir.Combine( "insecure-out" );
		Result<string> got = await ClientUpdate.DownloadInstallerAsync( insecureUrl, ValidSha, target );
		Assert.False( got.Ok );
		Assert.Contains( "insecure HTTP", got.Error, StringComparison.OrdinalIgnoreCase );
		Assert.False( Directory.Exists( target ) );
	}

	[Fact]
	public async Task Download_AllowsLoopbackHttpAndVerifiesSha256()
	{
		byte[] payload = RandomNumberGenerator.GetBytes( 32_768 );
		string expectedSha = Convert.ToHexStringLower( SHA256.HashData( payload ) );

		using TcpListener listener = new( IPAddress.Loopback, 0 );
		listener.Start();
		int port = ( (IPEndPoint)listener.LocalEndpoint ).Port;
		Task serveTask = Task.Run( async () =>
		{
			using TcpClient client = await listener.AcceptTcpClientAsync();
			await using NetworkStream stream = client.GetStream();
			byte[] reqBuf = new byte[ 4096 ];
			_ = await stream.ReadAsync( reqBuf );
			byte[] headers = Encoding.ASCII.GetBytes(
				$"HTTP/1.1 200 OK\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n" );
			await stream.WriteAsync( headers );
			await stream.WriteAsync( payload );
			await stream.FlushAsync();
		} );

		string target = this._dir.Combine( "loopback-out" );
		Result<string> got = await ClientUpdate.DownloadInstallerAsync(
			$"http://127.0.0.1:{port}/HackPDM-setup.exe",
			expectedSha,
			target );
		await serveTask;

		Assert.True( got.Ok, got.Error );
		Assert.Equal( Path.Combine( target, "HackPDM-setup.exe" ), got.Value );
		Assert.Equal( payload, File.ReadAllBytes( got.Value! ) );
	}

	[Theory]
	[InlineData( "https://127.0.0.1" )]
	[InlineData( "http://localhost" )]
	[InlineData( "http://[::1]" )]
	public async Task Download_AllowsHttpsAndLoopbackHosts( string schemeAndHost )
	{
		using TcpListener closedPortListener = new( IPAddress.Loopback, 0 );
		closedPortListener.Start();
		int closedPort = ( (IPEndPoint)closedPortListener.LocalEndpoint ).Port;
		closedPortListener.Stop();

		string target = this._dir.Combine( Guid.NewGuid().ToString( "N" ) );
		Result<string> got = await ClientUpdate.DownloadInstallerAsync(
			$"{schemeAndHost}:{closedPort}/HackPDM-setup.exe",
			ValidSha,
			target );

		Assert.False( got.Ok );
		Assert.DoesNotContain( "insecure HTTP", got.Error, StringComparison.OrdinalIgnoreCase );
		Assert.Contains( "could not download", got.Error, StringComparison.OrdinalIgnoreCase );
	}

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