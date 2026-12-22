using HackPDM.Core.Theming;
using HackPDM.Themes;

namespace HackPDM.Tests.Core;

public sealed class ThemeStatusTests
{
	[Theory]
	[InlineData( PaletteName.Dark, false )]
	[InlineData( PaletteName.Dark, true )]
	[InlineData( PaletteName.Light, false )]
	[InlineData( PaletteName.Light, true )]
	[InlineData( PaletteName.NavyBlue, false )]
	[InlineData( PaletteName.NavyBlue, true )]
	public void DefaultStatusText_OkHasCrispWcagContrastAcrossPalettesAndSurfaces( PaletteName paletteName, bool highContrast )
	{
		AppPalette palette = ThemePresets.Palette( paletteName );
		IReadOnlyDictionary<string, uint> scheme = ThemeRules.DisplayScheme( palette, overrides: null, highContrast );

		uint fg = ThemeRules.ResolveDefaultStatusTextColor( scheme, palette.IsDark );
		uint surface = scheme[ MaterialRoles.Surface ];
		uint surfaceLow = scheme[ MaterialRoles.SurfaceContainerLow ];
		uint altRow = ThemePresets.Blend( ThemePresets.AlternateRowTint( scheme, palette.IsDark ), surface );
		uint selected = scheme[ MaterialRoles.SecondaryContainer ];

		Assert.True( ThemePresets.Contrast( fg, surface ) >= ThemeRules.MinWcagTextContrast );
		Assert.True( ThemePresets.Contrast( fg, surfaceLow ) >= ThemeRules.MinWcagTextContrast );
		Assert.True( ThemePresets.Contrast( fg, altRow ) >= ThemeRules.MinWcagTextContrast );
		Assert.True( ThemePresets.Contrast( fg, selected ) >= ThemeRules.MinWcagTextContrast );
	}

	[Fact]
	public void DefaultStatusText_GuardsAgainstStaleOppositeThemeOnSurface()
	{
		AppPalette light = ThemePresets.Palette( PaletteName.Light );
		AppPalette dark = ThemePresets.Palette( PaletteName.Dark );

		Dictionary<string, uint> lightWithStaleDarkText = new( light.Scheme, StringComparer.Ordinal )
		{
			[ MaterialRoles.OnSurface ] = dark.Scheme[ MaterialRoles.OnSurface ],
		};
		uint resolvedLight = ThemeRules.ResolveDefaultStatusTextColor( lightWithStaleDarkText, isDark: false );
		Assert.Equal( ThemeRules.DefaultLightStatusText, resolvedLight );
		Assert.True( ThemePresets.Contrast( resolvedLight, light.Scheme[ MaterialRoles.Surface ] ) >= ThemeRules.MinWcagTextContrast );

		Dictionary<string, uint> darkWithStaleLightText = new( dark.Scheme, StringComparer.Ordinal )
		{
			[ MaterialRoles.OnSurface ] = light.Scheme[ MaterialRoles.OnSurface ],
		};
		uint resolvedDark = ThemeRules.ResolveDefaultStatusTextColor( darkWithStaleLightText, isDark: true );
		Assert.Equal( ThemeRules.DefaultDarkStatusText, resolvedDark );
		Assert.True( ThemePresets.Contrast( resolvedDark, dark.Scheme[ MaterialRoles.Surface ] ) >= ThemeRules.MinWcagTextContrast );
	}

	[Fact]
	public void DefaultStatusText_ThrowsOnNullSchemeAndHandlesMissingKeys()
	{
		Assert.Throws<ArgumentNullException>( () => ThemeRules.ResolveDefaultStatusTextColor( null!, isDark: false ) );
		Assert.Equal( ThemeRules.DefaultLightStatusText, ThemeRules.ResolveDefaultStatusTextColor( new Dictionary<string, uint>(), isDark: false ) );
		Assert.Equal( ThemeRules.DefaultDarkStatusText, ThemeRules.ResolveDefaultStatusTextColor( new Dictionary<string, uint>(), isDark: true ) );
	}

	[Theory]
	[InlineData( FileStatus.Lo )]
	[InlineData( FileStatus.Ro )]
	[InlineData( FileStatus.Dt )]
	[InlineData( FileStatus.Ds )]
	[InlineData( FileStatus.Cm )]
	[InlineData( FileStatus.Co )]
	[InlineData( FileStatus.Lm )]
	[InlineData( FileStatus.Nv )]
	public void ColoredStatusText_MeetsWcagAaAcrossLightDarkAndNavyBlue( FileStatus status )
	{
		foreach( PaletteName paletteName in Enum.GetValues<PaletteName>() ) {
			AppPalette palette = ThemePresets.Palette( paletteName );
			uint surface = palette.Scheme[ MaterialRoles.Surface ];
			uint altRow = ThemePresets.Blend( ThemePresets.AlternateRowTint( palette.Scheme, palette.IsDark ), surface );

			Assert.True( ThemeRules.TryResolveStatusTextColor( status, palette.IsDark, out uint fg ) );
			Assert.True(
				ThemePresets.Contrast( fg, surface ) >= ThemeRules.MinWcagTextContrast,
				$"{status} on {paletteName} surface contrast {ThemePresets.Contrast( fg, surface ):F2} < 4.5" );
			Assert.True(
				ThemePresets.Contrast( fg, altRow ) >= ThemeRules.MinWcagTextContrast,
				$"{status} on {paletteName} alt row contrast {ThemePresets.Contrast( fg, altRow ):F2} < 4.5" );
		}
	}

	[Theory]
	[InlineData( FileStatus.Ok )]
	[InlineData( FileStatus.If )]
	[InlineData( FileStatus.Ft )]
	[InlineData( FileStatus.NoVersions )]
	[InlineData( FileStatus.Unknown )]
	public void NeutralStatuses_UseDefaultStatusTextPath( FileStatus status )
	{
		Assert.False( ThemeRules.TryResolveStatusTextColor( status, isDark: false, out uint lightArgb ) );
		Assert.Equal( 0u, lightArgb );
		Assert.False( ThemeRules.TryResolveStatusTextColor( status, isDark: true, out uint darkArgb ) );
		Assert.Equal( 0u, darkArgb );
	}

	[Fact]
	public void MaterialRoles_TryGetRoleFromBrushKeyRoundTripsAllRoles()
	{
		foreach( string role in MaterialRoles.Names ) {
			string key = MaterialRoles.BrushKey( role );
			Assert.True( MaterialRoles.TryGetRoleFromBrushKey( key, out string resolved ) );
			Assert.Equal( role, resolved );
		}
		Assert.False( MaterialRoles.TryGetRoleFromBrushKey( null, out _ ) );
		Assert.False( MaterialRoles.TryGetRoleFromBrushKey( "", out _ ) );
		Assert.False( MaterialRoles.TryGetRoleFromBrushKey( "NotARoleBrush", out _ ) );
	}

	[Fact]
	public void ThemeRules_ResolveActiveThemeDictionaryKeyMatchesBaseTheme()
	{
		Assert.Equal( "Dark", ThemeRules.ResolveActiveThemeDictionaryKey( isDark: true ) );
		Assert.Equal( "Light", ThemeRules.ResolveActiveThemeDictionaryKey( isDark: false ) );
	}
}