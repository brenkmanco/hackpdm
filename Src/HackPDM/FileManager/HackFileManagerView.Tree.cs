using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Controls;
using HackPDM.Core.Automation;
using HackPDM.Core.Configuration;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.Infrastructure;
using HackPDM.Storage;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

using TreeView = Microsoft.UI.Xaml.Controls.TreeView;

namespace HackPDM.FileManager;

public sealed partial class HackFileManagerView
{
	private const int TreeRebuildCooldownMs = 50;
	private const int FolderFilterDebounceMs = 150;
	private const int TreeSelectionDebounceMs = 75;
	private const string ChangeBadgeTag = "change-badge";

	private static readonly SolidColorBrush SyncedDotBrush = new( UiColors.ToUiColor( 0xFF_F0AD32 ) );
	private static readonly SolidColorBrush LocalDotBrush = new( UiColors.ToUiColor( 0xFF_28BD60 ) );
	private static readonly SolidColorBrush RemoteDotBrush = new( UiColors.ToUiColor( 0xFF_2998E6 ) );
	private static readonly SolidColorBrush CreatedBadgeBrush = new( UiColors.ToUiColor( 0xFF_2E9E44 ) );
	private static readonly SolidColorBrush DeletedBadgeBrush = new( UiColors.ToUiColor( 0xFF_D13438 ) );
	private static readonly SolidColorBrush UpdatedBadgeBrush = new( UiColors.ToUiColor( 0xFF_C78400 ) );

	private readonly Dictionary<TreeViewNode, (long Tick, LocalChangeKind Kind)> _recentBadges = [];
	private readonly Dictionary<TreeViewNode, Task> _expandingNodes = [];
	private readonly List<(Storyboard Story, Panel Panel, TextBlock Badge, EventHandler<object> Completed)> _activeBadgeStories = [];
	private long _badgeWindowStartTick;
	private int _badgesInWindow;

	private CancellationTokenSource? _treeSelectionCancellation;
	private CancellationTokenSource? _treeRebuildCts;
	private CancellationTokenSource? _treeLayerCts;
	private Task? _treeFilterTask;
	private long _lastTreeRebuildTick = long.MinValue / 2;
	private DirectoryNode? _fullTreeRoot;
	private int _totalTreeFolderCount;
	private bool _isFilteringTree;
	private bool _suppressFilterTextChanged;
	private TreeViewNode? _loadingNode;
	private string? _loadingTreePath;
	private int? _loadingDirectoryId;
	private int _locateDepth;
	private TreeViewNode? _locateTargetNode;

	public TreeViewNode? LastSelectedNode { get; set; }
	public Task? TreeSelectionTask { get; private set; }
	internal int BadgesShown { get; private set; }

	private void DisposeTree()
	{
		this.StopAllFolderBadges();
		this._expandingNodes.Clear();
		CtsHelper.CancelAndDispose( ref this._treeLayerCts );
		CtsHelper.CancelAndDispose( ref this._treeRebuildCts );
		CtsHelper.CancelAndDispose( ref this._treeSelectionCancellation );
	}

	private Task OnTreeLoadedAsync( DirectoryNode root )
		=> RunTreeRebuildAsync( async token => {
			long elapsed = Environment.TickCount64 - _lastTreeRebuildTick;
			if( _fullTreeRoot is not null && elapsed < TreeRebuildCooldownMs && DispatcherQueue is not null ) {
				if( !await CtsHelper.DelayAsync( ( int )Math.Max( 10, TreeRebuildCooldownMs - elapsed ), token ) || _left )
					return;
			}
			_fullTreeRoot = root;
			await RebuildDisplayedTreeCoreAsync( FolderFilterBox.Text, token );
		}, "Rebuilding directory tree" );

	private Task RebuildDisplayedTreeAsync( string? filterText, int debounceMs )
		=> RunTreeRebuildAsync( async token => {
			if( debounceMs > 0 && !await CtsHelper.DelayAsync( debounceMs, token ) )
				return;
			if( !_left && !token.IsCancellationRequested )
				await RebuildDisplayedTreeCoreAsync( filterText, token );
		}, "Filtering directory tree" );

	private async Task RunTreeRebuildAsync( Func<CancellationToken, Task> work, string actionName )
	{
		if( _left )
			return;
		var (_, linked, token) = CtsHelper.BeginLinked( ref _treeRebuildCts, _leaveCts );
		using CancellationTokenSource? linkedGuard = linked;
		if( token.IsCancellationRequested )
			return;
		try {
			await work( token );
		} catch( OperationCanceledException ) { } catch( ObjectDisposedException ) { } catch( Exception ex ) {
			HackLogger.Warn( "FileManager", $"{actionName} failed: {ex.Message}", ex );
		}
	}

	private bool IsSameLoadingTarget( TreeData data )
		=> _loadingTreePath is not null
			&& PwaPaths.SameTreePath( data.FullPath, _loadingTreePath )
			&& data.DirectoryId == _loadingDirectoryId;

	private async Task RebuildDisplayedTreeCoreAsync( string? filterText, CancellationToken token )
	{
		if( this._fullTreeRoot is not { } fullRoot || this._left || token.IsCancellationRequested ) {
			return;
		}

		string query = filterText?.Trim() ?? string.Empty;
		bool isFiltering = query.Length > 0;
		if( isFiltering && !this.ViewModel.IsFullTreeLoaded ) {
			this.ViewModel.IsTreeLoading = true;
			this.ViewModel.TreeLoadingStatus = "Loading all folders for search…";
			try {
				DirectoryNode? loadedFullRoot = await this.ViewModel.EnsureFullTreeForFilterAsync( token );
				if( this._left || token.IsCancellationRequested ) {
					return;
				}
				if( loadedFullRoot is not null ) {
					this._fullTreeRoot = loadedFullRoot;
					fullRoot = loadedFullRoot;
				}
			} finally {
				if( !this._left ) {
					this.ViewModel.IsTreeLoading = false;
				}
			}
		}

		(TreePlanNode? plan, int shownCount, int totalCount) = await this.ViewModel.BuildTreePlanAsync( fullRoot, query, token );
		if( this._left || token.IsCancellationRequested ) {
			return;
		}

		CtsHelper.Replace( ref this._treeLayerCts );
		this._expandingNodes.Clear();
		this._totalTreeFolderCount = totalCount;
		this._lastTreeRebuildTick = Environment.TickCount64;
		this._recentBadges.Clear();
		this._isFilteringTree = isFiltering;

		if( plan is null ) {
			this.OdooDirectoryTree.RootNodes.Clear();
			this.EmptyTreeFilterPanel.Visibility = Visibility.Visible;
			this.TreeSummaryText.Text = $"0 / {this._totalTreeFolderCount} folders matching \"{query}\"";
			return;
		}

		this.EmptyTreeFilterPanel.Visibility = Visibility.Collapsed;
		await DirectoryTreeBuilder.BuildSlicedAsync( this.OdooDirectoryTree, plan, sliceBudgetMs: 8, token );
		if( this._left || token.IsCancellationRequested ) {
			return;
		}

		if( !this._isFilteringTree && this.ViewModel.ExpandedPaths.Count == 0 && this.OdooDirectoryTree.RootNodes.Count > 0 ) {
			TreeViewNode firstRoot = this.OdooDirectoryTree.RootNodes[ 0 ];
			if( !firstRoot.IsExpanded ) {
				firstRoot.LinkedData.IsExpanded = true;
			}
			this.ViewModel.SetExpanded( firstRoot.LinkedData.FullPath, true );
		}

		this.RestoreSelectionAfterTreeRebuild( plan );

		this.TreeSummaryText.Text = this._isFilteringTree
			? $"{shownCount} / {this._totalTreeFolderCount} folders matching \"{query}\""
			: $"{this._totalTreeFolderCount} folder{( this._totalTreeFolderCount == 1 ? string.Empty : "s" )}";
	}

	private void RestoreSelectionAfterTreeRebuild( TreePlanNode plan )
	{
		if( OdooDirectoryTree.FindTreeNode( ViewModel.LastSelectedNodePath ?? string.Empty ) is { Node: { } node } data ) {
			data.EnsureVisible( OdooDirectoryTree );
			if( !ReferenceEquals( LastSelectedNode, node ) )
				SelectDirectory( node );
			if( _locateDepth == 0
				&& ( !IsSameLoadingTarget( data ) || ( ViewModel.IsEntriesStale && TreeSelectionTask is not { IsCompleted: false } ) ) ) {
				_loadingNode = node;
				_ = LoadSelectedEntriesAsync();
			}
			return;
		}
		if( _isFilteringTree )
			return;

		TreeData? fallback = !string.IsNullOrEmpty( ViewModel.LastSelectedNodePath )
			&& TreeRules.FindNearestAncestorPath( ViewModel.LastSelectedNodePath, plan ) is { } ancestorPath
			? OdooDirectoryTree.FindTreeNode( ancestorPath )
			: null;
		_loadingNode = null;
		_loadingTreePath = null;
		_loadingDirectoryId = null;

		if( fallback is { Node: { } fallbackNode } ) {
			SelectDirectory( fallbackNode );
			_ = LoadSelectedEntriesAsync();
			fallback.EnsureVisible( OdooDirectoryTree );
			return;
		}

		bool hadSelection = LastSelectedNode is not null || ViewModel.SelectedDirectory is not null;
		SelectDirectory( null );
		if( hadSelection ) {
			CtsHelper.CancelAndDispose( ref _treeSelectionCancellation );
			ViewModel.Entries.ClearIfNonEmpty();
			ViewModel.SelectedEntries = [];
			ViewModel.IsEmptyDirectory = false;
			ViewModel.IsListLoaded = false;
			_ = ViewModel.ShowEntryDetailsAsync( null );
		}
	}

	private void SelectDirectory( TreeViewNode? node )
	{
		LastSelectedNode = node;
		FoldersPaneCard.SyncSelection( node );
		ViewModel.SelectedDirectory = node?.LinkedData is { } data
			? new DirectoryRef(
				data.Name ?? string.Empty,
				data.DirectoryId ?? 0,
				data.FullPath ?? data.Name ?? string.Empty,
				data.Origin == FolderOriginKind.RemoteOnly )
			: null;
		UpdateBreadcrumbBarControls( node );
	}

	private void UpdateBreadcrumbBarControls( TreeViewNode? node )
	{
		this.NavigateUpButton.IsEnabled = node?.Parent is { Depth: >= 0 };
		this.CopyPathButton.IsEnabled = node is not null;

		TreeData? data = node?.LinkedData;
		int childCount = data?.SubfolderCount ?? ( node?.Children.Count ?? 0 );
		bool hasSubfolders = data?.HasSubfolders ?? ( childCount > 0 );
		this.SubfolderMenuButton.Visibility = hasSubfolders.ToVisibility();
		if( childCount > 0 ) {
			this.SubfolderMenuLabel.Text = $"{childCount} subfolder{( childCount == 1 ? string.Empty : "s" )}";
		} else if( hasSubfolders ) {
			this.SubfolderMenuLabel.Text = "Subfolders";
		}

		if( data is not null ) {
			this.CurrentFolderOriginText.Text = data.OriginLabel;
			this.CurrentFolderOriginDot.Fill = data.Origin switch {
				FolderOriginKind.LocalOnly => LocalDotBrush,
				FolderOriginKind.RemoteOnly => RemoteDotBrush,
				_ => SyncedDotBrush,
			};
			this.CurrentFolderOriginPill.Visibility = Visibility.Visible;
		} else {
			this.CurrentFolderOriginPill.Visibility = Visibility.Collapsed;
		}
	}

	private void JumpToTreeNode( TreeViewNode node )
	{
		node.LinkedData.EnsureVisible( this.OdooDirectoryTree );
		if( !ReferenceEquals( this.LastSelectedNode, node ) ) {
			this.SelectDirectory( node );
		}
	}

	private void OnTreeNodeExpansionChanged( TreeViewNode? node, bool expanded )
	{
		if( node is null || this._left ) {
			return;
		}
		if( !this._isFilteringTree ) {
			this.ViewModel.SetExpanded( node.LinkedData.FullPath, expanded );
		}
		if( !expanded || this._isFilteringTree ) {
			return;
		}
		if( this.NeedsLayerMaterialization( node ) ) {
			_ = this.EnsureNodeLayerMaterializedAsync( node );
		}
	}

	private bool NeedsLayerMaterialization( TreeViewNode node )
	{
		if( node.Children.Count == 0 && node.HasUnrealizedChildren ) {
			return true;
		}
		string? fullPath = node.LinkedData.FullPath;
		if( string.IsNullOrEmpty( fullPath ) ) {
			return false;
		}
		DirectoryNode? dirNode = this.ViewModel.FindDirectoryNode( fullPath );
		return dirNode is not null && !dirNode.ChildrenLoaded;
	}

	private Task EnsureNodeLayerMaterializedAsync( TreeViewNode node )
	{
		if( this._left || string.IsNullOrEmpty( node.LinkedData.FullPath ) ) {
			return Task.CompletedTask;
		}
		if( this._expandingNodes.TryGetValue( node, out Task? inFlight ) ) {
			return inFlight;
		}
		Task expandTask = this.ExpandNodeLayerCoreAsync( node );
		if( !expandTask.IsCompleted ) {
			this._expandingNodes[ node ] = expandTask;
		}
		return expandTask;
	}

	private async Task ExpandNodeLayerCoreAsync( TreeViewNode node )
	{
		TreeData nodeData = node.LinkedData;
		string? fullPath = nodeData.FullPath;
		if( string.IsNullOrEmpty( fullPath ) ) {
			return;
		}

		CancellationTokenSource? linkedCts = this.CreateLayerOperationCts();
		if( linkedCts is null ) {
			return;
		}

		using CancellationTokenSource guard = linkedCts;
		CancellationToken token = guard.Token;
		try {
			DirectoryNode? updatedParent = await this.ViewModel.LoadDirectoryLayerAsync( fullPath, forceRemote: false, token );
			if( this._left || token.IsCancellationRequested ) {
				return;
			}
			if( !this.IsNodeStillAttachedToTree( node ) ) {
				return;
			}
			if( updatedParent is null ) {
				if( node.Children.Count == 0 && node.IsExpanded ) {
					node.LinkedData.IsExpanded = false;
					if( !this._isFilteringTree ) {
						this.ViewModel.SetExpanded( fullPath, false );
					}
				}
				return;
			}

			await this.PopulateNodeChildrenFromDirectoryAsync( node, updatedParent, fullPath, token );
		} catch( OperationCanceledException ) {
		} catch( ObjectDisposedException ) {
		} catch( Exception ex ) {
			HackLogger.Warn( "FileManager", $"Expanding folder '{fullPath}' failed: {ex.Message}", ex );
		} finally {
			this._expandingNodes.Remove( node );
		}
	}

	private async Task MaterializeLoadedLayerInPlaceAsync( TreeViewNode node, CancellationToken token )
	{
		if( this._expandingNodes.TryGetValue( node, out Task? inFlight ) ) {
			await inFlight;
			return;
		}
		string? fullPath = node.LinkedData.FullPath;
		if( string.IsNullOrEmpty( fullPath ) || this._left || token.IsCancellationRequested ) {
			return;
		}
		DirectoryNode? parentDir = this.ViewModel.FindDirectoryNode( fullPath );
		if( parentDir is null ) {
			return;
		}
		await this.PopulateNodeChildrenFromDirectoryAsync( node, parentDir, fullPath, token );
	}

	private async Task PopulateNodeChildrenFromDirectoryAsync(
		TreeViewNode node,
		DirectoryNode parentDir,
		string fullPath,
		CancellationToken token )
	{
		TreeData nodeData = node.LinkedData;
		IReadOnlyList<TreePlanNode> childPlans = this.ViewModel.ReadTreeLocked( ( _, expandedPaths ) =>
			TreeRules.BuildChildrenPlan(
				parentDir,
				fullPath,
				Math.Max( 0, node.Depth ),
				nodeData.IsLastSibling,
				nodeData.AncestorContinuations,
				expandedPaths,
				token ) );

		if( this._left || token.IsCancellationRequested || !this.IsNodeStillAttachedToTree( node ) ) {
			return;
		}

		await DirectoryTreeBuilder.PopulateChildrenLayerAsync( this.OdooDirectoryTree, node, childPlans, token: token );
		if( this._left || token.IsCancellationRequested ) {
			return;
		}
		if( childPlans.Count == 0 && !this._isFilteringTree ) {
			this.ViewModel.SetExpanded( fullPath, false );
		}

		if( ReferenceEquals( this.LastSelectedNode, node ) ) {
			this.UpdateBreadcrumbBarControls( node );
		}
		this.UpdateTreeSummaryCount();
		this.FoldersPaneCard.RefreshBranchGuides();
	}

	private CancellationTokenSource? CreateLayerOperationCts()
	{
		this._treeLayerCts ??= new CancellationTokenSource();
		return CtsHelper.TryLink( this._treeLayerCts.Token, this._leaveCts );
	}

	private bool IsNodeStillAttachedToTree( TreeViewNode node )
	{
		TreeViewNode current = node;
		while( current.Parent is { Depth: >= 0 } parent ) {
			current = parent;
		}
		for( int i = 0; i < this.OdooDirectoryTree.RootNodes.Count; i++ ) {
			if( ReferenceEquals( this.OdooDirectoryTree.RootNodes[ i ], current ) ) {
				return true;
			}
		}
		return false;
	}

	private void UpdateTreeSummaryCount()
	{
		if( this._isFilteringTree || this._left ) {
			return;
		}
		int count = this.ViewModel.ReadTreeLocked( static ( root, _ ) => root?.CountRecursive() ?? 0 );
		if( count > 0 ) {
			this._totalTreeFolderCount = count;
			this.TreeSummaryText.Text = $"{count} folder{( count == 1 ? string.Empty : "s" )}";
		}
	}

	private static TreeViewNode? FindChildTreeNode( TreeViewNode parent, string name )
	{
		for( int i = 0; i < parent.Children.Count; i++ ) {
			TreeViewNode candidate = parent.Children[ i ];
			if( string.Equals( candidate.LinkedData.Name, name, StringComparison.OrdinalIgnoreCase ) ) {
				return candidate;
			}
		}
		return null;
	}

	private void RecordExpandedState()
	{
		if( _isFilteringTree )
			return;
		foreach( TreeViewNode root in OdooDirectoryTree.RootNodes )
			RecordExpandedRecursive( root );
	}

	private void RecordExpandedRecursive( TreeViewNode node )
	{
		ViewModel.SetExpanded( node.LinkedData.FullPath, node.IsExpanded );
		foreach( TreeViewNode child in node.Children )
			RecordExpandedRecursive( child );
	}

	private void OnThemeChanged()
	{
		this.FoldersPaneCard.SyncThemeBranchLines();
		this.RefreshEntryRowStatusBrushes();
		this.RefreshGroupedAlternateRows();
	}

	private void NavigateUp_Click( object sender, RoutedEventArgs e )
	{
		if( LastSelectedNode?.Parent is { Depth: >= 0 } parent )
			JumpToTreeNode( parent );
	}

	private void OdooDirectoryBreadcrumb_ItemClicked( BreadcrumbBar sender, BreadcrumbBarItemClickedEventArgs args )
	{
		if( args.Item is TreeData { Node: { } node } )
			JumpToTreeNode( node );
	}

	private void OnTreeViewItemLoaded( TreeViewItem item )
	{
		if( item.Content is Panel panel )
			RemoveFolderBadges( panel );
	}

	private void FolderFilterBox_TextChanged( object sender, TextChangedEventArgs e )
	{
		if( _suppressFilterTextChanged )
			return;
		string text = FolderFilterBox.Text;
		bool empty = string.IsNullOrWhiteSpace( text );
		ClearFilterButton.Visibility = ( !empty ).ToVisibility();
		_treeFilterTask = RebuildDisplayedTreeAsync( text, debounceMs: empty ? 0 : FolderFilterDebounceMs );
	}

	private void ClearFilterButton_Click( object sender, RoutedEventArgs e )
	{
		FolderFilterBox.Text = string.Empty;
		ClearFilterButton.Visibility = Visibility.Collapsed;
	}

	private void FolderFilterBox_KeyDown( object sender, KeyRoutedEventArgs e )
	{
		if( e.Key == Windows.System.VirtualKey.Escape && !string.IsNullOrEmpty( FolderFilterBox.Text ) ) {
			e.Handled = true;
			ClearFilterButton_Click( sender, e );
		}
	}

	private void HandleTreeSelectionChanged( TreeView sender, TreeViewSelectionChangedEventArgs args )
	{
		try {
			if( args.AddedItems.FirstOrDefault() is not TreeData { Node: { } node } data )
				return;
			if( ( _locateDepth > 0 && !ReferenceEquals( node, _locateTargetNode ) ) || node == _loadingNode )
				return;
			if( IsSameLoadingTarget( data ) && ( TreeSelectionTask is { IsCompleted: false } || !ViewModel.IsEntriesStale ) ) {
				_loadingNode = node;
				if( !ReferenceEquals( LastSelectedNode, node ) )
					SelectDirectory( node );
				return;
			}

			SelectDirectory( node );
			_ = LoadSelectedEntriesAsync( debounceMs: TreeSelectionDebounceMs );
		} catch( Exception ex ) {
			HackLogger.Warn( "FileManager", $"Tree selection failed: {ex.Message}", ex );
		}
	}

	private void HandleTreeRightTapped( RightTappedRoutedEventArgs e )
	{
		TreeViewNode? node = null;
		if( ( e.OriginalSource as DependencyObject ).FindAncestor<TreeViewItem>( this.OdooDirectoryTree ) is { } item ) {
			node = this.OdooDirectoryTree.NodeFromContainer( item ) ?? ( item.DataContext as TreeData )?.Node;
		}
		node ??= ( ( e.OriginalSource as FrameworkElement )?.DataContext as TreeData )?.Node;
		if( node is null ) {
			return;
		}
		if( !ReferenceEquals( this.OdooDirectoryTree.SelectedNode, node ) ) {
			this.OdooDirectoryTree.SelectedNode = node;
		}
		if( !ReferenceEquals( this.LastSelectedNode, node ) ) {
			this.SelectDirectory( node );
		}
	}

	private void TreeContextFlyout_Opening( object? sender, object e )
	{
		if( this.LastSelectedNode is null && this.OdooDirectoryTree.SelectedNode is { } selectedNode ) {
			this.SelectDirectory( selectedNode );
		}
		this.ViewModel.RefreshDirectoryContextMenuState();
		SyncMenuFlyoutEnabledStates( sender as MenuFlyout ?? this.TreeContextFlyout );
	}

	private void HandleTreeLostFocus()
	{
		if( OdooDirectoryTree.SelectedNode is { } node && !ReferenceEquals( LastSelectedNode, node ) )
			SelectDirectory( node );
	}

	private async void SubfolderMenuButton_Click( object sender, RoutedEventArgs e )
	{
		try {
			if( this.LastSelectedNode is not { } node || this._left ) {
				return;
			}
			if( !this._isFilteringTree && this.NeedsLayerMaterialization( node ) ) {
				await this.EnsureNodeLayerMaterializedAsync( node );
				if( this._left || !ReferenceEquals( this.LastSelectedNode, node ) ) {
					return;
				}
			}
			if( node.Children.Count == 0 ) {
				return;
			}

			MenuFlyout flyout = new();
			foreach( TreeViewNode child in node.Children ) {
				TreeData data = child.LinkedData;
				string suffix = data.Origin == FolderOriginKind.Synced ? string.Empty : $"  [{data.OriginLabel}]";
				SolidColorBrush folderTint = data.Origin switch
				{
					FolderOriginKind.LocalOnly => LocalDotBrush,
					FolderOriginKind.RemoteOnly => RemoteDotBrush,
					_ => SyncedDotBrush,
				};
				MenuFlyoutItem item = new()
				{
					Text = $"{data.Name}{suffix}",
					Icon = new FontIcon { Glyph = "\uE8B7", Foreground = folderTint },
				};
				TreeViewNode captured = child;
				item.Click += ( _, _ ) => this.JumpToTreeNode( captured );
				flyout.Items.Add( item );
			}
			flyout.ShowAt( this.SubfolderMenuButton );
		} catch( OperationCanceledException ) {
		} catch( ObjectDisposedException ) {
		} catch( Exception ex ) {
			HackLogger.Warn( "FileManager", $"Opening subfolder menu failed: {ex.Message}", ex );
		}
	}

	private async Task ReloadEntriesAsync()
	{
		try {
			if( ViewModel.SelectedDirectory is null && OdooDirectoryTree.SelectedNode is null )
				return;
			if( LastSelectedNode is null && OdooDirectoryTree.SelectedNode is { } treeSelected )
				SelectDirectory( treeSelected );
			await LoadSelectedEntriesAsync();
		} catch( OperationCanceledException ) { } catch( ObjectDisposedException ) { } catch( Exception ex ) {
			HackLogger.Warn( "FileManager", $"Reloading entries failed: {ex.Message}", ex );
		}

		if( _left )
			return;
		ListViewBase activeList = IsUsingGroupedList ? GroupedEntryList : OdooEntryList;
		if( activeList.SelectedItems.FirstSelected<EntryRow>() is { } selectedRow )
			activeList.ScrollIntoView( selectedRow );
	}

	private Task LoadSelectedEntriesAsync( int debounceMs = 0 )
	{
		bool sameFolder = this._loadingTreePath is not null
			&& PwaPaths.SameTreePath( this._loadingTreePath, this.ViewModel.LastSelectedNodePath )
			&& this._loadingDirectoryId == this.ViewModel.SelectedDirectory?.DirectoryId;

		this._loadingNode = this.LastSelectedNode;
		this._loadingTreePath = this.ViewModel.LastSelectedNodePath;
		this._loadingDirectoryId = this.ViewModel.SelectedDirectory?.DirectoryId;
		CancellationTokenSource next = CtsHelper.Replace( ref this._treeSelectionCancellation );
		if( !sameFolder ) {
			if( this.ViewModel.SelectedEntries.Count > 0 ) {
				this.ViewModel.SelectedEntries = [];
			}
			this.ClearEntryListUiSelection();
			_ = this.ViewModel.ShowEntryDetailsAsync( null );
		}
		this.ViewModel.IsListLoaded = false;
		return this.TreeSelectionTask = this.LoadAndRestoreAsync( next.Token, debounceMs );
	}

	private void ClearEntryListUiSelection()
	{
		if( this.IsUsingGroupedList ) {
			if( this.GroupedEntryList is { SelectedItems.Count: > 0 } grouped ) {
				this.WithSyncingGroupedSelection( () => grouped.SelectedItems.Clear() );
			}
			return;
		}
		if( this.OdooEntryList is { SelectedItems.Count: > 0 } flat ) {
			using IDisposable suppression = this._suppressEntrySelectionSync.Enter();
			flat.SetSelectionBatch( [] );
		}
	}

	private async Task LoadAndRestoreAsync( CancellationToken token, int debounceMs )
	{
		try {
			if( debounceMs > 0 && !await CtsHelper.DelayAsync( debounceMs, token ) )
				return;
			if( _left || token.IsCancellationRequested )
				return;
			await ViewModel.LoadEntriesAsync( token );

			bool restorePending = _restorePending;
			_restorePending = false;
			if( !restorePending || token.IsCancellationRequested || _left )
				return;

			RestoreSortArrow();
			if( IsUsingGroupedList && CurrentGroupingTask is { IsCompleted: false } gt )
				await gt;
			if( token.IsCancellationRequested || _left )
				return;

			IReadOnlyList<EntryRow> rows = ViewModel.TakeSelectionToRestore();
			if( rows.Count > 0 )
				SelectEntryRows( rows );
		} catch( OperationCanceledException ) { } catch( ObjectDisposedException ) { } catch( Exception ex ) {
			HackLogger.Warn( "FileManager", $"Loading folder entries failed: {ex.Message}", ex );
		}
	}

	private async Task WaitWithTimeoutAsync( Func<CancellationToken, Task> wait, int seconds )
	{
		using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource( _leaveCts.Token );
		timeout.CancelAfter( TimeSpan.FromSeconds( seconds ) );
		await wait( timeout.Token );
	}

	private async Task OnLocateRequestedAsync( IReadOnlyList<string> segmentsBelowRoot, string? fileName, bool notifyOnFailure = true )
	{
		_locateDepth++;
		_locateTargetNode = null;
		try {
			await WaitWithTimeoutAsync( ViewModel.WaitForTreeLoadedAsync, seconds: 30 );

			if( !string.IsNullOrEmpty( FolderFilterBox.Text ) || _isFilteringTree ) {
				UiGuards.RunSuppressed(
					ref _suppressFilterTextChanged,
					() => ClearFilterButton_Click( ClearFilterButton, new RoutedEventArgs() ) );
				_treeFilterTask = RebuildDisplayedTreeAsync( string.Empty, debounceMs: 0 );
			}

			if( this._treeFilterTask is { IsCompleted: false } filterTask ) {
				await filterTask;
			}
			if( this._left || this.OdooDirectoryTree.RootNodes.Count == 0 ) {
				return;
			}

			string[] cleanSegments = [ .. segmentsBelowRoot.Where( static p => p.Length > 0 ) ];
			if( cleanSegments.Length > 0 ) {
				await this.ViewModel.EnsureDirectoryPathLoadedAsync( cleanSegments, forceRemote: false, this._leaveCts.Token );
				if( this._left || this.OdooDirectoryTree.RootNodes.Count == 0 ) {
					return;
				}
			}

			TreeViewNode node = this.OdooDirectoryTree.RootNodes[ 0 ];
			for( int i = 0; i < cleanSegments.Length; i++ ) {
				string part = cleanSegments[ i ];
				TreeViewNode? next = FindChildTreeNode( node, part );
				if( next is null ) {
					await this.MaterializeLoadedLayerInPlaceAsync( node, this._leaveCts.Token );
					if( this._left ) {
						return;
					}
					next = FindChildTreeNode( node, part );
				}
				if( next is null ) {
					throw new ArgumentException( $"Directory '{part}' not found in folder tree.", nameof( segmentsBelowRoot ) );
				}
				if( !node.IsExpanded ) {
					node.LinkedData.IsExpanded = true;
					this.ViewModel.SetExpanded( node.LinkedData.FullPath, true );
				}
				node = next;
			}
			this.FoldersPaneCard.RefreshBranchGuides();
			this._locateTargetNode = node;

			bool changedFolder = !ReferenceEquals( LastSelectedNode, node );
			if( changedFolder ) {
				SelectDirectory( node );
				Task loadTask = LoadSelectedEntriesAsync();
				node.LinkedData.EnsureVisible( OdooDirectoryTree );
				await loadTask;
			} else {
				node.LinkedData.EnsureVisible( OdooDirectoryTree );
				if( TreeSelectionTask is { } inFlight )
					await inFlight;
				else if( !ViewModel.IsListLoaded )
					await LoadSelectedEntriesAsync();
			}

			await WaitWithTimeoutAsync( ViewModel.WaitForListLoadedAsync, seconds: 60 );
			if( IsUsingGroupedList && CurrentGroupingTask is { IsCompleted: false } gt )
				await gt;
			if( _left || fileName is null || !ReferenceEquals( LastSelectedNode, node ) )
				return;

			EntryRow entry = ViewModel.Entries.FirstOrDefault( e => string.Equals( e.Name, fileName, StringComparison.OrdinalIgnoreCase ) )
				?? throw new ArgumentException( $"Entry '{fileName}' was not found in '{node.LinkedData.FullPath}'.", nameof( fileName ) );
			if( this.ListTabs is not null && this.RootEntryList is not null && !ReferenceEquals( this.ListTabs.SelectedItem, this.RootEntryList ) ) {
				this.ListTabs.SelectedItem = this.RootEntryList;
			}
			SelectEntryRows( [ entry ], focus: true, scroll: true );
		} catch( OperationCanceledException ) { } catch( ObjectDisposedException ) { } catch( Exception ex ) {
			HackLogger.Warn( "FileManager", $"Unable to find search selection '{fileName}': {ex.Message}", ex );
			if( notifyOnFailure && AutomationDialogScope.ActiveMode is null )
				await ViewModel.NotifyLocateFailedAsync( ex.Message );
		} finally {
			_locateTargetNode = null;
			_locateDepth--;
		}
	}

	private void ShowFolderBadge( string treePath, LocalChangeKind kind )
	{
		if( _left || OdooDirectoryTree.RootNodes.Count == 0 )
			return;
		TreeViewNode? node = FolderBadgeRules.ResolveVisibleNode(
			OdooDirectoryTree.RootNodes[ 0 ], PwaPaths.Segments( treePath ),
			static n => n.IsExpanded, static n => n.Children, static n => n.LinkedData.Name );
		if( node is null || OdooDirectoryTree.ContainerFromNode( node ) is not TreeViewItem { Content: Panel panel, IsLoaded: true } )
			return;

		long now = Environment.TickCount64;
		(long Tick, LocalChangeKind Kind)? recent = _recentBadges.TryGetValue( node, out var prev ) ? prev : null;
		if( !FolderBadgeRules.ShouldShowBadge( now, recent, kind, ref _badgeWindowStartTick, ref _badgesInWindow ) )
			return;
		_recentBadges[ node ] = (now, kind);

		RemoveFolderBadges( panel );
		(string text, SolidColorBrush brush) = kind switch {
			LocalChangeKind.Created => ("( + ) created", CreatedBadgeBrush),
			LocalChangeKind.Deleted => ("( - ) deleted", DeletedBadgeBrush),
			_ => ("( . ) updated", UpdatedBadgeBrush),
		};
		TextBlock badge = new()
		{
			Text = text,
			Tag = ChangeBadgeTag,
			FontSize = Math.Max( 9, UIStorage.ColumnsInfo.FontSize - 1 ),
			Margin = new Thickness( 8, 0, 0, 0 ),
			VerticalAlignment = VerticalAlignment.Center,
			Foreground = brush,
			Opacity = 0,
		};
		panel.Children.Add( badge );

		DoubleAnimationUsingKeyFrames fade = new();
		fade.KeyFrames.Add( new LinearDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds( 200 ), Value = 1 } );
		fade.KeyFrames.Add( new LinearDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds( 2400 ), Value = 1 } );
		fade.KeyFrames.Add( new LinearDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds( 3200 ), Value = 0 } );
		Storyboard.SetTarget( fade, badge );
		Storyboard.SetTargetProperty( fade, nameof( UIElement.Opacity ) );

		Storyboard story = new();
		story.Children.Add( fade );
		EventHandler<object>? onCompleted = null;
		onCompleted = ( _, _ ) => {
			story.Completed -= onCompleted;
			_activeBadgeStories.RemoveAll( e => ReferenceEquals( e.Story, story ) );
			panel.Children.Remove( badge );
		};
		_activeBadgeStories.Add( (story, panel, badge, onCompleted) );
		story.Completed += onCompleted;
		story.Begin();
		BadgesShown++;
	}

	private void RemoveFolderBadges( Panel panel )
	{
		for( int i = _activeBadgeStories.Count - 1; i >= 0; i-- ) {
			if( ReferenceEquals( _activeBadgeStories[ i ].Panel, panel ) )
				StopBadgeAt( i, removeFromList: true );
		}
		for( int i = panel.Children.Count - 1; i >= 0; i-- ) {
			if( panel.Children[ i ] is TextBlock tb && ChangeBadgeTag.Equals( tb.Tag ) )
				panel.Children.RemoveAt( i );
		}
	}

	private void StopAllFolderBadges()
	{
		for( int i = _activeBadgeStories.Count - 1; i >= 0; i-- )
			StopBadgeAt( i, removeFromList: false );
		_activeBadgeStories.Clear();
		_recentBadges.Clear();
	}

	private void StopBadgeAt( int index, bool removeFromList )
	{
		var (story, panel, badge, completed) = _activeBadgeStories[ index ];
		story.Completed -= completed;
		story.Stop();
		panel.Children.Remove( badge );
		if( removeFromList )
			_activeBadgeStories.RemoveAt( index );
	}
}