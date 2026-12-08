using System;
using System.Reflection;

using HackPDM.Controls;
using HackPDM.Core.Configuration;
using HackPDM.Storage;

namespace HackPDM.Infrastructure;

/// <summary>Applies and persists Accessibility settings (text size, high-contrast, row spacing) live.</summary>
public static class AccessibilityService
{
	private static AccessibilitySettings Settings => UIStorage.GlobalData.Accessibility;

	public static TextSize TextSize => Settings.TextSize;
	public static bool ComfortableRowSpacing => Settings.ComfortableRowSpacing;
	public static bool HighContrastText => Settings.HighContrastText;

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
		Uno.UI.FeatureConfiguration.Font.TextScaleFactor = scale > 1 ? scale * OsTextScale() : null;
#endif
	}

#if !WINDOWS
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
#endif

	private static void RefreshFrameworkTextScale()
	{
#if !WINDOWS
		try
		{
			const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic;
			Type? core = typeof( Uno.UI.FeatureConfiguration ).Assembly.GetType( "Uno.UI.Xaml.Core.CoreServices" );
			object? instance = core?.GetProperty( "Instance", all | BindingFlags.Static )?.GetValue( null );
			MethodInfo? update = core?.GetMethod( "UpdateFontScale", all | BindingFlags.Instance, [ typeof( double ) ] );
			if( instance is null || update is null )
			{
				HackLogger.Warn(
					nameof( AccessibilityService ),
					"Uno's text-scale refresh was not found; the new text size shows fully after a restart." );
				return;
			}
			update.Invoke( instance, [ OsTextScale() ] );
		}
		catch( Exception ex )
		{
			HackLogger.Warn(
				nameof( AccessibilityService ), $"Could not refresh the text size on screen: {ex.Message}", ex );
		}
#endif
	}
}
