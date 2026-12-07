using System.Reflection;
using System.Runtime.Loader;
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

/// <summary>
/// An in-process extension loaded at startup (e.g. an MCP server hosted inside the client instead of talking to it
/// over the bridge). Implementations need a public parameterless constructor.
/// </summary>
public interface IAutomationPlugin
{
	string Name { get; }

	/// <summary>Called once on startup, after the built-in commands are registered and before the UI is interactive.</summary>
	void Initialize( AutomationPluginContext context );
}

public sealed class AutomationPluginContext
{
	public required AutomationRegistry Registry { get; init; }
	public required AutomationOptions Options { get; init; }

	/// <summary>Cancelled when the client shuts down.</summary>
	public required CancellationToken Shutdown { get; init; }
}

/// <summary>Loads <see cref="IAutomationPlugin"/>s from <c>HACKPDM_AUTOMATION_PLUGINS</c> (assembly files or folders, separated by the OS path separator).</summary>
public static class AutomationPluginLoader
{
	public const string PluginsVariable = "HACKPDM_AUTOMATION_PLUGINS";

	public static IReadOnlyList<IAutomationPlugin> LoadFromEnvironment( AutomationPluginContext context )
	{
		string? spec = Environment.GetEnvironmentVariable( PluginsVariable );
		if( string.IsNullOrWhiteSpace( spec ) )
			return [];

		List<string> assemblies = [];
		foreach( string part in spec.Split( Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries ) )
		{
			if( Directory.Exists( part ) )
				assemblies.AddRange( Directory.EnumerateFiles( part, "*.dll" ) );
			else if( File.Exists( part ) )
				assemblies.Add( part );
			else
				HackLogger.Warn( "Automation", $"Automation plugin path '{part}' does not exist" );
		}

		List<IAutomationPlugin> loaded = [];
		foreach( string path in assemblies )
		{
			try
			{
				Assembly assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath( Path.GetFullPath( path ) );
				foreach( Type type in assembly.GetExportedTypes().Where( t => typeof( IAutomationPlugin ).IsAssignableFrom( t ) && t is { IsAbstract: false, IsInterface: false } ) )
				{
					if( Activator.CreateInstance( type ) is IAutomationPlugin plugin )
					{
						plugin.Initialize( context );
						loaded.Add( plugin );
						HackLogger.Info( "Automation", $"Loaded automation plugin '{plugin.Name}' from {path}" );
						context.Registry.Events.Publish( "plugin.loaded", new { plugin.Name, path } );
					}
				}
			}
			catch( Exception e ) when( e is BadImageFormatException or FileLoadException )
			{
				// a dependency dll in the plugin folder, not a plugin
			}
			catch( Exception e )
			{
				HackLogger.Error( "Automation", $"Could not load automation plugin from '{path}': {e.Message}", e );
			}
		}
		return loaded;
	}
}
