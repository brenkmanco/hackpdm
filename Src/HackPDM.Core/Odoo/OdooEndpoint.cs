using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace HackPDM.Core.Odoo;

/// <summary>Builds Odoo server URLs and enforces HTTPS policy for credentials.</summary>
public static class OdooEndpoint
{
	public static string BuildUrl( string? address, string? port, bool useHttps )
	{
		address = address?.Trim().TrimEnd( '/' ) ?? "";
		if( address.Length == 0 || HasWhitespace( address ) )
			return "";

		string? trimmedPort = string.IsNullOrWhiteSpace( port ) ? null : port.Trim();
		if( trimmedPort is not null && !IsValidPort( trimmedPort ) )
			return "";

		if( address.Contains( "://", StringComparison.Ordinal ) )
		{
			if( HasAtInAuthority( address ) || address.IndexOfAny( [ '?', '#' ] ) >= 0 )
				return "";
			string schemeAuthority = ExtractAuthorityAfterScheme( address );
			if( schemeAuthority.Length == 0 || !HasValidAuthorityPort( schemeAuthority ) )
				return "";
			return address;
		}

		int slash = address.IndexOf( '/' );
		string authority = slash >= 0 ? address[ ..slash ] : address;
		string path = slash >= 0 ? address[ slash.. ] : "";
		if( authority.Length == 0
			|| authority.IndexOfAny( [ '@', '?', '#' ] ) >= 0
			|| path.IndexOfAny( [ '?', '#' ] ) >= 0
			|| !HasValidAuthorityPort( authority ) )
			return "";

		string scheme = useHttps ? Uri.UriSchemeHttps : Uri.UriSchemeHttp;
		string hostAndPort = trimmedPort is not null && !HasExplicitPort( authority )
			? $"{authority}:{trimmedPort}"
			: authority;
		return $"{scheme}://{hostAndPort}{path}";
	}

	private static bool HasExplicitPort( string authority )
	{
		int closeBracket = authority.LastIndexOf( ']' );
		if( closeBracket >= 0 )
			return closeBracket + 1 < authority.Length && authority[ closeBracket + 1 ] == ':';
		return authority.IndexOf( ':' ) >= 0;
	}

	private static bool HasValidAuthorityPort( string authority )
	{
		if( authority.Length == 0 )
			return false;
		if( authority[ 0 ] == '[' )
		{
			int closeBracket = authority.IndexOf( ']' );
			if( closeBracket <= 1 )
				return false;
			if( closeBracket + 1 == authority.Length )
				return true;
			if( authority[ closeBracket + 1 ] != ':' )
				return false;
			return IsValidPort( authority[ ( closeBracket + 2 ).. ] );
		}

		int firstColon = authority.IndexOf( ':' );
		if( firstColon < 0 )
			return true;
		if( firstColon == 0 || authority.LastIndexOf( ':' ) != firstColon )
			return false;
		return IsValidPort( authority[ ( firstColon + 1 ).. ] );
	}

	internal static bool IsValidPort( string port )
	{
		if( port.Length == 0 )
			return false;
		for( int i = 0; i < port.Length; i++ )
		{
			if( !char.IsAsciiDigit( port[ i ] ) )
				return false;
		}
		return ushort.TryParse( port, NumberStyles.None, CultureInfo.InvariantCulture, out ushort parsed ) && parsed > 0;
	}

	private static bool HasWhitespace( string value )
	{
		for( int i = 0; i < value.Length; i++ )
		{
			if( char.IsWhiteSpace( value[ i ] ) )
				return true;
		}
		return false;
	}

	private static string ExtractAuthorityAfterScheme( string url )
	{
		int schemeSep = url.IndexOf( "://", StringComparison.Ordinal );
		if( schemeSep < 0 )
			return "";
		string afterScheme = url[ ( schemeSep + 3 ).. ];
		int authorityEnd = afterScheme.IndexOfAny( [ '/', '?', '#' ] );
		return authorityEnd >= 0 ? afterScheme[ ..authorityEnd ] : afterScheme;
	}

	internal static bool HasAtInAuthority( string url )
	{
		string authority = ExtractAuthorityAfterScheme( url );
		return authority.Contains( '@' );
	}

	public static string? InsecureReason( string? url, bool allowPlainHttp )
	{
		if( string.IsNullOrWhiteSpace( url ) )
			return "the Odoo server address is not set";
		if( !Uri.TryCreate( url, UriKind.Absolute, out Uri? uri ) )
			return $"'{url}' is not a valid server address";
		if( uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps )
			return $"'{url}' must start with https://";
		if( !string.IsNullOrEmpty( uri.UserInfo ) || HasAtInAuthority( url ) )
			return $"'{url}' must not include credentials in the server address";
		if( !string.IsNullOrEmpty( uri.Query ) || !string.IsNullOrEmpty( uri.Fragment ) )
			return $"'{url}' must not include query parameters or fragments";
		if( string.IsNullOrEmpty( uri.Host ) || uri.Port <= 0 )
			return $"'{url}' is not a valid server address";
		if( uri.Scheme == Uri.UriSchemeHttps )
			return null;
		if( uri.IsLoopback || allowPlainHttp )
			return null;
		return $"refusing to send the password unencrypted to {uri.Host}: connect with HTTPS, "
			+ "or turn off \"Use HTTPS\" in the Odoo settings if this network is trusted";
	}
}

/// <summary>Network reachability checks for Odoo login diagnostics.</summary>
public static class OdooConnection
{
	public static int CorrectUserId() => OdooDefaults.Instance.OdooId == 0 ? 0 : 1;

	public static (string Host, int Port)? ResolveEndpoint( string? address, string? portText, bool useHttps )
	{
		string url = OdooEndpoint.BuildUrl( address, portText, useHttps );
		if( string.IsNullOrEmpty( url )
			|| !Uri.TryCreate( url, UriKind.Absolute, out Uri? uri )
			|| ( uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps )
			|| !string.IsNullOrEmpty( uri.UserInfo )
			|| OdooEndpoint.HasAtInAuthority( url )
			|| !string.IsNullOrEmpty( uri.Query )
			|| !string.IsNullOrEmpty( uri.Fragment )
			|| string.IsNullOrEmpty( uri.Host )
			|| Uri.CheckHostName( uri.Host ) == UriHostNameType.Unknown
			|| uri.Port <= 0 )
			return null;
		return ( uri.Host, uri.Port );
	}

	public static async Task<bool> CorrectOdooAddress()
	{
		var settings = OdooDefaults.Instance;
		if( ResolveEndpoint( settings.OdooAddress, settings.OdooPort, settings.OdooUseHttps ) is not { Host: var host } )
			return false;
		try
		{
			using Ping pinger = new();
			if( await pinger.SendPingAsync( host ).ConfigureAwait( false ) is { Status: IPStatus.Success } )
				return true;
		}
		catch( Exception e ) when( e is PingException or InvalidOperationException or ArgumentException )
		{
		}
		try
		{
			return ( await Dns.GetHostAddressesAsync( host ).ConfigureAwait( false ) ).Length > 0;
		}
		catch
		{
			return false;
		}
	}

	public static async Task<bool> CorrectOdooPort()
	{
		var settings = OdooDefaults.Instance;
		if( ResolveEndpoint( settings.OdooAddress, settings.OdooPort, settings.OdooUseHttps ) is not var (host, port) )
			return false;
		try
		{
			using TcpClient client = new();
			using CancellationTokenSource timeout = new( TimeSpan.FromSeconds( 5 ) );
			await client.ConnectAsync( host, port, timeout.Token ).ConfigureAwait( false );
			return true;
		}
		catch( Exception e ) when( e is SocketException or OperationCanceledException )
		{
			return false;
		}
	}
}
