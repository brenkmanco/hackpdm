using System;
using System.Collections.Generic;

using HackPDM.Core.Configuration;
using HackPDM.Infrastructure;
using HackPDM.Storage;
using HackPDM.Windowing;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

using Windows.Foundation;

namespace HackPDM.FileManager;

public sealed partial class HackFileManagerView
{
	private const double DropZoneActiveOpacity = 0.95;
	private const double DropZoneInactiveOpacity = 0.25;
	private const double PaneDragThresholdPx = 6.0;

	private static readonly Dictionary<string, Action<WorkspaceLayoutSettings>> LayoutActions = new( StringComparer.Ordinal )
	{
		["DockFoldersLeft"] = static l =>
		{
			l.FoldersDock = FolderDockSide.Left;
			l.ShowFoldersPane = true;
		},
		["DockFoldersRight"] = static l =>
		{
			l.FoldersDock = FolderDockSide.Right;
			l.ShowFoldersPane = true;
		},
		["HideFolders"] = static l => l.ShowFoldersPane = false,
		["ToggleInspectorDock"] = static l => l.DetailsDock = l.DetailsDock == DetailsDockPosition.Bottom
			? DetailsDockPosition.Right
			: DetailsDockPosition.Bottom,
		["DockInspectorBottom"] = static l =>
		{
			l.DetailsDock = DetailsDockPosition.Bottom;
			l.ShowDetailsPane = true;
		},
		["DockInspectorRight"] = static l =>
		{
			l.DetailsDock = DetailsDockPosition.Right;
			l.ShowDetailsPane = true;
		},
		["SwapPreview"] = static l => l.PreviewPlacement = l.PreviewPlacement == PreviewDockPlacement.AfterDetails
			? PreviewDockPlacement.BeforeDetails
			: PreviewDockPlacement.AfterDetails,
		["HideDetails"] = static l => l.ShowDetailsPane = false,
		["HidePreview"] = static l => l.ShowPreviewPane = false,
	};

	private ColumnDefinition? _foldersCol;
	private ColumnDefinition? _inspectorRightCol;
	private RowDefinition? _inspectorBottomRow;
	private ColumnDefinition? _previewBottomCol;
	private RowDefinition? _previewRightRow;

	private string? _draggingPaneTag;
	private bool _isDraggingGrip;
	private bool _dragThresholdMet;
	private Point _dragStartPoint;
	private string? _activeDropZone;
	private bool _detailsGripWired;
	private (Border Element, string Name, Func<string, bool> Accepts)[]? _dropZones;

	private static WorkspaceLayoutSettings LayoutSettings => UIStorage.WorkspaceLayout;

	private (Border Element, string Name, Func<string, bool> Accepts)[] DropZones => _dropZones ??=
	[
		(ZoneLeft, nameof( FolderDockSide.Left ), static tag => tag == "Folders"),
		(ZoneRight, nameof( FolderDockSide.Right ), static tag => tag is "Folders" or "Details"),
		(ZoneBottom, nameof( DetailsDockPosition.Bottom ), static tag => tag == "Details"),
		(ZoneSwapPreview, "SwapPreview", static tag => tag == "Preview"),
	];

	private void WireLayoutControls()
	{
		FoldersSplitter.DragDelta += delta =>
		{
			if( _foldersCol is not null )
			{
				double next = LayoutRules.ApplyFoldersSplitterDelta( LayoutSettings, _foldersCol.Width.Value, delta );
				_foldersCol.Width = new GridLength( next );
			}
		};
		InspectorSplitter.DragDelta += delta =>
		{
			if( LayoutSettings.DetailsDock == DetailsDockPosition.Bottom && _inspectorBottomRow is not null )
			{
				double next = LayoutRules.ApplyInspectorSplitterDelta( LayoutSettings, _inspectorBottomRow.Height.Value, delta );
				_inspectorBottomRow.Height = new GridLength( next );
			}
			else if( LayoutSettings.DetailsDock == DetailsDockPosition.Right && _inspectorRightCol is not null )
			{
				double next = LayoutRules.ApplyInspectorSplitterDelta( LayoutSettings, _inspectorRightCol.Width.Value, delta );
				_inspectorRightCol.Width = new GridLength( next );
			}
		};
		DetailsPreviewSplitter.DragDelta += delta =>
		{
			if( LayoutSettings.DetailsDock == DetailsDockPosition.Bottom && _previewBottomCol is not null )
			{
				double next = LayoutRules.ApplyDetailsPreviewSplitterDelta( LayoutSettings, _previewBottomCol.Width.Value, delta );
				_previewBottomCol.Width = new GridLength( next );
			}
			else if( LayoutSettings.DetailsDock == DetailsDockPosition.Right && _previewRightRow is not null )
			{
				double next = LayoutRules.ApplyDetailsPreviewSplitterDelta( LayoutSettings, _previewRightRow.Height.Value, delta );
				_previewRightRow.Height = new GridLength( next );
			}
		};

		FoldersSplitter.DragCompleted += OnSplitterDragCompleted;
		InspectorSplitter.DragCompleted += OnSplitterDragCompleted;
		DetailsPreviewSplitter.DragCompleted += OnSplitterDragCompleted;

		WirePaneGrip( FoldersDragGrip );
		WirePaneGrip( PreviewDragGrip );
	}

	private void WireDetailsDragGrip()
	{
		if( _detailsGripWired || DetailsDragGrip is null )
			return;
		_detailsGripWired = true;
		WirePaneGrip( DetailsDragGrip );
	}

	private void WirePaneGrip( UIElement grip )
	{
		grip.PointerPressed += PaneGrip_PointerPressed;
		grip.PointerMoved += PaneGrip_PointerMoved;
		grip.PointerReleased += PaneGrip_PointerReleased;
		grip.PointerCaptureLost += PaneGrip_PointerCaptureLost;
		grip.PointerCanceled += PaneGrip_PointerCaptureLost;
	}

	private static ColumnDefinition AddCol( Grid grid, GridLength width )
	{
		ColumnDefinition def = new() { Width = width };
		grid.ColumnDefinitions.Add( def );
		return def;
	}

	private static RowDefinition AddRow( Grid grid, GridLength height )
	{
		RowDefinition def = new() { Height = height };
		grid.RowDefinitions.Add( def );
		return def;
	}

	private void ApplyWorkspaceLayout()
	{
		WorkspaceLayoutSettings layout = LayoutSettings;
		bool showFolders = layout.ShowFoldersPane;
		bool showDetails = layout.ShowDetailsPane;
		bool showPreview = layout.ShowPreviewPane;
		bool hasInspector = showDetails || showPreview;

		ToggleFolderPaneButton.IsChecked = MenuShowFolders.IsChecked = showFolders;
		MenuShowDetails.IsChecked = showDetails;
		MenuShowPreview.IsChecked = showPreview;

		FoldersPaneCard.Visibility = FoldersSplitter.Visibility = showFolders.ToVisibility();
		DetailsAndPreviewHost.Visibility = InspectorSplitter.Visibility = hasInspector.ToVisibility();
		DetailsPaneCard.Visibility = showDetails.ToVisibility();
		PreviewPaneCard.Visibility = showPreview.ToVisibility();
		DetailsPreviewSplitter.Visibility = ( showDetails && showPreview ).ToVisibility();
		SyncInspectorVisibility();

		WorkspaceGrid.RowDefinitions.Clear();
		WorkspaceGrid.ColumnDefinitions.Clear();
		_foldersCol = null;
		_inspectorRightCol = null;
		_inspectorBottomRow = null;

		bool bottomDock = layout.DetailsDock == DetailsDockPosition.Bottom;
		int rowSpan = bottomDock && hasInspector ? 3 : 1;
		int col = 0;

		AddRow( WorkspaceGrid, new GridLength( 1, GridUnitType.Star ) );
		if( bottomDock && hasInspector )
		{
			AddRow( WorkspaceGrid, GridLength.Auto );
			_inspectorBottomRow = AddRow( WorkspaceGrid, new GridLength( LayoutRules.ClampDetailsHeight( layout.DetailsPaneHeight ) ) );
		}

		void PlaceFolders( bool left )
		{
			GridLength foldersLen = new( LayoutRules.ClampFoldersWidth( layout.FoldersPaneWidth ) );
			if( !left )
			{
				AddCol( WorkspaceGrid, GridLength.Auto );
				FoldersSplitter.SetGrid( 0, col++, rowSpan );
			}
			_foldersCol = AddCol( WorkspaceGrid, foldersLen );
			FoldersPaneCard.SetGrid( 0, col++, rowSpan );
			if( left )
			{
				AddCol( WorkspaceGrid, GridLength.Auto );
				FoldersSplitter.SetGrid( 0, col++, rowSpan );
			}
		}

		if( showFolders && layout.FoldersDock == FolderDockSide.Left )
			PlaceFolders( left: true );

		int mainCol = col++;
		AddCol( WorkspaceGrid, new GridLength( 1, GridUnitType.Star ) );
		EntriesPaneCard.SetGrid( 0, mainCol );

		if( hasInspector )
		{
			if( bottomDock )
			{
				InspectorSplitter.Orientation = Orientation.Horizontal;
				InspectorSplitter.SetGrid( 1, mainCol );
				DetailsAndPreviewHost.SetGrid( 2, mainCol );
			}
			else
			{
				AddCol( WorkspaceGrid, GridLength.Auto );
				InspectorSplitter.Orientation = Orientation.Vertical;
				InspectorSplitter.SetGrid( 0, col++ );
				_inspectorRightCol = AddCol( WorkspaceGrid, new GridLength( LayoutRules.ClampDetailsRightWidth( layout.DetailsRightWidth ) ) );
				DetailsAndPreviewHost.SetGrid( 0, col++ );
			}
		}

		if( showFolders && layout.FoldersDock == FolderDockSide.Right )
			PlaceFolders( left: false );

		ArrangeInspectorHost( layout, showDetails, showPreview );
	}

	private void ArrangeInspectorHost( WorkspaceLayoutSettings layout, bool showDetails, bool showPreview )
	{
		DetailsAndPreviewHost.RowDefinitions.Clear();
		DetailsAndPreviewHost.ColumnDefinitions.Clear();
		_previewBottomCol = null;
		_previewRightRow = null;
		if( !showDetails && !showPreview )
			return;

		bool bottomDock = layout.DetailsDock == DetailsDockPosition.Bottom;
		bool previewFirst = layout.PreviewPlacement == PreviewDockPlacement.BeforeDetails;
		DetailsPreviewSplitter.Orientation = bottomDock ? Orientation.Vertical : Orientation.Horizontal;

		GridLength star = new( 1, GridUnitType.Star );
		if( !showDetails || !showPreview )
		{
			AddRow( DetailsAndPreviewHost, star );
			AddCol( DetailsAndPreviewHost, star );
			( showDetails ? DetailsPaneCard : PreviewPaneCard ).SetGrid( 0, 0 );
			return;
		}

		FrameworkElement first = previewFirst ? PreviewPaneCard : DetailsPaneCard;
		FrameworkElement second = previewFirst ? DetailsPaneCard : PreviewPaneCard;
		GridLength previewLen = new( bottomDock
			? LayoutRules.ClampPreviewBottomWidth( layout.PreviewPaneSize )
			: LayoutRules.ClampPreviewRightHeight( layout.PreviewPaneSize ) );
		GridLength firstLen = previewFirst ? previewLen : star;
		GridLength secondLen = previewFirst ? star : previewLen;

		if( bottomDock )
		{
			AddRow( DetailsAndPreviewHost, star );
			ColumnDefinition c0 = AddCol( DetailsAndPreviewHost, firstLen );
			AddCol( DetailsAndPreviewHost, GridLength.Auto );
			ColumnDefinition c2 = AddCol( DetailsAndPreviewHost, secondLen );
			_previewBottomCol = previewFirst ? c0 : c2;
			first.SetGrid( 0, 0 );
			DetailsPreviewSplitter.SetGrid( 0, 1 );
			second.SetGrid( 0, 2 );
		}
		else
		{
			AddCol( DetailsAndPreviewHost, star );
			RowDefinition r0 = AddRow( DetailsAndPreviewHost, firstLen );
			AddRow( DetailsAndPreviewHost, GridLength.Auto );
			RowDefinition r2 = AddRow( DetailsAndPreviewHost, secondLen );
			_previewRightRow = previewFirst ? r0 : r2;
			first.SetGrid( 0, 0 );
			DetailsPreviewSplitter.SetGrid( 1, 0 );
			second.SetGrid( 2, 0 );
		}
	}

	private void SyncInspectorVisibility()
	{
		if( !_left )
			ViewModel.SetInspectorVisibility( LayoutSettings.ShowDetailsPane, LayoutSettings.ShowPreviewPane || _pipWindow is not null );
	}

	private void ApplyAndSaveLayout()
	{
		ApplyWorkspaceLayout();
		ViewModel.ScheduleSettingsSave();
	}

	private void UpdateLayout( Action<WorkspaceLayoutSettings> mutate )
	{
		mutate( LayoutSettings );
		ApplyAndSaveLayout();
	}

	private void OnSplitterDragCompleted() => ViewModel.ScheduleSettingsSave();

	private void ToggleFolderPane_Click( object sender, RoutedEventArgs e )
		=> UpdateLayout( l => l.ShowFoldersPane = ToggleFolderPaneButton.IsChecked == true );

	private void MenuTogglePane_Click( object sender, RoutedEventArgs e )
		=> UpdateLayout( l =>
		{
			l.ShowFoldersPane = MenuShowFolders.IsChecked;
			l.ShowDetailsPane = MenuShowDetails.IsChecked;
			l.ShowPreviewPane = MenuShowPreview.IsChecked;
		} );

	private void LayoutAction_Click( object sender, RoutedEventArgs e )
	{
		if( sender is not FrameworkElement { Tag: string action } )
			return;
		if( Enum.TryParse( action, out WorkspaceLayoutPreset preset ) )
			UpdateLayout( l => l.ApplyPreset( preset ) );
		else if( LayoutActions.TryGetValue( action, out Action<WorkspaceLayoutSettings>? mutate ) )
			UpdateLayout( mutate );
	}

	private void PaneGrip_PointerPressed( object sender, PointerRoutedEventArgs e )
	{
		if( sender is not FrameworkElement { Tag: string paneTag } grip
			|| !e.GetCurrentPoint( grip ).Properties.IsLeftButtonPressed )
			return;

		_draggingPaneTag = paneTag;
		_isDraggingGrip = true;
		_dragThresholdMet = false;
		_activeDropZone = null;
		_dragStartPoint = e.GetCurrentPoint( WorkspaceGrid ).Position;
		grip.CapturePointer( e.Pointer );
		e.Handled = true;
	}

	private void ShowDropZonesForPane( string paneTag )
	{
		foreach( var (element, _, accepts) in DropZones )
			element.Visibility = accepts( paneTag ).ToVisibility();

		if( paneTag == "Preview" )
		{
			if( LayoutSettings.DetailsDock == DetailsDockPosition.Right )
				ZoneSwapPreview.SetGrid( 0, 2, 2, 1 );
			else
				ZoneSwapPreview.SetGrid( 1, 0, 1, 3 );
		}

		UpdateDropZoneHighlights( null );
		DockDropOverlay.Visibility = Visibility.Visible;
	}

	private void PaneGrip_PointerMoved( object sender, PointerRoutedEventArgs e )
	{
		if( !_isDraggingGrip || _draggingPaneTag is null )
			return;
		if( !_dragThresholdMet )
		{
			Point cur = e.GetCurrentPoint( WorkspaceGrid ).Position;
			double dx = cur.X - _dragStartPoint.X;
			double dy = cur.Y - _dragStartPoint.Y;
			if( dx * dx + dy * dy < PaneDragThresholdPx * PaneDragThresholdPx )
				return;
			_dragThresholdMet = true;
			ShowDropZonesForPane( _draggingPaneTag );
		}
		Point pos = e.GetCurrentPoint( DockDropOverlay ).Position;
		string? zone = null;
		foreach( var (element, name, _) in DropZones )
		{
			if( IsPointInsideDropZone( element, pos ) )
			{
				zone = name;
				break;
			}
		}
		if( zone == _activeDropZone )
			return;
		_activeDropZone = zone;
		UpdateDropZoneHighlights( zone );
	}

	private void PaneGrip_PointerCaptureLost( object sender, PointerRoutedEventArgs e )
	{
		if( _isDraggingGrip )
			EndPaneDrag();
	}

	private void PaneGrip_PointerReleased( object sender, PointerRoutedEventArgs e )
	{
		if( !_isDraggingGrip )
			return;
		string? pane = _draggingPaneTag;
		string? zone = _activeDropZone;
		EndPaneDrag();
		if( sender is UIElement grip )
			grip.ReleasePointerCaptures();

		if( LayoutRules.ApplyPaneDrop( LayoutSettings, pane, zone ) )
			ApplyAndSaveLayout();
	}

	private bool IsPointInsideDropZone( FrameworkElement zone, Point pos )
	{
		if( zone.Visibility != Visibility.Visible || zone.ActualWidth <= 0 || zone.ActualHeight <= 0 )
			return false;
		try
		{
			Point origin = zone.TransformToVisual( DockDropOverlay ).TransformPoint( default );
			return pos.X >= origin.X && pos.X <= origin.X + zone.ActualWidth
				&& pos.Y >= origin.Y && pos.Y <= origin.Y + zone.ActualHeight;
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
		_dragThresholdMet = false;
		_activeDropZone = null;
		DockDropOverlay.Visibility = Visibility.Collapsed;
	}

	private void UpdateDropZoneHighlights( string? activeZone )
	{
		foreach( var (element, name, _) in DropZones )
			element.Opacity = activeZone == name ? DropZoneActiveOpacity : DropZoneInactiveOpacity;
	}
}
