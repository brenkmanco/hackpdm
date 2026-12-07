using System;

using HackPDM.Core.Configuration;

namespace HackPDM.FileManager;

/// <summary>
/// Pure-C# clamping, splitter delta, and drop-zone mutation policy for the File Manager workspace layout.
/// </summary>
internal static class WorkspaceLayoutPolicy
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

	private static double ClampFinite( double value, double min, double max )
		=> double.IsFinite( value ) ? Math.Clamp( value, min, max ) : min;

	public static double ClampFoldersWidth( double width ) => ClampFinite( width, MinFoldersWidth, MaxFoldersWidth );
	public static double ClampDetailsHeight( double height ) => ClampFinite( height, MinDetailsHeight, MaxDetailsHeight );
	public static double ClampDetailsRightWidth( double width ) => ClampFinite( width, MinDetailsRightWidth, MaxDetailsRightWidth );
	public static double ClampPreviewBottomWidth( double size ) => ClampFinite( size, MinPreviewBottomWidth, MaxPreviewBottomWidth );
	public static double ClampPreviewRightHeight( double size ) => ClampFinite( size, MinPreviewRightHeight, MaxPreviewRightHeight );

	public static double ApplyFoldersSplitterDelta( WorkspaceLayoutSettings layout, double currentWidth, double delta )
	{
		ArgumentNullException.ThrowIfNull( layout );
		double sign = layout.FoldersDock == FolderDockSide.Left ? 1.0 : -1.0;
		double baseWidth = double.IsFinite( currentWidth ) ? currentWidth : layout.FoldersPaneWidth;
		double next = ClampFoldersWidth( double.IsFinite( delta ) ? baseWidth + delta * sign : baseWidth );
		layout.FoldersPaneWidth = next;
		return next;
	}

	public static double ApplyInspectorSplitterDelta( WorkspaceLayoutSettings layout, double currentSize, double delta )
	{
		ArgumentNullException.ThrowIfNull( layout );
		if( layout.DetailsDock == DetailsDockPosition.Bottom )
		{
			double baseHeight = double.IsFinite( currentSize ) ? currentSize : layout.DetailsPaneHeight;
			double next = ClampDetailsHeight( double.IsFinite( delta ) ? baseHeight - delta : baseHeight );
			layout.DetailsPaneHeight = next;
			return next;
		}
		double baseRightWidth = double.IsFinite( currentSize ) ? currentSize : layout.DetailsRightWidth;
		double nextRight = ClampDetailsRightWidth( double.IsFinite( delta ) ? baseRightWidth - delta : baseRightWidth );
		layout.DetailsRightWidth = nextRight;
		return nextRight;
	}

	public static double ApplyDetailsPreviewSplitterDelta( WorkspaceLayoutSettings layout, double currentSize, double delta )
	{
		ArgumentNullException.ThrowIfNull( layout );
		double sign = layout.PreviewPlacement == PreviewDockPlacement.BeforeDetails ? 1.0 : -1.0;
		double baseSize = double.IsFinite( currentSize ) ? currentSize : layout.PreviewPaneSize;
		double effective = double.IsFinite( delta ) ? baseSize + delta * sign : baseSize;
		double next = layout.DetailsDock == DetailsDockPosition.Bottom
			? ClampPreviewBottomWidth( effective )
			: ClampPreviewRightHeight( effective );
		layout.PreviewPaneSize = next;
		return next;
	}

	public static bool ApplyPaneDrop( WorkspaceLayoutSettings layout, string? paneTag, string? zone )
	{
		ArgumentNullException.ThrowIfNull( layout );
		if( paneTag == "Folders" && zone is nameof( FolderDockSide.Left ) or nameof( FolderDockSide.Right ) )
		{
			layout.FoldersDock = zone == nameof( FolderDockSide.Left ) ? FolderDockSide.Left : FolderDockSide.Right;
			return true;
		}
		if( paneTag == "Details" && zone is nameof( DetailsDockPosition.Right ) or nameof( DetailsDockPosition.Bottom ) )
		{
			layout.DetailsDock = zone == nameof( DetailsDockPosition.Right ) ? DetailsDockPosition.Right : DetailsDockPosition.Bottom;
			return true;
		}
		if( paneTag == "Preview" && zone == "SwapPreview" )
		{
			layout.PreviewPlacement = layout.PreviewPlacement == PreviewDockPlacement.AfterDetails
				? PreviewDockPlacement.BeforeDetails
				: PreviewDockPlacement.AfterDetails;
			return true;
		}
		return false;
	}
}
