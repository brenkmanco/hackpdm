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

	private static readonly SolidColorBrush SyncedDotBrush = new( UiColors.ToUiColor( 0xFF_C69749 ) );
	private static readonly SolidColorBrush LocalDotBrush = new( UiColors.ToUiColor( 0xFF_3FB950 ) );
	private static readonly SolidColorBrush RemoteDotBrush = new( UiColors.ToUiColor( 0xFF_58B4FF ) );
	private static readonly SolidColorBrush CreatedBadgeBrush = new( UiColors.ToUiColor( 0xFF_2E9E44 ) );
	private static readonly SolidColorBrush DeletedBadgeBrush = new( UiColors.ToUiColor( 0xFF_D13438 ) );
	private static readonly SolidColorBrush UpdatedBadgeBrush = new( UiColors.ToUiColor( 0xFF_C78400 ) );

	private readonly Dictionary<TreeViewNode, (long Tick, LocalChangeKind Kind)> _recentBadges = [];
	private readonly List<(Storyboard Story, Panel Panel, TextBlock Badge, EventHandler<object> Completed)> _activeBadgeStories = [];
	private long _badgeWindowStartTick;
	private int _badgesInWindow;

	private CancellationTokenSource? _treeSelectionCancellation;
	private CancellationTokenSource? _treeRebuildCts;
	private Task? _treeFilterTask;
	private long _lastTreeRebuildTick = long.MinValue / 2;
	private DirectoryNode? _fullTreeRoot;
	private int _totalTreeFolderCount;
	private bool _isFilteringTree;
	private bool _suppressFilterTextChanged;
	private TreeData? _selectedTreeData;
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
		StopAllFolderBadges();
		CtsHelper.CancelAndDispose( ref _treeRebuildCts );
		CtsHelper.CancelAndDispose( ref _treeSelectionCancellation );
	}

	private Task OnTreeLoadedAsync( DirectoryNode root )
		=> RunTreeRebuildAsync( async token =>
		{
			long elapsed = Environment.TickCount64 - _lastTreeRebuildTick;
			if( _fullTreeRoot is not null && elapsed < TreeRebuildCooldownMs && DispatcherQueue is not null )
			{
				await Task.Delay( (int)Math.Max( 10, TreeRebuildCooldownMs - elapsed ), token );
				if( _left || token.IsCancellationRequested )
					return;
			}
			_fullTreeRoot = root;
			await RebuildDisplayedTreeCoreAsync( FolderFilterBox.Text, token );
		}, "Rebuilding directory tree" );

	private Task RebuildDisplayedTreeAsync( string? filterText, int debounceMs )
		=> RunTreeRebuildAsync( async token =>
		{
			if( debounceMs > 0 )
				await Task.Delay( debounceMs, token );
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
		try
		{
			await work( token );
		}
		catch( OperationCanceledException ) { }
		catch( ObjectDisposedException ) { }
		catch( Exception ex )
		{
			HackLogger.Warn( "FileManager", $"{actionName} failed: {ex.Message}", ex );
		}
	}

	private bool IsSameLoadingTarget( TreeData data )
		=> _loadingTreePath is not null
			&& PwaPaths.SameTreePath( data.FullPath, _loadingTreePath )
			&& data.DirectoryId == _loadingDirectoryId;

	private async Task RebuildDisplayedTreeCoreAsync( string? filterText, CancellationToken token )
	{
		if( _fullTreeRoot is not { } fullRoot || _left || token.IsCancellationRequested )
			return;

		string query = filterText?.Trim() ?? string.Empty;
		bool isFiltering = query.Length > 0;
		var (plan, shownCount, totalCount) = await ViewModel.BuildTreePlanAsync( fullRoot, query, token );
		if( _left || token.IsCancellationRequested )
			return;

		_totalTreeFolderCount = totalCount;
		_lastTreeRebuildTick = Environment.TickCount64;
		_recentBadges.Clear();
		_isFilteringTree = isFiltering;

		if( plan is null )
		{
			OdooDirectoryTree.RootNodes.Clear();
			EmptyTreeFilterPanel.Visibility = Visibility.Visible;
			TreeSummaryText.Text = $"0 / {_totalTreeFolderCount} folders matching \"{query}\"";
			return;
		}

		EmptyTreeFilterPanel.Visibility = Visibility.Collapsed;
		await DirectoryTreeBuilder.BuildSlicedAsync( OdooDirectoryTree, plan, sliceBudgetMs: 8, token );
		if( _left || token.IsCancellationRequested )
			return;

		if( !_isFilteringTree && ViewModel.ExpandedPaths.Count == 0 && OdooDirectoryTree.RootNodes.Count > 0 )
		{
			TreeViewNode firstRoot = OdooDirectoryTree.RootNodes[ 0 ];
			firstRoot.LinkedData.IsExpanded = true;
			ViewModel.SetExpanded( firstRoot.LinkedData.FullPath, true );
		}

		RestoreSelectionAfterTreeRebuild( plan );

		TreeSummaryText.Text = _isFilteringTree
			? $"{shownCount} / {_totalTreeFolderCount} folders matching \"{query}\""
			: $"{_totalTreeFolderCount} folder{( _totalTreeFolderCount == 1 ? string.Empty : "s" )}";
	}

	private void RestoreSelectionAfterTreeRebuild( TreePlanNode plan )
	{
		if( OdooDirectoryTree.FindTreeNode( ViewModel.LastSelectedNodePath ?? string.Empty ) is { Node: { } node } data )
		{
			data.EnsureVisible( OdooDirectoryTree );
			if( !ReferenceEquals( LastSelectedNode, node ) )
				SelectDirectory( node );
			if( _locateDepth == 0
				&& ( !IsSameLoadingTarget( data ) || ( ViewModel.IsEntriesStale && TreeSelectionTask is not { IsCompleted: false } ) ) )
			{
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

		if( fallback is { Node: { } fallbackNode } )
		{
			SelectDirectory( fallbackNode );
			_ = LoadSelectedEntriesAsync();
			fallback.EnsureVisible( OdooDirectoryTree );
			return;
		}

		bool hadSelection = LastSelectedNode is not null || ViewModel.SelectedDirectory is not null;
		SelectDirectory( null );
		if( hadSelection )
		{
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
		if( _selectedTreeData is not null && !ReferenceEquals( _selectedTreeData.Node, node ) )
			_selectedTreeData.IsSelectedInTree = false;
		_selectedTreeData = node?.LinkedData;
		if( _selectedTreeData is not null )
			_selectedTreeData.IsSelectedInTree = true;

		ViewModel.SelectedDirectory = node?.LinkedData is { } data
			? new DirectoryRef(
				data.Name ?? string.Empty,
				data.DirectoryId ?? 0,
				data.FullPath ?? data.Name ?? string.Empty,
				data.Origin == FolderOriginKind.RemoteOnly )
			: null;
		node?.UpdateBreadCrumbCollection( BreadcrumbPath );
		UpdateBreadcrumbBarControls( node );
		TreeBranchGuides.RefreshTree(
			OdooDirectoryTree, showLines: AppComposition.Theme.ShowTreeBranchLines, selectedNode: node, updateSelection: true );
	}

	private void UpdateBreadcrumbBarControls( TreeViewNode? node )
	{
		NavigateUpButton.IsEnabled = node?.Parent is { Depth: >= 0 };
		CopyPathButton.IsEnabled = node is not null;

		int childCount = node?.Children.Count ?? 0;
		SubfolderMenuButton.Visibility = ( childCount > 0 ).ToVisibility();
		if( childCount > 0 )
			SubfolderMenuLabel.Text = $"{childCount} subfolder{( childCount == 1 ? string.Empty : "s" )}";

		if( node?.LinkedData is { } data )
		{
			CurrentFolderOriginText.Text = data.OriginLabel;
			CurrentFolderOriginDot.Fill = data.Origin switch
			{
				FolderOriginKind.LocalOnly => LocalDotBrush,
				FolderOriginKind.RemoteOnly => RemoteDotBrush,
				_ => SyncedDotBrush,
			};
			CurrentFolderOriginPill.Visibility = Visibility.Visible;
		}
		else
		{
			CurrentFolderOriginPill.Visibility = Visibility.Collapsed;
		}
	}

	private void JumpToTreeNode( TreeViewNode node )
	{
		node.LinkedData.EnsureVisible( OdooDirectoryTree );
		if( !ReferenceEquals( LastSelectedNode, node ) )
			SelectDirectory( node );
	}

	private void OnTreeNodeExpansionChanged( TreeViewNode? node, bool expanded )
	{
		if( !_isFilteringTree )
			ViewModel.SetExpanded( node?.LinkedData.FullPath, expanded );
		node?.LinkedData.NotifyBranchChanged();
		TreeBranchGuides.RefreshTree( OdooDirectoryTree, selectedNode: OdooDirectoryTree.SelectedNode, updateSelection: true );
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
		bool show = AppComposition.Theme.ShowTreeBranchLines;
		if( BranchLinesToggleButton.IsChecked != show )
			BranchLinesToggleButton.IsChecked = show;
		TreeBranchGuides.RefreshTree( OdooDirectoryTree, showLines: show, selectedNode: LastSelectedNode, updateSelection: true );
	}

	private void BranchLinesToggle_Click( object sender, RoutedEventArgs e )
		=> TreeBranchGuides.SaveShowLines( OdooDirectoryTree, BranchLinesToggleButton.IsChecked == true, LastSelectedNode );

	private void ExpandAllFolders_Click( object sender, RoutedEventArgs e )
		=> TreeBranchGuides.SetAllExpanded( OdooDirectoryTree, true, LastSelectedNode, RecordExpandedState );

	private void CollapseAllFolders_Click( object sender, RoutedEventArgs e )
		=> TreeBranchGuides.SetAllExpanded( OdooDirectoryTree, false, LastSelectedNode, RecordExpandedState );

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

	private void TreeViewItem_Loaded( object sender, RoutedEventArgs e )
	{
		if( sender is not TreeViewItem item )
			return;
		RowSizing.SetBaseFontSize( item, Math.Clamp( UIStorage.ColumnsInfo.FontSize, 10, 14 ) );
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

	private void HandleTreeSelectionChanged( TreeView sender, TreeViewSelectionChangedEventArgs args )
	{
		try
		{
			if( args.AddedItems.FirstOrDefault() is not TreeData { Node: { } node } data )
				return;
			if( ( _locateDepth > 0 && !ReferenceEquals( node, _locateTargetNode ) ) || node == _loadingNode )
				return;
			if( IsSameLoadingTarget( data ) && ( TreeSelectionTask is { IsCompleted: false } || !ViewModel.IsEntriesStale ) )
			{
				_loadingNode = node;
				if( !ReferenceEquals( LastSelectedNode, node ) )
					SelectDirectory( node );
				return;
			}

			SelectDirectory( node );
			data.EnsureVisible( sender );
			_ = LoadSelectedEntriesAsync( debounceMs: TreeSelectionDebounceMs );
		}
		catch( Exception ex )
		{
			HackLogger.Warn( "FileManager", $"Tree selection failed: {ex.Message}", ex );
		}
	}

	private void HandleTreeRightTapped( RightTappedRoutedEventArgs e )
	{
		if( ( e.OriginalSource as FrameworkElement )?.DataContext is not TreeData { Node: { } node } )
			return;
		if( !ReferenceEquals( OdooDirectoryTree.SelectedNode, node ) )
			OdooDirectoryTree.SelectedNode = node;
		else if( !ReferenceEquals( LastSelectedNode, node ) )
			SelectDirectory( node );
	}

	private void HandleTreeLostFocus()
	{
		if( OdooDirectoryTree.SelectedNode is { } node && !ReferenceEquals( LastSelectedNode, node ) )
			SelectDirectory( node );
	}

	private void SubfolderMenuButton_Click( object sender, RoutedEventArgs e )
	{
		if( LastSelectedNode is not { Children.Count: > 0 } node )
			return;

		MenuFlyout flyout = new();
		foreach( TreeViewNode child in node.Children )
		{
			TreeData data = child.LinkedData;
			string suffix = data.Origin == FolderOriginKind.Synced ? string.Empty : $"  [{data.OriginLabel}]";
			MenuFlyoutItem item = new()
			{
				Text = $"{data.Name}{suffix}",
				Icon = new FontIcon { Glyph = "\uE8B7" },
			};
			TreeViewNode captured = child;
			item.Click += ( _, _ ) => JumpToTreeNode( captured );
			flyout.Items.Add( item );
		}
		flyout.ShowAt( SubfolderMenuButton );
	}

	private async Task ReloadEntriesAsync()
	{
		try
		{
			if( ViewModel.SelectedDirectory is null && OdooDirectoryTree.SelectedNode is null )
				return;
			if( LastSelectedNode is null && OdooDirectoryTree.SelectedNode is { } treeSelected )
				SelectDirectory( treeSelected );
			await LoadSelectedEntriesAsync();
		}
		catch( OperationCanceledException ) { }
		catch( ObjectDisposedException ) { }
		catch( Exception ex )
		{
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
		_loadingNode = LastSelectedNode;
		_loadingTreePath = ViewModel.LastSelectedNodePath;
		_loadingDirectoryId = ViewModel.SelectedDirectory?.DirectoryId;
		CancellationTokenSource next = CtsHelper.Replace( ref _treeSelectionCancellation );
		if( ViewModel.SelectedEntries.Count > 0 )
			ViewModel.SelectedEntries = [];
		ViewModel.IsListLoaded = false;
		_ = ViewModel.ShowEntryDetailsAsync( null );
		return TreeSelectionTask = LoadAndRestoreAsync( next.Token, debounceMs );
	}

	private async Task LoadAndRestoreAsync( CancellationToken token, int debounceMs )
	{
		try
		{
			if( debounceMs > 0 )
				await Task.Delay( debounceMs, token );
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
		}
		catch( OperationCanceledException ) { }
		catch( ObjectDisposedException ) { }
		catch( Exception ex )
		{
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
		try
		{
			await WaitWithTimeoutAsync( ViewModel.WaitForTreeLoadedAsync, seconds: 30 );

			if( !string.IsNullOrEmpty( FolderFilterBox.Text ) || _isFilteringTree )
			{
				_suppressFilterTextChanged = true;
				try
				{
					ClearFilterButton_Click( ClearFilterButton, new RoutedEventArgs() );
				}
				finally
				{
					_suppressFilterTextChanged = false;
				}
				_treeFilterTask = RebuildDisplayedTreeAsync( string.Empty, debounceMs: 0 );
			}

			if( _treeFilterTask is { IsCompleted: false } filterTask )
				await filterTask;
			if( _left || OdooDirectoryTree.RootNodes.Count == 0 )
				return;

			TreeViewNode node = OdooDirectoryTree.RootNodes[ 0 ];
			foreach( string part in segmentsBelowRoot.Where( static p => p.Length > 0 ) )
			{
				node = node.Children.FirstOrDefault( n => string.Equals( n.LinkedData.Name, part, StringComparison.OrdinalIgnoreCase ) )
					?? throw new ArgumentException( $"Directory '{part}' not found in folder tree.", nameof( segmentsBelowRoot ) );
			}
			_locateTargetNode = node;

			bool changedFolder = !ReferenceEquals( LastSelectedNode, node );
			foreach( TreeViewNode root in OdooDirectoryTree.RootNodes )
				root.IsExpanded = false;
			if( changedFolder )
			{
				SelectDirectory( node );
				Task loadTask = LoadSelectedEntriesAsync();
				node.LinkedData.EnsureVisible( OdooDirectoryTree );
				await loadTask;
			}
			else
			{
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
			SelectEntryRows( [ entry ], focus: true, scroll: true );
		}
		catch( OperationCanceledException ) { }
		catch( ObjectDisposedException ) { }
		catch( Exception ex )
		{
			HackLogger.Warn( "FileManager", $"Unable to find search selection '{fileName}': {ex.Message}", ex );
			if( notifyOnFailure && AutomationDialogScope.ActiveMode is null )
				await ViewModel.NotifyLocateFailedAsync( ex.Message );
		}
		finally
		{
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
		(string text, SolidColorBrush brush) = kind switch
		{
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
		onCompleted = ( _, _ ) =>
		{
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
		for( int i = _activeBadgeStories.Count - 1; i >= 0; i-- )
		{
			if( ReferenceEquals( _activeBadgeStories[ i ].Panel, panel ) )
				StopBadgeAt( i, removeFromList: true );
		}
		for( int i = panel.Children.Count - 1; i >= 0; i-- )
		{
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
