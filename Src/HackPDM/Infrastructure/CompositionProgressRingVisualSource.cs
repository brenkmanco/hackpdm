#if !WINDOWS
using System;
using System.Numerics;

using CommunityToolkit.WinUI.Lottie;

using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

using Uno.Foundation.Extensibility;

using Windows.Foundation;
using Windows.UI;

namespace HackPDM.Infrastructure;

/// <summary>
/// Replaces Uno's Lottie-backed <see cref="ProgressRing"/> provider with a pure Composition vector visual.
/// Avoids the <see cref="NotImplementedException"/> thrown on every <see cref="ProgressRing"/> load when
/// Uno's <see cref="AnimatedVisualPlayer"/> probes <c>LottieVisualSourceBase.TryCreateAnimatedVisual</c>.
/// </summary>
internal sealed class CompositionProgressRingVisualSourceProvider : ILottieVisualSourceProvider
{
	private static readonly CompositionProgressRingVisualSourceProvider Instance = new();

	public static void Install()
		=> ApiExtensibility.Register( typeof( ILottieVisualSourceProvider ), static _ => Instance );

	public IAnimatedVisualSource CreateFromLottieAsset( Uri sourceFile )
		=> new CompositionProgressRingVisualSource( sourceFile );

	public IThemableAnimatedVisualSource CreateThemableFromLottieAsset( Uri sourceFile )
		=> new CompositionProgressRingVisualSource( sourceFile );

	public bool TryCreateThemableFromAnimatedVisualSource(
		IAnimatedVisualSource animatedVisualSource,
		out IThemableAnimatedVisualSource themableAnimatedVisualSource )
	{
		if( animatedVisualSource is IThemableAnimatedVisualSource themable )
		{
			themableAnimatedVisualSource = themable;
			return true;
		}
		themableAnimatedVisualSource = null!;
		return false;
	}
}

// Inherits LottieVisualSourceBase solely to satisfy Uno's internal IAnimatedVisualSourceWithUri
// contract (used by ProgressRing.SetAnimatedVisualPlayerSource when switching IsIndeterminate),
// while re-implementing IAnimatedVisualSource so AnimatedVisualPlayer uses the WinUI Composition
// visual path (m_useWinUIFlow = true) without ever hitting LottieVisualSourceBase's NotImplementedException.
internal sealed class CompositionProgressRingVisualSource
	: LottieVisualSourceBase, IThemableAnimatedVisualSource, IAnimatedVisualSource
{
	private static readonly Color DefaultForeground = Color.FromArgb( 255, 0, 120, 212 );
	private static readonly Color Transparent = Color.FromArgb( 0, 0, 0, 0 );

	private bool _isDeterminate;
	private Color? _foregroundColor;
	private Color? _backgroundColor;
	private RingAnimatedVisual? _activeVisual;

	public CompositionProgressRingVisualSource( Uri? sourceFile )
	{
		_isDeterminate = IsDeterminateUri( sourceFile );
		if( sourceFile is not null )
			UriSource = sourceFile;
		RegisterPropertyChangedCallback( UriSourceProperty, OnUriSourcePropertyChanged );
	}

	protected override bool IsPayloadNeedsToBeUpdated => false;

	private void OnUriSourcePropertyChanged( DependencyObject sender, DependencyProperty dp )
	{
		_isDeterminate = IsDeterminateUri( UriSource );
		_activeVisual?.SetDeterminate( _isDeterminate );
	}

	public void SetColorThemeProperty( string propertyName, Color? color )
	{
		if( string.Equals( propertyName, "Foreground", StringComparison.OrdinalIgnoreCase ) )
		{
			_foregroundColor = color;
			_activeVisual?.SetForeground( color ?? DefaultForeground );
		}
		else if( string.Equals( propertyName, "Background", StringComparison.OrdinalIgnoreCase ) )
		{
			_backgroundColor = color;
			_activeVisual?.SetBackground( color ?? Transparent );
		}
	}

	public Color? GetColorThemeProperty( string propertyName )
	{
		if( string.Equals( propertyName, "Foreground", StringComparison.OrdinalIgnoreCase ) )
			return _foregroundColor;
		if( string.Equals( propertyName, "Background", StringComparison.OrdinalIgnoreCase ) )
			return _backgroundColor;
		return null;
	}

	public new IAnimatedVisual TryCreateAnimatedVisual( Compositor compositor, out object diagnostics )
	{
		diagnostics = null!;
		RingAnimatedVisual visual = new(
			compositor,
			_isDeterminate,
			_foregroundColor ?? DefaultForeground,
			_backgroundColor ?? Transparent,
			OnVisualDisposed );
		_activeVisual = visual;
		return visual;
	}

	// Legacy Uno Lottie playback hooks (unused once TryCreateAnimatedVisual succeeds and enters
	// the WinUI Composition flow; explicitly re-implemented as no-ops so base Skottie never runs).
	void IAnimatedVisualSource.Update( AnimatedVisualPlayer player ) { }
	void IAnimatedVisualSource.Load() { }
	void IAnimatedVisualSource.Unload() { }
	void IAnimatedVisualSource.Play( double fromProgress, double toProgress, bool looped ) { }
	void IAnimatedVisualSource.Stop() { }
	void IAnimatedVisualSource.Pause() { }
	void IAnimatedVisualSource.Resume() { }
	void IAnimatedVisualSource.SetProgress( double progress ) { }
	Size IAnimatedVisualSource.Measure( Size availableSize ) => availableSize;

	private void OnVisualDisposed( RingAnimatedVisual visual )
	{
		if( ReferenceEquals( _activeVisual, visual ) )
			_activeVisual = null;
	}

	private static bool IsDeterminateUri( Uri? uri )
	{
		if( uri is null )
			return false;
		if( Uno.UI.FeatureConfiguration.ProgressRing.DeterminateProgressRingAsset is { } detUri
			&& Uri.Equals( uri, detUri ) )
			return true;
		return uri.OriginalString.Contains( "Determinate", StringComparison.OrdinalIgnoreCase );
	}

	private sealed class RingAnimatedVisual : IAnimatedVisual
	{
		private const float CanvasSize = 32f;
		private const float Center = 16f;
		private const float Radius = 13f;
		private const float StrokeWidth = 3f;
		private static readonly TimeSpan CycleDuration = TimeSpan.FromMilliseconds( 1600 );

		private readonly Action<RingAnimatedVisual> _onDispose;
		private readonly ContainerVisual _root;
		private readonly ShapeVisual _indeterminateVisual;
		private readonly ShapeVisual _determinateVisual;
		private readonly CompositionColorBrush _foregroundBrush;
		private readonly CompositionColorBrush _backgroundBrush;

		public RingAnimatedVisual(
			Compositor compositor,
			bool isDeterminate,
			Color foreground,
			Color background,
			Action<RingAnimatedVisual> onDispose )
		{
			_onDispose = onDispose;
			_root = compositor.CreateContainerVisual();
			_root.Size = new Vector2( CanvasSize, CanvasSize );

			_foregroundBrush = compositor.CreateColorBrush( foreground );
			_backgroundBrush = compositor.CreateColorBrush( background );

			ExpressionAnimation rootProgress = compositor.CreateExpressionAnimation( "_.Progress" );
			rootProgress.SetReferenceParameter( "_", _root );

			ShapeVisual trackVisual = CreateTrackVisual( compositor, _backgroundBrush );
			_indeterminateVisual = CreateIndeterminateVisual( compositor, _foregroundBrush, rootProgress );
			_determinateVisual = CreateDeterminateVisual( compositor, _foregroundBrush, rootProgress );

			_root.Children.InsertAtTop( trackVisual );
			_root.Children.InsertAtTop( _indeterminateVisual );
			_root.Children.InsertAtTop( _determinateVisual );

			SetDeterminate( isDeterminate );
		}

		public Visual RootVisual => _root;
		public Vector2 Size => new( CanvasSize, CanvasSize );
		public TimeSpan Duration => CycleDuration;

		public void SetDeterminate( bool isDeterminate )
		{
			_indeterminateVisual.IsVisible = !isDeterminate;
			_determinateVisual.IsVisible = isDeterminate;
		}

		public void SetForeground( Color color ) => _foregroundBrush.Color = color;
		public void SetBackground( Color color ) => _backgroundBrush.Color = color;

		public void Dispose()
		{
			_onDispose( this );
			_root.Dispose();
		}

		private static ShapeVisual CreateTrackVisual( Compositor compositor, CompositionColorBrush brush )
		{
			CompositionEllipseGeometry geom = CreateRingGeometry( compositor );
			CompositionSpriteShape shape = CreateRingShape( compositor, geom, brush );

			ShapeVisual visual = compositor.CreateShapeVisual();
			visual.Size = new Vector2( CanvasSize, CanvasSize );
			visual.Shapes.Add( shape );
			return visual;
		}

		private static ShapeVisual CreateIndeterminateVisual(
			Compositor compositor,
			CompositionColorBrush brush,
			ExpressionAnimation rootProgress )
		{
			CompositionEllipseGeometry geom = CreateRingGeometry( compositor );
			CompositionSpriteShape shape = CreateRingShape( compositor, geom, brush );
			shape.CenterPoint = new Vector2( Center, Center );

			LinearEasingFunction linear = compositor.CreateLinearEasingFunction();
			CubicBezierEasingFunction ease = compositor.CreateCubicBezierEasingFunction(
				new Vector2( 0.4f, 0.0f ),
				new Vector2( 0.2f, 1.0f ) );

			// Seamless 2-turn loop: at t=1, start = 414 + 0.60*360 = 630 == -90 (mod 360),
			// end = 414 + 0.75*360 = 684 == -36 == -90 + 0.15*360 (mod 360).
			ScalarKeyFrameAnimation rotation = compositor.CreateScalarKeyFrameAnimation();
			rotation.Duration = CycleDuration;
			rotation.InsertKeyFrame( 0.0f, -90f, linear );
			rotation.InsertKeyFrame( 1.0f, 414f, linear );
			StartProgressBoundAnimation( shape, nameof( CompositionShape.RotationAngleInDegrees ), rotation, rootProgress );

			ScalarKeyFrameAnimation trimStart = compositor.CreateScalarKeyFrameAnimation();
			trimStart.Duration = CycleDuration;
			trimStart.InsertKeyFrame( 0.0f, 0.0f, linear );
			trimStart.InsertKeyFrame( 0.5f, 0.0f, linear );
			trimStart.InsertKeyFrame( 1.0f, 0.60f, ease );
			StartProgressBoundAnimation( geom, nameof( CompositionGeometry.TrimStart ), trimStart, rootProgress );

			ScalarKeyFrameAnimation trimEnd = compositor.CreateScalarKeyFrameAnimation();
			trimEnd.Duration = CycleDuration;
			trimEnd.InsertKeyFrame( 0.0f, 0.15f, linear );
			trimEnd.InsertKeyFrame( 0.5f, 0.75f, ease );
			trimEnd.InsertKeyFrame( 1.0f, 0.75f, linear );
			StartProgressBoundAnimation( geom, nameof( CompositionGeometry.TrimEnd ), trimEnd, rootProgress );

			ShapeVisual visual = compositor.CreateShapeVisual();
			visual.Size = new Vector2( CanvasSize, CanvasSize );
			visual.Shapes.Add( shape );
			return visual;
		}

		private static ShapeVisual CreateDeterminateVisual(
			Compositor compositor,
			CompositionColorBrush brush,
			ExpressionAnimation rootProgress )
		{
			CompositionEllipseGeometry geom = CreateRingGeometry( compositor );
			CompositionSpriteShape shape = CreateRingShape( compositor, geom, brush );
			shape.CenterPoint = new Vector2( Center, Center );
			shape.RotationAngleInDegrees = -90f;

			LinearEasingFunction linear = compositor.CreateLinearEasingFunction();

			ScalarKeyFrameAnimation trimEnd = compositor.CreateScalarKeyFrameAnimation();
			trimEnd.Duration = CycleDuration;
			trimEnd.InsertKeyFrame( 0.0f, 0.0001f, linear );
			trimEnd.InsertKeyFrame( 1.0f, 1.0f, linear );
			StartProgressBoundAnimation( geom, nameof( CompositionGeometry.TrimEnd ), trimEnd, rootProgress );

			ShapeVisual visual = compositor.CreateShapeVisual();
			visual.Size = new Vector2( CanvasSize, CanvasSize );
			visual.Shapes.Add( shape );

			ScalarKeyFrameAnimation opacity = compositor.CreateScalarKeyFrameAnimation();
			opacity.Duration = CycleDuration;
			opacity.InsertKeyFrame( 0.0f, 0.0f, linear );
			opacity.InsertKeyFrame( 0.001f, 1.0f, linear );
			opacity.InsertKeyFrame( 1.0f, 1.0f, linear );
			StartProgressBoundAnimation( visual, nameof( Visual.Opacity ), opacity, rootProgress );

			return visual;
		}

		private static CompositionEllipseGeometry CreateRingGeometry( Compositor compositor )
		{
			CompositionEllipseGeometry geom = compositor.CreateEllipseGeometry();
			geom.Center = new Vector2( Center, Center );
			geom.Radius = new Vector2( Radius, Radius );
			return geom;
		}

		private static CompositionSpriteShape CreateRingShape(
			Compositor compositor,
			CompositionEllipseGeometry geometry,
			CompositionColorBrush brush )
		{
			CompositionSpriteShape shape = compositor.CreateSpriteShape( geometry );
			shape.StrokeBrush = brush;
			shape.StrokeThickness = StrokeWidth;
			shape.StrokeStartCap = CompositionStrokeCap.Round;
			shape.StrokeEndCap = CompositionStrokeCap.Round;
			return shape;
		}

		private static void StartProgressBoundAnimation(
			CompositionObject target,
			string propertyName,
			CompositionAnimation animation,
			ExpressionAnimation progressExpression )
		{
			target.StartAnimation( propertyName, animation );
			if( target.TryGetAnimationController( propertyName ) is { } controller )
			{
				controller.Pause();
				controller.StartAnimation( "Progress", progressExpression );
			}
		}
	}
}
#endif
