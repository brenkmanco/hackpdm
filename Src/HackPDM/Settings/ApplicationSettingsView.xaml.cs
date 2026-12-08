using System;
using System.Threading;

using HackPDM.Core.Configuration;
using HackPDM.Infrastructure;
using HackPDM.Themes;

using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;

namespace HackPDM.Settings;

/// <summary>Application settings hub (the NavigationView's settings gear): one section per settings page.</summary>
public sealed partial class ApplicationSettingsView : Page
{
	public const string ThemeSectionKey = "Theme";
	public const string StatusSectionKey = "Status";
	public const string AccessibilitySectionKey = "Accessibility";
	public const string AboutSectionKey = "About";

	private CancellationTokenSource? _loadCts;
	private bool _unloaded;
	private bool _initialSectionReady;

	public ApplicationSettingsView()
	{
		InitializeComponent();
		Loaded += OnLoaded;
		Unloaded += OnUnloaded;
	}

	private async void OnLoaded( object sender, RoutedEventArgs e )
	{
		Loaded -= OnLoaded;
		_unloaded = false;
		CancellationTokenSource cts = CtsHelper.Replace( ref _loadCts );
		try
		{
			await UiDispatcher.YieldAsync( DispatcherQueuePriority.Low, cts.Token );
			if( _unloaded || cts.Token.IsCancellationRequested )
				return;
			_initialSectionReady = true;
			SettingsSections.SelectedItem ??= ThemeSection;
			ShowSection( SettingsSections.SelectedItem as TabViewItem );
		}
		catch( OperationCanceledException ) { }
		catch( Exception ex )
		{
			HackLogger.Warn( "Settings", $"Loading initial settings section failed: {ex.Message}", ex );
		}
	}

	private void OnUnloaded( object sender, RoutedEventArgs e )
	{
		_unloaded = true;
		CtsHelper.CancelAndDispose( ref _loadCts );
	}

	private void SettingsSections_SelectionChanged( object sender, SelectionChangedEventArgs args )
	{
		if( !_initialSectionReady )
			return;
		ShowSection( SettingsSections.SelectedItem as TabViewItem );
	}

	/// <summary>Switches the active tab (for example <see cref="StatusSectionKey"/>, <see cref="AccessibilitySectionKey"/>, or <see cref="AboutSectionKey"/>).</summary>
	public void SelectSection( string sectionName )
	{
		_initialSectionReady = true;
		TabViewItem target = sectionName switch
		{
			StatusSectionKey => StatusSection,
			AccessibilitySectionKey => AccessibilitySection,
			AboutSectionKey => AboutSection,
			_ => ThemeSection,
		};
		SettingsSections.SelectedItem = target;
		ShowSection( target );
	}

	private void ShowSection( TabViewItem? item )
	{
		Type? page = item?.Name switch
		{
			nameof( ThemeSection ) => typeof( ThemeEditorView ),
			nameof( StatusSection ) => typeof( StatusSettingsView ),
			nameof( AccessibilitySection ) => typeof( AccessibilitySettingsView ),
			nameof( AboutSection ) => typeof( AboutUpdatesView ),
			_ => null,
		};
		if( page is null || SectionFrame.CurrentSourcePageType == page )
			return;
		try
		{
			bool firstLoad = SectionFrame.CurrentSourcePageType is null;
			int oldIndex = SectionOrder( SectionFrame.CurrentSourcePageType );
			int newIndex = SectionOrder( page );
			NavigationSlideAxis slide = firstLoad
				? NavigationSlideAxis.None
				: newIndex > oldIndex
					? NavigationSlideAxis.Left
					: NavigationSlideAxis.Right;

			SectionFrame.Navigate( page, null, new SuppressNavigationTransitionInfo() );
			NavigationTransitions.Play( SectionFrame.Content, slide );
		}
		catch( Exception e )
		{
			HackLogger.Error( "Settings", $"Settings page {page.Name} failed to open: {e.Message}", e );
			SectionFrame.Content = new TextBlock { Text = $"Could not open {item?.Header}: {e.Message}", Margin = new( 12 ) };
		}
	}

	private static int SectionOrder( Type? page )
		=> page == typeof( ThemeEditorView ) ? 0
			: page == typeof( StatusSettingsView ) ? 1
			: page == typeof( AccessibilitySettingsView ) ? 2
			: 3;
}
