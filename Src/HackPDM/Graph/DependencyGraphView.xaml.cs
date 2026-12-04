using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Common;
using HackPDM.Core.Configuration;
using HackPDM.Core.Graph;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.FileManager;

using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;

using Windows.System;

namespace HackPDM.Graph;

/// <summary>
/// Folders on the left, the files of the selected folder in the middle (several can be selected) and
/// the dependency graph of the selected files on the right: what they use (children, the selected files
/// on the left), what uses them (parents, on the right) or both (in the middle). Double-click a file in
/// the graph to show the graph around it.
/// </summary>
public sealed partial class DependencyGraphView : Page
{
	private const double DetailPanelSpace = 336;

	public DependencyGraphViewModel ViewModel { get; } = new( AppComposition.EntryDetails, new PreviewImageLoader(), AppComposition.FileManagerState );

	private readonly CancellationTokenSource _leaveCts = new();
	private bool _quietSelection;
	private bool _themeSubscribed;
	private bool _suppressDetailTabLoad;
	private bool _left;
	private GraphDetailTab _selectedDetailTab = GraphDetailTab.History;
	private TreeViewNode? _selectedFolderNode;
	private TreeData? _selectedFolderData;
	private Flyout? _limitsFlyout;
	private NumberBox? _depthBox;
	private NumberBox? _breadthBox;
	private NumberBox? _branchDepthBox;
	private bool _syncingLimits;

	private TreeViewNode? CurrentSelectedFolderNode => _selectedFolderNode ?? FolderTree.SelectedNode;

	public DependencyGraphView()
	{
		InitializeComponent();
		GraphTheme initialTheme = AppComposition.Theme.GraphTheme;
		Graph.Theme = initialTheme;
		ViewModel.SetCurrentTheme( initialTheme );
		GraphBranchLinesToggle.IsChecked = AppComposition.Theme.ShowTreeBranchLines;
		ToggleFoldersPaneBtn.IsChecked = UIStorage.WorkspaceLayout.ShowGraphFoldersPane;
		ToggleFilesPaneBtn.IsChecked = UIStorage.WorkspaceLayout.ShowGraphFilesPane;
		ApplyGraphPaneLayout();

		Unloaded += OnUnloaded;
		ViewModel.GraphArranged += OnGraphArranged;
		ViewModel.SelectEntryInListRequested += OnSelectEntryInListRequested;
		ViewModel.ClearEntryListSelectionRequested += OnClearEntryListSelectionRequested;
		ViewModel.ZoomRequested += factor => Graph.ZoomBy( factor );
		ViewModel.FitRequested += () => Graph.Fit();

		FolderTree.SelectionChanged += ( _, args ) =>
		{
			if( SelectedNodeFromArgs( args ) is not { } node || ReferenceEquals( node, _selectedFolderNode ) )
				return;
			SyncFolderSelection( node );
			ViewModel.PendingLoad = ViewModel.LoadEntriesAsync( node.LinkedData.DirectoryId, debounce: true );
		};
		FolderTree.Expanding += ( _, e ) =>
		{
			e.Node?.LinkedData.NotifyBranchChanged();
			TreeBranchGuides.RefreshTree( FolderTree, selectedNode: CurrentSelectedFolderNode, updateSelection: true );
		};
		FolderTree.Collapsed += ( _, e ) =>
		{
			e.Node?.LinkedData.NotifyBranchChanged();
			TreeBranchGuides.RefreshTree( FolderTree, selectedNode: CurrentSelectedFolderNode, updateSelection: true );
		};
		FolderBreadcrumb.ItemClicked += FolderBreadcrumb_ItemClicked;
		EntryList.SelectionChanged += ( _, _ ) => OnEntrySelectionChanged();
		SelectAll.Checked += ( _, _ ) => SetAllSelected( true );
		SelectAll.Unchecked += ( _, _ ) => SetAllSelected( false );
		Graph.ZoomChanged += ViewModel.UpdateZoom;
		Graph.NodeSelected += node =>
		{
			ViewModel.UpdateStatus( node );
			_ = ShowDetailsSafeAsync( node );
		};
		Graph.NodeInvoked += ViewModel.FocusNode;
		Graph.NodeContextRequested += OnGraphContextRequested;

		ViewModel.SetSelectedDetailTab( _selectedDetailTab, reloadIfOpen: false );

		KeyboardAccelerator escape = new() { Key = VirtualKey.Escape };
		escape.Invoked += ( _, e ) =>
		{
			if( ViewModel.IsDetailsOpen )
			{
				e.Handled = true;
				ViewModel.CloseDetails();
			}
		};
		KeyboardAccelerators.Add( escape );
	}

	/// <summary>Which dependencies the switch asks for.</summary>
	public GraphDirection Direction => ViewModel.Direction;

	/// <summary>The graph on screen (the smoke tests read it).</summary>
	internal NodeGraphView GraphView => Graph;

	/// <summary>The files listed for the selected folder.</summary>
	internal IReadOnlyList<GraphEntryItem> Entries => ViewModel.Entries;

	/// <summary>The folder tree (the smoke tests pick folders in it).</summary>
	internal TreeView Folders => FolderTree;

	/// <summary>Opens <paramref name="node"/>'s folder (the smoke tests).</summary>
	internal Task OpenFolderAsync( TreeViewNode node )
	{
		SyncFolderSelection( node );
		node.LinkedData.EnsureVisible( FolderTree );
		FolderTree.SelectedNode = node;
		return ViewModel.PendingLoad = ViewModel.LoadEntriesAsync( node.LinkedData.DirectoryId );
	}

	/// <summary>Selects the listed files named <paramref name="names"/> (the smoke tests).</summary>
	internal void SelectEntries( params string[] names )
	{
		EntryList.SelectedItems.Clear();
		foreach( object item in EntryList.Items )
			if( item is GraphEntryItem e && names.Contains( e.Name, StringComparer.OrdinalIgnoreCase ) )
				EntryList.SelectedItems.Add( item );
	}

	/// <summary>Ticks or clears "Select all" (the smoke tests).</summary>
	internal void SetSelectAll( bool selected ) => SelectAll.IsChecked = selected;

	/// <summary>Flips the Children / Parents / Both switch (the smoke tests).</summary>
	internal void SetDirection( GraphDirection direction ) => ViewModel.Direction = direction;

	/// <summary>The files the graph was last drawn around.</summary>
	internal IReadOnlyList<int> Roots => ViewModel.Roots;

	/// <summary>The load in progress (the smoke tests wait on it).</summary>
	internal Task? PendingLoad => ViewModel.PendingLoad;

	/// <summary>Closes the details panel, as its close button does (the smoke tests).</summary>
	internal void CloseDetailsForTest() => ViewModel.CloseDetails();

	/// <summary>Whether the details panel is open (the smoke tests).</summary>
	internal bool DetailsOpen => ViewModel.IsDetailsOpen;

	/// <summary>The details load in progress (the smoke tests wait on it).</summary>
	internal Task? DetailsLoad => ViewModel.DetailsLoad;

	/// <summary>The info card's lines (the smoke tests).</summary>
	internal string DetailsText => ViewModel.DetailsText;

	/// <summary>Detail tables read by smoke tests.</summary>
	internal RangeObservableCollection<HistoryRow> HistoryRows => ViewModel.HistoryRows;
	internal RangeObservableCollection<ParentRow> ParentRows => ViewModel.ParentRows;
	internal RangeObservableCollection<ChildrenRow> ChildRows => ViewModel.ChildRows;

	/// <summary>Shows a detail tab ("History", "Where Used", "Dependents", "Properties", "Info") (the smoke tests).</summary>
	internal void ShowDetailTab( string header )
	{
		GraphDetailTab tab = header switch
		{
			"Where Used" => GraphDetailTab.WhereUsed,
			"Dependents" => GraphDetailTab.Dependents,
			"Properties" => GraphDetailTab.Properties,
			"Info" => GraphDetailTab.Info,
			_ => GraphDetailTab.History,
		};
		_selectedDetailTab = tab;
		if( DetailTabs is { } tabs && tabs.TabItems.OfType<TabViewItem>().FirstOrDefault( t => t.Header as string == header ) is { } item )
			tabs.SelectedItem = item;
		else
			ViewModel.SetSelectedDetailTab( tab, reloadIfOpen: ViewModel.IsDetailsOpen );
	}

	private void DetailTabs_Loaded( object sender, RoutedEventArgs e )
	{
		if( DetailTabs is not { } tabs )
			return;
		_suppressDetailTabLoad = true;
		try
		{
			int idx = (int)_selectedDetailTab;
			if( idx >= 0 && idx < tabs.TabItems.Count && tabs.SelectedIndex != idx )
				tabs.SelectedIndex = idx;
		}
		finally
		{
			_suppressDetailTabLoad = false;
		}
	}

	private void DetailTabs_SelectionChanged( object sender, SelectionChangedEventArgs e )
	{
		if( DetailTabs?.SelectedItem is not TabViewItem item )
			return;
		GraphDetailTab tab = ResolveDetailTab( item );
		_selectedDetailTab = tab;
		if( !_suppressDetailTabLoad )
			ViewModel.SetSelectedDetailTab( tab );
	}

	protected override void OnNavigatedTo( NavigationEventArgs e )
	{
		base.OnNavigatedTo( e );
		_left = false;
		SubscribeTheme();
		Loaded -= OnLoaded;
		Loaded += OnLoaded;
	}

	protected override void OnNavigatedFrom( NavigationEventArgs e )
	{
		Leave();
		base.OnNavigatedFrom( e );
	}

	private void OnUnloaded( object sender, RoutedEventArgs e ) => Leave();

	private void Leave()
	{
		if( _left )
			return;
		_left = true;
		Loaded -= OnLoaded;
		Unloaded -= OnUnloaded;
		UnsubscribeTheme();
		Graph.CancelPendingRenders();
		ViewModel.SaveNavigationState( _selectedFolderNode?.LinkedData.FullPath );
		ViewModel.GraphArranged -= OnGraphArranged;
		ViewModel.SelectEntryInListRequested -= OnSelectEntryInListRequested;
		ViewModel.ClearEntryListSelectionRequested -= OnClearEntryListSelectionRequested;
		ViewModel.PropertyChanged -= OnLimitsViewModelPropertyChanged;
		try { _leaveCts.Cancel(); }
		finally { _leaveCts.Dispose(); }
		ViewModel.Dispose();
	}

	private void SubscribeTheme()
	{
		if( _themeSubscribed )
			return;
		_themeSubscribed = true;
		AppComposition.Theme.ThemeChanged += OnThemeChanged;
	}

	private void UnsubscribeTheme()
	{
		if( !_themeSubscribed )
			return;
		_themeSubscribed = false;
		AppComposition.Theme.ThemeChanged -= OnThemeChanged;
	}

	private void OnLoaded( object sender, RoutedEventArgs e )
	{
		Loaded -= OnLoaded;
		// as in the file manager: the items are nodes (DirectoryTreeBuilder), but Uno binds the item
		// template to them only when the tree has an (empty) items source, set once the page is loaded;
		// the nodes are added after the first layout or the folders opened below stay closed
		FolderTree.ItemsSource = new ObservableCollection<TreeData>();
		bool shouldRestoreGraph = AppComposition.FileManagerState.PendingGraphRoots is null && ViewModel.SelectedRootIds.Count > 0;
		ViewModel.PendingLoad = LoadTreeAfterLayoutAsync( shouldRestoreGraph );
	}

	private async Task LoadTreeAfterLayoutAsync( bool restoreGraphAfterTree )
	{
		try
		{
			ViewModel.IsTreeLoading = true;
			await Task.Delay( AppComposition.FileManagerState.Tree is null ? 30 : 16, _leaveCts.Token );
			if( _left )
				return;
			await LoadTreeAsync();
			if( restoreGraphAfterTree && !_left && !_leaveCts.IsCancellationRequested )
			{
				await UiDispatcher.YieldSliceAsync( _leaveCts.Token );
				if( !_left && !_leaveCts.IsCancellationRequested )
					await ViewModel.RestoreGraphViewAsync();
			}
		}
		catch( OperationCanceledException ) { }
		catch( ObjectDisposedException ) { }
		catch( Exception ex )
		{
			HackLogger.Warn( nameof( NavigatePageMenu.DependencyGraph ), $"Loading dependency graph tree failed: {ex.Message}", ex );
		}
		finally
		{
			if( !_left )
				ViewModel.IsTreeLoading = false;
		}
	}

	private async Task LoadTreeAsync()
	{
		if( _left )
			return;
		DirectoryNode? root = await ViewModel.LoadDirectoryTreeAsync();
		if( _left || root is null )
			return;

		CancellationToken token = _leaveCts.Token;
		DirectoryTreePlanNode plan = await Task.Run( () => DirectoryTreePlan.BuildPlan( root, token: token ), token );
		if( _left || token.IsCancellationRequested )
			return;
		await DirectoryTreeBuilder.BuildSlicedAsync( FolderTree, plan, sliceBudgetMs: 4, token );
		if( _left || FolderTree.RootNodes.Count == 0 )
			return;

		await UiDispatcher.YieldSliceAsync( token );
		if( _left || token.IsCancellationRequested || FolderTree.RootNodes.Count == 0 )
			return;

		TreeViewNode first = FolderTree.RootNodes[ 0 ];
		first.LinkedData.IsExpanded = true;
		await UiDispatcher.YieldSliceAsync( token );
		if( _left || token.IsCancellationRequested || FolderTree.RootNodes.Count == 0 )
			return;
		if( _selectedFolderNode is not null || FolderTree.SelectedNode is not null )
		{
			if( !_left && AppComposition.FileManagerState.TakePendingGraphRoots() is { Count: > 0 } pendingRoots )
				ShowRoots( pendingRoots );
			return;
		}
		// start in the restored graph folder or the folder the file manager has open
		string? path = ViewModel.SavedFolderPath ?? AppComposition.FileManagerState.SelectedPath;
		TreeViewNode target = ( path is null ? null : FolderTree.FindTreeNode( path )?.Node ) ?? first;
		SyncFolderSelection( target );
		FolderTree.SelectedNode = target;
		target.LinkedData.EnsureVisible( FolderTree );
		await UiDispatcher.YieldSliceAsync( token );
		if( _left || token.IsCancellationRequested || !ReferenceEquals( _selectedFolderNode, target ) )
			return;
		await ViewModel.LoadEntriesAsync( target.LinkedData.DirectoryId );
		if( _left || token.IsCancellationRequested || !ReferenceEquals( _selectedFolderNode, target ) )
			return;
		await UiDispatcher.YieldSliceAsync( token );
		if( !_left && AppComposition.FileManagerState.TakePendingGraphRoots() is { Count: > 0 } roots )
			ShowRoots( roots );
		else if( !_left && ReferenceEquals( _selectedFolderNode, target ) && ViewModel.SelectedRootIds is { Count: > 0 } keptRoots )
			SelectEntriesQuietly( keptRoots );
	}

	private void SelectEntriesQuietly( IReadOnlyList<int> ids )
	{
		HashSet<int> wanted = [ .. ids ];
		_quietSelection = true;
		try
		{
			EntryList.SelectedItems.Clear();
			GraphEntryItem? first = null;
			foreach( GraphEntryItem item in ViewModel.Entries )
			{
				if( !wanted.Contains( item.Id ) )
					continue;
				EntryList.SelectedItems.Add( item );
				first ??= item;
			}
			SelectAll.IsChecked = ViewModel.Entries.Count > 0 && EntryList.SelectedItems.Count == ViewModel.Entries.Count;
			if( first is not null )
				EntryList.ScrollIntoView( first );
		}
		finally
		{
			_quietSelection = false;
		}
	}

	/// <summary>Selects <paramref name="ids"/> in the file list and draws the graph around them ("Show in Dependency Graph" in the file manager).</summary>
	private void ShowRoots( IReadOnlyList<int> ids )
	{
		HashSet<int> wanted = [ .. ids ];
		_quietSelection = true;
		EntryList.SelectedItems.Clear();
		GraphEntryItem? first = null;
		foreach( GraphEntryItem item in ViewModel.Entries )
		{
			if( !wanted.Contains( item.Id ) )
				continue;
			EntryList.SelectedItems.Add( item );
			first ??= item;
		}
		SelectAll.IsChecked = ViewModel.Entries.Count > 0 && EntryList.SelectedItems.Count == ViewModel.Entries.Count;
		_quietSelection = false;
		if( first is not null )
			EntryList.ScrollIntoView( first );
		// files from search results in other folders are drawn too, though the list shows only this folder
		ViewModel.SetRoots( ids );
	}

	private void SetAllSelected( bool selected )
	{
		if( _quietSelection )
			return;
		// ListView.SelectAll is not implemented on Uno: add the rows one by one, then redraw once
		_quietSelection = true;
		EntryList.SelectedItems.Clear();
		if( selected )
			foreach( object item in EntryList.Items )
				EntryList.SelectedItems.Add( item );
		_quietSelection = false;
		OnEntrySelectionChanged();
	}

	private void OnEntrySelectionChanged()
	{
		if( _quietSelection )
			return;
		List<GraphEntryItem> selected = EntryList.SelectedItems.ExtractSelected<GraphEntryItem>();
		List<int> ids = new( selected.Count );
		for( int i = 0; i < selected.Count; i++ )
			ids.Add( selected[ i ].Id );
		_quietSelection = true;
		SelectAll.IsChecked = ids.Count > 0 && ids.Count == ViewModel.Entries.Count;
		_quietSelection = false;
		ViewModel.SetRoots( ids, debounce: true );
	}

	private void OnSelectEntryInListRequested( GraphEntryItem listed )
	{
		_quietSelection = true;
		try
		{
			EntryList.SelectedItems.Clear();
			EntryList.SelectedItem = listed;
			SelectAll.IsChecked = ViewModel.Entries.Count > 0 && EntryList.SelectedItems.Count == ViewModel.Entries.Count;
		}
		finally
		{
			_quietSelection = false;
		}
		EntryList.ScrollIntoView( listed );
	}

	private void OnClearEntryListSelectionRequested()
	{
		_quietSelection = true;
		EntryList.SelectedItems.Clear();
		SelectAll.IsChecked = false;
		_quietSelection = false;
	}

	private void OnGraphArranged( GraphLayoutResult arranged, GraphTheme theme )
	{
		if( _left )
			return;
		Graph.Show( arranged, theme );
		// the open details stay open when their file is still in the graph
		if( ViewModel.DetailNode is { } open && Graph.SelectNode( open.Id ) )
		{
			ViewModel.InfoHeaderBrush.Color = Graph.HeaderColor( open );
			Graph.EnsureVisible( open.Id, DetailPanelSpace );
		}
		else
		{
			ViewModel.CloseDetails();
		}
		ViewModel.UpdateStatus( Graph.SelectedNode );
	}

	private async Task ShowDetailsSafeAsync( GraphNode? node )
	{
		try
		{
			if( _left )
				return;
			if( node is null )
			{
				ViewModel.CloseDetails();
				return;
			}
			if( DetailTabs is { SelectedItem: null } tabs )
			{
				_suppressDetailTabLoad = true;
				try { tabs.SelectedIndex = (int)_selectedDetailTab; }
				finally { _suppressDetailTabLoad = false; }
				ViewModel.SetSelectedDetailTab( ResolveDetailTab( tabs.SelectedItem as TabViewItem ), reloadIfOpen: false );
			}
			Task detailsTask = ViewModel.ShowDetailsAsync( node, Graph.HeaderColor( node ) );
			Graph.EnsureVisible( node.Id, DetailPanelSpace );
			await detailsTask;
		}
		catch( OperationCanceledException ) { }
		catch( Exception ex )
		{
			HackLogger.Warn( nameof( NavigatePageMenu.DependencyGraph ), $"Showing node details failed: {ex.Message}", ex );
		}
	}

	/// <summary>The app's theme changed (Settings -> Theme): redraw the graph in its colors and shapes, no server call.</summary>
	private async void OnThemeChanged()
	{
		try
		{
			if( _left )
				return;
			bool show = AppComposition.Theme.ShowTreeBranchLines;
			if( GraphBranchLinesToggle.IsChecked != show )
				GraphBranchLinesToggle.IsChecked = show;
			TreeBranchGuides.RefreshTree( FolderTree, showLines: show, selectedNode: CurrentSelectedFolderNode, updateSelection: true );

			GraphTheme theme = AppComposition.Theme.GraphTheme;
			GraphTheme prev = Graph.Theme;
			long expectedGen = ViewModel.BeginThemeUpdate( theme );
			GraphThemeTransition transition = GraphViewLogic.EvaluateThemeTransition(
				prev,
				theme,
				ViewModel.ShownGraph.Nodes.Count,
				Graph.Layout.Nodes.Count );

			switch( transition.Kind )
			{
				case GraphThemeTransitionKind.CancelPendingOnly:
					return;
				case GraphThemeTransitionKind.ApplyThemeOnly:
					Graph.Theme = theme;
					if( ViewModel.DetailNode is { } shown0 )
						ViewModel.InfoHeaderBrush.Color = Graph.HeaderColor( shown0 );
					return;
				case GraphThemeTransitionKind.RecolorSync:
					Graph.Show( Graph.Layout, theme );
					if( ViewModel.DetailNode is { } shownSync && Graph.SelectNode( shownSync.Id ) )
					{
						ViewModel.InfoHeaderBrush.Color = Graph.HeaderColor( shownSync );
						Graph.EnsureVisible( shownSync.Id, DetailPanelSpace );
					}
					return;
				case GraphThemeTransitionKind.ArrangeAsync:
				{
					GraphLayoutResult? arranged = await ViewModel.ArrangeForThemeAsync( prev, theme, Graph.Layout );
					if( !GraphViewLogic.CanCommitThemeArrangement(
						_left,
						isCancelled: false,
						arranged,
						theme,
						AppComposition.Theme.GraphTheme,
						expectedGen,
						ViewModel.CurrentThemeGeneration ) )
						return;

					Graph.Show( arranged!, theme );
					if( ViewModel.DetailNode is { } open && Graph.SelectNode( open.Id ) )
					{
						ViewModel.InfoHeaderBrush.Color = Graph.HeaderColor( open );
						Graph.EnsureVisible( open.Id, DetailPanelSpace );
					}
					return;
				}
			}
		}
		catch( Exception ex )
		{
			HackLogger.Warn( nameof( NavigatePageMenu.DependencyGraph ), $"Refreshing graph theme failed: {ex.Message}", ex );
		}
	}

	/// <summary>
	/// Right-click on the graph: show only the paths from the selected files to the right-clicked file or to
	/// every selected file in the graph (Ctrl+click selects several), or the whole graph again.
	/// </summary>
	private void OnGraphContextRequested( GraphNode? node, Windows.Foundation.Point at )
	{
		if( _left || ViewModel.ShownGraph.Nodes.Count == 0 )
			return;
		List<int> selected = [ .. Graph.SelectedIds ];
		MenuFlyout menu = new();

		if( node is not null )
		{
			MenuFlyoutItem toThis = new() { Text = $"Show only paths to {node.Name}", Icon = new FontIcon { Glyph = "" } };
			toThis.Click += ( _, _ ) => _ = ViewModel.ShowPathsTo( [ node.Id ] );
			menu.Items.Add( toThis );
		}
		if( selected.Count > 1 || ( selected.Count == 1 && selected[ 0 ] != node?.Id ) )
		{
			MenuFlyoutItem toSelected = new()
			{
				Text = selected.Count == 1 ? "Show only paths to the selected file" : $"Show only paths to the {selected.Count} selected files",
				Icon = new FontIcon { Glyph = "" },
			};
			toSelected.Click += ( _, _ ) => _ = ViewModel.ShowPathsTo( selected );
			menu.Items.Add( toSelected );
		}
		if( ViewModel.IsPathFocused )
		{
			MenuFlyoutItem full = new() { Text = "Show the whole graph", Icon = new FontIcon { Glyph = "" } };
			full.Click += ( _, _ ) => ViewModel.ShowFullGraphCommand.Execute( null );
			menu.Items.Add( full );
		}
		if( node is not null )
		{
			if( menu.Items.Count > 0 )
				menu.Items.Add( new MenuFlyoutSeparator() );
			MenuFlyoutItem center = new() { Text = "Show the graph around this file", Icon = new FontIcon { Glyph = "" } };
			center.Click += ( _, _ ) => ViewModel.FocusNode( node );
			menu.Items.Add( center );
		}
		if( menu.Items.Count == 0 )
			return;
		menu.ShowAt( Graph, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions { Position = at } );
	}

	private GraphDetailTab ResolveDetailTab( TabViewItem? tab ) => tab?.Name switch
	{
		nameof( ParentTab ) => GraphDetailTab.WhereUsed,
		nameof( ChildTab ) => GraphDetailTab.Dependents,
		nameof( PropertiesTab ) => GraphDetailTab.Properties,
		nameof( InfoTab ) => GraphDetailTab.Info,
		_ => GraphDetailTab.History,
	};

	private static TreeViewNode? SelectedNodeFromArgs( TreeViewSelectionChangedEventArgs args )
		=> args.AddedItems.FirstOrDefault() switch
		{
			TreeViewNode node => node,
			TreeData data => data.Node,
			_ => null,
		};

	private void SyncFolderSelection( TreeViewNode? node = null )
	{
		node ??= CurrentSelectedFolderNode;
		_selectedFolderNode = node;
		if( _selectedFolderData is not null && !ReferenceEquals( _selectedFolderData.Node, node ) )
			_selectedFolderData.IsSelectedInTree = false;
		_selectedFolderData = node?.LinkedData;
		if( _selectedFolderData is not null )
			_selectedFolderData.IsSelectedInTree = true;
		node?.UpdateBreadCrumbCollection( ViewModel.BreadcrumbPath );
		TreeBranchGuides.RefreshTree( FolderTree, showLines: AppComposition.Theme.ShowTreeBranchLines, selectedNode: node, updateSelection: true );
	}

	private void FolderBreadcrumb_ItemClicked( BreadcrumbBar sender, BreadcrumbBarItemClickedEventArgs args )
	{
		if( args.Item is not TreeData { Node: { } node } data )
			return;
		if( ReferenceEquals( node, _selectedFolderNode ) )
			return;
		SyncFolderSelection( node );
		FolderTree.SelectedNode = node;
		data.EnsureVisible( FolderTree );
		ViewModel.PendingLoad = ViewModel.LoadEntriesAsync( node.LinkedData.DirectoryId );
	}

	private void BranchLinesToggle_Click( object sender, RoutedEventArgs e )
		=> TreeBranchGuides.SaveShowLines( FolderTree, GraphBranchLinesToggle.IsChecked == true, CurrentSelectedFolderNode );

	/// <summary>
	/// The direction chips work like radio buttons: a click picks that direction, and clicking the chosen chip
	/// again leaves it chosen (a chip would otherwise uncheck itself).
	/// </summary>
	private void DirectionChip_Click( object sender, RoutedEventArgs e )
	{
		if( sender is FrameworkElement { Tag: string tag } && Enum.TryParse( tag, out GraphDirection direction ) )
			ViewModel.Direction = direction;
		DirectionChildrenChip.IsChecked = ViewModel.IsChildrenDirection;
		DirectionParentsChip.IsChecked = ViewModel.IsParentsDirection;
		DirectionBothChip.IsChecked = ViewModel.IsBothDirection;
	}

	private void ExpandAllFolders_Click( object sender, RoutedEventArgs e )
		=> TreeBranchGuides.SetAllExpanded( FolderTree, true, CurrentSelectedFolderNode );

	private void CollapseAllFolders_Click( object sender, RoutedEventArgs e )
		=> TreeBranchGuides.SetAllExpanded( FolderTree, false, CurrentSelectedFolderNode );

	private void ApplyGraphPaneLayout()
	{
		var layout = UIStorage.WorkspaceLayout;
		bool showFolders = ToggleFoldersPaneBtn.IsChecked == true;
		bool showFiles = ToggleFilesPaneBtn.IsChecked == true;

		GraphFoldersCard.Visibility = GraphFoldersSplitter.Visibility = showFolders.ToVisibility();
		GraphFoldersCol.Width = showFolders ? new GridLength( Math.Clamp( layout.GraphFoldersWidth, 180, 480 ) ) : new GridLength( 0 );

		GraphFilesCard.Visibility = GraphFilesSplitter.Visibility = showFiles.ToVisibility();
		GraphFilesCol.Width = showFiles ? new GridLength( Math.Clamp( layout.GraphFilesWidth, 180, 480 ) ) : new GridLength( 0 );
	}

	private void ToggleSidePanes_Click( object sender, RoutedEventArgs e )
	{
		UIStorage.WorkspaceLayout.ShowGraphFoldersPane = ToggleFoldersPaneBtn.IsChecked == true;
		UIStorage.WorkspaceLayout.ShowGraphFilesPane = ToggleFilesPaneBtn.IsChecked == true;
		ApplyGraphPaneLayout();
		UIStorage.SaveSafe();
	}

	private void GraphFoldersSplitter_DragDelta( double delta )
	{
		double next = Math.Clamp( GraphFoldersCol.Width.Value + delta, 180, 480 );
		GraphFoldersCol.Width = new GridLength( next );
		UIStorage.WorkspaceLayout.GraphFoldersWidth = next;
	}

	private void GraphFilesSplitter_DragDelta( double delta )
	{
		double next = Math.Clamp( GraphFilesCol.Width.Value + delta, 180, 480 );
		GraphFilesCol.Width = new GridLength( next );
		UIStorage.WorkspaceLayout.GraphFilesWidth = next;
	}

	private void LimitsButton_Click( object sender, RoutedEventArgs e )
	{
		if( _limitsFlyout is null )
		{
			_depthBox = CreateLimitBox(
				"Depth (steps from the selected files)",
				max: 99,
				tooltip: "How many links away from a selected file a file may be. 1 shows only the files it uses directly.",
				ViewModel.MaxDepth,
				v => ViewModel.MaxDepth = v );
			_breadthBox = CreateLimitBox(
				"Breadth (files under each file)",
				max: 999,
				tooltip: "How many files each file may show beneath it (the first ones by name).",
				ViewModel.MaxBreadth,
				v => ViewModel.MaxBreadth = v );
			_branchDepthBox = CreateLimitBox(
				"Branches (off the main trunk)",
				max: 99,
				tooltip: "How far side branches may grow off each selected file's longest chain. 1 keeps the trunk with one-file nubs; higher values let branches grow into sub-trees.",
				ViewModel.MaxBranchDepth,
				v => ViewModel.MaxBranchDepth = v );

			var title = new TextBlock { Text = "Graph limits" };
			if( Application.Current.Resources.TryGetValue( "TitleSmall", out object? titleStyle ) && titleStyle is Style ts )
				title.Style = ts;
			var hint = new TextBlock { Text = "0 means no limit.", TextWrapping = TextWrapping.Wrap };
			if( Application.Current.Resources.TryGetValue( "BodySmall", out object? bodyStyle ) && bodyStyle is Style bs )
				hint.Style = bs;
			if( Application.Current.Resources.TryGetValue( "OnSurfaceVariantBrush", out object? variantBrush ) && variantBrush is Microsoft.UI.Xaml.Media.Brush vb )
				hint.Foreground = vb;

			var clearBtn = new Button
			{
				HorizontalAlignment = HorizontalAlignment.Right,
				Command = ViewModel.ClearLimitsCommand,
				Content = "Clear limits",
			};

			var panel = new StackPanel { Width = 280, Spacing = 12 };
			panel.Children.Add( title );
			panel.Children.Add( hint );
			panel.Children.Add( _depthBox );
			panel.Children.Add( _breadthBox );
			panel.Children.Add( _branchDepthBox );
			panel.Children.Add( clearBtn );

			_limitsFlyout = new Flyout
			{
				Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft,
				Content = panel,
			};
			_limitsFlyout.Opening += ( _, _ ) => SyncLimitBoxes();
			ViewModel.PropertyChanged += OnLimitsViewModelPropertyChanged;
		}
		SyncLimitBoxes();
		_limitsFlyout.ShowAt( LimitsButton );
	}

	private NumberBox CreateLimitBox( string header, double max, string tooltip, double initialValue, Action<double> apply )
	{
		var box = new NumberBox
		{
			Header = header,
			LargeChange = 5,
			Maximum = max,
			Minimum = 0,
			SmallChange = 1,
			SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline,
			Value = initialValue,
		};
		ToolTipService.SetToolTip( box, tooltip );
		box.ValueChanged += ( sender, args ) =>
		{
			if( _syncingLimits )
				return;
			apply( double.IsNaN( args.NewValue ) ? 0 : args.NewValue );
		};
		return box;
	}

	private void OnLimitsViewModelPropertyChanged( object? sender, PropertyChangedEventArgs e )
	{
		if( e.PropertyName is nameof( DependencyGraphViewModel.MaxDepth )
			or nameof( DependencyGraphViewModel.MaxBreadth )
			or nameof( DependencyGraphViewModel.MaxBranchDepth ) )
		{
			SyncLimitBoxes();
		}
	}

	private void SyncLimitBoxes()
	{
		if( _depthBox is null || _breadthBox is null || _branchDepthBox is null )
			return;
		_syncingLimits = true;
		try
		{
			if( _depthBox.Value != ViewModel.MaxDepth )
				_depthBox.Value = ViewModel.MaxDepth;
			if( _breadthBox.Value != ViewModel.MaxBreadth )
				_breadthBox.Value = ViewModel.MaxBreadth;
			if( _branchDepthBox.Value != ViewModel.MaxBranchDepth )
				_branchDepthBox.Value = ViewModel.MaxBranchDepth;
		}
		finally
		{
			_syncingLimits = false;
		}
	}

	private void GraphSplitter_DragCompleted() => UIStorage.SaveSafe();
}
