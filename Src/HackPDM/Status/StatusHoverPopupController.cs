using System;
using System.Collections.Generic;

using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.Infrastructure;
using HackPDM.Windowing;

using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

using Windows.Foundation;

namespace HackPDM.Status;

/// <summary>
/// Manages the minimal-status hover popup card, theme brush painting, message list diffing,
/// and close timer for <see cref="StatusDialogView"/>.
/// </summary>
internal sealed class StatusHoverPopupController(
	StatusDialogViewModel viewModel,
	Grid statusRootGrid,
	Popup statusHoverPopup,
	Border infoPill,
	Border warningsPill,
	Border errorsPill,
	Func<bool> isMinimal,
	Func<bool> isDocked,
	Func<XamlRoot?> getXamlRoot,
	Func<double> getActualWidth,
	Func<DispatcherQueue?> getDispatcherQueue )
{
	private static readonly SolidColorBrush NoBrush = new();

	private DispatcherQueueTimer? _hoverCloseTimer;
	private StatusMessage? _activeHoverKind;
	private Border? _hoverCard;
	private FontIcon? _hoverIcon;
	private TextBlock? _hoverTitle;
	private TextBlock? _hoverOpenLink;
	private ItemsControl? _hoverItems;
	private TextBlock? _hoverEmptyText;
	private TextBlock? _hoverOverflowText;
	private TextBlock? _hoverHintText;
	private readonly RangeObservableCollection<BasicStatusMessage> _hoverMessages = [];
	private readonly List<BasicStatusMessage> _hoverScratch = new( 8 );

	public StatusMessage? ActiveHoverKind => _activeHoverKind;

	public static (string Accent, string Container, string OnContainer) Roles( StatusMessage kind ) => kind switch
	{
		StatusMessage.ERROR => ("ErrorBrush", "ErrorContainerBrush", "OnErrorContainerBrush"),
		StatusMessage.INFO => ("PrimaryBrush", "SecondaryContainerBrush", "OnSecondaryContainerBrush"),
		_ => ("TertiaryBrush", "TertiaryContainerBrush", "OnTertiaryContainerBrush"),
	};

	public static Brush Theme( string key ) => ThemeResources.TryGetBrush<Brush>( key ) ?? NoBrush;

	public bool IsCurrentlyOpen => isDocked() ? _hoverCard?.Parent is not null : statusHoverPopup.IsOpen;

	public void RefreshActiveKindIfOpen( string? propertyName )
	{
		if( !isMinimal() || _activeHoverKind is not { } kind || !IsCurrentlyOpen )
			return;

		if( ( kind == StatusMessage.WARNING && propertyName == nameof( StatusDialogViewModel.WarningCount ) )
			|| ( kind == StatusMessage.ERROR && propertyName == nameof( StatusDialogViewModel.ErrorCount ) )
			|| ( kind == StatusMessage.INFO && propertyName == nameof( StatusDialogViewModel.InfoCount ) ) )
		{
			Border pill = kind switch
			{
				StatusMessage.ERROR => errorsPill,
				StatusMessage.INFO => infoPill,
				_ => warningsPill,
			};
			Show( kind, pill );
		}
	}

	public void Show( StatusMessage kind, Border anchorPill )
	{
		if( !isMinimal() || getXamlRoot() is not { } xamlRoot )
			return;
		CancelCloseTimer();
		bool alreadyOpenSameKind = _activeHoverKind == kind && IsCurrentlyOpen;
		_activeHoverKind = kind;

		Border card = EnsureHoverCard();
		var (source, glyph, titlePrefix, emptyMessage) = kind switch
		{
			StatusMessage.ERROR => ( viewModel.OErrorsOnly, "\uEA39", "Errors", "No errors recorded." ),
			StatusMessage.INFO => ( viewModel.OInfo, "\uE946", "Info", "No info messages recorded." ),
			_ => ( viewModel.OWarnings, "\uE7BA", "Warnings", "No warnings recorded." ),
		};
		Brush accentBrush = Theme( Roles( kind ).Accent );

		const int maxShown = 8;
		int take = Math.Min( source.Count, maxShown );
		if( HasHoverMessagesChanged( source, take ) )
		{
			_hoverScratch.Clear();
			for( int i = 0; i < take; i++ )
				_hoverScratch.Add( source[ i ] );
			_hoverMessages.ReplaceAll( _hoverScratch );
		}

		if( !alreadyOpenSameKind )
		{
			_hoverIcon!.Glyph = glyph;
			_hoverIcon.Foreground = accentBrush;
			card.BorderBrush = accentBrush;
			_hoverEmptyText!.Text = emptyMessage;
		}
		_hoverTitle!.Text = $"{titlePrefix} ({source.Count})";

		Visibility itemsVis = take > 0 ? Visibility.Visible : Visibility.Collapsed;
		if( _hoverItems!.Visibility != itemsVis )
			_hoverItems.Visibility = itemsVis;

		Visibility emptyVis = take == 0 ? Visibility.Visible : Visibility.Collapsed;
		if( _hoverEmptyText!.Visibility != emptyVis )
			_hoverEmptyText.Visibility = emptyVis;

		int hidden = source.Count - take;
		_hoverOverflowText!.Text = hidden > 0 ? $"+{hidden} more in full Status Log…" : string.Empty;
		Visibility overflowVis = hidden > 0 ? Visibility.Visible : Visibility.Collapsed;
		if( _hoverOverflowText.Visibility != overflowVis )
			_hoverOverflowText.Visibility = overflowVis;

		if( alreadyOpenSameKind )
			return;

		statusHoverPopup.IsOpen = false;
		if( isDocked() && HackApp.HomePage is { } home )
		{
			statusHoverPopup.Child = null;
			card.Measure( new Size( 440, 340 ) );
			double cardH = Math.Clamp( card.DesiredSize.Height, 110, 340 );
			home.ShowOverlay( card, anchorPill, 440, cardH );
			return;
		}

		HackApp.HomePage?.HideOverlay( card );
		if( !ReferenceEquals( statusHoverPopup.Child, card ) )
			statusHoverPopup.Child = card;

		statusHoverPopup.XamlRoot = xamlRoot;
#if WINDOWS
		statusHoverPopup.ShouldConstrainToRootBounds = false;
#endif
		card.Measure( new Size( 440, 340 ) );
		double popupW = 440;
		double popupH = Math.Clamp( card.DesiredSize.Height, 110, 340 );

		Point pillInGrid = anchorPill.TransformToVisual( statusRootGrid ).TransformPoint( new Point( 0, 0 ) );
		Point pillInWindow = xamlRoot.Content is UIElement rootContent
			? anchorPill.TransformToVisual( rootContent ).TransformPoint( new Point( 0, 0 ) )
			: pillInGrid;

		double rootW = xamlRoot.Size.Width > 0 ? xamlRoot.Size.Width : getActualWidth();
		double xOffset = Math.Clamp( pillInGrid.X, 8, Math.Max( 8, rootW - popupW - 24 ) );
		double yOffset = pillInWindow.Y >= popupH + 14
			? pillInGrid.Y - popupH - 6
			: pillInGrid.Y + anchorPill.ActualHeight + 6;

		statusHoverPopup.HorizontalOffset = xOffset;
		statusHoverPopup.VerticalOffset = yOffset;
		statusHoverPopup.IsOpen = true;
	}

	public void ScheduleClose()
	{
		if( getDispatcherQueue() is not { } dq )
		{
			Hide();
			return;
		}
		if( _hoverCloseTimer is null )
		{
			DispatcherQueueTimer timer = dq.CreateTimer();
			timer.Interval = TimeSpan.FromMilliseconds( 240 );
			timer.IsRepeating = false;
			timer.Tick += ( _, _ ) => Hide();
			_hoverCloseTimer = timer;
		}
		_hoverCloseTimer.Stop();
		_hoverCloseTimer.Start();
	}

	public void CancelCloseTimer() => _hoverCloseTimer?.Stop();

	public void Hide()
	{
		CancelCloseTimer();
		_activeHoverKind = null;
		statusHoverPopup.IsOpen = false;
		statusHoverPopup.Child = null;
		HackApp.HomePage?.HideOverlay( _hoverCard );
	}

	public void RefreshBrushes()
	{
		if( _hoverCard is null )
			return;
		_hoverCard.Background = Theme( "HackSurfaceContainerHighBrush" );
		if( _hoverOpenLink is not null )
			_hoverOpenLink.Foreground = Theme( "PrimaryBrush" );
		Brush secondary = Theme( "OnSurfaceVariantBrush" );
		if( _hoverEmptyText is not null )
			_hoverEmptyText.Foreground = secondary;
		if( _hoverOverflowText is not null )
			_hoverOverflowText.Foreground = secondary;
		if( _hoverHintText is not null )
			_hoverHintText.Foreground = Theme( "OutlineBrush" );
		if( _activeHoverKind is { } kind && _hoverIcon is not null )
		{
			Brush accent = Theme( Roles( kind ).Accent );
			_hoverIcon.Foreground = accent;
			_hoverCard.BorderBrush = accent;
		}
	}

	private Border EnsureHoverCard()
	{
		if( _hoverCard is not null )
			return _hoverCard;

		_hoverIcon = new FontIcon { FontSize = 14 };
		_hoverTitle = new TextBlock { FontSize = 13, FontWeight = FontWeights.SemiBold };
		StackPanel titleStack = new() { VerticalAlignment = VerticalAlignment.Center, Orientation = Orientation.Horizontal, Spacing = 6 };
		titleStack.Children.Add( _hoverIcon );
		titleStack.Children.Add( _hoverTitle );

		_hoverOpenLink = new TextBlock
		{
			VerticalAlignment = VerticalAlignment.Center,
			FontSize = 11,
			Text = "Open Full Status →",
		};

		Grid headerGrid = new() { ColumnSpacing = 8 };
		headerGrid.ColumnDefinitions.Add( new ColumnDefinition { Width = new GridLength( 1, GridUnitType.Star ) } );
		headerGrid.ColumnDefinitions.Add( new ColumnDefinition { Width = GridLength.Auto } );
		titleStack.SetGrid( 0, 0 );
		_hoverOpenLink.SetGrid( 0, 1 );
		headerGrid.Children.Add( titleStack );
		headerGrid.Children.Add( _hoverOpenLink );

		_hoverItems = new ItemsControl
		{
			ItemsSource = _hoverMessages,
			ItemTemplate = statusRootGrid.Resources.TryGetValue( "HoverPopupItemTemplate", out object? template ) ? template as DataTemplate : null,
		};
		_hoverEmptyText = new TextBlock { FontSize = 12, Visibility = Visibility.Collapsed };
		_hoverOverflowText = new TextBlock { FontSize = 11, Visibility = Visibility.Collapsed };
		_hoverHintText = new TextBlock { FontSize = 11, Text = "Click this popup to open the full Status Dialog." };

		StackPanel rootStack = new() { Spacing = 8 };
		rootStack.Children.Add( headerGrid );
		rootStack.Children.Add( new ScrollViewer { MaxHeight = 220, Content = _hoverItems } );
		rootStack.Children.Add( _hoverEmptyText );
		rootStack.Children.Add( _hoverOverflowText );
		rootStack.Children.Add( _hoverHintText );

		_hoverCard = new Border
		{
			Width = 440,
			Padding = new Thickness( 16, 12, 16, 12 ),
			BorderThickness = new Thickness( 1 ),
			CornerRadius = new CornerRadius( 12 ),
			Child = rootStack,
		};
		_hoverCard.PointerEntered += ( _, _ ) => CancelCloseTimer();
		_hoverCard.PointerExited += ( _, _ ) => ScheduleClose();
		_hoverCard.PointerPressed += OpenFullFromPointer;
		RefreshBrushes();
		return _hoverCard;
	}

	private void OpenFullFromPointer( object sender, PointerRoutedEventArgs e )
	{
		e.Handled = true;
		Hide();
		AppComposition.Dialogs.ShowFullStatusWindow();
	}

	private bool HasHoverMessagesChanged( ObservableRingBuffer<BasicStatusMessage> source, int take )
	{
		if( _hoverMessages.Count != take )
			return true;
		for( int i = 0; i < take; i++ )
		{
			if( !ReferenceEquals( _hoverMessages[ i ], source[ i ] ) )
				return true;
		}
		return false;
	}
}
