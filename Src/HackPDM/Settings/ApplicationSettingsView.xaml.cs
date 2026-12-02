using System;

using HackPDM.Common;
using HackPDM.Core.Configuration;
using HackPDM.Themes;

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

	public ApplicationSettingsView()
	{
		InitializeComponent();
		Loaded += ( _, _ ) =>
		{
			SettingsSections.SelectedItem ??= ThemeSection;
			ShowSection( SettingsSections.SelectedItem as TabViewItem );
		};
	}

	private void SettingsSections_SelectionChanged( object sender, SelectionChangedEventArgs args )
		=> ShowSection( SettingsSections.SelectedItem as TabViewItem );

	/// <summary>Switches the active tab (for example <see cref="StatusSectionKey"/>, <see cref="AccessibilitySectionKey"/>, or <see cref="AboutSectionKey"/>).</summary>
	public void SelectSection( string sectionName )
	{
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
