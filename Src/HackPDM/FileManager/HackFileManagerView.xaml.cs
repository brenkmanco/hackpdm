using System;
using System.Collections.Generic;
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

	private static readonly TableColumnSpec[] LocalChangesCols =
	[
		new( "File Name", "ChangesNameCellTemplate", 130, CanSort: false ),
		new( "Status", "ChangesStatusCellTemplate", CanSort: false ),
		new( "Size", "ChangesSizeCellTemplate", 90, CanSort: false, HeaderStyleKey: "RightAlignedTableViewColumnHeaderStyle" ),
		new( "Local Date", "EntryLocalDateCellTemplate", 180, CanSort: false ),
	];

	private static readonly TableColumnSpec[] RemoteChangesCols =
	[
		new( "File Name", "ChangesNameCellTemplate", 130, CanSort: false ),
		new( "Status", "ChangesStatusCellTemplate", CanSort: false ),
		new( "Size", "ChangesSizeCellTemplate", 90, CanSort: false, HeaderStyleKey: "RightAlignedTableViewColumnHeaderStyle" ),
		new( "Remote Date", "EntryRemoteDateCellTemplate", 180, CanSort: false ),
	];

	private readonly CancellationTokenSource _leaveCts = new();
	private readonly IPreviewImageLoader _previewLoader = new PreviewImageLoader();
	private readonly HashSet<string> _wiredDetailTables = new( StringComparer.Ordinal );

	private CancellationTokenSource? _previewDecodeCts;
	private PipWindow? _pipWindow;
	private int _previewRequest;
	private bool _loaded;
	private bool _left;
	private bool _restorePending = true;
	private bool _manageTypesOpening;
	private int _copyFeedbackVersion;
	private bool _changesTabWired;
	private bool _modelEventsWired;

	private TreeView OdooDirectoryTree => FoldersPaneCard.Tree;

	public HackFileManagerView()
	{
		InitializeComponent();
		FoldersPaneCard.Tree.Name = "OdooDirectoryTree";
		FoldersPaneCard.BreadcrumbTarget = BreadcrumbPath;
		WireLayoutControls();
		Loaded += OnLoaded;
		Unloaded += OnUnloaded;
	}

	protected override void OnNavigatedTo( NavigationEventArgs e )
	{
		base.OnNavigatedTo( e );
		_left = false;
		if( !_loaded ) {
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

		this.Loaded -= this.OnLoaded;
		this.Unloaded -= this.OnUnloaded;
		this.KeyboardAccelerators.Clear();
		this.ListTabs.SelectionChanged -= this.ListTabs_SelectionChanged;
		if( VersionTabs is not null ) {
			VersionTabs.TabSelectionChanged -= OnDetailTabSelectionChanged;
			VersionTabs.TableRealized -= OnDetailTableRealized;
			VersionTabs.RelatedEntryInvoked -= this.OnRelatedEntryInvoked;
		}

		DisposeTree();
		DisposeEntryList();
		CtsHelper.CancelAndDispose( ref _previewDecodeCts );
		ReturnPreviewToPage();
		CtsHelper.CancelAndDispose( _leaveCts );

		SetModelEvents( attach: false );
		ViewModel.Dispose();
	}

	private Task LoadHackManAsync()
	{
		if( this._loaded || this._left ) {
			return Task.CompletedTask;
		}
		this._loaded = true;

		return this.RunLeaveGuardedAsync( "File manager initialization", async token => {
			Action[] startupStages =
			[
				() =>
				{
					this.ViewModel.IsFlatTableLoaded = true;
					this.EnsureFound( this.OdooEntryList, nameof( this.OdooEntryList ) );
#if !WINDOWS
					this.OdooEntryList.ItemsSource = this.ViewModel.FlatEntries;
#endif
				},
				this.EnsureInspectorLoaded,
				this.InitializeHistoryAndDetailTabs,
				this.OnGroupingChanged,
				this.ApplyWorkspaceLayout,
				this.WireEvents,
			];

			if( !await PageHelpers.RunPhasedLoadAsync( token, () => this._left, startupStages ) ) {
				return;
			}

			this.FoldersPaneCard.SyncThemeBranchLines();
			if( HackApp.Window?.AppWindow.Presenter is OverlappedPresenter presenter ) {
				this.Anchor.IsChecked = presenter.IsAlwaysOnTop;
			}

			this.ViewModel.IsTreeLoading = true;
			(IReadOnlyList<string> Segments, string? FileName, bool NotifyOnFailure)? pendingLocate = this.ViewModel.Activate();
			await this.LoadTreeAfterLayoutAsync( pendingLocate );
		} );
	}

	private void InitializeHistoryAndDetailTabs()
	{
		AttachColumns();

		// Restore detail tab BEFORE attaching TabSelectionChanged.
		if( VersionTabs is not { } versionTabs )
			return;
		if( !versionTabs.SelectTabByName( ViewModel.SelectedDetailTab ) ) {
			string initialTab = versionTabs.SelectedTabName ?? PdmConstants.HistoryTab;
			versionTabs.SelectTabByName( initialTab );
			ViewModel.SelectedDetailTab = initialTab;
		}
		versionTabs.TabSelectionChanged += OnDetailTabSelectionChanged;
		versionTabs.TableRealized += OnDetailTableRealized;
		versionTabs.RelatedEntryInvoked += this.OnRelatedEntryInvoked;
		WireRealizedDetailTables();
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
		if( attach ) {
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
		} else {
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
		OdooDirectoryTree.RightTapped += ( _, e ) => HandleTreeRightTapped( e );
		OdooDirectoryTree.LostFocus += ( _, _ ) => HandleTreeLostFocus();
		FoldersPaneCard.NodeExpansionChanged += OnTreeNodeExpansionChanged;
		FoldersPaneCard.AllExpandedChanged += RecordExpandedState;
		FoldersPaneCard.ItemLoaded += OnTreeViewItemLoaded;
		OdooDirectoryBreadcrumb.ItemClicked += OdooDirectoryBreadcrumb_ItemClicked;

		OdooEntryList.SelectionChanged += ( _, _ ) => HandleFlatSelectionChanged();
		OdooEntryList.SelectionBatchCompleted += ( _, _ ) => SyncEntryListSelection();
		OdooEntryList.Sorting += ( _, e ) => HandleEntrySorting( e );
		EntryTableView.OnRowDoubleTapped( OdooEntryList, OpenSelectedEntries );
		OdooEntryList.ContainerContentChanging += EntryTable_ContainerContentChanging;
		ListTabs.SelectionChanged += ListTabs_SelectionChanged;

		this.WireRealizedDetailTables();
		this.RegisterKeyboardShortcuts();

		// Keep fallback DoubleTapped on submenu headers while explicit MenuFlyoutItems handle single-click & keyboard.
		EntryOpen.DoubleTapped += ( _, _ ) => ExecuteIfAllowed( ViewModel.OpenSelectedCommand );
		EntryDelete.DoubleTapped += ( _, _ ) => ExecuteIfAllowed( ViewModel.LocalDeleteSelectedCommand );
		TreeDownload.DoubleTapped += ( _, _ ) => ExecuteIfAllowed( ViewModel.GetLatestDirectoryCommand );
		TreeUndelete.DoubleTapped += ( _, _ ) => ExecuteIfAllowed( ViewModel.RestoreDirectoryCommand );
		HistoryDownload.DoubleTapped += ( _, _ ) => ExecuteIfAllowed( ViewModel.DownloadHistoryCommand );
		HistoryMove.DoubleTapped += ( _, _ ) => ExecuteIfAllowed( ViewModel.MoveHistoryToTempCommand );
	}

	private async Task RunLeaveGuardedAsync( string context, Func<CancellationToken, Task> work )
	{
		if( this._left ) {
			return;
		}
		try {
			CancellationToken token = this._leaveCts.Token;
			if( this._left ) {
				return;
			}
			await work( token );
		} catch( OperationCanceledException ) { } catch( ObjectDisposedException ) when( this._left ) { } catch( Exception ex ) {
			HackLogger.Error( "FileManager", $"{context} failed: {ex.Message}", ex );
		}
	}

	private Task LoadTreeAfterLayoutAsync( (IReadOnlyList<string> Segments, string? FileName, bool NotifyOnFailure)? pendingLocate )
	{
		return this.RunLeaveGuardedAsync( "Initial tree load", async token => {
			if( !await CtsHelper.DelayAsync( this.ViewModel.HasKeptTree ? 16 : 30, token ) || this._left ) {
				return;
			}
			await this.ViewModel.LoadDirectoryTreeAsync();
			if( pendingLocate is { } loc && !this._left ) {
				await this.OnLocateRequestedAsync( loc.Segments, loc.FileName, loc.NotifyOnFailure );
			}
		} );
	}

	internal void CaptureLayoutState()
	{
		this.SaveColumnSettings();
		this.ViewModel.FlushPendingSettingsSave();
	}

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

	internal static void SyncMenuFlyoutEnabledStates( MenuFlyout? flyout )
	{
		if( flyout is null )
			return;
		SyncMenuItems( flyout.Items );

		static void SyncMenuItems( IList<MenuFlyoutItemBase> items )
		{
			for( int i = 0; i < items.Count; i++ ) {
				switch( items[ i ] ) {
					case MenuFlyoutSubItem subItem:
					SyncMenuItems( subItem.Items );
					bool anyChildEnabled = false;
					for( int j = 0; j < subItem.Items.Count; j++ ) {
						if( subItem.Items[ j ] is MenuFlyoutItem { IsEnabled: true } or MenuFlyoutSubItem { IsEnabled: true } ) {
							anyChildEnabled = true;
							break;
						}
					}
					if( subItem.IsEnabled != anyChildEnabled )
						subItem.IsEnabled = anyChildEnabled;
					break;
					case MenuFlyoutItem item when item.Command is { } cmd:
					bool canExec = cmd.CanExecute( item.CommandParameter );
					if( item.IsEnabled != canExec )
						item.IsEnabled = canExec;
					break;
				}
			}
		}
	}

	private void HistoryContextFlyout_Opening( object? sender, object e )
	{
		if( VersionTabs?.HistoryTable is { } table && !ViewModel.IsClearingDetails ) {
			HistoryRow? row = table.SelectedItem as HistoryRow;
			if( !ReferenceEquals( ViewModel.SelectedHistory, row ) )
				ViewModel.SelectedHistory = row;
		}
		ViewModel.RefreshHistoryContextMenuState();
		SyncMenuFlyoutEnabledStates( sender as MenuFlyout ?? HistoryContextFlyout );
	}

	private void OpenSelectedEntries()
	{
		if( ViewModel.SelectedEntries.Count > 0 )
			ExecuteIfAllowed( ViewModel.OpenSelectedCommand );
	}

	private void ListTabs_SelectionChanged( object sender, SelectionChangedEventArgs e )
	{
		bool isChanges = ReferenceEquals( ListTabs.SelectedItem, ChangesTab );
		ViewModel.IsChangesTabSelected = isChanges;
		if( isChanges ) {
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
		if( HackChangesList is { } localTable && OdooChangesList is { } remoteTable ) {
			_changesTabWired = true;
			TableColumns.Populate( localTable, Resources, LocalChangesCols );
			TableColumns.Populate( remoteTable, Resources, RemoteChangesCols );
			localTable.ContainerContentChanging += EntryTable_ContainerContentChanging;
			remoteTable.ContainerContentChanging += EntryTable_ContainerContentChanging;
			EntryTableView.OnRowDoubleTapped( localTable, () => FocusEntryFromChanges( localTable.SelectedItem as EntryRow ) );
			EntryTableView.OnRowDoubleTapped( remoteTable, () => FocusEntryFromChanges( remoteTable.SelectedItem as EntryRow ) );
		}
	}

	private void WireRealizedDetailTables()
	{
		if( VersionTabs is not { } tabs )
			return;
		if( tabs.HistoryTable is { } history )
			OnDetailTableRealized( PdmConstants.HistoryTab, history );
		if( tabs.ParentsTable is { } parents )
			OnDetailTableRealized( PdmConstants.ParentTab, parents );
		if( tabs.ChildrenTable is { } children )
			OnDetailTableRealized( PdmConstants.ChildTab, children );
	}

	private void OnDetailTableRealized( string tabName, EntryTableView table )
	{
		if( !_wiredDetailTables.Add( tabName ) )
			return;
		switch( tabName ) {
			case PdmConstants.HistoryTab:
			table.WireSelection( SyncHistorySelection );
			EntryTableView.OnRowDoubleTapped(
				table, () => ExecuteIfAllowed( ViewModel.DownloadHistoryWithDependenciesCommand ) );
			break;
			case PdmConstants.ParentTab:
			WireRelatedDetailTable<ParentRow>( table, static r => (r.Version, r.BasePath, r.Name) );
			break;
			case PdmConstants.ChildTab:
			WireRelatedDetailTable<ChildrenRow>( table, static r => (r.Version, r.BasePath, r.Name) );
			break;
		}
	}

	private void WireRelatedDetailTable<TRow>(
		EntryTableView table,
		Func<TRow, (int Version, string? BasePath, string? Name)> extract ) where TRow : class
	{
		table.WireSelection( () => {
			if( this.ViewModel.IsClearingDetails ) {
				return;
			}
			TRow? row = table.SelectedItem as TRow
				?? ( table.SelectedItems.Count == 1 ? table.SelectedItems[ 0 ] as TRow : null );
			if( row is null ) {
				_ = this.ViewModel.PreviewVersionAsync( null );
				return;
			}
			(int version, string? basePath, string? rowName) = extract( row );
			string? localPath = PwaPaths.ResolveVaultFilePath( basePath, rowName );
			string? label = FormatPreviewLabel( rowName, version );
			_ = this.ViewModel.PreviewVersionAsync( version, localPath, label );
		} );
	}

	private async void OnRelatedEntryInvoked( RelatedEntryTarget target )
	{
		if( this._left ) {
			return;
		}
		try {
			if( !EntryDetailTabs.TryResolveRelatedLocateTarget( target, out string[] segments, out string fileName, out string? error ) ) {
				HackLogger.Warn( "FileManager", $"Locating {target.Kind} entry failed: {error}" );
				if( error is not null ) {
					await this.ViewModel.NotifyLocateFailedAsync( error );
				}
				return;
			}
			await this.OnLocateRequestedAsync( segments, fileName );
		} catch( Exception ex ) {
			HackLogger.Warn( "FileManager", $"Locating {target.Kind} entry failed: {ex.Message}", ex );
		}
	}

	private static string? FormatPreviewLabel( string? name, int versionId )
	{
		if( !string.IsNullOrWhiteSpace( name ) ) {
			return versionId > 0 ? $"{name} (v{versionId})" : name;
		}
		return versionId > 0 ? $"Version {versionId}" : null;
	}

	private void OnDetailTabSelectionChanged( string? tabName, bool hasAdded )
	{
		if( tabName is null )
			return;
		ViewModel.SelectedDetailTab = tabName;
		if( hasAdded && ViewModel.SelectedEntries is [ { } single ] )
			_ = ViewModel.LoadSelectedDetailTabAsync( single );
	}

	private void SyncHistorySelection()
	{
		if( this.ViewModel.IsClearingDetails || this.VersionTabs?.HistoryTable is not { } history ) {
			return;
		}
		HistoryRow? row = history.SelectedItem as HistoryRow;
		if( row is null && this.ViewModel.SelectedHistory is null ) {
			return;
		}
		this.ViewModel.SelectedHistory = row;
		string? entryName = this.ViewModel.SelectedEntries is [ EntryRow single ] ? single.Name : null;
		string? label = row is null ? null : FormatPreviewLabel( entryName, row.Version );
		_ = this.ViewModel.PreviewVersionAsync( row?.Version, localPath: null, displayLabel: label );
	}

	private async Task ShowPreviewAsync( EntryPreview? preview )
	{
		int request = ++_previewRequest;
		if( preview is null ) {
			CtsHelper.CancelAndDispose( ref _previewDecodeCts );
			ApplyPreviewImage( null );
			return;
		}
		CancellationTokenSource decodeCts = CtsHelper.Replace( ref _previewDecodeCts );

		ViewModel.HasPreviewImage = false;
		ViewModel.IsPreviewDecoding = true;
		SyncPipPreview();
		ImageSource? image = null;
		try {
			image = preview switch {
				{ ImageBytes: { Length: > 0 } bytes } => await _previewLoader.FromBytesAsync( bytes, decodeCts.Token ),
				{ LocalFilePath: { } path } => await _previewLoader.FromFileIconAsync( path, token: decodeCts.Token ),
				_ => null,
			};
		} catch( OperationCanceledException ) { } catch( Exception ex ) {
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
		if( this._pipWindow is null ) {
			return;
		}
		string? label = this.ViewModel.PreviewTargetLabel;
		if( string.IsNullOrWhiteSpace( label )
			&& this.ViewModel.SelectedEntries is [ EntryRow single ]
			&& !string.IsNullOrWhiteSpace( single.Name ) ) {
			label = single.Name;
		}
		string title = !string.IsNullOrWhiteSpace( label ) ? $"Preview — {label}" : "Preview";
		this._pipWindow.SetPreview( this.OdooEntryImage?.Source, this.ViewModel.PreviewStatusText, title );
	}

	private void OnTogglePipClicked( object sender, RoutedEventArgs e )
	{
		if( _pipWindow is not null ) {
			ReturnPreviewToPage();
			return;
		}
		try {
			PipWindow pip = new();
			pip.ReturnRequested += OnPipReturnRequested;
			pip.Closed += OnPipWindowClosed;
			_pipWindow = pip;
			SyncInspectorVisibility();
			SyncPipPreview();
			pip.Activate();
		} catch( Exception ex ) {
			_pipWindow = null;
			HackLogger.Error( "FileManager", $"Opening PiP preview window failed: {ex.Message}", ex );
		}
	}

	private void ReturnPreviewToPage()
	{
		if( DetachPip() is not { } pip )
			return;
		try {
			pip.Close();
		} catch { }
	}

	private PipWindow? DetachPip()
	{
		if( _pipWindow is not { } pip )
			return null;
		_pipWindow = null;
		pip.ReturnRequested -= OnPipReturnRequested;
		pip.Closed -= OnPipWindowClosed;
		SyncInspectorVisibility();
		return pip;
	}

	private void OnPipReturnRequested( object? sender, EventArgs e ) => ReturnPreviewToPage();
	private void OnPipWindowClosed( object sender, WindowEventArgs args ) => DetachPip();

	private void CopyPathFlyout_Opening( object? sender, object e )
	{
		string? relative = ResolveCurrentFolderPath( absolute: false );
		string? absolute = ResolveCurrentFolderPath( absolute: true );
		CopyRelativePathItem.IsEnabled = !string.IsNullOrWhiteSpace( relative );
		CopyAbsolutePathItem.IsEnabled = !string.IsNullOrWhiteSpace( absolute );
		ToolTipService.SetToolTip( CopyRelativePathItem, relative );
		ToolTipService.SetToolTip( CopyAbsolutePathItem, absolute );
	}

	private async void CopyRelativePath_Click( object sender, RoutedEventArgs e )
		=> await CopyBreadcrumbPathAsync( absolute: false );

	private async void CopyAbsolutePath_Click( object sender, RoutedEventArgs e )
		=> await CopyBreadcrumbPathAsync( absolute: true );

	private string? ResolveCurrentFolderPath( bool absolute )
	{
		string? treePath = ViewModel.LastSelectedNodePath ?? LastSelectedNode?.LinkedData.FullPath;
		IEnumerable<string?> breadcrumbNames = BreadcrumbPath.Select( static item => item.Name );
		return absolute
			? PathCopyRules.ResolveFolderAbsolutePath( treePath, breadcrumbNames )
			: PathCopyRules.ResolveFolderRelativePath( treePath, breadcrumbNames );
	}

	private Task CopyBreadcrumbPathAsync( bool absolute )
	{
		return this.RunLeaveGuardedAsync( "Copy path", async token => {
			string? path = this.ResolveCurrentFolderPath( absolute );
			if( string.IsNullOrWhiteSpace( path ) || !ClipboardHelper.TrySetText( path, "FileManager" ) ) {
				return;
			}

			int version = ++this._copyFeedbackVersion;
			this.CopyPathIcon.Glyph = "\uE8FB";
			this.CopyPathLabel.Text = "Copied";
			if( !await CtsHelper.DelayAsync( 1400, token ) || this._left || version != this._copyFeedbackVersion ) {
				return;
			}
			this.CopyPathIcon.Glyph = "\uE8C8";
			this.CopyPathLabel.Text = "Copy path";
		} );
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
		if( this._left || this._manageTypesOpening ) {
			return;
		}
		this._manageTypesOpening = true;
		try {
			await this.RunLeaveGuardedAsync( "Opening file type manager", async token => {
				(OdooFileTypeManagerView Page, Window Window)? created = await WindowHelper.TryCreateWindowAndPageAsync<OdooFileTypeManagerView>(
					presetName: WindowHelper.Presets.OdooFileTypeManagerView, ct: token );
				if( created is not (OdooFileTypeManagerView page, Window window ) ) {
					return;
				}
				if( this._left || token.IsCancellationRequested ) {
					WindowHelper.UnregisterPageWindow( page );
					try {
						window.Close();
					} catch { }
					return;
				}
				window.Title = "File Types & Filters";
				page.StoreWindowInstance( window );
			} );
		} finally {
			this._manageTypesOpening = false;
		}
	}

	private void FocusEntryFromChanges( EntryRow? entry )
	{
		if( entry is null )
			return;
		ListTabs.SelectedItem = RootEntryList;
		SelectEntryRows( [ entry ], focus: true, scroll: true );
	}

	private void RegisterKeyboardShortcuts()
	{
		if( this.KeyboardAccelerators.Count > 0 ) {
			return;
		}

		KeyboardAccelerator refresh = new() { Key = VirtualKey.F5 };
		refresh.Invoked += ( _, e ) => {
			if( this._left ) {
				return;
			}
			e.Handled = true;
			this.ViewModel.RefreshFromServer();
		};
		this.KeyboardAccelerators.Add( refresh );

		KeyboardAccelerator navigateUp = new() { Key = VirtualKey.Up, Modifiers = VirtualKeyModifiers.Menu };
		navigateUp.Invoked += ( _, e ) => {
			if( this._left || this.LastSelectedNode?.Parent is not { Depth: >= 0 } parent ) {
				return;
			}
			e.Handled = true;
			this.JumpToTreeNode( parent );
		};
		this.KeyboardAccelerators.Add( navigateUp );
	}
}