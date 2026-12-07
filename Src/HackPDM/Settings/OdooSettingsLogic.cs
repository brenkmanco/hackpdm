using System;
using System.Globalization;

using HackPDM.Core.Odoo;

namespace HackPDM.Settings;

internal enum CredentialPersistenceAction
{
	None,
	Save,
	Delete,
}

internal sealed record EndpointValidationResult(
	bool IsValid,
	string? ErrorTitle,
	string? ErrorMessage,
	string NormalizedAddress,
	string EffectivePort,
	bool EffectiveUseHttps,
	string BuiltUrl );

internal sealed record CredentialSavePlan(
	string EffectiveUser,
	string EffectivePass,
	CredentialPersistenceAction Action,
	string? ErrorMessage = null );

/// <summary>Pure WinUI-free Odoo endpoint validation/normalization, credential save/delete planning, and diff logic.</summary>
internal static class OdooSettingsLogic
{
	public static EndpointValidationResult ValidateAndNormalizeEndpoint(
		string? rawAddress,
		string? rawPort,
		bool useHttps )
	{
		string address = rawAddress?.Trim() ?? string.Empty;
		string portText = rawPort?.Trim() ?? string.Empty;

		if( address.Length == 0 )
		{
			return new EndpointValidationResult(
				false,
				"Invalid Server Address",
				"Odoo Address cannot be empty.",
				string.Empty,
				portText,
				useHttps,
				string.Empty );
		}

		if( HasWhitespace( address ) )
		{
			return new EndpointValidationResult(
				false,
				"Invalid Server Address",
				"Odoo Address cannot contain whitespace.",
				address,
				portText,
				useHttps,
				string.Empty );
		}

		int? explicitPortField = null;
		if( portText.Length > 0 )
		{
			if( !int.TryParse( portText, NumberStyles.None, CultureInfo.InvariantCulture, out int parsedPort ) || parsedPort is < 1 or > 65535 )
			{
				return new EndpointValidationResult(
					false,
					"Invalid Port",
					"Odoo Port must be a number between 1 and 65535 (or left empty).",
					address,
					portText,
					useHttps,
					string.Empty );
			}
			explicitPortField = parsedPort;
		}

		bool hasScheme = address.Contains( "://", StringComparison.Ordinal );
		string parseTarget = hasScheme
			? address
			: $"{( useHttps ? Uri.UriSchemeHttps : Uri.UriSchemeHttp )}://{address}";

		if( !TryParseRawAuthorityPort( parseTarget, out bool hasExplicitAuthorityPort, out int? authorityPort, out string? rawPortText ) )
		{
			return new EndpointValidationResult(
				false,
				"Invalid Port",
				$"Odoo Address contains an invalid port '{rawPortText}'.",
				address,
				portText,
				useHttps,
				string.Empty );
		}

		if( !Uri.TryCreate( parseTarget, UriKind.Absolute, out Uri? uri ) )
		{
			return new EndpointValidationResult(
				false,
				"Invalid Server Address",
				$"'{address}' is not a valid server URL.",
				address,
				portText,
				useHttps,
				string.Empty );
		}

		if( !string.Equals( uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase )
			&& !string.Equals( uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase ) )
		{
			return new EndpointValidationResult(
				false,
				"Invalid Server Address",
				"Odoo Address must use http:// or https://.",
				address,
				portText,
				useHttps,
				string.Empty );
		}

		if( !string.IsNullOrEmpty( uri.UserInfo ) || !string.IsNullOrEmpty( uri.Query ) || !string.IsNullOrEmpty( uri.Fragment ) )
		{
			return new EndpointValidationResult(
				false,
				"Invalid Server Address",
				"Odoo Address cannot include credentials, query parameters, or fragments.",
				address,
				portText,
				useHttps,
				string.Empty );
		}

		if( string.IsNullOrEmpty( uri.Host ) || Uri.CheckHostName( uri.Host ) == UriHostNameType.Unknown )
		{
			return new EndpointValidationResult(
				false,
				"Invalid Server Address",
				$"'{address}' does not contain a valid host name.",
				address,
				portText,
				useHttps,
				string.Empty );
		}

		string effectivePort = portText;
		if( hasExplicitAuthorityPort && authorityPort is int uriPort )
		{
			if( explicitPortField is int fieldPort && fieldPort != uriPort )
			{
				return new EndpointValidationResult(
					false,
					"Port Conflict",
					$"The port in Odoo Address ({uriPort}) conflicts with Port ({fieldPort}).",
					address,
					portText,
					useHttps,
					string.Empty );
			}

			if( explicitPortField is null && !uri.IsDefaultPort )
				effectivePort = uriPort.ToString( CultureInfo.InvariantCulture );
		}

		bool effectiveUseHttps = hasScheme
			? string.Equals( uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase )
			: useHttps;
		string hostOnly = uri.Host;
		string cleanPath = uri.AbsolutePath.TrimEnd( '/' );
		string normalizedAddress = cleanPath.Length > 0 ? $"{hostOnly}{cleanPath}" : hostOnly;

		string baseUrl = OdooEndpoint.BuildUrl( hostOnly, effectivePort, effectiveUseHttps );
		string builtUrl = cleanPath.Length > 0 ? $"{baseUrl}{cleanPath}" : baseUrl;
		if( !Uri.TryCreate( builtUrl, UriKind.Absolute, out Uri? finalUri )
			|| ( finalUri.Scheme != Uri.UriSchemeHttp && finalUri.Scheme != Uri.UriSchemeHttps )
			|| !string.IsNullOrEmpty( finalUri.UserInfo )
			|| !string.IsNullOrEmpty( finalUri.Query )
			|| !string.IsNullOrEmpty( finalUri.Fragment )
			|| string.IsNullOrEmpty( finalUri.Host )
			|| Uri.CheckHostName( finalUri.Host ) == UriHostNameType.Unknown
			|| finalUri.Port is < 1 or > 65535 )
		{
			return new EndpointValidationResult(
				false,
				"Invalid Server Address",
				$"'{address}' is not a valid Odoo server endpoint.",
				normalizedAddress,
				effectivePort,
				effectiveUseHttps,
				string.Empty );
		}

		return new EndpointValidationResult(
			true,
			null,
			null,
			normalizedAddress,
			effectivePort,
			effectiveUseHttps,
			builtUrl );
	}

	public static bool RequiresPlainHttpConfirmation( string url, bool effectiveUseHttps )
		=> ( !effectiveUseHttps || url.StartsWith( "http://", StringComparison.OrdinalIgnoreCase ) )
			&& OdooEndpoint.InsecureReason( url, allowPlainHttp: false ) is not null;

	public static CredentialSavePlan ResolveCredentials(
		string? uiUser,
		string? uiPass,
		bool userDirty,
		bool passDirty,
		bool loadSucceeded,
		string? existingUser,
		string? existingPass )
	{
		string trimmedUiUser = uiUser?.Trim() ?? string.Empty;
		string rawUiPass = uiPass ?? string.Empty;

		if( !loadSucceeded )
		{
			if( !userDirty && !passDirty )
			{
				return new CredentialSavePlan(
					existingUser ?? string.Empty,
					existingPass ?? string.Empty,
					CredentialPersistenceAction.None );
			}

			if( userDirty != passDirty )
			{
				return new CredentialSavePlan(
					existingUser ?? string.Empty,
					existingPass ?? string.Empty,
					CredentialPersistenceAction.None,
					"Stored credentials could not be loaded from the keyring. Enter both username and password to replace them, or clear both to remove them." );
			}

			if( trimmedUiUser.Length > 0 && rawUiPass.Length > 0 )
				return new CredentialSavePlan( trimmedUiUser, rawUiPass, CredentialPersistenceAction.Save );

			if( trimmedUiUser.Length == 0 && rawUiPass.Length == 0 )
				return new CredentialSavePlan( string.Empty, string.Empty, CredentialPersistenceAction.Delete );

			return new CredentialSavePlan(
				existingUser ?? string.Empty,
				existingPass ?? string.Empty,
				CredentialPersistenceAction.None,
				"Enter both username and password to save credentials, or clear both to remove stored credentials." );
		}

		string effectiveUser = userDirty ? trimmedUiUser : ( existingUser ?? string.Empty );
		string effectivePass = passDirty ? rawUiPass : ( existingPass ?? string.Empty );

		CredentialPersistenceAction action;
		if( effectiveUser.Length > 0 && effectivePass.Length > 0 )
			action = CredentialPersistenceAction.Save;
		else if( ( userDirty && effectiveUser.Length == 0 ) || ( passDirty && effectivePass.Length == 0 ) )
			action = CredentialPersistenceAction.Delete;
		else
			action = CredentialPersistenceAction.None;

		return new CredentialSavePlan( effectiveUser, effectivePass, action );
	}

	public static bool HasConnectionChanged(
		string? previousUrl,
		string nextUrl,
		string? previousDb,
		string nextDb,
		string? previousUser,
		string nextUser,
		string? previousPass,
		string nextPass,
		bool compareCredentials = true )
	{
		if( !string.Equals( previousUrl, nextUrl, StringComparison.OrdinalIgnoreCase )
			|| !string.Equals( previousDb, nextDb, StringComparison.Ordinal ) )
			return true;

		if( !compareCredentials )
			return false;

		return !string.Equals( previousUser, nextUser, StringComparison.Ordinal )
			|| !string.Equals( previousPass, nextPass, StringComparison.Ordinal );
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

	private static bool TryParseRawAuthorityPort(
		string url,
		out bool hasExplicitPort,
		out int? port,
		out string? rawPortText )
	{
		hasExplicitPort = false;
		port = null;
		rawPortText = null;

		int schemeSep = url.IndexOf( "://", StringComparison.Ordinal );
		if( schemeSep < 0 )
			return true;

		string afterScheme = url[ ( schemeSep + 3 ).. ];
		int authorityEnd = afterScheme.IndexOfAny( [ '/', '?', '#' ] );
		string rawAuthority = authorityEnd >= 0 ? afterScheme[ ..authorityEnd ] : afterScheme;
		if( rawAuthority.Length == 0 || rawAuthority.Contains( '@' ) )
			return true;

		string? portSlice = null;
		if( rawAuthority[ 0 ] == '[' )
		{
			int closeBracket = rawAuthority.IndexOf( ']' );
			if( closeBracket < 0 || closeBracket + 1 >= rawAuthority.Length )
				return true;
			if( rawAuthority[ closeBracket + 1 ] != ':' )
				return true;
			portSlice = rawAuthority[ ( closeBracket + 2 ).. ];
		}
		else
		{
			int firstColon = rawAuthority.IndexOf( ':' );
			if( firstColon < 0 )
				return true;
			int lastColon = rawAuthority.LastIndexOf( ':' );
			if( firstColon != lastColon )
				return true;
			portSlice = rawAuthority[ ( firstColon + 1 ).. ];
		}

		hasExplicitPort = true;
		rawPortText = portSlice;
		if( portSlice.Length == 0
			|| !AllAsciiDigits( portSlice )
			|| !int.TryParse( portSlice, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed )
			|| parsed is < 1 or > 65535 )
		{
			return false;
		}

		port = parsed;
		return true;
	}

	private static bool AllAsciiDigits( string value )
	{
		for( int i = 0; i < value.Length; i++ )
		{
			if( !char.IsAsciiDigit( value[ i ] ) )
				return false;
		}
		return true;
	}
}
