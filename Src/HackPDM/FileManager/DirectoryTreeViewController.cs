using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Common;
using HackPDM.Core.Automation;
using HackPDM.Core.Configuration;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;

using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

using Windows.UI;

using TreeView = Microsoft.UI.Xaml.Controls.TreeView;

namespace HackPDM.FileManager;

internal sealed class DirectoryTreeControls
{
	public required TreeView Tree { get; init; }
	public required TextBox FilterBox { get; init; }
	public required Button ClearFilterButton { get; init; }
	public required StackPanel EmptyFilterPanel { get; init; }
	public required TextBlock SummaryText { get; init; }
	public required Button NavigateUpButton { get; init; }
	public required Button CopyPathButton { get; init; }
	public required Button SubfolderMenuButton { get; init; }
	public required TextBlock SubfolderMenuLabel { get; init; }
	public required Border CurrentFolderOriginPill { get; init; }
	public required Ellipse CurrentFolderOriginDot { get; init; }
	public required TextBlock CurrentFolderOriginText { get; init; }
	public required RangeObservableCollection<TreeData> BreadcrumbPath { get; init; }
}

/// <summary>
/// Manages directory tree building (off-UI-thread snapshot + sliced <see cref="TreeViewNode"/> creation),
/// folder filtering, selection debouncing, breadcrumb navigation, and <c>Locate</c> resolution (<c>S3-12</c>, <c>S3-14</c>, <c>F9</c>).
/// </summary>
internal sealed class DirectoryTreeViewController(
	HackFileManagerViewModel viewModel,
	DirectoryTreeControls controls,
	GroupedEntryListController groupedController,
	FolderChangeBadgeOverlay badgeOverlay,
	CancellationTokenSource leaveCts,
	Func<bool> isLeft,
	Func<bool> takeRestorePending,
	DispatcherQueue? dispatcherQueue ) : IDisposable
{
	private const int TreeRebuildCooldownMs = 50;
	private const int FolderFilterDebounceMs = 150;
	private const int TreeSelectionDebounceMs = 75;

	private static readonly SolidColorBrush SyncedDotBrush = new( Color.FromArgb( 255, 0xC6, 0x97, 0x49 ) );
	private static readonly SolidColorBrush LocalDotBrush = new( Color.FromArgb( 255, 0x3F, 0xB9, 0x50 ) );
	private static readonly SolidColorBrush RemoteDotBrush = new( Color.FromArgb( 255, 0x58, 0xB4, 0xFF ) );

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

	public async Task OnTreeLoadedAsync( DirectoryNode root )
	{
		if( isLeft() )
			return;

		(CancellationTokenSource _, CancellationTokenSource? linked, CancellationToken token) = CtsHelper.BeginLinked( ref _treeRebuildCts, leaveCts );
		using CancellationTokenSource? linkedGuard = linked;
		if( token.IsCancellationRequested )
			return;

		try
		{
			long elapsed = Environment.TickCount64 - _lastTreeRebuildTick;
			if( _fullTreeRoot is not null && elapsed < TreeRebuildCooldownMs && dispatcherQueue is not null )
			{
				int delayMs = (int)Math.Max( 10, TreeRebuildCooldownMs - elapsed );
				await Task.Delay( delayMs, token );
				if( isLeft() || token.IsCancellationRequested )
					return;
			}

			_fullTreeRoot = root;
			await RebuildDisplayedTreeCoreAsync( controls.FilterBox.Text, token );
		}
		catch( OperationCanceledException ) { }
		catch( ObjectDisposedException ) { }
		catch( Exception ex )
		{
			HackLogger.Warn( "FileManager", $"Rebuilding directory tree failed: {ex.Message}", ex );
		}
	}

	public Task RebuildDisplayedTreeAsync( string? filterText, int debounceMs )
	{
		if( isLeft() )
			return Task.CompletedTask;

		(CancellationTokenSource _, CancellationTokenSource? linked, CancellationToken token) = CtsHelper.BeginLinked( ref _treeRebuildCts, leaveCts );
		return RunAsync();

		async Task RunAsync()
		{
			using CancellationTokenSource? linkedGuard = linked;
			try
			{
				if( debounceMs > 0 )
					await Task.Delay( debounceMs, token );
				if( isLeft() || token.IsCancellationRequested )
					return;
				await RebuildDisplayedTreeCoreAsync( filterText, token );
			}
			catch( OperationCanceledException ) { }
			catch( ObjectDisposedException ) { }
			catch( Exception ex )
			{
				HackLogger.Warn( "FileManager", $"Filtering directory tree failed: {ex.Message}", ex );
			}
		}
	}

	private async Task RebuildDisplayedTreeCoreAsync( string? filterText, CancellationToken token )
	{
		DirectoryNode? fullRoot = _fullTreeRoot;
		if( fullRoot is null || isLeft() || token.IsCancellationRequested )
			return;

		string query = filterText?.Trim() ?? string.Empty;
		bool isFiltering = query.Length > 0;
		var (plan, shownCount, totalCount) = await viewModel.BuildTreePlanAsync( fullRoot, query, token );
		if( isLeft() || token.IsCancellationRequested )
			return;

		_totalTreeFolderCount = totalCount;
		_lastTreeRebuildTick = Environment.TickCount64;
		badgeOverlay.ClearRecent();
		_isFilteringTree = isFiltering;

		if( plan is null )
		{
			controls.Tree.RootNodes.Clear();
			controls.EmptyFilterPanel.Visibility = Visibility.Visible;
			controls.SummaryText.Text = $"0 / {_totalTreeFolderCount} folders matching \"{query}\"";
			return;
		}

		controls.EmptyFilterPanel.Visibility = Visibility.Collapsed;
		await DirectoryTreeBuilder.BuildSlicedAsync( controls.Tree, plan, sliceBudgetMs: 8, token );
		if( isLeft() || token.IsCancellationRequested )
			return;

		if( !_isFilteringTree && viewModel.ExpandedPaths.Count == 0 && controls.Tree.RootNodes.Count > 0 )
		{
			TreeViewNode firstRoot = controls.Tree.RootNodes[ 0 ];
			firstRoot.LinkedData.IsExpanded = true;
			viewModel.SetExpanded( firstRoot.LinkedData.FullPath, true );
		}

		if( controls.Tree.FindTreeNode( viewModel.LastSelectedNodePath ?? string.Empty ) is { Node: { } node } data )
		{
			data.EnsureVisible( controls.Tree );
			if( !ReferenceEquals( LastSelectedNode, node ) )
				SelectDirectory( node );
			bool sameTarget = _loadingTreePath is not null
				&& PwaPaths.SameTreePath( data.FullPath, _loadingTreePath )
				&& data.DirectoryId == _loadingDirectoryId;
			if( _locateDepth == 0 && ( !sameTarget || ( viewModel.IsEntriesStale && TreeSelectionTask is not { IsCompleted: false } ) ) )
			{
				_loadingNode = node;
				_ = LoadSelectedEntriesAsync();
			}
		}
		else if( !_isFilteringTree )
		{
			TreeData? fallback = FindNearestAncestorNode( viewModel.LastSelectedNodePath );
			_loadingNode = null;
			_loadingTreePath = null;
			_loadingDirectoryId = null;
			if( fallback is { Node: { } fallbackNode } )
			{
				SelectDirectory( fallbackNode );
				_ = LoadSelectedEntriesAsync();
				fallback.EnsureVisible( controls.Tree );
			}
			else
			{
				bool hadSelection = LastSelectedNode is not null || viewModel.SelectedDirectory is not null;
				SelectDirectory( null );
				if( hadSelection )
				{
					CtsHelper.CancelAndDispose( ref _treeSelectionCancellation );
					viewModel.Entries.ClearIfNonEmpty();
					viewModel.SelectedEntries = [];
					viewModel.IsEmptyDirectory = false;
					viewModel.IsListLoaded = false;
					_ = viewModel.ShowEntryDetailsAsync( null );
				}
			}
		}

		controls.SummaryText.Text = _isFilteringTree
			? $"{shownCount} / {_totalTreeFolderCount} folders matching \"{query}\""
			: $"{_totalTreeFolderCount} folder{( _totalTreeFolderCount == 1 ? string.Empty : "s" )}";
	}

	private TreeData? FindNearestAncestorNode( string? path )
	{
		if( string.IsNullOrEmpty( path ) || controls.Tree.RootNodes.Count == 0 )
			return null;
		string[] parts = PwaPaths.Segments( path );
		for( int len = parts.Length - 1; len >= 1; len-- )
		{
			string candidate = PwaPaths.ToServerName( parts[ ..len ] );
			if( controls.Tree.FindTreeNode( candidate ) is { } found )
				return found;
		}
		return controls.Tree.RootNodes[ 0 ].LinkedData;
	}

	public void SelectDirectory( TreeViewNode? node )
	{
		LastSelectedNode = node;
		if( _selectedTreeData is not null && !ReferenceEquals( _selectedTreeData.Node, node ) )
			_selectedTreeData.IsSelectedInTree = false;
		_selectedTreeData = node?.LinkedData;
		if( _selectedTreeData is not null )
			_selectedTreeData.IsSelectedInTree = true;

		viewModel.SelectedDirectory = node?.LinkedData is { } data
			? new DirectoryRef( data.Name ?? string.Empty, data.DirectoryId ?? 0, data.FullPath ?? data.Name ?? string.Empty, data.Origin == FolderOriginKind.RemoteOnly )
			: null;
		node?.UpdateBreadCrumbCollection( controls.BreadcrumbPath );
		UpdateBreadcrumbBarControls( node );
		TreeBranchGuides.RefreshTree( controls.Tree, showLines: AppComposition.Theme.ShowTreeBranchLines, selectedNode: node, updateSelection: true );
	}

	public void UpdateBreadcrumbBarControls( TreeViewNode? node )
	{
		controls.NavigateUpButton.IsEnabled = node?.Parent is { Depth: >= 0 };
		controls.CopyPathButton.IsEnabled = node is not null;

		int childCount = node?.Children.Count ?? 0;
		if( childCount > 0 )
		{
			controls.SubfolderMenuLabel.Text = $"{childCount} subfolder{( childCount == 1 ? string.Empty : "s" )}";
			controls.SubfolderMenuButton.Visibility = Visibility.Visible;
		}
		else
		{
			controls.SubfolderMenuButton.Visibility = Visibility.Collapsed;
		}

		if( node?.LinkedData is { } data )
		{
			controls.CurrentFolderOriginText.Text = data.OriginLabel;
			controls.CurrentFolderOriginDot.Fill = data.Origin switch
			{
				FolderOriginKind.LocalOnly => LocalDotBrush,
				FolderOriginKind.RemoteOnly => RemoteDotBrush,
				_ => SyncedDotBrush,
			};
			controls.CurrentFolderOriginPill.Visibility = Visibility.Visible;
		}
		else
		{
			controls.CurrentFolderOriginPill.Visibility = Visibility.Collapsed;
		}
	}

	public void JumpToTreeNode( TreeViewNode node )
	{
		node.LinkedData.EnsureVisible( controls.Tree );
		if( !ReferenceEquals( LastSelectedNode, node ) )
			SelectDirectory( node );
	}

	public void OnTreeNodeExpansionChanged( TreeViewNode? node, bool expanded )
	{
		if( !_isFilteringTree )
			viewModel.SetExpanded( node?.LinkedData.FullPath, expanded );
		node?.LinkedData.NotifyBranchChanged();
		TreeBranchGuides.RefreshTree( controls.Tree, selectedNode: controls.Tree.SelectedNode, updateSelection: true );
	}

	public void RecordExpandedState()
	{
		if( _isFilteringTree )
			return;
		foreach( TreeViewNode root in controls.Tree.RootNodes )
			RecordExpandedRecursive( root );
	}

	private void RecordExpandedRecursive( TreeViewNode node )
	{
		viewModel.SetExpanded( node.LinkedData.FullPath, node.IsExpanded );
		foreach( TreeViewNode child in node.Children )
			RecordExpandedRecursive( child );
	}

	public void HandleFilterTextChanged()
	{
		if( _suppressFilterTextChanged )
			return;
		string text = controls.FilterBox.Text;
		bool empty = string.IsNullOrWhiteSpace( text );
		controls.ClearFilterButton.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
		_treeFilterTask = RebuildDisplayedTreeAsync( text, debounceMs: empty ? 0 : FolderFilterDebounceMs );
	}

	public void HandleClearFilterClick()
	{
		controls.FilterBox.Text = string.Empty;
		controls.ClearFilterButton.Visibility = Visibility.Collapsed;
	}

	public void HandleSelectionChanged( TreeView sender, TreeViewSelectionChangedEventArgs args )
	{
		try
		{
			if( args.AddedItems.FirstOrDefault() is not TreeData data || data.Node is null )
				return;
			if( _locateDepth > 0 && !ReferenceEquals( data.Node, _locateTargetNode ) )
				return;
			if( data.Node == _loadingNode )
				return;
			bool sameTarget = _loadingTreePath is not null
				&& PwaPaths.SameTreePath( data.FullPath, _loadingTreePath )
				&& data.DirectoryId == _loadingDirectoryId;
			if( sameTarget && ( TreeSelectionTask is { IsCompleted: false } || !viewModel.IsEntriesStale ) )
			{
				_loadingNode = data.Node;
				if( !ReferenceEquals( LastSelectedNode, data.Node ) )
					SelectDirectory( data.Node );
				return;
			}

			SelectDirectory( data.Node );
			data.EnsureVisible( sender );
			_ = LoadSelectedEntriesAsync( debounceMs: TreeSelectionDebounceMs );
		}
		catch( Exception ex )
		{
			HackLogger.Warn( "FileManager", $"Tree selection failed: {ex.Message}", ex );
		}
	}

	public void HandleRightTapped( RightTappedRoutedEventArgs e )
	{
		if( ( e.OriginalSource as FrameworkElement )?.DataContext is not TreeData data || data.Node is null )
			return;
		if( !ReferenceEquals( controls.Tree.SelectedNode, data.Node ) )
			controls.Tree.SelectedNode = data.Node;
		else if( !ReferenceEquals( LastSelectedNode, data.Node ) )
			SelectDirectory( data.Node );
	}

	public void HandleLostFocus()
	{
		if( controls.Tree.SelectedNode is { } node && !ReferenceEquals( LastSelectedNode, node ) )
			SelectDirectory( node );
	}

	public void ShowSubfolderMenu()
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
		flyout.ShowAt( controls.SubfolderMenuButton );
	}

	public async Task ReloadEntriesAsync()
	{
		try
		{
			if( viewModel.SelectedDirectory is null && controls.Tree.SelectedNode is null )
				return;
			if( LastSelectedNode is null && controls.Tree.SelectedNode is { } treeSelected )
				SelectDirectory( treeSelected );

			await LoadSelectedEntriesAsync();
		}
		catch( OperationCanceledException ) { }
		catch( ObjectDisposedException ) { }
		catch( Exception ex )
		{
			HackLogger.Warn( "FileManager", $"Reloading entries failed: {ex.Message}", ex );
		}
	}

	public Task LoadSelectedEntriesAsync( int debounceMs = 0 )
	{
		_loadingNode = LastSelectedNode;
		_loadingTreePath = viewModel.LastSelectedNodePath;
		_loadingDirectoryId = viewModel.SelectedDirectory?.DirectoryId;
		CancellationTokenSource next = CtsHelper.Replace( ref _treeSelectionCancellation );
		if( viewModel.SelectedEntries.Count > 0 )
			viewModel.SelectedEntries = [];
		viewModel.IsListLoaded = false;
		_ = viewModel.ShowEntryDetailsAsync( null );
		return TreeSelectionTask = LoadAndRestoreAsync( next.Token, debounceMs );
	}

	private async Task LoadAndRestoreAsync( CancellationToken token, int debounceMs )
	{
		try
		{
			if( debounceMs > 0 )
				await Task.Delay( debounceMs, token );
			await viewModel.LoadEntriesAsync( token );
			if( !takeRestorePending() || token.IsCancellationRequested || isLeft() )
				return;
			groupedController.RestoreSortArrow();
			if( groupedController.IsUsingGroupedList && groupedController.CurrentGroupingTask is { IsCompleted: false } gt )
				await gt;
			if( token.IsCancellationRequested || isLeft() )
				return;
			IReadOnlyList<EntryRow> rows = viewModel.TakeSelectionToRestore();
			if( rows.Count == 0 )
				return;
			groupedController.SelectEntryRows( rows );
		}
		catch( OperationCanceledException ) { }
		catch( ObjectDisposedException ) { }
		catch( Exception ex )
		{
			HackLogger.Warn( "FileManager", $"Loading folder entries failed: {ex.Message}", ex );
		}
	}

	public async Task OnLocateRequestedAsync( IReadOnlyList<string> segmentsBelowRoot, string? fileName, bool notifyOnFailure = true )
	{
		_locateDepth++;
		_locateTargetNode = null;
		try
		{
			using( CancellationTokenSource treeTimeout = CancellationTokenSource.CreateLinkedTokenSource( leaveCts.Token ) )
			{
				treeTimeout.CancelAfter( TimeSpan.FromSeconds( 30 ) );
				await viewModel.WaitForTreeLoadedAsync( treeTimeout.Token );
			}

			// S3-12: directly clear the folder filter and await the rebuild rather than relying on async TextChanged.
			if( !string.IsNullOrEmpty( controls.FilterBox.Text ) || _isFilteringTree )
			{
				_suppressFilterTextChanged = true;
				try
				{
					controls.FilterBox.Text = string.Empty;
					controls.ClearFilterButton.Visibility = Visibility.Collapsed;
				}
				finally
				{
					_suppressFilterTextChanged = false;
				}
				_treeFilterTask = RebuildDisplayedTreeAsync( string.Empty, debounceMs: 0 );
			}

			if( _treeFilterTask is { IsCompleted: false } filterTask )
				await filterTask;
			if( isLeft() || controls.Tree.RootNodes.Count == 0 )
				return;

			TreeViewNode node = controls.Tree.RootNodes[ 0 ];
			foreach( string part in segmentsBelowRoot.Where( p => p.Length > 0 ) )
			{
				node = node.Children.FirstOrDefault( n => string.Equals( n.LinkedData.Name, part, StringComparison.OrdinalIgnoreCase ) )
					?? throw new ArgumentException( $"Directory '{part}' not found in folder tree.", nameof( segmentsBelowRoot ) );
			}
			_locateTargetNode = node;

			bool changedFolder = !ReferenceEquals( LastSelectedNode, node );
			foreach( TreeViewNode root in controls.Tree.RootNodes )
				root.IsExpanded = false;
			if( changedFolder )
			{
				SelectDirectory( node );
				Task loadTask = LoadSelectedEntriesAsync();
				node.LinkedData.EnsureVisible( controls.Tree );
				await loadTask;
			}
			else
			{
				node.LinkedData.EnsureVisible( controls.Tree );
				if( TreeSelectionTask is { } inFlight )
					await inFlight;
				else if( !viewModel.IsListLoaded )
					await LoadSelectedEntriesAsync();
			}

			using( CancellationTokenSource listTimeout = CancellationTokenSource.CreateLinkedTokenSource( leaveCts.Token ) )
			{
				listTimeout.CancelAfter( TimeSpan.FromSeconds( 60 ) );
				await viewModel.WaitForListLoadedAsync( listTimeout.Token );
			}
			if( groupedController.IsUsingGroupedList && groupedController.CurrentGroupingTask is { IsCompleted: false } gt )
				await gt;
			if( isLeft() || fileName is null || !ReferenceEquals( LastSelectedNode, node ) )
				return;

			EntryRow? entry = viewModel.Entries.FirstOrDefault( e => string.Equals( e.Name, fileName, StringComparison.OrdinalIgnoreCase ) );
			if( entry is null )
				throw new ArgumentException( $"Entry '{fileName}' was not found in '{node.LinkedData.FullPath}'.", nameof( fileName ) );
			groupedController.SelectEntryRows( new[] { entry }, focus: true, scroll: true );
		}
		catch( OperationCanceledException ) { }
		catch( ObjectDisposedException ) { }
		catch( Exception ex )
		{
			HackLogger.Warn( "FileManager", $"Unable to find search selection '{fileName}': {ex.Message}", ex );
			if( notifyOnFailure && AutomationDialogScope.ActiveMode is null )
				await viewModel.NotifyLocateFailedAsync( ex.Message );
		}
		finally
		{
			_locateTargetNode = null;
			_locateDepth--;
		}
	}

	public void Dispose()
	{
		CtsHelper.CancelAndDispose( ref _treeRebuildCts );
		CtsHelper.CancelAndDispose( ref _treeSelectionCancellation );
	}
}
