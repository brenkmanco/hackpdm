using System.Buffers;
using System.Runtime.CompilerServices;

namespace HackPDM.Core.Graph;

/// <summary>What <see cref="LinkRaster.Render"/> draws.</summary>
/// <param name="Routes">The links; ones outside the area cost almost nothing.</param>
/// <param name="Style">How links are shaped (<see cref="LinkPath"/>).</param>
/// <param name="X">The area's left edge, in layout coordinates.</param>
/// <param name="Y">The area's top edge, in layout coordinates.</param>
/// <param name="Width">The area's width, in layout coordinates.</param>
/// <param name="Height">The area's height, in layout coordinates.</param>
/// <param name="Scale">Pixels per layout unit.</param>
/// <param name="Thickness">The line width, in layout units.</param>
/// <param name="LineColor">ARGB of the lines.</param>
/// <param name="GlowColor">ARGB of the soft glow under <see cref="LinkStyle.GlowCurve"/> lines.</param>
/// <param name="Boxes">Filled rectangles drawn over the links (the overview's boxes); none when null.</param>
/// <param name="GridSpacing">Background grid spacing, in layout units; 0 for no grid. Left out where its lines would be under 6 pixels apart.</param>
/// <param name="GridColor">ARGB of the grid lines, drawn under the links.</param>
public sealed record LinkRasterRequest(
	IReadOnlyList<EdgeRoute> Routes,
	LinkStyle Style,
	double X,
	double Y,
	double Width,
	double Height,
	double Scale,
	double Thickness,
	uint LineColor,
	uint GlowColor,
	IReadOnlyList<RasterBox>? Boxes = null,
	double GridSpacing = 0,
	uint GridColor = 0 );

/// <summary>A filled rectangle for <see cref="LinkRasterRequest.Boxes"/>, in layout coordinates.</summary>
/// <param name="Fill">ARGB fill.</param>
/// <param name="Outline">ARGB outline; 0 for none.</param>
/// <param name="OutlineWidth">The outline's width, in layout units.</param>
public readonly record struct RasterBox( double X, double Y, double Width, double Height, uint Fill, uint Outline = 0, double OutlineWidth = 0 );

/// <summary>Drawn links: <paramref name="Bgra"/> holds premultiplied BGRA pixels, row by row.</summary>
public sealed record LinkRasterImage( int Width, int Height, byte[] Bgra );

/// <summary>
/// Draws links into a pixel buffer, off the UI thread. A graph with hundreds of thousands of links can't be
/// drawn as vector shapes every frame (one shape per link means as many elements; one shape for all of
/// them makes the renderer stroke one enormous overlapping path, which took minutes per frame), so the
/// graph view draws them once into an image and shows that.
/// </summary>
public static class LinkRaster
{
	/// <summary>The largest image side, in pixels.</summary>
	public const int MaxSide = 4096;

	/// <summary>The pixel size of <paramref name="layoutSize"/> at <paramref name="scale"/>, within 1..<see cref="MaxSide"/>.</summary>
	public static int PixelSize( double layoutSize, double scale ) => (int)Math.Clamp( Math.Ceiling( layoutSize * scale ), 1, MaxSide );

	/// <summary>Draws <paramref name="request"/>'s links.</summary>
	/// <exception cref="OperationCanceledException"><paramref name="token"/> was cancelled.</exception>
	public static LinkRasterImage Render( LinkRasterRequest request, CancellationToken token = default )
	{
		LinkRasterRequest q = request;
		int w = PixelSize( q.Width, q.Scale ), h = PixelSize( q.Height, q.Scale );
		int pixelCount = w * h;
		token.ThrowIfCancellationRequested();
		byte[] bgra = q.Routes.Count == 0
			? new byte[ pixelCount * 4 ]
			: RasterizeLinks( q, w, h, pixelCount, token );
		if( q.GridSpacing > 0 && q.GridSpacing * q.Scale >= 6 && q.GridColor >> 24 != 0 )
			GridUnder( bgra, w, h, q );
		if( q.Boxes is { Count: > 0 } boxes )
		{
			foreach( RasterBox b in boxes )
			{
				double x0 = ( b.X - q.X ) * q.Scale, y0 = ( b.Y - q.Y ) * q.Scale;
				double x1 = x0 + b.Width * q.Scale, y1 = y0 + b.Height * q.Scale;
				FillRect( bgra, w, h, x0, y0, x1, y1, b.Fill );
				if( b.Outline >> 24 != 0 && b.OutlineWidth > 0 )
				{
					double t = Math.Max( 1, b.OutlineWidth * q.Scale );
					FillRect( bgra, w, h, x0, y0, x1, y0 + t, b.Outline );
					FillRect( bgra, w, h, x0, y1 - t, x1, y1, b.Outline );
					FillRect( bgra, w, h, x0, y0, x0 + t, y1, b.Outline );
					FillRect( bgra, w, h, x1 - t, y0, x1, y1, b.Outline );
				}
			}
		}
		return new LinkRasterImage( w, h, bgra );
	}

	private static byte[] RasterizeLinks( LinkRasterRequest q, int w, int h, int pixelCount, CancellationToken token )
	{
		byte[] line = ArrayPool<byte>.Shared.Rent( pixelCount );
		byte[]? glow = null;
		try
		{
			Array.Clear( line, 0, pixelCount );
			double lineWidthPx = q.Thickness * q.Scale;
			Rasterizer lines = new( line, w, h, q.X, q.Y, q.Scale, lineWidthPx );
			Rasterizer? glows = null;
			double maxWidthPx = lineWidthPx;
			if( q.Style == LinkStyle.GlowCurve )
			{
				glow = ArrayPool<byte>.Shared.Rent( pixelCount );
				Array.Clear( glow, 0, pixelCount );
				maxWidthPx = lineWidthPx * 4;
				glows = new Rasterizer( glow, w, h, q.X, q.Y, q.Scale, maxWidthPx );
			}
			double padY = q.Scale > 0 ? ( maxWidthPx + 2 ) / q.Scale : double.PositiveInfinity;
			double minLayoutY = q.Y - padY;
			double maxLayoutY = q.Y + q.Height + padY;

			for( int i = 0; i < q.Routes.Count; i++ )
			{
				if( ( i & 511 ) == 0 )
					token.ThrowIfCancellationRequested();
				EdgeRoute r = q.Routes[ i ];
				if( r.BendPoints.Count == 0
					&& ( Math.Max( r.FromY, r.ToY ) < minLayoutY || Math.Min( r.FromY, r.ToY ) > maxLayoutY ) )
					continue;
				LinkPath.Write( r, q.Style, lines );
				if( glows is not null )
					LinkPath.Write( r, q.Style, glows );
			}
			token.ThrowIfCancellationRequested();
			return Compose( line, glow, pixelCount, q.LineColor, q.GlowColor );
		}
		finally
		{
			ArrayPool<byte>.Shared.Return( line );
			if( glow is not null )
				ArrayPool<byte>.Shared.Return( glow );
		}
	}

	/// <summary>Colors the coverage: the glow first, the lines over it.</summary>
	private static byte[] Compose( byte[] line, byte[]? glow, int pixelCount, uint lineColor, uint glowColor )
	{
		byte[] bgra = new byte[ pixelCount * 4 ];
		(int la, int lr, int lg, int lb) = Unpack( lineColor );
		(int ga, int gr, int gg, int gb) = Unpack( glowColor );
		for( int i = 0, o = 0; i < pixelCount; i++, o += 4 )
		{
			byte lv = line[ i ];
			byte gv = glow is null ? (byte)0 : glow[ i ];
			if( ( lv | gv ) == 0 )
				continue;
			int al = lv * la / 255;
			int ag = gv * ga / 255;
			if( ( al | ag ) == 0 )
				continue;
			// premultiplied: glow, then the line over it
			int keep = 255 - al;
			bgra[ o ] = (byte)( ( lb * al + gb * ag * keep / 255 ) / 255 );
			bgra[ o + 1 ] = (byte)( ( lg * al + gg * ag * keep / 255 ) / 255 );
			bgra[ o + 2 ] = (byte)( ( lr * al + gr * ag * keep / 255 ) / 255 );
			bgra[ o + 3 ] = (byte)( al + ag * keep / 255 );
		}
		return bgra;
	}

	/// <summary>Draws one-pixel grid lines at multiples of the spacing, under what is already drawn.</summary>
	private static void GridUnder( byte[] bgra, int w, int h, LinkRasterRequest q )
	{
		(int a, int r, int g, int b) = UnpackPremul( q.GridColor );
		void Under( int o )
		{
			// destination over: the grid shows only where the links leave room
			int keep = 255 - bgra[ o + 3 ];
			if( keep == 0 )
				return;
			bgra[ o ] = (byte)( bgra[ o ] + b * keep / 255 );
			bgra[ o + 1 ] = (byte)( bgra[ o + 1 ] + g * keep / 255 );
			bgra[ o + 2 ] = (byte)( bgra[ o + 2 ] + r * keep / 255 );
			bgra[ o + 3 ] = (byte)( bgra[ o + 3 ] + a * keep / 255 );
		}
		for( double x = Math.Ceiling( q.X / q.GridSpacing ) * q.GridSpacing; x < q.X + q.Width; x += q.GridSpacing )
		{
			int px = (int)( ( x - q.X ) * q.Scale );
			if( (uint)px < (uint)w )
				for( int y = 0; y < h; y++ )
					Under( ( y * w + px ) * 4 );
		}
		for( double y = Math.Ceiling( q.Y / q.GridSpacing ) * q.GridSpacing; y < q.Y + q.Height; y += q.GridSpacing )
		{
			int py = (int)( ( y - q.Y ) * q.Scale );
			if( (uint)py < (uint)h )
				for( int x = 0, o = py * w * 4; x < w; x++, o += 4 )
					Under( o );
		}
	}

	/// <summary>Paints an ARGB color over the pixels the rectangle covers (at least one pixel, so tiny boxes still show).</summary>
	private static void FillRect( byte[] bgra, int w, int h, double x0, double y0, double x1, double y1, uint color )
	{
		int left = Math.Max( 0, (int)Math.Floor( x0 ) ), top = Math.Max( 0, (int)Math.Floor( y0 ) );
		int right = Math.Min( w, Math.Max( left + 1, (int)Math.Ceiling( x1 ) ) ), bottom = Math.Min( h, Math.Max( top + 1, (int)Math.Ceiling( y1 ) ) );
		(int a, int r, int g, int b) = UnpackPremul( color );
		if( a == 0 || left >= right || top >= bottom )
			return;
		int keep = 255 - a;
		for( int y = top; y < bottom; y++ )
		{
			for( int x = left, o = ( y * w + left ) * 4; x < right; x++, o += 4 )
			{
				bgra[ o ] = (byte)( b + bgra[ o ] * keep / 255 );
				bgra[ o + 1 ] = (byte)( g + bgra[ o + 1 ] * keep / 255 );
				bgra[ o + 2 ] = (byte)( r + bgra[ o + 2 ] * keep / 255 );
				bgra[ o + 3 ] = (byte)( a + bgra[ o + 3 ] * keep / 255 );
			}
		}
	}

	[MethodImpl( MethodImplOptions.AggressiveInlining )]
	private static (int A, int R, int G, int B) Unpack( uint color )
		=> ( (int)( color >> 24 ), (int)( ( color >> 16 ) & 0xFF ), (int)( ( color >> 8 ) & 0xFF ), (int)( color & 0xFF ) );

	[MethodImpl( MethodImplOptions.AggressiveInlining )]
	private static (int A, int R, int G, int B) UnpackPremul( uint color )
	{
		(int a, int r, int g, int b) = Unpack( color );
		return ( a, r * a / 255, g * a / 255, b * a / 255 );
	}

	/// <summary>Draws paths as antialiased lines into a coverage buffer (0..255 per pixel).</summary>
	private sealed class Rasterizer( byte[] coverage, int width, int height, double layoutX, double layoutY, double scale, double widthPx ) : ILinkPathSink
	{
		// the line drawing puts pixel i's center at i; in the image pixel i spans i..i+1, so shift by half a pixel
		private readonly double _originX = layoutX + 0.5 / scale;
		private readonly double _originY = layoutY + 0.5 / scale;
		private double _x;
		private double _y;

		[MethodImpl( MethodImplOptions.AggressiveInlining )]
		private (double X, double Y) ToPx( double x, double y ) => ( ( x - _originX ) * scale, ( y - _originY ) * scale );

		public void MoveTo( double x, double y ) => ( _x, _y ) = ToPx( x, y );

		public void LineTo( double x, double y )
		{
			(double px, double py) = ToPx( x, y );
			Segment( _x, _y, px, py );
			_x = px;
			_y = py;
		}

		public void CubicTo( double x1, double y1, double x2, double y2, double x3, double y3 )
		{
			double ax = _x;
			double ay = _y;
			(double bx, double by) = ToPx( x1, y1 );
			(double cx, double cy) = ToPx( x2, y2 );
			(double dx, double dy) = ToPx( x3, y3 );
			_x = dx;
			_y = dy;
			if( OutsideTogether( ax, ay, bx, by, cx, cy, dx, dy ) )
				return;
			double length = Dist( ax, ay, bx, by ) + Dist( bx, by, cx, cy ) + Dist( cx, cy, dx, dy );
			int steps = (int)Math.Clamp( Math.Ceiling( length / 6 ), 1, 64 );
			double px = ax;
			double py = ay;
			for( int i = 1; i <= steps; i++ )
			{
				double t = (double)i / steps;
				double u = 1 - t;
				double a = u * u * u;
				double b = 3 * u * u * t;
				double c = 3 * u * t * t;
				double d = t * t * t;
				double nx = a * ax + b * bx + c * cx + d * dx;
				double ny = a * ay + b * by + c * cy + d * dy;
				Segment( px, py, nx, ny );
				px = nx;
				py = ny;
			}
		}

		public void QuadTo( double x1, double y1, double x2, double y2 )
		{
			double ax = _x;
			double ay = _y;
			(double bx, double by) = ToPx( x1, y1 );
			(double cx, double cy) = ToPx( x2, y2 );
			_x = cx;
			_y = cy;
			if( OutsideTogether( ax, ay, bx, by, cx, cy, cx, cy ) )
				return;
			double length = Dist( ax, ay, bx, by ) + Dist( bx, by, cx, cy );
			int steps = (int)Math.Clamp( Math.Ceiling( length / 6 ), 1, 16 );
			double px = ax;
			double py = ay;
			for( int i = 1; i <= steps; i++ )
			{
				double t = (double)i / steps;
				double u = 1 - t;
				double nx = u * u * ax + 2 * u * t * bx + t * t * cx;
				double ny = u * u * ay + 2 * u * t * by + t * t * cy;
				Segment( px, py, nx, ny );
				px = nx;
				py = ny;
			}
		}

		private static double Dist( double ax, double ay, double bx, double by )
		{
			double dx = bx - ax, dy = by - ay;
			return Math.Sqrt( dx * dx + dy * dy );
		}

		/// <summary>Whether every point lies past the same edge of the image (so nothing between them can show).</summary>
		private bool OutsideTogether( double ax, double ay, double bx, double by, double cx, double cy, double dx, double dy )
		{
			double pad = widthPx + 2;
			return ( ax < -pad && bx < -pad && cx < -pad && dx < -pad )
				|| ( ay < -pad && by < -pad && cy < -pad && dy < -pad )
				|| ( ax > width + pad && bx > width + pad && cx > width + pad && dx > width + pad )
				|| ( ay > height + pad && by > height + pad && cy > height + pad && dy > height + pad );
		}

		/// <summary>A straight piece, <see cref="widthPx"/> wide: thin lines as one faint line, wide ones as parallel lines.</summary>
		private void Segment( double x0, double y0, double x1, double y1 )
		{
			double pad = widthPx + 2;
			if( ( x0 < -pad && x1 < -pad ) || ( y0 < -pad && y1 < -pad )
				|| ( x0 > width + pad && x1 > width + pad ) || ( y0 > height + pad && y1 > height + pad ) )
				return;
			if( widthPx <= 1.5 )
			{
				Wu( x0, y0, x1, y1, Math.Clamp( widthPx, 0.35, 1 ) );
				return;
			}
			double dx = x1 - x0, dy = y1 - y0;
			double len = Math.Sqrt( dx * dx + dy * dy );
			if( len < 1e-9 )
				return;
			double nx = -dy / len, ny = dx / len;
			int count = (int)Math.Round( widthPx );
			for( int k = 0; k < count; k++ )
			{
				double off = k - ( count - 1 ) / 2.0;
				Wu( x0 + nx * off, y0 + ny * off, x1 + nx * off, y1 + ny * off, 1 );
			}
		}

		/// <summary>Xiaolin Wu's antialiased line, adding <paramref name="intensity"/> coverage.</summary>
		private void Wu( double x0, double y0, double x1, double y1, double intensity )
		{
			bool steep = Math.Abs( y1 - y0 ) > Math.Abs( x1 - x0 );
			if( steep )
			{
				( x0, y0 ) = ( y0, x0 );
				( x1, y1 ) = ( y1, x1 );
			}
			if( x0 > x1 )
			{
				( x0, x1 ) = ( x1, x0 );
				( y0, y1 ) = ( y1, y0 );
			}
			double dx = x1 - x0;
			double gradient = dx < 1e-9 ? 0 : ( y1 - y0 ) / dx;
			int xLimit = ( steep ? height : width ) - 1;
			int yLimit = steep ? width : height;
			int start = (int)Math.Round( x0 ), end = (int)Math.Round( x1 );
			if( end < 0 || start > xLimit )
				return;
			start = Math.Max( start, 0 );
			end = Math.Min( end, xLimit );
			double y = y0 + gradient * ( start - x0 );
			for( int x = start; x <= end; x++, y += gradient )
			{
				int yi = (int)Math.Floor( y );
				double f = y - yi;
				Plot( x, yi, ( 1 - f ) * intensity, steep, yLimit );
				Plot( x, yi + 1, f * intensity, steep, yLimit );
			}
		}

		[MethodImpl( MethodImplOptions.AggressiveInlining )]
		private void Plot( int x, int y, double weight, bool steep, int yLimit )
		{
			if( (uint)y >= (uint)yLimit )
				return;
			int add = (int)( weight * 255 );
			if( add <= 0 )
				return;
			int idx = steep ? x * width + y : y * width + x;
			int cur = coverage[ idx ];
			coverage[ idx ] = (byte)( cur + add * ( 255 - cur ) / 255 );
		}
	}
}
