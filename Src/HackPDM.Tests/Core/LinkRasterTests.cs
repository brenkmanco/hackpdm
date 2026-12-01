using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;

using HackPDM.Core.Graph;

using Xunit;

namespace HackPDM.Tests.Core;

public class LinkRasterTests
{
	private const uint White = 0xFFFFFFFF, Red = 0xFFFF0000, Clear = 0x00000000;

	private static EdgeRoute Route( double fromX, double fromY, double toX, double toY, int parent = 1, int child = 2 )
		=> new( new GraphEdge( parent, child ), fromX, fromY, toX, toY );

	private static LinkRasterRequest Request( IReadOnlyList<EdgeRoute> routes, double scale = 1, LinkStyle style = LinkStyle.Curve, IReadOnlyList<RasterBox>? boxes = null )
		=> new( routes, style, 0, 0, 100, 50, scale, 2, White, Clear, boxes );

	private static byte Alpha( LinkRasterImage image, int x, int y ) => image.Bgra[ ( y * image.Width + x ) * 4 + 3 ];

	[Fact]
	public void Render_SizeFollowsAreaAndScale()
	{
		LinkRasterImage image = LinkRaster.Render( Request( [], scale: 2 ) );

		Assert.Equal( 200, image.Width );
		Assert.Equal( 100, image.Height );
		Assert.Equal( 200 * 100 * 4, image.Bgra.Length );
		Assert.All( image.Bgra, b => Assert.Equal( 0, b ) );
	}

	[Fact]
	public void Render_SizeIsCappedAtMaxSide()
	{
		LinkRasterImage image = LinkRaster.Render( Request( [], scale: 1000 ) );

		Assert.Equal( LinkRaster.MaxSide, image.Width );
		Assert.Equal( LinkRaster.MaxSide, image.Height );
	}

	[Fact]
	public void Render_DrawsAlongTheLinkAndNowhereElse()
	{
		// a straight horizontal link: the curve's control points stay on y = 25
		LinkRasterImage image = LinkRaster.Render( Request( [ Route( 10, 25, 90, 25 ) ] ) );

		Assert.True( Alpha( image, 50, 25 ) > 200 );
		Assert.True( Alpha( image, 15, 25 ) > 200 );
		Assert.Equal( 0, Alpha( image, 50, 5 ) );
		Assert.Equal( 0, Alpha( image, 50, 45 ) );
		Assert.Equal( 0, Alpha( image, 5, 25 ) );
	}

	[Fact]
	public void Render_ElbowGoesThroughTheMiddleColumn()
	{
		LinkRasterImage image = LinkRaster.Render( Request( [ Route( 10, 10, 90, 40, parent: 1, child: 2 ) ], style: LinkStyle.Elbow ) );

		// horizontal from the parent, vertical somewhere in the middle, horizontal into the child
		Assert.True( Alpha( image, 20, 10 ) > 200 );
		Assert.True( Alpha( image, 80, 40 ) > 200 );
		int middleColumns = Enumerable.Range( 30, 41 ).Count( x => Alpha( image, x, 25 ) > 100 );
		Assert.InRange( middleColumns, 1, 4 );
	}

	[Fact]
	public void Render_IsPremultiplied()
	{
		LinkRasterRequest request = Request( [ Route( 10, 25, 90, 25 ) ] ) with { LineColor = 0x80FF0000 };
		LinkRasterImage image = LinkRaster.Render( request );

		for( int i = 0; i < image.Bgra.Length; i += 4 )
		{
			byte b = image.Bgra[ i ], g = image.Bgra[ i + 1 ], r = image.Bgra[ i + 2 ], a = image.Bgra[ i + 3 ];
			Assert.True( r <= a && g <= a && b <= a, $"pixel {i / 4}: rgb above alpha" );
			Assert.Equal( 0, g );
		}
		Assert.InRange( Alpha( image, 50, 25 ), 100, 130 );
	}

	[Fact]
	public void Render_BoxesAreFilledOverTheLinks()
	{
		RasterBox box = new( 40, 15, 20, 20, Red );
		LinkRasterImage image = LinkRaster.Render( Request( [ Route( 10, 25, 90, 25 ) ], boxes: [ box ] ) );
		int o = ( 25 * image.Width + 50 ) * 4;

		Assert.Equal( (byte)0, image.Bgra[ o ] );
		Assert.Equal( (byte)0, image.Bgra[ o + 1 ] );
		Assert.Equal( (byte)255, image.Bgra[ o + 2 ] );
		Assert.Equal( (byte)255, image.Bgra[ o + 3 ] );
	}

	[Fact]
	public void Render_TinyBoxStillShowsAPixel()
	{
		RasterBox box = new( 50, 25, 0.2, 0.2, Red );
		LinkRasterImage image = LinkRaster.Render( Request( [], boxes: [ box ] ) );

		Assert.Equal( 255, Alpha( image, 50, 25 ) );
	}

	[Fact]
	public void Render_LinksFarOutsideTheAreaCostNothingAndDrawNothing()
	{
		LinkRasterImage image = LinkRaster.Render( Request( [ Route( 1000, 1000, 2000, 1100 ), Route( -500, -500, -100, -400 ) ] ) );

		Assert.All( image.Bgra, b => Assert.Equal( 0, b ) );
	}

	[Fact]
	public void Render_GridIsDrawnUnderTheLinksAndLeftOutWhenTooDense()
	{
		LinkRasterRequest request = Request( [ Route( 0, 20, 100, 20 ) ] ) with { GridSpacing = 10, GridColor = Red };
		LinkRasterImage image = LinkRaster.Render( request );

		// grid lines at multiples of 10, nothing between them
		Assert.Equal( 255, Alpha( image, 30, 5 ) );
		Assert.Equal( 255, Alpha( image, 5, 30 ) );
		Assert.Equal( 0, Alpha( image, 35, 35 ) );
		// where a link covers the grid, the link's white shows, not the red grid
		int o = ( 20 * image.Width + 30 ) * 4;
		Assert.True( image.Bgra[ o + 1 ] > 200, "link over the grid" );

		LinkRasterImage dense = LinkRaster.Render( request with { Routes = [], Scale = 0.5 } );
		Assert.All( dense.Bgra, b => Assert.Equal( 0, b ) );
	}

	[Fact]
	public void Render_Cancelled_Throws()
	{
		using CancellationTokenSource cts = new();
		cts.Cancel();

		Assert.ThrowsAny<OperationCanceledException>( () => LinkRaster.Render( Request( [ Route( 10, 25, 90, 25 ) ] ), cts.Token ) );
	}

	[Fact]
	public void Render_DenseLayeredGraph_IsQuick()
	{
		// 20 layers of 100 files, each file linked to every file in the next layer: 190,000 links
		List<EdgeRoute> routes = new( 190_000 );
		for( int layer = 0; layer < 19; layer++ )
			for( int a = 0; a < 100; a++ )
				for( int b = 0; b < 100; b++ )
					routes.Add( Route( layer * 300 + 200, a * 90 + 30, ( layer + 1 ) * 300, b * 90 + 30, layer * 100 + a, ( layer + 1 ) * 100 + b ) );
		LinkRasterRequest request = new( routes, LinkStyle.Curve, 0, 0, 6000, 9000, 0.15, 2, White, Clear );

		Stopwatch sw = Stopwatch.StartNew();
		LinkRasterImage image = LinkRaster.Render( request );

		Assert.Equal( 900, image.Width );
		Assert.Equal( 1350, image.Height );
		Assert.True( sw.ElapsedMilliseconds < 15_000, $"took {sw.ElapsedMilliseconds} ms" );
	}

	[Fact]
	public void LinkPath_CurveAndElbow_StartAtTheParentAndEndAtTheChild()
	{
		EdgeRoute r = Route( 10, 20, 200, 80 ) with { BendPoints = [ ( 100, 50 ) ] };
		foreach( LinkStyle style in Enum.GetValues<LinkStyle>() )
		{
			Recorder rec = new();
			LinkPath.Write( r, style, rec );

			Assert.Equal( ( 10, 20 ), rec.Start );
			Assert.Equal( ( 200, 80 ), rec.End );
		}
	}

	private sealed class Recorder : ILinkPathSink
	{
		public (double X, double Y) Start { get; private set; }
		public (double X, double Y) End { get; private set; }
		public void MoveTo( double x, double y ) => Start = End = ( x, y );
		public void LineTo( double x, double y ) => End = ( x, y );
		public void CubicTo( double x1, double y1, double x2, double y2, double x3, double y3 ) => End = ( x3, y3 );
		public void QuadTo( double x1, double y1, double x2, double y2 ) => End = ( x2, y2 );
	}
}
