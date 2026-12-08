using System;

using HackPDM.Core.Configuration;

namespace HackPDM.FileManager;

/// <summary>Pure-C# clamping, splitter delta, and drop-zone mutation rules for the File Manager workspace layout.</summary>
internal static class LayoutRules
{
	public const double MinFoldersWidth = 190;
	public const double MaxFoldersWidth = 520;
	public const double MinDetailsHeight = 140;
	public const double MaxDetailsHeight = 520;
	public const double MinDetailsRightWidth = 260;
	public const double MaxDetailsRightWidth = 720;
	public const double MinPreviewBottomWidth = 180;
	public const double MaxPreviewBottomWidth = 560;
	public const double MinPreviewRightHeight = 150;
	public const double MaxPreviewRightHeight = 460;

	public static double ClampFoldersWidth( double width ) => ClampFinite( width, MinFoldersWidth, MaxFoldersWidth );
	public static double ClampDetailsHeight( double height ) => ClampFinite( height, MinDetailsHeight, MaxDetailsHeight );
	public static double ClampDetailsRightWidth( double width ) => ClampFinite( width, MinDetailsRightWidth, MaxDetailsRightWidth );
	public static double ClampPreviewBottomWidth( double size ) => ClampFinite( size, MinPreviewBottomWidth, MaxPreviewBottomWidth );
	public static double ClampPreviewRightHeight( double size ) => ClampFinite( size, MinPreviewRightHeight, MaxPreviewRightHeight );

	public static double ApplyFoldersSplitterDelta( WorkspaceLayoutSettings layout, double currentWidth, double delta )
	{
		ArgumentNullException.ThrowIfNull( layout );
		double sign = layout.FoldersDock == FolderDockSide.Left ? 1.0 : -1.0;
		return layout.FoldersPaneWidth = ApplyDelta( currentWidth, layout.FoldersPaneWidth, delta, sign, MinFoldersWidth, MaxFoldersWidth );
	}

	public static double ApplyInspectorSplitterDelta( WorkspaceLayoutSettings layout, double currentSize, double delta )
	{
		ArgumentNullException.ThrowIfNull( layout );
		return layout.DetailsDock == DetailsDockPosition.Bottom
			? layout.DetailsPaneHeight = ApplyDelta(
				currentSize, layout.DetailsPaneHeight, delta, -1.0, MinDetailsHeight, MaxDetailsHeight )
			: layout.DetailsRightWidth = ApplyDelta(
				currentSize, layout.DetailsRightWidth, delta, -1.0, MinDetailsRightWidth, MaxDetailsRightWidth );
	}

	public static double ApplyDetailsPreviewSplitterDelta( WorkspaceLayoutSettings layout, double currentSize, double delta )
	{
		ArgumentNullException.ThrowIfNull( layout );
		double sign = layout.PreviewPlacement == PreviewDockPlacement.BeforeDetails ? 1.0 : -1.0;
		(double min, double max) = layout.DetailsDock == DetailsDockPosition.Bottom
			? (MinPreviewBottomWidth, MaxPreviewBottomWidth)
			: (MinPreviewRightHeight, MaxPreviewRightHeight);
		return layout.PreviewPaneSize = ApplyDelta( currentSize, layout.PreviewPaneSize, delta, sign, min, max );
	}

	public static bool ApplyPaneDrop( WorkspaceLayoutSettings layout, string? paneTag, string? zone )
	{
		ArgumentNullException.ThrowIfNull( layout );
		switch( (paneTag, zone) )
		{
			case ("Folders", nameof( FolderDockSide.Left )):
				layout.FoldersDock = FolderDockSide.Left;
				return true;
			case ("Folders", nameof( FolderDockSide.Right )):
				layout.FoldersDock = FolderDockSide.Right;
				return true;
			case ("Details", nameof( DetailsDockPosition.Right )):
				layout.DetailsDock = DetailsDockPosition.Right;
				return true;
			case ("Details", nameof( DetailsDockPosition.Bottom )):
				layout.DetailsDock = DetailsDockPosition.Bottom;
				return true;
			case ("Preview", "SwapPreview"):
				layout.PreviewPlacement = layout.PreviewPlacement == PreviewDockPlacement.AfterDetails
					? PreviewDockPlacement.BeforeDetails
					: PreviewDockPlacement.AfterDetails;
				return true;
			default:
				return false;
		}
	}

	private static double ApplyDelta( double current, double fallback, double delta, double sign, double min, double max )
	{
		double baseValue = double.IsFinite( current ) ? current : fallback;
		return ClampFinite( double.IsFinite( delta ) ? baseValue + delta * sign : baseValue, min, max );
	}

	private static double ClampFinite( double value, double min, double max )
		=> double.IsFinite( value ) ? Math.Clamp( value, min, max ) : min;
}
