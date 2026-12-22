using HackPDM.Core.Telemetry;

namespace HackPDM.Core.Configuration;

/// <summary>Per-user config and data folders across Windows, Linux, and macOS.</summary>
public static class AppDataPaths
{
	public const string FolderName = "HackPDM";
	public const string ConfigDirVariable = "HACKPDM_CONFIG_DIR";
	public const string DataDirVariable = "HACKPDM_DATA_DIR";

	public static string Config
		=> Override( ConfigDirVariable ) ?? Under( Environment.SpecialFolder.ApplicationData, ".config" );

	public static string Data
		=> Override( DataDirVariable ) ?? Under( Environment.SpecialFolder.LocalApplicationData, Path.Combine( ".local", "share" ) );

	public static bool IsConfigOverridden => Override( ConfigDirVariable ) is not null;

	internal static string ResolveUserRoot()
	{
		string userProfile = Environment.GetFolderPath( Environment.SpecialFolder.UserProfile );
		if( !string.IsNullOrEmpty( userProfile ) )
			return userProfile;
		return Environment.GetEnvironmentVariable( "HOME" ) is { Length: > 0 } home ? home : Path.GetTempPath();
	}

	private static string? Override( string variable )
		=> Environment.GetEnvironmentVariable( variable ) is { Length: > 0 } dir
			? Path.GetFullPath( dir )
			: null;

	private static string Under( Environment.SpecialFolder folder, string homeFallback )
	{
		string root = Environment.GetFolderPath( folder );
		if( string.IsNullOrEmpty( root ) )
			root = Path.Combine( ResolveUserRoot(), homeFallback );
		return Path.Combine( root, FolderName );
	}
}

/// <summary>Process-wide local workspace (PWA) settings.</summary>
public sealed class HackDefaults
{
	public const string PersistDownloadResumeKey = "PersistDownloadResume";
	public const string GeneralLoggingEnabledKey = "GeneralLoggingEnabled";
	public const string TelemetryPreferenceKey = "TelemetryPreference";

	private ISettingsProvider? _settingsProvider;
	private string? _cachedPwaAbsolute;
	private string? _relativeFor;

	public static HackDefaults Instance { get; set; } = new();

	public ISettingsProvider? SettingsProvider
	{
		get => _settingsProvider;
		set
		{
			if( !ReferenceEquals( _settingsProvider, value ) )
			{
				_settingsProvider = value;
				_cachedPwaAbsolute = null;
			}
		}
	}

	public string PwaPathAbsolute
	{
		get => _cachedPwaAbsolute ??= _settingsProvider?.Get<string>( nameof( Services.SavedProfileData.PWAPathAbsolute ) ) ?? "";
		set
		{
			_cachedPwaAbsolute = value ?? "";
			_settingsProvider?.Set( nameof( Services.SavedProfileData.PWAPathAbsolute ), value );
		}
	}

	public bool PersistDownloadResume
	{
		get => _settingsProvider?.Get( PersistDownloadResumeKey, true ) ?? true;
		set => _settingsProvider?.Set( PersistDownloadResumeKey, value );
	}

	public bool GeneralLoggingEnabled
	{
		get => this._settingsProvider?.Get( GeneralLoggingEnabledKey, false ) ?? false;
		set => this._settingsProvider?.Set( GeneralLoggingEnabledKey, value );
	}

	public LocalTelemetryPreference TelemetryPreference
	{
		get
		{
			string? raw = this._settingsProvider?.Get<string>( TelemetryPreferenceKey );
			return Enum.TryParse( raw, ignoreCase: true, out LocalTelemetryPreference parsed ) && Enum.IsDefined( parsed )
				? parsed
				: LocalTelemetryPreference.FollowServer;
		}
		set => this._settingsProvider?.Set( TelemetryPreferenceKey, value.ToString() );
	}

	internal void SetPwaPathCached( string? value ) => _cachedPwaAbsolute = value ?? "";

	public string PwaPathRelative
	{
		get
		{
			string absolute = PwaPathAbsolute;
			if( field is null || _relativeFor != absolute )
			{
				field = Path.GetFileName( Path.TrimEndingDirectorySeparator( absolute ) );
				_relativeFor = absolute;
			}
			return field;
		}
		set
		{
			field = value;
			_relativeFor = PwaPathAbsolute;
		}
	}

	public HackDefaults() { }

	public HackDefaults( ISettingsProvider settingsProvider ) => ( Instance ??= this ).SettingsProvider = settingsProvider;
}