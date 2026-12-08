namespace HackPDM.Core.Graph;

/// <summary>Stage 3 (dummy insertion for long-span edges) and Stage 6 (waypoint/corridor routing) for <see cref="GraphLayout"/>.</summary>
internal static class GraphEdgeRouter
{
	public sealed record EdgeChain( GraphEdge Edge, bool ReversedForOrdering, List<int> DummyIds, bool SameColumn );

	public static List<EdgeChain> InsertDummyNodes( ComponentGraph g, List<GraphEdge> compEdges, int maxDummyNodes )
	{
		List<EdgeChain> chains = new( compEdges.Count );
		int dummyBudget = Math.Max( 0, maxDummyNodes );

		foreach( GraphEdge e in compEdges )
		{
			int u = g.NodeToVert[ e.Parent ];
			int v = g.NodeToVert[ e.Child ];
			int cu = g.VertCol[ u ];
			int cv = g.VertCol[ v ];
			if( cu == cv )
			{
				chains.Add( new EdgeChain( e, false, [], SameColumn: true ) );
				continue;
			}

			bool reversed = cu > cv;
			int startV = reversed ? v : u;
			int endV = reversed ? u : v;
			int startC = g.VertCol[ startV ];
			int endC = g.VertCol[ endV ];
			int span = endC - startC;

			List<int> dummies = [];
			if( span == 1 )
			{
				g.AddUnitEdge( startV, endV );
			}
			else if( span - 1 <= dummyBudget )
			{
				dummyBudget -= span - 1;
				int prev = startV;
				for( int c = startC + 1; c < endC; c++ )
				{
					int d = g.AddDummy( c );
					dummies.Add( d );
					g.AddUnitEdge( prev, d );
					prev = d;
				}
				g.AddUnitEdge( prev, endV );
			}
			chains.Add( new EdgeChain( e, reversed, dummies, SameColumn: false ) );
		}
		return chains;
	}

	public static List<EdgeRoute> BuildEdgeRoutes(
		ComponentGraph g,
		List<EdgeChain> chains,
		Dictionary<int, NodeBox> byId,
		double[] centerY,
		double[] colMinY,
		double[] colMaxY,
		LayoutContext ctx,
		ref double maxX,
		ref double maxY )
	{
		RouteBuilder builder = new( g, byId, centerY, colMinY, colMaxY, ctx );
		List<EdgeRoute> routes = new( chains.Count );
		foreach( EdgeChain chain in chains )
			routes.Add( builder.Build( chain, ref maxX, ref maxY ) );
		return routes;
	}

	private struct RouteBuilder(
		ComponentGraph g,
		Dictionary<int, NodeBox> byId,
		double[] centerY,
		double[] colMinY,
		double[] colMaxY,
		LayoutContext ctx )
	{
		private readonly double _backStub = Math.Min( 28.0, ctx.Options.ColumnGap * 0.3 );
		private readonly double _clearPad = Math.Max( 16.0, ctx.Options.RowGap * 0.65 );
		private readonly double _minSafeY = Math.Max( 0.0, ctx.Options.Margin * 0.5 );
		private int _fallbackCorridorIdx;

		public EdgeRoute Build( EdgeChain chain, ref double maxX, ref double maxY )
		{
			NodeBox parentBox = byId[ chain.Edge.Parent ];
			NodeBox childBox = byId[ chain.Edge.Child ];
			int parentGc = g.GlobalCol( g.NodeToVert[ chain.Edge.Parent ] );
			int childGc = g.GlobalCol( g.NodeToVert[ chain.Edge.Child ] );
			double colExitX = ctx.ColRight[ parentGc ] + _backStub;
			double colEnterX = Math.Max( 0.0, ctx.ColLeft[ childGc ] - _backStub );
			(double fx, double fy) = parentBox.OutPort;
			(double tx, double ty) = childBox.InPort;

			List<(double X, double Y)>? bends = RouteBends( chain, parentBox, childBox, parentGc, childGc, colExitX, colEnterX, fy, ty );
			if( bends is not null )
			{
				foreach( (double x, double y) in bends )
				{
					maxX = Math.Max( maxX, x );
					maxY = Math.Max( maxY, y );
				}
				return new EdgeRoute( chain.Edge, fx, fy, tx, ty ) { BendPoints = bends };
			}
			return new EdgeRoute( chain.Edge, fx, fy, tx, ty );
		}

		private List<(double X, double Y)>? RouteBends(
			EdgeChain chain, NodeBox parentBox, NodeBox childBox,
			int parentGc, int childGc, double colExitX, double colEnterX, double fy, double ty )
		{
			if( chain.SameColumn || ( chain.ReversedForOrdering && chain.DummyIds.Count == 0 ) )
			{
				// Same-column links and cycle back-edges without a dummy corridor wrap around spanned columns
				(double spanMin, double spanMax) = SpanBounds(
					Math.Min( parentGc, childGc ), Math.Max( parentGc, childGc ),
					Math.Min( parentBox.Y, childBox.Y ), Math.Max( parentBox.Y + parentBox.Height, childBox.Y + childBox.Height ) );
				double clearY = spanMin - _clearPad;
				if( clearY < _minSafeY )
					clearY = spanMax + _clearPad;
				return [ ( colExitX, fy ), ( colExitX, clearY ), ( colEnterX, clearY ), ( colEnterX, ty ) ];
			}

			if( !chain.ReversedForOrdering )
			{
				if( chain.DummyIds.Count > 0 )
					return DummyCorridorBends( chain.DummyIds, forward: true );
				return childGc - parentGc > 1 ? FallbackCorridorBends( parentGc, childGc, fy, ty ) : null;
			}

			List<(double X, double Y)> bends = new( chain.DummyIds.Count * 2 + 2 );
			bends.Add( ( colExitX, centerY[ chain.DummyIds[ ^1 ] ] ) );
			DummyCorridorBends( chain.DummyIds, forward: false, bends );
			bends.Add( ( colEnterX, centerY[ chain.DummyIds[ 0 ] ] ) );
			return bends;
		}

		private readonly List<(double X, double Y)> DummyCorridorBends(
			List<int> dummyIds, bool forward, List<(double X, double Y)>? into = null )
		{
			List<(double X, double Y)> bends = into ?? new( dummyIds.Count * 2 );
			int start = forward ? 0 : dummyIds.Count - 1;
			int end = forward ? dummyIds.Count : -1;
			int step = forward ? 1 : -1;
			for( int i = start; i != end; i += step )
			{
				int d = dummyIds[ i ];
				int gc = g.GlobalCol( d );
				bends.Add( ( forward ? ctx.ColLeft[ gc ] : ctx.ColRight[ gc ], centerY[ d ] ) );
				bends.Add( ( forward ? ctx.ColRight[ gc ] : ctx.ColLeft[ gc ], centerY[ d ] ) );
			}
			return bends;
		}

		private List<(double X, double Y)> FallbackCorridorBends( int parentGc, int childGc, double fy, double ty )
		{
			(double interMinY, double interMaxY) = SpanBounds( parentGc + 1, childGc - 1, double.PositiveInfinity, double.NegativeInfinity );
			double stagger = _fallbackCorridorIdx++ * 6.0;
			double corridorY;
			if( double.IsInfinity( interMinY ) )
			{
				corridorY = ( fy + ty ) * 0.5;
			}
			else
			{
				double aboveY = interMinY - _clearPad - stagger;
				double belowY = interMaxY + _clearPad + stagger;
				corridorY = aboveY >= _minSafeY && ( fy + ty ) * 0.5 <= ( interMinY + interMaxY ) * 0.5 ? aboveY : belowY;
			}
			List<(double X, double Y)> bends = new( ( childGc - parentGc - 1 ) * 2 );
			for( int gc = parentGc + 1; gc < childGc; gc++ )
			{
				bends.Add( ( ctx.ColLeft[ gc ], corridorY ) );
				bends.Add( ( ctx.ColRight[ gc ], corridorY ) );
			}
			return bends;
		}

		private readonly (double MinY, double MaxY) SpanBounds( int fromGc, int toGc, double minY, double maxY )
		{
			for( int gc = fromGc; gc <= toGc; gc++ )
			{
				minY = Math.Min( minY, colMinY[ gc ] );
				maxY = Math.Max( maxY, colMaxY[ gc ] );
			}
			return (minY, maxY);
		}
	}
}
