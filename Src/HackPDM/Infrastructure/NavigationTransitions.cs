using System;
using System.Runtime.CompilerServices;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace HackPDM.Infrastructure;

internal enum NavigationSlideAxis
{
	None,
	Up,
	Down,
	Left,
	Right,
}

/// <summary>Smooth page entrance animation shared by top-level and tabbed navigation frames.</summary>
internal static class NavigationTransitions
{
	private static readonly TimeSpan Duration = TimeSpan.FromMilliseconds( 180 );
	private static readonly ConditionalWeakTable<UIElement, Storyboard> ActiveStories = new();

	/// <summary>Plays a subtle fade and directional slide on <paramref name="content"/> after navigation.</summary>
	public static void Play( object? content, NavigationSlideAxis direction )
	{
		if( content is not UIElement element || direction == NavigationSlideAxis.None )
			return;

#if !WINDOWS
		element.Opacity = 1.0;
		element.RenderTransform = null;
		return;
#else
		if( ActiveStories.TryGetValue( element, out Storyboard? previous ) )
			previous.Stop();

		TranslateTransform transform = new();
		element.RenderTransform = transform;
		element.Opacity = 0.0;

		ExponentialEase ease = new() { EasingMode = EasingMode.EaseOut, Exponent = 5 };
		Storyboard story = new();
		ActiveStories.AddOrUpdate( element, story );

		AddAnimation( story, ease, element, nameof( UIElement.Opacity ), 0.0, 1.0 );

		(string axis, double offset) = direction switch
		{
			NavigationSlideAxis.Up => ( nameof( TranslateTransform.Y ), 18.0 ),
			NavigationSlideAxis.Down => ( nameof( TranslateTransform.Y ), -18.0 ),
			NavigationSlideAxis.Left => ( nameof( TranslateTransform.X ), 24.0 ),
			NavigationSlideAxis.Right => ( nameof( TranslateTransform.X ), -24.0 ),
			_ => ( nameof( TranslateTransform.Y ), 0.0 ),
		};

		if( offset != 0.0 )
		{
			if( axis == nameof( TranslateTransform.Y ) )
				transform.Y = offset;
			else
				transform.X = offset;
			AddAnimation( story, ease, transform, axis, offset, 0.0 );
		}

		story.Completed += ( _, _ ) =>
		{
			if( ActiveStories.TryGetValue( element, out Storyboard? active ) && ReferenceEquals( active, story ) )
			{
				ActiveStories.Remove( element );
				element.Opacity = 1.0;
				element.RenderTransform = null;
			}
		};
		story.Begin();
#endif
	}

#if WINDOWS
	private static void AddAnimation(
		Storyboard story, EasingFunctionBase ease, DependencyObject target, string property, double from, double to )
	{
		DoubleAnimation anim = new() { From = from, To = to, Duration = new Duration( Duration ), EasingFunction = ease };
		Storyboard.SetTarget( anim, target );
		Storyboard.SetTargetProperty( anim, property );
		story.Children.Add( anim );
	}
#endif
}
