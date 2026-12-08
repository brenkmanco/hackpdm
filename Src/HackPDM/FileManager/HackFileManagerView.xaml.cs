using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Controls;
using HackPDM.Core.Configuration;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.Infrastructure;
using HackPDM.Settings;
using HackPDM.Storage;
using HackPDM.Windowing;

using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;

using WinUI.TableView;

using TableView = WinUI.TableView.TableView;
using TreeView = Microsoft.UI.Xaml.Controls.TreeView;

namespace HackPDM.FileManager;

/// <summary>
/// View for <see cref="HackFileManagerViewModel"/>. Delegates layout, columns, tree, grouping,
/// badges, and preview/PiP concerns to dedicated controllers while keeping XAML and automation contracts intact.
/// </summary>
public sealed partial class HackFileManagerView : Page
{
	public HackFileManagerViewModel ViewModel { get; } = AppComposition.CreateFileManager();

	/// <summary>Folders from the root to the selected one, shown in the breadcrumb bar.</summary>
	public RangeObservableCollection<TreeData> BreadcrumbPath { get; } = [];

	// TreeView items are built as nodes (see DirectoryTreeBuilder); this source stays empty.
	private readonly ObservableCollection<TreeData> _treeItems = [];
	private readonly CancellationTokenSource _leaveCts = new();

	private LayoutController? _layoutController;
	private ColumnController? _columnController;
	private EntryListController? _entryListController;
	private FolderBadgeController? _badgeController;
	private TreeController? _treeController;
	private PreviewPipController? _previewController;

	private bool _loaded;
	private bool _left;
	private bool _restorePending = true;
	private int _copyFeedbackVersion;
	private bool _changesTabWired;
	private bool _parentsTableWired;
	private bool _childrenTableWired;

	public TreeViewNode? LastSelectedNode
	{
		get => _treeController?.LastSelectedNode;
		set
		{
			if( _treeController is not null )
				_treeController.LastSelectedNode = value;
		}
	}

	public Task? TreeSelectionTask => _treeController?.TreeSelectionTask;

	internal int BadgesShown => _badgeController?.BadgesShown ?? 0;

	public HackFileManagerView()
	{
		InitializeComponent();
		EnsureLayoutAndPreviewControllers();
		Loaded += OnLoaded;
		Unloaded += OnUnloaded;
	}

	internal Task SelectEntriesForAutomationAsync( IReadOnlyList<EntryRow> rows )
	{
		if( _entryListController is not null )
			return _entryListController.SelectEntriesForAutomationAsync( rows );

		ViewModel.SelectedEntries = rows;
		return ViewModel.ShowEntryDetailsAsync( rows.Count == 1 ? rows[ 0 ] : null );
	}

	protected override void OnNavigatedTo( NavigationEventArgs e )
	{
		base.OnNavigatedTo( e );
		_left = false;
		if( !_loaded )
		{
			Loaded -= OnLoaded;
			Loaded += OnLoaded;
		}
	}

	protected override void OnNavigatedFrom( NavigationEventArgs e )
	{
		Leave();
		base.OnNavigatedFrom( e );
	}

	private void OnLoaded( object sender, RoutedEventArgs e )
	{
		Loaded -= OnLoaded;
		_ = LoadHackManAsync();
	}

	private void OnUnloaded( object sender, RoutedEventArgs e ) => Leave();

	private void Leave()
	{
		if( _left )
			return;

		_columnController?.SaveColumnSettings();
		ViewModel.FlushPendingSettingsSave();
		UIStorage.SaveSafe();
		_left = true;

		Loaded -= OnLoaded;
		Unloaded -= OnUnloaded;
		KeyDown -= HackFileManagerView_KeyDown;
		ListTabs.SelectionChanged -= ListTabs_SelectionChanged;
		if( VersionTabs is not null )
			VersionTabs.SelectionChanged -= VersionTabs_SelectionChanged;

		_columnController?.Detach();
		_badgeController?.StopAll();
		_treeController?.Dispose();
		_entryListController?.Dispose();
		_previewController?.Dispose();

		try { _leaveCts.Cancel(); }
		finally { _leaveCts.Dispose(); }

		ViewModel.RefreshRequested -= OnRefreshRequested;
		ViewModel.GroupingChanged -= OnGroupingChanged;
		ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
		ViewModel.TreeLoaded -= OnTreeLoadedAsync;
		ViewModel.LocateRequested -= OnLocateRequestedAsync;
		ViewModel.FolderChanged -= OnFolderChanged;
		ViewModel.LiveBatchApplying -= OnLiveBatchApplying;
		ViewModel.RowsReplaced -= OnRowsReplaced;
		ViewModel.GraphRequested -= OnGraphRequested;
		AppComposition.Theme.ThemeChanged -= OnThemeChanged;
		ViewModel.Dispose();
	}

	private async Task LoadHackManAsync()
	{
		if( _loaded || _left )
			return;
		_loaded = true;

		OdooDirectoryTree.ItemsSource = _treeItems;

		if( !await YieldIfActiveAsync() )
			return;

		ViewModel.IsFlatTableLoaded = true;
		EnsureFound( OdooEntryList, nameof( OdooEntryList ) );

		if( !await YieldIfActiveAsync() )
			return;

		ViewModel.IsGroupedListLoaded = true;
		EnsureFound( GroupedEntryContainer, nameof( GroupedEntryContainer ) );

		if( !await YieldIfActiveAsync() )
			return;

		EnsureInspectorLoaded();

		if( !await YieldIfActiveAsync() )
			return;

		ViewModel.IsHistoryTabLoaded = true;
		EnsureFound( OdooHistory, nameof( OdooHistory ) );

		EnsureControllers();

		// F9: apply column settings after construction and yield before heavy layout/tree steps
		_columnController!.Attach( OdooEntryList!, EntryGroupBy, GroupByToolbarFlyout, ViewModel.GroupByCommand );

		// S3-19: restore detail tab BEFORE attaching VersionTabs.SelectionChanged
		if( VersionTabs is { } versionTabs )
		{
			if( versionTabs.TabItems.OfType<TabViewItem>().FirstOrDefault( t => t.Name == ViewModel.SelectedDetailTab ) is { } keptTab )
			{
				EnsureDetailTabLoaded( keptTab );
				versionTabs.SelectedItem = keptTab;
			}
			else
			{
				TabViewItem? initialTab = versionTabs.SelectedItem as TabViewItem;
				ViewModel.SelectedDetailTab = initialTab?.Name;
				EnsureDetailTabLoaded( initialTab );
			}
			versionTabs.SelectionChanged += VersionTabs_SelectionChanged;
		}

		if( !await YieldIfActiveAsync() )
			return;

		_entryListController!.Initialize();
		_entryListController.OnGroupingChanged();

		if( !await YieldIfActiveAsync() )
			return;

		_layoutController!.ApplyWorkspaceLayout();

		if( !await YieldIfActiveAsync() )
			return;

		WireEvents();

		BranchLinesToggleButton.IsChecked = AppComposition.Theme.ShowTreeBranchLines;
		if( HackApp.Window?.AppWindow.Presenter is OverlappedPresenter presenter )
			Anchor.IsChecked = presenter.IsAlwaysOnTop;
		TreeBranchGuides.RefreshTree( OdooDirectoryTree, showLines: AppComposition.Theme.ShowTreeBranchLines );

		ViewModel.IsTreeLoading = true;
		(IReadOnlyList<string> Segments, string? FileName, bool NotifyOnFailure)? pendingLocate = ViewModel.Activate();
		await LoadTreeAfterLayoutAsync( pendingLocate );
	}

	private async Task<bool> YieldIfActiveAsync()
	{
		await UiDispatcher.YieldSliceAsync( _leaveCts.Token );
		return !_left;
	}

	private void EnsureFound( object? element, string xamlName )
	{
		if( element is null )
			_ = FindName( xamlName );
	}

	private void EnsureInspectorLoaded()
	{
		if( ViewModel.IsInspectorLoaded && VersionTabs is not null && PreviewWell is not null )
			return;
		ViewModel.IsInspectorLoaded = true;
		EnsureFound( VersionTabs, nameof( VersionTabs ) );
		EnsureFound( PreviewWell, nameof( PreviewWell ) );
	}

	private void EnsureLayoutAndPreviewControllers()
	{
		_layoutController ??= new LayoutController(
			new LayoutControls
			{
				WorkspaceGrid = WorkspaceGrid,
				FoldersPaneCard = FoldersPaneCard,
				FoldersSplitter = FoldersSplitter,
				EntriesPaneCard = EntriesPaneCard,
				InspectorSplitter = InspectorSplitter,
				DetailsAndPreviewHost = DetailsAndPreviewHost,
				DetailsPaneCard = DetailsPaneCard,
				PreviewPaneCard = PreviewPaneCard,
				DetailsPreviewSplitter = DetailsPreviewSplitter,
				ToggleFolderPaneButton = ToggleFolderPaneButton,
				MenuShowFolders = MenuShowFolders,
				MenuShowDetails = MenuShowDetails,
				MenuShowPreview = MenuShowPreview,
				DockDropOverlay = DockDropOverlay,
				ZoneLeft = ZoneLeft,
				ZoneRight = ZoneRight,
				ZoneBottom = ZoneBottom,
				ZoneSwapPreview = ZoneSwapPreview,
			},
			ViewModel.ScheduleSettingsSave );

		_previewController ??= new PreviewPipController(
			ViewModel,
			() => OdooEntryImage,
			() => OdooHistory,
			() => OdooParents,
			() => OdooChildren,
			() => _left );
	}

	private void EnsureControllers()
	{
		EnsureInspectorLoaded();
		EnsureLayoutAndPreviewControllers();

		_columnController ??= new ColumnController( () => _left, ViewModel.ScheduleSettingsSave );
		_badgeController ??= new FolderBadgeController();
		_entryListController ??= new EntryListController(
			ViewModel,
			OdooEntryList,
			GroupedEntryList,
			GroupedEntryContainer,
			_leaveCts,
			() => _left,
			OpenSelectedEntries );
		_treeController ??= new TreeController(
			ViewModel,
			new TreeControls
			{
				Tree = OdooDirectoryTree,
				FilterBox = FolderFilterBox,
				ClearFilterButton = ClearFilterButton,
				EmptyFilterPanel = EmptyTreeFilterPanel,
				SummaryText = TreeSummaryText,
				NavigateUpButton = NavigateUpButton,
				CopyPathButton = CopyPathButton,
				SubfolderMenuButton = SubfolderMenuButton,
				SubfolderMenuLabel = SubfolderMenuLabel,
				CurrentFolderOriginPill = CurrentFolderOriginPill,
				CurrentFolderOriginDot = CurrentFolderOriginDot,
				CurrentFolderOriginText = CurrentFolderOriginText,
				BreadcrumbPath = BreadcrumbPath,
			},
			_entryListController,
			_badgeController,
			_leaveCts,
			() => _left,
			() =>
			{
				bool pending = _restorePending;
				_restorePending = false;
				return pending;
			},
			DispatcherQueue );
	}

	private void WireEvents()
	{
		ViewModel.RefreshRequested += OnRefreshRequested;
		ViewModel.GroupingChanged += OnGroupingChanged;
		ViewModel.PropertyChanged += OnViewModelPropertyChanged;
		ViewModel.TreeLoaded += OnTreeLoadedAsync;
		ViewModel.LocateRequested += OnLocateRequestedAsync;
		ViewModel.FolderChanged += OnFolderChanged;
		ViewModel.LiveBatchApplying += OnLiveBatchApplying;
		ViewModel.RowsReplaced += OnRowsReplaced;
		ViewModel.GraphRequested += OnGraphRequested;
		AppComposition.Theme.ThemeChanged += OnThemeChanged;

		OdooDirectoryTree.SelectionChanged += ( s, e ) => _treeController?.HandleSelectionChanged( s, e );
		OdooDirectoryTree.Expanding += ( _, e ) => _treeController?.OnTreeNodeExpansionChanged( e.Node, true );
		OdooDirectoryTree.Collapsed += ( _, e ) => _treeController?.OnTreeNodeExpansionChanged( e.Node, false );
		OdooDirectoryTree.RightTapped += ( _, e ) => _treeController?.HandleRightTapped( e );
		OdooDirectoryTree.LostFocus += ( _, _ ) => _treeController?.HandleLostFocus();
		OdooDirectoryBreadcrumb.ItemClicked += OdooDirectoryBreadcrumb_ItemClicked;

		OdooEntryList.SelectionChanged += ( _, _ ) => _entryListController?.HandleFlatSelectionChanged();
		OdooEntryList.SelectionBatchCompleted += ( _, _ ) => _entryListController?.SyncEntryListSelection();
		OdooEntryList.Sorting += ( _, e ) => _entryListController?.HandleSorting( e );
		OnRowDoubleTapped( OdooEntryList, OpenSelectedEntries );
		OdooEntryList.ContainerContentChanging += EntryTable_ContainerContentChanging;
		ListTabs.SelectionChanged += ListTabs_SelectionChanged;
		EnsureChangesTabWired();

		GroupedEntryList.SelectionChanged += ( _, e ) => _entryListController?.HandleGroupedSelectionChanged( e );
		GroupedEntryList.ItemClick += ( _, e ) => _entryListController?.HandleGroupedItemClick( e, DispatcherQueue );
		GroupedEntryList.DoubleTapped += ( _, e ) => _entryListController?.HandleGroupedDoubleTapped( e );
		GroupedEntryList.RightTapped += ( _, e ) => _entryListController?.HandleGroupedRightTapped( e );

		WireTableSelection( OdooHistory, () => _previewController?.SyncHistorySelection() );
		OnRowDoubleTapped( OdooHistory, () => ExecuteIfAllowed( ViewModel.DownloadHistoryWithDependenciesCommand ) );
		EnsureDetailTablesWired();
		KeyDown += HackFileManagerView_KeyDown;

		// Keep fallback DoubleTapped on submenu headers while explicit MenuFlyoutItems handle single-click & keyboard (S3-11)
		EntryOpen.DoubleTapped += ( _, _ ) => ExecuteIfAllowed( ViewModel.OpenSelectedCommand );
		EntryDelete.DoubleTapped += ( _, _ ) => ExecuteIfAllowed( ViewModel.LocalDeleteSelectedCommand );
		TreeDownload.DoubleTapped += ( _, _ ) => ExecuteIfAllowed( ViewModel.GetLatestDirectoryCommand );
		TreeUndelete.DoubleTapped += ( _, _ ) => ExecuteIfAllowed( ViewModel.RestoreDirectoryCommand );
		HistoryDownload.DoubleTapped += ( _, _ ) => ExecuteIfAllowed( ViewModel.DownloadHistoryCommand );
		HistoryMove.DoubleTapped += ( _, _ ) => ExecuteIfAllowed( ViewModel.MoveHistoryToTempCommand );
	}

	private async Task LoadTreeAfterLayoutAsync( (IReadOnlyList<string> Segments, string? FileName, bool NotifyOnFailure)? pendingLocate )
	{
		try
		{
			await Task.Delay( ViewModel.HasKeptTree ? 16 : 30, _leaveCts.Token );
			if( _left )
				return;
			await ViewModel.LoadDirectoryTreeAsync();
			if( pendingLocate is { } loc && !_left && _treeController is not null )
				await _treeController.OnLocateRequestedAsync( loc.Segments, loc.FileName, loc.NotifyOnFailure );
		}
		catch( OperationCanceledException ) { }
		catch( ObjectDisposedException ) { }
		catch( Exception ex )
		{
			HackLogger.Error( "FileManager", $"Initial tree load failed: {ex.Message}", ex );
		}
	}

	internal void CaptureLayoutState() => _columnController?.SaveColumnSettings();

	private void OnRefreshRequested( FileManagerRefresh what )
	{
		if( ( what & FileManagerRefresh.Tree ) != 0 )
			_ = ViewModel.LoadDirectoryTreeAsync();
		if( ( what & FileManagerRefresh.Entries ) != 0 )
			_ = ReloadEntriesAsync();
	}

	private Task OnTreeLoadedAsync( DirectoryNode root )
		=> _treeController?.OnTreeLoadedAsync( root ) ?? Task.CompletedTask;

	private Task OnLocateRequestedAsync( IReadOnlyList<string> segmentsBelowRoot, string? fileName, bool notifyOnFailure )
		=> _treeController?.OnLocateRequestedAsync( segmentsBelowRoot, fileName, notifyOnFailure ) ?? Task.CompletedTask;

	private void OnGroupingChanged() => _entryListController?.OnGroupingChanged();
	private void OnLiveBatchApplying( bool applying ) => _entryListController?.OnLiveBatchApplying( applying );
	private void OnRowsReplaced( IReadOnlyDictionary<EntryRow, EntryRow?> replacements ) => _entryListController?.OnRowsReplaced( replacements );
	private static void OnGraphRequested() => AppComposition.Navigation.NavigateTo( NavigatePageMenu.DependencyGraph );

	private void OnFolderChanged( string treePath, LocalChangeKind kind )
		=> _badgeController?.ShowBadge( OdooDirectoryTree, treePath, kind, _left );

	private void OnViewModelPropertyChanged( object? sender, PropertyChangedEventArgs e )
	{
		if( e.PropertyName == nameof( HackFileManagerViewModel.Preview ) )
			_ = _previewController?.ShowPreviewAsync( ViewModel.Preview );
		else if( e.PropertyName == nameof( HackFileManagerViewModel.IsPreviewBusy ) )
			_previewController?.SyncPipPreview();
	}

	private async Task ReloadEntriesAsync()
	{
		if( _treeController is null )
			return;
		await _treeController.ReloadEntriesAsync();
		if( _left )
			return;
		if( _entryListController?.IsUsingGroupedList == true )
		{
			if( GroupedEntryList.SelectedItems.FirstSelected<EntryRow>() is { } groupedEntry )
				GroupedEntryList.ScrollIntoView( groupedEntry );
		}
		else if( OdooEntryList.SelectedItems is { Count: > 0 } items && items[ 0 ] is EntryRow entry )
		{
			OdooEntryList.ScrollIntoView( entry );
		}
	}

	private void EntryTable_ContainerContentChanging( ListViewBase sender, ContainerContentChangingEventArgs args )
	{
		if( args.ItemContainer is not Control container )
			return;
		if( args.InRecycleQueue )
		{
			container.ClearValue( Control.BackgroundProperty );
			return;
		}
		if( args.Item is EntryRow entry && StatusBrushes.ForTableRow( entry.Status ) is { } brush )
			container.Background = brush;
		else
			container.ClearValue( Control.BackgroundProperty );
	}

	private static void ExecuteIfAllowed( System.Windows.Input.ICommand command )
	{
		if( command.CanExecute( null ) )
			command.Execute( null );
	}

	private void OpenSelectedEntries()
	{
		if( ViewModel.SelectedEntries.Count > 0 )
			ExecuteIfAllowed( ViewModel.OpenSelectedCommand );
	}

	private static void OnRowDoubleTapped( TableView table, Action action )
		=> table.DoubleTapped += ( _, e ) =>
		{
			if( ( e.OriginalSource as DependencyObject ).FindAncestor<TableViewRow>( table ) is not null )
				action();
		};

	private void ListTabs_SelectionChanged( object sender, SelectionChangedEventArgs e )
	{
		bool isChanges = ReferenceEquals( ListTabs.SelectedItem, ChangesTab );
		ViewModel.IsChangesTabSelected = isChanges;
		if( isChanges )
		{
			ViewModel.IsChangesTabLoaded = true;
			EnsureChangesTabWired();
			_ = ViewModel.EnsureChangesListsPopulatedAsync();
		}
	}

	private void EnsureChangesTabWired()
	{
		if( _changesTabWired )
			return;
		if( HackChangesList is null )
			_ = FindName( nameof( ChangesTabContent ) );
		if( HackChangesList is { } localTable && OdooChangesList is { } remoteTable )
		{
			_changesTabWired = true;
			localTable.ContainerContentChanging += EntryTable_ContainerContentChanging;
			remoteTable.ContainerContentChanging += EntryTable_ContainerContentChanging;
			OnRowDoubleTapped( localTable, () => FocusEntryFromChanges( localTable.SelectedItem as EntryRow ) );
			OnRowDoubleTapped( remoteTable, () => FocusEntryFromChanges( remoteTable.SelectedItem as EntryRow ) );
		}
	}

	private static void WireTableSelection( EntryTableView table, Action sync )
	{
		table.SelectionChanged += ( _, _ ) =>
		{
			if( !table.IsUpdatingSelection )
				sync();
		};
		table.SelectionBatchCompleted += ( _, _ ) => sync();
	}

	private void EnsureDetailTabLoaded( TabViewItem? tab )
	{
		switch( tab?.Name )
		{
			case nameof( HistoryTab ):
				ViewModel.IsHistoryTabLoaded = true;
				EnsureFound( OdooHistory, nameof( OdooHistory ) );
				break;
			case nameof( ParentTab ):
				ViewModel.IsParentTabLoaded = true;
				EnsureFound( OdooParents, nameof( OdooParents ) );
				break;
			case nameof( ChildTab ):
				ViewModel.IsChildTabLoaded = true;
				EnsureFound( OdooChildren, nameof( OdooChildren ) );
				break;
			case nameof( PropertiesTab ):
				ViewModel.IsPropertiesTabLoaded = true;
				EnsureFound( OdooPropertiesTable, nameof( OdooPropertiesTable ) );
				break;
			case nameof( InfoTab ):
				ViewModel.IsInfoTabLoaded = true;
				EnsureFound( OdooInfoTable, nameof( OdooInfoTable ) );
				break;
		}
	}

	private void EnsureDetailTablesWired()
	{
		WireDetailTable( ref _parentsTableWired, ViewModel.IsParentTabLoaded, () => OdooParents, nameof( OdooParents ),
			() => _previewController?.SyncParentSelection(), OdooParents_DoubleTapped );
		WireDetailTable( ref _childrenTableWired, ViewModel.IsChildTabLoaded, () => OdooChildren, nameof( OdooChildren ),
			() => _previewController?.SyncChildrenSelection(), OdooChildren_DoubleTapped );
	}

	private void WireDetailTable(
		ref bool wired,
		bool isLoaded,
		Func<EntryTableView?> getTable,
		string name,
		Action sync,
		DoubleTappedEventHandler onDoubleTap )
	{
		if( wired )
			return;
		if( getTable() is null && isLoaded )
			_ = FindName( name );
		if( getTable() is not { } table )
			return;
		wired = true;
		WireTableSelection( table, sync );
		table.DoubleTapped += onDoubleTap;
	}

	private void VersionTabs_SelectionChanged( object sender, SelectionChangedEventArgs e )
	{
		TabViewItem? selectedTab = VersionTabs.SelectedItem as TabViewItem;
		ViewModel.SelectedDetailTab = selectedTab?.Name;
		EnsureDetailTabLoaded( selectedTab );
		EnsureDetailTablesWired();
		EntryRow? selected = ViewModel.SelectedEntries is [ { } single ] ? single : null;
		if( e.AddedItems.Count > 0 && selected is not null )
			_ = ViewModel.LoadSelectedDetailTabAsync( selected );
	}

	private void ExpandAllGroups_Click( object sender, RoutedEventArgs e ) => _entryListController?.ExpandAllGroups();
	private void CollapseAllGroups_Click( object sender, RoutedEventArgs e ) => _entryListController?.CollapseAllGroups();
	private void GroupedSortColumn_Click( object sender, RoutedEventArgs e ) => _entryListController?.HandleGroupedSortColumnClick( sender );

	private void OnThemeChanged()
	{
		bool show = AppComposition.Theme.ShowTreeBranchLines;
		if( BranchLinesToggleButton.IsChecked != show )
			BranchLinesToggleButton.IsChecked = show;
		TreeBranchGuides.RefreshTree( OdooDirectoryTree, showLines: show, selectedNode: LastSelectedNode, updateSelection: true );
	}

	private void BranchLinesToggle_Click( object sender, RoutedEventArgs e )
		=> TreeBranchGuides.SaveShowLines( OdooDirectoryTree, BranchLinesToggleButton.IsChecked == true, LastSelectedNode );

	private void ExpandAllFolders_Click( object sender, RoutedEventArgs e )
		=> TreeBranchGuides.SetAllExpanded( OdooDirectoryTree, true, LastSelectedNode, () => _treeController?.RecordExpandedState() );

	private void CollapseAllFolders_Click( object sender, RoutedEventArgs e )
		=> TreeBranchGuides.SetAllExpanded( OdooDirectoryTree, false, LastSelectedNode, () => _treeController?.RecordExpandedState() );

	private void FolderFilterBox_TextChanged( object sender, TextChangedEventArgs e )
		=> _treeController?.HandleFilterTextChanged();

	private void ClearFilterButton_Click( object sender, RoutedEventArgs e )
		=> _treeController?.HandleClearFilterClick();

	private void NavigateUp_Click( object sender, RoutedEventArgs e )
	{
		if( LastSelectedNode?.Parent is { Depth: >= 0 } parent )
			_treeController?.JumpToTreeNode( parent );
	}

	private void SubfolderMenuButton_Click( object sender, RoutedEventArgs e )
		=> _treeController?.ShowSubfolderMenu();

	private async void CopyPath_Click( object sender, RoutedEventArgs e )
	{
		try
		{
			string? path = ViewModel.LastSelectedNodePath ?? LastSelectedNode?.LinkedData.FullPath;
			if( string.IsNullOrWhiteSpace( path ) )
				return;
			ClipboardHelper.TrySetText( path, "FileManager" );

			int version = ++_copyFeedbackVersion;
			CopyPathIcon.Glyph = "\uE8FB";
			CopyPathLabel.Text = "Copied";
			await Task.Delay( 1400, _leaveCts.Token );
			if( _left || version != _copyFeedbackVersion )
				return;
			CopyPathIcon.Glyph = "\uE8C8";
			CopyPathLabel.Text = "Copy path";
		}
		catch( OperationCanceledException ) { }
		catch( ObjectDisposedException ) { }
		catch( Exception ex )
		{
			HackLogger.Warn( "FileManager", $"Copy path failed: {ex.Message}", ex );
		}
	}

	private void OdooDirectoryBreadcrumb_ItemClicked( BreadcrumbBar sender, BreadcrumbBarItemClickedEventArgs args )
	{
		if( args.Item is TreeData { Node: { } node } )
			_treeController?.JumpToTreeNode( node );
	}

	private void TreeViewItem_Loaded( object sender, RoutedEventArgs e )
	{
		if( sender is TreeViewItem item )
		{
			RowSizing.SetBaseFontSize( item, Math.Clamp( UIStorage.ColumnsInfo.FontSize, 10, 14 ) );
			if( item.Content is Panel panel )
				_badgeController?.RemoveBadges( panel );
		}
	}

	private void OdooParents_DoubleTapped( object sender, DoubleTappedRoutedEventArgs e )
		=> LocateRelatedRow( OdooParents, e, "parent", static items => items is [ ParentRow row ] ? (row.BasePath, row.Name) : null );

	private void OdooChildren_DoubleTapped( object sender, DoubleTappedRoutedEventArgs e )
		=> LocateRelatedRow( OdooChildren, e, "child", static items => items is [ ChildrenRow row ] ? (row.BasePath, row.Name) : null );

	private async void LocateRelatedRow( TableView table, DoubleTappedRoutedEventArgs e, string kind, Func<IList<object>, (string? BasePath, string? Name)?> pickRow )
	{
		try
		{
			if( ( e.OriginalSource as DependencyObject ).FindAncestor<TableViewRow>( table ) is not null
				&& pickRow( table.SelectedItems ) is { } row
				&& _treeController is not null )
			{
				await _treeController.OnLocateRequestedAsync( PwaPaths.Segments( row.BasePath ?? string.Empty ), row.Name ?? string.Empty );
			}
		}
		catch( Exception ex )
		{
			HackLogger.Warn( "FileManager", $"Locating {kind} entry failed: {ex.Message}", ex );
		}
	}

	private void Anchor_Checked( object sender, RoutedEventArgs e )
	{
		if( HackApp.Window?.AppWindow.Presenter is OverlappedPresenter presenter )
			presenter.IsAlwaysOnTop = Anchor.IsChecked ?? false;
	}

	private void Refresh_Click( object sender, RoutedEventArgs e ) => ViewModel.RefreshFromServer();

	private void FocusEntryFromChanges( EntryRow? entry )
	{
		if( entry is null )
			return;
		ListTabs.SelectedItem = RootEntryList;
		_entryListController?.SelectEntryRows( new[] { entry }, focus: true, scroll: true );
	}

	private void HackFileManagerView_KeyDown( object sender, KeyRoutedEventArgs e )
	{
		bool ctrlDown = KeyboardHelper.IsDown( Windows.System.VirtualKey.Control );
		bool altDown = KeyboardHelper.IsDown( Windows.System.VirtualKey.Menu );

		if( e.Key == Windows.System.VirtualKey.F5 )
		{
			e.Handled = true;
			ViewModel.RefreshFromServer();
		}
		else if( e.Key == Windows.System.VirtualKey.F && ctrlDown )
		{
			// S3-21: Ctrl+F toggles Search window consistently with HomeView
			e.Handled = true;
			AppComposition.Dialogs.ToggleSearchWindow();
		}
		else if( e.Key == Windows.System.VirtualKey.Up && altDown )
		{
			if( LastSelectedNode?.Parent is { Depth: >= 0 } parent )
			{
				e.Handled = true;
				_treeController?.JumpToTreeNode( parent );
			}
		}
	}

	private void Search_Click( object sender, RoutedEventArgs e ) => AppComposition.Dialogs.ShowSearchWindow();

	private async void ManageTypes_Click( object sender, RoutedEventArgs e )
	{
		try
		{
			(OdooFileTypeManagerView page, Window window) = await WindowHelper.CreateWindowAndPageAsync<OdooFileTypeManagerView>( presetName: WindowHelper.Presets.OdooFileTypeManagerView, ct: _leaveCts.Token );
			window.Title = "File Types & Filters";
			page.StoreWindowInstance( window );
		}
		catch( OperationCanceledException ) { }
	}

	private void StatusWindow_Click( object sender, RoutedEventArgs e ) => AppComposition.Dialogs.ShowStatusWindow();
	private void OnTogglePipClicked( object sender, RoutedEventArgs e )
	{
		EnsureLayoutAndPreviewControllers();
		_previewController?.TogglePip();
	}

	private void FoldersSplitter_DragDelta( double delta ) => _layoutController?.FoldersSplitter_DragDelta( delta );
	private void InspectorSplitter_DragDelta( double delta ) => _layoutController?.InspectorSplitter_DragDelta( delta );
	private void DetailsPreviewSplitter_DragDelta( double delta ) => _layoutController?.DetailsPreviewSplitter_DragDelta( delta );
	private void OnSplitterDragCompleted() => _layoutController?.OnSplitterDragCompleted();

	private void ToggleFolderPane_Click( object sender, RoutedEventArgs e ) => _layoutController?.UpdateLayout( l => l.ShowFoldersPane = ToggleFolderPaneButton.IsChecked == true );
	private void ApplyPreset_Click( object sender, RoutedEventArgs e )
	{
		if( sender is FrameworkElement { Tag: string name } && Enum.TryParse( name, out WorkspaceLayoutPreset preset ) )
			_layoutController?.UpdateLayout( l => l.ApplyPreset( preset ) );
	}
	private void MenuTogglePane_Click( object sender, RoutedEventArgs e ) => _layoutController?.UpdateLayout( l => (l.ShowFoldersPane, l.ShowDetailsPane, l.ShowPreviewPane) = (MenuShowFolders.IsChecked, MenuShowDetails.IsChecked, MenuShowPreview.IsChecked) );
	private void DockFoldersLeft_Click( object sender, RoutedEventArgs e ) => _layoutController?.UpdateLayout( l => (l.FoldersDock, l.ShowFoldersPane) = (FolderDockSide.Left, true) );
	private void DockFoldersRight_Click( object sender, RoutedEventArgs e ) => _layoutController?.UpdateLayout( l => (l.FoldersDock, l.ShowFoldersPane) = (FolderDockSide.Right, true) );
	private void HideFoldersPane_Click( object sender, RoutedEventArgs e ) => _layoutController?.UpdateLayout( l => l.ShowFoldersPane = false );
	private void ToggleInspectorDock_Click( object sender, RoutedEventArgs e ) => _layoutController?.UpdateLayout( l => l.DetailsDock = l.DetailsDock == DetailsDockPosition.Bottom ? DetailsDockPosition.Right : DetailsDockPosition.Bottom );
	private void DockInspectorBottom_Click( object sender, RoutedEventArgs e ) => _layoutController?.UpdateLayout( l => (l.DetailsDock, l.ShowDetailsPane) = (DetailsDockPosition.Bottom, true) );
	private void DockInspectorRight_Click( object sender, RoutedEventArgs e ) => _layoutController?.UpdateLayout( l => (l.DetailsDock, l.ShowDetailsPane) = (DetailsDockPosition.Right, true) );
	private void SwapPreviewPlacement_Click( object sender, RoutedEventArgs e ) => _layoutController?.UpdateLayout( l => l.PreviewPlacement = l.PreviewPlacement == PreviewDockPlacement.AfterDetails ? PreviewDockPlacement.BeforeDetails : PreviewDockPlacement.AfterDetails );
	private void HideDetailsPane_Click( object sender, RoutedEventArgs e ) => _layoutController?.UpdateLayout( l => l.ShowDetailsPane = false );
	private void HidePreviewPane_Click( object sender, RoutedEventArgs e ) => _layoutController?.UpdateLayout( l => l.ShowPreviewPane = false );

	private void PaneGrip_PointerPressed( object sender, PointerRoutedEventArgs e )
	{
		if( sender is FrameworkElement { Tag: string paneTag } grip )
			_layoutController?.StartPaneDrag( paneTag, grip, e );
	}
	private void PaneGrip_PointerMoved( object sender, PointerRoutedEventArgs e ) => _layoutController?.OnPointerMoved( e );
	private void PaneGrip_PointerCaptureLost( object sender, PointerRoutedEventArgs e ) => _layoutController?.OnPointerCaptureLost();
	private void PaneGrip_PointerReleased( object sender, PointerRoutedEventArgs e ) => _layoutController?.OnPointerReleased( sender );

	#region Accessors used by the smoke tests

	public TreeView GetOdooDirectoryTree() => OdooDirectoryTree;
	internal void ApplyLayoutPresetForTest( WorkspaceLayoutPreset preset ) => _layoutController?.ApplyPresetForTest( preset );
	public TableView GetOdooEntryList() => OdooEntryList;
	internal void SelectEntriesForTest( params EntryRow[] rows ) => _entryListController?.SelectEntryRows( rows );
	internal void ShowTopTab( bool changes ) => ListTabs.SelectedItem = changes ? ChangesTab : RootEntryList;
	internal TabViewItem HistoryTabItem
	{
		get
		{
			EnsureInspectorLoaded();
			return HistoryTab!;
		}
	}
	internal TabViewItem? LowerTabIndex
	{
		get => VersionTabs?.SelectedItem as TabViewItem;
		set
		{
			EnsureInspectorLoaded();
			if( VersionTabs is not null )
				VersionTabs.SelectedItem = value;
		}
	}

	#endregion
}
