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

/// <summary>
/// Pure-C# branch guide geometry and selected-trunk highlighting math for <see cref="TreeBranchGuides"/>.
/// </summary>
internal static class TreeBranchGeometry
{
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
		if( rowAncestor.Node is null || selAncestor.Node is null || ReferenceEquals( rowAncestor.Node, selAncestor.Node ) )
			return false;
		if( !ReferenceEquals( rowAncestor.Parent, selAncestor.Parent ) )
			return false;
		return selAncestor.SiblingIndex > rowAncestor.SiblingIndex;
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
			if( ( c < depth - 1 ? ( c < continuations.Length && continuations[ c ] ) : true )
				&& IsTrunkActive( rowAncestors, c, selectedAncestors ) )
			{
				mask |= 1 << c;
			}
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
		double midY = Math.Floor( input.TopOffsetY + input.RowHeight / 2.0 );
		double bottomY = input.TopOffsetY + input.RowHeight;

		// 1. Vertical pass-through lines for ancestors c = 0 .. depth - 2
		bool[] continuations = input.AncestorContinuations;
		for( int c = 0; c < depth - 1 && c < continuations.Length; c++ )
		{
			if( !continuations[ c ] )
				continue;
			double colX = Math.Round( input.BaseChevronCenterX + c * input.IndentWidth );
			bool active = IsTrunkActive( rowAncestors, c, selectedAncestors );
			output.Add( new BranchRectSpec(
				colX - input.ContentStartX,
				input.TopOffsetY,
				1.0,
				input.RowHeight,
				active,
				active ? 0.72 : 0.42 ) );
		}

		// 2. Own parent connector (depth >= 1) at column depth - 1
		if( depth >= 1 )
		{
			int col = depth - 1;
			double colX = Math.Round( input.BaseChevronCenterX + col * input.IndentWidth );
			bool trunkActive = IsTrunkActive( rowAncestors, col, selectedAncestors );
			bool activeTop = input.IsSelected || input.IsSelectedAncestor || trunkActive;
			bool activeHorizontal = input.IsSelected || input.IsSelectedAncestor;
			bool activeBottom = !input.IsLastSibling && trunkActive;

			// Top half vertical stem (0 -> midY)
			double topStemHeight = Math.Max( 0.0, midY - input.TopOffsetY + 1 );
			if( topStemHeight > 0 )
			{
				output.Add( new BranchRectSpec(
					colX - input.ContentStartX,
					input.TopOffsetY,
					1.0,
					topStemHeight,
					activeTop,
					activeTop ? 0.85 : 0.42 ) );
			}

			// Bottom half vertical stem (midY -> bottom) when not the last child
			if( !input.IsLastSibling )
			{
				double bottomStemHeight = Math.Max( 0.0, bottomY - ( midY + 1 ) );
				if( bottomStemHeight > 0 )
				{
					output.Add( new BranchRectSpec(
						colX - input.ContentStartX,
						midY + 1,
						1.0,
						bottomStemHeight,
						activeBottom,
						activeBottom ? 0.72 : 0.42 ) );
				}
			}

			// Horizontal branch arm to chevron (parent) or directly to icon (leaf)
			double armEndX = input.HasSubfolders
				? input.BaseChevronCenterX + depth * input.IndentWidth - 9.0
				: input.ContentStartX - 5.0;
			double armWidth = Math.Max( 4.0, Math.Round( armEndX - colX ) );
			output.Add( new BranchRectSpec(
				colX - input.ContentStartX,
				midY,
				armWidth,
				1.0,
				activeHorizontal,
				activeHorizontal ? 0.90 : 0.42 ) );
		}

		// 3. Expanded parent stub directly beneath this row's own chevron
		if( input.HasSubfolders && input.IsExpanded )
		{
			double ownColX = Math.Round( input.BaseChevronCenterX + depth * input.IndentWidth );
			double stubTop = Math.Min( bottomY, midY + 8.0 );
			double stubHeight = Math.Max( 0.0, bottomY - stubTop );
			if( stubHeight > 0 )
			{
				output.Add( new BranchRectSpec(
					ownColX - input.ContentStartX,
					stubTop,
					1.0,
					stubHeight,
					input.IsSelectedAncestor,
					input.IsSelectedAncestor ? 0.85 : 0.42 ) );
			}
		}
	}
}
