using System;
#if !WINDOWS
using System.Collections.Generic;
#endif
using System.Collections.ObjectModel;

using HackPDM.Infrastructure;
#if !WINDOWS
using HackPDM.Storage;
#endif

#if !WINDOWS
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
#endif
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
#if !WINDOWS
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

using Windows.System;

using DispatcherQueue = Microsoft.UI.Dispatching.DispatcherQueue;
using DispatcherQueueTimer = Microsoft.UI.Dispatching.DispatcherQueueTimer;
#endif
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

#if !WINDOWS
	private const double WheelDetent = 120.0;
	private const int WheelLinesPerDetent = 3;
	private const double WheelBurstIntervalMs = 24.0;
#endif

	// Keeps WinUI 3 TreeView in IsContentMode so DataTemplate<TreeData> receives TreeData instead of TreeViewNode.
	private readonly ObservableCollection<TreeData> _treeItems = [];
#if !WINDOWS
	private readonly PointerEventHandler _treeWheelHandler;
	private UIElement? _treeWheelTarget;
	private DispatcherQueueTimer? _wheelBurstTimer;
	private double _pendingHorizontalWheelDelta;
	private double _pendingVerticalWheelDelta;
#endif
	private TreeData? _selectedData;
	private bool _suppressExpansionEvents;
	private bool _branchLinesSubscribed;

	public FolderTreeView()
	{
		this.InitializeComponent();
		this.FolderTree.ItemsSource = this._treeItems;
		this.FolderTree.Expanding += ( _, e ) => this.HandleNodeExpansionChanged( ResolveEventNode( e.Node, e.Item ), expanded: true );
		this.FolderTree.Collapsed += ( _, e ) => this.HandleNodeExpansionChanged( ResolveEventNode( e.Node, e.Item ), expanded: false );
#if !WINDOWS
		this._treeWheelHandler = new PointerEventHandler( this.OnTreePointerWheelChanged );
		this.FolderTree.Loaded += this.OnFolderTreeLoaded;
		this.FolderTree.Unloaded += this.OnFolderTreeUnloaded;
#endif
		this.Loaded += ( _, _ ) => this.SetBranchLinesSubscription( true );
		this.Unloaded += ( _, _ ) => this.SetBranchLinesSubscription( false );
		this.BranchLinesToggle.IsChecked = AppComposition.Theme.ShowTreeBranchLines;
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

	public void SyncThemeBranchLines( bool refreshBrushes = true )
	{
		bool show = AppComposition.Theme.ShowTreeBranchLines;
		if( this.BranchLinesToggle.IsChecked != show ) {
			this.BranchLinesToggle.IsChecked = show;
		}
		TreeBranchGuides.RefreshTree(
			this.FolderTree, showLines: show, selectedNode: this.CurrentSelectedNode, updateSelection: true, refreshBrushes: refreshBrushes );
	}

	public void RefreshBranchGuides()
		=> TreeBranchGuides.RefreshTree( this.FolderTree, selectedNode: this.CurrentSelectedNode, updateSelection: true );

	private void SetBranchLinesSubscription( bool subscribe )
	{
		if( _branchLinesSubscribed == subscribe || Application.Current is null )
			return;
		_branchLinesSubscribed = subscribe;
		if( subscribe )
		{
			AppComposition.Theme.BranchLinesChanged += OnBranchLinesChanged;
			SyncThemeBranchLines( refreshBrushes: false );
		}
		else
			AppComposition.Theme.BranchLinesChanged -= OnBranchLinesChanged;
	}

	private void OnBranchLinesChanged() => SyncThemeBranchLines( refreshBrushes: false );

#if !WINDOWS
	private void OnFolderTreeLoaded( object sender, RoutedEventArgs e )
	{
		if( this._treeWheelTarget is not null )
			return;

		ScrollViewer? scrollViewer = FindDescendant<ScrollViewer>( this.FolderTree );
		if( scrollViewer is null )
			return;

		this._treeWheelTarget = (UIElement?)FindDescendant<ScrollContentPresenter>( scrollViewer ) ?? scrollViewer;
		this._treeWheelTarget.AddHandler(
			UIElement.PointerWheelChangedEvent, this._treeWheelHandler, handledEventsToo: false );
	}

	private void OnFolderTreeUnloaded( object sender, RoutedEventArgs e )
	{
		if( this._treeWheelTarget is not null ) {
			this._treeWheelTarget.RemoveHandler( UIElement.PointerWheelChangedEvent, this._treeWheelHandler );
			this._treeWheelTarget = null;
		}

		this.CancelPendingWheelBurst();
	}

	private void OnTreePointerWheelChanged( object sender, PointerRoutedEventArgs e )
	{
		if( e.Pointer.PointerDeviceType != PointerDeviceType.Mouse
			|| ( e.KeyModifiers & VirtualKeyModifiers.Control ) != 0
			|| KeyboardHelper.IsDown( VirtualKey.Control ) )
			return;

		ScrollViewer? scrollViewer = FindAncestor<ScrollViewer>( sender as DependencyObject );
		if( scrollViewer is null )
			return;

		PointerPointProperties properties = e.GetCurrentPoint( scrollViewer ).Properties;
		int wheelDelta = properties.MouseWheelDelta;
		if( wheelDelta == 0 )
			return;

		bool horizontal = properties.IsHorizontalMouseWheel
			|| ( e.KeyModifiers & VirtualKeyModifiers.Shift ) != 0
			|| KeyboardHelper.IsDown( VirtualKey.Shift );
		double scrollable = horizontal ? scrollViewer.ScrollableWidth : scrollViewer.ScrollableHeight;
		double viewport = horizontal ? scrollViewer.ViewportWidth : scrollViewer.ViewportHeight;
		double offset = horizontal ? scrollViewer.HorizontalOffset : scrollViewer.VerticalOffset;
		if( !double.IsFinite( scrollable ) || !double.IsFinite( viewport ) || !double.IsFinite( offset ) )
			return;

		double maxOffset = Math.Max( 0.0, scrollable );
		double lineHeight = UIStorage.GlobalData.Accessibility.EffectiveTreeHeight();
		if( maxOffset <= 0.5 || viewport <= 0.0 || !double.IsFinite( lineHeight ) || lineHeight <= 0.0 )
			return;

		double distancePerDetent = Math.Min( WheelLinesPerDetent * lineHeight, viewport * 0.85 );
		double delta = -wheelDelta / WheelDetent * distancePerDetent;
		double pendingDelta = horizontal ? this._pendingHorizontalWheelDelta : this._pendingVerticalWheelDelta;
		double effectiveOffset = offset + pendingDelta;
		if( delta == 0.0
			|| ( delta < 0.0 && effectiveOffset <= 0.5 )
			|| ( delta > 0.0 && effectiveOffset >= maxOffset - 0.5 ) )
			return;

		if( horizontal )
			this._pendingHorizontalWheelDelta += delta;
		else
			this._pendingVerticalWheelDelta += delta;

		this.ScheduleWheelBurst();
		e.Handled = true;
	}

	private void ScheduleWheelBurst()
	{
		if( this._wheelBurstTimer is null ) {
			DispatcherQueue? queue = DispatcherQueue.GetForCurrentThread();
			if( queue is null )
				throw new InvalidOperationException( "The folder tree has no UI dispatcher queue." );

			this._wheelBurstTimer = queue.CreateTimer();
			this._wheelBurstTimer.Interval = TimeSpan.FromMilliseconds( WheelBurstIntervalMs );
			this._wheelBurstTimer.IsRepeating = false;
			this._wheelBurstTimer.Tick += this.OnWheelBurstTimerTick;
		}

		this._wheelBurstTimer.Stop();
		this._wheelBurstTimer.Start();
	}

	private void OnWheelBurstTimerTick( DispatcherQueueTimer sender, object args )
	{
		sender.Stop();
		ScrollViewer? scrollViewer = FindAncestor<ScrollViewer>( this._treeWheelTarget );
		if( scrollViewer is null ) {
			this.CancelPendingWheelBurst();
			return;
		}

		double? horizontal = this._pendingHorizontalWheelDelta == 0.0
			? null
			: Math.Clamp(
				scrollViewer.HorizontalOffset + this._pendingHorizontalWheelDelta,
				0.0,
				Math.Max( 0.0, scrollViewer.ScrollableWidth ) );
		double? vertical = this._pendingVerticalWheelDelta == 0.0
			? null
			: Math.Clamp(
				scrollViewer.VerticalOffset + this._pendingVerticalWheelDelta,
				0.0,
				Math.Max( 0.0, scrollViewer.ScrollableHeight ) );
		this._pendingHorizontalWheelDelta = 0.0;
		this._pendingVerticalWheelDelta = 0.0;

		if( horizontal.HasValue || vertical.HasValue )
			scrollViewer.ChangeView( horizontal, vertical, null, disableAnimation: false );
	}

	private void CancelPendingWheelBurst()
	{
		this._pendingHorizontalWheelDelta = 0.0;
		this._pendingVerticalWheelDelta = 0.0;
		if( this._wheelBurstTimer is { } timer ) {
			timer.Stop();
			timer.Tick -= this.OnWheelBurstTimerTick;
			this._wheelBurstTimer = null;
		}
	}

	private static T? FindDescendant<T>( DependencyObject root ) where T : DependencyObject
	{
		Queue<DependencyObject> queue = new();
		queue.Enqueue( root );
		while( queue.Count > 0 ) {
			DependencyObject current = queue.Dequeue();
			int count = VisualTreeHelper.GetChildrenCount( current );
			for( int i = 0; i < count; i++ ) {
				DependencyObject child = VisualTreeHelper.GetChild( current, i );
				if( child is T match )
					return match;
				queue.Enqueue( child );
			}
		}
		return default;
	}

	private static T? FindAncestor<T>( DependencyObject? current ) where T : DependencyObject
	{
		while( current is not null ) {
			if( current is T match )
				return match;
			current = VisualTreeHelper.GetParent( current );
		}
		return default;
	}
#endif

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

	private static TreeViewNode? ResolveEventNode( TreeViewNode? node, object? item )
		=> node ?? ( item as TreeData )?.Node;

	private void HandleNodeExpansionChanged( TreeViewNode? node, bool expanded )
	{
		if( this._suppressExpansionEvents || node is null ) {
			return;
		}
		node.LinkedData.NotifyBranchChanged();
		this.NodeExpansionChanged?.Invoke( node, expanded );
		TreeBranchGuides.RefreshTree( this.FolderTree, selectedNode: this.CurrentSelectedNode, updateSelection: true );
	}

	private void BranchLinesToggle_Click( object sender, RoutedEventArgs e )
		=> TreeBranchGuides.SaveShowLines( this.FolderTree, this.BranchLinesToggle.IsChecked == true, this.CurrentSelectedNode );

	private void ExpandAll_Click( object sender, RoutedEventArgs e ) => this.SetAllExpanded( true );
	private void CollapseAll_Click( object sender, RoutedEventArgs e ) => this.SetAllExpanded( false );

	private void SetAllExpanded( bool expanded ) => UiGuards.RunSuppressed(
		ref this._suppressExpansionEvents,
		() => TreeBranchGuides.SetAllExpanded( this.FolderTree, expanded, this.CurrentSelectedNode, () => this.AllExpandedChanged?.Invoke() ) );

	private void TreeViewItem_Loaded( object sender, RoutedEventArgs e )
	{
		if( sender is TreeViewItem item ) {
			if( item.DataContext is TreeData data && item.HasUnrealizedChildren != data.HasUnrealizedChildren )
				item.HasUnrealizedChildren = data.HasUnrealizedChildren;
			this.ItemLoaded?.Invoke( item );
		}
	}
}