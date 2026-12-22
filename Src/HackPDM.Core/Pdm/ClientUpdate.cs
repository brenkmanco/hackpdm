using System.Buffers;
using System.ComponentModel;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;

namespace HackPDM.Core.Pdm;

public readonly record struct VersionCheckResult( bool IsAllowed, string? Reason );

[Bindable( true )]
public sealed record UpdateInfo(
	string Version, string DownloadUrl, string Sha256, string? ReleaseNotesUrl, string Source, bool IsMandatory );

/// <summary>Checks client version against Odoo's client_version/client_releases_json policy and downloads SHA-256 verified installers.</summary>
public static partial class ClientUpdate
{
	public const string DefaultReleaseNotesUrl = "https://github.com/moonxbears/wyrmpdm/releases";
	public const string DefaultEdition = "lite";
	public const int SupportedManifestSchema = 1;
	public const int SupportedProtocolVersion = 1;
	public const string AllowUncUpdatesEnvVar = "HACKPDM_ALLOW_UNC_UPDATES";
	public const int MaxMetadataBytes = 2 * 1024 * 1024;
	public const int MaxChecksumBytes = 4 * 1024;
	public const long MaxInstallerBytes = 512L * 1024 * 1024;
	internal const int MaxRedirects = 5;
	private const string UpdateTempDirectoryPrefix = "hackpdm-update-";
	private static readonly TimeSpan s_defaultTempDirectoryMaxAge = TimeSpan.FromHours( 1 );
	private static readonly TimeSpan MetadataTimeout = TimeSpan.FromSeconds( 30 );
	private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes( 30 );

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

	private static readonly HttpClient s_http = new( CreateSocketsHandler() )
	{
		Timeout = Timeout.InfiniteTimeSpan,
	};

	public static IReadOnlySet<string> AllowedGitHubApiHosts { get; } =
		new HashSet<string>( StringComparer.OrdinalIgnoreCase ) { "api.github.com" };

	public static IReadOnlySet<string> AllowedGitHubWebHosts { get; } =
		new HashSet<string>( StringComparer.OrdinalIgnoreCase ) { "github.com" };

	public static IReadOnlySet<string> AllowedGitHubAssetHosts { get; } =
		new HashSet<string>( StringComparer.OrdinalIgnoreCase ) { "github.com", "objects.githubusercontent.com", ".githubusercontent.com" };

	private static readonly HashSet<string> ReservedWindowsNames = new( StringComparer.OrdinalIgnoreCase )
	{
		"CON", "PRN", "AUX", "NUL",
		"COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
		"LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
	};

	private static readonly SearchValues<char> ForbiddenFileNameChars = BuildForbiddenFileNameChars();
	private static readonly char[] s_clauseSeparators = [ ',', ';' ];
	private static readonly SearchValues<char> s_whitespaceChars = SearchValues.Create( " \t\r\n" );

	[GeneratedRegex( @"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$", RegexOptions.CultureInvariant )]
	private static partial Regex OwnerRepoRegex();

	private static SocketsHttpHandler CreateSocketsHandler() => new() {
		AllowAutoRedirect = false,
		AutomaticDecompression = DecompressionMethods.None,
		ConnectTimeout = TimeSpan.FromSeconds( 15 ),
		PooledConnectionLifetime = TimeSpan.FromMinutes( 2 ),
	};

	private static SearchValues<char> BuildForbiddenFileNameChars()
	{
		HashSet<char> chars = [ .. Path.GetInvalidFileNameChars() ];
		foreach( char c in new[] { '<', '>', ':', '"', '/', '\\', '|', '?', '*', '%' } ) {
			chars.Add( c );
		}
		return SearchValues.Create( [ .. chars ] );
	}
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

	public static string CurrentText { get; } = ResolveVersionText( typeof( ClientUpdate ).Assembly, Current );

	internal static string ResolveVersionText( Assembly assembly, Version fallback )
	{
		ArgumentNullException.ThrowIfNull( assembly );
		ArgumentNullException.ThrowIfNull( fallback );
		string? informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Trim();
		return !string.IsNullOrEmpty( informational ) ? informational : FormatVersion( fallback );
	}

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
		return ResolveServerUpdateInfoCore(
			new ParsedVersion( Normalize( current ), [] ),
			requiredRequirement,
			latestVersion,
			downloadUrl,
			rawSha256,
			isMandatory,
			out rejectionReason );
	}

	/// <summary>
	/// Evaluates legacy scalar <c>hp.settings</c> update metadata against full semantic version text
	/// <paramref name="current"/> (preserving prerelease identifiers such as <c>1.2.0-rc1</c>).
	/// </summary>
	public static UpdateInfo? ResolveServerUpdateInfo(
		string current,
		string? requiredRequirement,
		string? latestVersion,
		string? downloadUrl,
		string? rawSha256,
		bool isMandatory,
		out string? rejectionReason )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( current );
		if( !TryParseVersion( current, out ParsedVersion parsedCurrent ) ) {
			rejectionReason = $"Invalid client version '{current}'.";
			return null;
		}
		return ResolveServerUpdateInfoCore(
			parsedCurrent,
			requiredRequirement,
			latestVersion,
			downloadUrl,
			rawSha256,
			isMandatory,
			out rejectionReason );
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
		return ResolveServerUpdateInfoCore(
			new ParsedVersion( Normalize( current ), [] ),
			requiredRequirement,
			clientReleasesJson,
			legacyLatestVersion,
			legacyDownloadUrl,
			legacyRawSha256,
			isMandatory,
			out rejectionReason,
			edition,
			runtimeIdentifier );
	}

	/// <summary>
	/// Evaluates multi-platform <c>client_releases_json</c> against full semantic version text
	/// <paramref name="current"/> (preserving prerelease identifiers such as <c>1.2.0-rc1</c>) and falls back
	/// cleanly to legacy scalar <c>hp.settings</c> keys when no manifest package applies.
	/// </summary>
	public static UpdateInfo? ResolveServerUpdateInfo(
		string current,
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
		ArgumentException.ThrowIfNullOrWhiteSpace( current );
		if( !TryParseVersion( current, out ParsedVersion parsedCurrent ) ) {
			rejectionReason = $"Invalid client version '{current}'.";
			return null;
		}
		return ResolveServerUpdateInfoCore(
			parsedCurrent,
			requiredRequirement,
			clientReleasesJson,
			legacyLatestVersion,
			legacyDownloadUrl,
			legacyRawSha256,
			isMandatory,
			out rejectionReason,
			edition,
			runtimeIdentifier );
	}

	private static UpdateInfo? ResolveServerUpdateInfoCore(
		ParsedVersion current,
		string? requiredRequirement,
		string? latestVersion,
		string? downloadUrl,
		string? rawSha256,
		bool isMandatory,
		out string? rejectionReason )
	{
		rejectionReason = null;
		string? sha = ParseSha256File( rawSha256 );
		if( string.IsNullOrWhiteSpace( downloadUrl ) || sha is null ) {
			return null;
		}
		if( ValidateDownloadSource( downloadUrl, allowUnc: IsUncUpdatesAllowed() ) is { } urlError ) {
			rejectionReason = urlError;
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

		if( !isMandatory && !( TryParseVersion( latest, out ParsedVersion parsedLatest ) && current.CompareTo( parsedLatest ) < 0 ) ) {
			return null;
		}

		string versionLabel = !string.IsNullOrWhiteSpace( latest ) ? latest : ( requiredRequirement?.Trim() ?? "latest" );
		return new UpdateInfo( versionLabel, downloadUrl.Trim(), sha, DefaultReleaseNotesUrl, "Odoo Server", isMandatory );
	}

	private static UpdateInfo? ResolveServerUpdateInfoCore(
		ParsedVersion current,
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
		UpdateInfo? legacyInfo = ResolveServerUpdateInfoCore(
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

	public static bool IsUncUpdatesAllowed()
	{
		string? value = Environment.GetEnvironmentVariable( AllowUncUpdatesEnvVar );
		return value is not null
			&& ( value.Trim().Equals( "1", StringComparison.Ordinal )
				|| value.Trim().Equals( "true", StringComparison.OrdinalIgnoreCase ) );
	}

	public static string RedactUrlForLog( string? raw )
	{
		if( string.IsNullOrWhiteSpace( raw ) ) {
			return "(unset)";
		}
		string trimmed = raw.Trim();
		if( Uri.TryCreate( trimmed, UriKind.Absolute, out Uri? uri )
			&& ( uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps )
			&& !string.IsNullOrEmpty( uri.Host ) ) {
			return uri.GetComponents( UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped );
		}
		int cut = trimmed.IndexOfAny( [ '?', '#' ] );
		string withoutQuery = cut >= 0 ? trimmed[ ..cut ] : trimmed;
		return LogRedactor.Redact( withoutQuery );
	}

	public static bool IsSafeHttpsUrl(
		string? raw,
		out Uri? uri,
		IReadOnlySet<string>? allowedHosts = null )
	{
		uri = null;
		if( string.IsNullOrWhiteSpace( raw ) || ContainsControlChars( raw ) ) {
			return false;
		}

		string trimmed = raw.Trim();
		if( HasBackslashInAuthority( trimmed ) || OdooEndpoint.HasAtInAuthority( trimmed ) ) {
			return false;
		}
		if( !Uri.TryCreate( trimmed, UriKind.Absolute, out Uri? parsed ) ) {
			return false;
		}
		if( parsed.Scheme != Uri.UriSchemeHttps ) {
			return false;
		}
		if( !string.IsNullOrEmpty( parsed.UserInfo ) ) {
			return false;
		}
		if( string.IsNullOrEmpty( parsed.Host )
			|| Uri.CheckHostName( parsed.Host ) == UriHostNameType.Unknown
			|| parsed.Port <= 0 ) {
			return false;
		}
		if( ContainsControlChars( parsed.AbsoluteUri ) ) {
			return false;
		}
		if( allowedHosts is not null && !HostMatchesAllowlist( parsed.Host, allowedHosts ) ) {
			return false;
		}

		uri = parsed;
		return true;
	}

	public static bool IsAllowedUncPath( string? raw )
	{
		if( string.IsNullOrWhiteSpace( raw ) || ContainsControlChars( raw ) ) {
			return false;
		}

		string trimmed = raw.Trim();
		if( trimmed.Length < 5
			|| trimmed[ 0 ] != '\\'
			|| trimmed[ 1 ] != '\\'
			|| trimmed[ 2 ] is '\\' or '?' or '.' ) {
			return false;
		}
		if( trimmed.Contains( '/' ) ) {
			return false;
		}

		string[] segments = trimmed[ 2.. ].Split( '\\' );
		if( segments.Length < 3 ) {
			return false;
		}

		string server = segments[ 0 ];
		if( string.IsNullOrWhiteSpace( server )
			|| server is "." or ".."
			|| server.Contains( ' ' )
			|| server.IndexOfAny( [ ':', '*', '?', '"', '<', '>', '|', '%', '@' ] ) >= 0
			|| ContainsControlChars( server ) ) {
			return false;
		}

		string share = segments[ 1 ];
		if( !IsSafePathSegment( share ) ) {
			return false;
		}
		if( share.Length == 2 && char.IsAsciiLetter( share[ 0 ] ) && share[ 1 ] == '$' ) {
			return false;
		}

		for( int i = 2; i < segments.Length; i++ ) {
			if( !IsSafePathSegment( segments[ i ] ) ) {
				return false;
			}
		}

		string fileName = segments[ ^1 ];
		return IsSafeInstallerFileName( fileName, isWindows: true ) || IsSafeInstallerFileName( fileName, isWindows: false );
	}

	public static bool IsSafeInstallerFileName( string? name, bool isWindows )
	{
		if( !LocalFileWriter.IsSingleSafeFileName( name ) ) {
			return false;
		}
		if( name.EndsWith( '.' ) || name.EndsWith( ' ' ) ) {
			return false;
		}
		if( ContainsControlChars( name ) || name.AsSpan().IndexOfAny( ForbiddenFileNameChars ) >= 0 ) {
			return false;
		}

		int firstDot = name.IndexOf( '.' );
		ReadOnlySpan<char> baseName = ( firstDot >= 0 ? name.AsSpan( 0, firstDot ) : name.AsSpan() ).TrimEnd( ' ' );
		if( baseName.Length == 0 || ReservedWindowsNames.Contains( baseName.ToString() ) ) {
			return false;
		}

		if( isWindows ) {
			return ( name.EndsWith( ".exe", StringComparison.OrdinalIgnoreCase ) || name.EndsWith( ".msi", StringComparison.OrdinalIgnoreCase ) )
				&& name.Length > 4;
		}

		return name.EndsWith( ".tar.gz", StringComparison.OrdinalIgnoreCase ) && name.Length > 7;
	}

	public static string? ValidateDownloadSource( string? source, bool allowUnc = false )
	{
		if( string.IsNullOrWhiteSpace( source ) ) {
			return "the server does not say where to download the client (hp.settings client_download_url)";
		}
		if( ContainsControlChars( source ) ) {
			return "the download URL contains invalid control characters";
		}

		string trimmed = source.Trim();
		if( IsSafeHttpsUrl( trimmed, out Uri? httpsUri ) ) {
			string rawSegment = ExtractRawWebSegment( trimmed );
			if( rawSegment is "." or ".." ) {
				return $"the download URL points to an unsupported or unsafe installer filename '{rawSegment}'";
			}
			string fileName = ExtractFileNameFromUrlPath( httpsUri!.AbsolutePath );
			if( !string.IsNullOrEmpty( fileName )
				&& !IsSafeInstallerFileName( fileName, isWindows: true )
				&& !IsSafeInstallerFileName( fileName, isWindows: false ) ) {
				return $"the download URL points to an unsupported or unsafe installer filename '{fileName}'";
			}
			return null;
		}

		if( trimmed.StartsWith( @"\\", StringComparison.Ordinal ) ) {
			if( !allowUnc ) {
				return $"refusing UNC share update path (HTTPS is required unless local opt-in {AllowUncUpdatesEnvVar}=1 is enabled)";
			}
			return IsAllowedUncPath( trimmed )
				? null
				: "the UNC update path is invalid or unsafe";
		}

		if( Uri.TryCreate( trimmed, UriKind.Absolute, out Uri? otherUri ) ) {
			if( otherUri.Scheme == Uri.UriSchemeHttp ) {
				return "refusing insecure http:// download URL (HTTPS is required)";
			}
			if( otherUri.Scheme == Uri.UriSchemeHttps ) {
				return "the HTTPS download URL is invalid or must not include credentials";
			}
			if( otherUri.IsFile ) {
				return "refusing file:// download URL (HTTPS is required)";
			}
			return $"refusing unsupported download URL scheme '{otherUri.Scheme}' (HTTPS is required)";
		}

		return "refusing local or invalid download source (HTTPS is required)";
	}

	public static Task<Result<string>> DownloadInstallerAsync(
		string? source,
		string? sha256,
		string? targetDirectory = null,
		CancellationToken token = default,
		bool allowUncUpdates = false )
	{
		bool effectiveAllowUnc = allowUncUpdates || IsUncUpdatesAllowed();
		if( ValidateDownloadSource( source, effectiveAllowUnc ) is { } sourceError ) {
			return Task.FromResult( Result<string>.Fail( sourceError ) );
		}

		string expected = ( sha256 ?? "" ).Trim().ToLowerInvariant();
		if( !Checksums.IsHexDigest( expected.AsSpan(), 64 ) ) {
			return Task.FromResult( Result<string>.Fail( "the server gives no valid SHA-256 for the installer (hp.settings client_download_sha256), so it cannot be checked" ) );
		}

		string trimmed = source!.Trim();
		if( IsSafeHttpsUrl( trimmed, out Uri? uri ) ) {
			string fileName = ResolveTargetFileName( uri!.AbsolutePath );
			if( fileName.Length == 0 ) {
				return Task.FromResult( Result<string>.Fail( "the download URL points to an unsupported or unsafe installer filename for this platform" ) );
			}
			return DownloadInstallerCoreAsync( uri, expected, s_http, fileName, targetDirectory, MaxInstallerBytes, token );
		}

		return DownloadFromUncAsync( trimmed, expected, targetDirectory, MaxInstallerBytes, token );
	}

	internal static Task<Result<string>> DownloadInstallerWithHandlerAsync(
		string? source,
		string? sha256,
		HttpMessageHandler handler,
		string? targetDirectory = null,
		long maxBytes = MaxInstallerBytes,
		CancellationToken token = default )
	{
		if( ValidateDownloadSource( source, allowUnc: false ) is { } sourceError ) {
			return Task.FromResult( Result<string>.Fail( sourceError ) );
		}

		string expected = ( sha256 ?? "" ).Trim().ToLowerInvariant();
		if( !Checksums.IsHexDigest( expected.AsSpan(), 64 ) ) {
			return Task.FromResult( Result<string>.Fail( "the server gives no valid SHA-256 for the installer (hp.settings client_download_sha256), so it cannot be checked" ) );
		}

		string trimmed = source!.Trim();
		if( !IsSafeHttpsUrl( trimmed, out Uri? uri ) ) {
			return Task.FromResult( Result<string>.Fail( "refusing non-HTTPS download URL" ) );
		}

		string fileName = ResolveTargetFileName( uri!.AbsolutePath );
		if( fileName.Length == 0 ) {
			return Task.FromResult( Result<string>.Fail( "the download URL points to an unsupported or unsafe installer filename for this platform" ) );
		}

		return DownloadInstallerWithTemporaryClientAsync( uri, expected, handler, fileName, targetDirectory, maxBytes, token );
	}

	private static async Task<Result<string>> DownloadInstallerWithTemporaryClientAsync(
		Uri uri,
		string expectedSha256,
		HttpMessageHandler handler,
		string fileName,
		string? targetDirectory,
		long maxBytes,
		CancellationToken token )
	{
		using HttpClient client = new( handler, disposeHandler: false ) { Timeout = Timeout.InfiniteTimeSpan };
		return await DownloadInstallerCoreAsync( uri, expectedSha256, client, fileName, targetDirectory, maxBytes, token ).ConfigureAwait( false );
	}

	private static async Task<Result<string>> DownloadInstallerCoreAsync(
		Uri initialUri,
		string expectedSha256,
		HttpClient client,
		string fileName,
		string? targetDirectory,
		long maxBytes,
		CancellationToken token )
	{
		string safeLogUrl = RedactUrlForLog( initialUri.AbsoluteUri );
		using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource( token );
		timeoutCts.CancelAfter( DownloadTimeout );

		try {
			using HttpResponseMessage response = await SendWithSafeRedirectsAsync(
				client,
				initialUri,
				validateUri: static u => IsSafeHttpsUrl( u.AbsoluteUri, out _ ),
				blockPrivatePivot: true,
				token: timeoutCts.Token ).ConfigureAwait( false );

			if( !response.IsSuccessStatusCode ) {
				return Result<string>.Fail( $"could not download the installer from {safeLogUrl}: HTTP {( int )response.StatusCode}" );
			}

			if( response.Content.Headers.ContentLength is { } contentLength && contentLength > maxBytes ) {
				return Result<string>.Fail( $"could not download the installer from {safeLogUrl}: installer exceeds maximum allowed size of {maxBytes} bytes" );
			}

			Stream input = await response.Content.ReadAsStreamAsync( timeoutCts.Token ).ConfigureAwait( false );
			await using( input.ConfigureAwait( false ) ) {
				return await CopyVerifyAndCommitAsync( input, fileName, expectedSha256, targetDirectory, maxBytes, safeLogUrl, timeoutCts.Token ).ConfigureAwait( false );
			}
		} catch( Exception e ) when( e is IOException or InvalidDataException or UnauthorizedAccessException or HttpRequestException or OperationCanceledException && !token.IsCancellationRequested ) {
			HackLogger.Error( "Updater", $"Installer download from '{safeLogUrl}' failed: {e.Message}", e );
			return Result<string>.Fail( $"could not download the installer from {safeLogUrl}: {e.Message}" );
		}
	}

	private static async Task<Result<string>> DownloadFromUncAsync(
		string uncPath,
		string expectedSha256,
		string? targetDirectory,
		long maxBytes,
		CancellationToken token )
	{
		string safeLogSource = RedactUrlForLog( uncPath );
		string fileName = uncPath[ ( uncPath.LastIndexOf( '\\' ) + 1 ).. ];
		if( !IsSafeInstallerFileName( fileName, OperatingSystem.IsWindows() ) ) {
			return Result<string>.Fail( $"the UNC update path points to an unsupported or unsafe installer filename '{fileName}' for this platform" );
		}

		try {
			FileStream input = new( uncPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true );
			await using( input.ConfigureAwait( false ) ) {
				if( input.Length > maxBytes ) {
					return Result<string>.Fail( $"could not download the installer from {safeLogSource}: installer exceeds maximum allowed size of {maxBytes} bytes" );
				}

				return await CopyVerifyAndCommitAsync( input, fileName, expectedSha256, targetDirectory, maxBytes, safeLogSource, token ).ConfigureAwait( false );
			}
		} catch( Exception e ) when( e is IOException or InvalidDataException or UnauthorizedAccessException or OperationCanceledException && !token.IsCancellationRequested ) {
			HackLogger.Error( "Updater", $"Installer download from '{safeLogSource}' failed: {e.Message}", e );
			return Result<string>.Fail( $"could not download the installer from {safeLogSource}: {e.Message}" );
		}
	}

	internal static async Task<Result<string>> CopyVerifyAndCommitAsync(
		Stream input,
		string fileName,
		string expectedSha256,
		string? targetDirectory,
		long maxBytes,
		string sourceLabel,
		CancellationToken token )
	{
		string expected = ( expectedSha256 ?? "" ).Trim().ToLowerInvariant();
		if( !Checksums.IsHexDigest( expected.AsSpan(), 64 ) ) {
			return Result<string>.Fail( "the server gives no valid SHA-256 for the installer (hp.settings client_download_sha256), so it cannot be checked" );
		}
		if( !IsSafeInstallerFileName( fileName, isWindows: true ) && !IsSafeInstallerFileName( fileName, isWindows: false ) ) {
			return Result<string>.Fail( $"unsupported or unsafe installer filename '{fileName}'" );
		}

		string safeLogSource = RedactUrlForLog( sourceLabel );
		bool createdTempDir = targetDirectory is null;
		bool tempDirCreatedOnDisk = false;
		bool partialCreated = false;
		if( targetDirectory is null ) {
			_ = CleanupStaleUpdateDirectories();
			targetDirectory = Path.Combine( Path.GetTempPath(), $"{UpdateTempDirectoryPrefix}{Guid.NewGuid():N}" );
		}
		string target = Path.Combine( targetDirectory, fileName );
		string partial = target + ".download";

		try {
			if( createdTempDir ) {
				if( !OperatingSystem.IsWindows() ) {
					Directory.CreateDirectory( targetDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute );
				} else {
					Directory.CreateDirectory( targetDirectory );
				}
				tempDirCreatedOnDisk = true;
			} else {
				Directory.CreateDirectory( targetDirectory );
			}

			byte[] expectedBytes = Convert.FromHexString( expected );
			byte[] actualDigest = new byte[ SHA256.HashSizeInBytes ];
			using( IncrementalHash hasher = IncrementalHash.CreateHash( HashAlgorithmName.SHA256 ) ) {
				FileStream output = new( partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true );
				partialCreated = true;
				await using( output.ConfigureAwait( false ) ) {
					await CopyAndHashAsync( input, output, hasher, maxBytes, token ).ConfigureAwait( false );
					hasher.GetHashAndReset( actualDigest );
				}
			}

			string actual = Convert.ToHexStringLower( actualDigest );
			if( !CryptographicOperations.FixedTimeEquals( actualDigest, expectedBytes ) ) {
				CleanupFailedDownload( partialCreated ? partial : null, tempDirCreatedOnDisk ? targetDirectory : null );
				HackLogger.Error( "Updater", $"SHA-256 mismatch for installer from '{safeLogSource}': expected={expected}, actual={actual}; file deleted." );
				return Result<string>.Fail( $"the downloaded installer does not match the server's SHA-256 (got {actual}); it was deleted" );
			}

			if( PwaPaths.IsReparsePointOrSymlink( target ) ) {
				throw new IOException( "Refusing to overwrite symlink or reparse point target." );
			}

			File.Move( partial, target, overwrite: true );
			HackLogger.Info( "Updater", $"Downloaded and verified installer '{fileName}' (sha256={actual})." );
			return Result<string>.Success( target );
		} catch( Exception e ) when( e is IOException or InvalidDataException or UnauthorizedAccessException or HttpRequestException or OperationCanceledException && !token.IsCancellationRequested ) {
			CleanupFailedDownload( partialCreated ? partial : null, tempDirCreatedOnDisk ? targetDirectory : null );
			HackLogger.Error( "Updater", $"Installer download from '{safeLogSource}' failed: {e.Message}", e );
			return Result<string>.Fail( $"could not download the installer from {safeLogSource}: {e.Message}" );
		} catch {
			CleanupFailedDownload( partialCreated ? partial : null, tempDirCreatedOnDisk ? targetDirectory : null );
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

	public static Task<Result<UpdateInfo?>> CheckGitHubLatestReleaseAsync(
		string ownerRepo = "moonxbears/wyrmpdm", CancellationToken token = default )
		=> CheckGitHubLatestReleaseCoreAsync( ownerRepo, s_http, MaxMetadataBytes, MaxChecksumBytes, token );

	internal static async Task<Result<UpdateInfo?>> CheckGitHubLatestReleaseWithHandlerAsync(
		string ownerRepo,
		HttpMessageHandler handler,
		int maxMetadataBytes = MaxMetadataBytes,
		int maxChecksumBytes = MaxChecksumBytes,
		CancellationToken token = default )
	{
		using HttpClient client = new( handler, disposeHandler: false ) { Timeout = Timeout.InfiniteTimeSpan };
		return await CheckGitHubLatestReleaseCoreAsync( ownerRepo, client, maxMetadataBytes, maxChecksumBytes, token ).ConfigureAwait( false );
	}

	private static async Task<Result<UpdateInfo?>> CheckGitHubLatestReleaseCoreAsync(
		string ownerRepo,
		HttpClient client,
		int maxMetadataBytes,
		int maxChecksumBytes,
		CancellationToken token )
	{
		if( !IsValidOwnerRepo( ownerRepo ) ) {
			return Result<UpdateInfo?>.Fail( $"Invalid GitHub repository identifier '{ownerRepo}'." );
		}

		using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource( token );
		timeoutCts.CancelAfter( MetadataTimeout );

		try {
			Uri releaseUri = new( $"https://api.github.com/repos/{ownerRepo}/releases/latest" );
			using HttpResponseMessage resp = await SendWithSafeRedirectsAsync(
				client,
				releaseUri,
				validateUri: static u => IsSafeHttpsUrl( u.AbsoluteUri, out _, AllowedGitHubApiHosts ),
				blockPrivatePivot: true,
				token: timeoutCts.Token,
				configureRequest: static req =>
				{
					req.Headers.UserAgent.Add( new ProductInfoHeaderValue( "HackPDM", CurrentText ) );
					req.Headers.Accept.Add( new MediaTypeWithQualityHeaderValue( "application/vnd.github+json" ) );
				} ).ConfigureAwait( false );

			if( !resp.IsSuccessStatusCode ) {
				return Result<UpdateInfo?>.Fail( $"GitHub release check returned HTTP {( int )resp.StatusCode}." );
			}

			byte[] jsonBytes = await ReadBoundedBytesAsync( resp, maxMetadataBytes, timeoutCts.Token ).ConfigureAwait( false );
			using JsonDocument doc = JsonDocument.Parse( jsonBytes );
			JsonElement root = doc.RootElement;

			if( root.TryGetProperty( "draft", out JsonElement draftEl ) && draftEl.ValueKind == JsonValueKind.True ) {
				return Result<UpdateInfo?>.Success( null );
			}
			if( root.TryGetProperty( "prerelease", out JsonElement preEl ) && preEl.ValueKind == JsonValueKind.True ) {
				return Result<UpdateInfo?>.Success( null );
			}

			string tag = OdooTransport.OptionalString( root, "tag_name" ) ?? "";
			string versionText = tag.Trim().TrimStart( 'v', 'V' );
			if( ContainsWhitespace( versionText ) ) {
				return Result<UpdateInfo?>.Fail( $"Release tag '{tag}' is not a valid version." );
			}
			bool isOutdated = TryParseVersion( CurrentText, out _ )
				? IsOutdated( CurrentText, versionText )
				: IsOutdated( Current, versionText );
			if( !isOutdated ) {
				return Result<UpdateInfo?>.Success( null );
			}

			string? rawHtmlUrl = OdooTransport.OptionalString( root, "html_url" );
			string? htmlUrl = IsSafeHttpsUrl( rawHtmlUrl, out Uri? safeHtmlUri, AllowedGitHubWebHosts )
				? safeHtmlUri!.AbsoluteUri
				: null;

			string suffix = GetPlatformAssetSuffix();
			(string? downloadUrl, Uri? safeShaUri, string? assetError) = FindReleaseAssets( root, suffix, tag );
			if( assetError is not null ) {
				return Result<UpdateInfo?>.Fail( assetError );
			}
			if( string.IsNullOrWhiteSpace( downloadUrl ) || safeShaUri is null ) {
				return Result<UpdateInfo?>.Fail( $"Release {tag} does not include a verified package for this platform ({suffix})." );
			}

			using HttpResponseMessage shaResp = await SendWithSafeRedirectsAsync(
				client,
				safeShaUri,
				validateUri: static u => IsSafeHttpsUrl( u.AbsoluteUri, out _, AllowedGitHubAssetHosts ),
				blockPrivatePivot: true,
				token: timeoutCts.Token,
				configureRequest: static req => req.Headers.UserAgent.Add( new ProductInfoHeaderValue( "HackPDM", CurrentText ) ) ).ConfigureAwait( false );

			if( !shaResp.IsSuccessStatusCode ) {
				return Result<UpdateInfo?>.Fail( $"Release {tag} checksum download returned HTTP {( int )shaResp.StatusCode}." );
			}

			byte[] shaBytes = await ReadBoundedBytesAsync( shaResp, maxChecksumBytes, timeoutCts.Token ).ConfigureAwait( false );
			string? sha256 = ParseSha256File( Encoding.UTF8.GetString( shaBytes ) );
			if( sha256 is null ) {
				return Result<UpdateInfo?>.Fail( $"Release {tag} checksum file could not be parsed." );
			}

			return Result<UpdateInfo?>.Success(
				new UpdateInfo( versionText, downloadUrl, sha256, htmlUrl, "GitHub Releases", IsMandatory: false ) );
		} catch( Exception e ) when(
			e is HttpRequestException or IOException or InvalidDataException or OperationCanceledException or JsonException && !token.IsCancellationRequested ) {
			return Result<UpdateInfo?>.Fail( $"Could not check GitHub Releases: {e.Message}" );
		}
	}

	private static bool TryResolveFromManifest(
		ParsedVersion current,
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

			info = ResolveServerUpdateInfoCore(
				current,
				effectiveRequired,
				matched.LatestVersion,
				matched.DownloadUrl,
				matched.Sha256,
				isMandatory,
				out rejectionReason );
			if( info is not null && IsSafeHttpsUrl( matched.ReleaseNotesUrl, out Uri? safeNotesUri ) ) {
				info = info with { ReleaseNotesUrl = safeNotesUri!.AbsoluteUri };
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
		if( string.IsNullOrWhiteSpace( url )
			|| ParseSha256File( rawSha ) is not { } sha
			|| ValidateDownloadSource( url, allowUnc: IsUncUpdatesAllowed() ) is not null ) {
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

		List<string> clauses = TokenizeClauses( spec );
		if( clauses.Count == 0 ) {
			return new( false, $"Invalid server client_version requirement '{spec}'." );
		}

		foreach( string clause in clauses ) {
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
				return (match, clause[ op.Length.. ].Trim());
			}
		}
		return (s_versionOperators[ 2 ].Match, clause);
	}

	private static Version Normalize( Version v )
		=> new( v.Major, Math.Max( 0, v.Minor ), Math.Max( 0, v.Build ), Math.Max( 0, v.Revision ) );

	private static string FormatVersion( Version v )
		=> v.Revision > 0
			? $"{v.Major}.{v.Minor}.{Math.Max( 0, v.Build )}.{v.Revision}"
			: $"{v.Major}.{v.Minor}.{Math.Max( 0, v.Build )}";

	private static async Task CopyAndHashAsync( Stream input, Stream output, IncrementalHash hasher, long maxBytes, CancellationToken token )
	{
		byte[] buffer = ArrayPool<byte>.Shared.Rent( 64 * 1024 );
		long total = 0;
		try {
			int read;
			while( ( read = await input.ReadAsync( buffer.AsMemory( 0, buffer.Length ), token ).ConfigureAwait( false ) ) > 0 ) {
				if( read > maxBytes - total ) {
					throw new InvalidDataException( $"Installer exceeds maximum allowed size of {maxBytes} bytes." );
				}
				total += read;
				hasher.AppendData( buffer.AsSpan( 0, read ) );
				await output.WriteAsync( buffer.AsMemory( 0, read ), token ).ConfigureAwait( false );
			}
		} finally {
			ArrayPool<byte>.Shared.Return( buffer );
		}
	}

	private static async Task<byte[]> ReadBoundedBytesAsync( HttpResponseMessage response, int maxBytes, CancellationToken token )
	{
		if( response.Content.Headers.ContentLength is { } contentLength && contentLength > maxBytes ) {
			throw new InvalidDataException( $"Response exceeds maximum allowed size of {maxBytes} bytes." );
		}

		Stream stream = await response.Content.ReadAsStreamAsync( token ).ConfigureAwait( false );
		await using( stream.ConfigureAwait( false ) ) {
			byte[] buffer = ArrayPool<byte>.Shared.Rent( Math.Min( 16 * 1024, Math.Max( 1, maxBytes ) ) );
			using MemoryStream ms = new();
			long total = 0;
			try {
				int read;
				while( ( read = await stream.ReadAsync( buffer.AsMemory( 0, buffer.Length ), token ).ConfigureAwait( false ) ) > 0 ) {
					if( read > maxBytes - total ) {
						throw new InvalidDataException( $"Response exceeds maximum allowed size of {maxBytes} bytes." );
					}
					total += read;
					ms.Write( buffer, 0, read );
				}
				return ms.ToArray();
			} finally {
				ArrayPool<byte>.Shared.Return( buffer );
			}
		}
	}

	private static async Task<HttpResponseMessage> SendWithSafeRedirectsAsync(
		HttpClient client,
		Uri initialUri,
		Func<Uri, bool> validateUri,
		bool blockPrivatePivot,
		CancellationToken token,
		Action<HttpRequestMessage>? configureRequest = null,
		int maxRedirects = MaxRedirects )
	{
		if( !validateUri( initialUri ) ) {
			throw new HttpRequestException( $"Refused request to disallowed URL '{RedactUrlForLog( initialUri.AbsoluteUri )}'." );
		}

		bool initialIsLoopback = IsLoopbackHost( initialUri );
		bool initialIsPrivateOrLoopback = IsLoopbackOrPrivateHost( initialUri );
		Uri current = initialUri;

		for( int hop = 0; ; hop++ ) {
			using HttpRequestMessage req = new( HttpMethod.Get, current );
			configureRequest?.Invoke( req );

			HttpResponseMessage resp = await client.SendAsync( req, HttpCompletionOption.ResponseHeadersRead, token ).ConfigureAwait( false );
			if( !IsRedirectStatus( resp.StatusCode ) ) {
				return resp;
			}

			using( resp ) {
				if( hop >= maxRedirects ) {
					throw new HttpRequestException( $"Too many redirects (exceeded {maxRedirects}) for '{RedactUrlForLog( initialUri.AbsoluteUri )}'." );
				}

				string? location = resp.Headers.Location?.OriginalString;
				if( string.IsNullOrWhiteSpace( location ) || ContainsControlChars( location ) ) {
					throw new HttpRequestException( "Redirect response is missing a valid Location header." );
				}
				if( OdooEndpoint.HasAtInAuthority( location ) || HasBackslashInAuthority( location ) ) {
					throw new HttpRequestException( "Refused redirect with invalid authority or credentials." );
				}
				if( !Uri.TryCreate( current, location, out Uri? next ) ) {
					throw new HttpRequestException( "Redirect response contains an invalid Location URI." );
				}
				if( !IsSafeHttpsUrl( next.AbsoluteUri, out Uri? validatedNext ) || !validateUri( validatedNext! ) ) {
					throw new HttpRequestException( $"Refused redirect to disallowed URL '{RedactUrlForLog( next.AbsoluteUri )}'." );
				}

				if( blockPrivatePivot ) {
					if( !initialIsLoopback && IsLoopbackHost( validatedNext! ) ) {
						throw new HttpRequestException( $"Refused redirect to loopback host '{validatedNext!.Host}'." );
					}
					if( !initialIsPrivateOrLoopback && IsLoopbackOrPrivateHost( validatedNext! ) ) {
						throw new HttpRequestException( $"Refused redirect to private or link-local address '{validatedNext!.Host}'." );
					}
				}

				current = validatedNext!;
			}
		}
	}

	private static bool IsRedirectStatus( HttpStatusCode status )
		=> status is HttpStatusCode.MovedPermanently
			or HttpStatusCode.Found
			or HttpStatusCode.SeeOther
			or HttpStatusCode.TemporaryRedirect
			or HttpStatusCode.PermanentRedirect;

	private static bool IsLoopbackHost( Uri uri )
		=> uri.IsLoopback
			|| uri.DnsSafeHost.EndsWith( ".localhost", StringComparison.OrdinalIgnoreCase )
			|| ( IPAddress.TryParse( uri.DnsSafeHost, out IPAddress? ip )
				&& IPAddress.IsLoopback( ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip ) );

	private static bool IsLoopbackOrPrivateHost( Uri uri )
	{
		if( IsLoopbackHost( uri ) ) {
			return true;
		}
		if( !IPAddress.TryParse( uri.DnsSafeHost, out IPAddress? ip ) ) {
			return false;
		}
		if( ip.IsIPv4MappedToIPv6 ) {
			ip = ip.MapToIPv4();
		}

		byte[] bytes = ip.GetAddressBytes();
		if( ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ) {
			return bytes[ 0 ] switch {
				0 => true,
				10 => true,
				127 => true,
				169 when bytes[ 1 ] == 254 => true,
				172 when bytes[ 1 ] is >= 16 and <= 31 => true,
				192 when bytes[ 1 ] == 168 => true,
				100 when bytes[ 1 ] is >= 64 and <= 127 => true,
				_ => false,
			};
		}

		if( ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ) {
			return IPAddress.IsLoopback( ip )
				|| ip.Equals( IPAddress.IPv6Any )
				|| ip.IsIPv6LinkLocal
				|| ip.IsIPv6SiteLocal
				|| ( bytes[ 0 ] & 0xFE ) == 0xFC;
		}

		return false;
	}

	private static bool HostMatchesAllowlist( string host, IReadOnlySet<string> allowedHosts )
	{
		if( allowedHosts.Contains( host ) ) {
			return true;
		}
		foreach( string entry in allowedHosts ) {
			if( entry.Length > 1
				&& entry[ 0 ] == '.'
				&& host.Length > entry.Length
				&& host.EndsWith( entry, StringComparison.OrdinalIgnoreCase ) ) {
				return true;
			}
		}
		return false;
	}

	private static bool HasBackslashInAuthority( string url )
	{
		int schemeSep = url.IndexOf( "://", StringComparison.Ordinal );
		if( schemeSep < 0 ) {
			return false;
		}
		string afterScheme = url[ ( schemeSep + 3 ).. ];
		int authorityEnd = afterScheme.IndexOfAny( [ '/', '?', '#' ] );
		ReadOnlySpan<char> authority = authorityEnd >= 0 ? afterScheme.AsSpan( 0, authorityEnd ) : afterScheme.AsSpan();
		return authority.Contains( '\\' );
	}

	private static bool ContainsControlChars( string value )
	{
		for( int i = 0; i < value.Length; i++ ) {
			if( char.IsControl( value[ i ] ) ) {
				return true;
			}
		}
		return false;
	}

	private static bool ContainsWhitespace( string value )
	{
		for( int i = 0; i < value.Length; i++ ) {
			if( char.IsWhiteSpace( value[ i ] ) ) {
				return true;
			}
		}
		return false;
	}

	private static bool IsSafePathSegment( string segment )
	{
		if( string.IsNullOrEmpty( segment )
			|| segment is "." or ".."
			|| segment.EndsWith( '.' )
			|| segment.EndsWith( ' ' )
			|| ContainsControlChars( segment )
			|| segment.AsSpan().IndexOfAny( ForbiddenFileNameChars ) >= 0 ) {
			return false;
		}

		int firstDot = segment.IndexOf( '.' );
		ReadOnlySpan<char> baseName = ( firstDot >= 0 ? segment.AsSpan( 0, firstDot ) : segment.AsSpan() ).TrimEnd( ' ' );
		return baseName.Length > 0 && !ReservedWindowsNames.Contains( baseName.ToString() );
	}

	private static string ExtractRawWebSegment( string rawUrl )
	{
		int cut = rawUrl.IndexOfAny( [ '?', '#' ] );
		string withoutQuery = cut >= 0 ? rawUrl[ ..cut ] : rawUrl;
		int schemeEnd = withoutQuery.IndexOf( "://", StringComparison.Ordinal );
		int pathStart = schemeEnd >= 0 ? withoutQuery.IndexOf( '/', schemeEnd + 3 ) : -1;
		if( pathStart < 0 ) {
			return string.Empty;
		}
		string rawPath = withoutQuery[ pathStart.. ];
		int lastSlash = rawPath.LastIndexOf( '/' );
		return lastSlash >= 0 ? rawPath[ ( lastSlash + 1 ).. ] : rawPath;
	}

	private static string ExtractFileNameFromUrlPath( string absolutePath )
	{
		int slash = absolutePath.LastIndexOf( '/' );
		return slash >= 0 ? absolutePath[ ( slash + 1 ).. ] : absolutePath;
	}

	private static string ResolveTargetFileName( string absolutePath )
	{
		string fileName = ExtractFileNameFromUrlPath( absolutePath );
		if( string.IsNullOrEmpty( fileName ) ) {
			return OperatingSystem.IsWindows() ? "HackPDM-setup.exe" : "HackPDM-setup.tar.gz";
		}
		return IsSafeInstallerFileName( fileName, OperatingSystem.IsWindows() ) ? fileName : "";
	}

	private static bool IsValidOwnerRepo( string? ownerRepo )
	{
		if( string.IsNullOrWhiteSpace( ownerRepo ) || !OwnerRepoRegex().IsMatch( ownerRepo ) ) {
			return false;
		}
		int slash = ownerRepo.IndexOf( '/' );
		string owner = ownerRepo[ ..slash ];
		string repo = ownerRepo[ ( slash + 1 ).. ];
		return owner is not ( "." or ".." ) && repo is not ( "." or ".." );
	}

	private static void CleanupFailedDownload( string? partialPath, string? autoCreatedDirectory )
	{
		if( partialPath is not null ) {
			AtomicFileStore.TryDelete( partialPath );
		}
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

	private static (string? DownloadUrl, Uri? ShaUri, string? Error) FindReleaseAssets( JsonElement root, string suffix, string tag )
	{
		string? downloadName = null;
		string? downloadUrl = null;
		Dictionary<string, string?> shaAssets = new( StringComparer.OrdinalIgnoreCase );
		HashSet<string> duplicateShaAssets = new( StringComparer.OrdinalIgnoreCase );

		if( OdooTransport.TryKind( root, "assets", JsonValueKind.Array, out JsonElement assetsEl ) ) {
			foreach( JsonElement asset in assetsEl.EnumerateArray() ) {
				string name = OdooTransport.OptionalString( asset, "name" ) ?? "";
				string url = OdooTransport.OptionalString( asset, "browser_download_url" ) ?? "";
				if( string.IsNullOrEmpty( name ) || string.IsNullOrEmpty( url ) ) {
					continue;
				}

				if( name.EndsWith( suffix, StringComparison.OrdinalIgnoreCase ) ) {
					if( downloadName is not null ) {
						return (null, null, $"Release {tag} contains multiple ambiguous packages for this platform ({suffix}).");
					}
					if( !IsSafeInstallerFileName( name, OperatingSystem.IsWindows() ) ) {
						return (null, null, $"Release {tag} package filename '{name}' is unsafe.");
					}
					if( !IsSafeHttpsUrl( url, out Uri? safeAssetUri, AllowedGitHubAssetHosts ) ) {
						return (null, null, $"Release {tag} package URL is not an allowed GitHub HTTPS URL.");
					}
					downloadName = name;
					downloadUrl = safeAssetUri!.AbsoluteUri;
				} else if( name.EndsWith( ".sha256", StringComparison.OrdinalIgnoreCase ) ) {
					if( !shaAssets.TryAdd( name, url ) ) {
						duplicateShaAssets.Add( name );
					}
				}
			}
		}

		if( downloadName is null || downloadUrl is null ) {
			return (null, null, $"Release {tag} does not include a verified package for this platform ({suffix}).");
		}

		string expectedShaName = downloadName + ".sha256";
		if( duplicateShaAssets.Contains( expectedShaName ) ) {
			return (null, null, $"Release {tag} contains duplicate checksum files for '{downloadName}'.");
		}
		if( !shaAssets.TryGetValue( expectedShaName, out string? rawShaUrl ) || string.IsNullOrWhiteSpace( rawShaUrl ) ) {
			return (null, null, $"Release {tag} does not include a matching checksum file ({expectedShaName}).");
		}
		if( !IsSafeHttpsUrl( rawShaUrl, out Uri? safeShaUri, AllowedGitHubAssetHosts ) ) {
			return (null, null, $"Release {tag} checksum URL is not an allowed GitHub HTTPS URL.");
		}

		return (downloadUrl, safeShaUri, null);
	}
}