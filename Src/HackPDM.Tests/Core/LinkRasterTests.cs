namespace HackPDM.Tests.Core;

public sealed class LinkRasterTests
{
	[Theory]
	[InlineData( 0, 1.0, 1 )]
	[InlineData( -50, 2.0, 1 )]
	[InlineData( 10.2, 1.0, 11 )]
	[InlineData( 100, 0.5, 50 )]
	[InlineData( 10_000, 2.0, LinkRaster.MaxSide )]
	public void PixelSize_ClampsBetweenOneAndMaxSide( double layoutSize, double scale, int expected )
		=> Assert.Equal( expected, LinkRaster.PixelSize( layoutSize, scale ) );

	[Fact]
	public void Render_EmptyRoutesWithoutGridOrBoxes_ReturnsZeroedBgraBuffer()
	{
		LinkRasterRequest request = new(
			Routes: [],
			Style: LinkStyle.Curve,
			X: 0,
			Y: 0,
			Width: 40,
			Height: 20,
			Scale: 1.0,
			Thickness: 2.0,
			LineColor: 0xFF336699,
			GlowColor: 0x40336699 );

		LinkRasterImage image = LinkRaster.Render( request );

		Assert.Equal( 40, image.Width );
		Assert.Equal( 20, image.Height );
		Assert.Equal( 40 * 20 * 4, image.Bgra.Length );
		Assert.All( image.Bgra, b => Assert.Equal( 0, b ) );
	}

	[Fact]
	public void Render_CanceledToken_ThrowsOperationCanceledException()
	{
		EdgeRoute[] manyRoutes =
		[
			.. Enumerable.Range( 0, 600 ).Select( i =>
				new EdgeRoute( new GraphEdge( i + 1, i + 1000 ), 10, 10, 90, 50 ) ),
		];
		LinkRasterRequest request = new(
			Routes: manyRoutes,
			Style: LinkStyle.Curve,
			X: 0,
			Y: 0,
			Width: 100,
			Height: 60,
			Scale: 1.0,
			Thickness: 1.5,
			LineColor: 0xFFFFFFFF,
			GlowColor: 0x80FFFFFF );

		Assert.Throws<OperationCanceledException>( () => LinkRaster.Render( request, TestKit.Canceled ) );
	}

	[Theory]
	[InlineData( LinkStyle.Curve, 1.0 )]
	[InlineData( LinkStyle.Curve, 3.0 )]
	[InlineData( LinkStyle.Elbow, 1.5 )]
	[InlineData( LinkStyle.GlowCurve, 2.0 )]
	public void Render_DrawsValidPremultipliedBgraPixels_ForAllLinkStyles( LinkStyle style, double thickness )
	{
		EdgeRoute route = new( new GraphEdge( 1, 2 ), 10, 20, 170, 80 );
		LinkRasterRequest request = new(
			Routes: [ route ],
			Style: style,
			X: 0,
			Y: 0,
			Width: 180,
			Height: 100,
			Scale: 1.0,
			Thickness: thickness,
			LineColor: 0xFFE04020,
			GlowColor: 0x6040A0FF );

		LinkRasterImage image = LinkRaster.Render( request );

		Assert.Equal( 180, image.Width );
		Assert.Equal( 100, image.Height );
		int litPixels = CountNonTransparentPixels( image.Bgra );
		Assert.True( litPixels > 20, $"Expected >20 lit pixels for {style}, got {litPixels}." );
		AssertValidPremultipliedBgra( image.Bgra );
	}

	[Fact]
	public void Render_GlowCurve_ProducesWiderCoverageThanPlainCurve()
	{
		EdgeRoute route = new( new GraphEdge( 1, 2 ), 10, 50, 170, 50 );
		LinkRasterRequest curveRequest = new(
			Routes: [ route ],
			Style: LinkStyle.Curve,
			X: 0,
			Y: 0,
			Width: 180,
			Height: 100,
			Scale: 1.0,
			Thickness: 2.0,
			LineColor: 0xFFFF0000,
			GlowColor: 0x8000FF00 );
		LinkRasterRequest glowRequest = curveRequest with { Style = LinkStyle.GlowCurve };

		LinkRasterImage plain = LinkRaster.Render( curveRequest );
		LinkRasterImage glow = LinkRaster.Render( glowRequest );

		Assert.True( CountNonTransparentPixels( glow.Bgra ) > CountNonTransparentPixels( plain.Bgra ) );
	}

	[Fact]
	public void Render_RoutedBendPointsAndSteepBackEdges_RenderWithoutOutOfBounds()
	{
		EdgeRoute routed = new( new GraphEdge( 10, 20 ), 150, 80, 30, 10 )
		{
			BendPoints = [ (120, 40), (60, 40), (60, 10) ],
		};
		EdgeRoute steep = new( new GraphEdge( 20, 30 ), 90, 5, 92, 95 );

		LinkRasterRequest request = new(
			Routes: [ routed, steep ],
			Style: LinkStyle.Elbow,
			X: 0,
			Y: 0,
			Width: 180,
			Height: 100,
			Scale: 1.0,
			Thickness: 2.0,
			LineColor: 0xFF00C080,
			GlowColor: 0 );

		LinkRasterImage image = LinkRaster.Render( request );
		Assert.True( CountNonTransparentPixels( image.Bgra ) > 30 );
		AssertValidPremultipliedBgra( image.Bgra );
	}

	[Fact]
	public void Render_OffscreenDirectRoute_IsCulled()
	{
		EdgeRoute offscreen = new( new GraphEdge( 1, 2 ), 10, 500, 150, 520 );
		LinkRasterRequest request = new(
			Routes: [ offscreen ],
			Style: LinkStyle.Curve,
			X: 0,
			Y: 0,
			Width: 100,
			Height: 100,
			Scale: 1.0,
			Thickness: 2.0,
			LineColor: 0xFFFFFFFF,
			GlowColor: 0 );

		LinkRasterImage image = LinkRaster.Render( request );
		Assert.Equal( 0, CountNonTransparentPixels( image.Bgra ) );
	}

	[Fact]
	public void Render_GridUnder_DrawsOnlyWhenSpacingAndAlphaAllow_AndStaysUnderOpaqueLinks()
	{
		EdgeRoute horizontal = new( new GraphEdge( 1, 2 ), 0, 20, 60, 20 );
		LinkRasterRequest withGrid = new(
			Routes: [ horizontal ],
			Style: LinkStyle.Elbow,
			X: 0,
			Y: 0,
			Width: 60,
			Height: 60,
			Scale: 1.0,
			Thickness: 2.0,
			LineColor: 0xFFFF0000,
			GlowColor: 0,
			GridSpacing: 20,
			GridColor: 0x800000FF );

		LinkRasterImage gridImage = LinkRaster.Render( withGrid );

		// Grid line at x = 20, y = 5 (no link there) should be blue grid color.
		int gridPixelOffset = ( 5 * gridImage.Width + 20 ) * 4;
		Assert.True( gridImage.Bgra[ gridPixelOffset ] > 0 );
		Assert.Equal( 0, gridImage.Bgra[ gridPixelOffset + 2 ] );
		Assert.Equal( 0x80, gridImage.Bgra[ gridPixelOffset + 3 ] );

		// Opaque red link pixel at x = 20, y = 20 must remain pure red, not overwritten by blue grid.
		int linkPixelOffset = ( 20 * gridImage.Width + 20 ) * 4;
		Assert.Equal( 0, gridImage.Bgra[ linkPixelOffset ] );
		Assert.Equal( 0xFF, gridImage.Bgra[ linkPixelOffset + 2 ] );
		Assert.Equal( 0xFF, gridImage.Bgra[ linkPixelOffset + 3 ] );

		// GridSpacing * Scale < 6 skips grid completely.
		LinkRasterImage denseSkipped = LinkRaster.Render( withGrid with { Routes = [], GridSpacing = 5, Scale = 1.0 } );
		Assert.Equal( 0, CountNonTransparentPixels( denseSkipped.Bgra ) );

		// Zero-alpha GridColor skips grid completely.
		LinkRasterImage zeroAlphaSkipped = LinkRaster.Render( withGrid with { Routes = [], GridColor = 0x00112233 } );
		Assert.Equal( 0, CountNonTransparentPixels( zeroAlphaSkipped.Bgra ) );
	}

	[Fact]
	public void Render_Boxes_DrawsFillAndOutlineOverLinks_AndHandlesTinyAndClippedBoxes()
	{
		EdgeRoute route = new( new GraphEdge( 1, 2 ), 0, 25, 80, 25 );
		RasterBox mainBox = new( X: 10, Y: 10, Width: 30, Height: 30, Fill: 0xFF102030, Outline: 0xFFFFFFFF, OutlineWidth: 2 );
		RasterBox tinyBox = new( X: 60.2, Y: 40.2, Width: 0.1, Height: 0.1, Fill: 0xFF00FF00 );
		RasterBox clippedBox = new( X: -10, Y: -10, Width: 15, Height: 15, Fill: 0xFF0000FF );

		LinkRasterRequest request = new(
			Routes: [ route ],
			Style: LinkStyle.Curve,
			X: 0,
			Y: 0,
			Width: 80,
			Height: 60,
			Scale: 1.0,
			Thickness: 2.0,
			LineColor: 0xFFFF0000,
			GlowColor: 0,
			Boxes: [ mainBox, tinyBox, clippedBox ] );

		LinkRasterImage image = LinkRaster.Render( request );

		// Inside mainBox interior (25, 25) should be box fill (0x30, 0x20, 0x10, 0xFF), covering the red link under it.
		int interior = ( 25 * image.Width + 25 ) * 4;
		Assert.Equal( 0x30, image.Bgra[ interior ] );
		Assert.Equal( 0x20, image.Bgra[ interior + 1 ] );
		Assert.Equal( 0x10, image.Bgra[ interior + 2 ] );
		Assert.Equal( 0xFF, image.Bgra[ interior + 3 ] );

		// Outline on top edge of mainBox (15, 10) should be white.
		int outline = ( 10 * image.Width + 15 ) * 4;
		Assert.Equal( 0xFF, image.Bgra[ outline ] );
		Assert.Equal( 0xFF, image.Bgra[ outline + 1 ] );
		Assert.Equal( 0xFF, image.Bgra[ outline + 2 ] );
		Assert.Equal( 0xFF, image.Bgra[ outline + 3 ] );

		// Tiny box (<1px) still renders at least 1 green pixel at (60, 40).
		int tiny = ( 40 * image.Width + 60 ) * 4;
		Assert.Equal( 0x00, image.Bgra[ tiny ] );
		Assert.Equal( 0xFF, image.Bgra[ tiny + 1 ] );
		Assert.Equal( 0x00, image.Bgra[ tiny + 2 ] );
		Assert.Equal( 0xFF, image.Bgra[ tiny + 3 ] );

		// Clipped box covers corner (0, 0) safely in blue.
		Assert.Equal( 0xFF, image.Bgra[ 0 ] );
		Assert.Equal( 0xFF, image.Bgra[ 3 ] );
		AssertValidPremultipliedBgra( image.Bgra );
	}

	private static int CountNonTransparentPixels( byte[] bgra )
	{
		int count = 0;
		for( int o = 3; o < bgra.Length; o += 4 ) {
			if( bgra[ o ] > 0 ) {
				count++;
			}
		}
		return count;
	}

	private static void AssertValidPremultipliedBgra( byte[] bgra )
	{
		for( int o = 0; o < bgra.Length; o += 4 ) {
			byte a = bgra[ o + 3 ];
			Assert.True( bgra[ o ] <= a, $"Blue {bgra[ o ]} exceeded alpha {a} at byte {o}." );
			Assert.True( bgra[ o + 1 ] <= a, $"Green {bgra[ o + 1 ]} exceeded alpha {a} at byte {o}." );
			Assert.True( bgra[ o + 2 ] <= a, $"Red {bgra[ o + 2 ]} exceeded alpha {a} at byte {o}." );
		}
	}
}