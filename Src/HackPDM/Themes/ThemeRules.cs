using System;
using System.Collections.Generic;
using System.Linq;

using HackPDM.Core.Configuration;
using HackPDM.Core.Pdm;
using HackPDM.Core.Theming;

namespace HackPDM.Themes;

/// <summary>Pure WinUI-free scheme calculation, settings comparison/cloning, status text colors, and override pruning rules.</summary>
internal static class ThemeRules
{
	public const uint DefaultDarkStatusText = 0xFFE6E6EAu;
	public const uint DefaultLightStatusText = 0xFF1A1B21u;
	public const double MinWcagTextContrast = 4.5;
	public static IReadOnlyDictionary<string, uint> EffectiveScheme( AppPalette palette, IReadOnlyDictionary<string, string>? overrides )
	{
		if( overrides is null || overrides.Count == 0 )
			return palette.Scheme;
		Dictionary<string, uint> scheme = new( palette.Scheme, StringComparer.Ordinal );
		foreach( (string role, string hex) in overrides )
		{
			if( MaterialRoles.IsRole( role ) && ArgbColor.TryParse( hex, out ArgbColor c ) )
				scheme[ role ] = (uint)c.A << 24 | (uint)c.R << 16 | (uint)c.G << 8 | c.B;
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
		=> ( a?.Count ?? 0 ) == ( b?.Count ?? 0 )
			&& ( a is null || a.Count == 0
				|| a.All( kv => b!.TryGetValue( kv.Key, out string? v ) && string.Equals( kv.Value, v, StringComparison.Ordinal ) ) );

	public static int DropUnknownOverrides( ThemeSettings settings )
	{
		int dropped = 0;
		foreach( Dictionary<string, string>? overrides in new[] { settings.Light, settings.Dark } )
		{
			if( overrides is not { Count: > 0 } )
				continue;
			foreach( string key in overrides.Keys.Where( static k => !MaterialRoles.IsRole( k ) ).ToList() )
			{
				overrides.Remove( key );
				dropped++;
			}
		}
		return dropped;
	}

	public static bool ResolveStartupDark( PaletteName startupPalette ) => ThemePresets.Palette( startupPalette ).IsDark;

	public static bool ResolveStartupDark( ThemeSettings savedTheme, bool systemIsDark )
		=> ThemePresets.Palette( savedTheme.ResolvePalette( systemIsDark ) ).IsDark;

	public static bool NeedsRestart( PaletteName palette, bool startupDark )
		=> ThemePresets.Palette( palette ).IsDark != startupDark;

	public static bool PresetApplies( PaletteName palette, bool startupDark ) => !NeedsRestart( palette, startupDark );
	public static bool StyleNeedsRestart( FormName form, FormName startupForm ) => form != startupForm;
	public static string ResolveActiveThemeDictionaryKey( bool isDark ) => isDark ? "Dark" : "Light";

	public static bool TryResolveStatusTextColor( FileStatus status, bool isDark, out uint argb )
	{
		(uint dark, uint light)? pair = status switch {
			FileStatus.Lo => ( 0xFFF5B971u, 0xFF9E4F00u ),
			FileStatus.Ro => ( 0xFF79C8E8u, 0xFF0B67A3u ),
			FileStatus.Dt or FileStatus.Ds => ( 0xFFF47B7Bu, 0xFFB81D1Du ),
			FileStatus.Cm => ( 0xFF7CD67Cu, 0xFF247424u ),
			FileStatus.Co => ( 0xFFA4D16Fu, 0xFF4A6B1Bu ),
			FileStatus.Lm => ( 0xFFE8C85Au, 0xFF805A00u ),
			FileStatus.Nv => ( 0xFFB49AF7u, 0xFF5B3DB8u ),
			_ => null,
		};
		if( pair is var (d, l) ) {
			argb = isDark ? d : l;
			return true;
		}
		argb = 0;
		return false;
	}

	public static uint ResolveDefaultStatusTextColor( IReadOnlyDictionary<string, uint> displayScheme, bool isDark )
	{
		ArgumentNullException.ThrowIfNull( displayScheme );
		uint fallback = isDark ? DefaultDarkStatusText : DefaultLightStatusText;
		if( !displayScheme.TryGetValue( MaterialRoles.OnSurface, out uint onSurface ) ) {
			return fallback;
		}
		uint opaqueText = onSurface | 0xFF000000u;
		if( displayScheme.TryGetValue( MaterialRoles.Surface, out uint surface ) ) {
			uint opaqueSurface = surface | 0xFF000000u;
			double textContrast = ThemePresets.Contrast( opaqueText, opaqueSurface );
			if( textContrast < MinWcagTextContrast && ThemePresets.Contrast( fallback, opaqueSurface ) >= textContrast ) {
				return fallback;
			}
		}
		return opaqueText;
	}
}