namespace HackPDM.Core.Graph;

/// <summary>Stage 3 (dummy insertion for long-span edges) and Stage 6 (waypoint/corridor routing) for <see cref="GraphLayout"/>.</summary>
internal static class GraphEdgeRouter
{
	public sealed record EdgeChain( GraphEdge Edge, bool ReversedForOrdering, List<int> DummyIds, bool SameColumn );

	public static List<EdgeChain> InsertDummyNodes(
		List<GraphEdge> compEdges,
		Dictionary<int, int> nodeIdToVert,
		List<int> vertCol,
		List<double> vertHeight,
		List<bool> isDummy,
		List<List<int>> rightAdj,
		List<List<int>> leftAdj,
		int maxDummyNodes )
	{
		List<EdgeChain> chains = new( compEdges.Count );
		int dummyBudget = Math.Max( 0, maxDummyNodes );

		int AddDummy( int col )
		{
			int v = vertCol.Count;
			vertCol.Add( col );
			vertHeight.Add( 0.0 );
			isDummy.Add( true );
			rightAdj.Add( [] );
			leftAdj.Add( [] );
			return v;
		}

		void AddUnitEdge( int leftV, int rightV )
		{
			rightAdj[ leftV ].Add( rightV );
			leftAdj[ rightV ].Add( leftV );
		}

		foreach( GraphEdge e in compEdges )
		{
			int u = nodeIdToVert[ e.Parent ];
			int v = nodeIdToVert[ e.Child ];
			int cu = vertCol[ u ];
			int cv = vertCol[ v ];

			if( cu == cv )
			{
				chains.Add( new EdgeChain( e, false, [], SameColumn: true ) );
				continue;
			}

			bool reversed = cu > cv;
			int startV = reversed ? v : u;
			int endV = reversed ? u : v;
			int startC = vertCol[ startV ];
			int endC = vertCol[ endV ];
			int span = endC - startC;

			List<int> dummies = [];
			if( span == 1 )
			{
				AddUnitEdge( startV, endV );
			}
			else if( span - 1 <= dummyBudget )
			{
				dummyBudget -= span - 1;
				int prev = startV;
				for( int c = startC + 1; c < endC; c++ )
				{
					int d = AddDummy( c );
					dummies.Add( d );
					AddUnitEdge( prev, d );
					prev = d;
				}
				AddUnitEdge( prev, endV );
			}
			chains.Add( new EdgeChain( e, reversed, dummies, SameColumn: false ) );
		}

		return chains;
	}

	public static List<EdgeRoute> BuildEdgeRoutes(
		List<EdgeChain> chains,
		Dictionary<int, NodeBox> byId,
		Dictionary<int, int> nodeIdToVert,
		List<int> vertCol,
		double[] centerY,
		int minGlobalCol,
		double[] globalColLeft,
		double[] globalColRight,
		double[] colMinY,
		double[] colMaxY,
		LayoutOptions o,
		ref double maxX,
		ref double maxY )
	{
		List<EdgeRoute> routes = new( chains.Count );
		double backStub = Math.Min( 28.0, o.ColumnGap * 0.3 );
		double clearPad = Math.Max( 16.0, o.RowGap * 0.65 );
		double minSafeY = Math.Max( 0.0, o.Margin * 0.5 );

		List<(double X, double Y)> WrapAroundBends( int fromGc, int toGc, NodeBox a, NodeBox b, double exitX, double enterX, double fy, double ty )
		{
			double spanMin = Math.Min( a.Y, b.Y );
			double spanMax = Math.Max( a.Y + a.Height, b.Y + b.Height );
			for( int gc = Math.Min( fromGc, toGc ); gc <= Math.Max( fromGc, toGc ); gc++ )
			{
				if( colMinY[ gc ] < spanMin ) spanMin = colMinY[ gc ];
				if( colMaxY[ gc ] > spanMax ) spanMax = colMaxY[ gc ];
			}
			double clearY = spanMin - clearPad;
			if( clearY < minSafeY )
				clearY = spanMax + clearPad;
			return [ ( exitX, fy ), ( exitX, clearY ), ( enterX, clearY ), ( enterX, ty ) ];
		}

		int fallbackCorridorIdx = 0;
		foreach( EdgeChain chain in chains )
		{
			NodeBox parentBox = byId[ chain.Edge.Parent ];
			NodeBox childBox = byId[ chain.Edge.Child ];
			int parentGc = minGlobalCol + vertCol[ nodeIdToVert[ chain.Edge.Parent ] ];
			int childGc = minGlobalCol + vertCol[ nodeIdToVert[ chain.Edge.Child ] ];
			double colExitX = globalColRight[ parentGc ] + backStub;
			double colEnterX = Math.Max( 0.0, globalColLeft[ childGc ] - backStub );
			(double fx, double fy) = parentBox.OutPort;
			(double tx, double ty) = childBox.InPort;

			List<(double X, double Y)>? bends = null;
			if( chain.SameColumn || ( chain.ReversedForOrdering && chain.DummyIds.Count == 0 ) )
			{
				// same-column links and cycle back-edges without a dummy corridor wrap around the columns they span
				bends = WrapAroundBends( parentGc, childGc, parentBox, childBox, colExitX, colEnterX, fy, ty );
			}
			else if( !chain.ReversedForOrdering )
			{
				if( chain.DummyIds.Count > 0 )
				{
					bends = new( chain.DummyIds.Count * 2 );
					foreach( int d in chain.DummyIds )
					{
						int gc = minGlobalCol + vertCol[ d ];
						bends.Add( ( globalColLeft[ gc ], centerY[ d ] ) );
						bends.Add( ( globalColRight[ gc ], centerY[ d ] ) );
					}
				}
				else if( childGc - parentGc > 1 )
				{
					double interMinY = double.PositiveInfinity;
					double interMaxY = double.NegativeInfinity;
					for( int gc = parentGc + 1; gc < childGc; gc++ )
					{
						if( colMinY[ gc ] < interMinY ) interMinY = colMinY[ gc ];
						if( colMaxY[ gc ] > interMaxY ) interMaxY = colMaxY[ gc ];
					}
					double stagger = fallbackCorridorIdx++ * 6.0;
					double corridorY;
					if( double.IsInfinity( interMinY ) )
					{
						corridorY = ( fy + ty ) * 0.5;
					}
					else
					{
						double aboveY = interMinY - clearPad - stagger;
						double belowY = interMaxY + clearPad + stagger;
						corridorY = aboveY >= minSafeY && ( fy + ty ) * 0.5 <= ( interMinY + interMaxY ) * 0.5
							? aboveY
							: belowY;
					}
					bends = new( ( childGc - parentGc - 1 ) * 2 );
					for( int gc = parentGc + 1; gc < childGc; gc++ )
					{
						bends.Add( ( globalColLeft[ gc ], corridorY ) );
						bends.Add( ( globalColRight[ gc ], corridorY ) );
					}
				}
			}
			else
			{
				bends = new( chain.DummyIds.Count * 2 + 2 ) { ( colExitX, centerY[ chain.DummyIds[ ^1 ] ] ) };
				for( int i = chain.DummyIds.Count - 1; i >= 0; i-- )
				{
					int d = chain.DummyIds[ i ];
					int gc = minGlobalCol + vertCol[ d ];
					bends.Add( ( globalColRight[ gc ], centerY[ d ] ) );
					bends.Add( ( globalColLeft[ gc ], centerY[ d ] ) );
				}
				bends.Add( ( colEnterX, centerY[ chain.DummyIds[ 0 ] ] ) );
			}

			if( bends is not null )
				UpdateBounds( bends, ref maxX, ref maxY );
			routes.Add( bends is null
				? new EdgeRoute( chain.Edge, fx, fy, tx, ty )
				: new EdgeRoute( chain.Edge, fx, fy, tx, ty ) { BendPoints = bends } );
		}

		return routes;
	}

	private static void UpdateBounds( List<(double X, double Y)> bends, ref double maxX, ref double maxY )
	{
		foreach( (double x, double y) in bends )
		{
			if( x > maxX )
				maxX = x;
			if( y > maxY )
				maxY = y;
		}
	}
}
