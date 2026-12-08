using System.Buffers;
using System.ComponentModel;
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

/// <summary>Checks client version against Odoo's client_version rule and downloads SHA-256 verified installers.</summary>
public static class ClientUpdate
{
	private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes( 30 ) };
	private static readonly char[] ClauseSeparators = [ ',', ';' ];
	private static readonly SearchValues<char> WhitespaceChars = SearchValues.Create( " \t\r\n" );
	private static readonly (string Op, Func<Version, Version, bool> Match)[] VersionOperators =
	[
		( ">=", static ( c, b ) => c >= b ),
		( "<=", static ( c, b ) => c <= b ),
		( "==", static ( c, b ) => c == b ),
		( ">", static ( c, b ) => c > b ),
		( "<", static ( c, b ) => c < b ),
		( "=", static ( c, b ) => c == b ),
	];

	public static Version Current { get; } = typeof( ClientUpdate ).Assembly.GetName().Version ?? new Version( 0, 0 );

	public static string CurrentText { get; } =
		typeof( ClientUpdate ).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
		?? Current.ToString();

	public static bool IsOutdated( Version current, string? required )
		=> Version.TryParse( required?.Trim(), out Version? minimum ) && Normalize( current ) < Normalize( minimum );

	public static bool IsVersionMismatch( Version current, string? requirement )
		=> !CheckVersion( current, requirement ).IsAllowed;

	public static VersionCheckResult CheckVersion( Version current, string? requirement )
	{
		if( string.IsNullOrWhiteSpace( requirement ) )
			return new( true, null );

		string spec = requirement.Trim();
		Version normalizedCurrent = Normalize( current );
		int dashIdx = spec.IndexOf( " - ", StringComparison.Ordinal );
		if( dashIdx >= 0 )
		{
			if( !Version.TryParse( spec[ ..dashIdx ].Trim(), out Version? minVer )
				|| !Version.TryParse( spec[ ( dashIdx + 3 ).. ].Trim(), out Version? maxVer ) )
				return new( false, $"Invalid server client_version range '{spec}'." );
			if( Normalize( minVer ) > Normalize( maxVer ) )
				return new( false, $"Invalid server client_version range '{spec}' (minimum exceeds maximum)." );
			return normalizedCurrent >= Normalize( minVer ) && normalizedCurrent <= Normalize( maxVer )
				? new( true, null )
				: new( false, $"Client version {FormatVersion( current )} is outside the allowed server version range '{spec}'." );
		}

		foreach( string clause in TokenizeClauses( spec ) )
		{
			var (match, verText) = ParseClauseOperator( clause );
			if( !Version.TryParse( verText, out Version? bound ) )
				return new( false, $"Invalid server client_version requirement '{spec}'." );
			if( !match( normalizedCurrent, Normalize( bound ) ) )
				return new( false, $"Client version {FormatVersion( current )} does not match the server's required version '{spec}'." );
		}
		return new( true, null );
	}

	public static async Task<Result<string>> DownloadInstallerAsync(
		string? source, string? sha256, string? targetDirectory = null, CancellationToken token = default )
	{
		if( string.IsNullOrWhiteSpace( source ) )
			return Result<string>.Fail( "the server does not say where to download the client (hp.settings client_download_url)" );
		string expected = ( sha256 ?? "" ).Trim().ToLowerInvariant();
		if( !Checksums.IsHexDigest( expected.AsSpan(), 64 ) )
			return Result<string>.Fail( "the server gives no valid SHA-256 for the installer (hp.settings client_download_sha256), so it cannot be checked" );

		source = source.Trim();
		bool web = Uri.TryCreate( source, UriKind.Absolute, out Uri? uri ) && uri.Scheme is "http" or "https";
		string localSource = uri is { IsFile: true } ? uri.LocalPath : source;
		string fileName = Path.GetFileName( web ? uri!.AbsolutePath : localSource );
		if( string.IsNullOrEmpty( fileName ) )
			fileName = OperatingSystem.IsWindows() ? "HackPDM-setup.exe" : "HackPDM-setup";

		bool createdTempDir = targetDirectory is null;
		targetDirectory ??= Path.Combine( Path.GetTempPath(), $"hackpdm-update-{Guid.NewGuid():N}" );
		string target = Path.Combine( targetDirectory, fileName );
		string partial = target + ".download";

		try
		{
			Directory.CreateDirectory( targetDirectory );
			string actual = await DownloadAndHashAsync( web ? uri : null, localSource, partial, token ).ConfigureAwait( false );
			if( actual != expected )
			{
				CleanupFailedDownload( partial, createdTempDir ? targetDirectory : null );
				HackLogger.Error( "Updater",
					$"SHA-256 mismatch for installer from '{source}': expected={expected}, actual={actual}; file deleted." );
				return Result<string>.Fail( $"the downloaded installer does not match the server's SHA-256 (got {actual}); it was deleted" );
			}

			File.Move( partial, target, overwrite: true );
			HackLogger.Info( "Updater", $"Downloaded and verified installer '{fileName}' (sha256={actual})." );
			return Result<string>.Success( target );
		}
		catch( Exception e ) when(
			e is IOException or UnauthorizedAccessException or HttpRequestException or TaskCanceledException
			&& !token.IsCancellationRequested )
		{
			CleanupFailedDownload( partial, createdTempDir ? targetDirectory : null );
			HackLogger.Error( "Updater", $"Installer download from '{source}' failed: {e.Message}", e );
			return Result<string>.Fail( $"could not download the installer from {source}: {e.Message}" );
		}
		catch
		{
			CleanupFailedDownload( partial, createdTempDir ? targetDirectory : null );
			throw;
		}
	}

	public static string? ParseSha256File( string? content )
	{
		if( string.IsNullOrWhiteSpace( content ) )
			return null;
		ReadOnlySpan<char> span = content.AsSpan().TrimStart();
		int end = span.IndexOfAny( WhitespaceChars );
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
		try
		{
			string apiUrl = $"https://api.github.com/repos/{ownerRepo}/releases/latest";
			using HttpResponseMessage resp = await SendGitHubGetAsync( apiUrl, acceptJson: true, token ).ConfigureAwait( false );
			if( !resp.IsSuccessStatusCode )
				return Result<UpdateInfo?>.Fail( $"GitHub release check returned HTTP {(int)resp.StatusCode}." );

			await using Stream stream = await resp.Content.ReadAsStreamAsync( token ).ConfigureAwait( false );
			using JsonDocument doc = await JsonDocument.ParseAsync( stream, cancellationToken: token ).ConfigureAwait( false );
			JsonElement root = doc.RootElement;

			string tag = root.TryGetProperty( "tag_name", out JsonElement tagEl ) ? tagEl.GetString() ?? "" : "";
			string versionText = tag.TrimStart( 'v', 'V' ).Split( '-', 2 )[ 0 ];
			if( !IsOutdated( Current, versionText ) )
				return Result<UpdateInfo?>.Success( null );

			string suffix = GetPlatformAssetSuffix();
			var (downloadUrl, shaUrl) = FindReleaseAssets( root, suffix );
			if( string.IsNullOrWhiteSpace( downloadUrl ) || string.IsNullOrWhiteSpace( shaUrl ) )
				return Result<UpdateInfo?>.Fail( $"Release {tag} does not include a verified package for this platform ({suffix})." );

			using HttpResponseMessage shaResp = await SendGitHubGetAsync( shaUrl, acceptJson: false, token )
				.ConfigureAwait( false );
			shaResp.EnsureSuccessStatusCode();
			string? sha256 = ParseSha256File( await shaResp.Content.ReadAsStringAsync( token ).ConfigureAwait( false ) );
			if( sha256 is null )
				return Result<UpdateInfo?>.Fail( $"Release {tag} checksum file could not be parsed." );

			string? htmlUrl = root.TryGetProperty( "html_url", out JsonElement urlEl ) ? urlEl.GetString() : null;
			return Result<UpdateInfo?>.Success(
				new UpdateInfo( versionText, downloadUrl, sha256, htmlUrl, "GitHub Releases", IsMandatory: false ) );
		}
		catch( Exception e ) when(
			e is HttpRequestException or IOException or TaskCanceledException or JsonException && !token.IsCancellationRequested )
		{
			return Result<UpdateInfo?>.Fail( $"Could not check GitHub Releases: {e.Message}" );
		}
	}

	private static List<string> TokenizeClauses( string spec )
	{
		const StringSplitOptions SplitOpts = StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries;
		List<string> clauses = [];
		foreach( string token in spec.Split( ClauseSeparators, SplitOpts ) )
		{
			string[] parts = token.Split( ' ', SplitOpts );
			for( int i = 0; i < parts.Length; i++ )
			{
				bool isBareOp = i + 1 < parts.Length && Array.Exists( VersionOperators, o => o.Op == parts[ i ] );
				clauses.Add( isBareOp ? parts[ i ] + parts[ ++i ] : parts[ i ] );
			}
		}
		return clauses;
	}

	private static (Func<Version, Version, bool> Match, string VersionText) ParseClauseOperator( string clause )
	{
		foreach( var (op, match) in VersionOperators )
		{
			if( clause.StartsWith( op, StringComparison.Ordinal ) )
				return ( match, clause[ op.Length.. ].Trim() );
		}
		return ( VersionOperators[ 2 ].Match, clause );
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
			? await Http.GetAsync( webUri, HttpCompletionOption.ResponseHeadersRead, token ).ConfigureAwait( false )
			: null;
		response?.EnsureSuccessStatusCode();
		await using Stream input = response is not null
			? await response.Content.ReadAsStreamAsync( token ).ConfigureAwait( false )
			: new FileStream( localSource, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true );

		byte[] buffer = ArrayPool<byte>.Shared.Rent( 64 * 1024 );
		try
		{
			int read;
			while( ( read = await input.ReadAsync( buffer.AsMemory( 0, buffer.Length ), token ).ConfigureAwait( false ) ) > 0 )
			{
				hasher.AppendData( buffer.AsSpan( 0, read ) );
				await output.WriteAsync( buffer.AsMemory( 0, read ), token ).ConfigureAwait( false );
			}
		}
		finally
		{
			ArrayPool<byte>.Shared.Return( buffer );
		}
		Span<byte> digest = stackalloc byte[ SHA256.HashSizeInBytes ];
		hasher.GetHashAndReset( digest );
		return Convert.ToHexStringLower( digest );
	}

	private static void CleanupFailedDownload( string partialPath, string? autoCreatedDirectory )
	{
		AtomicFileStore.TryDelete( partialPath );
		if( autoCreatedDirectory is null )
			return;
		try
		{
			if( Directory.Exists( autoCreatedDirectory ) && !Directory.EnumerateFileSystemEntries( autoCreatedDirectory ).Any() )
				Directory.Delete( autoCreatedDirectory, recursive: false );
		}
		catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException )
		{
		}
	}

	private static async Task<HttpResponseMessage> SendGitHubGetAsync( string url, bool acceptJson, CancellationToken token )
	{
		using HttpRequestMessage req = new( HttpMethod.Get, url );
		req.Headers.UserAgent.Add( new ProductInfoHeaderValue( "HackPDM", CurrentText ) );
		if( acceptJson )
			req.Headers.Accept.Add( new MediaTypeWithQualityHeaderValue( "application/vnd.github+json" ) );
		return await Http.SendAsync( req, HttpCompletionOption.ResponseHeadersRead, token ).ConfigureAwait( false );
	}

	private static (string? DownloadUrl, string? ShaUrl) FindReleaseAssets( JsonElement root, string suffix )
	{
		string shaSuffix = suffix + ".sha256";
		string? downloadUrl = null;
		string? shaUrl = null;
		if( !root.TryGetProperty( "assets", out JsonElement assetsEl ) || assetsEl.ValueKind != JsonValueKind.Array )
			return ( null, null );
		foreach( JsonElement asset in assetsEl.EnumerateArray() )
		{
			string name = asset.TryGetProperty( "name", out JsonElement nameEl ) ? nameEl.GetString() ?? "" : "";
			string url = asset.TryGetProperty( "browser_download_url", out JsonElement dlEl ) ? dlEl.GetString() ?? "" : "";
			if( string.IsNullOrEmpty( url ) )
				continue;
			if( name.EndsWith( suffix, StringComparison.OrdinalIgnoreCase ) )
				downloadUrl = url;
			else if( name.EndsWith( shaSuffix, StringComparison.OrdinalIgnoreCase ) )
				shaUrl = url;
		}
		return ( downloadUrl, shaUrl );
	}
}
