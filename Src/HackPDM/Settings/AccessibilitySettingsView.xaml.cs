using System;

using HackPDM.Core.Configuration;
using HackPDM.Infrastructure;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace HackPDM.Settings;

/// <summary>Settings → Accessibility: Text size, High-contrast text and Comfortable row spacing, applied and saved on change.</summary>
public sealed partial class AccessibilitySettingsView : Page
{
	private bool _loading = true;

	public AccessibilitySettingsView()
	{
		InitializeComponent();
		HighContrastToggle.IsOn = AccessibilityService.HighContrastText;
		RowSpacingToggle.IsOn = AccessibilityService.ComfortableRowSpacing;
		TextSizeChoices.SelectedIndex = (int)AccessibilityService.TextSize;
#if WINDOWS
		// WinUI on Windows has no app-level text scale: Windows' own Text size setting enlarges text there
		TextSizeCaption.Text = "Small makes file lists, trees and tables denser so more rows fit; Large and Extra large make their rows taller. "
			+ "To enlarge all text, use Windows Settings → Accessibility → Text size.";
#endif
		_loading = false;
	}

	private void TextSizeChoices_SelectionChanged( object sender, SelectionChangedEventArgs e )
	{
		if( _loading || TextSizeChoices.SelectedItem is not RadioButton { Tag: string tag }
			|| !Enum.TryParse( tag, out TextSize size ) )
			return;
		AccessibilityService.SetTextSize( size );
	}

	private void HighContrastToggle_Toggled( object sender, RoutedEventArgs e )
	{
		if( !_loading )
			AccessibilityService.SetHighContrastText( HighContrastToggle.IsOn );
	}

	private void RowSpacingToggle_Toggled( object sender, RoutedEventArgs e )
	{
		if( !_loading )
			AccessibilityService.SetComfortableRowSpacing( RowSpacingToggle.IsOn );
	}
}
