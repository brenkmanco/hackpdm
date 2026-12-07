using System.Security.Cryptography;

using HackPDM.Core.Configuration;

namespace HackPDM.Core.Automation;

/// <summary>
/// Startup switches for the automation surface. Everything is off unless explicitly enabled, because the bridge hands
/// a local process the same power as the signed-in user.
/// </summary>
/// <remarks>
/// Environment variables (take precedence) / app settings keys:
/// <list type="table">
/// <item><term>HACKPDM_AUTOMATION / AutomationBridgeEnabled</term><description>1/true starts the local bridge.</description></item>
/// <item><term>HACKPDM_AUTOMATION_PIPE</term><description>Pipe name (default <c>hackpdm-automation-&lt;pid&gt;</c>).</description></item>
/// <item><term>HACKPDM_AUTOMATION_TOKEN</term><description>Fixed auth token (default: random per run, written to the discovery file).</description></item>
/// <item><term>HACKPDM_AUTOMATION_READONLY / AutomationReadOnly</term><description>1/true allows only read-only commands.</description></item>
/// <item><term>HACKPDM_AUTOMATION_NO_DESTRUCTIVE / AutomationNoDestructive</term><description>1/true refuses destructive commands.</description></item>
/// <item><term>HACKPDM_AUTOMATION_DENY</term><description>Comma-separated command names or <c>category.*</c> patterns to refuse.</description></item>
/// </list>
/// </remarks>
public sealed record AutomationOptions
{
	public const string EnabledVariable = "HACKPDM_AUTOMATION";
	public const string PipeVariable = "HACKPDM_AUTOMATION_PIPE";
	public const string TokenVariable = "HACKPDM_AUTOMATION_TOKEN";
	public const string ReadOnlyVariable = "HACKPDM_AUTOMATION_READONLY";
	public const string NoDestructiveVariable = "HACKPDM_AUTOMATION_NO_DESTRUCTIVE";
	public const string DenyVariable = "HACKPDM_AUTOMATION_DENY";

	public const string EnabledSetting = "AutomationBridgeEnabled";
	public const string ReadOnlySetting = "AutomationReadOnly";
	public const string NoDestructiveSetting = "AutomationNoDestructive";

	public bool BridgeEnabled { get; init; }
	public string PipeName { get; init; } = DefaultPipeName();
	public string Token { get; init; } = NewToken();
	public AutomationPolicy Policy { get; init; } = AutomationPolicy.Default;

	/// <summary>Folder holding one <c>bridge-&lt;pid&gt;.json</c> discovery file per running client.</summary>
	public static string DiscoveryDirectory => Path.Combine( AppDataPaths.Data, "automation" );

	public static string DefaultPipeName() => $"hackpdm-automation-{Environment.ProcessId}";

	public static string NewToken() => Convert.ToHexString( RandomNumberGenerator.GetBytes( 32 ) ).ToLowerInvariant();

	public static AutomationOptions FromEnvironment( ISettingsProvider? settings = null )
	{
		bool Flag( string variable, string? settingKey )
		{
			if( Environment.GetEnvironmentVariable( variable ) is { Length: > 0 } v )
				return v is "1" || v.Equals( "true", StringComparison.OrdinalIgnoreCase ) || v.Equals( "yes", StringComparison.OrdinalIgnoreCase );
			return settingKey is not null && settings is not null && settings.Get( settingKey, false );
		}

		HashSet<string> denied = new( StringComparer.OrdinalIgnoreCase );
		if( Environment.GetEnvironmentVariable( DenyVariable ) is { Length: > 0 } deny )
		{
			foreach( string item in deny.Split( [ ',', ';' ], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries ) )
				denied.Add( item );
		}

		return new AutomationOptions
		{
			BridgeEnabled = Flag( EnabledVariable, EnabledSetting ),
			PipeName = Environment.GetEnvironmentVariable( PipeVariable ) is { Length: > 0 } pipe ? pipe : DefaultPipeName(),
			Token = Environment.GetEnvironmentVariable( TokenVariable ) is { Length: >= 16 } token ? token : NewToken(),
			Policy = new AutomationPolicy
			{
				ReadOnly = Flag( ReadOnlyVariable, ReadOnlySetting ),
				AllowDestructive = !Flag( NoDestructiveVariable, NoDestructiveSetting ),
				Denied = denied,
			},
		};
	}
}
