using System;

using HackPDM.Common;
using HackPDM.Core.Configuration;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;

using Windows.Foundation;

namespace HackPDM.FileManager;

internal sealed class WorkspaceLayoutControls
{
	public required Grid WorkspaceGrid { get; init; }
	public required Border FoldersPaneCard { get; init; }
	public required PaneSplitter FoldersSplitter { get; init; }
	public required Border EntriesPaneCard { get; init; }
	public required PaneSplitter InspectorSplitter { get; init; }
	public required Grid DetailsAndPreviewHost { get; init; }
	public required Border DetailsPaneCard { get; init; }
	public required Border PreviewPaneCard { get; init; }
	public required PaneSplitter DetailsPreviewSplitter { get; init; }
	public required ToggleButton ToggleFolderPaneButton { get; init; }
	public required ToggleMenuFlyoutItem MenuShowFolders { get; init; }
	public required ToggleMenuFlyoutItem MenuShowDetails { get; init; }
	public required ToggleMenuFlyoutItem MenuShowPreview { get; init; }
	public required Grid DockDropOverlay { get; init; }
	public required Border ZoneLeft { get; init; }
	public required Border ZoneRight { get; init; }
	public required Border ZoneBottom { get; init; }
	public required Border ZoneSwapPreview { get; init; }
}

/// <summary>
/// Manages File Manager workspace pane layout, splitter dragging, and drag-to-dock overlay hit testing.
/// </summary>
internal sealed class WorkspaceLayoutManager( WorkspaceLayoutControls controls, Action? scheduleSave = null )
{
	private const double DropZoneActiveOpacity = 0.95;
	private const double DropZoneInactiveOpacity = 0.25;

	private ColumnDefinition? _foldersCol;
	private ColumnDefinition? _inspectorRightCol;
	private RowDefinition? _inspectorBottomRow;
	private ColumnDefinition? _previewBottomCol;
	private RowDefinition? _previewRightRow;

	private string? _draggingPaneTag;
	private bool _isDraggingGrip;
	private string? _activeDropZone;

	private static WorkspaceLayoutSettings LayoutSettings => UIStorage.WorkspaceLayout;

	public void ApplyWorkspaceLayout()
	{
		WorkspaceLayoutSettings layout = LayoutSettings;
		bool showFolders = layout.ShowFoldersPane;
		bool showDetails = layout.ShowDetailsPane;
		bool showPreview = layout.ShowPreviewPane;
		bool hasInspector = showDetails || showPreview;

		controls.ToggleFolderPaneButton.IsChecked = showFolders;
		controls.MenuShowFolders.IsChecked = showFolders;
		controls.MenuShowDetails.IsChecked = showDetails;
		controls.MenuShowPreview.IsChecked = showPreview;

		controls.FoldersPaneCard.Visibility = controls.FoldersSplitter.Visibility = showFolders.ToVisibility();
		controls.DetailsAndPreviewHost.Visibility = controls.InspectorSplitter.Visibility = hasInspector.ToVisibility();
		controls.DetailsPaneCard.Visibility = showDetails.ToVisibility();
		controls.PreviewPaneCard.Visibility = showPreview.ToVisibility();
		controls.DetailsPreviewSplitter.Visibility = ( showDetails && showPreview ).ToVisibility();

		controls.WorkspaceGrid.RowDefinitions.Clear();
		controls.WorkspaceGrid.ColumnDefinitions.Clear();
		_foldersCol = null;
		_inspectorRightCol = null;
		_inspectorBottomRow = null;

		ColumnDefinition AddCol( GridLength length )
		{
			ColumnDefinition def = new() { Width = length };
			controls.WorkspaceGrid.ColumnDefinitions.Add( def );
			return def;
		}
		RowDefinition AddRow( GridLength length )
		{
			RowDefinition def = new() { Height = length };
			controls.WorkspaceGrid.RowDefinitions.Add( def );
			return def;
		}

		bool bottomDock = layout.DetailsDock == DetailsDockPosition.Bottom;
		int rowSpan = bottomDock && hasInspector ? 3 : 1;
		int col = 0;

		AddRow( new GridLength( 1, GridUnitType.Star ) );
		if( bottomDock && hasInspector )
		{
			AddRow( GridLength.Auto );
			_inspectorBottomRow = AddRow( new GridLength( WorkspaceLayoutPolicy.ClampDetailsHeight( layout.DetailsPaneHeight ) ) );
		}

		if( showFolders && layout.FoldersDock == FolderDockSide.Left )
		{
			_foldersCol = AddCol( new GridLength( WorkspaceLayoutPolicy.ClampFoldersWidth( layout.FoldersPaneWidth ) ) );
			controls.FoldersPaneCard.SetGrid( 0, col++, rowSpan );
			AddCol( GridLength.Auto );
			controls.FoldersSplitter.SetGrid( 0, col++, rowSpan );
		}

		int mainCol = col++;
		AddCol( new GridLength( 1, GridUnitType.Star ) );
		controls.EntriesPaneCard.SetGrid( 0, mainCol );

		if( hasInspector )
		{
			if( bottomDock )
			{
				controls.InspectorSplitter.Orientation = Orientation.Horizontal;
				controls.InspectorSplitter.SetGrid( 1, mainCol );
				controls.DetailsAndPreviewHost.SetGrid( 2, mainCol );
			}
			else
			{
				AddCol( GridLength.Auto );
				controls.InspectorSplitter.Orientation = Orientation.Vertical;
				controls.InspectorSplitter.SetGrid( 0, col++ );
				_inspectorRightCol = AddCol( new GridLength( WorkspaceLayoutPolicy.ClampDetailsRightWidth( layout.DetailsRightWidth ) ) );
				controls.DetailsAndPreviewHost.SetGrid( 0, col++ );
			}
		}

		if( showFolders && layout.FoldersDock == FolderDockSide.Right )
		{
			AddCol( GridLength.Auto );
			controls.FoldersSplitter.SetGrid( 0, col++, rowSpan );
			_foldersCol = AddCol( new GridLength( WorkspaceLayoutPolicy.ClampFoldersWidth( layout.FoldersPaneWidth ) ) );
			controls.FoldersPaneCard.SetGrid( 0, col++, rowSpan );
		}

		ArrangeInspectorHost( layout, showDetails, showPreview );
	}

	private void ArrangeInspectorHost( WorkspaceLayoutSettings layout, bool showDetails, bool showPreview )
	{
		controls.DetailsAndPreviewHost.RowDefinitions.Clear();
		controls.DetailsAndPreviewHost.ColumnDefinitions.Clear();
		_previewBottomCol = null;
		_previewRightRow = null;

		if( !showDetails && !showPreview )
			return;

		bool bottomDock = layout.DetailsDock == DetailsDockPosition.Bottom;
		bool previewFirst = layout.PreviewPlacement == PreviewDockPlacement.BeforeDetails;
		controls.DetailsPreviewSplitter.Orientation = bottomDock ? Orientation.Vertical : Orientation.Horizontal;

		FrameworkElement first = previewFirst ? controls.PreviewPaneCard : controls.DetailsPaneCard;
		FrameworkElement second = previewFirst ? controls.DetailsPaneCard : controls.PreviewPaneCard;

		if( bottomDock )
		{
			controls.DetailsAndPreviewHost.RowDefinitions.Add( new RowDefinition { Height = new GridLength( 1, GridUnitType.Star ) } );
			if( showDetails && showPreview )
			{
				GridLength previewLen = new( WorkspaceLayoutPolicy.ClampPreviewBottomWidth( layout.PreviewPaneSize ) );
				GridLength starLen = new( 1, GridUnitType.Star );
				ColumnDefinition c0 = new() { Width = previewFirst ? previewLen : starLen };
				ColumnDefinition c2 = new() { Width = previewFirst ? starLen : previewLen };
				_previewBottomCol = previewFirst ? c0 : c2;
				controls.DetailsAndPreviewHost.ColumnDefinitions.Add( c0 );
				controls.DetailsAndPreviewHost.ColumnDefinitions.Add( new ColumnDefinition { Width = GridLength.Auto } );
				controls.DetailsAndPreviewHost.ColumnDefinitions.Add( c2 );
				first.SetGrid( 0, 0 );
				controls.DetailsPreviewSplitter.SetGrid( 0, 1 );
				second.SetGrid( 0, 2 );
			}
			else
			{
				controls.DetailsAndPreviewHost.ColumnDefinitions.Add( new ColumnDefinition { Width = new GridLength( 1, GridUnitType.Star ) } );
				( showDetails ? controls.DetailsPaneCard : controls.PreviewPaneCard ).SetGrid( 0, 0 );
			}
		}
		else
		{
			controls.DetailsAndPreviewHost.ColumnDefinitions.Add( new ColumnDefinition { Width = new GridLength( 1, GridUnitType.Star ) } );
			if( showDetails && showPreview )
			{
				GridLength previewLen = new( WorkspaceLayoutPolicy.ClampPreviewRightHeight( layout.PreviewPaneSize ) );
				GridLength starLen = new( 1, GridUnitType.Star );
				RowDefinition r0 = new() { Height = previewFirst ? previewLen : starLen };
				RowDefinition r2 = new() { Height = previewFirst ? starLen : previewLen };
				_previewRightRow = previewFirst ? r0 : r2;
				controls.DetailsAndPreviewHost.RowDefinitions.Add( r0 );
				controls.DetailsAndPreviewHost.RowDefinitions.Add( new RowDefinition { Height = GridLength.Auto } );
				controls.DetailsAndPreviewHost.RowDefinitions.Add( r2 );
				first.SetGrid( 0, 0 );
				controls.DetailsPreviewSplitter.SetGrid( 1, 0 );
				second.SetGrid( 2, 0 );
			}
			else
			{
				controls.DetailsAndPreviewHost.RowDefinitions.Add( new RowDefinition { Height = new GridLength( 1, GridUnitType.Star ) } );
				( showDetails ? controls.DetailsPaneCard : controls.PreviewPaneCard ).SetGrid( 0, 0 );
			}
		}
	}

	public void UpdateLayout( Action<WorkspaceLayoutSettings> mutate )
	{
		mutate( LayoutSettings );
		ApplyWorkspaceLayout();
		SaveLayout();
	}

	public void ApplyPresetForTest( WorkspaceLayoutPreset preset )
	{
		LayoutSettings.ApplyPreset( preset );
		ApplyWorkspaceLayout();
	}

	public void FoldersSplitter_DragDelta( double delta )
	{
		if( _foldersCol is null )
			return;
		double next = WorkspaceLayoutPolicy.ApplyFoldersSplitterDelta( LayoutSettings, _foldersCol.Width.Value, delta );
		_foldersCol.Width = new GridLength( next );
	}

	public void InspectorSplitter_DragDelta( double delta )
	{
		if( LayoutSettings.DetailsDock == DetailsDockPosition.Bottom && _inspectorBottomRow is not null )
		{
			double next = WorkspaceLayoutPolicy.ApplyInspectorSplitterDelta( LayoutSettings, _inspectorBottomRow.Height.Value, delta );
			_inspectorBottomRow.Height = new GridLength( next );
		}
		else if( LayoutSettings.DetailsDock == DetailsDockPosition.Right && _inspectorRightCol is not null )
		{
			double next = WorkspaceLayoutPolicy.ApplyInspectorSplitterDelta( LayoutSettings, _inspectorRightCol.Width.Value, delta );
			_inspectorRightCol.Width = new GridLength( next );
		}
	}

	public void DetailsPreviewSplitter_DragDelta( double delta )
	{
		if( LayoutSettings.DetailsDock == DetailsDockPosition.Bottom && _previewBottomCol is not null )
		{
			double next = WorkspaceLayoutPolicy.ApplyDetailsPreviewSplitterDelta( LayoutSettings, _previewBottomCol.Width.Value, delta );
			_previewBottomCol.Width = new GridLength( next );
		}
		else if( LayoutSettings.DetailsDock == DetailsDockPosition.Right && _previewRightRow is not null )
		{
			double next = WorkspaceLayoutPolicy.ApplyDetailsPreviewSplitterDelta( LayoutSettings, _previewRightRow.Height.Value, delta );
			_previewRightRow.Height = new GridLength( next );
		}
	}

	public void OnSplitterDragCompleted() => SaveLayout();

	public void StartPaneDrag( string paneTag, UIElement grip, PointerRoutedEventArgs e )
	{
		if( !e.GetCurrentPoint( grip ).Properties.IsLeftButtonPressed )
			return;

		_draggingPaneTag = paneTag;
		_isDraggingGrip = true;
		_activeDropZone = null;
		grip.CapturePointer( e.Pointer );

		controls.ZoneLeft.Visibility = ( paneTag == "Folders" ).ToVisibility();
		controls.ZoneRight.Visibility = ( paneTag is "Folders" or "Details" ).ToVisibility();
		controls.ZoneBottom.Visibility = ( paneTag == "Details" ).ToVisibility();
		controls.ZoneSwapPreview.Visibility = ( paneTag == "Preview" ).ToVisibility();

		if( paneTag == "Preview" )
		{
			if( LayoutSettings.DetailsDock == DetailsDockPosition.Right )
				controls.ZoneSwapPreview.SetGrid( 0, 2, 2, 1 );
			else
				controls.ZoneSwapPreview.SetGrid( 1, 0, 1, 3 );
		}

		UpdateDropZoneHighlights( null );
		controls.DockDropOverlay.Visibility = Visibility.Visible;
		e.Handled = true;
	}

	public void OnPointerMoved( PointerRoutedEventArgs e )
	{
		if( !_isDraggingGrip || _draggingPaneTag is null )
			return;
		string? zone = HitTestDropZone( e.GetCurrentPoint( controls.DockDropOverlay ).Position );
		if( zone == _activeDropZone )
			return;
		_activeDropZone = zone;
		UpdateDropZoneHighlights( zone );
	}

	public void OnPointerCaptureLost()
	{
		if( _isDraggingGrip )
			EndPaneDrag();
	}

	public void OnPointerReleased( object sender )
	{
		if( !_isDraggingGrip )
			return;

		// Capture drag state and end the drag BEFORE ReleasePointerCaptures(), which synchronously
		// fires PointerCaptureLost -> EndPaneDrag() and would otherwise wipe pane/zone to null.
		string? pane = _draggingPaneTag;
		string? zone = _activeDropZone;
		EndPaneDrag();
		if( sender is UIElement grip )
			grip.ReleasePointerCaptures();

		if( WorkspaceLayoutPolicy.ApplyPaneDrop( LayoutSettings, pane, zone ) )
		{
			ApplyWorkspaceLayout();
			SaveLayout();
		}
	}

	private string? HitTestDropZone( Point pos )
	{
		if( IsPointInsideDropZone( controls.ZoneLeft, pos ) ) return nameof( FolderDockSide.Left );
		if( IsPointInsideDropZone( controls.ZoneRight, pos ) ) return nameof( FolderDockSide.Right );
		if( IsPointInsideDropZone( controls.ZoneBottom, pos ) ) return nameof( DetailsDockPosition.Bottom );
		if( IsPointInsideDropZone( controls.ZoneSwapPreview, pos ) ) return "SwapPreview";
		return null;
	}

	private bool IsPointInsideDropZone( FrameworkElement zone, Point pos )
	{
		if( zone.Visibility != Visibility.Visible || zone.ActualWidth <= 0 || zone.ActualHeight <= 0 )
			return false;
		try
		{
			Point origin = zone.TransformToVisual( controls.DockDropOverlay ).TransformPoint( new Point( 0, 0 ) );
			return pos.X >= origin.X && pos.X <= origin.X + zone.ActualWidth && pos.Y >= origin.Y && pos.Y <= origin.Y + zone.ActualHeight;
		}
		catch
		{
			return false;
		}
	}

	private void EndPaneDrag()
	{
		_draggingPaneTag = null;
		_isDraggingGrip = false;
		_activeDropZone = null;
		controls.DockDropOverlay.Visibility = Visibility.Collapsed;
	}

	private void UpdateDropZoneHighlights( string? activeZone )
	{
		controls.ZoneLeft.Opacity = activeZone == nameof( FolderDockSide.Left ) ? DropZoneActiveOpacity : DropZoneInactiveOpacity;
		controls.ZoneRight.Opacity = activeZone == nameof( FolderDockSide.Right ) ? DropZoneActiveOpacity : DropZoneInactiveOpacity;
		controls.ZoneBottom.Opacity = activeZone == nameof( DetailsDockPosition.Bottom ) ? DropZoneActiveOpacity : DropZoneInactiveOpacity;
		controls.ZoneSwapPreview.Opacity = activeZone == "SwapPreview" ? DropZoneActiveOpacity : DropZoneInactiveOpacity;
	}

	private void SaveLayout()
	{
		if( scheduleSave is not null )
			scheduleSave();
		else
			UIStorage.SaveSafe();
	}
}
