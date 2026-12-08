using System;
using System.ComponentModel;
using System.Threading;

using HackPDM.Core.Configuration;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.Infrastructure;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace HackPDM.Login;

public sealed partial class ProfileManagerView : Page
{
	public static readonly DependencyProperty IsStatusTableLoadedProperty = DependencyProperty.Register(
		nameof( IsStatusTableLoaded ), typeof( bool ), typeof( ProfileManagerView ), new PropertyMetadata( false ) );

	private static readonly SolidColorBrush NoBrush = new();

	private CancellationTokenSource? _loadCts;

	public ProfileManagerViewModel ViewModel { get; } = AppComposition.CreateProfileManager();

	public bool IsStatusTableLoaded
	{
		get => (bool)GetValue( IsStatusTableLoadedProperty );
		private set => SetValue( IsStatusTableLoadedProperty, value );
	}

	public ProfileManagerView()
	{
		InitializeComponent();
		Loaded += OnLoaded;
		Unloaded += OnUnloaded;
	}

	private async void OnLoaded( object sender, RoutedEventArgs e )
	{
		ViewModel.PropertyChanged -= ViewModel_PropertyChanged;
		ViewModel.PropertyChanged += ViewModel_PropertyChanged;
		AppComposition.Theme.ThemeChanged -= UpdateBannerLook;
		AppComposition.Theme.ThemeChanged += UpdateBannerLook;

		CancellationToken token = CtsHelper.Replace( ref _loadCts ).Token;
		try
		{
			await UiDispatcher.YieldSliceAsync( token );
			if( !IsLoaded || token.IsCancellationRequested )
				return;
			ViewModel.Attach();
			ViewModel.RefreshConnectionSummary();
			UpdateBannerLook();

			await UiDispatcher.YieldSliceAsync( token );
			if( IsLoaded && !token.IsCancellationRequested )
				IsStatusTableLoaded = true;
		}
		catch( OperationCanceledException )
		{
		}
		catch( Exception ex )
		{
			HackLogger.Warn( nameof( ProfileManagerView ), $"Deferred profile manager init failed: {ex.Message}", ex );
		}
	}

	private void OnUnloaded( object sender, RoutedEventArgs e )
	{
		CtsHelper.CancelAndDispose( ref _loadCts );
		ViewModel.PropertyChanged -= ViewModel_PropertyChanged;
		AppComposition.Theme.ThemeChanged -= UpdateBannerLook;
		ViewModel.Detach();
	}

	private void ViewModel_PropertyChanged( object? sender, PropertyChangedEventArgs e )
	{
		if( e.PropertyName == nameof( ProfileManagerViewModel.BannerStatus ) )
			UpdateBannerLook();
	}

	private void UpdateBannerLook()
	{
		(string style, string onContainer, string glyph) = ViewModel.BannerStatus switch
		{
			StatusMessage.ERROR => ("HackBannerErrorStyle", "OnErrorContainerBrush", "\uEA39"),
			StatusMessage.WARNING => ("HackBannerWarningStyle", "OnTertiaryContainerBrush", "\uE7BA"),
			StatusMessage.SUCCESS => ("HackBannerInfoStyle", "OnSecondaryContainerBrush", "\uE73E"),
			_ => ("HackBannerInfoStyle", "OnSecondaryContainerBrush", "\uE946"),
		};
		if( Application.Current.Resources.TryGetValue( style, out object? s ) && s is Style bannerStyle )
			ResultBanner.Style = bannerStyle;
		Brush foreground = ThemeResources.TryGetBrush<Brush>( onContainer ) ?? NoBrush;
		BannerIcon.Glyph = glyph;
		BannerIcon.Foreground = foreground;
		BannerTitleText.Foreground = foreground;
		BannerMessageText.Foreground = foreground;
		BannerDismissIcon.Foreground = foreground;
	}

	private void DismissBanner_Click( object sender, RoutedEventArgs e ) => ViewModel.HasBanner = false;

	private void ProfileManStatusList_SelectionChanged( object sender, SelectionChangedEventArgs e )
	{
		if( !ProfileManStatusList.IsUpdatingSelection )
			ViewModel.SelectedStatusMessage = ProfileManStatusList.SelectedItem as BasicStatusMessage;
	}

	private void ProfileManStatusList_SelectionBatchCompleted( object? sender, EventArgs e )
		=> ViewModel.SelectedStatusMessage = ProfileManStatusList.SelectedItem as BasicStatusMessage;

	private void OpenStatusLog_Click( object sender, RoutedEventArgs e ) => AppComposition.Dialogs.ShowStatusWindow();
}
