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

		IReadOnlyDictionary<string, uint> scheme = ThemeLogic.EffectiveScheme( palette, overrides );

		Assert.Equal( 0xFF112233u, scheme[ MaterialRoles.Primary ] );
		Assert.Equal( palette.Scheme[ MaterialRoles.Surface ], scheme[ MaterialRoles.Surface ] );
		Assert.False( scheme.ContainsKey( "NotARole" ) );
	}

	[Fact]
	public void DisplayScheme_WithHighContrastText_StrengthensForegroundRoles()
	{
		AppPalette light = ThemePresets.Palette( PaletteName.Light );
		IReadOnlyDictionary<string, uint> highContrast = ThemeLogic.DisplayScheme( light, overrides: null, highContrastText: true );

		Assert.Equal( 0xFF000000u, highContrast[ MaterialRoles.OnSurface ] );
		Assert.Equal( 0xFF000000u, highContrast[ MaterialRoles.OnBackground ] );
	}

	[Fact]
	public void NeedsRestart_PresetApplies_AndStyleNeedsRestart_ReflectCrossModeAndFormChanges()
	{
		Assert.False( ThemeLogic.NeedsRestart( PaletteName.Dark, startupDark: true ) );
		Assert.True( ThemeLogic.PresetApplies( PaletteName.Dark, startupDark: true ) );
		Assert.False( ThemeLogic.NeedsRestart( PaletteName.NavyBlue, startupDark: true ) );
		Assert.True( ThemeLogic.PresetApplies( PaletteName.NavyBlue, startupDark: true ) );
		Assert.True( ThemeLogic.NeedsRestart( PaletteName.Light, startupDark: true ) );
		Assert.False( ThemeLogic.PresetApplies( PaletteName.Light, startupDark: true ) );
		Assert.True( ThemeLogic.NeedsRestart( PaletteName.Dark, startupDark: false ) );
		Assert.False( ThemeLogic.PresetApplies( PaletteName.Dark, startupDark: false ) );

		Assert.False( ThemeLogic.StyleNeedsRestart( FormName.Default, FormName.Default ) );
		Assert.True( ThemeLogic.StyleNeedsRestart( FormName.Fancy, FormName.Default ) );
	}

	[Fact]
	public void StartupPolarity_WhenSavedPolarityDiffersFromOsPolarity_AllowsEditingAndTracksTransitions()
	{
		// Windows Light OS (systemIsDark = false) with saved Dark/NavyBlue theme:
		ThemeSettings savedDarkOnLightOs = new()
		{
			Mode = AppThemeMode.Dark,
			Palette = PaletteName.NavyBlue,
		};
		bool startupDark = ThemeLogic.ResolveStartupDark( savedDarkOnLightOs, systemIsDark: false );
		Assert.True( startupDark );
		Assert.False( ThemeLogic.NeedsRestart( PaletteName.NavyBlue, startupDark ) );
		Assert.True( ThemeLogic.PresetApplies( PaletteName.NavyBlue, startupDark ) );

		// Same-polarity switch stays live and editable:
		Assert.False( ThemeLogic.NeedsRestart( PaletteName.Dark, startupDark ) );
		Assert.True( ThemeLogic.PresetApplies( PaletteName.Dark, startupDark ) );

		// Cross-mode preview (Dark -> Light -> Dark) requires restart only while in opposite polarity:
		Assert.True( ThemeLogic.NeedsRestart( PaletteName.Light, startupDark ) );
		Assert.False( ThemeLogic.PresetApplies( PaletteName.Light, startupDark ) );
		Assert.False( ThemeLogic.NeedsRestart( PaletteName.Dark, startupDark ) );
		Assert.True( ThemeLogic.PresetApplies( PaletteName.Dark, startupDark ) );

		// Windows Dark OS (systemIsDark = true) with saved Light theme:
		ThemeSettings savedLightOnDarkOs = new()
		{
			Mode = AppThemeMode.Light,
			Palette = PaletteName.Light,
		};
		bool startupLightIsDark = ThemeLogic.ResolveStartupDark( savedLightOnDarkOs, systemIsDark: true );
		Assert.False( startupLightIsDark );
		Assert.False( ThemeLogic.NeedsRestart( PaletteName.Light, startupLightIsDark ) );
		Assert.True( ThemeLogic.PresetApplies( PaletteName.Light, startupLightIsDark ) );
		Assert.True( ThemeLogic.NeedsRestart( PaletteName.Dark, startupLightIsDark ) );
		Assert.False( ThemeLogic.PresetApplies( PaletteName.Dark, startupLightIsDark ) );

		// System-following settings track systemIsDark:
		ThemeSettings followsSystem = new();
		Assert.False( ThemeLogic.ResolveStartupDark( followsSystem, systemIsDark: false ) );
		Assert.True( ThemeLogic.ResolveStartupDark( followsSystem, systemIsDark: true ) );
	}

	[Fact]
	public void DropUnknownOverrides_RemovesLegacyKeysOnly()
	{
		ThemeSettings settings = new()
		{
			Light = new Dictionary<string, string> { [ MaterialRoles.Primary ] = "#FF000000", [ "LegacyKey" ] = "#FFFFFFFF" },
			Dark = new Dictionary<string, string> { [ "OldBorder" ] = "#FF123456" },
		};

		int dropped = ThemeLogic.DropUnknownOverrides( settings );

		Assert.Equal( 2, dropped );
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

		ThemeSettings clone = ThemeLogic.CloneSettings( original );
		Assert.True( ThemeLogic.SettingsEqual( original, clone ) );

		clone.Dark[ MaterialRoles.Primary ] = "#FF000000";
		Assert.False( ThemeLogic.SettingsEqual( original, clone ) );
		Assert.Equal( "#FFF2B134", original.Dark[ MaterialRoles.Primary ] );
	}
}
