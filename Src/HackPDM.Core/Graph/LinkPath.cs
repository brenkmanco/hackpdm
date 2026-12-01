namespace HackPDM.Core.Graph;

/// <summary>Receives the pieces of a link's path (layout coordinates).</summary>
public interface ILinkPathSink
{
	void MoveTo( double x, double y );
	void LineTo( double x, double y );
	void CubicTo( double x1, double y1, double x2, double y2, double x3, double y3 );
	void QuadTo( double x1, double y1, double x2, double y2 );
}

/// <summary>
/// The shape of a link in each <see cref="LinkStyle"/>, written to an <see cref="ILinkPathSink"/>, so the
/// vector drawing and the link raster (<see cref="LinkRaster"/>) draw exactly the same lines.
/// </summary>
public static class LinkPath
{
	/// <summary>Writes <paramref name="r"/> in <paramref name="style"/> to <paramref name="sink"/>, starting with a MoveTo.</summary>
	public static void Write( EdgeRoute r, LinkStyle style, ILinkPathSink sink )
	{
		if( style == LinkStyle.Elbow )
			WriteElbow( r, sink );
		else
			WriteCurve( r, sink );
	}

	/// <summary>A cubic curve leaving the parent to the right and entering the child from the left, routing through any bend points.</summary>
	private static void WriteCurve( EdgeRoute r, ILinkPathSink m )
	{
		m.MoveTo( r.FromX, r.FromY );
		if( r.BendPoints.Count == 0 )
		{
			double bend = Math.Max( 50, Math.Abs( r.ToX - r.FromX ) / 2 );
			m.CubicTo( r.FromX + bend, r.FromY, r.ToX - bend, r.ToY, r.ToX, r.ToY );
			return;
		}

		double x0 = r.FromX, y0 = r.FromY;
		int bendCount = r.BendPoints.Count;
		for( int i = 0; i <= bendCount; i++ )
		{
			var (x1, y1) = i < bendCount ? r.BendPoints[ i ] : (r.ToX, r.ToY);
			double dx = x1 - x0;
			double dy = y1 - y0;
			if( Math.Abs( dy ) < 0.5 || Math.Abs( dx ) < 0.5 )
				m.LineTo( x1, y1 );
			else
			{
				double bend = Math.Max( 20, Math.Abs( dx ) * 0.5 );
				double dir = Math.Sign( dx );
				m.CubicTo( x0 + dir * bend, y0, x1 - dir * bend, y1, x1, y1 );
			}
			x0 = x1;
			y0 = y1;
		}
	}

	/// <summary>Orthogonal routed link with rounded bends placed cleanly inside empty column gaps.</summary>
	private static void WriteElbow( EdgeRoute r, ILinkPathSink m )
	{
		m.MoveTo( r.FromX, r.FromY );
		if( r.BendPoints.Count == 0 )
		{
			double span = r.ToX - r.FromX;
			double stagger = ( ( ( r.Edge.Parent * 31 + r.Edge.Child * 17 ) & 7 ) - 3.5 ) * 3.5;
			double maxStagger = Math.Abs( span ) * 0.2;
			double mid = r.FromX + span / 2 + Math.Clamp( stagger, -maxStagger, maxStagger );
			WriteElbowSegment( m, r.FromX, r.FromY, r.ToX, r.ToY, mid );
			return;
		}

		double x0 = r.FromX, y0 = r.FromY;
		int bendCount = r.BendPoints.Count;
		for( int i = 0; i <= bendCount; i++ )
		{
			var (x1, y1) = i < bendCount ? r.BendPoints[ i ] : ( r.ToX, r.ToY );
			if( Math.Abs( y1 - y0 ) < 0.5 || Math.Abs( x1 - x0 ) < 0.5 )
				m.LineTo( x1, y1 );
			else
				WriteElbowSegment( m, x0, y0, x1, y1, x0 + ( x1 - x0 ) / 2 );
			x0 = x1;
			y0 = y1;
		}
	}

	private static void WriteElbowSegment( ILinkPathSink m, double x0, double y0, double x1, double y1, double mid )
	{
		double dx = x1 - x0;
		double dy = y1 - y0;
		double bend = Math.Min( 12, Math.Min( Math.Abs( dy ) / 2, Math.Abs( dx ) / 4 ) );
		if( bend < 0.5 )
		{
			m.LineTo( x1, y1 );
			return;
		}
		double signX = Math.Sign( dx );
		double signY = Math.Sign( dy );
		m.LineTo( mid - signX * bend, y0 );
		m.QuadTo( mid, y0, mid, y0 + signY * bend );
		m.LineTo( mid, y1 - signY * bend );
		m.QuadTo( mid, y1, mid + signX * bend, y1 );
		m.LineTo( x1, y1 );
	}
}
