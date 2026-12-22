namespace HackPDM.Core.Pdm;

public enum FileStatus
{
	Lo, // Local Only
	Ro, // Remote Only
	Ok, // Latest
	Nv, // Newer Remote Version
	Lm, // Local Modification
	Dt, // Deleted
	Ds, // Destroyed
	If, // Ignore Filter
	Ft, // Filter Type
	Cm, // Checked Out To Me
	Co, // Checked Out To Other
	NoVersions,
	Unknown,
}

public enum EntryReturnType
{
	Created,
	GotExisting,
	Failed,
	InvalidType,
	Staged,
}

public enum EntryReprType
{
	Remote,
	Local,
	Both,
}

public enum ChecksumType
{
	Sha1,
	Md5,
	Sha256,
	Sha512,
}

[Flags]
public enum HackResult : ushort
{
	NotTested = 0,
	Clean = 1,
	OutOfPWA = 2,
	PropogatedFailure = 4,
	CorruptDepFile = 8,
	MissingFile = 16,
	MissingDepFile = 32,
	SandboxedDependency = 64,
}

public enum PropertyType
{
	Text,
	Number,
	Yesno,
	Date,
	None,
}

public enum StatusMessage
{
	PROCESSING,
	SKIP,
	FOUND,
	INFO,
	SUCCESS,
	WARNING,
	ERROR,
	OTHER,
}

public enum NavigatePageMenu
{
	HackFileManager,
	ProfileManager,
	Configuration,
	Settings,
	DependencyGraph,
}

public enum DialogResult
{
	None = 0,
	OK = 1,
	Cancel = 2,
	Abort = 3,
	Retry = 4,
	Ignore = 5,
	Yes = 6,
	No = 7,
	TryAgain = 10,
	Continue = 11,
}

public enum MessageBoxButtons : uint
{
	OK = 0x00000000,
	OKCancel = 0x00000001,
	AbortRetryIgnore = 0x00000002,
	YesNoCancel = 0x00000003,
	YesNo = 0x00000004,
	RetryCancel = 0x00000005,
	CancelTryContinue = 0x00000006,
}

public enum MessageBoxIcon : uint
{
	None = 0,
	Error = 0x00000010,
	Question = 0x00000020,
	Warning = 0x00000030,
	Information = 0x00000040,
}

public static class ProfileStatusCategory
{
	public const string Login = nameof( Login );
	public const string Connection = nameof( Connection );
	public const string Configuration = nameof( Configuration );
	public const string Settings = nameof( Settings );
}

public static class PdmConstants
{
	public const string AppName = "WyrmPDM";
	public const string DefaultOdooCredentials = "HackPDM-OdooUser";
	public const string EmptyPlaceholder = "-";

	public const string HistoryTab = nameof( HistoryTab );
	public const string ParentTab = nameof( ParentTab );
	public const string ChildTab = nameof( ChildTab );
	public const string PropertiesTab = nameof( PropertiesTab );
	public const string InfoTab = nameof( InfoTab );

	public const string ClientVersionKey = "client_version";
	public const string ClientLatestVersionKey = "client_latest_version";
	public const string ClientDownloadUrlKey = "client_download_url";
	public const string ClientDownloadSha256Key = "client_download_sha256";
	public const string ClientReleasesJsonKey = "client_releases_json";
	public const string ProtocolVersionKey = "protocol_version";
	public const string SwKeyName = "swdocmgr_key";
	public const string RestrictPropKey = "restrict_properties";
	public const string RestrictTypesKey = "restrict_types";
	public const string EnforceSandboxIsolationKey = "enforce_sandbox_isolation";
	public const string ClientTelemetryModeKey = "client_telemetry_mode";
	public const string ClientDiagnosticsUploadEnabledKey = "client_diagnostics_upload_enabled";
	public const string TelemetryRetentionDaysKey = "telemetry_retention_days";
	public const string TelemetryMaxBundleMbKey = "telemetry_max_bundle_mb";

	public static string TemporaryPath {
		get => field ??= Path.Combine( Path.GetTempPath(), AppName );
		set;
	}
}

/// <summary>Human-readable binary byte size formatting.</summary>
public static class ByteSize
{
	private static readonly string[] s_units = [ "B", "KB", "MB", "GB", "TB", "PB", "EB" ];

	public static string Format( long bytes, string separator = " " )
	{
		if( bytes <= 0 ) {
			return $"0{separator}B";
		}
		if( bytes < 1024 ) {
			return $"{bytes}{separator}B";
		}

		int unit = 0;
		double value = bytes;
		while( value >= 1024 && unit < s_units.Length - 1 ) {
			value /= 1024;
			unit++;
		}
		if( Math.Round( value, 2, MidpointRounding.AwayFromZero ) >= 1024 && unit < s_units.Length - 1 ) {
			value /= 1024;
			unit++;
		}
		return $"{value:0.##}{separator}{s_units[ unit ]}";
	}
}