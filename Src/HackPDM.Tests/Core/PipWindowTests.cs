using HackPDM.Windowing;

namespace HackPDM.Tests.Core;

public sealed class PipWindowTests
{
	[Fact]
	public void PipPresenterPolicy_UsesResizableAlwaysOnTopOverlappedWindow()
	{
		PipPresenterSpec policy = WindowPresetRules.PipPresenterPolicy;

		Assert.Equal( WindowKind.Overlapped, policy.Kind );
		Assert.True( policy.IsAlwaysOnTop );
		Assert.True( policy.IsResizable );
		Assert.False( policy.IsMaximizable );
		Assert.False( policy.IsMinimizable );
		Assert.True( policy.HasBorder );
		Assert.True( policy.HasTitleBar );
	}

	[Theory]
	[InlineData( WindowKind.CompactOverlay, true )]
	[InlineData( WindowKind.CompactOverlay, false )]
	[InlineData( WindowKind.FullScreen, true )]
	[InlineData( WindowKind.Default, false )]
	public void BuildPreset_PipWindow_AlwaysForcesOverlappedAndUnmaximized(
		WindowKind savedKind,
		bool supportsUnconstrainedPopups )
	{
		WindowConfigData saved = new()
		{
			Title = "Preview — part.sldprt",
			PositionAndSize = ( 120, 80, 640, 480 ),
			HasSavedPosition = true,
			HasSavedSize = true,
			IsMaximized = true,
			WindowKind = savedKind,
		};
		WindowConfigData fallback = new()
		{
			Title = "Preview",
			PositionAndSize = ( 0, 0, 420, 320 ),
			IsMaximized = true,
			WindowKind = WindowKind.CompactOverlay,
		};

		ResolvedPresetSpec spec = WindowPresetRules.BuildPreset(
			WindowPresetKeys.PipWindow, saved, fallback, supportsUnconstrainedPopups );

		Assert.Equal( WindowKind.Overlapped, spec.Kind );
		Assert.False( spec.IsMaximized );
		Assert.Equal( "Preview — part.sldprt", spec.Title );
		Assert.Equal( 640, spec.Width );
		Assert.Equal( 480, spec.Height );
		Assert.Equal( 120, spec.X );
		Assert.Equal( 80, spec.Y );
		Assert.True( spec.HasSavedPosition );
		Assert.True( spec.HasSavedSize );
		Assert.Equal( 260, spec.MinWidth );
		Assert.Equal( 200, spec.MinHeight );
	}

	[Fact]
	public void BuildPreset_PipWindow_FallsBackFromUndersizedSavedDimensions()
	{
		WindowConfigData saved = new()
		{
			PositionAndSize = ( 50, 60, 180, 120 ),
			HasSavedPosition = true,
			HasSavedSize = true,
			WindowKind = WindowKind.CompactOverlay,
		};
		WindowConfigData fallback = new()
		{
			Title = "Preview",
			PositionAndSize = ( 0, 0, 420, 320 ),
		};

		ResolvedPresetSpec spec = WindowPresetRules.BuildPreset(
			WindowPresetKeys.PipWindow, saved, fallback, supportsUnconstrainedPopups: true );

		Assert.Equal( WindowKind.Overlapped, spec.Kind );
		Assert.False( spec.HasSavedSize );
		Assert.Equal( 420, spec.Width );
		Assert.Equal( 320, spec.Height );
	}

	[Fact]
	public void BuildPreset_NonPipWindow_PreservesSavedKindAndMaximizedState()
	{
		WindowConfigData saved = new()
		{
			Title = "Saved",
			PositionAndSize = ( 40, 50, 960, 640 ),
			HasSavedPosition = true,
			HasSavedSize = true,
			IsMaximized = true,
			WindowKind = WindowKind.FullScreen,
		};

		ResolvedPresetSpec spec = WindowPresetRules.BuildPreset(
			WindowPresetKeys.HackFileManager, saved, fallback: null, supportsUnconstrainedPopups: true );

		Assert.Equal( WindowKind.FullScreen, spec.Kind );
		Assert.True( spec.IsMaximized );
	}

	[Fact]
	public void ApplyCapturedBounds_PipWindow_PersistsUserResizeAndIgnoresUndersized()
	{
		(int minW, int minH) = WindowPresetRules.MinimumDimensionsFor( WindowPresetKeys.PipWindow );
		WindowConfigData cfg = new()
		{
			PositionAndSize = ( 0, 0, 420, 320 ),
		};

		WindowPresetRules.ApplyCapturedBounds(
			cfg, WindowPresetKeys.PipWindow, 100, 120, minW - 1, minH, minW, minH,
			isProgrammaticSize: false, out bool ignored );
		Assert.False( ignored );
		Assert.False( cfg.HasSavedSize );

		WindowPresetRules.ApplyCapturedBounds(
			cfg, WindowPresetKeys.PipWindow, 100, 120, 580, 410, minW, minH,
			isProgrammaticSize: false, out bool updated );
		Assert.True( updated );
		Assert.True( cfg.HasSavedPosition );
		Assert.True( cfg.HasSavedSize );
		Assert.Equal( ( 100, 120, 580, 410 ), cfg.PositionAndSize );
	}
}