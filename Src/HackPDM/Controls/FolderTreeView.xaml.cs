using System;
using System.Collections.ObjectModel;

using HackPDM.Infrastructure;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

using TreeView = Microsoft.UI.Xaml.Controls.TreeView;

namespace HackPDM.Controls;

/// <summary>
/// Reusable folder-tree pane card with branch-guide toggle, expand/collapse controls,
/// shared node template, loading overlay, and optional header/filter/empty/footer slots.
/// </summary>
public sealed partial class FolderTreeView : UserControl
{
	public static readonly DependencyProperty IsLoadingProperty =
		PageHelpers.RegisterBoolDp<FolderTreeView>( nameof( IsLoading ) );

	public static readonly DependencyProperty LoadingStatusProperty = DependencyProperty.Register(
		nameof( LoadingStatus ), typeof( string ), typeof( FolderTreeView ),
		new PropertyMetadata( string.Empty, static ( d, _ ) => ( (FolderTreeView)d ).UpdateLoadingStatusVisibility() ) );

	private readonly ObservableCollection<TreeData> _treeItems = [];
	private TreeData? _selectedData;

	public FolderTreeView()
	{
		InitializeComponent();
		FolderTree.ItemsSource = _treeItems;
		FolderTree.Expanding += ( _, e ) => HandleNodeExpansionChanged( e.Node, expanded: true );
		FolderTree.Collapsed += ( _, e ) => HandleNodeExpansionChanged( e.Node, expanded: false );
		BranchLinesToggle.IsChecked = AppComposition.Theme.ShowTreeBranchLines;
	}

	public event Action<TreeViewNode?, bool>? NodeExpansionChanged;
	public event Action? AllExpandedChanged;
	public event Action<TreeViewItem>? ItemLoaded;

	public TreeView Tree => FolderTree;
	public TreeViewNode? SelectedNode { get; private set; }
	public RangeObservableCollection<TreeData>? BreadcrumbTarget { get; set; }

	private TreeViewNode? CurrentSelectedNode => SelectedNode ?? FolderTree.SelectedNode;

	public object? HeaderContent
	{
		get => HeaderHost.Content;
		set
		{
			SetSlot( HeaderHost, value );
			DefaultTitleText.Visibility = ( value is null ).ToVisibility();
		}
	}

	public object? ExtraHeaderActions
	{
		get => ExtraActionsHost.Content;
		set => SetSlot( ExtraActionsHost, value );
	}

	public object? FilterContent
	{
		get => FilterHost.Content;
		set => SetSlot( FilterHost, value );
	}

	public object? EmptyContent
	{
		get => EmptyHost.Content;
		set => SetSlot( EmptyHost, value );
	}

	public object? FooterContent
	{
		get => FooterHost.Content;
		set => SetSlot( FooterHost, value );
	}

	public FlyoutBase? TreeContextFlyout
	{
		get => FolderTree.ContextFlyout;
		set => FolderTree.ContextFlyout = value;
	}

	public bool IsLoading
	{
		get => (bool)GetValue( IsLoadingProperty );
		set => SetValue( IsLoadingProperty, value );
	}

	public string LoadingStatus
	{
		get => GetValue( LoadingStatusProperty ) as string ?? string.Empty;
		set => SetValue( LoadingStatusProperty, value );
	}

	public void SyncSelection( TreeViewNode? node )
	{
		SelectedNode = node;
		if( _selectedData is not null && !ReferenceEquals( _selectedData.Node, node ) )
			_selectedData.IsSelectedInTree = false;
		_selectedData = node?.LinkedData;
		if( _selectedData is not null )
			_selectedData.IsSelectedInTree = true;
		if( BreadcrumbTarget is { } breadcrumb )
			node?.UpdateBreadCrumbCollection( breadcrumb );
		TreeBranchGuides.RefreshTree(
			FolderTree, showLines: AppComposition.Theme.ShowTreeBranchLines, selectedNode: node, updateSelection: true );
	}

	public void SyncThemeBranchLines()
	{
		bool show = AppComposition.Theme.ShowTreeBranchLines;
		if( BranchLinesToggle.IsChecked != show )
			BranchLinesToggle.IsChecked = show;
		TreeBranchGuides.RefreshTree(
			FolderTree, showLines: show, selectedNode: CurrentSelectedNode, updateSelection: true );
	}

	private static void SetSlot( ContentPresenter host, object? content )
	{
		host.Content = content;
		host.Visibility = ( content is not null ).ToVisibility();
	}

	private void UpdateLoadingStatusVisibility()
	{
		if( LoadingStatusText is { } text )
			text.Visibility = ( !string.IsNullOrEmpty( LoadingStatus ) ).ToVisibility();
	}

	private void TreeLoadingOverlay_Loaded( object sender, RoutedEventArgs e ) => UpdateLoadingStatusVisibility();

	private void HandleNodeExpansionChanged( TreeViewNode? node, bool expanded )
	{
		node?.LinkedData.NotifyBranchChanged();
		NodeExpansionChanged?.Invoke( node, expanded );
		TreeBranchGuides.RefreshTree( FolderTree, selectedNode: CurrentSelectedNode, updateSelection: true );
	}

	private void BranchLinesToggle_Click( object sender, RoutedEventArgs e )
		=> TreeBranchGuides.SaveShowLines( FolderTree, BranchLinesToggle.IsChecked == true, CurrentSelectedNode );

	private void ExpandAll_Click( object sender, RoutedEventArgs e )
		=> TreeBranchGuides.SetAllExpanded( FolderTree, true, CurrentSelectedNode, () => AllExpandedChanged?.Invoke() );

	private void CollapseAll_Click( object sender, RoutedEventArgs e )
		=> TreeBranchGuides.SetAllExpanded( FolderTree, false, CurrentSelectedNode, () => AllExpandedChanged?.Invoke() );

	private void TreeViewItem_Loaded( object sender, RoutedEventArgs e )
	{
		if( sender is TreeViewItem item )
			ItemLoaded?.Invoke( item );
	}
}
