using System;

using HackPDM.Infrastructure;

using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

using Windows.ApplicationModel.DataTransfer;

namespace HackPDM.Windowing;

/// <summary>Compact always-on-top Picture-in-Picture window for the file manager's image preview.</summary>
public sealed partial class PipWindow : Window, IUiLockableWindow
{
	private bool _isUiLocked;
	private WindowPreset? _startupPreset;

	public event EventHandler? ReturnRequested;

	public PipWindow()
	{
		this.InitializeComponent();
		this.ConfigureWindow();
	}

	private void ConfigureWindow()
	{
		X11WindowInterop.KeepRenderChildInSync( this );
		bool compactOverlay = false;
#if WINDOWS
		if( this.SetWindowType( AppWindowPresenterKind.CompactOverlay ) ) {
			compactOverlay = true;
			this.ExtendsContentIntoTitleBar = true;
			this.PipTitleBar.Visibility = Visibility.Visible;
			this.SetTitleBar( this.PipTitleBar );
		}
#endif
		try {
			WindowStateTracker.TrackWindow( this, WindowHelper.Presets.PipWindow );
			WindowPreset preset = WindowHelper.Preset( WindowHelper.Presets.PipWindow );
			WindowPreset effective = preset with
			{
				Title = string.IsNullOrWhiteSpace( this.Title ) ? preset.Title : this.Title,
				Kind = compactOverlay ? AppWindowPresenterKind.CompactOverlay : AppWindowPresenterKind.Overlapped,
				IsMaximized = false,
			};
			this._startupPreset = effective;
			WindowHelper.ApplyPreset( this, effective );
		} catch { }

		if( !compactOverlay ) {
			try {
				if( this.AppWindow?.Presenter?.Kind != AppWindowPresenterKind.Overlapped )
					this.SetWindowType( AppWindowPresenterKind.Overlapped );
				if( this.AppWindow?.Presenter is OverlappedPresenter presenter ) {
					presenter.IsAlwaysOnTop = true;
					presenter.IsMaximizable = false;
					presenter.IsMinimizable = false;
				}
			} catch { }
		}
		WindowHelper.ApplyAppIcon( this );
		AppComposition.Theme.Attach( this );
		UiLockCoordinator.TrackWindow( this, WindowHelper.Presets.PipWindow );
		Automation.AutomationWindows.Track( this );
		this.Activated += this.OnFirstActivated;
	}

	private void OnFirstActivated( object sender, WindowActivatedEventArgs args )
	{
		this.Activated -= this.OnFirstActivated;
		if( this._startupPreset is { } preset ) {
			this._startupPreset = null;
			WindowHelper.FinishActivation( this, preset );
		}
	}

	public void SetUiLocked( bool isLocked, string? activeOperation )
	{
		_isUiLocked = isLocked;
		PipContentRoot.IsHitTestVisible = !isLocked;
		ExitPipButton.IsEnabled = !isLocked;
		ExitPipButton.IsHitTestVisible = !isLocked;
		PipLockOverlay.Visibility = isLocked.ToVisibility();
		ToolTipService.SetToolTip( PipLockOverlay, isLocked ? UiLockRules.FormatLockTooltip( activeOperation ) : null );
	}

	public void SetPreview( ImageSource? source, string? statusText = null, string? title = null )
	{
		if( !string.IsNullOrWhiteSpace( title ) )
			Title = title;
		bool hasImage = source is not null;
		PipImage.Source = source;
		PipImage.Visibility = hasImage.ToVisibility();
		PipEmptyText.Visibility = ( !hasImage ).ToVisibility();
		PipEmptyText.Text = string.IsNullOrWhiteSpace( statusText ) ? "No preview available" : statusText;
	}

	private void OnExitPipClicked( object sender, RoutedEventArgs e )
	{
		if( _isUiLocked )
			return;
		ReturnRequested?.Invoke( this, EventArgs.Empty );
	}

	private void OnLockOverlayPointer( object sender, PointerRoutedEventArgs e ) => e.Handled = true;
	private void OnLockOverlayTapped( object sender, TappedRoutedEventArgs e ) => e.Handled = true;
	private void OnLockOverlayDoubleTapped( object sender, DoubleTappedRoutedEventArgs e ) => e.Handled = true;
	private void OnLockOverlayRightTapped( object sender, RightTappedRoutedEventArgs e ) => e.Handled = true;
	private void OnLockOverlayHolding( object sender, HoldingRoutedEventArgs e ) => e.Handled = true;
	private void OnLockOverlayContextRequested( UIElement sender, ContextRequestedEventArgs e ) => e.Handled = true;

	private void OnLockOverlayDrag( object sender, DragEventArgs e )
	{
		e.AcceptedOperation = DataPackageOperation.None;
		e.Handled = true;
	}

	private void OnPipPreviewKey( object sender, KeyRoutedEventArgs e )
	{
		if( this._isUiLocked )
			e.Handled = true;
	}

	private void OnPipContextRequested( UIElement sender, ContextRequestedEventArgs e )
	{
		if( this._isUiLocked )
			e.Handled = true;
	}

	private void OnPipGettingFocus( UIElement sender, GettingFocusEventArgs e )
	{
		if( this._isUiLocked )
			e.TryCancel();
	}
}