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
		if( address.Length == 0 || address.Any( char.IsWhiteSpace ) )
			return "";

		string? trimmedPort = string.IsNullOrWhiteSpace( port ) ? null : port.Trim();
		if( trimmedPort is not null && !IsValidPort( trimmedPort ) )
			return "";

		if( address.Contains( "://", StringComparison.Ordinal ) )
		{
			if( HasAtInAuthority( address ) || address.IndexOfAny( [ '?', '#' ] ) >= 0 )
				return "";
			string schemeAuthority = ExtractAuthorityAfterScheme( address );
			return TryParseAuthorityPort( schemeAuthority, out _ ) ? address : "";
		}

		int slash = address.IndexOf( '/' );
		string authority = slash >= 0 ? address[ ..slash ] : address;
		string path = slash >= 0 ? address[ slash.. ] : "";
		if( authority.IndexOfAny( [ '@', '?', '#' ] ) >= 0
			|| path.IndexOfAny( [ '?', '#' ] ) >= 0
			|| !TryParseAuthorityPort( authority, out bool hasPort ) )
			return "";

		string scheme = useHttps ? Uri.UriSchemeHttps : Uri.UriSchemeHttp;
		string hostAndPort = trimmedPort is not null && !hasPort ? $"{authority}:{trimmedPort}" : authority;
		return $"{scheme}://{hostAndPort}{path}";
	}

	private static bool TryParseAuthorityPort( string authority, out bool hasPort )
	{
		hasPort = false;
		if( authority.Length == 0 )
			return false;
		if( authority[ 0 ] == '[' )
		{
			int closeBracket = authority.IndexOf( ']' );
			if( closeBracket <= 1 )
				return false;
			if( closeBracket + 1 == authority.Length )
				return true;
			hasPort = authority[ closeBracket + 1 ] == ':';
			return hasPort && IsValidPort( authority[ ( closeBracket + 2 ).. ] );
		}

		int firstColon = authority.IndexOf( ':' );
		if( firstColon < 0 )
			return true;
		hasPort = true;
		return firstColon > 0 && authority.LastIndexOf( ':' ) == firstColon && IsValidPort( authority[ ( firstColon + 1 ).. ] );
	}

	internal static bool IsValidPort( string port )
		=> port.Length > 0
			&& port.All( char.IsAsciiDigit )
			&& ushort.TryParse( port, NumberStyles.None, CultureInfo.InvariantCulture, out ushort parsed )
			&& parsed > 0;

	private static string ExtractAuthorityAfterScheme( string url )
	{
		int schemeSep = url.IndexOf( "://", StringComparison.Ordinal );
		if( schemeSep < 0 )
			return "";
		string afterScheme = url[ ( schemeSep + 3 ).. ];
		int authorityEnd = afterScheme.IndexOfAny( [ '/', '?', '#' ] );
		return authorityEnd >= 0 ? afterScheme[ ..authorityEnd ] : afterScheme;
	}

	internal static bool HasAtInAuthority( string url ) => ExtractAuthorityAfterScheme( url ).Contains( '@' );

	internal static string? ValidateSafeUri( string? url, out Uri? uri )
	{
		uri = null;
		if( string.IsNullOrWhiteSpace( url ) )
			return "the Odoo server address is not set";
		if( !Uri.TryCreate( url, UriKind.Absolute, out Uri? parsed ) )
			return $"'{url}' is not a valid server address";
		if( parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps )
			return $"'{url}' must start with https://";
		if( !string.IsNullOrEmpty( parsed.UserInfo ) || HasAtInAuthority( url ) )
			return $"'{url}' must not include credentials in the server address";
		if( !string.IsNullOrEmpty( parsed.Query ) || !string.IsNullOrEmpty( parsed.Fragment ) )
			return $"'{url}' must not include query parameters or fragments";
		if( string.IsNullOrEmpty( parsed.Host ) || parsed.Port <= 0 )
			return $"'{url}' is not a valid server address";
		uri = parsed;
		return null;
	}

	public static string? InsecureReason( string? url, bool allowPlainHttp )
	{
		if( ValidateSafeUri( url, out Uri? uri ) is { } error )
			return error;
		if( uri!.Scheme == Uri.UriSchemeHttps || uri.IsLoopback || allowPlainHttp )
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
		if( OdooEndpoint.ValidateSafeUri( url, out Uri? uri ) is not null
			|| Uri.CheckHostName( uri!.Host ) == UriHostNameType.Unknown )
			return null;
		return ( uri.Host, uri.Port );
	}

	public static async Task<bool> CorrectOdooAddress()
	{
		OdooConnectionSettings conn = OdooDefaults.Instance.Connection;
		if( ResolveEndpoint( conn.OdooAddress, conn.OdooPort, conn.OdooUseHttps ) is not { Host: var host } )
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
		OdooConnectionSettings conn = OdooDefaults.Instance.Connection;
		if( ResolveEndpoint( conn.OdooAddress, conn.OdooPort, conn.OdooUseHttps ) is not var (host, port) )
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
