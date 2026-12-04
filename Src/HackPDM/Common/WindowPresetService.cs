using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

using HackPDM.Core.Configuration;

using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace HackPDM.Common;

public sealed record WindowPreset(
	string Title,
	int Width,
	int Height,
	AppWindowPresenterKind Kind = AppWindowPresenterKind.Overlapped,
	int X = 0,
	int Y = 0,
	bool HasSavedPosition = false,
	bool HasSavedSize = false,
	bool IsMaximized = false,
	int MinWidth = 400,
	int MinHeight = 280 );

/// <summary>Resolves window presets, DPI scaling, work-area clamping, and applies sizing/switching to WinUI windows.</summary>
public static partial class WindowPresetService
{
	internal const string DefaultWindowPreset = "TemplateWindow";
	internal static readonly WindowSettingsData Defaults = new();

	public static WindowPreset Preset( string name )
	{
		WindowConfigData? saved = UIStorage.GlobalData.Win.PresetWindowConfig.GetValueOrDefault( name );
		WindowConfigData? fallback = Defaults.PresetWindowConfig.GetValueOrDefault( name );
		ResolvedPresetSpec spec = WindowPresetPolicy.BuildPreset( name, saved, fallback, OperatingSystem.IsWindows() );

		return new WindowPreset(
			Title: spec.Title,
			Width: spec.Width,
			Height: spec.Height,
			Kind: ToPresenterKind( spec.Kind ),
			X: spec.X,
			Y: spec.Y,
			HasSavedPosition: spec.HasSavedPosition,
			HasSavedSize: spec.HasSavedSize,
			IsMaximized: spec.IsMaximized,
			MinWidth: spec.MinWidth,
			MinHeight: spec.MinHeight );
	}

	internal static AppWindowPresenterKind ToPresenterKind( WindowKind kind ) => kind switch
	{
		WindowKind.CompactOverlay => AppWindowPresenterKind.CompactOverlay,
		WindowKind.FullScreen => AppWindowPresenterKind.FullScreen,
		WindowKind.Default => AppWindowPresenterKind.Default,
		_ => AppWindowPresenterKind.Overlapped,
	};

	internal static string PresetKeyFor( Page page ) => page switch
	{
		HackPDM.Status.StatusDialogView => WindowHelper.Presets.StatusDialogView,
		HackPDM.Search.SearchOdooView => WindowHelper.Presets.SearchOdooView,
		HackPDM.Settings.OdooFileTypeManagerView => WindowHelper.Presets.OdooFileTypeManagerView,
		HackPDM.Settings.ApplicationSettingsView => WindowHelper.Presets.AppSettings,
		HackPDM.FileManager.HackFileManagerView => WindowHelper.Presets.HackFileManager,
		HackPDM.Graph.DependencyGraphView => WindowHelper.Presets.DependencyGraph,
		HackPDM.Login.ProfileManagerView => WindowHelper.Presets.ProfileManager,
		HackPDM.Settings.ConfigurationView => WindowHelper.Presets.ConfigSettings,
		HackPDM.Shell.NotLoggedInView => WindowHelper.Presets.NotLoggedIn,
		HackPDM.Common.MessageBox => WindowHelper.Presets.MessageBox,
		_ => DefaultWindowPreset,
	};

#if WINDOWS
	[LibraryImport( "user32.dll" )]
	private static partial uint GetDpiForWindow( IntPtr hWnd );

	[LibraryImport( "user32.dll" )]
	private static partial uint GetDpiForSystem();
#endif

	internal static double GetDpiScale( Window window )
	{
#if WINDOWS
		try
		{
			IntPtr hwnd = window.IntPtrHandle;
			uint dpi = hwnd != IntPtr.Zero ? GetDpiForWindow( hwnd ) : 0;
			if( dpi == 0 )
				dpi = GetDpiForSystem();
			if( dpi > 0 )
				return Math.Clamp( dpi / 96.0, 1.0, 4.0 );
		}
		catch
		{
		}
#else
		_ = window;
#endif
		return 1.0;
	}

	internal static bool IsWindowMaximized( AppWindow appWindow )
	{
		try
		{
			return appWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized };
		}
		catch
		{
			return false;
		}
	}

	public static void ResizeWindow( Window window, int widthDip, int heightDip )
	{
		if( window.AppWindow is not { } appWindow )
			return;
		if( IsWindowMaximized( appWindow ) )
			return;

		int clampedDipW = Math.Max( 200, widthDip );
		int clampedDipH = Math.Max( 150, heightDip );

		double scale = GetDpiScale( window );
		int physW = WindowPresetPolicy.DipToPhysical( clampedDipW, scale );
		int physH = WindowPresetPolicy.DipToPhysical( clampedDipH, scale );
		var current = appWindow.Position;
		ResolvedWindowBounds bounds = FitToWorkArea(
			appWindow,
			current,
			current.X,
			current.Y,
			hasSavedPosition: false,
			physW,
			physH );

		int finalDipW = WindowPresetPolicy.PhysicalToDip( bounds.Width, scale );
		int finalDipH = WindowPresetPolicy.PhysicalToDip( bounds.Height, scale );
		WindowStateTracker.BeginProgrammaticChange( window, ( finalDipW, finalDipH ) );

		if( bounds.X != current.X || bounds.Y != current.Y )
			appWindow.Move( new Windows.Graphics.PointInt32 { X = bounds.X, Y = bounds.Y } );
		appWindow.Resize( new Windows.Graphics.SizeInt32 { Width = bounds.Width, Height = bounds.Height } );
		X11WindowInterop.TryResize( window, bounds.Width, bounds.Height );
	}

	/// <returns>Whether the window was asked to grow.</returns>
	public static bool EnsureMinimumSize( Window window, int minWidthDip, int minHeightDip )
	{
		if( window.AppWindow is not { } appWindow )
			return false;
		if( IsWindowMaximized( appWindow ) )
			return false;
		if( minWidthDip <= 0 && minHeightDip <= 0 )
			return false;

		double scale = GetDpiScale( window );
		var sizePx = X11WindowInterop.ClientSize( window, appWindow.Size );
		int currentDipW = sizePx.Width > 0 ? WindowPresetPolicy.PhysicalToDip( sizePx.Width, scale ) : 0;
		int currentDipH = sizePx.Height > 0 ? WindowPresetPolicy.PhysicalToDip( sizePx.Height, scale ) : 0;
		int targetW = minWidthDip > 0 ? Math.Max( currentDipW, minWidthDip ) : currentDipW;
		int targetH = minHeightDip > 0 ? Math.Max( currentDipH, minHeightDip ) : currentDipH;
		if( targetW <= currentDipW && targetH <= currentDipH )
			return false;
		ResizeWindow( window, targetW, targetH );
		return true;
	}

	/// <returns>The client size (physical pixels) the window was asked for, or null when it was left alone.</returns>
	public static Windows.Graphics.SizeInt32? ApplyPreset( Window window, WindowPreset preset, bool forceRestoreIfMaximized = false )
	{
		window.Title = preset.Title;
		if( window.AppWindow?.Presenter?.Kind != preset.Kind )
			window.SetWindowType( preset.Kind );
		if( window.AppWindow is not { } appWindow )
			return null;

		WindowStateTracker.BeginProgrammaticChange( window, ( preset.Width, preset.Height ) );

		if( appWindow.Presenter is OverlappedPresenter overlapped )
		{
			try
			{
				if( overlapped.State == OverlappedPresenterState.Maximized )
				{
					if( !forceRestoreIfMaximized )
						return null;
					overlapped.Restore();
				}
			}
			catch
			{
			}
		}

		double scale = GetDpiScale( window );
		int physW = WindowPresetPolicy.DipToPhysical( preset.Width, scale );
		int physH = WindowPresetPolicy.DipToPhysical( preset.Height, scale );
		var current = appWindow.Position;
		ResolvedWindowBounds bounds = FitToWorkArea(
			appWindow,
			current,
			preset.X,
			preset.Y,
			preset.HasSavedPosition,
			physW,
			physH );

		int finalDipW = WindowPresetPolicy.PhysicalToDip( bounds.Width, scale );
		int finalDipH = WindowPresetPolicy.PhysicalToDip( bounds.Height, scale );
		WindowStateTracker.BeginProgrammaticChange( window, ( finalDipW, finalDipH ) );

		if( preset.IsMaximized && appWindow.Presenter is OverlappedPresenter { IsMaximizable: true } maxPresenter )
		{
			try
			{
				if( maxPresenter.State != OverlappedPresenterState.Maximized )
					maxPresenter.Maximize();
				return new Windows.Graphics.SizeInt32 { Width = bounds.Width, Height = bounds.Height };
			}
			catch { }
		}

		if( bounds.X != current.X || bounds.Y != current.Y )
			appWindow.Move( new Windows.Graphics.PointInt32 { X = bounds.X, Y = bounds.Y } );
		appWindow.Resize( new Windows.Graphics.SizeInt32 { Width = bounds.Width, Height = bounds.Height } );
		X11WindowInterop.TryResize( window, bounds.Width, bounds.Height );

		return new Windows.Graphics.SizeInt32 { Width = bounds.Width, Height = bounds.Height };
	}

	public static WindowPreset ApplyMainWindowStartupState( Window window, string initialPagePresetKey )
	{
		WindowPreset preset = Preset( initialPagePresetKey );
		WindowStateTracker.TrackWindow( window, initialPagePresetKey );
		ApplyPreset( window, preset );
		return preset;
	}

	public static void FinishActivation( Window window, WindowPreset preset )
	{
		if( window.AppWindow is not { } appWindow )
			return;

		if( !preset.IsMaximized )
		{
			double scale = GetDpiScale( window );
			int physW = WindowPresetPolicy.DipToPhysical( preset.Width, scale );
			int physH = WindowPresetPolicy.DipToPhysical( preset.Height, scale );
			var current = appWindow.Position;
			ResolvedWindowBounds bounds = FitToWorkArea(
				appWindow,
				current,
				preset.X,
				preset.Y,
				preset.HasSavedPosition,
				physW,
				physH );

			int finalDipW = WindowPresetPolicy.PhysicalToDip( bounds.Width, scale );
			int finalDipH = WindowPresetPolicy.PhysicalToDip( bounds.Height, scale );
			WindowStateTracker.BeginProgrammaticChange( window, ( finalDipW, finalDipH ) );

			var actualSize = X11WindowInterop.ClientSize( window, appWindow.Size );
			if( actualSize.Width != bounds.Width || actualSize.Height != bounds.Height )
				X11WindowInterop.TryResize( window, bounds.Width, bounds.Height );
			return;
		}

		WindowStateTracker.BeginProgrammaticChange( window, ( preset.Width, preset.Height ) );
		if( appWindow.Presenter is OverlappedPresenter { IsMaximizable: true } maxPresenter )
		{
			try
			{
				if( maxPresenter.State != OverlappedPresenterState.Maximized )
					maxPresenter.Maximize();
			}
			catch
			{
			}
		}
	}

	public static bool SwitchMainWindowPage( Window window, string pagePresetKey, int minWidthDip = 0, int minHeightDip = 0 )
	{
		WindowPreset pagePreset = Preset( pagePresetKey );
		window.Title = pagePreset.Title;
		if( window.AppWindow is not { } appWindow )
			return false;

		bool sizeChanging = false;
		string? currentKey = WindowStateTracker.GetPresetKey( window );
		bool samePage = string.Equals( currentKey, pagePresetKey, StringComparison.Ordinal );
		if( !samePage )
		{
			WindowStateTracker.RetargetTrackedWindow( window, pagePresetKey );
			UIStorage.SaveSafe();
			pagePreset = Preset( pagePresetKey );

			bool maximizedNow = IsWindowMaximized( appWindow );
			if( !( maximizedNow && pagePreset.IsMaximized ) )
			{
				var before = X11WindowInterop.ClientSize( window, appWindow.Size );
				WindowPreset target = pagePreset with { HasSavedPosition = false };
				var requested = ApplyPreset( window, target, forceRestoreIfMaximized: true );
				FinishActivation( window, target );
				sizeChanging = maximizedNow || target.IsMaximized
					|| requested is { } r && ( r.Width != before.Width || r.Height != before.Height );
			}
		}

		if( IsWindowMaximized( appWindow ) )
			return sizeChanging;
		int reqMinW = Math.Max( pagePreset.MinWidth, minWidthDip );
		int reqMinH = Math.Max( pagePreset.MinHeight, minHeightDip );
		return EnsureMinimumSize( window, reqMinW, reqMinH ) || sizeChanging;
	}

	private static ResolvedWindowBounds FitToWorkArea(
		AppWindow appWindow,
		Windows.Graphics.PointInt32 current,
		int desiredX,
		int desiredY,
		bool hasSavedPosition,
		int physicalWidth,
		int physicalHeight )
	{
		int workX = 0;
		int workY = 0;
		int workW = 0;
		int workH = 0;
		try
		{
#if WINDOWS
			DisplayArea? area = hasSavedPosition
				? DisplayArea.GetFromRect( new Windows.Graphics.RectInt32( desiredX, desiredY, Math.Max( 200, physicalWidth ), Math.Max( 150, physicalHeight ) ), DisplayAreaFallback.Primary )
				: DisplayArea.GetFromWindowId( appWindow.Id, DisplayAreaFallback.Primary );
			if( area is { WorkArea: { Width: > 0, Height: > 0 } work } )
			{
				workX = work.X;
				workY = work.Y;
				workW = work.Width;
				workH = work.Height;
			}
#else
			_ = appWindow;
			if( X11WindowInterop.TryGetScreenSize( out int screenW, out int screenH ) )
			{
				workW = screenW;
				workH = screenH;
			}
#endif
		}
		catch
		{
		}
		return WindowPresetPolicy.ClampToWorkArea(
			current.X,
			current.Y,
			desiredX,
			desiredY,
			hasSavedPosition,
			physicalWidth,
			physicalHeight,
			workX,
			workY,
			workW,
			workH );
	}
}
