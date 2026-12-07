using System;

using HackPDM.Common;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace HackPDM.Settings;

/// <summary>
/// Displays the Odoo server's registered <c>hp.type</c> extensions/categories and <c>hp.entry.name.filter</c> ignore rules.
/// </summary>
public sealed partial class OdooFileTypeManagerView : Page
{
	private WeakReference<Window>? _windowRef;

	public OdooFileTypeManagerViewModel ViewModel { get; } = new( AppComposition.Session, AppComposition.OperationLock );

	public OdooFileTypeManagerView()
	{
		InitializeComponent();
		KeyDown += OnPageKeyDown;
		Loaded += OnLoaded;
		Unloaded += OnUnloaded;
	}

	public void StoreWindowInstance( Window? window )
	{
		DetachWindowClosed();
		_windowRef = window is null ? null : new WeakReference<Window>( window );
		if( window is not null )
			window.Closed += OnHostWindowClosed;
	}

	private void OnLoaded( object sender, RoutedEventArgs e )
	{
		ViewModel.Attach();
		_ = ViewModel.LoadFromCacheAsync();
	}

	private void OnUnloaded( object sender, RoutedEventArgs e )
	{
		DetachWindowClosed();
		ViewModel.Detach();
		ViewModel.CancelPendingOperations();
	}

	private void OnHostWindowClosed( object sender, WindowEventArgs args )
	{
		DetachWindowClosed();
		ViewModel.Detach();
		ViewModel.CancelPendingOperations();
	}

	private void DetachWindowClosed()
	{
		if( _windowRef is not null && _windowRef.TryGetTarget( out Window? existing ) )
			existing.Closed -= OnHostWindowClosed;
		_windowRef = null;
	}

	private void CloseButton_Click( object sender, RoutedEventArgs e ) => CloseHostWindow();

	private void OnPageKeyDown( object sender, KeyRoutedEventArgs e )
	{
		if( e.Key == Windows.System.VirtualKey.Escape )
		{
			e.Handled = true;
			CloseHostWindow();
		}
	}

	private void CloseHostWindow()
	{
		Window? target = this.Window;
		if( target is null && _windowRef is not null )
			_windowRef.TryGetTarget( out target );
		target?.Close();
	}
}
