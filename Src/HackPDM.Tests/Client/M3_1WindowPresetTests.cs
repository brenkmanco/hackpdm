using HackPDM.Windowing;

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

		ResolvedPresetSpec spec = WindowPresetRules.BuildPreset( WindowPresetKeys.ProfileManager, saved, fallback, isWindows: false );

		Assert.Equal( "Custom Title", spec.Title );
		Assert.False( spec.HasSavedSize );
		Assert.True( spec.HasSavedPosition );
		Assert.Equal( 50, spec.X );
		Assert.Equal( 60, spec.Y );
		Assert.Equal( 1000, spec.Width );
		Assert.Equal( 600, spec.Height );
		Assert.False( spec.IsMaximized );
	}

	[Theory]
	[InlineData( 10, 20, true, 120, 140, 1120, 720, true, true, 120, 140, 1000, 600 )]
	[InlineData( 0, 0, false, 80, 90, 1120, 720, true, false, 80, 90, 1000, 600 )]
	[InlineData( 0, 0, false, 25, 35, 1240, 780, false, true, 25, 35, 1240, 780 )]
	public void ApplyCapturedBounds_HandlesProgrammaticDrawerAndUserResizes(
		int initX, int initY, bool initHasSavedSize,
		int posX, int posY, int dipW, int dipH, bool isProgrammatic,
		bool expectedHasSavedSize, int expX, int expY, int expW, int expH )
	{
		WindowConfigData cfg = new()
		{
			PositionAndSize = ( initX, initY, 1000, 600 ),
			HasSavedPosition = false,
			HasSavedSize = initHasSavedSize,
		};

		if( isProgrammatic )
			Assert.True( WindowPresetRules.MatchesProgrammaticSize( ( dipW, dipH ), dipW, dipH ) );

		WindowPresetRules.ApplyCapturedBounds(
			cfg, WindowPresetKeys.ProfileManager,
			posX, posY, dipW, dipH,
			minW: 640, minH: 440,
			isProgrammaticSize: isProgrammatic,
			out bool updated );

		Assert.True( updated );
		Assert.True( cfg.HasSavedPosition );
		Assert.Equal( expectedHasSavedSize, cfg.HasSavedSize );
		Assert.Equal( expX, cfg.PositionAndSize.x );
		Assert.Equal( expY, cfg.PositionAndSize.y );
		Assert.Equal( expW, cfg.PositionAndSize.z );
		Assert.Equal( expH, cfg.PositionAndSize.w );
	}

	[Fact]
	public void ClampToWorkArea_ClampsOversizedBoundsIntoDisplayWorkArea()
	{
		ResolvedWindowBounds clamped = WindowPresetRules.ClampToWorkArea(
			currentX: 100, currentY: 100, desiredX: 1800, desiredY: 1000,
			hasSavedPosition: true, physicalWidth: 2400, physicalHeight: 1400,
			workX: 0, workY: 0, workWidth: 1920, workHeight: 1080 );

		Assert.Equal( 0, clamped.X );
		Assert.Equal( 0, clamped.Y );
		Assert.Equal( 1920, clamped.Width );
		Assert.Equal( 1080, clamped.Height );
	}

	[Fact]
	public void MinimumDimensionsFor_ReflectsPlatformForStatusMinimal()
	{
		Assert.Equal( ( 560, 140 ), WindowPresetRules.MinimumDimensionsFor( WindowPresetKeys.StatusDialogViewMinimal, isWindows: true ) );
		Assert.Equal( ( 560, 320 ), WindowPresetRules.MinimumDimensionsFor( WindowPresetKeys.StatusDialogViewMinimal, isWindows: false ) );
	}

	[Fact]
	public void DipAndPhysicalConversions_ScaleCorrectly()
	{
		int physical = WindowPresetRules.DipToPhysical( 500, 1.5 );
		Assert.Equal( 750, physical );
		Assert.Equal( 500, WindowPresetRules.PhysicalToDip( physical, 1.5 ) );
	}
}
