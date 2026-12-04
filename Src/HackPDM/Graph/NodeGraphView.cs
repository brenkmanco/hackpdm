using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Common;
using HackPDM.Core.Configuration;
using HackPDM.Core.Graph;
using HackPDM.Core.Pdm;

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
/// Draws a laid-out dependency graph as a node editor: a box per file (colored by file type, with its
/// size and folder), ports and links from a parent's output to a child's input. Colors and shapes come
/// from <see cref="Theme"/>. Drag anywhere to pan, use the mouse wheel to zoom around the pointer.
/// <para>
/// Large graphs stay responsive because few elements are built: boxes are created as they come into view
/// and removed once they are well outside it, and links are drawn in the background into one image (plus
/// one for the selected file's links, see <see cref="LinkRaster"/>). When more than
/// <see cref="MaxDetailedNodes"/> boxes would be on screen at once (a big graph zoomed out), the view
/// switches to an overview that draws every box as a plain rectangle into an image too.
/// </para>
/// </summary>
public sealed partial class NodeGraphView : Grid
{
	/// <summary>The zoom range.</summary>
	public const double MinZoom = 0.1, MaxZoom = 4;

	/// <summary>
	/// Above this many boxes on screen the view draws the overview instead of full boxes. Each full box is
	/// about ten elements; Uno's Skia renderer redraws every element each frame on the CPU (about 0.3 ms
	/// each on a large window), so the desktop build keeps fewer than WinUI, which composites on the GPU.
	/// </summary>
#if WINDOWS
	public const int MaxDetailedNodes = 150;
#else
	public const int MaxDetailedNodes = 60;
#endif

	/// <summary>The overview switches back to full boxes only below this many on screen, so zooming around the limit doesn't flip back and forth.</summary>
	private const int DetailedNodesToLeaveOverview = MaxDetailedNodes * 2 / 3;

	private const double GridSpacing = 32;

	/// <summary>How far past the view (as a fraction of its size) boxes and links are kept built, so small pans build nothing.</summary>
	private const double RealizeMargin = 0.25;

	/// <summary>Room around a link's end and bend points that its curve and glow may reach.</summary>
	private const double LinkBoundsPad = 60;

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
	}

	private sealed record LinkVisual( EdgeRoute Route, Rect Bounds );

	private readonly Canvas _canvas = new();
	private readonly Canvas _nodeLayer = new();
	private readonly Canvas _overviewLayer = new();
	private readonly Image _linkImage = new() { IsHitTestVisible = false, Stretch = Stretch.Fill };
	private readonly Image _boxImage = new() { IsHitTestVisible = false, Stretch = Stretch.Fill };
	private readonly Image _litImage = new() { IsHitTestVisible = false, Stretch = Stretch.Fill };
	private CancellationTokenSource? _litCts;
	private double _rasterScale;
	private readonly CompositeTransform _transform = new();
	private readonly RectangleGeometry _clip = new();
	private NodeVisual[] _nodes = [];
	private LinkVisual[] _links = [];
	private readonly Dictionary<int, NodeVisual> _nodesById = [];
	private readonly List<NodeVisual> _liveNodes = [];
	private readonly Dictionary<int, List<int>> _incidentLinks = [];
	private readonly List<int> _litLinks = [];
	private Rect _realizedArea = Rect.Empty;
	private bool _overview;
	private bool _rasterOverview;
	private Rect _drawExtent = Rect.Empty;
	private Rect _rasterArea = Rect.Empty;
	private double _rasterZoom;
	private CancellationTokenSource? _rasterCts;
	private CancellationTokenSource? _realizeCts;
	private readonly Path _overviewSelection = new() { IsHitTestVisible = false };
	private readonly Dictionary<uint, SolidColorBrush> _brushCache = [];
	private readonly Dictionary<uint, LinearGradientBrush> _gradientCache = [];
	private int? _selectedId;
	private readonly HashSet<int> _selectedIds = [];
	private bool _ctrlAtPress;
	private GraphLayoutResult _layout = GraphLayoutResult.Empty;
	private GraphTheme _theme = GraphTheme.Default;

	private Point? _pressAt;
	private Point _translateAtPress;
	private bool _panning;

	/// <summary>A file's box was clicked (null when the background was clicked).</summary>
	public event Action<GraphNode?>? NodeSelected;

	/// <summary>A file's box was double-clicked.</summary>
	public event Action<GraphNode>? NodeInvoked;

	/// <summary>The links image was redrawn (they are drawn in the background after <see cref="Show"/>, zooms and pans).</summary>
	public event Action? LinksDrawn;

	/// <summary>The zoom changed (the new zoom, 1 = 100%).</summary>
	public event Action<double>? ZoomChanged;

	public NodeGraphView()
	{
		Background = Brush( _theme.Palette.Backdrop );
		Clip = _clip;
		_canvas.RenderTransform = _transform;
		_canvas.HorizontalAlignment = HorizontalAlignment.Left;
		_canvas.VerticalAlignment = VerticalAlignment.Top;
		_overviewLayer.Visibility = Visibility.Collapsed;
		Children.Add( _canvas );

		SizeChanged += ( _, e ) =>
		{
			_clip.Rect = new Rect( 0, 0, e.NewSize.Width, e.NewSize.Height );
			UpdateRealized();
			UpdateLinkRaster();
		};
		PointerPressed += OnPointerPressed;
		PointerMoved += OnPointerMoved;
		PointerReleased += OnPointerReleased;
		PointerCaptureLost += ( _, _ ) => EndPress();
		PointerWheelChanged += OnPointerWheelChanged;
		// boxes handle their own taps; in the overview there are no boxes, so find the one under the pointer
		Tapped += ( _, e ) => Click( _overview ? NodeAt( e.GetPosition( this ) )?.Node : null );
		RightTapped += OnRightTapped;
		DoubleTapped += ( _, e ) =>
		{
			if( _overview && NodeAt( e.GetPosition( this ) ) is { } box )
				NodeInvoked?.Invoke( box.Node );
		};
	}

	/// <summary>Every selected file's id; it includes <see cref="SelectedNode"/>'s. Ctrl+click adds or removes a file.</summary>
	public IReadOnlyCollection<int> SelectedIds => _selectedIds;

	/// <summary>
	/// Right-click: the box under the pointer (null for the background) and where, in this view's coordinates.
	/// A box that is not selected is selected alone first; one that is selected keeps the selection.
	/// </summary>
	public event Action<GraphNode?, Point>? NodeContextRequested;

	/// <summary>
	/// The colors and shapes. Setting it recolors the background; the boxes change on the next
	/// <see cref="Show"/>, since a different form needs a new layout (<see cref="GraphForm.Layout"/>).
	/// </summary>
	public GraphTheme Theme
	{
		get => _theme;
		set
		{
			_theme = value;
			Background = Brush( value.Palette.Backdrop );
		}
	}

	/// <summary>The current zoom (1 = 100%).</summary>
	public double Zoom => _transform.ScaleX;

	/// <summary>The graph on screen.</summary>
	public GraphLayoutResult Layout => _layout;

	/// <summary>The selected file; null when none.</summary>
	public GraphNode? SelectedNode { get; private set; }

	/// <summary>Atomically updates <see cref="Theme"/> and draws <paramref name="layout"/> together on the UI thread.</summary>
	public void Show( GraphLayoutResult layout, GraphTheme theme )
	{
		_theme = theme;
		Background = Brush( theme.Palette.Backdrop );
		Show( layout );
	}

	/// <summary>Cancels any in-flight background link or highlight rasterization.</summary>
	internal void CancelPendingRenders()
	{
		CancelLinkRaster();
		CtsHelper.CancelAndDispose( ref _realizeCts );
		CtsHelper.CancelAndDispose( ref _litCts );
	}

	/// <summary>Replaces the drawing with <paramref name="layout"/> (made with <see cref="Theme"/>'s form) and fits it to the view.</summary>
	public void Show( GraphLayoutResult layout )
	{
		_layout = layout;
		CtsHelper.CancelAndDispose( ref _realizeCts );
		_canvas.Children.Clear();
		_nodeLayer.Children.Clear();
		_overviewLayer.Children.Clear();
		_overviewLayer.Visibility = Visibility.Collapsed;
		_overview = false;
		_overviewSelection.Data = null;
		_boxImage.Source = null;
		CancelLinkRaster();
		_linkImage.Source = null;
		_rasterArea = Rect.Empty;
		_rasterZoom = 0;
		_rasterScale = 0;
		_liveNodes.Clear();
		_nodesById.Clear();
		_incidentLinks.Clear();
		_litLinks.Clear();
		_realizedArea = Rect.Empty;
		_selectedId = null;
		_selectedIds.Clear();
		SelectedNode = null;
		_canvas.Width = layout.Width;
		_canvas.Height = layout.Height;

		GraphPalette p = _theme.Palette;
		CtsHelper.CancelAndDispose( ref _litCts );
		_litImage.Source = null;

		// the background grid is drawn into the link image: as one shape of hundreds of long lines it stalled drawing
		// links under the boxes, the selected file's links over the others
		_canvas.Children.Add( _linkImage );
		_canvas.Children.Add( _litImage );
		_canvas.Children.Add( _nodeLayer );
		_canvas.Children.Add( _overviewLayer );
		// the overview: every box drawn into one image, the selection outlined over it
		_overviewLayer.Children.Add( _boxImage );
		_overviewSelection.Stroke = Brush( p.SelectedBorder );
		_overviewSelection.StrokeThickness = 10;
		_overviewLayer.Children.Add( _overviewSelection );

		// only the bookkeeping here; boxes are built when they come into view (UpdateRealized)
		HashSet<int> withInput = new( layout.Edges.Count );
		HashSet<int> withOutput = new( layout.Edges.Count );
		_links = new LinkVisual[ layout.Edges.Count ];
		_drawExtent = Rect.Empty;
		for( int i = 0; i < layout.Edges.Count; i++ )
		{
			EdgeRoute route = layout.Edges[ i ];
			Rect bounds = LinkBounds( route );
			_links[ i ] = new LinkVisual( route, bounds );
			if( _drawExtent.IsEmpty )
				_drawExtent = bounds;
			else
				_drawExtent.Union( bounds );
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
			Rect boxBounds = new( box.X - 8, box.Y - 8, box.Width + 16, box.Height + 16 );
			if( _drawExtent.IsEmpty )
				_drawExtent = boxBounds;
			else
				_drawExtent.Union( boxBounds );
			_nodes[ i ] = visual;
			_nodesById[ box.Node.Id ] = visual;
		}
		FitCore( forceRender: true );
	}

	private static Rect LinkBounds( EdgeRoute r )
	{
		double minX = Math.Min( r.FromX, r.ToX ), maxX = Math.Max( r.FromX, r.ToX );
		double minY = Math.Min( r.FromY, r.ToY ), maxY = Math.Max( r.FromY, r.ToY );
		foreach( var (x, y) in r.BendPoints )
		{
			minX = Math.Min( minX, x );
			maxX = Math.Max( maxX, x );
			minY = Math.Min( minY, y );
			maxY = Math.Max( maxY, y );
		}
		return new Rect( minX - LinkBoundsPad, minY - LinkBoundsPad, maxX - minX + 2 * LinkBoundsPad, maxY - minY + 2 * LinkBoundsPad );
	}

	// ------------------------------------------------------------------ building what is in view

	/// <summary>The part of the drawing (in layout coordinates) the view shows, grown by <paramref name="margin"/> of its size on each side.</summary>
	private Rect VisibleArea( double margin )
	{
		double z = Zoom;
		double w = ActualWidth / z, h = ActualHeight / z;
		double x = -_transform.TranslateX / z, y = -_transform.TranslateY / z;
		return new Rect( x - w * margin, y - h * margin, w * ( 1 + 2 * margin ), h * ( 1 + 2 * margin ) );
	}

	private static bool Intersects( Rect a, double x, double y, double w, double h )
		=> x < a.X + a.Width && x + w > a.X && y < a.Y + a.Height && y + h > a.Y;

	private static bool Intersects( Rect a, Rect b ) => Intersects( a, b.X, b.Y, b.Width, b.Height );

	private static bool Contains( Rect outer, Rect inner )
		=> !outer.IsEmpty && inner.X >= outer.X && inner.Y >= outer.Y
			&& inner.X + inner.Width <= outer.X + outer.Width && inner.Y + inner.Height <= outer.Y + outer.Height;

	/// <summary>
	/// Builds the boxes and links near the view and removes those far outside it, or switches to the
	/// overview when too many boxes would be on screen. Cheap when the view is still inside the area built last time.
	/// </summary>
	private void UpdateRealized( bool force = false )
	{
		if( _nodes.Length == 0 || ActualWidth <= 0 || ActualHeight <= 0 )
			return;

		Rect view = VisibleArea( 0 );
		int onScreen = 0;
		foreach( NodeVisual n in _nodes )
		{
			NodeBox b = n.Box;
			if( Intersects( view, b.X, b.Y, b.Width, b.Height ) && ++onScreen > MaxDetailedNodes )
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
			UpdateLitLinks();
			force = true;
		}
		if( !force && Contains( _realizedArea, view ) )
			return;

		CtsHelper.CancelAndDispose( ref _realizeCts );
		Rect area = VisibleArea( RealizeMargin );
		for( int i = _liveNodes.Count - 1; i >= 0; i-- )
		{
			NodeBox b = _liveNodes[ i ].Box;
			if( !Intersects( area, b.X, b.Y, b.Width, b.Height ) )
			{
				Unrealize( _liveNodes[ i ] );
				_liveNodes.RemoveAt( i );
			}
		}

		List<NodeVisual>? pending = null;
		const int immediateLimit = 3;
		const long sliceBudgetMs = 4;
		Stopwatch sw = Stopwatch.StartNew();
		int builtNow = 0;
		foreach( NodeVisual n in _nodes )
		{
			NodeBox b = n.Box;
			if( !n.IsLive && Intersects( area, b.X, b.Y, b.Width, b.Height ) )
			{
				if( builtNow < immediateLimit && sw.ElapsedMilliseconds < sliceBudgetMs )
				{
					Realize( n );
					_liveNodes.Add( n );
					builtNow++;
				}
				else
				{
					( pending ??= [] ).Add( n );
				}
			}
		}
		_realizedArea = area;
		if( pending is { Count: > 0 } )
		{
			CancellationTokenSource cts = CtsHelper.Replace( ref _realizeCts );
			_ = RealizePendingSlicedAsync( pending, _nodes, cts.Token );
		}
	}

	private async Task RealizePendingSlicedAsync( List<NodeVisual> pending, NodeVisual[] expectedNodes, CancellationToken token )
	{
		const int maxPerSlice = 3;
		const long sliceBudgetMs = 4;
		try
		{
			int index = 0;
			while( index < pending.Count )
			{
				await UiDispatcher.YieldSliceAsync( token );
				if( token.IsCancellationRequested || _overview || !ReferenceEquals( _nodes, expectedNodes ) )
					return;

				Stopwatch sw = Stopwatch.StartNew();
				int count = 0;
				while( index < pending.Count && count < maxPerSlice )
				{
					NodeVisual n = pending[ index++ ];
					if( !n.IsLive && Intersects( _realizedArea, n.Box.X, n.Box.Y, n.Box.Width, n.Box.Height ) )
					{
						Realize( n );
						_liveNodes.Add( n );
						count++;
					}
					if( count > 0 && sw.ElapsedMilliseconds >= sliceBudgetMs )
						break;
				}
			}
		}
		catch( OperationCanceledException ) { }
		catch( ObjectDisposedException ) { }
	}

	private void EnterOverview()
	{
		CtsHelper.CancelAndDispose( ref _realizeCts );
		_overview = true;
		foreach( NodeVisual n in _liveNodes )
			ClearRefs( n );
		_liveNodes.Clear();
		_nodeLayer.Children.Clear();
		_realizedArea = Rect.Empty;
		UpdateOverviewSelection();
		UpdateLitLinks();
		_overviewLayer.Visibility = Visibility.Visible;
	}

	private void Realize( NodeVisual n )
	{
		NodeBox box = n.Box;
		GraphPalette p = _theme.Palette;
		if( _theme.Form.ShadowDepth > 0 )
			_nodeLayer.Children.Add( n.Shadow = DropShadow( box ) );
		n.Border = Box( box );
		if( _selectedIds.Contains( box.Node.Id ) )
			n.Border.BorderBrush = Brush( p.SelectedBorder );
		_nodeLayer.Children.Add( n.Border );
		if( n.HasInput )
			_nodeLayer.Children.Add( n.InPort = Port( box.InPort ) );
		if( n.HasOutput )
			_nodeLayer.Children.Add( n.OutPort = Port( box.OutPort ) );
	}

	private void Unrealize( NodeVisual n )
	{
		Remove( _nodeLayer, n.Shadow );
		Remove( _nodeLayer, n.Border );
		Remove( _nodeLayer, n.InPort );
		Remove( _nodeLayer, n.OutPort );
		ClearRefs( n );
	}

	private static void ClearRefs( NodeVisual n )
	{
		n.Shadow = null;
		n.Border = null;
		n.InPort = null;
		n.OutPort = null;
	}

	private static void Remove( Canvas layer, UIElement? element )
	{
		if( element is not null )
			layer.Children.Remove( element );
	}

	/// <summary>The box under <paramref name="at"/> (view coordinates), if any.</summary>
	private NodeBox? NodeAt( Point at )
	{
		double z = Zoom;
		double x = ( at.X - _transform.TranslateX ) / z, y = ( at.Y - _transform.TranslateY ) / z;
		for( int i = _nodes.Length - 1; i >= 0; i-- )
		{
			NodeBox b = _nodes[ i ].Box;
			if( x >= b.X && x <= b.X + b.Width && y >= b.Y && y <= b.Y + b.Height )
				return b;
		}
		return null;
	}

	// ------------------------------------------------------------------ overview

	private double OverviewLinkThickness => Math.Max( _theme.Form.LinkThickness, 2 );

	/// <summary>Every box as a plain rectangle in its header color, roots outlined, for the overview image.</summary>
	private static List<RasterBox> OverviewBoxes( NodeVisual[] nodes, GraphPalette p )
	{
		List<RasterBox> boxes = new( nodes.Length );
		foreach( NodeVisual n in nodes )
		{
			NodeBox b = n.Box;
			uint header = p.Header( GraphThemes.KindOf( b.Node ) );
			boxes.Add( b.IsRoot
				? new RasterBox( b.X, b.Y, b.Width, b.Height, header, p.RootBorder, 6 )
				: new RasterBox( b.X, b.Y, b.Width, b.Height, header ) );
		}
		return boxes;
	}

	private void UpdateOverviewSelection()
	{
		PathMarkup m = new();
		foreach( int id in _selectedIds )
		{
			if( _nodesById.TryGetValue( id, out NodeVisual? n ) )
				m.Rectangle( n.Box.X, n.Box.Y, n.Box.Width, n.Box.Height );
		}
		_overviewSelection.Data = m.ToGeometry();
	}

	private void AddIncident( int nodeId, int linkIndex )
	{
		if( !_incidentLinks.TryGetValue( nodeId, out List<int>? list ) )
			_incidentLinks[ nodeId ] = list = [];
		list.Add( linkIndex );
	}

	/// <summary>Zooms and moves the drawing so the whole graph is visible and centered (never above 100%).</summary>
	public void Fit() => FitCore( forceRender: false );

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

	/// <summary>Zooms by <paramref name="factor"/> around the view's center.</summary>
	public void ZoomBy( double factor ) => ZoomAt( factor, new Point( ActualWidth / 2, ActualHeight / 2 ) );

	/// <summary>Zooms by <paramref name="factor"/> keeping the drawing under <paramref name="at"/> (view coordinates) in place.</summary>
	public void ZoomAt( double factor, Point at )
	{
		double old = Zoom;
		double zoom = Math.Clamp( old * factor, MinZoom, MaxZoom );
		double ratio = zoom / old;
		SetView( zoom, at.X - ( at.X - _transform.TranslateX ) * ratio, at.Y - ( at.Y - _transform.TranslateY ) * ratio );
	}

	/// <summary>Moves the drawing by (<paramref name="dx"/>, <paramref name="dy"/>) view pixels.</summary>
	public void PanBy( double dx, double dy ) => SetView( Zoom, _transform.TranslateX + dx, _transform.TranslateY + dy );

	/// <summary>Where the drawing is: its zoom and offset.</summary>
	public (double Zoom, double X, double Y) View => (Zoom, _transform.TranslateX, _transform.TranslateY);

	/// <summary>Selects file <paramref name="id"/>'s box, as a click would; false when it is not in the graph.</summary>
	public bool SelectNode( int id )
	{
		if( _layout.Find( id ) is not { } box )
			return false;
		Select( box.Node );
		return true;
	}

	/// <summary>Moves the drawing so file <paramref name="id"/>'s box is on screen and not under the bottom <paramref name="bottomInset"/> pixels.</summary>
	public void EnsureVisible( int id, double bottomInset = 0 )
	{
		if( _layout.Find( id ) is not { } box || ActualWidth <= 0 )
			return;
		const double pad = 20;
		double z = Zoom;
		double left = box.X * z + _transform.TranslateX, top = box.Y * z + _transform.TranslateY;
		double right = left + box.Width * z, bottom = top + box.Height * z;
		double visibleBottom = Math.Max( ActualHeight - bottomInset, box.Height * z + 2 * pad );
		double dx = left < pad ? pad - left : right > ActualWidth - pad ? ActualWidth - pad - right : 0;
		double dy = top < pad ? pad - top : bottom > visibleBottom - pad ? visibleBottom - pad - bottom : 0;
		if( dx != 0 || dy != 0 )
			PanBy( dx, dy );
	}

	/// <summary>The header color of <paramref name="node"/> in the current palette.</summary>
	public Color HeaderColor( GraphNode node ) => UiColors.ToUiColor( _theme.Palette.Header( GraphThemes.KindOf( node ) ) );

	private void SetView( double zoom, double x, double y, bool forceRender = false )
	{
		bool zoomed = Math.Abs( zoom - _transform.ScaleX ) > 1e-9;
		_transform.ScaleX = _transform.ScaleY = zoom;
		_transform.TranslateX = x;
		_transform.TranslateY = y;
		UpdateRealized( forceRender );
		UpdateLinkRaster( forceRender );
		if( zoomed )
			ZoomChanged?.Invoke( zoom );
	}

	// ------------------------------------------------------------------ input

	private void OnPointerPressed( object sender, PointerRoutedEventArgs e )
	{
		// taps carry no key state, so the click handler reads it from the press
		_ctrlAtPress = ( e.KeyModifiers & VirtualKeyModifiers.Control ) != 0 || KeyboardHelper.IsDown( VirtualKey.Control );
		var point = e.GetCurrentPoint( this );
		if( !point.Properties.IsLeftButtonPressed && !point.Properties.IsMiddleButtonPressed )
			return;
		_pressAt = point.Position;
		_translateAtPress = new Point( _transform.TranslateX, _transform.TranslateY );
		_panning = false;
	}

	private void OnPointerMoved( object sender, PointerRoutedEventArgs e )
	{
		if( _pressAt is not Point start )
			return;
		Point now = e.GetCurrentPoint( this ).Position;
		double dx = now.X - start.X, dy = now.Y - start.Y;
		// a click stays a click until the pointer really moves
		if( !_panning && dx * dx + dy * dy < 16 )
			return;
		if( !_panning )
		{
			_panning = true;
			CapturePointer( e.Pointer );
		}
		SetView( Zoom, _translateAtPress.X + dx, _translateAtPress.Y + dy );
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

	// ------------------------------------------------------------------ drawing

	/// <summary>A click on a box (null for the background): selects only it, or with Ctrl adds or removes it.</summary>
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
				GraphNode? next = null;
				foreach( int id in _selectedIds )
				{
					if( _nodesById.TryGetValue( id, out NodeVisual? n ) )
					{
						next = n.Box.Node;
						break;
					}
				}
				SetPrimary( next );
			}
			else if( _overview )
				UpdateOverviewSelection();
			return;
		}
		_selectedIds.Add( node.Id );
		StyleSelection( node.Id );
		SetPrimary( node );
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

	/// <summary>Selects only <paramref name="node"/> (nothing when null).</summary>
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

	/// <summary>Gives a built box the selected or normal border; boxes built later get it when built.</summary>
	private void StyleSelection( int id )
	{
		if( !_nodesById.TryGetValue( id, out NodeVisual? n ) || n.Border is not { } border )
			return;
		GraphPalette p = _theme.Palette;
		border.BorderBrush = Brush( _selectedIds.Contains( id ) ? p.SelectedBorder : n.Box.IsRoot ? p.RootBorder : p.BodyBorder );
	}

	/// <summary>Makes <paramref name="node"/> the primary selection: it alone lights its links and is reported by <see cref="NodeSelected"/>.</summary>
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

	/// <summary>
	/// Redraws the primary selection's links over the others, as an image like the other links (a file
	/// can have hundreds; as vector shapes they stalled drawing), over the area of the current link image.
	/// </summary>
	private void UpdateLitLinks()
	{
		CtsHelper.CancelAndDispose( ref _litCts );
		if( _litLinks.Count == 0 || _rasterArea.IsEmpty || _rasterScale <= 0 )
		{
			_litImage.Source = null;
			return;
		}
		GraphPalette p = _theme.Palette;
		GraphForm form = _theme.Form;
		List<EdgeRoute> routes = new( _litLinks.Count );
		Rect area = Rect.Empty;
		foreach( int i in _litLinks )
		{
			LinkVisual lv = _links[ i ];
			routes.Add( lv.Route );
			if( area.IsEmpty )
				area = lv.Bounds;
			else
				area.Union( lv.Bounds );
		}
		area.Intersect( _rasterArea );
		if( area.IsEmpty )
		{
			_litImage.Source = null;
			return;
		}
		LinkStyle style = !_overview || form.Links == LinkStyle.Elbow ? form.Links : LinkStyle.Curve;
		LinkRasterRequest request = new( routes, style, area.X, area.Y, area.Width, area.Height, _rasterScale,
			_overview ? OverviewLinkThickness * 2 : form.LinkThickness * 1.5, p.LinkHighlight, WithAlpha( p.LinkHighlight, 0x70u ) );
		CancellationTokenSource cts = new();
		_litCts = cts;
		_ = RenderLitAsync( _links, request, area, cts.Token );
	}

	private async Task RenderLitAsync( LinkVisual[] links, LinkRasterRequest request, Rect area, CancellationToken token )
	{
		try
		{
			LinkRasterImage image = await Task.Run( () => LinkRaster.Render( request, token ), token );
			if( token.IsCancellationRequested || !ReferenceEquals( links, _links ) )
				return;
			Place( _litImage, image, area );
		}
		catch( OperationCanceledException ) { }
		catch( Exception ex )
		{
			HackLogger.Warn( nameof( NodeGraphView ), $"Drawing the selected file's links failed: {ex.Message}", ex );
		}
	}

	private Border Box( NodeBox box )
	{
		GraphNode node = box.Node;
		GraphForm form = _theme.Form;
		GraphPalette p = _theme.Palette;
		uint header = p.Header( GraphThemes.KindOf( node ) );
		int lastSep = node.Path.LastIndexOfAny( [ '\\', '/' ] );
		string folder = lastSep > 0 ? node.Path[ ..lastSep ] : "";
		if( folder.Contains( '/' ) )
			folder = folder.Replace( '/', '\\' );
		string size = ByteSize.Format( node.Size, " " );
		string flags = ( node.CheckedOut ? "  ·  checked out" : "" ) + ( node.Deleted ? "  ·  deleted" : "" );
		double scale = 1 + GraphLayout.SizeFactor( node.Size ) * 0.35;
		double title = form.TitleSize * scale;
		double inner = box.Height - 2 * form.BorderThickness;

		Grid content = new();
		StackPanel body = new() { Spacing = 1, VerticalAlignment = VerticalAlignment.Top };
		double used;
		switch( form.Header )
		{
			case HeaderStyle.Strip:
			{
				double strip = form.HeaderHeight;
				content.RowDefinitions.Add( new RowDefinition { Height = new GridLength( strip ) } );
				content.RowDefinitions.Add( new RowDefinition { Height = new GridLength( 1, GridUnitType.Star ) } );
				double r = Math.Max( 0, form.CornerRadius - form.BorderThickness );
				content.Children.Add( new Border { Background = Brush( header ), CornerRadius = new CornerRadius( r, r, 0, 0 ) } );
				body.Padding = new Thickness( 12, 7, 12, 6 );
				body.Children.Add( Text( node.Name, title, FontWeights.SemiBold, p.Text ) );
				used = strip + 7 + title * 1.4;
				break;
			}
			default:
			{
				double band = Math.Min( form.HeaderHeight * scale, inner );
				content.RowDefinitions.Add( new RowDefinition { Height = new GridLength( band ) } );
				content.RowDefinitions.Add( new RowDefinition { Height = new GridLength( 1, GridUnitType.Star ) } );
				content.Children.Add( Band( node, header, title, form, size ) );
				body.Padding = new Thickness( 10, 4, 10, 6 );
				used = band + 4;
				break;
			}
		}
		if( form.ShowSizeLine && inner - used > 14 )
		{
			body.Children.Add( Text( size + flags, 11 * Math.Min( scale, 1.2 ), FontWeights.Normal, p.Text ) );
			used += 16;
		}
		if( form.ShowFolder && inner - used > 16 )
			body.Children.Add( Text( folder, 10.5, FontWeights.Normal, p.SubText ) );
		Grid.SetRow( body, 1 );
		content.Children.Add( body );

		Border border = new()
		{
			Width = box.Width,
			Height = box.Height,
			CornerRadius = new CornerRadius( form.CornerRadius ),
			BorderThickness = new Thickness( box.IsRoot ? form.RootBorderThickness : form.BorderThickness ),
			BorderBrush = Brush( box.IsRoot ? p.RootBorder : p.BodyBorder ),
			Background = Brush( p.Body ),
			Opacity = node.Deleted ? 0.7 : 1,
			Child = content,
		};
		ToolTipService.SetToolTip( border, $"{node.Path}\n{size}{( node.Category.Length > 0 ? "  ·  " + node.Category : "" )}" );
		Canvas.SetLeft( border, box.X );
		Canvas.SetTop( border, box.Y );
		border.Tapped += ( _, e ) =>
		{
			e.Handled = true;
			Click( node );
		};
		border.DoubleTapped += ( _, e ) =>
		{
			e.Handled = true;
			NodeInvoked?.Invoke( node );
		};
		return border;
	}

	/// <summary>The header band: the name; compact boxes add the size, fancy ones a gradient and an extension badge.</summary>
	private Border Band( GraphNode node, uint color, double titleSize, GraphForm form, string size )
	{
		double r = Math.Max( 0, form.CornerRadius - form.BorderThickness );
		Grid row = new() { ColumnSpacing = 6 };
		row.ColumnDefinitions.Add( new ColumnDefinition { Width = new GridLength( 1, GridUnitType.Star ) } );
		row.ColumnDefinitions.Add( new ColumnDefinition { Width = GridLength.Auto } );
		row.Children.Add( Text( node.Name, titleSize, FontWeights.SemiBold, _theme.Palette.HeaderText ) );

		FrameworkElement? side = null;
		if( !form.ShowSizeLine )
			side = Text( size, titleSize * 0.85, FontWeights.Normal, WithAlpha( _theme.Palette.HeaderText, 0xD0 ) );
		else if( form.Header == HeaderStyle.Gradient && node.Ext.Length > 0 )
			side = new Border
			{
				Background = Brush( 0x40FFFFFF ),
				CornerRadius = new CornerRadius( 8 ),
				Padding = new Thickness( 7, 1, 7, 2 ),
				VerticalAlignment = VerticalAlignment.Center,
				Child = Text( node.Ext.ToUpperInvariant(), 9.5, FontWeights.Bold, _theme.Palette.HeaderText ),
			};
		if( side is not null )
		{
			Grid.SetColumn( side, 1 );
			row.Children.Add( side );
		}

		Brush fill = form.Header == HeaderStyle.Gradient ? GradientBrush( color ) : Brush( color );
		return new Border
		{
			Background = fill,
			CornerRadius = new CornerRadius( r, r, 0, 0 ),
			Padding = new Thickness( 10, 0, 8, 0 ),
			Child = row,
		};
	}

	private Border DropShadow( NodeBox box )
	{
		double d = _theme.Form.ShadowDepth;
		Border shadow = new()
		{
			Width = box.Width,
			Height = box.Height,
			CornerRadius = new CornerRadius( _theme.Form.CornerRadius + 1 ),
			Background = Brush( _theme.Palette.Shadow ),
			IsHitTestVisible = false,
		};
		Canvas.SetLeft( shadow, box.X + d * 0.4 );
		Canvas.SetTop( shadow, box.Y + d );
		return shadow;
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
		Ellipse port = new()
		{
			Width = size,
			Height = size,
			Fill = Brush( form.HollowPorts ? p.Body : p.Port ),
			Stroke = Brush( form.HollowPorts ? p.Port : p.Backdrop ),
			StrokeThickness = form.HollowPorts ? 2 : 1.5,
			IsHitTestVisible = false,
		};
		Canvas.SetLeft( port, at.X - size / 2 );
		Canvas.SetTop( port, at.Y - size / 2 );
		return port;
	}

	// ------------------------------------------------------------------ link image

	/// <summary>
	/// Keeps the links drawn as one image (see <see cref="LinkRaster"/>): the whole graph when it fits in
	/// an image at the current zoom, otherwise the area around the view. It is redrawn in the background
	/// when the zoom has changed enough to blur it or the view moves past its edge; until then the old one stays.
	/// </summary>
	private void UpdateLinkRaster( bool force = false )
	{
		bool grid = _theme.Form.ShowGrid;
		if( _drawExtent.IsEmpty || ActualWidth <= 0 || ActualHeight <= 0 || ( _links.Length == 0 && !_overview && !grid ) )
			return;
		Rect viewport = VisibleArea( 0 );
		Rect paddedViewport = VisibleArea( 0.15 );
		Rect extent = _drawExtent;
		if( grid )
			extent.Union( paddedViewport );
		double zoom = Zoom;
		Rect needed = viewport;
		needed.Intersect( extent );
		if( needed.IsEmpty )
			return;
		bool sharp = _rasterZoom > 0 && zoom / _rasterZoom is >= 0.67 and <= 1.5;
		if( !force && sharp && _rasterOverview == _overview && Contains( _rasterArea, needed ) )
			return;

		double scale = zoom * ( XamlRoot?.RasterizationScale ?? 1 );
		Rect area = paddedViewport;
		area.Intersect( extent );
		if( area.IsEmpty )
			area = needed;
		if( area.Width * scale > LinkRaster.MaxSide || area.Height * scale > LinkRaster.MaxSide )
			scale = Math.Min( scale, Math.Min( LinkRaster.MaxSide / area.Width, LinkRaster.MaxSide / area.Height ) );

		CancelLinkRaster();
		CancellationTokenSource cts = new();
		_rasterCts = cts;
		_rasterArea = area;
		_rasterZoom = zoom;
		_rasterScale = scale;
		_rasterOverview = _overview;
		GraphPalette p = _theme.Palette;
		GraphForm form = _theme.Form;
		LinkRasterRequest request = new( [], form.Links, area.X, area.Y, area.Width, area.Height, scale,
			form.LinkThickness, p.Link, WithAlpha( p.Link, 0x38u ), GridSpacing: grid ? GridSpacing : 0, GridColor: p.GridLine );
		_ = RenderLinksAsync( _links, request, _overview ? _nodes : null, _overview ? p : null, area, cts.Token );
		UpdateLitLinks();
	}

	private async Task RenderLinksAsync(
		LinkVisual[] links,
		LinkRasterRequest request,
		NodeVisual[]? overviewNodes,
		GraphPalette? overviewPalette,
		Rect area,
		CancellationToken token )
	{
		try
		{
			// let a burst of wheel steps or drag moves settle first
			await Task.Delay( 40, token );
			// the overview's boxes first: they take milliseconds, the links can take seconds
			if( overviewNodes is not null && overviewPalette is not null )
			{
				LinkRasterImage boxImage = await Task.Run(
					() => LinkRaster.Render( request with { Boxes = OverviewBoxes( overviewNodes, overviewPalette ) }, token ),
					token );
				if( token.IsCancellationRequested || !ReferenceEquals( links, _links ) )
					return;
				Place( _boxImage, boxImage, area );
			}
			if( links.Length == 0 && request.GridSpacing <= 0 )
			{
				_linkImage.Source = null;
				return;
			}
			LinkRasterImage image = await Task.Run( () =>
			{
				List<EdgeRoute> routes = [];
				foreach( LinkVisual l in links )
				{
					if( Intersects( area, l.Bounds ) )
						routes.Add( l.Route );
				}
				return LinkRaster.Render( request with { Routes = routes }, token );
			}, token );
			if( token.IsCancellationRequested || !ReferenceEquals( links, _links ) )
				return;
			Place( _linkImage, image, area );
			LinksDrawn?.Invoke();
		}
		catch( OperationCanceledException ) { }
		catch( Exception ex )
		{
			HackLogger.Warn( nameof( NodeGraphView ), $"Drawing the graph's links failed: {ex.Message}", ex );
		}
	}

	/// <summary>Shows <paramref name="image"/> in <paramref name="target"/>, stretched over <paramref name="area"/> (layout coordinates).</summary>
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
		Canvas.SetLeft( target, area.X );
		Canvas.SetTop( target, area.Y );
	}

	private void CancelLinkRaster()
	{
		_rasterCts?.Cancel();
		_rasterCts?.Dispose();
		_rasterCts = null;
	}

	/// <summary>
	/// Builds one shape from many figures as path markup ("M 0,0 C ..."). Uno parses markup straight into
	/// a native Skia path, which is far cheaper than a PathGeometry of PathFigure and segment objects:
	/// those are full dependency objects, and every one added to a live geometry rebuilds the whole shape.
	/// </summary>
	private sealed class PathMarkup
	{
		private readonly System.Text.StringBuilder _text = new();

		public bool IsEmpty => _text.Length == 0;

		public void MoveTo( double x, double y ) => Command( 'M' ).Point( x, y );
		public void LineTo( double x, double y ) => Command( 'L' ).Point( x, y );
		public void Close() => Command( 'Z' );

		public void Rectangle( double x, double y, double w, double h )
		{
			MoveTo( x, y );
			LineTo( x + w, y );
			LineTo( x + w, y + h );
			LineTo( x, y + h );
			Close();
		}

		/// <summary>The shape, or null when nothing was added.</summary>
		public Geometry? ToGeometry() => IsEmpty ? null : Parse( _text.ToString() );

		private PathMarkup Command( char c )
		{
			if( _text.Length > 0 )
				_text.Append( ' ' );
			_text.Append( c );
			return this;
		}

		private PathMarkup Point( double x, double y )
		{
			_text.Append( System.Globalization.CultureInfo.InvariantCulture, $" {x:0.##},{y:0.##}" );
			return this;
		}

		private static Geometry Parse( string markup )
#if WINDOWS
			=> (Geometry)Microsoft.UI.Xaml.Markup.XamlBindingHelper.ConvertValue( typeof( Geometry ), markup );
#else
			=> markup;
#endif
	}

	// ------------------------------------------------------------------ colors

	private SolidColorBrush Brush( uint argb )
	{
		if( _brushCache.TryGetValue( argb, out SolidColorBrush? cached ) )
			return cached;
		if( _brushCache.Count >= 256 )
			_brushCache.Clear();
		SolidColorBrush created = new( UiColors.ToUiColor( argb ) );
		_brushCache[ argb ] = created;
		return created;
	}

	private LinearGradientBrush GradientBrush( uint color )
	{
		if( _gradientCache.TryGetValue( color, out LinearGradientBrush? cached ) )
			return cached;
		if( _gradientCache.Count >= 64 )
			_gradientCache.Clear();
		LinearGradientBrush created = new()
		{
			StartPoint = new Point( 0, 0 ),
			EndPoint = new Point( 1, 1 ),
			GradientStops =
			{
				new GradientStop { Color = UiColors.ToUiColor( Lighten( color, 0.12 ) ), Offset = 0 },
				new GradientStop { Color = UiColors.ToUiColor( Darken( color, 0.45 ) ), Offset = 1 },
			},
		};
		_gradientCache[ color ] = created;
		return created;
	}

	private static uint WithAlpha( uint argb, uint alpha ) => ( argb & 0x00FFFFFF ) | ( alpha << 24 );

	private static uint Darken( uint argb, double amount ) => Mix( argb, 0xFF000000, amount );

	private static uint Lighten( uint argb, double amount ) => Mix( argb, 0xFFFFFFFF, amount );

	private static uint Mix( uint a, uint b, double t )
	{
		uint Channel( int shift ) => (uint)Math.Round( ( ( a >> shift ) & 0xFF ) * ( 1 - t ) + ( ( b >> shift ) & 0xFF ) * t ) << shift;
		return ( a & 0xFF000000 ) | Channel( 16 ) | Channel( 8 ) | Channel( 0 );
	}
}
