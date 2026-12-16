#if !WINDOWS
using System;

using HackPDM.Core.Configuration;
using HackPDM.Core.Pdm;

using Uno.UI.Hosting;

namespace HackPDM;

public sealed class Program
{
	[STAThread]
	public static void Main( string[] args )
	{
		if( !HackApp.TryEnsureSingleInstance() ) {
			string message = $"Another HackPDM instance is already running for data directory '{AppDataPaths.Data}'. Exiting.";
			HackLogger.Warn( "App", message );
			Console.Error.WriteLine( message );
			return;
		}

		try {
			ConfigureX11Renderer();
			UnoPlatformHostBuilder.Create()
				.App( () => new HackApp() )
				.UseX11()
				.UseLinuxFrameBuffer()
				.UseMacOS()
				.UseWin32()
				.Build()
				.Run();
		} catch( Exception ex ) {
			try {
				HackLogger.WriteCrashDump( "Program.Main", ex, ClientUpdate.CurrentText );
				HackLogger.Critical( "App", $"Unhandled exception in desktop host: {ex.Message}", ex );
			} catch { }
			try {
				AppComposition.DisposeLocalFilesIfCreated();
			} catch { }
			try {
				HackApp.ReleaseInstanceGuard();
			} catch { }
			Environment.Exit( 1 );
		} finally {
			try {
				HackApp.ReleaseInstanceGuard();
			} catch { }
		}
	}

	/// <summary>
	/// Selects the X11 renderer (default software to avoid GLXBadContext and Uno Vulkan resize crashes).
	/// Overridable via HACKPDM_X11_RENDERER=software|opengl|vulkan or legacy HACKPDM_X11_OPENGL=1.
	/// </summary>
	private static void ConfigureX11Renderer()
	{
		string renderer = Environment.GetEnvironmentVariable( "HACKPDM_X11_RENDERER" )?.Trim().ToLowerInvariant()
			?? ( Environment.GetEnvironmentVariable( "HACKPDM_X11_OPENGL" ) == "1" ? "opengl" : "software" );
		Uno.UI.FeatureConfiguration.Rendering.UseOpenGLOnX11 = renderer == "opengl";
		Uno.UI.FeatureConfiguration.Rendering.UseVulkanOnX11 = renderer == "vulkan";
	}
}
#endif