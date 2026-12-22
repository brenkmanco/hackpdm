using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;
using HackPDM.Core.Graph;
using HackPDM.Core.Pdm;
using HackPDM.Infrastructure;

using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;

using Windows.Foundation;
using Windows.System;
using Windows.UI;

using Path = Microsoft.UI.Xaml.Shapes.Path;

namespace HackPDM.Graph;

/// <summary>
/// Interactive dependency graph canvas with virtualized node realization, background link/overview
/// rasterization, pan/zoom, and single/multi-node selection.
/// </summary>
public sealed partial class NodeGraphView : Grid
{
	public const double MinZoom = 0.1;
	public const double MaxZoom = 4;

#if WINDOWS
	public const int MaxDetailedNodes = 150;
#else
	public const int MaxDetailedNodes = 60;
#endif

	private const int DetailedNodesToLeaveOverview = MaxDetailedNodes * 2 / 3;
	private const int RealizeBatchSize = 3;
	private const long RealizeSliceBudgetMs = 4;
	private const double GridSpacing = 32;
	private const double RealizeMargin = 0.25;
	private const double LinkBoundsPad = 60;
	private const double OverviewEdgePad = 8;
	private const double PanDragThresholdSq = 16;
	private const double EnsureVisiblePad = 20;
	private const int RasterDebounceMs = 40;

	private sealed class NodeVisual( NodeBox box, bool hasInput, bool hasOutput )
	{
		public NodeBox Box { get; } = box;
		public bool HasInput { get; } = hasInput;
		public bool HasOutput { get; } = hasOutput;
		public Border? Border;
		public Border? Shadow;
		public Ellipse? InPort;
		public Ellipse? OutPort;
		public bool IsLive => Border is not null;

		public void Detach( Canvas? layer )
		{
			if( layer is not null )
			{
				Remove( layer, Shadow );
				Remove( layer, Border );
				Remove( layer, InPort );
				Remove( layer, OutPort );
			}
			Shadow = null;
			Border = null;
			InPort = null;
			OutPort = null;

			static void Remove( Canvas parent, UIElement? element )
			{
				if( element is not null )
					parent.Children.Remove( element );
			}
		}
	}

	private sealed record LinkVisual( EdgeRoute Route, Rect Bounds );

	private readonly Canvas _canvas = new()
	{
		HorizontalAlignment = HorizontalAlignment.Left,
		VerticalAlignment = VerticalAlignment.Top,
	};
	private readonly Canvas _nodeLayer = new();
	private readonly Canvas _overviewLayer = new() { Visibility = Visibility.Collapsed };
	private readonly Image _linkImage = CreateLayerImage();
	private readonly Image _boxImage = CreateLayerImage();
	private readonly Image _litImage = CreateLayerImage();
	private readonly CompositeTransform _transform = new();
	private readonly RectangleGeometry _clip = new();
	private readonly Path _overviewSelection = new() { IsHitTestVisible = false, StrokeThickness = 10 };

	private readonly Dictionary<int, NodeVisual> _nodesById = [];
	private readonly List<NodeVisual> _liveNodes = [];
	private readonly Dictionary<int, List<int>> _incidentLinks = [];
	private readonly List<int> _litLinks = [];
	private readonly Dictionary<uint, SolidColorBrush> _brushCache = [];
	private readonly Dictionary<uint, LinearGradientBrush> _gradientCache = [];
	private readonly HashSet<int> _selectedIds = [];

	private NodeVisual[] _nodes = [];
	private LinkVisual[] _links = [];
	private Rect _realizedArea = Rect.Empty;
	private Rect _drawExtent = Rect.Empty;
	private Rect _rasterArea = Rect.Empty;
	private bool _overview;
	private bool _rasterOverview;
	private double _rasterZoom;
	private double _rasterScale;
	private double _rasterDpiScale;
	private int? _selectedId;
	private bool _ctrlAtPress;
	private GraphLayoutResult _layout = GraphLayoutResult.Empty;
	private GraphTheme _theme = GraphTheme.Default;
	private CancellationTokenSource? _rasterCts;
	private CancellationTokenSource? _realizeCts;
	private CancellationTokenSource? _litCts;
	private XamlRoot? _subscribedXamlRoot;

	private Point? _pressAt;
	private Point _translateAtPress;
	private bool _panning;
	private bool _suppressNextTap;

	public event Action<GraphNode?>? NodeSelected;
	public event Action<GraphNode>? NodeInvoked;
	public event Action? LinksDrawn;
	public event Action<double>? ZoomChanged;
	public event Action<GraphNode?, Point>? NodeContextRequested;

	public NodeGraphView()
	{
		Background = Brush( _theme.Palette.Backdrop );
		Clip = _clip;
		_canvas.RenderTransform = _transform;
		Children.Add( _canvas );

		this.Loaded += this.OnLoaded;
		this.Unloaded += this.OnUnloaded;
		this.SizeChanged += ( _, e ) => {
			this._clip.Rect = new Rect( 0, 0, e.NewSize.Width, e.NewSize.Height );
			this.UpdateRealized();
			this.UpdateLinkRaster();
		};
		this.PointerPressed += this.OnPointerPressed;
		this.PointerMoved += this.OnPointerMoved;
		this.PointerReleased += this.OnPointerReleased;
		this.PointerCaptureLost += ( _, _ ) => this.EndPress();
		this.PointerCanceled += ( _, _ ) => this.EndPress();
		this.PointerWheelChanged += this.OnPointerWheelChanged;
		this.RightTapped += this.OnRightTapped;
		this.Tapped += ( _, e ) => {
			if( this._suppressNextTap ) {
				this._suppressNextTap = false;
				return;
			}
			this.Click( this._overview ? this.NodeAt( e.GetPosition( this ) )?.Node : null );
		};
		this.DoubleTapped += ( _, e ) => {
			if( this._overview && this.NodeAt( e.GetPosition( this ) ) is { } box ) {
				this.NodeInvoked?.Invoke( box.Node );
			}
		};
	}

	private void OnLoaded( object sender, RoutedEventArgs e )
	{
		if( this.XamlRoot is not { } root ) {
			return;
		}
		if( !ReferenceEquals( this._subscribedXamlRoot, root ) ) {
			if( this._subscribedXamlRoot is not null ) {
				this._subscribedXamlRoot.Changed -= this.OnXamlRootChanged;
			}
			this._subscribedXamlRoot = root;
			root.Changed += this.OnXamlRootChanged;
		}
		if( this._rasterZoom > 0 && Math.Abs( root.RasterizationScale - this._rasterDpiScale ) > 0.01 ) {
			this.UpdateLinkRaster( force: true );
		}
	}

	private void OnUnloaded( object sender, RoutedEventArgs e )
	{
		if( this._subscribedXamlRoot is not null ) {
			this._subscribedXamlRoot.Changed -= this.OnXamlRootChanged;
			this._subscribedXamlRoot = null;
		}
		this.EndPress();
	}

	private void OnXamlRootChanged( XamlRoot sender, XamlRootChangedEventArgs args )
	{
		if( this._rasterZoom > 0 && Math.Abs( sender.RasterizationScale - this._rasterDpiScale ) > 0.01 ) {
			this.UpdateLinkRaster( force: true );
		}
	}

	public IReadOnlyCollection<int> SelectedIds => _selectedIds;
	public double Zoom => _transform.ScaleX;
	public GraphLayoutResult Layout => _layout;
	public GraphNode? SelectedNode { get; private set; }
	public (double Zoom, double X, double Y) View => (Zoom, _transform.TranslateX, _transform.TranslateY);

	public GraphTheme Theme
	{
		get => _theme;
		set
		{
			_theme = value;
			Background = Brush( value.Palette.Backdrop );
		}
	}

	public void Show( GraphLayoutResult layout, GraphTheme theme )
	{
		Theme = theme;
		Show( layout );
	}

	internal void CancelPendingRenders()
	{
		CtsHelper.CancelAndDispose( ref _rasterCts );
		CtsHelper.CancelAndDispose( ref _realizeCts );
		CtsHelper.CancelAndDispose( ref _litCts );
	}

	public void Show( GraphLayoutResult layout )
	{
		_layout = layout;
		ClearScene( layout );
		BuildScene( layout );
		FitCore( forceRender: true );
	}

	public void Fit() => FitCore( forceRender: false );
	public void ZoomBy( double factor ) => ZoomAt( factor, new Point( ActualWidth / 2, ActualHeight / 2 ) );
	public void PanBy( double dx, double dy ) => SetView( Zoom, _transform.TranslateX + dx, _transform.TranslateY + dy );

	public void ZoomAt( double factor, Point at )
	{
		double old = Zoom;
		double zoom = Math.Clamp( old * factor, MinZoom, MaxZoom );
		double ratio = zoom / old;
		SetView( zoom, at.X - ( at.X - _transform.TranslateX ) * ratio, at.Y - ( at.Y - _transform.TranslateY ) * ratio );
	}

	public bool SelectNode( int id )
	{
		if( _layout.Find( id ) is not { } box )
			return false;
		Select( box.Node );
		return true;
	}

	public void EnsureVisible( int id, double bottomInset = 0 )
	{
		if( _layout.Find( id ) is not { } box || ActualWidth <= 0 )
			return;

		double z = Zoom;
		double left = box.X * z + _transform.TranslateX;
		double top = box.Y * z + _transform.TranslateY;
		double right = left + box.Width * z;
		double bottom = top + box.Height * z;
		double visibleBottom = Math.Max( ActualHeight - bottomInset, box.Height * z + 2 * EnsureVisiblePad );
		double dx = left < EnsureVisiblePad ? EnsureVisiblePad - left
			: right > ActualWidth - EnsureVisiblePad ? ActualWidth - EnsureVisiblePad - right
			: 0;
		double dy = top < EnsureVisiblePad ? EnsureVisiblePad - top
			: bottom > visibleBottom - EnsureVisiblePad ? visibleBottom - EnsureVisiblePad - bottom
			: 0;
		if( dx != 0 || dy != 0 )
			PanBy( dx, dy );
	}

	public Color HeaderColor( GraphNode node )
		=> UiColors.ToUiColor( _theme.Palette.Header( GraphThemes.KindOf( node ) ) );

	// ------------------------------------------------------------------ scene setup

	private void ClearScene( GraphLayoutResult layout )
	{
		CancelPendingRenders();
		_canvas.Children.Clear();
		_nodeLayer.Children.Clear();
		_overviewLayer.Children.Clear();
		_overviewLayer.Visibility = Visibility.Collapsed;
		_overview = false;
		_overviewSelection.Data = null;
		_boxImage.Source = null;
		_linkImage.Source = null;
		_litImage.Source = null;
		_rasterArea = Rect.Empty;
		_realizedArea = Rect.Empty;
		_drawExtent = Rect.Empty;
		_rasterZoom = 0;
		_rasterScale = 0;
		_rasterDpiScale = 0;
		_liveNodes.Clear();
		_nodesById.Clear();
		_incidentLinks.Clear();
		_litLinks.Clear();
		_selectedId = null;
		_selectedIds.Clear();
		SelectedNode = null;
		_canvas.Width = layout.Width;
		_canvas.Height = layout.Height;
	}

	private void BuildScene( GraphLayoutResult layout )
	{
		_canvas.Children.Add( _linkImage );
		_canvas.Children.Add( _litImage );
		_canvas.Children.Add( _nodeLayer );
		_canvas.Children.Add( _overviewLayer );
		_overviewSelection.Stroke = Brush( _theme.Palette.SelectedBorder );
		_overviewLayer.Children.Add( _boxImage );
		_overviewLayer.Children.Add( _overviewSelection );

		HashSet<int> withInput = new( layout.Edges.Count );
		HashSet<int> withOutput = new( layout.Edges.Count );
		_links = new LinkVisual[ layout.Edges.Count ];
		for( int i = 0; i < layout.Edges.Count; i++ )
		{
			EdgeRoute route = layout.Edges[ i ];
			Rect bounds = LinkBounds( route );
			_links[ i ] = new LinkVisual( route, bounds );
			UnionRect( ref _drawExtent, bounds );
			int parent = route.Edge.Parent;
			int child = route.Edge.Child;
			withOutput.Add( parent );
			withInput.Add( child );
			AddIncident( parent, i );
			if( child != parent )
				AddIncident( child, i );
		}

		_nodes = new NodeVisual[ layout.Nodes.Count ];
		for( int i = 0; i < layout.Nodes.Count; i++ )
		{
			NodeBox box = layout.Nodes[ i ];
			NodeVisual visual = new( box, withInput.Contains( box.Node.Id ), withOutput.Contains( box.Node.Id ) );
			UnionRect( ref _drawExtent, new Rect(
				box.X - OverviewEdgePad, box.Y - OverviewEdgePad,
				box.Width + 2 * OverviewEdgePad, box.Height + 2 * OverviewEdgePad ) );
			_nodes[ i ] = visual;
			_nodesById[ box.Node.Id ] = visual;
		}
	}

	private void AddIncident( int nodeId, int linkIndex )
	{
		if( !_incidentLinks.TryGetValue( nodeId, out List<int>? list ) )
			_incidentLinks[ nodeId ] = list = [];
		list.Add( linkIndex );
	}

	private void FitCore( bool forceRender )
	{
		if( ActualWidth <= 0 || ActualHeight <= 0 || _layout.Width <= 0 )
		{
			SetView( 1, 0, 0, forceRender );
			return;
		}
		double zoom = Math.Clamp( Math.Min( ActualWidth / _layout.Width, ActualHeight / _layout.Height ), MinZoom, 1 );
		SetView( zoom, ( ActualWidth - _layout.Width * zoom ) / 2, ( ActualHeight - _layout.Height * zoom ) / 2, forceRender );
	}

	private void SetView( double zoom, double x, double y, bool forceRender = false )
	{
		bool zoomed = Math.Abs( zoom - _transform.ScaleX ) > 1e-9;
		_transform.ScaleX = zoom;
		_transform.ScaleY = zoom;
		_transform.TranslateX = x;
		_transform.TranslateY = y;
		UpdateRealized( forceRender );
		UpdateLinkRaster( forceRender );
		if( zoomed )
			ZoomChanged?.Invoke( zoom );
	}

	// ------------------------------------------------------------------ realization & overview

	private void UpdateRealized( bool force = false )
	{
		if( _nodes.Length == 0 || ActualWidth <= 0 || ActualHeight <= 0 )
			return;

		Rect view = VisibleArea( 0 );
		int onScreen = 0;
		foreach( NodeVisual n in _nodes )
		{
			if( Intersects( view, n.Box ) && ++onScreen > MaxDetailedNodes )
				break;
		}
		if( onScreen > MaxDetailedNodes || ( _overview && onScreen >= DetailedNodesToLeaveOverview ) )
		{
			if( !_overview )
				EnterOverview();
			return;
		}

		if( _overview )
		{
			_overview = false;
			_overviewLayer.Visibility = Visibility.Collapsed;
			force = true;
		}
		if( !force && Contains( _realizedArea, view ) )
			return;

		CtsHelper.CancelAndDispose( ref _realizeCts );
		Rect area = VisibleArea( RealizeMargin );
		for( int i = _liveNodes.Count - 1; i >= 0; i-- )
		{
			if( !Intersects( area, _liveNodes[ i ].Box ) )
			{
				_liveNodes[ i ].Detach( _nodeLayer );
				_liveNodes.RemoveAt( i );
			}
		}

		List<NodeVisual> pending = [ .. _nodes.Where( n => !n.IsLive && Intersects( area, n.Box ) ) ];
		_realizedArea = area;
		int index = 0;
		RealizeSlice( pending, ref index, area );
		if( index < pending.Count )
			_ = RealizePendingAsync( pending, index, _nodes, CtsHelper.Replace( ref _realizeCts ).Token );
	}

	private void RealizeSlice( List<NodeVisual> pending, ref int index, Rect area )
	{
		Stopwatch sw = Stopwatch.StartNew();
		int built = 0;
		while( index < pending.Count && built < RealizeBatchSize )
		{
			NodeVisual n = pending[ index++ ];
			if( !n.IsLive && Intersects( area, n.Box ) )
			{
				RealizeNode( n );
				built++;
			}
			if( built > 0 && sw.ElapsedMilliseconds >= RealizeSliceBudgetMs )
				break;
		}
	}

	private async Task RealizePendingAsync(
		List<NodeVisual> pending,
		int index,
		NodeVisual[] expectedNodes,
		CancellationToken token )
	{
		try
		{
			while( index < pending.Count )
			{
				if( !await UiDispatcher.TryYieldSliceAsync( token ) || _overview || !ReferenceEquals( _nodes, expectedNodes ) )
					return;
				RealizeSlice( pending, ref index, _realizedArea );
			}
		}
		catch( Exception ex ) when( ex is OperationCanceledException or ObjectDisposedException )
		{
		}
	}

	private void EnterOverview()
	{
		CtsHelper.CancelAndDispose( ref _realizeCts );
		_overview = true;
		foreach( NodeVisual n in _liveNodes )
			n.Detach( layer: null );
		_liveNodes.Clear();
		_nodeLayer.Children.Clear();
		_realizedArea = Rect.Empty;
		UpdateOverviewSelection();
		_overviewLayer.Visibility = Visibility.Visible;
	}

	private void RealizeNode( NodeVisual n )
	{
		NodeBox box = n.Box;
		if( _theme.Form.ShadowDepth > 0 )
			_nodeLayer.Children.Add( n.Shadow = DropShadow( box ) );
		n.Border = Box( box );
		if( _selectedIds.Contains( box.Node.Id ) )
			n.Border.BorderBrush = Brush( _theme.Palette.SelectedBorder );
		_nodeLayer.Children.Add( n.Border );
		if( n.HasInput )
			_nodeLayer.Children.Add( n.InPort = Port( box.InPort ) );
		if( n.HasOutput )
			_nodeLayer.Children.Add( n.OutPort = Port( box.OutPort ) );
		_liveNodes.Add( n );
	}

	private NodeBox? NodeAt( Point at )
	{
		double z = Zoom;
		double x = ( at.X - _transform.TranslateX ) / z;
		double y = ( at.Y - _transform.TranslateY ) / z;
		for( int i = _nodes.Length - 1; i >= 0; i-- )
		{
			NodeBox b = _nodes[ i ].Box;
			if( x >= b.X && x <= b.X + b.Width && y >= b.Y && y <= b.Y + b.Height )
				return b;
		}
		return null;
	}

	private static List<RasterBox> OverviewBoxes( NodeVisual[] nodes, GraphPalette p, Rect area )
		=> [ .. nodes.Where( n => Intersects( area, n.Box ) ).Select( n =>
		{
			NodeBox b = n.Box;
			uint header = p.Header( GraphThemes.KindOf( b.Node ) );
			return b.IsRoot
				? new RasterBox( b.X, b.Y, b.Width, b.Height, header, p.RootBorder, 6 )
				: new RasterBox( b.X, b.Y, b.Width, b.Height, header );
		} ) ];

	private void UpdateOverviewSelection()
	{
		if( this._selectedIds.Count == 0 ) {
			this._overviewSelection.Data = null;
			return;
		}

		GeometryGroup group = new();
		foreach( int id in this._selectedIds ) {
			if( !this._nodesById.TryGetValue( id, out NodeVisual? n ) ) {
				continue;
			}
			NodeBox b = n.Box;
			if( double.IsFinite( b.X ) && double.IsFinite( b.Y ) && double.IsFinite( b.Width ) && double.IsFinite( b.Height )
				&& b.Width > 0 && b.Height > 0 ) {
				group.Children.Add( new RectangleGeometry { Rect = new Rect( b.X, b.Y, b.Width, b.Height ) } );
			}
		}
		this._overviewSelection.Data = group.Children.Count == 0 ? null : group;
	}

	// ------------------------------------------------------------------ input & selection

	private void OnPointerPressed( object sender, PointerRoutedEventArgs e )
	{
		this._suppressNextTap = false;
		this._ctrlAtPress = ( e.KeyModifiers & VirtualKeyModifiers.Control ) != 0 || KeyboardHelper.IsDown( VirtualKey.Control );
		PointerPoint point = e.GetCurrentPoint( this );
		if( !point.Properties.IsLeftButtonPressed && !point.Properties.IsMiddleButtonPressed ) {
			return;
		}
		this._pressAt = point.Position;
		this._translateAtPress = new Point( this._transform.TranslateX, this._transform.TranslateY );
		this._panning = false;
	}

	private void OnPointerMoved( object sender, PointerRoutedEventArgs e )
	{
		if( this._pressAt is not Point start ) {
			return;
		}
		PointerPoint point = e.GetCurrentPoint( this );
		if( !point.Properties.IsLeftButtonPressed && !point.Properties.IsMiddleButtonPressed ) {
			this.ReleasePointerCapture( e.Pointer );
			this.EndPress();
			return;
		}
		Point now = point.Position;
		double dx = now.X - start.X;
		double dy = now.Y - start.Y;
		if( !this._panning && dx * dx + dy * dy < PanDragThresholdSq ) {
			return;
		}
		if( !this._panning ) {
			this._panning = true;
			this._suppressNextTap = true;
			this.CapturePointer( e.Pointer );
		}
		this.SetView( this.Zoom, this._translateAtPress.X + dx, this._translateAtPress.Y + dy );
		e.Handled = true;
	}

	private void OnPointerReleased( object sender, PointerRoutedEventArgs e )
	{
		if( _panning )
			e.Handled = true;
		ReleasePointerCapture( e.Pointer );
		EndPress();
	}

	private void EndPress()
	{
		_pressAt = null;
		_panning = false;
	}

	private void OnPointerWheelChanged( object sender, PointerRoutedEventArgs e )
	{
		var point = e.GetCurrentPoint( this );
		int delta = point.Properties.MouseWheelDelta;
		if( delta == 0 )
			return;
		ZoomAt( Math.Pow( 1.15, delta / 120.0 ), point.Position );
		e.Handled = true;
	}

	private void OnRightTapped( object sender, RightTappedRoutedEventArgs e )
	{
		e.Handled = true;
		Point at = e.GetPosition( this );
		GraphNode? node = NodeAt( at )?.Node;
		if( node is not null && !_selectedIds.Contains( node.Id ) )
			Select( node );
		NodeContextRequested?.Invoke( node, at );
	}

	private void Click( GraphNode? node )
	{
		bool ctrl = _ctrlAtPress;
		_ctrlAtPress = false;
		if( !ctrl )
		{
			Select( node );
			return;
		}
		if( node is null )
			return;

		if( _selectedIds.Remove( node.Id ) )
		{
			StyleSelection( node.Id );
			if( node.Id == _selectedId )
			{
				GraphNode? next = _selectedIds
					.Select( id => _nodesById.GetValueOrDefault( id )?.Box.Node )
					.FirstOrDefault( static n => n is not null );
				SetPrimary( next );
			}
			else if( _overview )
			{
				UpdateOverviewSelection();
			}
			return;
		}
		_selectedIds.Add( node.Id );
		StyleSelection( node.Id );
		SetPrimary( node );
	}

	private void Select( GraphNode? node )
	{
		int[] previous = [ .. _selectedIds ];
		_selectedIds.Clear();
		if( node is not null )
			_selectedIds.Add( node.Id );
		foreach( int id in previous )
			StyleSelection( id );
		if( node is not null )
			StyleSelection( node.Id );
		SetPrimary( node );
	}

	private void StyleSelection( int id )
	{
		if( !_nodesById.TryGetValue( id, out NodeVisual? n ) || n.Border is not { } border )
			return;
		GraphPalette p = _theme.Palette;
		uint color = _selectedIds.Contains( id ) ? p.SelectedBorder : n.Box.IsRoot ? p.RootBorder : p.BodyBorder;
		border.BorderBrush = Brush( color );
	}

	private void SetPrimary( GraphNode? node )
	{
		int? nextId = node?.Id;
		SelectedNode = node;
		if( nextId != _selectedId )
		{
			_litLinks.Clear();
			_selectedId = nextId;
			if( nextId is int id && _incidentLinks.TryGetValue( id, out List<int>? incident ) )
				_litLinks.AddRange( incident );
			UpdateLitLinks();
		}
		if( _overview )
			UpdateOverviewSelection();
		NodeSelected?.Invoke( node );
	}

	// ------------------------------------------------------------------ node visuals

	private Border Box( NodeBox box )
	{
		GraphNode node = box.Node;
		GraphForm form = _theme.Form;
		GraphPalette p = _theme.Palette;
		string size = ByteSize.Format( node.Size, " " );

		Border border = Positioned( new Border
		{
			Width = box.Width,
			Height = box.Height,
			CornerRadius = new CornerRadius( form.CornerRadius ),
			BorderThickness = new Thickness( box.IsRoot ? form.RootBorderThickness : form.BorderThickness ),
			BorderBrush = Brush( box.IsRoot ? p.RootBorder : p.BodyBorder ),
			Background = Brush( p.Body ),
			Opacity = node.Deleted ? 0.7 : 1,
			Child = BuildBoxContent( box, form, p, size ),
		}, box.X, box.Y );
		string tipSuffix = node.Category.Length > 0 ? "  ·  " + node.Category : "";
		ToolTipService.SetToolTip( border, $"{node.Path}\n{size}{tipSuffix}" );
		border.Tapped += ( _, e ) => {
			e.Handled = true;
			if( this._suppressNextTap ) {
				this._suppressNextTap = false;
				return;
			}
			this.Click( node );
		};
		border.DoubleTapped += ( _, e ) =>
		{
			e.Handled = true;
			NodeInvoked?.Invoke( node );
		};
		return border;
	}

	private Grid BuildBoxContent( NodeBox box, GraphForm form, GraphPalette p, string size )
	{
		GraphNode node = box.Node;
		uint header = p.Header( GraphThemes.KindOf( node ) );
		double scale = 1 + GraphLayout.SizeFactor( node.Size ) * 0.35;
		double title = form.TitleSize * scale;
		double inner = box.Height - 2 * form.BorderThickness;
		double r = Math.Max( 0, form.CornerRadius - form.BorderThickness );

		Grid content = new();
		StackPanel body = new() { Spacing = 1, VerticalAlignment = VerticalAlignment.Top };
		double headerHeight, used;
		if( form.Header == HeaderStyle.Strip )
		{
			headerHeight = form.HeaderHeight;
			content.Children.Add( new Border { Background = Brush( header ), CornerRadius = new CornerRadius( r, r, 0, 0 ) } );
			body.Padding = new Thickness( 12, 7, 12, 6 );
			body.Children.Add( Text( node.Name, title, FontWeights.SemiBold, p.Text ) );
			used = headerHeight + 7 + title * 1.4;
		}
		else
		{
			headerHeight = Math.Min( form.HeaderHeight * scale, inner );
			content.Children.Add( Band( node, header, title, form, r, size ) );
			body.Padding = new Thickness( 10, 4, 10, 6 );
			used = headerHeight + 4;
		}

		content.RowDefinitions.Add( new RowDefinition { Height = new GridLength( headerHeight ) } );
		content.RowDefinitions.Add( new RowDefinition { Height = new GridLength( 1, GridUnitType.Star ) } );
		if( form.ShowSizeLine && inner - used > 14 )
		{
			string flags = ( node.CheckedOut ? "  ·  checked out" : "" ) + ( node.Deleted ? "  ·  deleted" : "" );
			body.Children.Add( Text( size + flags, 11 * Math.Min( scale, 1.2 ), FontWeights.Normal, p.Text ) );
			used += 16;
		}
		if( form.ShowFolder && inner - used > 16 )
		{
			int lastSep = node.Path.LastIndexOfAny( [ '\\', '/' ] );
			string folder = lastSep > 0 ? node.Path[ ..lastSep ].Replace( '/', '\\' ) : "";
			body.Children.Add( Text( folder, 10.5, FontWeights.Normal, p.SubText ) );
		}

		Grid.SetRow( body, 1 );
		content.Children.Add( body );
		return content;
	}

	private Border Band( GraphNode node, uint color, double titleSize, GraphForm form, double r, string size )
	{
		uint headerText = _theme.Palette.HeaderText;
		Grid row = new() { ColumnSpacing = 6 };
		row.ColumnDefinitions.Add( new ColumnDefinition { Width = new GridLength( 1, GridUnitType.Star ) } );
		row.ColumnDefinitions.Add( new ColumnDefinition { Width = GridLength.Auto } );
		row.Children.Add( Text( node.Name, titleSize, FontWeights.SemiBold, headerText ) );

		FrameworkElement? side = !form.ShowSizeLine
			? Text( size, titleSize * 0.85, FontWeights.Normal, WithAlpha( headerText, 0xD0 ) )
			: form.Header == HeaderStyle.Gradient && node.Ext.Length > 0
				? new Border
				{
					Background = Brush( 0x40FFFFFF ),
					CornerRadius = new CornerRadius( 8 ),
					Padding = new Thickness( 7, 1, 7, 2 ),
					VerticalAlignment = VerticalAlignment.Center,
					Child = Text( node.Ext.ToUpperInvariant(), 9.5, FontWeights.Bold, headerText ),
				}
				: null;

		if( side is not null )
		{
			Grid.SetColumn( side, 1 );
			row.Children.Add( side );
		}

		return new Border
		{
			Background = form.Header == HeaderStyle.Gradient ? GradientBrush( color ) : Brush( color ),
			CornerRadius = new CornerRadius( r, r, 0, 0 ),
			Padding = new Thickness( 10, 0, 8, 0 ),
			Child = row,
		};
	}

	private Border DropShadow( NodeBox box )
	{
		double d = _theme.Form.ShadowDepth;
		return Positioned( new Border
		{
			Width = box.Width,
			Height = box.Height,
			CornerRadius = new CornerRadius( _theme.Form.CornerRadius + 1 ),
			Background = Brush( _theme.Palette.Shadow ),
			IsHitTestVisible = false,
		}, box.X + d * 0.4, box.Y + d );
	}

	private TextBlock Text( string text, double size, Windows.UI.Text.FontWeight weight, uint color ) => new()
	{
		Text = text,
		FontSize = size,
		FontWeight = weight,
		Foreground = Brush( color ),
		TextTrimming = TextTrimming.CharacterEllipsis,
		TextWrapping = TextWrapping.NoWrap,
		VerticalAlignment = VerticalAlignment.Center,
	};

	private Ellipse Port( (double X, double Y) at )
	{
		GraphForm form = _theme.Form;
		GraphPalette p = _theme.Palette;
		double size = form.PortSize;
		return Positioned( new Ellipse
		{
			Width = size,
			Height = size,
			Fill = Brush( form.HollowPorts ? p.Body : p.Port ),
			Stroke = Brush( form.HollowPorts ? p.Port : p.Backdrop ),
			StrokeThickness = form.HollowPorts ? 2 : 1.5,
			IsHitTestVisible = false,
		}, at.X - size / 2, at.Y - size / 2 );
	}

	// ------------------------------------------------------------------ link & overview rasterization

	private void UpdateLinkRaster( bool force = false )
	{
		bool grid = _theme.Form.ShowGrid;
		if( _drawExtent.IsEmpty || ActualWidth <= 0 || ActualHeight <= 0 || ( _links.Length == 0 && !_overview && !grid ) )
			return;
		if( this.ComputeRasterTarget( force, grid ) is not (Rect area, double scale, double dpiScale) ) {
			return;
		}

		CancellationToken token = CtsHelper.Replace( ref this._rasterCts ).Token;
		this._rasterArea = area;
		this._rasterZoom = this.Zoom;
		this._rasterScale = scale;
		this._rasterDpiScale = dpiScale;
		this._rasterOverview = this._overview;

		GraphPalette p = _theme.Palette;
		GraphForm form = _theme.Form;
		LinkRasterRequest request = new(
			[], form.Links, area.X, area.Y, area.Width, area.Height, scale,
			form.LinkThickness, p.Link, WithAlpha( p.Link, 0x38u ),
			GridSpacing: grid ? GridSpacing : 0, GridColor: p.GridLine );
		_ = RenderLinksAsync( _links, request, _overview ? _nodes : null, _overview ? p : null, area, token );
	}

	private (Rect Area, double Scale, double DpiScale)? ComputeRasterTarget( bool force, bool grid )
	{
		Rect viewport = this.VisibleArea( 0 );
		Rect padded = this.VisibleArea( 0.15 );
		Rect extent = this._drawExtent;
		if( grid ) {
			extent.Union( padded );
		}

		Rect needed = viewport;
		needed.Intersect( extent );
		if( needed.IsEmpty ) {
			return null;
		}

		double zoom = this.Zoom;
		double dpiScale = this.XamlRoot?.RasterizationScale ?? 1;
		bool sharp = this._rasterZoom > 0 && zoom / this._rasterZoom is >= 0.67 and <= 1.5;
		bool dpiMatches = Math.Abs( dpiScale - this._rasterDpiScale ) <= 0.01;
		if( !force && sharp && dpiMatches && this._rasterOverview == this._overview && Contains( this._rasterArea, needed ) ) {
			return null;
		}

		double scale = zoom * dpiScale;
		Rect area = padded;
		area.Intersect( extent );
		if( area.IsEmpty ) {
			area = needed;
		}
		if( area.Width * scale > LinkRaster.MaxSide || area.Height * scale > LinkRaster.MaxSide ) {
			scale = Math.Min( scale, Math.Min( LinkRaster.MaxSide / area.Width, LinkRaster.MaxSide / area.Height ) );
		}
		return (area, scale, dpiScale);
	}

	private void UpdateLitLinks()
	{
		CtsHelper.CancelAndDispose( ref _litCts );
		if( _litLinks.Count == 0 || _rasterArea.IsEmpty || _rasterScale <= 0 )
		{
			_litImage.Source = null;
			return;
		}

		List<EdgeRoute> routes = new( _litLinks.Count );
		Rect area = Rect.Empty;
		foreach( int i in _litLinks )
		{
			LinkVisual lv = _links[ i ];
			routes.Add( lv.Route );
			UnionRect( ref area, lv.Bounds );
		}
		area.Intersect( _rasterArea );
		if( area.IsEmpty )
		{
			_litImage.Source = null;
			return;
		}

		GraphPalette p = _theme.Palette;
		GraphForm form = _theme.Form;
		LinkStyle style = !_overview || form.Links == LinkStyle.Elbow ? form.Links : LinkStyle.Curve;
		double thickness = _overview ? Math.Max( form.LinkThickness, 2 ) * 2 : form.LinkThickness * 1.5;
		LinkRasterRequest request = new(
			routes, style, area.X, area.Y, area.Width, area.Height,
			_rasterScale, thickness, p.LinkHighlight, WithAlpha( p.LinkHighlight, 0x70u ) );
		CancellationToken token = CtsHelper.Replace( ref _litCts ).Token;
		_ = RenderRasterAsync( _litImage, _links, area, "selected file's links", () => LinkRaster.Render( request, token ), token );
	}

	private async Task RenderLinksAsync(
		LinkVisual[] links,
		LinkRasterRequest request,
		NodeVisual[]? overviewNodes,
		GraphPalette? overviewPalette,
		Rect area,
		CancellationToken token )
	{
		if( !await CtsHelper.DelayAsync( RasterDebounceMs, token ) )
			return;

		if( !ReferenceEquals( links, _links ) )
			return;
		UpdateLitLinks();

		if( overviewNodes is not null && overviewPalette is not null
			&& !await RenderRasterAsync( _boxImage, links, area, "graph's links",
				() => LinkRaster.Render( request with
				{
					Style = LinkStyle.Curve,
					GridSpacing = 0,
					Boxes = OverviewBoxes( overviewNodes, overviewPalette, area ),
				}, token ), token ) )
			return;

		if( links.Length == 0 && request.GridSpacing <= 0 )
		{
			_linkImage.Source = null;
			return;
		}

		bool drawn = await RenderRasterAsync( _linkImage, links, area, "graph's links", () =>
		{
			List<EdgeRoute> visible = [ .. links.Where( l => Intersects( area, l.Bounds ) ).Select( static l => l.Route ) ];
			return LinkRaster.Render( request with { Routes = visible }, token );
		}, token );
		if( drawn )
			LinksDrawn?.Invoke();
	}

	private async Task<bool> RenderRasterAsync(
		Image target,
		LinkVisual[] expectedLinks,
		Rect area,
		string label,
		Func<LinkRasterImage> render,
		CancellationToken token )
	{
		try
		{
			LinkRasterImage? image = await Task.Run( () => token.IsCancellationRequested ? null : render() );
			if( image is null || token.IsCancellationRequested || !ReferenceEquals( expectedLinks, _links ) )
				return false;
			Place( target, image, area );
			return true;
		}
		catch( OperationCanceledException )
		{
			return false;
		}
		catch( Exception ex )
		{
			HackLogger.Warn( nameof( NodeGraphView ), $"Drawing the {label} failed: {ex.Message}", ex );
			return false;
		}
	}

	private static void Place( Image target, LinkRasterImage image, Rect area )
	{
		WriteableBitmap? bitmap = target.Source as WriteableBitmap;
		if( bitmap is null || bitmap.PixelWidth != image.Width || bitmap.PixelHeight != image.Height )
		{
			bitmap = new WriteableBitmap( image.Width, image.Height );
			target.Source = bitmap;
		}
		using( Stream pixels = bitmap.PixelBuffer.AsStream() )
			pixels.Write( image.Bgra, 0, image.Bgra.Length );
		bitmap.Invalidate();
		target.Width = area.Width;
		target.Height = area.Height;
		Positioned( target, area.X, area.Y );
	}

	// ------------------------------------------------------------------ geometry & colors

	private Rect VisibleArea( double margin )
	{
		double z = Zoom;
		double w = ActualWidth / z;
		double h = ActualHeight / z;
		double x = -_transform.TranslateX / z;
		double y = -_transform.TranslateY / z;
		return new Rect( x - w * margin, y - h * margin, w * ( 1 + 2 * margin ), h * ( 1 + 2 * margin ) );
	}

	private static Rect LinkBounds( EdgeRoute r )
	{
		double minX = Math.Min( r.FromX, r.ToX );
		double maxX = Math.Max( r.FromX, r.ToX );
		double minY = Math.Min( r.FromY, r.ToY );
		double maxY = Math.Max( r.FromY, r.ToY );
		foreach( (double x, double y) in r.BendPoints )
		{
			minX = Math.Min( minX, x );
			maxX = Math.Max( maxX, x );
			minY = Math.Min( minY, y );
			maxY = Math.Max( maxY, y );
		}
		return new Rect(
			minX - LinkBoundsPad, minY - LinkBoundsPad,
			maxX - minX + 2 * LinkBoundsPad, maxY - minY + 2 * LinkBoundsPad );
	}

	private static bool Intersects( Rect a, double x, double y, double w, double h )
		=> x < a.X + a.Width && x + w > a.X && y < a.Y + a.Height && y + h > a.Y;

	private static bool Intersects( Rect a, NodeBox b ) => Intersects( a, b.X, b.Y, b.Width, b.Height );
	private static bool Intersects( Rect a, Rect b ) => Intersects( a, b.X, b.Y, b.Width, b.Height );

	private static bool Contains( Rect outer, Rect inner )
		=> !outer.IsEmpty
			&& inner.X >= outer.X
			&& inner.Y >= outer.Y
			&& inner.X + inner.Width <= outer.X + outer.Width
			&& inner.Y + inner.Height <= outer.Y + outer.Height;

	private static void UnionRect( ref Rect rect, Rect bounds )
	{
		if( rect.IsEmpty )
			rect = bounds;
		else
			rect.Union( bounds );
	}

	private static Image CreateLayerImage() => new() { IsHitTestVisible = false, Stretch = Stretch.Fill };

	private static T Positioned<T>( T element, double x, double y ) where T : UIElement
	{
		Canvas.SetLeft( element, x );
		Canvas.SetTop( element, y );
		return element;
	}

	private SolidColorBrush Brush( uint argb )
		=> GetOrCreateBrush( _brushCache, argb, 256, static c => new SolidColorBrush( UiColors.ToUiColor( c ) ) );

	private LinearGradientBrush GradientBrush( uint color )
		=> GetOrCreateBrush( _gradientCache, color, 64, static c => new LinearGradientBrush
		{
			StartPoint = new Point( 0, 0 ),
			EndPoint = new Point( 1, 1 ),
			GradientStops =
			{
				new GradientStop { Color = UiColors.ToUiColor( Mix( c, 0xFFFFFFFF, 0.12 ) ), Offset = 0 },
				new GradientStop { Color = UiColors.ToUiColor( Mix( c, 0xFF000000, 0.45 ) ), Offset = 1 },
			},
		} );

	private static TBrush GetOrCreateBrush<TBrush>(
		Dictionary<uint, TBrush> cache,
		uint key,
		int maxEntries,
		Func<uint, TBrush> factory )
	{
		if( cache.TryGetValue( key, out TBrush? cached ) )
			return cached;
		if( cache.Count >= maxEntries )
			cache.Clear();
		return cache[ key ] = factory( key );
	}

	private static uint WithAlpha( uint argb, uint alpha ) => ( argb & 0x00FFFFFF ) | ( alpha << 24 );

	private static uint Mix( uint a, uint b, double t )
	{
		uint Channel( int shift )
			=> (uint)Math.Round( ( ( a >> shift ) & 0xFF ) * ( 1 - t ) + ( ( b >> shift ) & 0xFF ) * t ) << shift;
		return ( a & 0xFF000000 ) | Channel( 16 ) | Channel( 8 ) | Channel( 0 );
	}
}