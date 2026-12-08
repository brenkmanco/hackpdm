using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;

using HackPDM.Core.Configuration;

namespace HackPDM.Core.Automation;

/// <summary>Startup switches for the automation surface (off unless explicitly enabled).</summary>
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
		static string? Env( string name ) => Environment.GetEnvironmentVariable( name );
		bool Flag( string variable, string? settingKey ) => Env( variable ) is { Length: > 0 } v
			? v is "1"
				|| v.Equals( "true", StringComparison.OrdinalIgnoreCase )
				|| v.Equals( "yes", StringComparison.OrdinalIgnoreCase )
			: settingKey is not null && settings?.Get( settingKey, false ) == true;

		string[] deniedItems = Env( DenyVariable ) is { Length: > 0 } deny
			? deny.Split( [ ',', ';' ], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries )
			: [];

		return new AutomationOptions
		{
			BridgeEnabled = Flag( EnabledVariable, EnabledSetting ),
			PipeName = Env( PipeVariable ) is { Length: > 0 } pipe ? pipe : DefaultPipeName(),
			Token = Env( TokenVariable ) is { Length: >= 16 } token ? token : NewToken(),
			Policy = new AutomationPolicy
			{
				ReadOnly = Flag( ReadOnlyVariable, ReadOnlySetting ),
				AllowDestructive = !Flag( NoDestructiveVariable, NoDestructiveSetting ),
				Denied = new HashSet<string>( deniedItems, StringComparer.OrdinalIgnoreCase ),
			},
		};
	}
}

/// <summary>In-process automation extension loaded at startup; implementations need a public parameterless constructor.</summary>
public interface IAutomationPlugin
{
	string Name { get; }
	void Initialize( AutomationPluginContext context );
}

public sealed class AutomationPluginContext
{
	public required AutomationRegistry Registry { get; init; }
	public required AutomationOptions Options { get; init; }
	public required CancellationToken Shutdown { get; init; }
}

/// <summary>Loads <see cref="IAutomationPlugin"/>s from <c>HACKPDM_AUTOMATION_PLUGINS</c>.</summary>
public static class AutomationPluginLoader
{
	public const string PluginsVariable = "HACKPDM_AUTOMATION_PLUGINS";

	public static IReadOnlyList<IAutomationPlugin> LoadFromEnvironment( AutomationPluginContext context )
	{
		string? spec = Environment.GetEnvironmentVariable( PluginsVariable );
		if( string.IsNullOrWhiteSpace( spec ) )
			return [];

		List<IAutomationPlugin> loaded = [];
		foreach( string path in ResolveAssemblyPaths( spec ) )
			LoadAssemblyPlugins( path, context, loaded );
		return loaded;
	}

	private static IEnumerable<string> ResolveAssemblyPaths( string spec )
	{
		foreach( string part in spec.Split( Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries ) )
		{
			if( Directory.Exists( part ) )
			{
				foreach( string dll in Directory.EnumerateFiles( part, "*.dll" ) )
					yield return dll;
			}
			else if( File.Exists( part ) )
				yield return part;
			else
				HackLogger.Warn( "Automation", $"Automation plugin path '{part}' does not exist" );
		}
	}

	private static void LoadAssemblyPlugins( string path, AutomationPluginContext context, List<IAutomationPlugin> loaded )
	{
		try
		{
			Assembly assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath( Path.GetFullPath( path ) );
			IEnumerable<Type> pluginTypes = assembly.GetExportedTypes().Where(
				static t => typeof( IAutomationPlugin ).IsAssignableFrom( t )
					&& t is { IsAbstract: false, IsInterface: false } );
			foreach( Type type in pluginTypes )
			{
				if( Activator.CreateInstance( type ) is not IAutomationPlugin plugin )
					continue;
				plugin.Initialize( context );
				loaded.Add( plugin );
				HackLogger.Info( "Automation", $"Loaded automation plugin '{plugin.Name}' from {path}" );
				context.Registry.Events.Publish( "plugin.loaded", new { plugin.Name, path } );
			}
		}
		catch( Exception e ) when( e is BadImageFormatException or FileLoadException )
		{
		}
		catch( Exception e )
		{
			HackLogger.Error( "Automation", $"Could not load automation plugin from '{path}': {e.Message}", e );
		}
	}
}
