using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Pdm;

namespace HackPDM.Core.Services;

public sealed class SavedProfileData
{
	[JsonPropertyName( nameof( OdooAddress ) )] public string? OdooAddress { get; set; }
	[JsonPropertyName( nameof( OdooPort ) )] public string? OdooPort { get; set; }
	[JsonPropertyName( nameof( OdooUseHttps ) )] public bool? OdooUseHttps { get; set; }
	[JsonPropertyName( nameof( OdooDb ) )] public string? OdooDb { get; set; }
	[JsonPropertyName( nameof( PWAPathAbsolute ) )] public string? PWAPathAbsolute { get; set; }
	[JsonPropertyName( nameof( OdooCredentialTarget ) )] public string? OdooCredentialTarget { get; set; }
	[JsonPropertyName( nameof( Username ) )] public string? Username { get; set; }
	[JsonPropertyName( nameof( Password ) )] public string? Password { get; set; }
}

[JsonSourceGenerationOptions( WriteIndented = true )]
[JsonSerializable( typeof( SavedProfileData ) )]
internal partial class ProfileJsonContext : JsonSerializerContext;

/// <summary>Loads, saves, and applies JSON connection profiles.</summary>
public static class ProfileStore
{
	private static readonly Lock ApplyGate = new();

	public static SavedProfileData Template => new()
	{
		OdooAddress = "10.0.0.68",
		OdooCredentialTarget = PdmConstants.DefaultOdooCredentials,
		OdooDb = "odoopdm",
		OdooPort = "443",
		OdooUseHttps = true,
		PWAPathAbsolute = @"C:\path\to\pwa",
		Username = "{username}",
		Password = "{password} - leave blank to keep the password out of this file. "
			+ "After a login, the password is saved in the system keychain under OdooCredentialTarget.",
	};

	public static SavedProfileData Current( bool includePassword )
	{
		OdooConnectionSettings conn = OdooDefaults.Instance.Connection;
		return new()
		{
			OdooAddress = conn.OdooAddress ?? "",
			OdooPort = conn.OdooPort ?? "",
			OdooUseHttps = conn.OdooUseHttps,
			OdooDb = conn.OdooDb ?? "",
			OdooCredentialTarget = conn.OdooCredentialTarget ?? "",
			PWAPathAbsolute = HackDefaults.Instance.PwaPathAbsolute,
			Username = conn.OdooUser ?? "",
			Password = includePassword ? conn.OdooPass ?? "" : null,
		};
	}

	public static void Apply( SavedProfileData profile )
	{
		ArgumentNullException.ThrowIfNull( profile );
		lock( ApplyGate ) {
			OdooDefaults odoo = OdooDefaults.Instance;
			OdooConnectionSettings conn = odoo.Connection;
			string? previousUrl = conn.OdooUrl;
			string? previousTarget = conn.OdooCredentialTarget;

			EndpointValidationResult? endpoint = null;
			if( profile.OdooAddress is not null || profile.OdooPort is not null || profile.OdooUseHttps is not null ) {
				string? candidateAddress = profile.OdooAddress ?? conn.OdooAddress;
				string? candidatePort = profile.OdooPort ?? conn.OdooPort;
				bool candidateUseHttps = profile.OdooUseHttps ?? conn.OdooUseHttps;
				endpoint = OdooSettingsPolicy.ValidateAndNormalizeEndpoint( candidateAddress, candidatePort, candidateUseHttps );
				if( !endpoint.IsValid ) {
					throw new ArgumentException( $"{endpoint.ErrorTitle}: {endpoint.ErrorMessage}", nameof( profile ) );
				}
			}

			string? normalizedPwa = null;
			if( profile.PWAPathAbsolute is not null ) {
				(string validatedPwa, _, List<string> folderErrors) =
					HackSettingsPolicy.ValidateFolders( profile.PWAPathAbsolute, PdmConstants.TemporaryPath );
				if( folderErrors.Count > 0 ) {
					throw new ArgumentException(
						$"Invalid PWA folder: {string.Join( "; ", folderErrors )}.", nameof( profile ) );
				}
				normalizedPwa = validatedPwa;
			}

			string? credTarget = profile.OdooCredentialTarget is null
				? null
				: profile.OdooCredentialTarget.Length == 0 ? PdmConstants.DefaultOdooCredentials : profile.OdooCredentialTarget;
			bool targetChanged = credTarget is not null
				&& !string.Equals( previousTarget, credTarget, StringComparison.Ordinal );
			string? previousUser = targetChanged ? null : conn.OdooUser;
			bool endpointChanged = endpoint is not null
				&& !string.Equals( previousUrl, endpoint.BuiltUrl, StringComparison.OrdinalIgnoreCase );
			bool userChanged = !targetChanged
				&& !string.IsNullOrEmpty( profile.Username )
				&& !string.Equals( previousUser, profile.Username, StringComparison.Ordinal );

			List<KeyValuePair<string, object?>> batch = new( 6 );
			conn.ApplyBatch(
				endpoint?.NormalizedAddress,
				endpoint?.EffectivePort,
				profile.OdooDb,
				endpoint?.EffectiveUseHttps,
				credTarget,
				batch );

			ISettingsProvider? odooSettings = conn.Settings;
			if( normalizedPwa is not null ) {
				if( ReferenceEquals( odooSettings, HackDefaults.Instance.SettingsProvider ) ) {
					HackDefaults.Instance.SetPwaPathCached( normalizedPwa );
					batch.Add( new( nameof( SavedProfileData.PWAPathAbsolute ), normalizedPwa ) );
				} else {
					HackDefaults.Instance.PwaPathAbsolute = normalizedPwa;
				}
			}

			if( batch.Count > 0 ) {
				odooSettings?.SetMany( batch );
			}

			conn.OdooUrl = endpoint?.BuiltUrl;
			odoo.OdooId = 0;
			odoo.Lookups = OdooLookupCache.Empty;

			ApplyCredentials( conn, profile, targetChanged, endpointChanged, userChanged, previousUser );
		}
	}

	private static void ApplyCredentials(
		OdooConnectionSettings conn,
		SavedProfileData profile,
		bool targetChanged,
		bool endpointChanged,
		bool userChanged,
		string? previousUser )
	{
		if( !string.IsNullOrEmpty( profile.Password ) ) {
			if( FirstNonEmpty( profile.Username, conn.OdooUser ) is { } username )
				conn.OdooUser = username;
			conn.OdooPass = profile.Password;
			return;
		}
		if( targetChanged ) {
			string? targetUser = conn.OdooUser;
			if( !string.IsNullOrEmpty( profile.Username ) ) {
				if( !string.IsNullOrEmpty( targetUser )
					&& !string.Equals( targetUser, profile.Username, StringComparison.Ordinal ) ) {
					conn.OdooPass = "";
				}
				conn.OdooUser = profile.Username;
			}
			return;
		}
		if( endpointChanged || userChanged ) {
			if( FirstNonEmpty( profile.Username, previousUser ) is { } username )
				conn.OdooUser = username;
			conn.OdooPass = "";
			return;
		}
		if( FirstNonEmpty( profile.Username, previousUser ) is { } keptUser )
			conn.OdooUser = keptUser;
		if( FirstNonEmpty( profile.Password, conn.OdooPass ) is { } keptPass )
			conn.OdooPass = keptPass;
	}

	public static Task ApplyAsync( SavedProfileData profile, CancellationToken token = default )
		=> Task.Run( () => Apply( profile ), token );

	public static async Task<SavedProfileData?> ReadAsync( string path )
	{
		string json = await File.ReadAllTextAsync( path, Encoding.UTF8 ).ConfigureAwait( false );
		return JsonSerializer.Deserialize( json, ProfileJsonContext.Default.SavedProfileData );
	}

	public static async Task WriteAsync( string path, SavedProfileData profile )
	{
		ArgumentNullException.ThrowIfNull( profile );
		byte[] payload = JsonSerializer.SerializeToUtf8Bytes( profile, ProfileJsonContext.Default.SavedProfileData );
		UnixFileMode? mode = string.IsNullOrEmpty( profile.Password ) ? null : UnixFileMode.UserRead | UnixFileMode.UserWrite;
		await AtomicFileStore.WriteAtomicAsync( Path.GetFullPath( path ), payload, unixMode: mode ).ConfigureAwait( false );
	}

	private static string? FirstNonEmpty( string? first, string? second )
		=> !string.IsNullOrEmpty( first ) ? first : !string.IsNullOrEmpty( second ) ? second : null;
}