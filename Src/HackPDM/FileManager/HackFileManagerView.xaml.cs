using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;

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
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;

using Windows.System;

using WinUI.TableView;

using TableView = WinUI.TableView.TableView;
using TreeView = Microsoft.UI.Xaml.Controls.TreeView;

namespace HackPDM.FileManager;

/// <summary>
/// View for <see cref="HackFileManagerViewModel"/>. Splits layout, tree/badges, and entry-list/columns
/// across focused partial files while coordinating lifecycle, detail tabs, preview/PiP, and shortcuts here.
/// </summary>
public sealed partial class HackFileManagerView : Page
{
	public HackFileManagerViewModel ViewModel { get; } = AppComposition.CreateFileManager();

	/// <summary>Folders from the root to the selected one, shown in the breadcrumb bar.</summary>
	public RangeObservableCollection<TreeData> BreadcrumbPath { get; } = [];

	// TreeView items are built as nodes (DirectoryTreeBuilder); this source stays empty.
	private readonly ObservableCollection<TreeData> _treeItems = [];
	private readonly CancellationTokenSource _leaveCts = new();
	private readonly IPreviewImageLoader _previewLoader = new PreviewImageLoader();

	private CancellationTokenSource? _previewDecodeCts;
	private PipWindow? _pipWindow;
	private int _previewRequest;
	private bool _loaded;
	private bool _left;
	private bool _restorePending = true;
	private int _copyFeedbackVersion;
	private bool _changesTabWired;
	private bool _parentsTableWired;
	private bool _childrenTableWired;
	private bool _modelEventsWired;

	public HackFileManagerView()
	{
		InitializeComponent();
		WireLayoutControls();
		Loaded += OnLoaded;
		Unloaded += OnUnloaded;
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

		SaveColumnSettings();
		ViewModel.FlushPendingSettingsSave();
		UIStorage.SaveSafe();
		_left = true;

		Loaded -= OnLoaded;
		Unloaded -= OnUnloaded;
		KeyDown -= HackFileManagerView_KeyDown;
		ListTabs.SelectionChanged -= ListTabs_SelectionChanged;
		if( VersionTabs is not null )
			VersionTabs.SelectionChanged -= VersionTabs_SelectionChanged;

		DisposeTree();
		DisposeEntryList();
		CtsHelper.CancelAndDispose( ref _previewDecodeCts );
		ReturnPreviewToPage();

		try
		{
			_leaveCts.Cancel();
		}
		finally
		{
			_leaveCts.Dispose();
		}

		SetModelEvents( attach: false );
		ViewModel.Dispose();
	}

	private async Task LoadHackManAsync()
	{
		if( _loaded || _left )
			return;
		_loaded = true;
		OdooDirectoryTree.ItemsSource = _treeItems;

		Action[] startupStages =
		[
			() =>
			{
				ViewModel.IsFlatTableLoaded = true;
				EnsureFound( OdooEntryList, nameof( OdooEntryList ) );
			},
			() =>
			{
				ViewModel.IsGroupedListLoaded = true;
				EnsureFound( GroupedEntryContainer, nameof( GroupedEntryContainer ) );
			},
			EnsureInspectorLoaded,
			InitializeHistoryAndDetailTabs,
			() =>
			{
				InitializeEntryList();
				OnGroupingChanged();
			},
			ApplyWorkspaceLayout,
			WireEvents,
		];

		foreach( Action stage in startupStages )
		{
			await UiDispatcher.YieldSliceAsync( _leaveCts.Token );
			if( _left )
				return;
			stage();
		}

		BranchLinesToggleButton.IsChecked = AppComposition.Theme.ShowTreeBranchLines;
		if( HackApp.Window?.AppWindow.Presenter is OverlappedPresenter presenter )
			Anchor.IsChecked = presenter.IsAlwaysOnTop;
		TreeBranchGuides.RefreshTree( OdooDirectoryTree, showLines: AppComposition.Theme.ShowTreeBranchLines );

		ViewModel.IsTreeLoading = true;
		var pendingLocate = ViewModel.Activate();
		await LoadTreeAfterLayoutAsync( pendingLocate );
	}

	private void InitializeHistoryAndDetailTabs()
	{
		ViewModel.IsHistoryTabLoaded = true;
		EnsureFound( OdooHistory, nameof( OdooHistory ) );
		AttachColumns();

		// Restore detail tab BEFORE attaching VersionTabs.SelectionChanged.
		if( VersionTabs is not { } versionTabs )
			return;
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
		WireDetailsDragGrip();
	}

	private void SetModelEvents( bool attach )
	{
		if( _modelEventsWired == attach )
			return;
		_modelEventsWired = attach;
		if( attach )
		{
			ViewModel.RefreshRequested += OnRefreshRequested;
			ViewModel.GroupingChanged += OnGroupingChanged;
			ViewModel.PropertyChanged += OnViewModelPropertyChanged;
			ViewModel.TreeLoaded += OnTreeLoadedAsync;
			ViewModel.LocateRequested += OnLocateRequestedAsync;
			ViewModel.FolderChanged += ShowFolderBadge;
			ViewModel.LiveBatchApplying += OnLiveBatchApplying;
			ViewModel.RowsReplaced += OnRowsReplaced;
			ViewModel.GraphRequested += OnGraphRequested;
			AppComposition.Theme.ThemeChanged += OnThemeChanged;
		}
		else
		{
			ViewModel.RefreshRequested -= OnRefreshRequested;
			ViewModel.GroupingChanged -= OnGroupingChanged;
			ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
			ViewModel.TreeLoaded -= OnTreeLoadedAsync;
			ViewModel.LocateRequested -= OnLocateRequestedAsync;
			ViewModel.FolderChanged -= ShowFolderBadge;
			ViewModel.LiveBatchApplying -= OnLiveBatchApplying;
			ViewModel.RowsReplaced -= OnRowsReplaced;
			ViewModel.GraphRequested -= OnGraphRequested;
			AppComposition.Theme.ThemeChanged -= OnThemeChanged;
		}
	}

	private void WireEvents()
	{
		SetModelEvents( attach: true );

		OdooDirectoryTree.SelectionChanged += HandleTreeSelectionChanged;
		OdooDirectoryTree.Expanding += ( _, e ) => OnTreeNodeExpansionChanged( e.Node, true );
		OdooDirectoryTree.Collapsed += ( _, e ) => OnTreeNodeExpansionChanged( e.Node, false );
		OdooDirectoryTree.RightTapped += ( _, e ) => HandleTreeRightTapped( e );
		OdooDirectoryTree.LostFocus += ( _, _ ) => HandleTreeLostFocus();
		OdooDirectoryBreadcrumb.ItemClicked += OdooDirectoryBreadcrumb_ItemClicked;

		OdooEntryList.SelectionChanged += ( _, _ ) => HandleFlatSelectionChanged();
		OdooEntryList.SelectionBatchCompleted += ( _, _ ) => SyncEntryListSelection();
		OdooEntryList.Sorting += ( _, e ) => HandleEntrySorting( e );
		OnRowDoubleTapped( OdooEntryList, OpenSelectedEntries );
		OdooEntryList.ContainerContentChanging += EntryTable_ContainerContentChanging;
		ListTabs.SelectionChanged += ListTabs_SelectionChanged;
		EnsureChangesTabWired();

		GroupedEntryList.SelectionChanged += ( _, e ) => HandleGroupedSelectionChanged( e );
		GroupedEntryList.ItemClick += ( _, e ) => HandleGroupedItemClick( e );
		GroupedEntryList.DoubleTapped += ( _, e ) => HandleGroupedDoubleTapped( e );
		GroupedEntryList.RightTapped += ( _, e ) => HandleGroupedRightTapped( e );

		WireTableSelection( OdooHistory, SyncHistorySelection );
		OnRowDoubleTapped( OdooHistory, () => ExecuteIfAllowed( ViewModel.DownloadHistoryWithDependenciesCommand ) );
		EnsureDetailTablesWired();
		KeyDown += HackFileManagerView_KeyDown;

		// Keep fallback DoubleTapped on submenu headers while explicit MenuFlyoutItems handle single-click & keyboard.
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
			if( pendingLocate is { } loc && !_left )
				await OnLocateRequestedAsync( loc.Segments, loc.FileName, loc.NotifyOnFailure );
		}
		catch( OperationCanceledException ) { }
		catch( ObjectDisposedException ) { }
		catch( Exception ex )
		{
			HackLogger.Error( "FileManager", $"Initial tree load failed: {ex.Message}", ex );
		}
	}

	internal void CaptureLayoutState() => SaveColumnSettings();

	private void OnRefreshRequested( FileManagerRefresh what )
	{
		if( ( what & FileManagerRefresh.Tree ) != 0 )
			_ = ViewModel.LoadDirectoryTreeAsync();
		if( ( what & FileManagerRefresh.Entries ) != 0 )
			_ = ReloadEntriesAsync();
	}

	private static void OnGraphRequested() => AppComposition.Navigation.NavigateTo( NavigatePageMenu.DependencyGraph );

	private void OnViewModelPropertyChanged( object? sender, PropertyChangedEventArgs e )
	{
		if( e.PropertyName == nameof( HackFileManagerViewModel.Preview ) )
			_ = ShowPreviewAsync( ViewModel.Preview );
		else if( e.PropertyName == nameof( HackFileManagerViewModel.IsPreviewBusy ) )
			SyncPipPreview();
	}

	private static void ExecuteIfAllowed( ICommand command )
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

	private static void WireTableSelection( EntryTableView table, Action sync )
	{
		table.SelectionChanged += ( _, _ ) =>
		{
			if( !table.IsUpdatingSelection )
				sync();
		};
		table.SelectionBatchCompleted += ( _, _ ) => sync();
	}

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
		EnsureFound( HackChangesList, nameof( ChangesTabContent ) );
		if( HackChangesList is { } localTable && OdooChangesList is { } remoteTable )
		{
			_changesTabWired = true;
			localTable.ContainerContentChanging += EntryTable_ContainerContentChanging;
			remoteTable.ContainerContentChanging += EntryTable_ContainerContentChanging;
			OnRowDoubleTapped( localTable, () => FocusEntryFromChanges( localTable.SelectedItem as EntryRow ) );
			OnRowDoubleTapped( remoteTable, () => FocusEntryFromChanges( remoteTable.SelectedItem as EntryRow ) );
		}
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
		WireRelatedDetailTable<ParentRow>(
			ref _parentsTableWired, ViewModel.IsParentTabLoaded, () => OdooParents, nameof( OdooParents ),
			"parent", static r => (r.Version, r.BasePath, r.Name) );
		WireRelatedDetailTable<ChildrenRow>(
			ref _childrenTableWired, ViewModel.IsChildTabLoaded, () => OdooChildren, nameof( OdooChildren ),
			"child", static r => (r.Version, r.BasePath, r.Name) );
	}

	private void WireRelatedDetailTable<TRow>(
		ref bool wired,
		bool isLoaded,
		Func<EntryTableView?> getTable,
		string name,
		string kind,
		Func<TRow, (int Version, string? BasePath, string? Name)> extract ) where TRow : class
	{
		if( wired )
			return;
		if( getTable() is null && isLoaded )
			_ = FindName( name );
		if( getTable() is not { } table )
			return;
		wired = true;

		WireTableSelection( table, () =>
		{
			if( ViewModel.IsClearingDetails )
				return;
			TRow? row = table.SelectedItem as TRow
				?? ( table.SelectedItems.Count == 1 ? table.SelectedItems[ 0 ] as TRow : null );
			if( row is null )
			{
				_ = ViewModel.PreviewVersionAsync( null );
				return;
			}
			var (version, basePath, rowName) = extract( row );
			string? localPath = !string.IsNullOrEmpty( rowName ) && !string.IsNullOrWhiteSpace( PwaPaths.Vault )
				? Path.Combine( PwaPaths.Vault, string.IsNullOrEmpty( basePath ) ? rowName : Path.Combine( basePath, rowName ) )
				: null;
			_ = ViewModel.PreviewVersionAsync( version, localPath );
		} );
		OnRowDoubleTapped( table, async () =>
		{
			try
			{
				if( table.SelectedItems is [ TRow row ] )
				{
					var (_, basePath, rowName) = extract( row );
					await OnLocateRequestedAsync( PwaPaths.Segments( basePath ?? string.Empty ), rowName ?? string.Empty );
				}
			}
			catch( Exception ex )
			{
				HackLogger.Warn( "FileManager", $"Locating {kind} entry failed: {ex.Message}", ex );
			}
		} );
	}

	private void VersionTabs_SelectionChanged( object sender, SelectionChangedEventArgs e )
	{
		TabViewItem? selectedTab = VersionTabs.SelectedItem as TabViewItem;
		ViewModel.SelectedDetailTab = selectedTab?.Name;
		EnsureDetailTabLoaded( selectedTab );
		EnsureDetailTablesWired();
		if( e.AddedItems.Count > 0 && ViewModel.SelectedEntries is [ { } single ] )
			_ = ViewModel.LoadSelectedDetailTabAsync( single );
	}

	private void SyncHistorySelection()
	{
		if( ViewModel.IsClearingDetails || OdooHistory is null )
			return;
		HistoryRow? row = OdooHistory.SelectedItem as HistoryRow;
		if( row is null && ViewModel.SelectedHistory is null )
			return;
		ViewModel.SelectedHistory = row;
		_ = ViewModel.PreviewVersionAsync( row?.Version );
	}

	private async Task ShowPreviewAsync( EntryPreview? preview )
	{
		CancellationTokenSource decodeCts = CtsHelper.Replace( ref _previewDecodeCts );
		int request = ++_previewRequest;
		if( preview is null )
		{
			ApplyPreviewImage( null );
			return;
		}

		ViewModel.HasPreviewImage = false;
		ViewModel.IsPreviewDecoding = true;
		SyncPipPreview();
		ImageSource? image = null;
		try
		{
			image = preview switch
			{
				{ ImageBytes: { Length: > 0 } bytes } => await _previewLoader.FromBytesAsync( bytes, decodeCts.Token ),
				{ LocalFilePath: { } path } => await _previewLoader.FromFileIconAsync( path, token: decodeCts.Token ),
				_ => null,
			};
		}
		catch( OperationCanceledException ) { }
		catch( Exception ex )
		{
			HackLogger.Warn( "FileManager", $"Preview failed to load: {ex.Message}", ex );
		}

		if( request == _previewRequest && !decodeCts.IsCancellationRequested && !_left )
			ApplyPreviewImage( image );
	}

	private void ApplyPreviewImage( ImageSource? image )
	{
		if( OdooEntryImage is { } previewImage )
			previewImage.Source = image;
		ViewModel.HasPreviewImage = image is not null;
		ViewModel.IsPreviewDecoding = false;
		SyncPipPreview();
	}

	private void SyncPipPreview()
	{
		if( _pipWindow is null )
			return;
		string title = ViewModel.SelectedEntries is [ EntryRow single ] && !string.IsNullOrWhiteSpace( single.Name )
			? $"Preview — {single.Name}"
			: "Preview";
		_pipWindow.SetPreview( OdooEntryImage?.Source, ViewModel.PreviewStatusText, title );
	}

	private void OnTogglePipClicked( object sender, RoutedEventArgs e )
	{
		if( _pipWindow is not null )
		{
			ReturnPreviewToPage();
			return;
		}
		try
		{
			PipWindow pip = new();
			pip.ReturnRequested += OnPipReturnRequested;
			pip.Closed += OnPipWindowClosed;
			_pipWindow = pip;
			SyncPipPreview();
			pip.Activate();
		}
		catch( Exception ex )
		{
			_pipWindow = null;
			HackLogger.Error( "FileManager", $"Opening PiP preview window failed: {ex.Message}", ex );
		}
	}

	private void ReturnPreviewToPage()
	{
		if( DetachPip() is not { } pip )
			return;
		try
		{
			pip.Close();
		}
		catch { }
	}

	private PipWindow? DetachPip()
	{
		if( _pipWindow is not { } pip )
			return null;
		_pipWindow = null;
		pip.ReturnRequested -= OnPipReturnRequested;
		pip.Closed -= OnPipWindowClosed;
		return pip;
	}

	private void OnPipReturnRequested( object? sender, EventArgs e ) => ReturnPreviewToPage();
	private void OnPipWindowClosed( object sender, WindowEventArgs args ) => DetachPip();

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

	private void Anchor_Checked( object sender, RoutedEventArgs e )
	{
		if( HackApp.Window?.AppWindow.Presenter is OverlappedPresenter presenter )
			presenter.IsAlwaysOnTop = Anchor.IsChecked ?? false;
	}

	private void Refresh_Click( object sender, RoutedEventArgs e ) => ViewModel.RefreshFromServer();
	private void Search_Click( object sender, RoutedEventArgs e ) => AppComposition.Dialogs.ShowSearchWindow();
	private void StatusWindow_Click( object sender, RoutedEventArgs e ) => AppComposition.Dialogs.ShowStatusWindow();

	private async void ManageTypes_Click( object sender, RoutedEventArgs e )
	{
		try
		{
			var (page, window) = await WindowHelper.CreateWindowAndPageAsync<OdooFileTypeManagerView>(
				presetName: WindowHelper.Presets.OdooFileTypeManagerView, ct: _leaveCts.Token );
			window.Title = "File Types & Filters";
			page.StoreWindowInstance( window );
		}
		catch( OperationCanceledException ) { }
	}

	private void FocusEntryFromChanges( EntryRow? entry )
	{
		if( entry is null )
			return;
		ListTabs.SelectedItem = RootEntryList;
		SelectEntryRows( [ entry ], focus: true, scroll: true );
	}

	private void HackFileManagerView_KeyDown( object sender, KeyRoutedEventArgs e )
	{
		if( e.Key == VirtualKey.F5 )
		{
			e.Handled = true;
			ViewModel.RefreshFromServer();
		}
		else if( e.Key == VirtualKey.F && KeyboardHelper.IsDown( VirtualKey.Control ) )
		{
			e.Handled = true;
			AppComposition.Dialogs.ToggleSearchWindow();
		}
		else if( e.Key == VirtualKey.Up && KeyboardHelper.IsDown( VirtualKey.Menu ) && LastSelectedNode?.Parent is { Depth: >= 0 } parent )
		{
			e.Handled = true;
			JumpToTreeNode( parent );
		}
	}

	#region Accessors used by the smoke tests

	public TreeView GetOdooDirectoryTree() => OdooDirectoryTree;
	public TableView GetOdooEntryList() => OdooEntryList;
	internal void SelectEntriesForTest( params EntryRow[] rows ) => SelectEntryRows( rows );
	internal void ShowTopTab( bool changes ) => ListTabs.SelectedItem = changes ? ChangesTab : RootEntryList;

	internal void ApplyLayoutPresetForTest( WorkspaceLayoutPreset preset )
	{
		LayoutSettings.ApplyPreset( preset );
		ApplyWorkspaceLayout();
	}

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
