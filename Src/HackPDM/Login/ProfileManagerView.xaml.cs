using System;
using System.ComponentModel;

using HackPDM.Common;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace HackPDM.Login;

public sealed partial class ProfileManagerView : Page
{
	private static readonly SolidColorBrush NoBrush = new();

	public ProfileManagerViewModel ViewModel { get; } = AppComposition.CreateProfileManager();

	public ProfileManagerView()
	{
		InitializeComponent();
		Loaded += OnLoaded;
		Unloaded += OnUnloaded;
	}

	/// <summary>A theme brush by key; transparent if the key is missing.</summary>
	private static Brush Theme( string key ) => ThemeResources.TryGetBrush<Brush>( key ) ?? NoBrush;

	private void OnLoaded( object sender, RoutedEventArgs e )
	{
		ViewModel.Attach();
		ViewModel.RefreshConnectionSummary();
		ViewModel.PropertyChanged -= ViewModel_PropertyChanged;
		ViewModel.PropertyChanged += ViewModel_PropertyChanged;
		AppComposition.Theme.ThemeChanged -= UpdateBannerLook;
		AppComposition.Theme.ThemeChanged += UpdateBannerLook;
		UpdateBannerLook();
	}

	private void OnUnloaded( object sender, RoutedEventArgs e )
	{
		ViewModel.PropertyChanged -= ViewModel_PropertyChanged;
		AppComposition.Theme.ThemeChanged -= UpdateBannerLook;
		ViewModel.Detach();
	}

	private void ViewModel_PropertyChanged( object? sender, PropertyChangedEventArgs e )
	{
		if( e.PropertyName == nameof( ProfileManagerViewModel.BannerStatus ) )
			UpdateBannerLook();
	}

	/// <summary>
	/// Banner style, icon and text colors from the message kind, as on the Status page: info and success Secondary
	/// Container, warnings Tertiary Container, errors Error Container. Brushes are looked up each time so presets and
	/// Theme Editor changes apply.
	/// </summary>
	private void UpdateBannerLook()
	{
		(string style, string onContainer, string glyph) = ViewModel.BannerStatus switch
		{
			StatusMessage.ERROR => ("HackBannerErrorStyle", "OnErrorContainerBrush", ""),
			StatusMessage.WARNING => ("HackBannerWarningStyle", "OnTertiaryContainerBrush", ""),
			StatusMessage.SUCCESS => ("HackBannerInfoStyle", "OnSecondaryContainerBrush", ""),
			_ => ("HackBannerInfoStyle", "OnSecondaryContainerBrush", ""),
		};
		if( Application.Current.Resources.TryGetValue( style, out object? s ) && s is Style bannerStyle )
			ResultBanner.Style = bannerStyle;
		Brush foreground = Theme( onContainer );
		BannerIcon.Glyph = glyph;
		BannerIcon.Foreground = foreground;
		BannerTitleText.Foreground = foreground;
		BannerMessageText.Foreground = foreground;
		BannerDismissIcon.Foreground = foreground;
	}

	private void DismissBanner_Click( object sender, RoutedEventArgs e )
		=> ViewModel.HasBanner = false;

	private void ProfileManStatusList_SelectionChanged( object sender, SelectionChangedEventArgs e )
	{
		if( !ProfileManStatusList.IsUpdatingSelection )
			ViewModel.SelectedStatusMessage = ProfileManStatusList.SelectedItem as BasicStatusMessage;
	}

	private void ProfileManStatusList_SelectionBatchCompleted( object? sender, EventArgs e )
		=> ViewModel.SelectedStatusMessage = ProfileManStatusList.SelectedItem as BasicStatusMessage;

	private void OpenStatusLog_Click( object sender, RoutedEventArgs e )
		=> AppComposition.Dialogs.ShowStatusWindow();
}
