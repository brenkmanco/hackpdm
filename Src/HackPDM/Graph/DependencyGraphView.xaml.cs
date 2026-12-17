using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Controls;
using HackPDM.Core.Configuration;
using HackPDM.Core.Graph;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.FileManager;
using HackPDM.Infrastructure;
using HackPDM.Storage;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;

using Windows.Foundation;
using Windows.System;

namespace HackPDM.Graph;

/// <summary>
/// Dependency graph workspace with folder tree, multi-select file list, interactive graph canvas,
/// and docked file-details drawer.
/// </summary>
public sealed partial class DependencyGraphView : Page
{
	private const double DetailPanelSpace = 336;
	private const double MinPaneWidth = 180;
	private const double MaxPaneWidth = 480;
	private const string LogCategory = nameof( NavigatePageMenu.DependencyGraph );

	private static readonly string[] DetailTabHeaders = [ "History", "Where Used", "Dependents", "Properties", "Info" ];

	public DependencyGraphViewModel ViewModel { get; } =
		new( AppComposition.EntryDetails, new PreviewImageLoader(), AppComposition.FileManagerState, AppComposition.OperationLock );

	private readonly CancellationTokenSource _leaveCts = new();
	private readonly Dictionary<TreeViewNode, Task> _expandingFolders = [];
	private bool _quietSelection;
	private bool _themeSubscribed;
	private bool _left;
	private GraphDetailTab _selectedDetailTab = GraphDetailTab.History;
	private TreeViewNode? _selectedFolderNode;

	private TreeView FolderTree => GraphFoldersCard.Tree;

	public DependencyGraphView()
	{
		InitializeComponent();
		GraphFoldersCard.BreadcrumbTarget = ViewModel.BreadcrumbPath;

		GraphTheme initialTheme = AppComposition.Theme.GraphTheme;
		Graph.Theme = initialTheme;
		ViewModel.SetCurrentTheme( initialTheme );
		ViewModel.SetSelectedDetailTab( _selectedDetailTab, reloadIfOpen: false );
		ToggleFoldersPaneBtn.IsChecked = UIStorage.WorkspaceLayout.ShowGraphFoldersPane;
		ToggleFilesPaneBtn.IsChecked = UIStorage.WorkspaceLayout.ShowGraphFilesPane;
		ApplyGraphPaneLayout();

		Unloaded += OnUnloaded;
		ViewModel.GraphArranged += OnGraphArranged;
		ViewModel.SelectEntryInListRequested += OnSelectEntryInListRequested;
		ViewModel.ClearEntryListSelectionRequested += () => SetEntrySelectionQuietly( [] );
		ViewModel.ZoomRequested += factor => Graph.ZoomBy( factor );
		ViewModel.FitRequested += () => Graph.Fit();

		this.FolderTree.SelectionChanged += this.OnFolderSelectionChanged;
		this.GraphFoldersCard.NodeExpansionChanged += this.OnFolderNodeExpansionChanged;
		this.FolderBreadcrumb.ItemClicked += this.FolderBreadcrumb_ItemClicked;
		EntryList.SelectionChanged += ( _, _ ) => OnEntrySelectionChanged();
		SelectAll.Checked += ( _, _ ) => SetAllSelected( true );
		SelectAll.Unchecked += ( _, _ ) => SetAllSelected( false );
		Graph.ZoomChanged += ViewModel.UpdateZoom;
		Graph.NodeSelected += OnGraphNodeSelected;
		Graph.NodeInvoked += ViewModel.FocusNode;
		Graph.NodeContextRequested += OnGraphContextRequested;

		KeyboardAccelerator escape = new() { Key = VirtualKey.Escape };
		escape.Invoked += ( _, e ) => {
			if( !this.ViewModel.IsDetailsOpen ) {
				return;
			}
			if( this.XamlRoot is { } root && VisualTreeHelper.GetOpenPopupsForXamlRoot( root ).Count > 0 ) {
				return;
			}
			e.Handled = true;
			this.ViewModel.CloseDetails();
		};
		this.KeyboardAccelerators.Add( escape );
	}

	// ------------------------------------------------------------------ smoke test / public surface

	public GraphDirection Direction => ViewModel.Direction;
	internal NodeGraphView GraphView => Graph;
	internal IReadOnlyList<GraphEntryItem> Entries => ViewModel.Entries;
	internal TreeView Folders => FolderTree;
	internal IReadOnlyList<int> Roots => ViewModel.Roots;
	internal Task? PendingLoad => ViewModel.PendingLoad;
	internal bool DetailsOpen => ViewModel.IsDetailsOpen;
	internal Task? DetailsLoad => ViewModel.DetailsLoad;
	internal string DetailsText => ViewModel.DetailsText;
	internal RangeObservableCollection<HistoryRow> HistoryRows => ViewModel.HistoryRows;
	internal RangeObservableCollection<ParentRow> ParentRows => ViewModel.ParentRows;
	internal RangeObservableCollection<ChildrenRow> ChildRows => ViewModel.ChildRows;

	internal Task OpenFolderAsync( TreeViewNode node )
		=> SelectFolderAndLoadAsync( node, ensureVisible: true, syncTreeSelection: true, debounce: false );

	internal void SelectEntries( params string[] names )
	{
		EntryList.SelectedItems.Clear();
		foreach( object item in EntryList.Items ) {
			if( item is GraphEntryItem e && names.Contains( e.Name, StringComparer.OrdinalIgnoreCase ) )
				EntryList.SelectedItems.Add( item );
		}
	}

	internal void SetSelectAll( bool selected ) => SelectAll.IsChecked = selected;
	internal void SetDirection( GraphDirection direction ) => ViewModel.Direction = direction;
	internal void CloseDetailsForTest() => ViewModel.CloseDetails();

	internal void ShowDetailTab( string header )
	{
		GraphDetailTab tab = ResolveDetailTab( header: header );
		_selectedDetailTab = tab;
		if( DetailTabs is { IsLoaded: true } tabs && tabs.SelectTabByHeader( header ) )
			return;
		ViewModel.SetSelectedDetailTab( tab, reloadIfOpen: ViewModel.IsDetailsOpen );
	}

	// ------------------------------------------------------------------ lifecycle

	protected override void OnNavigatedTo( NavigationEventArgs e )
	{
		base.OnNavigatedTo( e );
		_left = false;
		SetThemeSubscription( true );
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
		this.Loaded -= this.OnLoaded;
		this.Unloaded -= this.OnUnloaded;
		this.GraphFoldersCard.NodeExpansionChanged -= this.OnFolderNodeExpansionChanged;
		this._expandingFolders.Clear();
		this.SetThemeSubscription( false );
		Graph.CancelPendingRenders();
		ViewModel.SaveNavigationState( _selectedFolderNode?.LinkedData.FullPath );
		ViewModel.GraphArranged -= OnGraphArranged;
		ViewModel.SelectEntryInListRequested -= OnSelectEntryInListRequested;
		CtsHelper.CancelAndDispose( _leaveCts );
		ViewModel.Dispose();
	}

	private void SetThemeSubscription( bool subscribe )
	{
		if( _themeSubscribed == subscribe )
			return;
		_themeSubscribed = subscribe;
		if( subscribe )
			AppComposition.Theme.ThemeChanged += OnThemeChanged;
		else
			AppComposition.Theme.ThemeChanged -= OnThemeChanged;
	}

	// ------------------------------------------------------------------ tree & entry loading

	private void OnLoaded( object sender, RoutedEventArgs e )
	{
		Loaded -= OnLoaded;
		bool restoreGraph = AppComposition.FileManagerState.PendingGraphRoots is null && ViewModel.SelectedRootIds.Count > 0;
		ViewModel.PendingLoad = LoadTreeAfterLayoutAsync( restoreGraph );
	}

	private async Task LoadTreeAfterLayoutAsync( bool restoreGraphAfterTree )
	{
		Task graphTask = Task.CompletedTask;
		try {
			ViewModel.IsTreeLoading = true;
			if( !await CtsHelper.DelayAsync( AppComposition.FileManagerState.Tree is null ? 30 : 16, _leaveCts.Token ) || _left )
				return;
			graphTask = StartInitialGraphTask( restoreGraphAfterTree );
			await LoadTreeAsync();
		} catch( Exception ex ) when( ex is OperationCanceledException or ObjectDisposedException ) {
		} catch( Exception ex ) {
			HackLogger.Warn( LogCategory, $"Loading dependency graph tree failed: {ex.Message}", ex );
		} finally {
			if( !_left )
				ViewModel.IsTreeLoading = false;
		}
		await graphTask;
	}

	private Task StartInitialGraphTask( bool restoreGraph )
	{
		if( AppComposition.FileManagerState.TakePendingGraphRoots() is { Count: > 0 } pendingRoots ) {
			ViewModel.SetRoots( pendingRoots );
			return ViewModel.PendingLoad ?? Task.CompletedTask;
		}
		return restoreGraph ? ViewModel.RestoreGraphViewAsync() : Task.CompletedTask;
	}

	private async Task LoadTreeAsync()
	{
		CancellationToken token = _leaveCts.Token;
		if( IsAborted( token ) || await ViewModel.LoadDirectoryTreeAsync() is not { } root || IsAborted( token ) )
			return;

		TreePlanNode? plan = await Task.Run( () =>
			token.IsCancellationRequested
				? null
				: this.ViewModel.ReadTreeLocked( currentRoot => TreeRules.TryBuildPlan( currentRoot ?? root, token: token ) ),
			token );
		if( plan is null || IsAborted( token ) )
			return;
		await DirectoryTreeBuilder.BuildSlicedAsync( FolderTree, plan, sliceBudgetMs: 4, token );
		if( !await YieldIfTreeReadyAsync( token ) )
			return;

		TreeViewNode first = FolderTree.RootNodes[ 0 ];
		first.LinkedData.IsExpanded = true;
		if( !await YieldIfTreeReadyAsync( token ) )
			return;

		if( _selectedFolderNode is not null || FolderTree.SelectedNode is not null ) {
			ApplyPendingGraphRootsIfAny();
			return;
		}

		string? path = this.ViewModel.SavedFolderPath ?? AppComposition.FileManagerState.SelectedPath;
		TreeViewNode? target = path is null ? null : this.FolderTree.FindTreeNode( path )?.Node;
		if( target is null && !string.IsNullOrEmpty( path ) ) {
			string[] segments = PwaPaths.Segments( path );
			if( segments.Length > 0 ) {
				await this.ViewModel.EnsureDirectoryPathLoadedAsync( segments, token );
				if( !await this.YieldIfTreeReadyAsync( token ) ) {
					return;
				}
				target = await this.MaterializePathInTreeAsync( this.FolderTree.RootNodes[ 0 ], segments, token );
				if( this.IsAborted( token ) ) {
					return;
				}
			}
		}
		target ??= first;
		this.SyncFolderSelection( target );
		this.FolderTree.SelectedNode = target;
		target.LinkedData.EnsureVisible( this.FolderTree );
		this.GraphFoldersCard.RefreshBranchGuides();

		if( !await YieldIfActiveAsync( token ) || !ReferenceEquals( _selectedFolderNode, target ) )
			return;
		await ViewModel.LoadEntriesAsync( target.LinkedData.DirectoryId );
		if( !await YieldIfActiveAsync( token ) || !ReferenceEquals( _selectedFolderNode, target ) )
			return;

		if( !ApplyPendingGraphRootsIfAny() && ViewModel.SelectedRootIds is { Count: > 0 } keptRoots )
			SelectEntriesQuietly( keptRoots );
	}

	private bool ApplyPendingGraphRootsIfAny()
	{
		if( _left || AppComposition.FileManagerState.TakePendingGraphRoots() is not { Count: > 0 } roots )
			return false;
		SelectEntriesQuietly( roots );
		ViewModel.SetRoots( roots );
		return true;
	}

	private bool IsAborted( CancellationToken token ) => _left || token.IsCancellationRequested;

	private async Task<bool> YieldIfActiveAsync( CancellationToken token )
	{
		if( IsAborted( token ) )
			return false;
		return await UiDispatcher.TryYieldSliceAsync( token ) && !IsAborted( token );
	}

	private async Task<bool> YieldIfTreeReadyAsync( CancellationToken token )
		=> FolderTree.RootNodes.Count > 0 && await YieldIfActiveAsync( token ) && FolderTree.RootNodes.Count > 0;

	// ------------------------------------------------------------------ selection & details

	private void SyncSelectAllState()
		=> SelectAll.IsChecked = ViewModel.Entries.Count > 0 && EntryList.SelectedItems.Count == ViewModel.Entries.Count;

	private void SetEntrySelectionQuietly( IEnumerable<object> items, object? scrollTo = null )
		=> UiGuards.RunSuppressed( ref _quietSelection, () => {
			EntryList.SelectedItems.Clear();
			foreach( object item in items )
				EntryList.SelectedItems.Add( item );
			SyncSelectAllState();
			if( scrollTo is not null )
				EntryList.ScrollIntoView( scrollTo );
		} );

	private void SelectEntriesQuietly( IReadOnlyList<int> ids )
	{
		HashSet<int> wanted = [ .. ids ];
		List<GraphEntryItem> matches = [ .. ViewModel.Entries.Where( item => wanted.Contains( item.Id ) ) ];
		SetEntrySelectionQuietly( matches, scrollTo: matches.FirstOrDefault() );
	}

	private void SetAllSelected( bool selected )
	{
		if( _quietSelection )
			return;
		SetEntrySelectionQuietly( selected ? EntryList.Items : [] );
		OnEntrySelectionChanged();
	}

	private void OnEntrySelectionChanged()
	{
		if( _quietSelection )
			return;
		List<int> ids = [ .. EntryList.SelectedItems.ExtractSelected<GraphEntryItem>().Select( static e => e.Id ) ];
		UiGuards.RunSuppressed(
			ref _quietSelection,
			() => SelectAll.IsChecked = ids.Count > 0 && ids.Count == ViewModel.Entries.Count );
		ViewModel.SetRoots( ids, debounce: true );
	}

	private void OnSelectEntryInListRequested( GraphEntryItem listed )
		=> SetEntrySelectionQuietly( [ listed ], scrollTo: listed );

	private void OnGraphNodeSelected( GraphNode? node )
	{
		ViewModel.UpdateStatus( node );
		_ = ShowDetailsSafeAsync( node );
	}

	private void OnGraphArranged( GraphLayoutResult arranged, GraphTheme theme )
	{
		if( _left )
			return;
		Graph.Show( arranged, theme );
		if( !TryReselectOpenDetailNode() )
			ViewModel.CloseDetails();
		ViewModel.UpdateStatus( Graph.SelectedNode );
	}

	private bool TryReselectOpenDetailNode()
	{
		if( ViewModel.DetailNode is not { } open || !Graph.SelectNode( open.Id ) )
			return false;
		ViewModel.InfoHeaderBrush.Color = Graph.HeaderColor( open );
		Graph.EnsureVisible( open.Id, DetailPanelSpace );
		return true;
	}

	private async Task ShowDetailsSafeAsync( GraphNode? node )
	{
		try {
			if( _left )
				return;
			if( node is null ) {
				ViewModel.CloseDetails();
				return;
			}
			if( DetailTabs is { SelectedTabItem: null } tabs ) {
				tabs.SelectTabByIndex( ( int )_selectedDetailTab );
				ViewModel.SetSelectedDetailTab( ResolveDetailTab( name: tabs.SelectedTabName ), reloadIfOpen: false );
			}
			Task detailsTask = ViewModel.ShowDetailsAsync( node, Graph.HeaderColor( node ) );
			Graph.EnsureVisible( node.Id, DetailPanelSpace );
			await detailsTask;
		} catch( OperationCanceledException ) {
		} catch( Exception ex ) {
			HackLogger.Warn( LogCategory, $"Showing node details failed: {ex.Message}", ex );
		}
	}

	private void DetailTabs_Loaded( object sender, RoutedEventArgs e )
		=> DetailTabs?.SelectTabByIndex( ( int )_selectedDetailTab );

	private void DetailTabs_SelectionChanged( string? tabName, bool _ )
	{
		if( tabName is null || DetailTabs is not { IsLoaded: true } )
			return;
		GraphDetailTab tab = ResolveDetailTab( name: tabName );
		_selectedDetailTab = tab;
		ViewModel.SetSelectedDetailTab( tab );
	}

	// ------------------------------------------------------------------ theme & context menu

	private async void OnThemeChanged()
	{
		try {
			if( _left )
				return;
			GraphFoldersCard.SyncThemeBranchLines();

			GraphTheme theme = AppComposition.Theme.GraphTheme;
			GraphTheme prev = Graph.Theme;
			long expectedGen = ViewModel.BeginThemeUpdate( theme );
			GraphThemeTransition transition = GraphViewRules.EvaluateThemeTransition(
				prev, theme, ViewModel.ShownGraph.Nodes.Count, Graph.Layout.Nodes.Count );

			switch( transition.Kind ) {
				case GraphThemeTransitionKind.ApplyThemeOnly:
				Graph.Theme = theme;
				if( ViewModel.DetailNode is { } shown )
					ViewModel.InfoHeaderBrush.Color = Graph.HeaderColor( shown );
				break;
				case GraphThemeTransitionKind.RecolorSync:
				ApplyThemeLayout( Graph.Layout, theme );
				break;
				case GraphThemeTransitionKind.ArrangeAsync: {
					GraphLayoutResult? arranged = await ViewModel.ArrangeForThemeAsync( prev, theme, Graph.Layout );
					if( GraphViewRules.CanCommitThemeArrangement(
						_left, isCancelled: false, arranged, theme,
						AppComposition.Theme.GraphTheme, expectedGen, ViewModel.CurrentThemeGeneration ) ) {
						ApplyThemeLayout( arranged!, theme );
					}
					break;
				}
			}
		} catch( Exception ex ) {
			HackLogger.Warn( LogCategory, $"Refreshing graph theme failed: {ex.Message}", ex );
		}

		void ApplyThemeLayout( GraphLayoutResult layout, GraphTheme nextTheme )
		{
			Graph.Show( layout, nextTheme );
			TryReselectOpenDetailNode();
		}
	}

	private void OnGraphContextRequested( GraphNode? node, Point at )
	{
		if( _left || ViewModel.ShownGraph.Nodes.Count == 0 || ViewModel.IsOperationLocked )
			return;
		List<int> selected = [ .. Graph.SelectedIds ];
		MenuFlyout menu = new();
		List<(MenuFlyoutItem Item, Func<bool> CanExecute)> trackedItems = [];

		if( node is not null ) {
			AddItem(
				$"Show only paths to {node.Name}",
				"\uE8AD",
				() => _ = ViewModel.ShowPathsTo( [ node.Id ] ),
				() => GraphViewRules.CanShowPathsToNode( node, ViewModel.PathTargets, ViewModel.IsOperationLocked ) );
		}

		if( selected.Count > 1 || ( selected.Count == 1 && selected[ 0 ] != node?.Id ) ) {
			string label = selected.Count == 1
				? "Show only paths to the selected file"
				: $"Show only paths to the {selected.Count} selected files";
			AddItem(
				label,
				"\uE8AD",
				() => _ = ViewModel.ShowPathsTo( selected ),
				() => GraphViewRules.CanShowPathsToSelection( selected, ViewModel.PathTargets, ViewModel.IsOperationLocked ) );
		}

		if( ViewModel.IsPathFocused ) {
			AddItem(
				"Show the whole graph",
				"\uE9A6",
				() => ViewModel.ShowFullGraphCommand.Execute( null ),
				() => GraphViewRules.CanShowFullGraph( ViewModel.IsPathFocused, ViewModel.IsOperationLocked ) );
		}

		if( node is not null ) {
			if( menu.Items.Count > 0 )
				menu.Items.Add( new MenuFlyoutSeparator() );
			AddItem(
				"Show the graph around this file",
				"\uE8A7",
				() => ViewModel.FocusNode( node ),
				() => GraphViewRules.CanFocusNode( node, ViewModel.Roots, ViewModel.IsOperationLocked ) );
			AddItem(
				"Show in file manager",
				"\uE8B7",
				() => _ = ViewModel.LocateNodeAsync( node ),
				() => GraphViewRules.CanLocateNode( node, ViewModel.IsOperationLocked ) );
		}

		if( menu.Items.Count == 0 )
			return;

		menu.Opening += ( _, _ ) => RefreshMenuItems();
		RefreshMenuItems();
		menu.ShowAt( Graph, new FlyoutShowOptions { Position = at } );

		void AddItem( string text, string glyph, Action onClick, Func<bool> canExecute )
		{
			MenuFlyoutItem item = new()
			{
				Text = text,
				Icon = new FontIcon { Glyph = glyph },
				IsEnabled = canExecute(),
			};
			item.Click += ( _, _ ) => onClick();
			menu.Items.Add( item );
			trackedItems.Add( (item, canExecute) );
		}

		void RefreshMenuItems()
		{
			for( int i = 0; i < trackedItems.Count; i++ ) {
				(MenuFlyoutItem item, Func<bool> canExecute) = trackedItems[ i ];
				bool enabled = canExecute();
				if( item.IsEnabled != enabled )
					item.IsEnabled = enabled;
			}
		}
	}

	// ------------------------------------------------------------------ folder & pane event handlers

	private void OnFolderNodeExpansionChanged( TreeViewNode? node, bool expanded )
	{
		if( node is null || !expanded || this._left ) {
			return;
		}
		if( node.Children.Count == 0 && node.HasUnrealizedChildren ) {
			_ = this.EnsureFolderLayerMaterializedAsync( node );
		}
	}

	private Task EnsureFolderLayerMaterializedAsync( TreeViewNode node )
	{
		if( this._left || string.IsNullOrEmpty( node.LinkedData.FullPath ) ) {
			return Task.CompletedTask;
		}
		if( this._expandingFolders.TryGetValue( node, out Task? inFlight ) ) {
			return inFlight;
		}
		Task task = this.ExpandFolderLayerCoreAsync( node );
		if( !task.IsCompleted ) {
			this._expandingFolders[ node ] = task;
		}
		return task;
	}

	private async Task ExpandFolderLayerCoreAsync( TreeViewNode node )
	{
		TreeData nodeData = node.LinkedData;
		string? fullPath = nodeData.FullPath;
		if( string.IsNullOrEmpty( fullPath ) ) {
			return;
		}

		CancellationToken token = this._leaveCts.Token;
		try {
			DirectoryNode? updatedParent = await this.ViewModel.LoadDirectoryLayerAsync( fullPath, token );
			if( this.IsAborted( token ) || updatedParent is null ) {
				return;
			}
			IReadOnlyList<TreePlanNode> childPlans = this.ViewModel.ReadTreeLocked( _ =>
				TreeRules.BuildChildrenPlan(
					updatedParent,
					fullPath,
					Math.Max( 0, node.Depth ),
					nodeData.IsLastSibling,
					nodeData.AncestorContinuations,
					expandedPaths: null,
					token ) );
			if( this.IsAborted( token ) ) {
				return;
			}
			await DirectoryTreeBuilder.PopulateChildrenLayerAsync( this.FolderTree, node, childPlans, sliceBudgetMs: 4, token );
			if( !this.IsAborted( token ) ) {
				this.GraphFoldersCard.RefreshBranchGuides();
			}
		} catch( OperationCanceledException ) {
		} catch( ObjectDisposedException ) {
		} catch( Exception ex ) {
			HackLogger.Warn( LogCategory, $"Expanding folder '{fullPath}' failed: {ex.Message}", ex );
		} finally {
			this._expandingFolders.Remove( node );
		}
	}

	private async Task<TreeViewNode?> MaterializePathInTreeAsync(
		TreeViewNode rootNode,
		IReadOnlyList<string> segments,
		CancellationToken token )
	{
		TreeViewNode current = rootNode;
		for( int i = 0; i < segments.Count; i++ ) {
			if( this.IsAborted( token ) ) {
				return null;
			}
			string part = segments[ i ];
			TreeViewNode? next = FindChildByName( current, part );
			if( next is null ) {
				await this.EnsureFolderLayerMaterializedAsync( current );
				if( this.IsAborted( token ) ) {
					return null;
				}
				next = FindChildByName( current, part );
			}
			if( next is null ) {
				return current;
			}
			if( !current.IsExpanded ) {
				current.LinkedData.IsExpanded = true;
			}
			current = next;
		}
		return current;
	}

	private static TreeViewNode? FindChildByName( TreeViewNode parent, string name )
	{
		for( int i = 0; i < parent.Children.Count; i++ ) {
			TreeViewNode candidate = parent.Children[ i ];
			if( string.Equals( candidate.LinkedData.Name, name, StringComparison.OrdinalIgnoreCase ) ) {
				return candidate;
			}
		}
		return null;
	}

	private void OnFolderSelectionChanged( TreeView sender, TreeViewSelectionChangedEventArgs args )
	{
		TreeViewNode? node = args.AddedItems.FirstOrDefault() switch
		{
			TreeViewNode tvn => tvn,
			TreeData data => data.Node,
			_ => null,
		};
		if( node is not null && !ReferenceEquals( node, _selectedFolderNode ) )
			_ = SelectFolderAndLoadAsync( node, ensureVisible: false, syncTreeSelection: false, debounce: true );
	}

	private void FolderBreadcrumb_ItemClicked( BreadcrumbBar sender, BreadcrumbBarItemClickedEventArgs args )
	{
		if( args.Item is TreeData { Node: { } node } && !ReferenceEquals( node, _selectedFolderNode ) )
			_ = SelectFolderAndLoadAsync( node, ensureVisible: true, syncTreeSelection: true, debounce: false );
	}

	private Task SelectFolderAndLoadAsync( TreeViewNode node, bool ensureVisible, bool syncTreeSelection, bool debounce )
	{
		SyncFolderSelection( node );
		if( syncTreeSelection )
			FolderTree.SelectedNode = node;
		if( ensureVisible )
			node.LinkedData.EnsureVisible( FolderTree );
		return ViewModel.PendingLoad = ViewModel.LoadEntriesAsync( node.LinkedData.DirectoryId, debounce );
	}

	private void SyncFolderSelection( TreeViewNode? node )
	{
		_selectedFolderNode = node;
		GraphFoldersCard.SyncSelection( node );
	}

	private void DirectionChip_Click( object sender, RoutedEventArgs e )
	{
		if( sender is FrameworkElement { Tag: string tag } && Enum.TryParse( tag, out GraphDirection direction ) )
			ViewModel.Direction = direction;
		DirectionChildrenChip.IsChecked = ViewModel.IsChildrenDirection;
		DirectionParentsChip.IsChecked = ViewModel.IsParentsDirection;
		DirectionBothChip.IsChecked = ViewModel.IsBothDirection;
	}

	private void ApplyGraphPaneLayout()
	{
		var layout = UIStorage.WorkspaceLayout;
		ApplyPane( GraphFoldersCard, GraphFoldersSplitter, GraphFoldersCol, ToggleFoldersPaneBtn.IsChecked == true, layout.GraphFoldersWidth );
		ApplyPane( GraphFilesCard, GraphFilesSplitter, GraphFilesCol, ToggleFilesPaneBtn.IsChecked == true, layout.GraphFilesWidth );
	}

	private static void ApplyPane(
		FrameworkElement card,
		PaneSplitter splitter,
		ColumnDefinition col,
		bool visible,
		double savedWidth )
	{
		Visibility visibility = visible.ToVisibility();
		card.Visibility = visibility;
		splitter.Visibility = visibility;
		col.Width = visible ? new GridLength( Math.Clamp( savedWidth, MinPaneWidth, MaxPaneWidth ) ) : new GridLength( 0 );
	}

	private void ToggleSidePanes_Click( object sender, RoutedEventArgs e )
	{
		UIStorage.WorkspaceLayout.ShowGraphFoldersPane = ToggleFoldersPaneBtn.IsChecked == true;
		UIStorage.WorkspaceLayout.ShowGraphFilesPane = ToggleFilesPaneBtn.IsChecked == true;
		ApplyGraphPaneLayout();
		UIStorage.SaveSafe();
	}

	private void GraphFoldersSplitter_DragDelta( double delta )
		=> ApplyPaneWidth( GraphFoldersCol, delta, static w => UIStorage.WorkspaceLayout.GraphFoldersWidth = w );

	private void GraphFilesSplitter_DragDelta( double delta )
		=> ApplyPaneWidth( GraphFilesCol, delta, static w => UIStorage.WorkspaceLayout.GraphFilesWidth = w );

	private static void ApplyPaneWidth( ColumnDefinition col, double delta, Action<double> saveWidth )
	{
		double next = Math.Clamp( col.Width.Value + delta, MinPaneWidth, MaxPaneWidth );
		col.Width = new GridLength( next );
		saveWidth( next );
	}

	private void GraphSplitter_DragCompleted() => UIStorage.SaveSafe();

	private static GraphDetailTab ResolveDetailTab( string? header = null, string? name = null )
	{
		int index = header is not null
			? Array.IndexOf( DetailTabHeaders, header )
			: name is not null ? Array.IndexOf( EntryDetailStore.TabNames, name ) : -1;
		return index >= 0 ? ( GraphDetailTab )index : GraphDetailTab.History;
	}
}