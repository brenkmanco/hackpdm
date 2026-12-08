using System;

using HackPDM.Core.Configuration;

namespace HackPDM.Windowing;

internal readonly record struct ResolvedWindowBounds( int X, int Y, int Width, int Height );

internal readonly record struct ResolvedPresetSpec(
	string Title,
	int Width,
	int Height,
	WindowKind Kind,
	int X,
	int Y,
	bool HasSavedPosition,
	bool HasSavedSize,
	bool IsMaximized,
	int MinWidth,
	int MinHeight );

/// <summary>Pure WinUI-free window preset resolution, DPI conversion, work-area clamping, and bounds capture rules.</summary>
internal static class WindowPresetRules
{
	public static (int MinWidth, int MinHeight) MinimumDimensionsFor( string name )
		=> MinimumDimensionsFor( name, OperatingSystem.IsWindows() );

	public static (int MinWidth, int MinHeight) MinimumDimensionsFor( string name, bool isWindows ) => name switch
	{
		WindowPresetKeys.MainWindow
			or WindowPresetKeys.HackFileManager
			or WindowPresetKeys.DependencyGraph => ( 760, 520 ),
		WindowPresetKeys.ProfileManager
			or WindowPresetKeys.ConfigSettings
			or WindowPresetKeys.NotLoggedIn
			or WindowPresetKeys.AppSettings
			or WindowPresetKeys.ApplicationSettingsView
			or WindowPresetKeys.OdooFileTypeManagerView => ( 640, 440 ),
		WindowPresetKeys.StatusDialogView
			or WindowPresetKeys.SearchOdooView => ( 680, 440 ),
		WindowPresetKeys.StatusDialogViewMinimal => isWindows ? ( 560, 140 ) : ( 560, 320 ),
		WindowPresetKeys.SearchOdooViewMinimal => ( 560, 220 ),
		WindowPresetKeys.MessageBox => ( 380, 200 ),
		WindowPresetKeys.PipWindow => ( 260, 200 ),
		_ => ( 480, 320 ),
	};

	public static ResolvedPresetSpec BuildPreset( string name, WindowConfigData? saved, WindowConfigData? fallback, bool isWindows )
	{
		(int minW, int minH) = MinimumDimensionsFor( name, isWindows );
		int defaultW = fallback?.PositionAndSize.z is > 0 ? fallback.PositionAndSize.z : 900;
		int defaultH = fallback?.PositionAndSize.w is > 0 ? fallback.PositionAndSize.w : 620;

		bool savedSizeValid = saved is not null && saved.PositionAndSize.z >= minW && saved.PositionAndSize.w >= minH;
		bool hasSavedSize = saved is { HasSavedSize: true } && savedSizeValid;
		bool hasSavedPos = saved is { HasSavedPosition: true };
		bool userSet = hasSavedSize || hasSavedPos;
		int width = hasSavedSize ? saved!.PositionAndSize.z : defaultW;
		int height = hasSavedSize ? saved!.PositionAndSize.w : defaultH;
		bool isMaximized = userSet ? saved is { IsMaximized: true } : fallback is { IsMaximized: true };
		string title = !string.IsNullOrWhiteSpace( saved?.Title )
			? saved.Title
			: ( fallback?.Title ?? "Window" );
		WindowKind kind = saved?.WindowKind ?? fallback?.WindowKind ?? WindowKind.Overlapped;

		return new ResolvedPresetSpec(
			Title: title,
			Width: width,
			Height: height,
			Kind: kind,
			X: hasSavedPos ? saved!.PositionAndSize.x : 0,
			Y: hasSavedPos ? saved!.PositionAndSize.y : 0,
			HasSavedPosition: hasSavedPos,
			HasSavedSize: hasSavedSize,
			IsMaximized: isMaximized,
			MinWidth: minW,
			MinHeight: minH );
	}

	public static int DipToPhysical( int dip, double scale )
		=> (int)Math.Round( Math.Max( 1, dip ) * Math.Max( 1.0, scale ) );

	public static int PhysicalToDip( int px, double scale )
		=> scale > 0 ? (int)Math.Round( px / scale ) : px;

	public static ResolvedWindowBounds ClampToWorkArea(
		int currentX,
		int currentY,
		int desiredX,
		int desiredY,
		bool hasSavedPosition,
		int physicalWidth,
		int physicalHeight,
		int workX,
		int workY,
		int workWidth,
		int workHeight )
	{
		int targetX = hasSavedPosition ? desiredX : currentX;
		int targetY = hasSavedPosition ? desiredY : currentY;
		int targetW = Math.Max( 200, physicalWidth );
		int targetH = Math.Max( 150, physicalHeight );

		if( workWidth > 0 && workHeight > 0 )
		{
			targetW = Math.Min( targetW, workWidth );
			targetH = Math.Min( targetH, workHeight );
			targetX = Math.Clamp( targetX, workX, workX + Math.Max( 0, workWidth - targetW ) );
			targetY = Math.Clamp( targetY, workY, workY + Math.Max( 0, workHeight - targetH ) );
		}

		return new ResolvedWindowBounds( targetX, targetY, targetW, targetH );
	}

	public static bool MatchesProgrammaticSize( (int Width, int Height)? programmaticDipSize, int dipW, int dipH )
		=> programmaticDipSize is { } target
			&& Math.Abs( dipW - target.Width ) <= 2
			&& Math.Abs( dipH - target.Height ) <= 2;

	public static void ApplyCapturedBounds(
		WindowConfigData cfg,
		string presetKey,
		int posX,
		int posY,
		int dipW,
		int dipH,
		int minW,
		int minH,
		bool isProgrammaticSize,
		out bool updatedLastNormalBounds )
	{
		cfg.IsMaximized = false;
		if( dipW < minW || dipH < minH )
		{
			updatedLastNormalBounds = false;
			return;
		}

		bool isMain = string.Equals( presetKey, WindowPresetKeys.MainWindow, StringComparison.Ordinal );
		if( isMain )
		{
			int keptW = cfg.HasSavedSize ? dipW : ( cfg.PositionAndSize.z > 0 ? cfg.PositionAndSize.z : dipW );
			int keptH = cfg.HasSavedSize ? dipH : ( cfg.PositionAndSize.w > 0 ? cfg.PositionAndSize.w : dipH );
			cfg.PositionAndSize = ( posX, posY, keptW, keptH );
			cfg.HasSavedPosition = true;
			updatedLastNormalBounds = true;
			return;
		}

		if( isProgrammaticSize )
		{
			int keptW = cfg.PositionAndSize.z > 0 ? cfg.PositionAndSize.z : dipW;
			int keptH = cfg.PositionAndSize.w > 0 ? cfg.PositionAndSize.w : dipH;
			cfg.PositionAndSize = ( posX, posY, keptW, keptH );
			cfg.HasSavedPosition = true;
		}
		else
		{
			cfg.PositionAndSize = ( posX, posY, dipW, dipH );
			cfg.HasSavedPosition = true;
			cfg.HasSavedSize = true;
		}

		updatedLastNormalBounds = true;
	}
}
