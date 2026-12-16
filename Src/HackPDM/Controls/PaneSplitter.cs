using System;

using HackPDM.Infrastructure;

using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

using Windows.Foundation;
using Windows.UI;

namespace HackPDM.Controls;

/// <summary>Cross-platform vertical or horizontal pane splitter.</summary>
public sealed partial class PaneSplitter : UserControl
{
	private const double HitThickness = 8;
	private const double GripThickness = 2;

	public static readonly DependencyProperty OrientationProperty = DependencyProperty.Register(
		nameof( Orientation ), typeof( Orientation ), typeof( PaneSplitter ),
		new PropertyMetadata( Orientation.Vertical, static ( d, _ ) => ( (PaneSplitter)d ).ApplyOrientation() ) );

	private static readonly SolidColorBrush IdleThumbBrush = new( Color.FromArgb( 110, 140, 140, 140 ) );
	private static readonly SolidColorBrush HoverThumbBrush = new( Color.FromArgb( 200, 180, 180, 180 ) );
	private static readonly SolidColorBrush HitSurfaceBrush = new( Color.FromArgb( 1, 0, 0, 0 ) );

	private readonly Border _gripBar;
	private bool _dragging;
	private bool _hovered;
	private Point _lastPoint;

	public Orientation Orientation
	{
		get => (Orientation)GetValue( OrientationProperty );
		set => SetValue( OrientationProperty, value );
	}

	public event Action<double>? DragDelta;
	public event Action? DragCompleted;

	public PaneSplitter()
	{
		_gripBar = new Border
		{
			CornerRadius = new( GripThickness ),
			Background = IdleThumbBrush,
			HorizontalAlignment = HorizontalAlignment.Center,
			VerticalAlignment = VerticalAlignment.Center,
			IsHitTestVisible = false,
		};

		Grid root = new() { Background = HitSurfaceBrush };
		root.Children.Add( _gripBar );
		Content = root;
		HorizontalAlignment = HorizontalAlignment.Stretch;
		VerticalAlignment = VerticalAlignment.Stretch;

		ApplyOrientation();

		this.PointerEntered += ( _, _ ) => this.SetHovered( true );
		this.PointerExited += ( _, _ ) => this.SetHovered( false );
		this.PointerPressed += this.OnPointerPressed;
		this.PointerMoved += this.OnPointerMoved;
		this.PointerReleased += this.OnPointerReleased;
		this.PointerCaptureLost += this.OnPointerReleased;
		this.PointerCanceled += this.OnPointerReleased;
		this.IsEnabledChanged += this.OnIsEnabledChanged;
		this.Loaded += this.OnLoaded;
		this.Unloaded += this.OnUnloaded;
	}

	private void OnLoaded( object sender, RoutedEventArgs e )
	{
		if( this.ProtectedCursor is null ) {
			this.ApplyCursor();
		}
	}

	private void OnUnloaded( object sender, RoutedEventArgs e )
	{
		if( this._dragging ) {
			this._dragging = false;
			this.ReleasePointerCaptures();
		}
		this.DisposeCursor();
	}

	private void OnIsEnabledChanged( object sender, DependencyPropertyChangedEventArgs e )
	{
		if( IsEnabled )
			return;
		_hovered = false;
		if( _dragging )
		{
			_dragging = false;
			ReleasePointerCaptures();
		}
		UpdateVisualState();
	}

	private void SetHovered( bool hovered )
	{
		_hovered = hovered && IsEnabled;
		UpdateVisualState();
	}

	private void ApplyOrientation()
	{
		bool isVertical = this.Orientation == Orientation.Vertical;
		this.Width = isVertical ? HitThickness : double.NaN;
		this.Height = isVertical ? double.NaN : HitThickness;
		this._gripBar.Width = isVertical ? GripThickness : 32;
		this._gripBar.Height = isVertical ? 32 : GripThickness;
		this.ApplyCursor();
		this.UpdateVisualState();
	}

	private void ApplyCursor()
	{
		bool isVertical = this.Orientation == Orientation.Vertical;
		try {
			InputCursor? previous = this.ProtectedCursor;
			this.ProtectedCursor = InputSystemCursor.Create(
				isVertical ? InputSystemCursorShape.SizeWestEast : InputSystemCursorShape.SizeNorthSouth );
			previous?.Dispose();
		} catch { }
	}

	private void DisposeCursor()
	{
		try {
			InputCursor? previous = this.ProtectedCursor;
			this.ProtectedCursor = null;
			previous?.Dispose();
		} catch { }
	}

	private void UpdateVisualState()
	{
		_gripBar.Background = _dragging || _hovered
			? ThemeResources.GetBrush( "AccentFillColorDefaultBrush", HoverThumbBrush )
			: IdleThumbBrush;
		_gripBar.Opacity = _dragging ? 1.0 : _hovered ? 0.85 : 0.45;
		double length = _dragging ? 56 : _hovered ? 46 : 32;
		if( Orientation == Orientation.Vertical )
			_gripBar.Height = length;
		else
			_gripBar.Width = length;
	}

	private void OnPointerPressed( object sender, PointerRoutedEventArgs e )
	{
		if( !IsEnabled || !e.GetCurrentPoint( this ).Properties.IsLeftButtonPressed )
			return;
		_dragging = true;
		_lastPoint = e.GetCurrentPoint( null ).Position;
		CapturePointer( e.Pointer );
		UpdateVisualState();
		e.Handled = true;
	}

	private void OnPointerMoved( object sender, PointerRoutedEventArgs e )
	{
		if( !_dragging )
			return;
		Point current = e.GetCurrentPoint( null ).Position;
		double delta = Orientation == Orientation.Vertical ? current.X - _lastPoint.X : current.Y - _lastPoint.Y;
		if( Math.Abs( delta ) >= 0.5 )
		{
			_lastPoint = current;
			DragDelta?.Invoke( delta );
		}
		e.Handled = true;
	}

	private void OnPointerReleased( object sender, PointerRoutedEventArgs e )
	{
		if( !_dragging )
			return;
		_dragging = false;
		ReleasePointerCaptures();
		UpdateVisualState();
		DragCompleted?.Invoke();
		e.Handled = true;
	}
}