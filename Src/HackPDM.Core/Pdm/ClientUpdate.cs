using System.Buffers;
using System.ComponentModel;
using System.Globalization;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;

namespace HackPDM.Core.Pdm;

public readonly record struct VersionCheckResult( bool IsAllowed, string? Reason );

[Bindable( true )]
public sealed record UpdateInfo(
	string Version, string DownloadUrl, string Sha256, string? ReleaseNotesUrl, string Source, bool IsMandatory );

/// <summary>Checks client version against Odoo's client_version/client_releases_json policy and downloads SHA-256 verified installers.</summary>
public static class ClientUpdate
{
	public const string DefaultReleaseNotesUrl = "https://github.com/moonxbears/wyrmpdm/releases";
	public const string DefaultEdition = "lite";
	public const int SupportedManifestSchema = 1;
	public const int SupportedProtocolVersion = 1;
	private const string UpdateTempDirectoryPrefix = "hackpdm-update-";
	private static readonly TimeSpan s_defaultTempDirectoryMaxAge = TimeSpan.FromHours( 1 );

	private readonly record struct ParsedVersion( Version Core, string[] Prerelease ) : IComparable<ParsedVersion>
	{
		public int CompareTo( ParsedVersion other )
		{
			int coreCmp = this.Core.CompareTo( other.Core );
			if( coreCmp != 0 ) {
				return coreCmp;
			}

			bool leftHasPre = this.Prerelease.Length > 0;
			bool rightHasPre = other.Prerelease.Length > 0;
			if( !leftHasPre && !rightHasPre ) {
				return 0;
			}
			if( !leftHasPre ) {
				return 1;
			}
			if( !rightHasPre ) {
				return -1;
			}

			int minLen = Math.Min( this.Prerelease.Length, other.Prerelease.Length );
			for( int i = 0; i < minLen; i++ ) {
				int idCmp = ComparePrereleaseIdentifier( this.Prerelease[ i ], other.Prerelease[ i ] );
				if( idCmp != 0 ) {
					return idCmp;
				}
			}
			return this.Prerelease.Length.CompareTo( other.Prerelease.Length );
		}
	}

	private readonly record struct ManifestPackageMatch(
		string? LatestVersion,
		string DownloadUrl,
		string Sha256,
		string? ReleaseNotesUrl );

	private static readonly HttpClient s_http = new() { Timeout = TimeSpan.FromMinutes( 30 ) };
	private static readonly char[] s_clauseSeparators = [ ',', ';' ];
	private static readonly SearchValues<char> s_whitespaceChars = SearchValues.Create( " \t\r\n" );
	private static readonly (string Op, Func<ParsedVersion, ParsedVersion, bool> Match)[] s_versionOperators =
	[
		( ">=", static ( c, b ) => c.CompareTo( b ) >= 0 ),
		( "<=", static ( c, b ) => c.CompareTo( b ) <= 0 ),
		( "==", static ( c, b ) => c.CompareTo( b ) == 0 ),
		( ">", static ( c, b ) => c.CompareTo( b ) > 0 ),
		( "<", static ( c, b ) => c.CompareTo( b ) < 0 ),
		( "=", static ( c, b ) => c.CompareTo( b ) == 0 ),
	];

	public static Version Current { get; } = typeof( ClientUpdate ).Assembly.GetName().Version ?? new Version( 0, 0 );

	public static string CurrentText { get; } =
		typeof( ClientUpdate ).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
		?? Current.ToString();

	public static bool TryCompareVersions( string? left, string? right, out int comparison )
	{
		if( TryParseVersion( left, out ParsedVersion parsedLeft ) && TryParseVersion( right, out ParsedVersion parsedRight ) ) {
			comparison = parsedLeft.CompareTo( parsedRight );
			return true;
		}
		comparison = 0;
		return false;
	}

	public static bool IsOutdated( Version current, string? required )
		=> TryParseVersion( required, out ParsedVersion minimum )
			&& new ParsedVersion( Normalize( current ), [] ).CompareTo( minimum ) < 0;

	public static bool IsOutdated( string? current, string? required )
		=> TryCompareVersions( current, required, out int cmp ) && cmp < 0;

	public static bool IsVersionMismatch( Version current, string? requirement )
		=> !CheckVersion( current, requirement ).IsAllowed;

	public static VersionCheckResult CheckVersion( Version current, string? requirement )
		=> CheckVersionCore( new ParsedVersion( Normalize( current ), [] ), FormatVersion( current ), requirement );

	public static VersionCheckResult CheckVersion( string? current, string? requirement )
	{
		if( string.IsNullOrWhiteSpace( requirement ) ) {
			return new( true, null );
		}
		if( !TryParseVersion( current, out ParsedVersion parsedCurrent ) ) {
			return new( false, $"Invalid client version '{current}'." );
		}
		return CheckVersionCore( parsedCurrent, current!.Trim(), requirement );
	}

	public static VersionCheckResult CheckProtocolVersion( string? serverProtocolVersion )
	{
		if( string.IsNullOrWhiteSpace( serverProtocolVersion ) ) {
			return new( true, null );
		}

		string trimmed = serverProtocolVersion.Trim();
		if( !TryParseProtocolVersion( trimmed, out int major ) ) {
			return new(
				false,
				$"Invalid server protocol_version '{trimmed}' (expected integer or major.minor version; supported major: {SupportedProtocolVersion})." );
		}

		if( major != SupportedProtocolVersion ) {
			return new(
				false,
				$"Server protocol version '{trimmed}' (major {major}) is not supported by this client (supported protocol major: {SupportedProtocolVersion})." );
		}

		return new( true, null );
	}

	public static string CurrentRuntimeIdentifier()
		=> OperatingSystem.IsWindows()
			? "win-x64"
			: OperatingSystem.IsMacOS()
				? ( RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "osx-arm64" : "osx-x64" )
				: "linux-x64";

	public static bool TryNormalizeHttpUrl( string? raw, out string? safeUrl )
	{
		safeUrl = null;
		if( string.IsNullOrWhiteSpace( raw ) ) {
			return false;
		}
		string trimmed = raw.Trim();
		if( !Uri.TryCreate( trimmed, UriKind.Absolute, out Uri? uri ) ) {
			return false;
		}
		if( ( !string.Equals( uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase )
				&& !string.Equals( uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase ) )
			|| string.IsNullOrWhiteSpace( uri.Host ) ) {
			return false;
		}
		safeUrl = uri.AbsoluteUri;
		return true;
	}

	/// <summary>
	/// Resolves the active required client version expression, preferring legacy <c>client_version</c>
	/// and falling back to <c>client_releases_json.required_version</c>.
	/// </summary>
	public static string? ResolveRequiredVersion( string? scalarClientVersion, string? clientReleasesJson )
	{
		if( !string.IsNullOrWhiteSpace( scalarClientVersion ) ) {
			return scalarClientVersion.Trim();
		}
		if( string.IsNullOrWhiteSpace( clientReleasesJson ) ) {
			return null;
		}
		try {
			using JsonDocument doc = JsonDocument.Parse( clientReleasesJson );
			JsonElement root = doc.RootElement;
			if( !IsSupportedManifestRoot( root, out _ ) ) {
				return null;
			}
			string? manifestRequired = OdooTransport.OptionalString( root, "required_version" );
			return string.IsNullOrWhiteSpace( manifestRequired ) ? null : manifestRequired.Trim();
		} catch( JsonException ) {
			return null;
		}
	}

	/// <summary>
	/// Resolves the server's latest published client version from <c>client_releases_json</c>
	/// (matching the requested edition/RID or fallback) with fallback to legacy <c>client_latest_version</c>.
	/// </summary>
	public static string? ResolveLatestVersion(
		string? scalarLatestVersion,
		string? clientReleasesJson,
		string? edition = null,
		string? runtimeIdentifier = null )
	{
		if( !string.IsNullOrWhiteSpace( clientReleasesJson ) ) {
			string effectiveRid = string.IsNullOrWhiteSpace( runtimeIdentifier )
				? CurrentRuntimeIdentifier()
				: runtimeIdentifier.Trim();
			try {
				using JsonDocument doc = JsonDocument.Parse( clientReleasesJson );
				JsonElement root = doc.RootElement;
				if( IsSupportedManifestRoot( root, out _ )
					&& OdooTransport.TryKind( root, "editions", JsonValueKind.Object, out JsonElement editions ) ) {
					if( TryMatchEditionPackage( editions, root, edition, effectiveRid, out ManifestPackageMatch matched )
						&& !string.IsNullOrWhiteSpace( matched.LatestVersion ) ) {
						return matched.LatestVersion.Trim();
					}
					string lookupEdition = string.IsNullOrWhiteSpace( edition ) ? DefaultEdition : edition.Trim();
					if( TryGetPropertyIgnoreCase( editions, lookupEdition, out JsonElement edEl )
						&& edEl.ValueKind == JsonValueKind.Object ) {
						string? edLatest = OdooTransport.OptionalString( edEl, "latest_version" );
						if( !string.IsNullOrWhiteSpace( edLatest ) ) {
							return edLatest.Trim();
						}
					}
				}
			} catch( JsonException ) {
			}
		}

		return string.IsNullOrWhiteSpace( scalarLatestVersion ) ? null : scalarLatestVersion.Trim();
	}

	/// <summary>Evaluates legacy scalar <c>hp.settings</c> update metadata against <paramref name="current"/>.</summary>
	public static UpdateInfo? ResolveServerUpdateInfo(
		Version current,
		string? requiredRequirement,
		string? latestVersion,
		string? downloadUrl,
		string? rawSha256,
		bool isMandatory,
		out string? rejectionReason )
	{
		ArgumentNullException.ThrowIfNull( current );
		rejectionReason = null;
		string? sha = ParseSha256File( rawSha256 );
		if( string.IsNullOrWhiteSpace( downloadUrl ) || sha is null ) {
			return null;
		}

		string? latest = latestVersion?.Trim();
		if( !string.IsNullOrWhiteSpace( latest ) ) {
			if( !TryParseVersion( latest, out _ ) ) {
				rejectionReason = $"Server client_latest_version '{latest}' is not a valid version.";
				return null;
			}
			VersionCheckResult compat = CheckVersion( latest, requiredRequirement );
			if( !compat.IsAllowed ) {
				rejectionReason = $"Server published version '{latest}' does not satisfy required client_version '{requiredRequirement}': {compat.Reason}";
				return null;
			}
		}

		if( !isMandatory && !IsOutdated( current, latest ) ) {
			return null;
		}

		string versionLabel = !string.IsNullOrWhiteSpace( latest ) ? latest : ( requiredRequirement?.Trim() ?? "latest" );
		return new UpdateInfo( versionLabel, downloadUrl.Trim(), sha, DefaultReleaseNotesUrl, "Odoo Server", isMandatory );
	}

	/// <summary>
	/// Evaluates multi-platform <c>client_releases_json</c> (schema 1, per-RID package selection with edition
	/// matching/fallback) and falls back cleanly to legacy scalar <c>hp.settings</c> keys when no manifest package applies.
	/// </summary>
	public static UpdateInfo? ResolveServerUpdateInfo(
		Version current,
		string? requiredRequirement,
		string? clientReleasesJson,
		string? legacyLatestVersion,
		string? legacyDownloadUrl,
		string? legacyRawSha256,
		bool isMandatory,
		out string? rejectionReason,
		string? edition = null,
		string? runtimeIdentifier = null )
	{
		ArgumentNullException.ThrowIfNull( current );
		rejectionReason = null;
		string effectiveRid = string.IsNullOrWhiteSpace( runtimeIdentifier )
			? CurrentRuntimeIdentifier()
			: runtimeIdentifier.Trim();

		bool manifestHandled = TryResolveFromManifest(
			current,
			requiredRequirement,
			clientReleasesJson,
			edition,
			effectiveRid,
			isMandatory,
			out UpdateInfo? manifestInfo,
			out string? manifestRejection,
			out string? manifestRequiredVersion );

		if( manifestHandled ) {
			rejectionReason = manifestRejection;
			return manifestInfo;
		}

		string? effectiveRequired = string.IsNullOrWhiteSpace( requiredRequirement )
			? manifestRequiredVersion
			: requiredRequirement;
		UpdateInfo? legacyInfo = ResolveServerUpdateInfo(
			current,
			effectiveRequired,
			legacyLatestVersion,
			legacyDownloadUrl,
			legacyRawSha256,
			isMandatory,
			out string? legacyRejection );
		if( legacyInfo is not null ) {
			return legacyInfo;
		}

		rejectionReason = legacyRejection ?? manifestRejection;
		return null;
	}

	public static async Task<Result<string>> DownloadInstallerAsync(
		string? source, string? sha256, string? targetDirectory = null, CancellationToken token = default )
	{
		if( string.IsNullOrWhiteSpace( source ) ) {
			return Result<string>.Fail( "the server does not say where to download the client (hp.settings client_download_url)" );
		}
		string expected = ( sha256 ?? "" ).Trim().ToLowerInvariant();
		if( !Checksums.IsHexDigest( expected.AsSpan(), 64 ) ) {
			return Result<string>.Fail( "the server gives no valid SHA-256 for the installer (hp.settings client_download_sha256), so it cannot be checked" );
		}

		source = source.Trim();
		bool hasUri = Uri.TryCreate( source, UriKind.Absolute, out Uri? uri );
		if( hasUri && string.Equals( uri!.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase ) && !uri.IsLoopback ) {
			HackLogger.Warn( "Updater", $"Refusing insecure plaintext HTTP installer URL '{source}'." );
			return Result<string>.Fail(
				$"refusing insecure HTTP installer URL '{source}'; installer downloads require HTTPS (http:// is allowed only for loopback hosts)" );
		}

		bool web = hasUri && ( string.Equals( uri!.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase )
			|| string.Equals( uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase ) );
		string localSource = uri is { IsFile: true } ? uri.LocalPath : source;
		string fileName = Path.GetFileName( web ? uri!.AbsolutePath : localSource );
		if( string.IsNullOrEmpty( fileName ) ) {
			fileName = OperatingSystem.IsWindows() ? "HackPDM-setup.exe" : "HackPDM-setup";
		}

		bool createdTempDir = targetDirectory is null;
		if( targetDirectory is null ) {
			_ = CleanupStaleUpdateDirectories();
			targetDirectory = Path.Combine( Path.GetTempPath(), $"{UpdateTempDirectoryPrefix}{Guid.NewGuid():N}" );
		}
		string target = Path.Combine( targetDirectory, fileName );
		string partial = target + ".download";

		try {
			Directory.CreateDirectory( targetDirectory );
			string actual = await DownloadAndHashAsync( web ? uri : null, localSource, partial, token ).ConfigureAwait( false );
			if( actual != expected ) {
				CleanupFailedDownload( partial, createdTempDir ? targetDirectory : null );
				HackLogger.Error( "Updater",
					$"SHA-256 mismatch for installer from '{source}': expected={expected}, actual={actual}; file deleted." );
				return Result<string>.Fail( $"the downloaded installer does not match the server's SHA-256 (got {actual}); it was deleted" );
			}

			File.Move( partial, target, overwrite: true );
			HackLogger.Info( "Updater", $"Downloaded and verified installer '{fileName}' (sha256={actual})." );
			return Result<string>.Success( target );
		} catch( Exception e ) when(
			e is IOException or UnauthorizedAccessException or HttpRequestException or TaskCanceledException
			&& !token.IsCancellationRequested ) {
			CleanupFailedDownload( partial, createdTempDir ? targetDirectory : null );
			HackLogger.Error( "Updater", $"Installer download from '{source}' failed: {e.Message}", e );
			return Result<string>.Fail( $"could not download the installer from {source}: {e.Message}" );
		} catch {
			CleanupFailedDownload( partial, createdTempDir ? targetDirectory : null );
			throw;
		}
	}

	public static int CleanupStaleUpdateDirectories( string? baseTempDirectory = null, TimeSpan? minAge = null )
	{
		TimeSpan age = minAge ?? s_defaultTempDirectoryMaxAge;
		if( age < TimeSpan.Zero ) {
			throw new ArgumentOutOfRangeException( nameof( minAge ), minAge, "Minimum age cannot be negative." );
		}

		string root = string.IsNullOrWhiteSpace( baseTempDirectory )
			? Path.GetTempPath()
			: baseTempDirectory;
		if( !Directory.Exists( root ) ) {
			return 0;
		}

		DateTime cutoffUtc = DateTime.UtcNow - age;
		int removed = 0;
		try {
			foreach( string dir in Directory.EnumerateDirectories( root, $"{UpdateTempDirectoryPrefix}*", SearchOption.TopDirectoryOnly ) ) {
				if( TryDeleteIfStale( dir, cutoffUtc ) ) {
					removed++;
				}
			}
		} catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException ) {
		}
		return removed;
	}

	public static string? ParseSha256File( string? content )
	{
		if( string.IsNullOrWhiteSpace( content ) ) {
			return null;
		}
		ReadOnlySpan<char> span = content.AsSpan().TrimStart();
		int end = span.IndexOfAny( s_whitespaceChars );
		ReadOnlySpan<char> token = end >= 0 ? span[ ..end ] : span;
		return Checksums.IsHexDigest( token, 64 ) ? token.ToString().ToLowerInvariant() : null;
	}

	public static string GetPlatformAssetSuffix()
		=> OperatingSystem.IsWindows()
			? "-win-x64-setup.exe"
			: OperatingSystem.IsMacOS()
				? ( RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "-osx-arm64.tar.gz" : "-osx-x64.tar.gz" )
				: "-linux-x64.tar.gz";

	public static async Task<Result<UpdateInfo?>> CheckGitHubLatestReleaseAsync(
		string ownerRepo = "moonxbears/wyrmpdm", CancellationToken token = default )
	{
		try {
			string apiUrl = $"https://api.github.com/repos/{ownerRepo}/releases/latest";
			using HttpResponseMessage resp = await SendGitHubGetAsync( apiUrl, acceptJson: true, token ).ConfigureAwait( false );
			if( !resp.IsSuccessStatusCode ) {
				return Result<UpdateInfo?>.Fail( $"GitHub release check returned HTTP {(int)resp.StatusCode}." );
			}

			await using Stream stream = await resp.Content.ReadAsStreamAsync( token ).ConfigureAwait( false );
			using JsonDocument doc = await JsonDocument.ParseAsync( stream, cancellationToken: token ).ConfigureAwait( false );
			JsonElement root = doc.RootElement;

			string tag = OdooTransport.OptionalString( root, "tag_name" ) ?? "";
			string versionText = tag.Trim().TrimStart( 'v', 'V' );
			bool isOutdated = TryParseVersion( CurrentText, out _ )
				? IsOutdated( CurrentText, versionText )
				: IsOutdated( Current, versionText );
			if( !isOutdated ) {
				return Result<UpdateInfo?>.Success( null );
			}

			string suffix = GetPlatformAssetSuffix();
			(string? downloadUrl, string? shaUrl) = FindReleaseAssets( root, suffix );
			if( string.IsNullOrWhiteSpace( downloadUrl ) || string.IsNullOrWhiteSpace( shaUrl ) ) {
				return Result<UpdateInfo?>.Fail( $"Release {tag} does not include a verified package for this platform ({suffix})." );
			}

			using HttpResponseMessage shaResp = await SendGitHubGetAsync( shaUrl, acceptJson: false, token )
				.ConfigureAwait( false );
			shaResp.EnsureSuccessStatusCode();
			string? sha256 = ParseSha256File( await shaResp.Content.ReadAsStringAsync( token ).ConfigureAwait( false ) );
			if( sha256 is null ) {
				return Result<UpdateInfo?>.Fail( $"Release {tag} checksum file could not be parsed." );
			}

			string? htmlUrl = OdooTransport.OptionalString( root, "html_url" );
			return Result<UpdateInfo?>.Success(
				new UpdateInfo( versionText, downloadUrl, sha256, htmlUrl, "GitHub Releases", IsMandatory: false ) );
		} catch( Exception e ) when(
			e is HttpRequestException or IOException or TaskCanceledException or JsonException && !token.IsCancellationRequested ) {
			return Result<UpdateInfo?>.Fail( $"Could not check GitHub Releases: {e.Message}" );
		}
	}

	private static bool TryResolveFromManifest(
		Version current,
		string? requiredRequirement,
		string? clientReleasesJson,
		string? requestedEdition,
		string rid,
		bool isMandatory,
		out UpdateInfo? info,
		out string? rejectionReason,
		out string? manifestRequiredVersion )
	{
		info = null;
		rejectionReason = null;
		manifestRequiredVersion = null;
		if( string.IsNullOrWhiteSpace( clientReleasesJson ) ) {
			return false;
		}

		try {
			using JsonDocument doc = JsonDocument.Parse( clientReleasesJson );
			JsonElement root = doc.RootElement;
			if( !IsSupportedManifestRoot( root, out string? schemaError ) ) {
				rejectionReason = schemaError;
				return false;
			}

			manifestRequiredVersion = OdooTransport.OptionalString( root, "required_version" );
			string? effectiveRequired = string.IsNullOrWhiteSpace( requiredRequirement )
				? manifestRequiredVersion
				: requiredRequirement;

			if( !OdooTransport.TryKind( root, "editions", JsonValueKind.Object, out JsonElement editions ) ) {
				return false;
			}
			if( !TryMatchEditionPackage( editions, root, requestedEdition, rid, out ManifestPackageMatch matched ) ) {
				return false;
			}

			info = ResolveServerUpdateInfo(
				current,
				effectiveRequired,
				matched.LatestVersion,
				matched.DownloadUrl,
				matched.Sha256,
				isMandatory,
				out rejectionReason );
			if( info is not null && TryNormalizeHttpUrl( matched.ReleaseNotesUrl, out string? safeNotes ) ) {
				info = info with { ReleaseNotesUrl = safeNotes };
			}
			return true;
		} catch( JsonException ex ) {
			rejectionReason = $"Server client_releases_json is invalid JSON: {ex.Message}";
			return false;
		}
	}

	private static bool IsSupportedManifestRoot( JsonElement root, out string? error )
	{
		error = null;
		if( root.ValueKind != JsonValueKind.Object ) {
			error = "Server client_releases_json must be a JSON object.";
			return false;
		}
		if( root.TryGetProperty( "schema", out JsonElement schemaEl ) ) {
			if( schemaEl.ValueKind != JsonValueKind.Number || !schemaEl.TryGetInt32( out int schema ) || schema != SupportedManifestSchema ) {
				error = $"Unsupported server client_releases_json schema '{schemaEl.GetRawText()}'.";
				return false;
			}
		}
		return true;
	}

	private static bool TryMatchEditionPackage(
		JsonElement editions,
		JsonElement root,
		string? requestedEdition,
		string rid,
		out ManifestPackageMatch match )
	{
		match = default;
		if( !string.IsNullOrWhiteSpace( requestedEdition ) ) {
			return TryGetPropertyIgnoreCase( editions, requestedEdition.Trim(), out JsonElement explicitEl )
				&& TryExtractEditionPackage( explicitEl, root, rid, out match );
		}

		// Unsplit client defaults to "lite", then falls back to "full" and any other edition providing this RID.
		if( TryGetPropertyIgnoreCase( editions, DefaultEdition, out JsonElement liteEl )
			&& TryExtractEditionPackage( liteEl, root, rid, out match ) ) {
			return true;
		}
		if( TryGetPropertyIgnoreCase( editions, "full", out JsonElement fullEl )
			&& TryExtractEditionPackage( fullEl, root, rid, out match ) ) {
			return true;
		}
		foreach( JsonProperty prop in editions.EnumerateObject() ) {
			if( TryExtractEditionPackage( prop.Value, root, rid, out match ) ) {
				return true;
			}
		}
		return false;
	}

	private static bool TryExtractEditionPackage(
		JsonElement editionEl,
		JsonElement root,
		string rid,
		out ManifestPackageMatch match )
	{
		match = default;
		if( editionEl.ValueKind != JsonValueKind.Object ) {
			return false;
		}
		if( !OdooTransport.TryKind( editionEl, "packages", JsonValueKind.Object, out JsonElement packages ) ) {
			return false;
		}
		if( !TryGetPropertyIgnoreCase( packages, rid, out JsonElement pkg ) || pkg.ValueKind != JsonValueKind.Object ) {
			return false;
		}

		string? url = OdooTransport.OptionalString( pkg, "url" );
		string? rawSha = OdooTransport.OptionalString( pkg, "sha256" );
		if( string.IsNullOrWhiteSpace( url ) || ParseSha256File( rawSha ) is not { } sha ) {
			return false;
		}

		string? latest = OdooTransport.OptionalString( editionEl, "latest_version" );
		string? notes = OdooTransport.OptionalString( editionEl, "release_notes_url" )
			?? OdooTransport.OptionalString( root, "release_notes_url" );
		match = new ManifestPackageMatch( latest, url.Trim(), sha, notes );
		return true;
	}

	private static bool TryGetPropertyIgnoreCase( JsonElement obj, string name, out JsonElement value )
	{
		if( obj.TryGetProperty( name, out value ) ) {
			return true;
		}
		foreach( JsonProperty prop in obj.EnumerateObject() ) {
			if( string.Equals( prop.Name, name, StringComparison.OrdinalIgnoreCase ) ) {
				value = prop.Value;
				return true;
			}
		}
		value = default;
		return false;
	}

	private static VersionCheckResult CheckVersionCore(
		ParsedVersion normalizedCurrent, string displayCurrent, string? requirement )
	{
		if( string.IsNullOrWhiteSpace( requirement ) ) {
			return new( true, null );
		}

		string spec = requirement.Trim();
		int dashIdx = spec.IndexOf( " - ", StringComparison.Ordinal );
		if( dashIdx >= 0 ) {
			if( !TryParseVersion( spec[ ..dashIdx ].Trim(), out ParsedVersion minVer )
				|| !TryParseVersion( spec[ ( dashIdx + 3 ).. ].Trim(), out ParsedVersion maxVer ) ) {
				return new( false, $"Invalid server client_version range '{spec}'." );
			}
			if( minVer.CompareTo( maxVer ) > 0 ) {
				return new( false, $"Invalid server client_version range '{spec}' (minimum exceeds maximum)." );
			}
			return normalizedCurrent.CompareTo( minVer ) >= 0 && normalizedCurrent.CompareTo( maxVer ) <= 0
				? new( true, null )
				: new( false, $"Client version {displayCurrent} is outside the allowed server version range '{spec}'." );
		}

		foreach( string clause in TokenizeClauses( spec ) ) {
			(Func<ParsedVersion, ParsedVersion, bool> match, string verText) = ParseClauseOperator( clause );
			if( !TryParseVersion( verText, out ParsedVersion bound ) ) {
				return new( false, $"Invalid server client_version requirement '{spec}'." );
			}
			if( !match( normalizedCurrent, bound ) ) {
				return new( false, $"Client version {displayCurrent} does not match the server's required version '{spec}'." );
			}
		}
		return new( true, null );
	}

	private static bool TryParseVersion( string? raw, out ParsedVersion parsed )
	{
		parsed = default;
		if( string.IsNullOrWhiteSpace( raw ) ) {
			return false;
		}

		string text = raw.Trim();
		if( text.AsSpan().IndexOfAny( s_whitespaceChars ) >= 0 ) {
			return false;
		}

		int plusIdx = text.IndexOf( '+' );
		if( plusIdx >= 0 ) {
			if( plusIdx + 1 >= text.Length ) {
				return false;
			}
			text = text[ ..plusIdx ];
		}

		string coreText = text;
		string[] prerelease = [];
		int dashIdx = text.IndexOf( '-' );
		if( dashIdx >= 0 ) {
			coreText = text[ ..dashIdx ];
			string preText = text[ ( dashIdx + 1 ).. ];
			if( preText.Length == 0 ) {
				return false;
			}
			prerelease = preText.Split( '.' );
			foreach( string part in prerelease ) {
				if( part.Length == 0 ) {
					return false;
				}
				foreach( char c in part ) {
					if( !char.IsAsciiLetterOrDigit( c ) && c != '-' ) {
						return false;
					}
				}
			}
		}

		if( !Version.TryParse( coreText, out Version? core ) ) {
			return false;
		}

		parsed = new ParsedVersion( Normalize( core ), prerelease );
		return true;
	}

	private static bool TryParseProtocolVersion( string text, out int major )
	{
		major = 0;
		int dotIndex = text.IndexOf( '.' );
		if( dotIndex < 0 ) {
			return int.TryParse( text, NumberStyles.None, CultureInfo.InvariantCulture, out major );
		}

		ReadOnlySpan<char> span = text.AsSpan();
		ReadOnlySpan<char> majorSpan = span[ ..dotIndex ];
		ReadOnlySpan<char> minorSpan = span[ ( dotIndex + 1 ).. ];
		return minorSpan.IndexOf( '.' ) < 0
			&& int.TryParse( majorSpan, NumberStyles.None, CultureInfo.InvariantCulture, out major )
			&& int.TryParse( minorSpan, NumberStyles.None, CultureInfo.InvariantCulture, out int _ );
	}

	private static int ComparePrereleaseIdentifier( string left, string right )
	{
		bool leftNum = IsAsciiDigits( left );
		bool rightNum = IsAsciiDigits( right );
		if( leftNum && rightNum ) {
			ReadOnlySpan<char> a = left.AsSpan().TrimStart( '0' );
			ReadOnlySpan<char> b = right.AsSpan().TrimStart( '0' );
			int lenCmp = a.Length.CompareTo( b.Length );
			return lenCmp != 0 ? lenCmp : a.SequenceCompareTo( b );
		}
		if( leftNum != rightNum ) {
			return leftNum ? -1 : 1;
		}
		return string.CompareOrdinal( left, right );
	}

	private static bool IsAsciiDigits( string value )
	{
		if( value.Length == 0 ) {
			return false;
		}
		foreach( char c in value ) {
			if( !char.IsAsciiDigit( c ) ) {
				return false;
			}
		}
		return true;
	}

	private static List<string> TokenizeClauses( string spec )
	{
		const StringSplitOptions SplitOpts = StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries;
		List<string> clauses = [];
		foreach( string token in spec.Split( s_clauseSeparators, SplitOpts ) ) {
			string[] parts = token.Split( ' ', SplitOpts );
			for( int i = 0; i < parts.Length; i++ ) {
				bool isBareOp = i + 1 < parts.Length && Array.Exists( s_versionOperators, o => o.Op == parts[ i ] );
				clauses.Add( isBareOp ? parts[ i ] + parts[ ++i ] : parts[ i ] );
			}
		}
		return clauses;
	}

	private static (Func<ParsedVersion, ParsedVersion, bool> Match, string VersionText) ParseClauseOperator( string clause )
	{
		foreach( (string op, Func<ParsedVersion, ParsedVersion, bool> match) in s_versionOperators ) {
			if( clause.StartsWith( op, StringComparison.Ordinal ) ) {
				return ( match, clause[ op.Length.. ].Trim() );
			}
		}
		return ( s_versionOperators[ 2 ].Match, clause );
	}

	private static Version Normalize( Version v )
		=> new( v.Major, Math.Max( 0, v.Minor ), Math.Max( 0, v.Build ), Math.Max( 0, v.Revision ) );

	private static string FormatVersion( Version v )
		=> v.Revision > 0
			? $"{v.Major}.{v.Minor}.{Math.Max( 0, v.Build )}.{v.Revision}"
			: $"{v.Major}.{v.Minor}.{Math.Max( 0, v.Build )}";

	private static async Task<string> DownloadAndHashAsync(
		Uri? webUri, string localSource, string partialPath, CancellationToken token )
	{
		using IncrementalHash hasher = IncrementalHash.CreateHash( HashAlgorithmName.SHA256 );
		await using FileStream output = new(
			partialPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true );
		using HttpResponseMessage? response = webUri is not null
			? await s_http.GetAsync( webUri, HttpCompletionOption.ResponseHeadersRead, token ).ConfigureAwait( false )
			: null;
		response?.EnsureSuccessStatusCode();
		await using Stream input = response is not null
			? await response.Content.ReadAsStreamAsync( token ).ConfigureAwait( false )
			: new FileStream( localSource, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true );

		byte[] buffer = ArrayPool<byte>.Shared.Rent( 64 * 1024 );
		try {
			int read;
			while( ( read = await input.ReadAsync( buffer.AsMemory( 0, buffer.Length ), token ).ConfigureAwait( false ) ) > 0 ) {
				hasher.AppendData( buffer.AsSpan( 0, read ) );
				await output.WriteAsync( buffer.AsMemory( 0, read ), token ).ConfigureAwait( false );
			}
		} finally {
			ArrayPool<byte>.Shared.Return( buffer );
		}
		Span<byte> digest = stackalloc byte[ SHA256.HashSizeInBytes ];
		hasher.GetHashAndReset( digest );
		return Convert.ToHexStringLower( digest );
	}

	private static void CleanupFailedDownload( string partialPath, string? autoCreatedDirectory )
	{
		AtomicFileStore.TryDelete( partialPath );
		if( autoCreatedDirectory is null ) {
			return;
		}
		try {
			if( Directory.Exists( autoCreatedDirectory ) && !Directory.EnumerateFileSystemEntries( autoCreatedDirectory ).Any() ) {
				Directory.Delete( autoCreatedDirectory, recursive: false );
			}
		} catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException ) {
		}
	}

	private static bool TryDeleteIfStale( string directory, DateTime cutoffUtc )
	{
		try {
			if( Directory.GetLastWriteTimeUtc( directory ) > cutoffUtc ) {
				return false;
			}
			Directory.Delete( directory, recursive: true );
			return true;
		} catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException ) {
			return false;
		}
	}

	private static async Task<HttpResponseMessage> SendGitHubGetAsync( string url, bool acceptJson, CancellationToken token )
	{
		using HttpRequestMessage req = new( HttpMethod.Get, url );
		req.Headers.UserAgent.Add( new ProductInfoHeaderValue( "HackPDM", CurrentText ) );
		if( acceptJson ) {
			req.Headers.Accept.Add( new MediaTypeWithQualityHeaderValue( "application/vnd.github+json" ) );
		}
		return await s_http.SendAsync( req, HttpCompletionOption.ResponseHeadersRead, token ).ConfigureAwait( false );
	}

	private static (string? DownloadUrl, string? ShaUrl) FindReleaseAssets( JsonElement root, string suffix )
	{
		string shaSuffix = suffix + ".sha256";
		string? downloadUrl = null;
		string? shaUrl = null;
		if( !OdooTransport.TryKind( root, "assets", JsonValueKind.Array, out JsonElement assetsEl ) ) {
			return ( null, null );
		}
		foreach( JsonElement asset in assetsEl.EnumerateArray() ) {
			string name = OdooTransport.OptionalString( asset, "name" ) ?? "";
			string url = OdooTransport.OptionalString( asset, "browser_download_url" ) ?? "";
			if( string.IsNullOrEmpty( url ) ) {
				continue;
			}
			if( name.EndsWith( suffix, StringComparison.OrdinalIgnoreCase ) ) {
				downloadUrl = url;
			} else if( name.EndsWith( shaSuffix, StringComparison.OrdinalIgnoreCase ) ) {
				shaUrl = url;
			}
		}
		return ( downloadUrl, shaUrl );
	}
}