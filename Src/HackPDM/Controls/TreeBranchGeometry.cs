using System;
using System.Collections.Generic;

namespace HackPDM.Controls;

internal readonly record struct BranchAncestorNode( object? Node, object? Parent, int SiblingIndex );

internal readonly record struct BranchRectSpec( double Left, double Top, double Width, double Height, bool IsActive, double Opacity );

internal readonly record struct BranchRowGeometryInput(
	int Depth,
	int SiblingIndex,
	bool IsLastSibling,
	bool HasSubfolders,
	bool IsExpanded,
	bool[] AncestorContinuations,
	double RowHeight,
	double ContentStartX,
	double TopOffsetY,
	double BaseChevronCenterX,
	double IndentWidth,
	bool IsSelected,
	bool IsSelectedAncestor );

/// <summary>Pure-C# branch guide geometry and selected-trunk highlighting math for <see cref="TreeBranchGuides"/>.</summary>
internal static class TreeBranchGeometry
{
	private const double PassiveOpacity = 0.42;
	private const double TrunkActiveOpacity = 0.72;
	private const double StemActiveOpacity = 0.85;
	private const double ArmActiveOpacity = 0.90;
	private const double LineThickness = 1.0;

	public static bool IsTrunkActive(
		IReadOnlyList<BranchAncestorNode>? rowAncestors,
		int colDepth,
		IReadOnlyList<BranchAncestorNode>? selectedAncestors )
	{
		int targetDepth = colDepth + 1;
		if( rowAncestors is null || selectedAncestors is null
			|| targetDepth < 0
			|| targetDepth >= rowAncestors.Count
			|| targetDepth >= selectedAncestors.Count )
		{
			return false;
		}

		BranchAncestorNode rowAncestor = rowAncestors[ targetDepth ];
		BranchAncestorNode selAncestor = selectedAncestors[ targetDepth ];
		return rowAncestor.Node is not null
			&& selAncestor.Node is not null
			&& !ReferenceEquals( rowAncestor.Node, selAncestor.Node )
			&& ReferenceEquals( rowAncestor.Parent, selAncestor.Parent )
			&& selAncestor.SiblingIndex > rowAncestor.SiblingIndex;
	}

	public static int ComputeActiveTrunkMask(
		int depth,
		bool[] continuations,
		IReadOnlyList<BranchAncestorNode>? rowAncestors,
		IReadOnlyList<BranchAncestorNode>? selectedAncestors )
	{
		int mask = 0;
		for( int c = 0; c < depth && c < 31; c++ )
		{
			bool hasColumnLine = c == depth - 1 || ( c < continuations.Length && continuations[ c ] );
			if( hasColumnLine && IsTrunkActive( rowAncestors, c, selectedAncestors ) )
				mask |= 1 << c;
		}
		return mask;
	}

	public static void ComputeSegments(
		in BranchRowGeometryInput input,
		IReadOnlyList<BranchAncestorNode>? rowAncestors,
		IReadOnlyList<BranchAncestorNode>? selectedAncestors,
		List<BranchRectSpec> output )
	{
		output.Clear();
		if( input.RowHeight <= 0 )
			return;

		int depth = Math.Max( 0, input.Depth );
		double topY = input.TopOffsetY;
		double midY = Math.Floor( topY + input.RowHeight / 2.0 );
		double bottomY = topY + input.RowHeight;
		double contentStartX = input.ContentStartX;
		double baseChevronX = input.BaseChevronCenterX;
		double indent = input.IndentWidth;

		double ColX( int col ) => Math.Round( baseChevronX + col * indent );

		void AddRect( double x, double top, double width, double height, bool active, double activeOpacity )
		{
			if( width > 0 && height > 0 )
				output.Add( new BranchRectSpec( x - contentStartX, top, width, height, active, active ? activeOpacity : PassiveOpacity ) );
		}

		// 1. Vertical pass-through lines for ancestors c = 0 .. depth - 2
		bool[] continuations = input.AncestorContinuations;
		for( int c = 0; c < depth - 1 && c < continuations.Length; c++ )
		{
			if( continuations[ c ] )
				AddRect( ColX( c ), topY, LineThickness, input.RowHeight, IsTrunkActive( rowAncestors, c, selectedAncestors ), TrunkActiveOpacity );
		}

		// 2. Own parent connector (depth >= 1) at column depth - 1
		if( depth >= 1 )
		{
			int col = depth - 1;
			double colX = ColX( col );
			bool trunkActive = IsTrunkActive( rowAncestors, col, selectedAncestors );
			bool activeHorizontal = input.IsSelected || input.IsSelectedAncestor;

			AddRect( colX, topY, LineThickness, midY - topY + 1, activeHorizontal || trunkActive, StemActiveOpacity );
			if( !input.IsLastSibling )
				AddRect( colX, midY + 1, LineThickness, bottomY - ( midY + 1 ), trunkActive, TrunkActiveOpacity );

			double armEndX = input.HasSubfolders
				? baseChevronX + depth * indent - 9.0
				: contentStartX - 5.0;
			AddRect( colX, midY, Math.Max( 4.0, Math.Round( armEndX - colX ) ), LineThickness, activeHorizontal, ArmActiveOpacity );
		}

		// 3. Expanded parent stub directly beneath this row's own chevron
		if( input.HasSubfolders && input.IsExpanded )
		{
			double stubTop = Math.Min( bottomY, midY + 8.0 );
			AddRect( ColX( depth ), stubTop, LineThickness, bottomY - stubTop, input.IsSelectedAncestor, StemActiveOpacity );
		}
	}
}
