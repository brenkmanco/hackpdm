using HackPDM.Core.Theming;
using HackPDM.Themes;

namespace HackPDM.Tests.Client;

public sealed class M3_1ThemeLogicTests
{
	[Fact]
	public void EffectiveScheme_AppliesValidOverrides_AndIgnoresUnknownRolesOrInvalidHex()
	{
		AppPalette palette = ThemePresets.Palette( PaletteName.Dark );
		Dictionary<string, string> overrides = new()
		{
			[ MaterialRoles.Primary ] = "#FF112233",
			[ "NotARole" ] = "#FF445566",
			[ MaterialRoles.Surface ] = "not-a-color",
		};

		IReadOnlyDictionary<string, uint> scheme = ThemeRules.EffectiveScheme( palette, overrides );

		Assert.Equal( 0xFF112233u, scheme[ MaterialRoles.Primary ] );
		Assert.Equal( palette.Scheme[ MaterialRoles.Surface ], scheme[ MaterialRoles.Surface ] );
		Assert.False( scheme.ContainsKey( "NotARole" ) );
	}

	[Fact]
	public void DisplayScheme_WithHighContrastText_StrengthensForegroundRoles()
	{
		AppPalette light = ThemePresets.Palette( PaletteName.Light );
		IReadOnlyDictionary<string, uint> highContrast = ThemeRules.DisplayScheme( light, overrides: null, highContrastText: true );

		Assert.Equal( 0xFF000000u, highContrast[ MaterialRoles.OnSurface ] );
		Assert.Equal( 0xFF000000u, highContrast[ MaterialRoles.OnBackground ] );
	}

	[Theory]
	[InlineData( PaletteName.Dark, true, false )]
	[InlineData( PaletteName.NavyBlue, true, false )]
	[InlineData( PaletteName.Light, true, true )]
	[InlineData( PaletteName.Dark, false, true )]
	public void NeedsRestart_AndPresetApplies_ReflectCrossModeChanges( PaletteName palette, bool startupDark, bool expectedRestart )
	{
		Assert.Equal( expectedRestart, ThemeRules.NeedsRestart( palette, startupDark ) );
		Assert.Equal( !expectedRestart, ThemeRules.PresetApplies( palette, startupDark ) );
	}

	[Fact]
	public void StyleNeedsRestart_ReflectsFormChanges()
	{
		Assert.False( ThemeRules.StyleNeedsRestart( FormName.Default, FormName.Default ) );
		Assert.True( ThemeRules.StyleNeedsRestart( FormName.Fancy, FormName.Default ) );
	}

	[Fact]
	public void StartupPolarity_WhenSavedPolarityDiffersFromOsPolarity_AllowsEditingAndTracksTransitions()
	{
		static void AssertLive( PaletteName palette, bool startupDark, bool expectedLive )
		{
			Assert.Equal( !expectedLive, ThemeRules.NeedsRestart( palette, startupDark ) );
			Assert.Equal( expectedLive, ThemeRules.PresetApplies( palette, startupDark ) );
		}

		// Windows Light OS with saved Dark/NavyBlue theme:
		bool startupDark = ThemeRules.ResolveStartupDark(
			new ThemeSettings { Mode = AppThemeMode.Dark, Palette = PaletteName.NavyBlue },
			systemIsDark: false );
		Assert.True( startupDark );
		AssertLive( PaletteName.NavyBlue, startupDark, expectedLive: true );
		AssertLive( PaletteName.Dark, startupDark, expectedLive: true );
		AssertLive( PaletteName.Light, startupDark, expectedLive: false );
		AssertLive( PaletteName.Dark, startupDark, expectedLive: true );

		// Windows Dark OS with saved Light theme:
		bool startupLightIsDark = ThemeRules.ResolveStartupDark(
			new ThemeSettings { Mode = AppThemeMode.Light, Palette = PaletteName.Light },
			systemIsDark: true );
		Assert.False( startupLightIsDark );
		AssertLive( PaletteName.Light, startupLightIsDark, expectedLive: true );
		AssertLive( PaletteName.Dark, startupLightIsDark, expectedLive: false );

		// System-following settings track systemIsDark:
		ThemeSettings followsSystem = new();
		Assert.False( ThemeRules.ResolveStartupDark( followsSystem, systemIsDark: false ) );
		Assert.True( ThemeRules.ResolveStartupDark( followsSystem, systemIsDark: true ) );
	}

	[Fact]
	public void DropUnknownOverrides_RemovesLegacyKeysOnly()
	{
		ThemeSettings settings = new()
		{
			Light = new Dictionary<string, string> { [ MaterialRoles.Primary ] = "#FF000000", [ "LegacyKey" ] = "#FFFFFFFF" },
			Dark = new Dictionary<string, string> { [ "OldBorder" ] = "#FF123456" },
		};

		Assert.Equal( 2, ThemeRules.DropUnknownOverrides( settings ) );
		Assert.True( settings.Light.ContainsKey( MaterialRoles.Primary ) );
		Assert.False( settings.Light.ContainsKey( "LegacyKey" ) );
		Assert.Empty( settings.Dark );
	}

	[Fact]
	public void CloneSettings_ProducesIndependentCopy_AndSettingsEqualComparesDeeply()
	{
		ThemeSettings original = new()
		{
			Mode = AppThemeMode.Dark,
			Palette = PaletteName.NavyBlue,
			Form = FormName.Modern,
			ShowTreeBranchLines = false,
			Dark = new Dictionary<string, string> { [ MaterialRoles.Primary ] = "#FFF2B134" },
		};

		ThemeSettings clone = ThemeRules.CloneSettings( original );
		Assert.True( ThemeRules.SettingsEqual( original, clone ) );

		clone.Dark[ MaterialRoles.Primary ] = "#FF000000";
		Assert.False( ThemeRules.SettingsEqual( original, clone ) );
		Assert.Equal( "#FFF2B134", original.Dark[ MaterialRoles.Primary ] );
	}
}
