using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;
using HackPDM.Core.Pdm;

using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace HackPDM.Common;

/// <summary>Facade preserving window creation, preset, tracking, and WinUI extension APIs over <see cref="WindowPresetService"/>, <see cref="WindowStateTracker"/>, and <see cref="X11WindowInterop"/>.</summary>
public static partial class WindowHelper
{
	public static class Presets
	{
		public const string MainWindow = WindowPresetKeys.MainWindow;
		public const string ProfileManager = nameof( NavigatePageMenu.ProfileManager );
		public const string HackFileManager = nameof( NavigatePageMenu.HackFileManager );
		public const string DependencyGraph = nameof( NavigatePageMenu.DependencyGraph );
		public const string ConfigSettings = "ConfigSettings";
		public const string AppSettings = "AppSettings";
		public const string NotLoggedIn = "NotLoggedIn";
		public const string MessageBox = nameof( HackPDM.Common.MessageBox );
		public const string StatusDialogView = nameof( HackPDM.Status.StatusDialogView );
		public const string StatusDialogViewMinimal = WindowPresetKeys.StatusDialogViewMinimal;
		public const string SearchOdooView = nameof( HackPDM.Search.SearchOdooView );
		public const string SearchOdooViewMinimal = WindowPresetKeys.SearchOdooViewMinimal;
		public const string OdooFileTypeManagerView = nameof( HackPDM.Settings.OdooFileTypeManagerView );
		public const string PipWindow = WindowPresetKeys.PipWindow;
	}

	private static readonly ConditionalWeakTable<Page, Window> PageWindows = new();
	private static readonly string? AppIconPath = ResolveAppIconPath();

	private static string? ResolveAppIconPath()
	{
		string iconPath = Path.Combine( AppContext.BaseDirectory, "Assets", "hackpdm-icon.ico" );
		return File.Exists( iconPath ) ? iconPath : null;
	}

	public static WindowPreset Preset( string name )
		=> WindowPresetService.Preset( name );

	public static Window? WindowOf( Page page )
		=> PageWindows.TryGetValue( page, out Window? window ) ? window : null;

	public static void RegisterPageWindow( Page page, Window window ) => PageWindows.AddOrUpdate( page, window );

	public static void UnregisterPageWindow( Page page ) => PageWindows.Remove( page );

	/// <summary>Applies the bundled HackPDM icon to the window titlebar and taskbar when supported.</summary>
	public static void ApplyAppIcon( Window window )
	{
		if( AppIconPath is null )
			return;
		try
		{
			window.AppWindow?.SetIcon( AppIconPath );
		}
		catch
		{
		}
	}

	public static void ResizeWindow( Window window, int widthDip, int heightDip )
		=> WindowPresetService.ResizeWindow( window, widthDip, heightDip );

	/// <returns>Whether the window was asked to grow.</returns>
	public static bool EnsureMinimumSize( Window window, int minWidthDip, int minHeightDip )
		=> WindowPresetService.EnsureMinimumSize( window, minWidthDip, minHeightDip );

	public static T CreateWindow<T>( string? presetName = null, bool activated = true, bool withFrame = true, bool persistBounds = true ) where T : Window, new()
	{
		string resolvedKey = presetName ?? WindowPresetService.DefaultWindowPreset;
		T window = new();
		ApplyAppIcon( window );
		X11WindowInterop.KeepRenderChildInSync( window );
		if( withFrame )
			window.Content = new Frame();
		WindowPreset preset = Preset( resolvedKey );
		if( persistBounds )
			TrackWindow( window, resolvedKey );
		ApplyPreset( window, preset );
		AppComposition.Theme.Attach( window );
		if( activated )
		{
			window.Activate();
			FinishActivation( window, preset );
		}
		Automation.AutomationWindows.Track( window );
		return window;
	}

	public static void CreateWindowAndPage<T>( out T page, out Window window, bool activated = true, string? presetName = null, bool persistBounds = true ) where T : Page, new()
	{
		page = new T();
		window = CreateWindowForExistingPage( page, activated, presetName, persistBounds );
	}

	public static async Task<(T Page, Window Window)> CreateWindowAndPageAsync<T>( string? presetName = null, bool persistBounds = true, CancellationToken ct = default ) where T : Page, new()
	{
		T page = new();
		await UiDispatcher.YieldSliceAsync( ct );

		string resolvedKey = presetName ?? WindowPresetService.PresetKeyFor( page );
		Window window = new();
		ApplyAppIcon( window );
		X11WindowInterop.KeepRenderChildInSync( window );
		window.Content = new Frame();
		WindowPreset preset = Preset( resolvedKey );
		if( persistBounds )
			TrackWindow( window, resolvedKey );
		ApplyPreset( window, preset );
		AppComposition.Theme.Attach( window );

		await UiDispatcher.YieldSliceAsync( ct );
		if( window.Content is Frame frame )
			frame.Content = page;
		PageWindows.AddOrUpdate( page, window );
		Automation.AutomationWindows.Track( window );

		await UiDispatcher.YieldSliceAsync( ct );
		window.Activate();
		await UiDispatcher.YieldSliceAsync( ct );
		FinishActivation( window, preset );
		return (page, window);
	}

	public static Window CreateWindowForExistingPage( Page page, bool activated = true, string? presetName = null, bool persistBounds = true )
	{
		string resolvedKey = presetName ?? WindowPresetService.PresetKeyFor( page );
		Window window = new();
		ApplyAppIcon( window );
		X11WindowInterop.KeepRenderChildInSync( window );
		window.Content = new Frame { Content = page };
		WindowPreset preset = Preset( resolvedKey );
		if( persistBounds )
			TrackWindow( window, resolvedKey );
		ApplyPreset( window, preset );
		AppComposition.Theme.Attach( window );
		if( activated )
		{
			window.Activate();
			FinishActivation( window, preset );
		}
		PageWindows.AddOrUpdate( page, window );
		Automation.AutomationWindows.Track( window );
		return window;
	}

	/// <returns>The client size (physical pixels) the window was asked for, or null when it was left alone.</returns>
	public static Windows.Graphics.SizeInt32? ApplyPreset( Window window, WindowPreset preset, bool forceRestoreIfMaximized = false )
		=> WindowPresetService.ApplyPreset( window, preset, forceRestoreIfMaximized );

	public static WindowPreset ApplyMainWindowStartupState( Window window, string initialPagePresetKey )
		=> WindowPresetService.ApplyMainWindowStartupState( window, initialPagePresetKey );

	public static void FinishActivation( Window window, WindowPreset preset )
		=> WindowPresetService.FinishActivation( window, preset );

	public static bool SwitchMainWindowPage( Window window, string pagePresetKey, int minWidthDip = 0, int minHeightDip = 0 )
		=> WindowPresetService.SwitchMainWindowPage( window, pagePresetKey, minWidthDip, minHeightDip );

	public static void TrackWindow( Window window, string presetKey )
		=> WindowStateTracker.TrackWindow( window, presetKey );

	public static void RetargetTrackedWindow( Window window, string newPresetKey )
		=> WindowStateTracker.RetargetTrackedWindow( window, newPresetKey );

	public static void CaptureAllTrackedWindows()
		=> WindowStateTracker.CaptureAllTrackedLayouts();

	public static Task FlushAllTrackedWindowsAsync( CancellationToken ct = default )
		=> WindowStateTracker.FlushAllTrackedLayoutsAsync( ct );
}

public static class WindowExtensions
{
	extension( Window window )
	{
		public bool SetWindowType( AppWindowPresenterKind kind )
		{
			try
			{
				window.AppWindow.SetPresenter( kind );
				return true;
			}
			catch
			{
				return false;
			}
		}

#if WINDOWS
		public IntPtr IntPtrHandle => WinRT.Interop.WindowNative.GetWindowHandle( window );
#else
		public IntPtr IntPtrHandle => IntPtr.Zero;
#endif
	}

	extension<T>( T page ) where T : Page
	{
		public Window? Window => WindowHelper.WindowOf( page );
	}

	public static void SetGrid( this FrameworkElement element, int row, int column, int rowspan = 1, int columnspan = 1 )
	{
		Grid.SetRow( element, row );
		Grid.SetColumn( element, column );
		Grid.SetRowSpan( element, rowspan );
		Grid.SetColumnSpan( element, columnspan );
	}
}
