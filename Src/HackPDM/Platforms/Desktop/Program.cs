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
            ConfigureX11Renderer();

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

    /// <summary>
    /// Picks the X11 renderer. Software rendering is the default because both GPU paths can kill the process:
    /// <list type="bullet">
    /// <item>OpenGL (GLX) can abort with "GLXBadContext" (X_GLXMakeCurrent), seen with NVIDIA drivers.</item>
    /// <item>Vulkan segfaults in Uno 6.7 (audit S1-01): on every window resize <c>VulkanContext.InvalidateCachedSurface</c>
    /// drops the cached SKSurface without disposing it, the render image behind it is freed, and the GC finalizer
    /// later disposes the surface against freed GPU memory. Opening a message box (a new, resized window) was enough.</item>
    /// </list>
    /// HACKPDM_X11_RENDERER = software | opengl | vulkan overrides it; HACKPDM_X11_OPENGL=1 (older switch) selects OpenGL.
    /// </summary>
    private static void ConfigureX11Renderer()
    {
        string renderer = Environment.GetEnvironmentVariable("HACKPDM_X11_RENDERER")?.Trim().ToLowerInvariant()
            ?? (Environment.GetEnvironmentVariable("HACKPDM_X11_OPENGL") == "1" ? "opengl" : "software");
        switch (renderer)
        {
            case "opengl":
                Uno.UI.FeatureConfiguration.Rendering.UseOpenGLOnX11 = true;
                Uno.UI.FeatureConfiguration.Rendering.UseVulkanOnX11 = false;
                break;
            case "vulkan":
                Uno.UI.FeatureConfiguration.Rendering.UseOpenGLOnX11 = false;
                Uno.UI.FeatureConfiguration.Rendering.UseVulkanOnX11 = true;
                break;
            default:
                Uno.UI.FeatureConfiguration.Rendering.UseOpenGLOnX11 = false;
                Uno.UI.FeatureConfiguration.Rendering.UseVulkanOnX11 = false;
                break;
        }
    }
}
#endif
