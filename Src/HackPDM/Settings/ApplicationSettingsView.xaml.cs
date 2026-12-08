using System;
using System.Linq;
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

	private readonly (string Key, TabViewItem Tab, Type Page)[] _sections;
	private CancellationTokenSource? _loadCts;
	private bool _unloaded;
	private bool _initialSectionReady;

	public ApplicationSettingsView()
	{
		InitializeComponent();
		_sections =
		[
			(ThemeSectionKey, ThemeSection, typeof( ThemeEditorView )),
			(StatusSectionKey, StatusSection, typeof( StatusSettingsView )),
			(AccessibilitySectionKey, AccessibilitySection, typeof( AccessibilitySettingsView )),
			(AboutSectionKey, AboutSection, typeof( AboutUpdatesView )),
		];
		Loaded += OnLoaded;
		Unloaded += OnUnloaded;
	}

	private async void OnLoaded( object sender, RoutedEventArgs e )
	{
		Loaded -= OnLoaded;
		_unloaded = false;
		CancellationToken token = CtsHelper.Replace( ref _loadCts ).Token;
		try
		{
			await UiDispatcher.YieldAsync( DispatcherQueuePriority.Low, token );
			if( _unloaded || token.IsCancellationRequested )
				return;
			_initialSectionReady = true;
			SettingsSections.SelectedItem ??= ThemeSection;
			ShowSection( SettingsSections.SelectedItem as TabViewItem );
		}
		catch( OperationCanceledException )
		{
		}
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
		if( _initialSectionReady )
			ShowSection( SettingsSections.SelectedItem as TabViewItem );
	}

	/// <summary>Switches the active tab (for example <see cref="StatusSectionKey"/>, <see cref="AccessibilitySectionKey"/>, or <see cref="AboutSectionKey"/>).</summary>
	public void SelectSection( string sectionName )
	{
		_initialSectionReady = true;
		TabViewItem target = _sections.FirstOrDefault( s => s.Key == sectionName ).Tab ?? ThemeSection;
		SettingsSections.SelectedItem = target;
		ShowSection( target );
	}

	private void ShowSection( TabViewItem? item )
	{
		int newIndex = Array.FindIndex( _sections, s => ReferenceEquals( s.Tab, item ) );
		if( newIndex < 0 )
			return;
		Type page = _sections[ newIndex ].Page;
		if( SectionFrame.CurrentSourcePageType == page )
			return;

		try
		{
			int oldIndex = Array.FindIndex( _sections, s => s.Page == SectionFrame.CurrentSourcePageType );
			NavigationSlideAxis slide = oldIndex < 0
				? NavigationSlideAxis.None
				: newIndex > oldIndex ? NavigationSlideAxis.Left : NavigationSlideAxis.Right;

			SectionFrame.Navigate( page, null, new SuppressNavigationTransitionInfo() );
			NavigationTransitions.Play( SectionFrame.Content, slide );
		}
		catch( Exception ex )
		{
			HackLogger.Error( "Settings", $"Settings page {page.Name} failed to open: {ex.Message}", ex );
			SectionFrame.Content = new TextBlock { Text = $"Could not open {item?.Header}: {ex.Message}", Margin = new( 12 ) };
		}
	}
}
