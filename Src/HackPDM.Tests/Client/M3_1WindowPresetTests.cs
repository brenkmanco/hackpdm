using HackPDM.Common;

namespace HackPDM.Tests.Client;

public sealed class M3_1WindowPresetTests
{
	[Fact]
	public void BuildPreset_UsesFallbackSizeWhenHasSavedSizeIsFalse_EvenIfPositionAndSizeDiffers()
	{
		WindowConfigData saved = new()
		{
			Title = "Custom Title",
			PositionAndSize = ( 50, 60, 1200, 700 ),
			HasSavedPosition = true,
			HasSavedSize = false,
			IsMaximized = false,
		};
		WindowConfigData fallback = new()
		{
			Title = "Default Title",
			PositionAndSize = ( 0, 0, 1000, 600 ),
			IsMaximized = true,
		};

		ResolvedPresetSpec spec = WindowPresetPolicy.BuildPreset( WindowPresetKeys.ProfileManager, saved, fallback, isWindows: false );

		Assert.Equal( "Custom Title", spec.Title );
		Assert.False( spec.HasSavedSize );
		Assert.True( spec.HasSavedPosition );
		Assert.Equal( 1000, spec.Width );
		Assert.Equal( 600, spec.Height );
		Assert.Equal( 50, spec.X );
		Assert.Equal( 60, spec.Y );
		Assert.False( spec.IsMaximized );
	}

	[Fact]
	public void ApplyCapturedBounds_S2_07_PreservesSavedSizeAndDoesNotPromoteProgrammaticResize()
	{
		WindowConfigData cfg = new()
		{
			PositionAndSize = ( 10, 20, 1000, 600 ),
			HasSavedPosition = false,
			HasSavedSize = true,
		};

		// Drawer grew window from 1000x600 to 1120x720 (programmatic size)
		bool matchesProgrammatic = WindowPresetPolicy.MatchesProgrammaticSize( ( 1120, 720 ), 1120, 720 );
		Assert.True( matchesProgrammatic );

		WindowPresetPolicy.ApplyCapturedBounds(
			cfg,
			WindowPresetKeys.ProfileManager,
			posX: 120,
			posY: 140,
			dipW: 1120,
			dipH: 720,
			minW: 640,
			minH: 440,
			isProgrammaticSize: matchesProgrammatic,
			out bool updated );

		Assert.True( updated );
		Assert.True( cfg.HasSavedPosition );
		Assert.True( cfg.HasSavedSize );
		Assert.Equal( ( 120, 140, 1000, 600 ), ( cfg.PositionAndSize.x, cfg.PositionAndSize.y, cfg.PositionAndSize.z, cfg.PositionAndSize.w ) );
	}

	[Fact]
	public void ApplyCapturedBounds_S2_07_DoesNotMarkHasSavedSizeTrue_WhenUnsetWindowGrewForDrawer()
	{
		WindowConfigData cfg = new()
		{
			PositionAndSize = ( 0, 0, 1000, 600 ),
			HasSavedPosition = false,
			HasSavedSize = false,
		};

		WindowPresetPolicy.ApplyCapturedBounds(
			cfg,
			WindowPresetKeys.ProfileManager,
			posX: 80,
			posY: 90,
			dipW: 1120,
			dipH: 720,
			minW: 640,
			minH: 440,
			isProgrammaticSize: true,
			out bool updated );

		Assert.True( updated );
		Assert.False( cfg.HasSavedSize );
		Assert.Equal( 1000, cfg.PositionAndSize.z );
		Assert.Equal( 600, cfg.PositionAndSize.w );
	}

	[Fact]
	public void ApplyCapturedBounds_RecordsUserResize_WhenAboveMinimumAndNotProgrammatic()
	{
		WindowConfigData cfg = new()
		{
			PositionAndSize = ( 0, 0, 1000, 600 ),
			HasSavedSize = false,
		};

		WindowPresetPolicy.ApplyCapturedBounds(
			cfg,
			WindowPresetKeys.ProfileManager,
			posX: 25,
			posY: 35,
			dipW: 1240,
			dipH: 780,
			minW: 640,
			minH: 440,
			isProgrammaticSize: false,
			out bool updated );

		Assert.True( updated );
		Assert.True( cfg.HasSavedSize );
		Assert.True( cfg.HasSavedPosition );
		Assert.Equal( ( 25, 35, 1240, 780 ), ( cfg.PositionAndSize.x, cfg.PositionAndSize.y, cfg.PositionAndSize.z, cfg.PositionAndSize.w ) );
	}

	[Fact]
	public void ClampToWorkArea_ClampsOversizedBoundsIntoDisplayWorkArea()
	{
		ResolvedWindowBounds clamped = WindowPresetPolicy.ClampToWorkArea(
			currentX: 100,
			currentY: 100,
			desiredX: 1800,
			desiredY: 1000,
			hasSavedPosition: true,
			physicalWidth: 2400,
			physicalHeight: 1400,
			workX: 0,
			workY: 0,
			workWidth: 1920,
			workHeight: 1080 );

		Assert.Equal( 1920, clamped.Width );
		Assert.Equal( 1080, clamped.Height );
		Assert.Equal( 0, clamped.X );
		Assert.Equal( 0, clamped.Y );
	}

	[Fact]
	public void MinimumDimensionsFor_ReflectsPlatformForStatusMinimal()
	{
		Assert.Equal( ( 560, 140 ), WindowPresetPolicy.MinimumDimensionsFor( WindowPresetKeys.StatusDialogViewMinimal, isWindows: true ) );
		Assert.Equal( ( 560, 320 ), WindowPresetPolicy.MinimumDimensionsFor( WindowPresetKeys.StatusDialogViewMinimal, isWindows: false ) );
	}

	[Fact]
	public void DipAndPhysicalConversions_ScaleCorrectly()
	{
		int physical = WindowPresetPolicy.DipToPhysical( 500, 1.5 );
		Assert.Equal( 750, physical );
		Assert.Equal( 500, WindowPresetPolicy.PhysicalToDip( physical, 1.5 ) );
	}
}
