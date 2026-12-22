using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

using HackPDM.Core.Configuration;

namespace HackPDM.Core.Telemetry;

/// <summary>Redacts secrets and user/vault paths, enforces server field caps, and builds normalized SHA-256 fingerprints.</summary>
public static partial class TelemetrySanitizer
{
	public const int MaxCategoryLength = 128;
	public const int MaxClientVersionLength = 64;
	public const int MaxExceptionTypeLength = 256;
	public const int MaxMessageLength = 2000;
	public const int MaxStackTraceLength = 16000;
	public const int MaxCorrelationIdLength = 64;
	public const int MaxRidLength = 32;
	public const int MaxOsDescriptionLength = 256;
	public const int MaxRuntimeDescriptionLength = 128;
	public const int MaxContextSerializedChars = 4096;
	public const int MaxCount = 10_000;
	public const int MaxBatchEvents = 50;
	public const int MaxBatchPayloadBytes = 128 * 1024;
	public const string DefaultCategory = "General";
	public const string DefaultClientVersion = "unknown";

	private static readonly string[] s_sensitiveContextTokens =
	[
		"password",
		"passwd",
		"pwd",
		"pass",
		"api_key",
		"apikey",
		"swdocmgr_key",
		"license_key",
		"secret",
		"token",
		"authorization",
		"cookie",
		"session_id",
		"credential",
	];

	[GeneratedRegex(
		@"(?<prefix>[A-Za-z]:\\Users\\)[^\\/\r\n""']+",
		RegexOptions.IgnoreCase | RegexOptions.CultureInvariant )]
	private static partial Regex WindowsUserPathRegex();

	[GeneratedRegex(
		@"(?<prefix>/(?:home|Users)/)[^/\r\n""']+",
		RegexOptions.CultureInvariant )]
	private static partial Regex UnixUserPathRegex();

	[GeneratedRegex(
		@"\b[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\b",
		RegexOptions.IgnoreCase | RegexOptions.CultureInvariant )]
	private static partial Regex GuidRegex();

	[GeneratedRegex(
		@"\b0x[0-9a-f]+\b",
		RegexOptions.IgnoreCase | RegexOptions.CultureInvariant )]
	private static partial Regex HexAddressRegex();

	[GeneratedRegex(
		@"\b\d{2,}\b",
		RegexOptions.CultureInvariant )]
	private static partial Regex MultiDigitNumberRegex();

	[GeneratedRegex(
		@":line\s+\d+",
		RegexOptions.IgnoreCase | RegexOptions.CultureInvariant )]
	private static partial Regex StackLineNumberRegex();

	[GeneratedRegex(
		@"\s+",
		RegexOptions.CultureInvariant )]
	private static partial Regex WhitespaceRegex();

	public static string SanitizeText(
		string? input,
		int maxLength,
		string? vaultPath = null,
		string? userProfilePath = null )
	{
		ArgumentOutOfRangeException.ThrowIfNegativeOrZero( maxLength );
		if( string.IsNullOrEmpty( input ) ) {
			return string.Empty;
		}

		string redacted = LogRedactor.Redact( input );
		if( !string.IsNullOrWhiteSpace( vaultPath ) ) {
			string trimmedVault = Path.TrimEndingDirectorySeparator( vaultPath.Trim() );
			if( trimmedVault.Length > 0 ) {
				redacted = redacted.Replace( trimmedVault, "<vault>", StringComparison.OrdinalIgnoreCase );
				string forwardVault = trimmedVault.Replace( '\\', '/' );
				if( !string.Equals( forwardVault, trimmedVault, StringComparison.OrdinalIgnoreCase ) ) {
					redacted = redacted.Replace( forwardVault, "<vault>", StringComparison.OrdinalIgnoreCase );
				}
			}
		}

		if( !string.IsNullOrWhiteSpace( userProfilePath ) ) {
			string trimmedProfile = Path.TrimEndingDirectorySeparator( userProfilePath.Trim() );
			if( trimmedProfile.Length > 0 ) {
				redacted = redacted.Replace( trimmedProfile, "<user_home>", StringComparison.OrdinalIgnoreCase );
				string forwardProfile = trimmedProfile.Replace( '\\', '/' );
				if( !string.Equals( forwardProfile, trimmedProfile, StringComparison.OrdinalIgnoreCase ) ) {
					redacted = redacted.Replace( forwardProfile, "<user_home>", StringComparison.OrdinalIgnoreCase );
				}
			}
		}

		redacted = WindowsUserPathRegex().Replace( redacted, "${prefix}<user>" );
		redacted = UnixUserPathRegex().Replace( redacted, "${prefix}<user>" );
		return Truncate( redacted, maxLength );
	}

	public static string? SanitizeOptional(
		string? input,
		int maxLength,
		string? vaultPath = null,
		string? userProfilePath = null )
	{
		string sanitized = SanitizeText( input, maxLength, vaultPath, userProfilePath );
		return string.IsNullOrWhiteSpace( sanitized ) ? null : sanitized;
	}

	public static string NormalizeCategory( string? category )
	{
		if( string.IsNullOrWhiteSpace( category ) ) {
			return DefaultCategory;
		}

		return Truncate( LogRedactor.Redact( category.Trim() ), MaxCategoryLength );
	}

	public static string NormalizeClientVersion( string? version )
	{
		if( string.IsNullOrWhiteSpace( version ) ) {
			return DefaultClientVersion;
		}

		return Truncate( version.Trim(), MaxClientVersionLength );
	}

	public static string ComputeFingerprint(
		TelemetryEventLevel level,
		string category,
		string? exceptionType,
		string? message,
		string? stackTrace,
		string? vaultPath = null,
		string? userProfilePath = null )
	{
		string safeCategory = NormalizeCategory( category ).ToLowerInvariant();
		string safeException = string.IsNullOrWhiteSpace( exceptionType )
			? string.Empty
			: Truncate( exceptionType.Trim(), MaxExceptionTypeLength ).ToLowerInvariant();
		string normalizedMessage = NormalizeForFingerprint(
			SanitizeText( message, MaxMessageLength, vaultPath, userProfilePath ) );
		string normalizedStack = NormalizeStackFramesForFingerprint(
			SanitizeText( stackTrace, MaxStackTraceLength, vaultPath, userProfilePath ) );

		string material = string.Join(
			'\n',
			TelemetryPolicy.ToServerString( level ),
			safeCategory,
			safeException,
			normalizedMessage,
			normalizedStack );

		byte[] digest = SHA256.HashData( Encoding.UTF8.GetBytes( material ) );
		return Convert.ToHexStringLower( digest );
	}

	public static ImmutableDictionary<string, string>? SanitizeContext(
		IReadOnlyDictionary<string, string>? context,
		string? vaultPath = null,
		string? userProfilePath = null )
	{
		if( context is null || context.Count == 0 ) {
			return null;
		}

		Dictionary<string, string> sanitized = new( StringComparer.Ordinal );
		int estimatedChars = 2;
		foreach( KeyValuePair<string, string> pair in context.OrderBy( static p => p.Key, StringComparer.Ordinal ) ) {
			if( string.IsNullOrWhiteSpace( pair.Key ) ) {
				continue;
			}

			string safeKey = Truncate( pair.Key.Trim(), 64 );
			string safeValue = IsSensitiveContextKey( safeKey )
				? "[REDACTED]"
				: SanitizeText( pair.Value, 512, vaultPath, userProfilePath );

			int entryJsonChars = JsonEncodedText.Encode( safeKey ).EncodedUtf8Bytes.Length
				+ JsonEncodedText.Encode( safeValue ).EncodedUtf8Bytes.Length
				+ 6;
			if( estimatedChars + entryJsonChars > MaxContextSerializedChars ) {
				break;
			}

			sanitized[ safeKey ] = safeValue;
			estimatedChars += entryJsonChars;
		}

		return sanitized.Count == 0 ? null : sanitized.ToImmutableDictionary( StringComparer.Ordinal );
	}

	public static string Truncate( string? value, int maxLength )
	{
		ArgumentOutOfRangeException.ThrowIfNegativeOrZero( maxLength );
		if( string.IsNullOrEmpty( value ) ) {
			return string.Empty;
		}

		if( value.Length <= maxLength ) {
			return value;
		}

		int cut = maxLength;
		if( cut > 0 && char.IsHighSurrogate( value[ cut - 1 ] ) ) {
			cut--;
		}

		return value[ ..cut ];
	}

	public static string NormalizeForFingerprint( string? input )
	{
		if( string.IsNullOrWhiteSpace( input ) ) {
			return string.Empty;
		}

		string normalized = GuidRegex().Replace( input, "<guid>" );
		normalized = HexAddressRegex().Replace( normalized, "<hex>" );
		normalized = StackLineNumberRegex().Replace( normalized, ":line <n>" );
		normalized = MultiDigitNumberRegex().Replace( normalized, "<n>" );
		normalized = WhitespaceRegex().Replace( normalized, " " ).Trim().ToLowerInvariant();
		return normalized;
	}

	private static string NormalizeStackFramesForFingerprint( string? stackTrace )
	{
		if( string.IsNullOrWhiteSpace( stackTrace ) ) {
			return string.Empty;
		}

		string[] lines = stackTrace.Split( '\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries );
		List<string> frames = new( Math.Min( 5, lines.Length ) );
		foreach( string line in lines ) {
			if( line.StartsWith( "at ", StringComparison.Ordinal ) ) {
				int inIndex = line.IndexOf( " in ", StringComparison.Ordinal );
				string frame = inIndex > 0 ? line[ ..inIndex ] : line;
				frames.Add( NormalizeForFingerprint( frame ) );
				if( frames.Count >= 5 ) {
					break;
				}
			}
		}

		if( frames.Count == 0 ) {
			return NormalizeForFingerprint( lines[ 0 ] );
		}

		return string.Join( '|', frames );
	}

	private static bool IsSensitiveContextKey( string key )
	{
		foreach( string token in s_sensitiveContextTokens ) {
			if( key.Contains( token, StringComparison.OrdinalIgnoreCase ) ) {
				return true;
			}
		}

		return false;
	}
}