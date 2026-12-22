using System;
using System.Globalization;
using System.Linq;

using HackPDM.Core.Configuration;
using HackPDM.Infrastructure;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace HackPDM.Settings;

/// <summary>Settings → Accessibility: typeface, size presets, fine-tune sliders, high-contrast, and row spacing.</summary>
public sealed partial class AccessibilitySettingsView : Page
{
	private bool _syncing = true;
	private bool _initialLoadDone;
	private bool _initialSyncCompleted;

	public AccessibilitySettingsView()
	{
		this.InitializeComponent();
		this.FontFamilyCombo.ItemsSource = AccessibilitySettings.FontChoices.Select( static f => f.DisplayName ).ToArray();
		this.Loaded += this.OnLoaded;
	}

	private void OnLoaded( object sender, RoutedEventArgs e )
	{
		if( this._initialLoadDone ) {
			return;
		}
		this._initialLoadDone = true;
		this.SyncFromSettings( keepSyncingUntilSettled: true );
	}

	private void SyncFromSettings( bool keepSyncingUntilSettled = false )
	{
		this._syncing = true;
		AccessibilitySettings s = AccessibilityService.Settings;
		this.FontFamilyCombo.SelectedIndex = Array.FindIndex( AccessibilitySettings.FontChoices, f => f.Value == s.FontFamily );
		this.TextSizeChoices.SelectedIndex = s.HasCustomOverrides ? -1 : (int)s.TextSize;
		this.HighContrastToggle.IsOn = s.HighContrastText;
		this.RowSpacingToggle.IsOn = s.ComfortableRowSpacing;

		this.ListFontSlider.Value = s.EffectiveListFontSize;
		this.ChromeSlider.Value = s.EffectiveChromeFontSize;
		this.RowHeightSlider.Value = s.EffectiveRowHeight;
		this.TreeRowSlider.Value = s.EffectiveTreeRowHeight;
		this.CellPadXSlider.Value = s.EffectiveCellPadX;
		this.TrackingSlider.Value = s.EffectiveTracking;
		this.UpdateHeaders( s );

		if( keepSyncingUntilSettled ) {
			if( this.DispatcherQueue is { } queue && queue.TryEnqueue( () =>
			{
				this._syncing = false;
				this._initialSyncCompleted = true;
			} ) ) {
				return;
			}
			this._syncing = false;
			this._initialSyncCompleted = true;
			return;
		}
		this._syncing = false;
	}

	private void UpdateHeaders( AccessibilitySettings s )
	{
		this.ListFontLabel.Text = FormatPx( "List font", s.EffectiveListFontSize );
		this.ChromeLabel.Text = FormatPx( "Chrome", s.EffectiveChromeFontSize );
		this.RowHeightLabel.Text = FormatPx( "Row height", s.EffectiveRowHeight );
		this.TreeRowLabel.Text = FormatPx( "Tree row", s.EffectiveTreeRowHeight );
		this.CellPadXLabel.Text = FormatPx( "Cell pad X", s.EffectiveCellPadX );
		double tr = Math.Round( s.EffectiveTracking, 3 );
		this.TrackingLabel.Text = tr == 0 ? "Tracking · 0em" : string.Create( CultureInfo.InvariantCulture, $"Tracking · {( tr > 0 ? "+" : "" )}{tr:0.###}em" );
	}

	private static string FormatPx( string label, double v )
	{
		return string.Create( CultureInfo.InvariantCulture, $"{label} · {Math.Round( v, 1 ):0.#}px" );
	}

	private void FontFamilyCombo_SelectionChanged( object sender, SelectionChangedEventArgs e )
	{
		int idx = this.FontFamilyCombo.SelectedIndex;
		if( this._syncing || !this._initialSyncCompleted || idx < 0 || idx >= AccessibilitySettings.FontChoices.Length ) {
			return;
		}
		AccessibilityService.SetFontFamily( AccessibilitySettings.FontChoices[ idx ].Value );
	}

	private void TextSizeChoices_SelectionChanged( object sender, SelectionChangedEventArgs e )
	{
		if( this._syncing || !this._initialSyncCompleted
			|| this.TextSizeChoices.SelectedItem is not RadioButton { Tag: string tag }
			|| !Enum.TryParse( tag, out TextSize size ) ) {
			return;
		}
		AccessibilityService.SetTextSize( size );
		this.SyncFromSettings();
	}

	private void Slider_ValueChanged( object sender, RangeBaseValueChangedEventArgs e )
	{
		if( this._syncing || !this._initialSyncCompleted ) {
			return;
		}
		double val = e.NewValue;
		AccessibilityService.UpdateTuning( s =>
		{
			if( ReferenceEquals( sender, this.ListFontSlider ) ) {
				s.ListFontSize = Math.Round( val * 2 ) / 2;
			} else if( ReferenceEquals( sender, this.ChromeSlider ) ) {
				s.ChromeFontSize = Math.Round( val * 2 ) / 2;
			} else if( ReferenceEquals( sender, this.RowHeightSlider ) ) {
				s.RowHeightOverride = Math.Round( val );
			} else if( ReferenceEquals( sender, this.TreeRowSlider ) ) {
				s.TreeRowHeight = Math.Round( val );
			} else if( ReferenceEquals( sender, this.CellPadXSlider ) ) {
				s.CellPadX = Math.Round( val );
			} else if( ReferenceEquals( sender, this.TrackingSlider ) ) {
				s.Tracking = Math.Round( val, 3 );
			}
		} );
		this._syncing = true;
		this.TextSizeChoices.SelectedIndex = -1;
		this.UpdateHeaders( AccessibilityService.Settings );
		this._syncing = false;
	}

	private void HighContrastToggle_Toggled( object sender, RoutedEventArgs e )
	{
		if( !this._syncing && this._initialSyncCompleted ) {
			AccessibilityService.SetHighContrastText( this.HighContrastToggle.IsOn );
		}
	}

	private void RowSpacingToggle_Toggled( object sender, RoutedEventArgs e )
	{
		if( !this._syncing && this._initialSyncCompleted ) {
			AccessibilityService.SetComfortableRowSpacing( this.RowSpacingToggle.IsOn );
		}
	}
}