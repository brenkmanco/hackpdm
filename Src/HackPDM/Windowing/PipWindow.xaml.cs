using System;

using HackPDM.Core.Configuration;
using HackPDM.Infrastructure;

using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

using Windows.ApplicationModel.DataTransfer;

namespace HackPDM.Windowing;

/// <summary>Resizable always-on-top Picture-in-Picture window for the file manager's image preview.</summary>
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
		try {
			WindowStateTracker.TrackWindow( this, WindowHelper.Presets.PipWindow );
			WindowPreset preset = WindowHelper.Preset( WindowHelper.Presets.PipWindow );
			WindowPreset effective = preset with
			{
				Title = string.IsNullOrWhiteSpace( this.Title ) ? preset.Title : this.Title,
				Kind = AppWindowPresenterKind.Overlapped,
				IsMaximized = false,
			};
			this._startupPreset = effective;
			WindowHelper.ApplyPreset( this, effective );
		} catch( Exception ex ) {
			HackLogger.Debug( nameof( PipWindow ), $"Failed to apply PiP preset: {ex.Message}" );
		}

		this.ApplyPipPresenter();
		WindowHelper.ApplyAppIcon( this );
		AppComposition.Theme.Attach( this );
		UiLockCoordinator.TrackWindow( this, WindowHelper.Presets.PipWindow );
		Automation.AutomationWindows.Track( this );
		this.Activated += this.OnFirstActivated;
	}

	private void ApplyPipPresenter()
	{
		if( this.AppWindow is not { } appWindow ) {
			return;
		}
		if( appWindow.Presenter?.Kind != AppWindowPresenterKind.Overlapped ) {
			this.SetWindowType( AppWindowPresenterKind.Overlapped );
		}
		if( appWindow.Presenter is not OverlappedPresenter presenter ) {
			return;
		}

		PipPresenterSpec policy = WindowPresetRules.PipPresenterPolicy;
		TryApplyPresenterFlag( nameof( presenter.SetBorderAndTitleBar ), () => {
			if( presenter.HasBorder != policy.HasBorder || presenter.HasTitleBar != policy.HasTitleBar ) {
				presenter.SetBorderAndTitleBar( policy.HasBorder, policy.HasTitleBar );
			}
		} );
		TryApplyPresenterFlag( nameof( presenter.IsResizable ), () => presenter.IsResizable = policy.IsResizable );
		TryApplyPresenterFlag( nameof( presenter.IsAlwaysOnTop ), () => presenter.IsAlwaysOnTop = policy.IsAlwaysOnTop );
		TryApplyPresenterFlag( nameof( presenter.IsMaximizable ), () => presenter.IsMaximizable = policy.IsMaximizable );
		TryApplyPresenterFlag( nameof( presenter.IsMinimizable ), () => presenter.IsMinimizable = policy.IsMinimizable );
	}

	private static void TryApplyPresenterFlag( string settingName, Action apply )
	{
		try {
			apply();
		} catch( Exception ex ) {
			HackLogger.Debug( nameof( PipWindow ), $"Could not apply PiP presenter setting {settingName}: {ex.Message}" );
		}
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