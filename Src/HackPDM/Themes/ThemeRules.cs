using System;
using System.Collections.Generic;
using System.Linq;

using HackPDM.Core.Configuration;
using HackPDM.Core.Theming;

namespace HackPDM.Themes;

/// <summary>Pure WinUI-free scheme calculation, settings comparison/cloning, and override pruning rules.</summary>
internal static class ThemeRules
{
	public static IReadOnlyDictionary<string, uint> EffectiveScheme( AppPalette palette, IReadOnlyDictionary<string, string>? overrides )
	{
		if( overrides is null || overrides.Count == 0 )
			return palette.Scheme;
		Dictionary<string, uint> scheme = new( palette.Scheme, StringComparer.Ordinal );
		foreach( (string role, string hex) in overrides )
		{
			if( MaterialRoles.IsRole( role ) && ArgbColor.TryParse( hex, out ArgbColor color ) )
				scheme[ role ] = (uint)color.A << 24 | (uint)color.R << 16 | (uint)color.G << 8 | color.B;
		}
		return scheme;
	}

	public static IReadOnlyDictionary<string, uint> DisplayScheme(
		AppPalette palette,
		IReadOnlyDictionary<string, string>? overrides,
		bool highContrastText )
	{
		IReadOnlyDictionary<string, uint> scheme = EffectiveScheme( palette, overrides );
		return highContrastText ? ThemePresets.HighContrastText( scheme, palette.IsDark ) : scheme;
	}

	public static ThemeSettings CloneSettings( ThemeSettings source ) => new()
	{
		Mode = source.Mode,
		Palette = source.Palette,
		Form = source.Form,
		ShowTreeBranchLines = source.ShowTreeBranchLines,
		Light = new Dictionary<string, string>( source.Light ?? [], StringComparer.Ordinal ),
		Dark = new Dictionary<string, string>( source.Dark ?? [], StringComparer.Ordinal ),
	};

	public static bool SettingsEqual( ThemeSettings a, ThemeSettings b )
		=> a.Mode == b.Mode
			&& a.Palette == b.Palette
			&& a.Form == b.Form
			&& a.ShowTreeBranchLines == b.ShowTreeBranchLines
			&& DictionariesEqual( a.Light, b.Light )
			&& DictionariesEqual( a.Dark, b.Dark );

	public static bool DictionariesEqual( Dictionary<string, string>? a, Dictionary<string, string>? b )
	{
		int countA = a?.Count ?? 0;
		int countB = b?.Count ?? 0;
		if( countA != countB )
			return false;
		if( countA == 0 )
			return true;
		foreach( (string key, string valA) in a! )
		{
			if( !b!.TryGetValue( key, out string? valB ) || !string.Equals( valA, valB, StringComparison.Ordinal ) )
				return false;
		}
		return true;
	}

	public static int DropUnknownOverrides( ThemeSettings settings )
	{
		int dropped = 0;
		foreach( Dictionary<string, string>? overrides in new[] { settings.Light, settings.Dark } )
		{
			if( overrides is null || overrides.Count == 0 )
				continue;
			foreach( string key in overrides.Keys.Where( static k => !MaterialRoles.IsRole( k ) ).ToList() )
			{
				overrides.Remove( key );
				dropped++;
			}
		}
		return dropped;
	}

	public static bool ResolveStartupDark( PaletteName startupPalette )
		=> ThemePresets.Palette( startupPalette ).IsDark;

	public static bool ResolveStartupDark( ThemeSettings savedTheme, bool systemIsDark )
		=> ThemePresets.Palette( savedTheme.ResolvePalette( systemIsDark ) ).IsDark;

	public static bool NeedsRestart( PaletteName palette, bool startupDark )
		=> ThemePresets.Palette( palette ).IsDark != startupDark;

	public static bool PresetApplies( PaletteName palette, bool startupDark )
		=> !NeedsRestart( palette, startupDark );

	public static bool StyleNeedsRestart( FormName form, FormName startupForm )
		=> form != startupForm;
}
