using System;
using System.Reflection;

using HackPDM.Controls;
using HackPDM.Core.Configuration;
using HackPDM.Storage;

namespace HackPDM.Infrastructure;

/// <summary>
/// Settings → Accessibility: applies and saves Text size, High-contrast text and Comfortable row spacing.
/// Everything applies live to every open window.
/// </summary>
public static class AccessibilityService
{
	private static AccessibilitySettings Settings => UIStorage.GlobalData.Accessibility;

	public static TextSize TextSize => Settings.TextSize;
	public static bool ComfortableRowSpacing => Settings.ComfortableRowSpacing;
	public static bool HighContrastText => Settings.HighContrastText;

	/// <summary>
	/// Sets the saved text scale before the first window opens (Large and Extra large: all text, via Uno's text
	/// scaling; Small and Medium leave it to the operating system's text-size setting).
	/// </summary>
	public static void ApplyStartupTextScale( AccessibilitySettings saved ) => SetFrameworkTextScale( saved.TextScale );

	public static void SetTextSize( TextSize size )
	{
		if( Settings.TextSize == size )
			return;
		Settings.TextSize = size;
		UIStorage.SaveSafe();
		SetFrameworkTextScale( Settings.TextScale );
		RefreshFrameworkTextScale();
		RowSizing.RefreshAll();
	}

	public static void SetComfortableRowSpacing( bool on )
	{
		if( Settings.ComfortableRowSpacing == on )
			return;
		Settings.ComfortableRowSpacing = on;
		UIStorage.SaveSafe();
		RowSizing.RefreshAll();
	}

	public static void SetHighContrastText( bool on ) => AppComposition.Theme.SetHighContrastText( on );

	private static void SetFrameworkTextScale( double scale )
	{
#if !WINDOWS
		// on top of the OS text size, not instead of it; null at 1 so the OS setting alone applies
		Uno.UI.FeatureConfiguration.Font.TextScaleFactor = scale > 1 ? scale * OsTextScale() : null;
#endif
	}

	private static double OsTextScale()
	{
		try
		{
			return Math.Max( 1, new Windows.UI.ViewManagement.UISettings().TextScaleFactor );
		}
		catch
		{
			return 1;
		}
	}

	/// <summary>
	/// Makes text already on screen re-measure at the new scale. Uno does this when the OS text size changes
	/// (CoreServices.UpdateFontScale, internal in Uno 6.7), so the same call is made here; if it can't be found, the
	/// new size shows on text laid out from now on and everywhere after a restart.
	/// </summary>
	private static void RefreshFrameworkTextScale()
	{
#if !WINDOWS
		try
		{
			Type? core = typeof( Uno.UI.FeatureConfiguration ).Assembly.GetType( "Uno.UI.Xaml.Core.CoreServices" );
			object? instance = core?.GetProperty( "Instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static )?.GetValue( null );
			MethodInfo? update = core?.GetMethod( "UpdateFontScale", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, [ typeof( double ) ] );
			if( instance is null || update is null )
			{
				HackLogger.Warn( nameof( AccessibilityService ), "Uno's text-scale refresh was not found; the new text size shows fully after a restart." );
				return;
			}
			update.Invoke( instance, [ OsTextScale() ] );
		}
		catch( Exception ex )
		{
			HackLogger.Warn( nameof( AccessibilityService ), $"Could not refresh the text size on screen: {ex.Message}", ex );
		}
#endif
	}
}
