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

internal readonly record struct PipPresenterSpec(
	WindowKind Kind,
	bool IsAlwaysOnTop,
	bool IsResizable,
	bool IsMaximizable,
	bool IsMinimizable,
	bool HasBorder,
	bool HasTitleBar );

/// <summary>Pure WinUI-free window preset resolution, DPI scaling, work-area clamping, and bounds capture.</summary>
internal static class WindowPresetRules
{
	public static PipPresenterSpec PipPresenterPolicy { get; } = new(
		Kind: WindowKind.Overlapped,
		IsAlwaysOnTop: true,
		IsResizable: true,
		IsMaximizable: false,
		IsMinimizable: false,
		HasBorder: true,
		HasTitleBar: true );

	public static bool SupportsUnconstrainedPopups =>
#if WINDOWS
		true;
#else
		false;
#endif

	public static (int MinWidth, int MinHeight) MinimumDimensionsFor( string name )
		=> MinimumDimensionsFor( name, SupportsUnconstrainedPopups );

	public static (int MinWidth, int MinHeight) MinimumDimensionsFor( string name, bool supportsUnconstrainedPopups ) => name switch
	{
		WindowPresetKeys.MainWindow or WindowPresetKeys.HackFileManager or WindowPresetKeys.DependencyGraph => ( 760, 520 ),
		WindowPresetKeys.ProfileManager or WindowPresetKeys.ConfigSettings or WindowPresetKeys.NotLoggedIn
			or WindowPresetKeys.AppSettings or WindowPresetKeys.ApplicationSettingsView
			or WindowPresetKeys.OdooFileTypeManagerView => ( 640, 440 ),
		WindowPresetKeys.StatusDialogView or WindowPresetKeys.SearchOdooView => ( 680, 440 ),
		WindowPresetKeys.StatusDialogViewMinimal => supportsUnconstrainedPopups ? ( 560, 140 ) : ( 560, 420 ),
		WindowPresetKeys.SearchOdooViewMinimal => ( 560, 220 ),
		WindowPresetKeys.MessageBox => ( 380, 200 ),
		WindowPresetKeys.PipWindow => ( 260, 200 ),
		_ => ( 480, 320 ),
	};

	public static ResolvedPresetSpec BuildPreset(
		string name, WindowConfigData? saved, WindowConfigData? fallback, bool supportsUnconstrainedPopups )
	{
		(int minW, int minH) = MinimumDimensionsFor( name, supportsUnconstrainedPopups );
		int defaultW = fallback?.PositionAndSize.z is > 0 ? fallback.PositionAndSize.z : 900;
		int defaultH = fallback?.PositionAndSize.w is > 0 ? fallback.PositionAndSize.w : 620;

		bool hasSavedSize = saved is { HasSavedSize: true }
			&& saved.PositionAndSize.z >= minW
			&& saved.PositionAndSize.w >= minH;
		bool hasSavedPos = saved is { HasSavedPosition: true };
		bool isPip = string.Equals( name, WindowPresetKeys.PipWindow, StringComparison.Ordinal );
		bool isMaximized = !isPip && ( ( hasSavedSize || hasSavedPos )
			? saved is { IsMaximized: true }
			: fallback is { IsMaximized: true } );
		string title = !string.IsNullOrWhiteSpace( saved?.Title ) ? saved.Title : fallback?.Title ?? "Window";
		WindowKind kind = isPip
			? PipPresenterPolicy.Kind
			: saved?.WindowKind ?? fallback?.WindowKind ?? WindowKind.Overlapped;

		return new ResolvedPresetSpec(
			Title: title,
			Width: hasSavedSize ? saved!.PositionAndSize.z : defaultW,
			Height: hasSavedSize ? saved!.PositionAndSize.w : defaultH,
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
		if( dipW < minW || dipH < minH ) {
			updatedLastNormalBounds = false;
			return;
		}
		cfg.IsMaximized = false;

		bool isMain = string.Equals( presetKey, WindowPresetKeys.MainWindow, StringComparison.Ordinal );
		bool keepExistingSize = isMain ? !cfg.HasSavedSize : isProgrammaticSize;
		int keptW = keepExistingSize && cfg.PositionAndSize.z > 0 ? cfg.PositionAndSize.z : dipW;
		int keptH = keepExistingSize && cfg.PositionAndSize.w > 0 ? cfg.PositionAndSize.w : dipH;

		cfg.PositionAndSize = ( posX, posY, keptW, keptH );
		cfg.HasSavedPosition = true;
		if( !isMain && !isProgrammaticSize )
			cfg.HasSavedSize = true;
		updatedLastNormalBounds = true;
	}
}