using System.Reflection;
using System.Runtime.Loader;

using HackPDM.Core.Configuration;

namespace HackPDM.Core.Automation;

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
