#if !WINDOWS
using System;
using HackPDM.Core.Configuration;
using HackPDM.Core.Pdm;
using Uno.UI.Hosting;

namespace HackPDM;

public sealed class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        try
        {
            // On X11, OpenGL (GLX) can kill the app outright with "GLXBadContext" (X_GLXMakeCurrent), seen with NVIDIA
            // drivers. Render with Vulkan instead; Uno falls back to software rendering where Vulkan isn't available.
            // HACKPDM_X11_OPENGL=1 brings back OpenGL.
            if (Environment.GetEnvironmentVariable("HACKPDM_X11_OPENGL") != "1")
            {
                Uno.UI.FeatureConfiguration.Rendering.UseOpenGLOnX11 = false;
                Uno.UI.FeatureConfiguration.Rendering.UseVulkanOnX11 = true;
            }

            var host = UnoPlatformHostBuilder.Create()
                .App(() => new HackApp())
                .UseX11()
                .UseLinuxFrameBuffer()
                .UseMacOS()
                .UseWin32()
                .Build();

            host.Run();
        }
        catch (Exception ex)
        {
            try
            {
                HackLogger.WriteCrashDump("Program.Main", ex, ClientUpdate.CurrentText);
                HackLogger.Critical("App", $"Unhandled exception in desktop host: {ex.Message}", ex);
            }
            catch { }

            try { AppComposition.DisposeLocalFilesIfCreated(); } catch { }
            Environment.Exit(1);
        }
    }
}
#endif
