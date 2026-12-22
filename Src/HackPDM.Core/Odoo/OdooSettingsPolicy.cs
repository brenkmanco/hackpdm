using System;
using System.Globalization;
using System.Linq;

namespace HackPDM.Core.Odoo;

public enum CredentialPersistenceAction
{
	None,
	Save,
	Delete,
}

public sealed record EndpointValidationResult(
	bool IsValid,
	string? ErrorTitle,
	string? ErrorMessage,
	string NormalizedAddress,
	string EffectivePort,
	bool EffectiveUseHttps,
	string BuiltUrl );

public sealed record CredentialSavePlan(
	string EffectiveUser,
	string EffectivePass,
	CredentialPersistenceAction Action,
	string? ErrorMessage = null );

/// <summary>Pure WinUI-free Odoo endpoint validation/normalization, credential save/delete planning, and diff rules.</summary>
public static class OdooSettingsPolicy
{
	public static EndpointValidationResult ValidateAndNormalizeEndpoint( string? rawAddress, string? rawPort, bool useHttps )
	{
		string address = rawAddress?.Trim() ?? string.Empty;
		string portText = rawPort?.Trim() ?? string.Empty;
		if( address.Length == 0 ) {
			return CreateFailure( "Invalid Server Address", "Odoo Address cannot be empty.", string.Empty, portText, useHttps );
		}
		if( address.Any( char.IsWhiteSpace ) ) {
			return CreateFailure( "Invalid Server Address", "Odoo Address cannot contain whitespace.", address, portText, useHttps );
		}

		int? explicitPortField = null;
		if( portText.Length > 0 ) {
			if( !TryParsePortNumber( portText, out int parsedPort ) ) {
				return CreateFailure( "Invalid Port", "Odoo Port must be a number between 1 and 65535 (or left empty).", address, portText, useHttps );
			}
			explicitPortField = parsedPort;
		}

		bool hasScheme = address.Contains( "://", StringComparison.Ordinal );
		string parseTarget = hasScheme ? address : $"{( useHttps ? Uri.UriSchemeHttps : Uri.UriSchemeHttp )}://{address}";
		if( !TryParseRawAuthorityPort( parseTarget, out bool hasExplicitAuthorityPort, out int? authorityPort, out string? rawPortText ) ) {
			return CreateFailure( "Invalid Port", $"Odoo Address contains an invalid port '{rawPortText}'.", address, portText, useHttps );
		}

		if( !Uri.TryCreate( parseTarget, UriKind.Absolute, out Uri? uri ) ) {
			return CreateFailure( "Invalid Server Address", $"'{address}' is not a valid server URL.", address, portText, useHttps );
		}
		if( ValidateUriParts( uri, address ) is { } uriErr ) {
			return CreateFailure( "Invalid Server Address", uriErr, address, portText, useHttps );
		}

		string effectivePort = portText;
		if( hasExplicitAuthorityPort && authorityPort is int uriPort ) {
			if( explicitPortField is int fieldPort && fieldPort != uriPort ) {
				return CreateFailure( "Port Conflict", $"The port in Odoo Address ({uriPort}) conflicts with Port ({fieldPort}).", address, portText, useHttps );
			}
			if( explicitPortField is null && !uri.IsDefaultPort ) {
				effectivePort = uriPort.ToString( CultureInfo.InvariantCulture );
			}
		}

		bool effectiveUseHttps = hasScheme
			? string.Equals( uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase )
			: useHttps;
		string cleanPath = uri.AbsolutePath.TrimEnd( '/' );
		string normalizedAddress = cleanPath.Length > 0 ? $"{uri.Host}{cleanPath}" : uri.Host;
		string baseUrl = OdooEndpoint.BuildUrl( uri.Host, effectivePort, effectiveUseHttps );
		string builtUrl = cleanPath.Length > 0 ? $"{baseUrl}{cleanPath}" : baseUrl;

		if( !Uri.TryCreate( builtUrl, UriKind.Absolute, out Uri? finalUri )
			|| ValidateUriParts( finalUri, address ) is not null
			|| finalUri.Port is < 1 or > 65535 ) {
			return CreateFailure(
				"Invalid Server Address",
				$"'{address}' is not a valid Odoo server endpoint.",
				normalizedAddress,
				effectivePort,
				effectiveUseHttps );
		}

		return new EndpointValidationResult( true, null, null, normalizedAddress, effectivePort, effectiveUseHttps, builtUrl );
	}

	public static bool RequiresPlainHttpConfirmation( string url, bool effectiveUseHttps )
	{
		ArgumentNullException.ThrowIfNull( url );
		return ( !effectiveUseHttps || url.StartsWith( "http://", StringComparison.OrdinalIgnoreCase ) )
			&& OdooEndpoint.InsecureReason( url, allowPlainHttp: false ) is not null;
	}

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
		string fallbackUser = existingUser ?? string.Empty;
		string fallbackPass = existingPass ?? string.Empty;

		if( !loadSucceeded ) {
			if( !userDirty && !passDirty ) {
				return new CredentialSavePlan( fallbackUser, fallbackPass, CredentialPersistenceAction.None );
			}
			if( userDirty != passDirty ) {
				return new CredentialSavePlan(
					fallbackUser,
					fallbackPass,
					CredentialPersistenceAction.None,
					"Stored credentials could not be loaded from the keyring. Enter both username and password to replace them, or clear both to remove them." );
			}
			if( trimmedUiUser.Length > 0 && rawUiPass.Length > 0 ) {
				return new CredentialSavePlan( trimmedUiUser, rawUiPass, CredentialPersistenceAction.Save );
			}
			if( trimmedUiUser.Length == 0 && rawUiPass.Length == 0 ) {
				return new CredentialSavePlan( string.Empty, string.Empty, CredentialPersistenceAction.Delete );
			}
			return new CredentialSavePlan(
				fallbackUser,
				fallbackPass,
				CredentialPersistenceAction.None,
				"Enter both username and password to save credentials, or clear both to remove stored credentials." );
		}

		string effectiveUser = userDirty ? trimmedUiUser : fallbackUser;
		string effectivePass = passDirty ? rawUiPass : fallbackPass;
		CredentialPersistenceAction action = effectiveUser.Length > 0 && effectivePass.Length > 0
			? CredentialPersistenceAction.Save
			: ( userDirty && effectiveUser.Length == 0 ) || ( passDirty && effectivePass.Length == 0 )
				? CredentialPersistenceAction.Delete
				: CredentialPersistenceAction.None;
		return new CredentialSavePlan( effectiveUser, effectivePass, action );
	}

	public static bool HasConnectionChanged(
		string? previousUrl,
		string? nextUrl,
		string? previousDb,
		string? nextDb,
		string? previousUser,
		string? nextUser,
		string? previousPass,
		string? nextPass,
		bool compareCredentials = true )
	{
		return !string.Equals( previousUrl, nextUrl, StringComparison.OrdinalIgnoreCase )
			|| !string.Equals( previousDb, nextDb, StringComparison.Ordinal )
			|| ( compareCredentials
				&& ( !string.Equals( previousUser, nextUser, StringComparison.Ordinal )
					|| !string.Equals( previousPass, nextPass, StringComparison.Ordinal ) ) );
	}

	private static EndpointValidationResult CreateFailure(
		string title,
		string message,
		string normalizedAddress,
		string effectivePort,
		bool effectiveUseHttps )
	{
		return new EndpointValidationResult( false, title, message, normalizedAddress, effectivePort, effectiveUseHttps, string.Empty );
	}

	private static string? ValidateUriParts( Uri uri, string rawAddress )
	{
		if( !string.Equals( uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase )
			&& !string.Equals( uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase ) ) {
			return "Odoo Address must use http:// or https://.";
		}
		if( !string.IsNullOrEmpty( uri.UserInfo ) || !string.IsNullOrEmpty( uri.Query ) || !string.IsNullOrEmpty( uri.Fragment ) ) {
			return "Odoo Address cannot include credentials, query parameters, or fragments.";
		}
		if( string.IsNullOrEmpty( uri.Host ) || Uri.CheckHostName( uri.Host ) == UriHostNameType.Unknown ) {
			return $"'{rawAddress}' does not contain a valid host name.";
		}
		return null;
	}

	private static bool TryParsePortNumber( string text, out int port )
	{
		port = 0;
		return text.Length > 0
			&& text.All( char.IsAsciiDigit )
			&& int.TryParse( text, NumberStyles.None, CultureInfo.InvariantCulture, out port )
			&& port is >= 1 and <= 65535;
	}

	private static bool TryParseRawAuthorityPort( string url, out bool hasExplicitPort, out int? port, out string? rawPortText )
	{
		hasExplicitPort = false;
		port = null;
		rawPortText = null;

		int schemeSep = url.IndexOf( "://", StringComparison.Ordinal );
		if( schemeSep < 0 ) {
			return true;
		}

		string afterScheme = url[ ( schemeSep + 3 ).. ];
		int authorityEnd = afterScheme.IndexOfAny( [ '/', '?', '#' ] );
		string rawAuthority = authorityEnd >= 0 ? afterScheme[ ..authorityEnd ] : afterScheme;
		if( rawAuthority.Length == 0 || rawAuthority.Contains( '@' ) ) {
			return true;
		}

		string? portSlice = null;
		if( rawAuthority[ 0 ] == '[' ) {
			int closeBracket = rawAuthority.IndexOf( ']' );
			if( closeBracket >= 0 && closeBracket + 1 < rawAuthority.Length && rawAuthority[ closeBracket + 1 ] == ':' ) {
				portSlice = rawAuthority[ ( closeBracket + 2 ).. ];
			}
		} else if( rawAuthority.IndexOf( ':' ) is int colon && colon >= 0 && colon == rawAuthority.LastIndexOf( ':' ) ) {
			portSlice = rawAuthority[ ( colon + 1 ).. ];
		}
		if( portSlice is null ) {
			return true;
		}

		hasExplicitPort = true;
		rawPortText = portSlice;
		if( !TryParsePortNumber( portSlice, out int parsed ) ) {
			return false;
		}
		port = parsed;
		return true;
	}
}