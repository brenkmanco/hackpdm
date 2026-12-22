using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;

using HackPDM.Infrastructure;
using HackPDM.Storage;

using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

using Windows.Foundation;
using Windows.UI;

using TreeView = Microsoft.UI.Xaml.Controls.TreeView;

namespace HackPDM.Controls;

/// <summary>
/// Draws continuous branching guide lines (<c>│</c>, <c>├─</c>, <c>└─</c>) and expanded-parent stubs
/// into the indent gutter to the left of each <see cref="TreeViewItem"/> row, highlighting the selected path.
/// </summary>
public sealed partial class TreeBranchGuides : Canvas
{
	private readonly record struct CachedDrawKey(
		object? Node,
		int BranchRevision,
		BranchRowGeometryInput Geometry,
		int ActiveTrunkMask,
		Brush PassiveBrush,
		Brush ActiveBrush );

	private sealed class TreeRenderState
	{
		private const long RedrawSliceBudgetMs = 5;
		private const int MaxGeometryFollowUpPasses = 2;

		private static readonly object ActiveSentinel = new();

		private bool _treeRefreshQueued;
		private bool _isFlushing;
		private bool _restartRequested;
		private bool _geometryFollowUpPending;
		private int _geometryFollowUpPasses;
		private int _redrawGeneration;
		private int _redrawCursor;
		private readonly List<TreeBranchGuides> _redrawSnapshot = [];

		public bool ShowLines { get; set; } = true;
		public double? BaseChevronCenterX { get; set; }
		public double? BaseContentOriginX { get; set; }
		public bool BaseOriginFromSubfolders { get; set; }
		public double? DetectedIndent { get; set; }
		public int DetectedIndentSampleDepth { get; set; } = int.MaxValue;
		public TreeViewNode? SelectedNode { get; private set; }
		public BranchAncestorNode[] SelectedAncestors { get; private set; } = [];
		public Brush? PassiveBrush { get; set; }
		public Brush? ActiveBrush { get; set; }
		public readonly ConditionalWeakTable<TreeBranchGuides, object> ActiveControls = new();

		public void AddControl( TreeBranchGuides control ) => this.ActiveControls.AddOrUpdate( control, ActiveSentinel );
		public void RemoveControl( TreeBranchGuides control ) => this.ActiveControls.Remove( control );

		public void ResetMeasuredGeometry()
		{
			this.BaseChevronCenterX = null;
			this.BaseContentOriginX = null;
			this.BaseOriginFromSubfolders = false;
			this.DetectedIndent = null;
			this.DetectedIndentSampleDepth = int.MaxValue;
		}

		public void SetSelectedNode( TreeViewNode? selected )
		{
			this.SelectedNode = selected;
			this.SelectedAncestors = selected is { Depth: >= 0 } ? BuildAncestorChain( selected ) : [];
		}

		public void QueueTreeRedraw( DispatcherQueue? dispatcherQueue )
		{
			this._geometryFollowUpPasses = 0;
			this._geometryFollowUpPending = false;
			this._redrawGeneration++;
			if( this._isFlushing ) {
				this._restartRequested = true;
				return;
			}
			this._redrawCursor = 0;
			this._redrawSnapshot.Clear();
			if( !this._treeRefreshQueued )
				this.EnqueueSlice( dispatcherQueue );
		}

		public void QueueGeometryFollowUp( DispatcherQueue? dispatcherQueue )
		{
			if( this._geometryFollowUpPasses >= MaxGeometryFollowUpPasses )
				return;
			if( this._isFlushing ) {
				this._geometryFollowUpPending = true;
				return;
			}
			this._geometryFollowUpPasses++;
			this._redrawGeneration++;
			this._redrawCursor = 0;
			this._redrawSnapshot.Clear();
			if( !this._treeRefreshQueued )
				this.EnqueueSlice( dispatcherQueue );
		}

		private void EnqueueSlice( DispatcherQueue? dispatcherQueue )
		{
			this._treeRefreshQueued = true;
			void Flush()
			{
				this._treeRefreshQueued = false;
				this.RedrawAllControlsSliced( dispatcherQueue, this._redrawGeneration );
			}
			if( dispatcherQueue is null )
				Flush();
			else if( !dispatcherQueue.TryEnqueue( DispatcherQueuePriority.Low, Flush ) )
				this._treeRefreshQueued = false;
		}

		private void RedrawAllControlsSliced( DispatcherQueue? dispatcherQueue, int generation )
		{
			if( generation != this._redrawGeneration )
				return;
			if( this._redrawCursor == 0 && this._redrawSnapshot.Count == 0 ) {
				foreach( KeyValuePair<TreeBranchGuides, object> kv in this.ActiveControls )
					this._redrawSnapshot.Add( kv.Key );
			}

			Stopwatch sw = Stopwatch.StartNew();
			int processed = 0;
			this._isFlushing = true;
			try {
				while( this._redrawCursor < this._redrawSnapshot.Count ) {
					if( generation != this._redrawGeneration || this._restartRequested )
						break;
					if( processed > 0 && dispatcherQueue is not null && sw.ElapsedMilliseconds >= RedrawSliceBudgetMs ) {
						this.EnqueueSlice( dispatcherQueue );
						return;
					}
					TreeBranchGuides control = this._redrawSnapshot[ this._redrawCursor++ ];
					if( control.IsLoaded ) {
						control.RedrawFromTree();
						processed++;
					}
				}
			} finally {
				this._isFlushing = false;
			}

			this._redrawCursor = 0;
			this._redrawSnapshot.Clear();
			if( this._restartRequested ) {
				this._restartRequested = false;
				this._geometryFollowUpPending = false;
				if( !this._treeRefreshQueued )
					this.EnqueueSlice( dispatcherQueue );
			} else if( this._geometryFollowUpPending && this._geometryFollowUpPasses < MaxGeometryFollowUpPasses ) {
				this._geometryFollowUpPending = false;
				this._geometryFollowUpPasses++;
				if( !this._treeRefreshQueued )
					this.EnqueueSlice( dispatcherQueue );
			} else {
				this._geometryFollowUpPending = false;
			}
		}
	}

	private static readonly ConditionalWeakTable<TreeView, TreeRenderState> TreeStates = new();
	private static readonly ConditionalWeakTable<TreeViewItem, object> ChevronCache = new();
	private static readonly object NoChevronSentinel = new();
	private static readonly SolidColorBrush PassiveFallbackBrush = new( Color.FromArgb( 255, 140, 140, 140 ) );
	private static readonly SolidColorBrush ActiveFallbackBrush = new( Color.FromArgb( 255, 76, 194, 255 ) );

	public static readonly DependencyProperty NodeDataProperty = DependencyProperty.Register(
		nameof( NodeData ), typeof( TreeData ), typeof( TreeBranchGuides ),
		new PropertyMetadata( null, OnNodeDataChanged ) );

	public static readonly DependencyProperty BranchRevisionProperty = DependencyProperty.Register(
		nameof( BranchRevision ), typeof( int ), typeof( TreeBranchGuides ),
		new PropertyMetadata( 0, static ( d, _ ) => ( (TreeBranchGuides)d ).QueueRedraw() ) );

	public static readonly DependencyProperty IndentWidthProperty = DependencyProperty.Register(
		nameof( IndentWidth ), typeof( double ), typeof( TreeBranchGuides ),
		new PropertyMetadata( 18.0, static ( d, _ ) => ( (TreeBranchGuides)d ).QueueRedraw() ) );

	private const int MaxOriginRetries = 3;

	private TreeData? _subscribed;
	private bool _isSubscribed;
	private TreeView? _registeredTree;
	private TreeViewItem? _cachedItem;
	private readonly List<Rectangle> _rectPool = [];
	private readonly List<BranchRectSpec> _segmentScratch = [];
	private readonly List<BranchAncestorNode> _rowAncestorsScratch = [];
	private CachedDrawKey? _lastDrawKey;
	private double _lastMeasuredHeight = double.NaN;
	private bool _redrawQueued;
	private int _originRetryCount;

	public TreeData? NodeData
	{
		get => (TreeData?)GetValue( NodeDataProperty );
		set => SetValue( NodeDataProperty, value );
	}

	public int BranchRevision
	{
		get => (int)GetValue( BranchRevisionProperty );
		set => SetValue( BranchRevisionProperty, value );
	}

	public double IndentWidth
	{
		get => (double)GetValue( IndentWidthProperty );
		set => SetValue( IndentWidthProperty, value );
	}

	public TreeBranchGuides()
	{
		this.Width = 0;
		this.HorizontalAlignment = HorizontalAlignment.Left;
		this.VerticalAlignment = VerticalAlignment.Stretch;
		this.IsHitTestVisible = false;

		this.Loaded += ( _, _ ) => {
			this._cachedItem = this.FindAncestor<TreeViewItem>();
			this.SetSubscribed( true );
			this.RegisterInTreeState();
			this.QueueRedraw();
		};
		this.Unloaded += ( _, _ ) => {
			this._cachedItem = null;
			this._lastDrawKey = null;
			this._lastMeasuredHeight = double.NaN;
			this._originRetryCount = 0;
			this.SetSubscribed( false );
			this.UnregisterFromTreeState();
		};
		this.SizeChanged += ( _, e ) => {
			double newHeight = e.NewSize.Height;
			if( !double.IsFinite( newHeight ) || newHeight <= 0 )
				return;
			if( !double.IsNaN( this._lastMeasuredHeight ) && Math.Abs( newHeight - this._lastMeasuredHeight ) <= 0.5 )
				return;
			this.QueueRedraw();
		};
	}

	/// <summary>Updates branch-line visibility and selected-path highlighting on realized items in <paramref name="tree"/>.</summary>
	public static void RefreshTree(
		TreeView? tree,
		bool? showLines = null,
		TreeViewNode? selectedNode = null,
		bool updateSelection = false,
		bool refreshBrushes = false )
	{
		if( tree is null )
			return;
		TreeRenderState state = TreeStates.GetOrCreateValue( tree );
		bool wasShowing = state.ShowLines;
		if( showLines is bool show )
			state.ShowLines = show;
		if( updateSelection )
			state.SetSelectedNode( selectedNode );
		if( refreshBrushes ) {
			state.ResetMeasuredGeometry();
			RefreshThemeBrushes( state, force: true );
		}
		if( wasShowing || state.ShowLines )
			state.QueueTreeRedraw( tree.DispatcherQueue );
	}

	private static (Brush Passive, Brush Active) RefreshThemeBrushes( TreeRenderState state, bool force )
	{
		if( force || state.PassiveBrush is null ) {
			state.PassiveBrush = ThemeResources.GetBrush(
				"TextFillColorSecondaryBrush", PassiveFallbackBrush, "DividerStrokeColorDefaultBrush" );
		}
		if( force || state.ActiveBrush is null ) {
			state.ActiveBrush = ThemeResources.GetBrush(
				"AccentTextFillColorPrimaryBrush", ActiveFallbackBrush, "AccentFillColorDefaultBrush" );
		}
		return (state.PassiveBrush, state.ActiveBrush);
	}

	/// <summary>Persists the branch-line preference and redraws <paramref name="tree"/> with it.</summary>
	public static void SaveShowLines( TreeView tree, bool show, TreeViewNode? selectedNode )
	{
		bool changed = AppComposition.Theme.ShowTreeBranchLines != show;
		AppComposition.Theme.SetShowTreeBranchLines( show );
		UIStorage.SaveSafe();
		if( !changed )
			RefreshTree( tree, showLines: show, selectedNode: selectedNode, updateSelection: true );
	}

	/// <summary>Expands or collapses every node of <paramref name="tree"/>, then redraws its guides.</summary>
	public static void SetAllExpanded( TreeView tree, bool expanded, TreeViewNode? selectedNode, Action? afterChange = null )
	{
		tree.SetAllExpanded( expanded );
		afterChange?.Invoke();
		RefreshTree( tree, selectedNode: selectedNode, updateSelection: true );
	}

	private static void OnNodeDataChanged( DependencyObject d, DependencyPropertyChangedEventArgs e )
	{
		TreeBranchGuides guide = (TreeBranchGuides)d;
		guide._lastDrawKey = null;
		guide._originRetryCount = 0;
		guide.SetSubscribed( false );
		guide._subscribed = e.NewValue as TreeData;
		if( guide.IsLoaded )
			guide.SetSubscribed( true );
		guide.RegisterInTreeState();
		guide.QueueRedraw();
	}

	private void SetSubscribed( bool subscribe )
	{
		if( _isSubscribed == subscribe || _subscribed is null )
			return;
		if( subscribe )
			_subscribed.PropertyChanged += OnNodePropertyChanged;
		else
			_subscribed.PropertyChanged -= OnNodePropertyChanged;
		_isSubscribed = subscribe;
	}

	private void OnNodePropertyChanged( object? sender, PropertyChangedEventArgs e )
	{
		if( e.PropertyName is nameof( TreeData.BranchRevision ) or nameof( TreeData.IsExpanded )
			or nameof( TreeData.IsLastSibling ) or nameof( TreeData.AncestorContinuations ) )
		{
			QueueRedraw();
		}
	}

	private void RegisterInTreeState()
	{
		TreeView? tree = NodeData?.ParentTree ?? this.FindAncestor<TreeView>();
		if( ReferenceEquals( tree, _registeredTree ) )
			return;
		UnregisterFromTreeState();
		if( tree is null )
			return;
		_registeredTree = tree;
		TreeStates.GetOrCreateValue( tree ).AddControl( this );
	}

	private void UnregisterFromTreeState()
	{
		if( _registeredTree is null )
			return;
		if( TreeStates.TryGetValue( _registeredTree, out TreeRenderState? state ) )
			state.RemoveControl( this );
		_registeredTree = null;
	}

	private void QueueRedraw()
	{
		if( this._redrawQueued )
			return;
		this._redrawQueued = true;
		if( this.DispatcherQueue is null )
			this.RedrawFromTree();
		else if( !this.DispatcherQueue.TryEnqueue( DispatcherQueuePriority.Low, this.RedrawFromTree ) )
			this._redrawQueued = false;
	}

	private void RedrawFromTree()
	{
		this._redrawQueued = false;
		this.Redraw();
	}

	private void ClearGuides()
	{
		this._lastDrawKey = null;
		this.HideUnusedRects( 0 );
	}

	private void HideUnusedRects( int usedCount )
	{
		for( int i = usedCount; i < this._rectPool.Count; i++ ) {
			if( this._rectPool[ i ].Visibility != Visibility.Collapsed )
				this._rectPool[ i ].Visibility = Visibility.Collapsed;
		}
	}

	private void Redraw()
	{
		if( this.NodeData is not { Node: { } node } data ) {
			this.ClearGuides();
			return;
		}
		TreeViewItem? item = this._cachedItem ??= this.FindAncestor<TreeViewItem>();
		TreeView? tree = data.ParentTree ?? this._registeredTree ?? ( item ?? (DependencyObject)this ).FindAncestor<TreeView>();
		double rowHeight = item is not null && item.ActualHeight > 0 ? item.ActualHeight : this.ActualHeight;
		if( item is null || tree is null || rowHeight <= 0 ) {
			this.ClearGuides();
			return;
		}
		this._lastMeasuredHeight = rowHeight;
		TreeRenderState state = TreeStates.GetOrCreateValue( tree );
		if( !state.ShowLines ) {
			this._originRetryCount = 0;
			this.ClearGuides();
			return;
		}
		if( !this.TryMeasureOrigin( item, out Point originInItem ) ) {
			this.ClearGuides();
			if( this.IsLoaded && rowHeight > 0 && this._originRetryCount < MaxOriginRetries ) {
				this._originRetryCount++;
				this.QueueRedraw();
			}
			return;
		}
		this._originRetryCount = 0;

		double contentStartX = originInItem.X;
		double topOffsetY = -originInItem.Y;
		int depth = Math.Max( 0, data.Depth );

		if( UpdateMeasuredGeometry( state, item, data, depth, contentStartX ) )
			state.QueueGeometryFollowUp( tree.DispatcherQueue ?? this.DispatcherQueue );

		double indent = state.DetectedIndent ?? Math.Max( 12.0, this.IndentWidth );
		double baseChevronCenterX = state.BaseChevronCenterX
			?? Math.Max( 12.0, ( state.BaseContentOriginX ?? ( contentStartX - depth * indent ) ) - 20.0 );

		(Brush passiveBrush, Brush activeBrush) = RefreshThemeBrushes( state, force: false );
		TreeViewNode? selectedNode = state.SelectedNode ?? tree.SelectedNode;
		if( selectedNode is not null && !ReferenceEquals( selectedNode, state.SelectedNode ) )
			state.SetSelectedNode( selectedNode );

		BranchAncestorNode[] selectedAncestors = state.SelectedAncestors;
		IReadOnlyList<BranchAncestorNode>? rowAncestors = depth >= 1 && selectedAncestors.Length > 0
			? FillAncestorChain( node, depth, this._rowAncestorsScratch )
			: null;
		bool isSelected = ReferenceEquals( node, selectedNode );
		bool isSelectedAncestor = selectedAncestors.Length > depth + 1 && ReferenceEquals( selectedAncestors[ depth ].Node, node );
		bool[] continuations = data.AncestorContinuations;
		int activeTrunkMask = TreeBranchGeometry.ComputeActiveTrunkMask( depth, continuations, rowAncestors, selectedAncestors );

		BranchRowGeometryInput geometry = new(
			depth, data.SiblingIndex, data.IsLastSibling, data.HasSubfolders, data.IsExpanded, continuations,
			rowHeight, contentStartX, topOffsetY, baseChevronCenterX, indent, isSelected, isSelectedAncestor );
		CachedDrawKey drawKey = new( node, data.BranchRevision, geometry, activeTrunkMask, passiveBrush, activeBrush );
		if( this._lastDrawKey is { } prevKey && prevKey.Equals( drawKey ) )
			return;
		this._lastDrawKey = drawKey;

		TreeBranchGeometry.ComputeSegments( in geometry, rowAncestors, selectedAncestors, this._segmentScratch );
		int usedRects = 0;
		for( int i = 0; i < this._segmentScratch.Count; i++ ) {
			BranchRectSpec seg = this._segmentScratch[ i ];
			this.PlaceRect( ref usedRects, seg.Left, seg.Top, seg.Width, seg.Height, seg.IsActive ? activeBrush : passiveBrush, seg.Opacity );
		}
		this.HideUnusedRects( usedRects );
	}

	private bool TryMeasureOrigin( TreeViewItem item, out Point originInItem )
	{
		try {
			originInItem = this.TransformToVisual( item ).TransformPoint( default );
			return true;
		} catch {
			originInItem = default;
			return false;
		}
	}

	private static bool UpdateMeasuredGeometry( TreeRenderState state, TreeViewItem item, TreeData data, int depth, double contentStartX )
	{
		bool changed = false;
		if( depth == 0 ) {
			bool shouldUpdateOrigin = state.BaseContentOriginX is null
				|| ( !state.BaseOriginFromSubfolders && data.HasSubfolders && Math.Abs( state.BaseContentOriginX.Value - contentStartX ) > 0.5 );
			if( shouldUpdateOrigin ) {
				state.BaseContentOriginX = contentStartX;
				state.BaseOriginFromSubfolders = data.HasSubfolders;
				changed = true;
			}
			if( state.BaseChevronCenterX is null && data.HasSubfolders
				&& GetCachedChevron( item ) is { ActualWidth: > 0, Visibility: Visibility.Visible } chevron ) {
				try {
					Point chevPos = chevron.TransformToVisual( item ).TransformPoint( default );
					state.BaseChevronCenterX = chevPos.X + chevron.ActualWidth / 2.0;
					changed = true;
				} catch { }
			}
		} else if( state.BaseContentOriginX is double baseOrig && contentStartX > baseOrig + 4.0 ) {
			double detected = ( contentStartX - baseOrig ) / depth;
			bool shouldUpdateIndent = state.DetectedIndent is null
				|| ( depth < state.DetectedIndentSampleDepth && Math.Abs( state.DetectedIndent.Value - detected ) > 0.5 );
			if( shouldUpdateIndent ) {
				state.DetectedIndent = detected;
				state.DetectedIndentSampleDepth = depth;
				changed = true;
			}
		}
		return changed;
	}

	private static IReadOnlyList<BranchAncestorNode> FillAncestorChain( TreeViewNode node, int depth, List<BranchAncestorNode> buffer )
	{
		int required = depth + 1;
		buffer.Clear();
		if( buffer.Capacity < required )
			buffer.Capacity = required;
		for( int i = 0; i < required; i++ )
			buffer.Add( default );
		for( TreeViewNode? cur = node; cur is { Depth: >= 0 }; cur = cur.Parent ) {
			if( cur.Depth <= depth )
				buffer[ cur.Depth ] = new BranchAncestorNode( cur, cur.Parent, cur.LinkedData.SiblingIndex );
		}
		return buffer;
	}

	private static BranchAncestorNode[] BuildAncestorChain( TreeViewNode node, int? maxDepth = null )
	{
		int depth = maxDepth ?? node.Depth;
		BranchAncestorNode[] chain = new BranchAncestorNode[ depth + 1 ];
		for( TreeViewNode? cur = node; cur is { Depth: >= 0 }; cur = cur.Parent ) {
			if( cur.Depth <= depth )
				chain[ cur.Depth ] = new BranchAncestorNode( cur, cur.Parent, cur.LinkedData.SiblingIndex );
		}
		return chain;
	}

	private static FrameworkElement? GetCachedChevron( TreeViewItem item )
	{
		if( ChevronCache.TryGetValue( item, out object? cached ) )
			return cached as FrameworkElement;
		FrameworkElement? found = FindDescendantByName( item, "ExpandCollapseChevron" );
		ChevronCache.AddOrUpdate( item, (object?)found ?? NoChevronSentinel );
		return found;
	}

	private void PlaceRect( ref int usedCount, double left, double top, double width, double height, Brush brush, double opacity )
	{
		if( width <= 0 || height <= 0 )
			return;
		Rectangle rect;
		if( usedCount < this._rectPool.Count ) {
			rect = this._rectPool[ usedCount ];
			rect.Visibility = Visibility.Visible;
		} else {
			rect = new Rectangle { IsHitTestVisible = false };
			this._rectPool.Add( rect );
			this.Children.Add( rect );
		}
		usedCount++;
		if( Math.Abs( rect.Width - width ) > 0.01 )
			rect.Width = width;
		if( Math.Abs( rect.Height - height ) > 0.01 )
			rect.Height = height;
		if( !ReferenceEquals( rect.Fill, brush ) )
			rect.Fill = brush;
		if( Math.Abs( rect.Opacity - opacity ) > 0.005 )
			rect.Opacity = opacity;
		if( Math.Abs( GetLeft( rect ) - left ) > 0.01 )
			SetLeft( rect, left );
		if( Math.Abs( GetTop( rect ) - top ) > 0.01 )
			SetTop( rect, top );
	}

	private static FrameworkElement? FindDescendantByName( DependencyObject root, string name )
	{
		int count = VisualTreeHelper.GetChildrenCount( root );
		for( int i = 0; i < count; i++ ) {
			DependencyObject child = VisualTreeHelper.GetChild( root, i );
			if( child is FrameworkElement fe && fe.Name == name )
				return fe;
			if( FindDescendantByName( child, name ) is { } nested )
				return nested;
		}
		return null;
	}
}