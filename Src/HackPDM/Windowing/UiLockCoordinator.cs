using System;
using System.Collections.Generic;

using HackPDM.Core.Configuration;
using HackPDM.Infrastructure;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace HackPDM.Windowing;

/// <summary>Implemented by windows that apply a custom non-interactive state while an operation lock is active.</summary>
internal interface IUiLockableWindow
{
	void SetUiLocked( bool isLocked, string? activeOperation );
}

/// <summary>
/// Enforces UI non-interactability on non-Status secondary windows while <see cref="AppComposition.OperationLock"/> is held,
/// leaving Status Dialog windows and modal message boxes interactive.
/// </summary>
internal static class UiLockCoordinator
{
	private const double LockedSecondaryWindowOpacity = 0.65;

	private sealed class TrackedWindow( Window window, string? presetKey )
	{
		public WeakReference<Window> Window { get; } = new( window );
		public string? PresetKey { get; } = presetKey;
		public WeakReference<UIElement>? HookedContent { get; set; }
		public bool WasLocked { get; set; }
	}

	private static readonly List<TrackedWindow> Tracked = [];
	private static OperationLockGate? _gate;

	public static void TrackWindow( Window window, string? presetKey )
	{
		WindowLockPolicy policy = UiLockRules.ClassifyWindow(
			presetKey, window.GetType().Name, GetContentPageTypeName( window ) );
		if( policy != WindowLockPolicy.LockEntireWindow )
			return;

		PruneDeadEntries();
		for( int i = 0; i < Tracked.Count; i++ ) {
			if( Tracked[ i ].Window.TryGetTarget( out Window? existing ) && ReferenceEquals( existing, window ) ) {
				ApplyCurrentState( Tracked[ i ], window );
				return;
			}
		}

		TrackedWindow entry = new( window, presetKey );
		Tracked.Add( entry );
		window.Activated += OnTrackedWindowActivated;
		window.Closed += OnTrackedWindowClosed;
		EnsureGateAttached();
		ApplyCurrentState( entry, window );
	}

	public static void RefreshWindow( Window window )
	{
		for( int i = 0; i < Tracked.Count; i++ ) {
			if( Tracked[ i ].Window.TryGetTarget( out Window? existing ) && ReferenceEquals( existing, window ) ) {
				ApplyCurrentState( Tracked[ i ], window );
				return;
			}
		}
	}

	public static void CloseOpenPopups( XamlRoot? root )
		=> CloseOpenPopups( root, exemptSubtree: null );

	public static void CloseOpenPopups( XamlRoot? root, DependencyObject? exemptSubtree )
	{
		if( root is null )
			return;
		try {
			IReadOnlyList<Popup> popups = VisualTreeHelper.GetOpenPopupsForXamlRoot( root );
			Popup[] snapshot = new Popup[ popups.Count ];
			for( int i = 0; i < popups.Count; i++ )
				snapshot[ i ] = popups[ i ];
			for( int i = 0; i < snapshot.Length; i++ ) {
				Popup popup = snapshot[ i ];
				if( exemptSubtree is not null && IsDescendantOf( popup, exemptSubtree ) )
					continue;
				if( popup.Child is ContentDialog dialog )
					dialog.Hide();
				else
					popup.IsOpen = false;
			}
		} catch { }
	}

	public static bool IsDescendantOf( DependencyObject? node, DependencyObject? ancestor )
	{
		if( node is null || ancestor is null )
			return false;
		try {
			DependencyObject? current = node;
			while( current is not null ) {
				if( ReferenceEquals( current, ancestor ) )
					return true;
				current = VisualTreeHelper.GetParent( current );
			}
		} catch { }
		return false;
	}

	private static void EnsureGateAttached()
	{
		_gate ??= new OperationLockGate( AppComposition.OperationLock, OnLockStateChanged );
		_gate.Attach();
	}

	private static void DetachGateIfUnused()
	{
		if( Tracked.Count == 0 )
			_gate?.Detach();
	}

	private static void OnLockStateChanged()
	{
		bool isLocked = AppComposition.OperationLock.IsLocked;
		string? activeOp = AppComposition.OperationLock.ActiveOperation;

		for( int i = Tracked.Count - 1; i >= 0; i-- ) {
			TrackedWindow entry = Tracked[ i ];
			if( !entry.Window.TryGetTarget( out Window? window ) ) {
				UnhookInputGuards( entry );
				Tracked.RemoveAt( i );
				continue;
			}
			ApplyToWindow( entry, window, isLocked, activeOp );
		}
		DetachGateIfUnused();
	}

	private static void OnTrackedWindowActivated( object sender, WindowActivatedEventArgs args )
	{
		if( sender is Window window )
			RefreshWindow( window );
	}

	private static void OnTrackedWindowClosed( object sender, WindowEventArgs args )
	{
		if( sender is not Window closed )
			return;
		closed.Activated -= OnTrackedWindowActivated;
		closed.Closed -= OnTrackedWindowClosed;
		for( int i = Tracked.Count - 1; i >= 0; i-- ) {
			if( !Tracked[ i ].Window.TryGetTarget( out Window? w ) || ReferenceEquals( w, closed ) ) {
				UnhookInputGuards( Tracked[ i ] );
				Tracked.RemoveAt( i );
			}
		}
		DetachGateIfUnused();
	}

	private static void PruneDeadEntries()
	{
		for( int i = Tracked.Count - 1; i >= 0; i-- ) {
			if( !Tracked[ i ].Window.TryGetTarget( out _ ) ) {
				UnhookInputGuards( Tracked[ i ] );
				Tracked.RemoveAt( i );
			}
		}
	}

	private static void ApplyCurrentState( TrackedWindow entry, Window window )
		=> ApplyToWindow( entry, window, AppComposition.OperationLock.IsLocked, AppComposition.OperationLock.ActiveOperation );

	private static void ApplyToWindow( TrackedWindow entry, Window window, bool isLocked, string? activeOperation )
	{
		try {
			WindowLockPolicy livePolicy = UiLockRules.ClassifyWindow(
				entry.PresetKey, window.GetType().Name, GetContentPageTypeName( window ) );
			if( livePolicy != WindowLockPolicy.LockEntireWindow ) {
				if( entry.WasLocked )
					ApplyLockVisuals( entry, window, isLocked: false, activeOperation: null );
				return;
			}

			ApplyLockVisuals( entry, window, isLocked, activeOperation );
		} catch { }
	}

	private static void ApplyLockVisuals( TrackedWindow entry, Window window, bool isLocked, string? activeOperation )
	{
		bool newlyLocked = isLocked && !entry.WasLocked;

		if( window is IUiLockableWindow custom ) {
			entry.WasLocked = isLocked;
			custom.SetUiLocked( isLocked, activeOperation );
			if( newlyLocked )
				CloseOpenPopups( ( window.Content as UIElement )?.XamlRoot );
			return;
		}

		if( window.Content is not UIElement content ) {
			entry.WasLocked = false;
			return;
		}

		entry.WasLocked = isLocked;
		EnsureInputGuardsHooked( entry, content );
		SetElementTreeEnabled( content, !isLocked );
		content.IsHitTestVisible = !isLocked;
		content.Opacity = isLocked ? LockedSecondaryWindowOpacity : 1.0;

		if( newlyLocked )
			CloseOpenPopups( content.XamlRoot );
	}

	private static void SetElementTreeEnabled( DependencyObject root, bool isEnabled )
	{
		if( root is Control control ) {
			control.IsEnabled = isEnabled;
			return;
		}
		int childCount = VisualTreeHelper.GetChildrenCount( root );
		for( int i = 0; i < childCount; i++ )
			SetElementTreeEnabled( VisualTreeHelper.GetChild( root, i ), isEnabled );
	}

	private static void EnsureInputGuardsHooked( TrackedWindow entry, UIElement content )
	{
		if( entry.HookedContent is { } existingRef && existingRef.TryGetTarget( out UIElement? existing ) ) {
			if( ReferenceEquals( existing, content ) )
				return;
			DetachInputGuards( existing );
		}
		content.PreviewKeyDown += OnLockedContentPreviewKey;
		content.PreviewKeyUp += OnLockedContentPreviewKey;
		content.ContextRequested += OnLockedContentContextRequested;
		content.GettingFocus += OnLockedContentGettingFocus;
		entry.HookedContent = new WeakReference<UIElement>( content );
	}

	private static void UnhookInputGuards( TrackedWindow entry )
	{
		if( entry.HookedContent is { } existingRef && existingRef.TryGetTarget( out UIElement? existing ) )
			DetachInputGuards( existing );
		entry.HookedContent = null;
	}

	private static void DetachInputGuards( UIElement content )
	{
		content.PreviewKeyDown -= OnLockedContentPreviewKey;
		content.PreviewKeyUp -= OnLockedContentPreviewKey;
		content.ContextRequested -= OnLockedContentContextRequested;
		content.GettingFocus -= OnLockedContentGettingFocus;
	}

	private static void OnLockedContentPreviewKey( object sender, KeyRoutedEventArgs e )
	{
		if( AppComposition.OperationLock.IsLocked )
			e.Handled = true;
	}

	private static void OnLockedContentContextRequested( UIElement sender, ContextRequestedEventArgs e )
	{
		if( AppComposition.OperationLock.IsLocked )
			e.Handled = true;
	}

	private static void OnLockedContentGettingFocus( UIElement sender, GettingFocusEventArgs e )
	{
		if( AppComposition.OperationLock.IsLocked )
			e.TryCancel();
	}

	private static string? GetContentPageTypeName( Window window )
	{
		try {
			return ( window.Content as Frame )?.Content?.GetType().Name ?? window.Content?.GetType().Name;
		} catch {
			return null;
		}
	}
}