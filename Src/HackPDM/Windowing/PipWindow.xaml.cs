using System;

using HackPDM.Infrastructure;

using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace HackPDM.Windowing;

/// <summary>Compact always-on-top Picture-in-Picture window for the file manager's image preview.</summary>
public sealed partial class PipWindow : Window
{
	public event EventHandler? ReturnRequested;

	public PipWindow()
	{
		InitializeComponent();
		ConfigureWindow();
	}

	private void ConfigureWindow()
	{
		X11WindowInterop.KeepRenderChildInSync( this );
		bool compactOverlay = false;
#if WINDOWS
		if( this.SetWindowType( AppWindowPresenterKind.CompactOverlay ) )
		{
			compactOverlay = true;
			ExtendsContentIntoTitleBar = true;
			PipTitleBar.Visibility = Visibility.Visible;
			SetTitleBar( PipTitleBar );
		}
#endif
		try
		{
			WindowStateTracker.TrackWindow( this, WindowHelper.Presets.PipWindow );
			WindowPreset preset = WindowHelper.Preset( WindowHelper.Presets.PipWindow );
			WindowHelper.ApplyPreset( this, preset with
			{
				Title = string.IsNullOrWhiteSpace( Title ) ? preset.Title : Title,
				Kind = compactOverlay ? AppWindowPresenterKind.CompactOverlay : AppWindowPresenterKind.Overlapped,
				IsMaximized = false,
			} );
		}
		catch { }

		if( !compactOverlay )
		{
			try
			{
				if( AppWindow?.Presenter?.Kind != AppWindowPresenterKind.Overlapped )
					this.SetWindowType( AppWindowPresenterKind.Overlapped );
				if( AppWindow?.Presenter is OverlappedPresenter presenter )
				{
					presenter.IsAlwaysOnTop = true;
					presenter.IsMaximizable = false;
					presenter.IsMinimizable = false;
				}
			}
			catch { }
		}
		WindowHelper.ApplyAppIcon( this );
		AppComposition.Theme.Attach( this );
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
		=> ReturnRequested?.Invoke( this, EventArgs.Empty );
}
