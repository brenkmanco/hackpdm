using System;
using System.ComponentModel;
using System.Threading;

using HackPDM.Controls;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.Infrastructure;

using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace HackPDM.Login;

public sealed partial class ProfileManagerView : Page
{
	public static readonly DependencyProperty IsStatusTableLoadedProperty =
		PageHelpers.RegisterBoolDp<ProfileManagerView>( nameof( IsStatusTableLoaded ) );

	private static readonly SolidColorBrush NoBrush = new();

	private static readonly TableColumnSpec[] StatusCols =
	[
		new( "Time", "StatusTimestampCellTemplate", 86, SortMemberPath: "TimestampText" ),
		new( "Level", "StatusActionCellTemplate", 92, SortMemberPath: "Status" ),
		new( "Area", "StatusAreaCellTemplate", 118, SortMemberPath: "Category" ),
		new( "Message", "StatusMessageCellTemplate", SortMemberPath: "Message" ),
	];

	private CancellationTokenSource? _loadCts;
	private EntryTableView? _wiredStatusTable;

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

	private void OnLoaded( object sender, RoutedEventArgs e )
	{
		ViewModel.PropertyChanged -= ViewModel_PropertyChanged;
		ViewModel.PropertyChanged += ViewModel_PropertyChanged;
		AppComposition.Theme.ThemeChanged -= UpdateBannerLook;
		AppComposition.Theme.ThemeChanged += UpdateBannerLook;

		_ = PageHelpers.RunPhasedLoadAsync(
			this, CtsHelper.Replace( ref _loadCts ).Token, nameof( ProfileManagerView ), "Deferred profile manager init",
			async token =>
			{
				this.ViewModel.Attach();
				this.ViewModel.RefreshKeyringWarning();
				this.ViewModel.RefreshConnectionSummary();
				this.UpdateBannerLook();

				if( !await PageHelpers.WaitPhaseAsync( this, 0, token, DispatcherQueuePriority.Normal ) )
					return;
				IsStatusTableLoaded = true;
				EnsureStatusTableWired();
			},
			DispatcherQueuePriority.Normal );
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

	private void EnsureStatusTableWired()
	{
		if( ProfileManStatusList is null || ReferenceEquals( _wiredStatusTable, ProfileManStatusList ) )
			return;
		_wiredStatusTable = ProfileManStatusList;
		TableColumns.Populate( ProfileManStatusList, null, StatusCols );
		ProfileManStatusList.WireSelection(
			() => ViewModel.SelectedStatusMessage = ProfileManStatusList.SelectedItem as BasicStatusMessage );
	}

	private void ProfileManStatusList_Loaded( object sender, RoutedEventArgs e ) => EnsureStatusTableWired();

	private void OpenStatusLog_Click( object sender, RoutedEventArgs e ) => AppComposition.Dialogs.ShowStatusWindow();
}
