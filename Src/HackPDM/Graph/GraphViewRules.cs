using System;
using System.Collections.Generic;
using System.Linq;

using HackPDM.Core.Graph;
using HackPDM.Core.Pdm;

namespace HackPDM.Graph;

internal enum GraphThemeTransitionKind
{
	ApplyThemeOnly,
	CancelPendingOnly,
	RecolorSync,
	ArrangeAsync,
}

internal readonly record struct GraphThemeTransition( GraphThemeTransitionKind Kind );

internal readonly record struct FocusNodePlan( int? SelectEntryIndex, bool ClearListSelection, bool ShouldReloadRoots );

/// <summary>Pure WinUI-free dependency graph transition, focus, formatting, and indexing rules.</summary>
internal static class GraphViewRules
{
	public static GraphThemeTransition EvaluateThemeTransition(
		GraphTheme currentTheme,
		GraphTheme targetTheme,
		int loadedNodeCount,
		int layoutNodeCount )
	{
		if( loadedNodeCount == 0 || layoutNodeCount == 0 )
		{
			return targetTheme == currentTheme
				? new GraphThemeTransition( GraphThemeTransitionKind.CancelPendingOnly )
				: new GraphThemeTransition( GraphThemeTransitionKind.ApplyThemeOnly );
		}

		if( targetTheme == currentTheme )
			return new GraphThemeTransition( GraphThemeTransitionKind.CancelPendingOnly );

		if( targetTheme.Form.Layout == currentTheme.Form.Layout )
			return new GraphThemeTransition( GraphThemeTransitionKind.RecolorSync );

		return new GraphThemeTransition( GraphThemeTransitionKind.ArrangeAsync );
	}

	public static bool CanCommitThemeArrangement(
		bool isLeft,
		bool isCancelled,
		GraphLayoutResult? arranged,
		GraphTheme targetTheme,
		GraphTheme liveAppTheme,
		long expectedGeneration,
		long currentGeneration )
		=> !isLeft
			&& !isCancelled
			&& arranged is not null
			&& liveAppTheme == targetTheme
			&& expectedGeneration == currentGeneration;

	public static bool NeedsLayoutRearrange( LayoutOptions arrangedWith, LayoutOptions current )
		=> arrangedWith != current;

	public static GraphTheme ResolveFinalRenderTheme( GraphTheme arrangedTheme, GraphTheme liveTheme )
		=> !NeedsLayoutRearrange( arrangedTheme.Form.Layout, liveTheme.Form.Layout )
			? liveTheme
			: arrangedTheme;

	public static FocusNodePlan ComputeFocusPlan(
		IReadOnlyList<int> entryIds,
		IReadOnlyList<int> currentRoots,
		int targetNodeId )
	{
		int? entryIndex = null;
		for( int i = 0; i < entryIds.Count; i++ )
		{
			if( entryIds[ i ] == targetNodeId )
			{
				entryIndex = i;
				break;
			}
		}

		bool alreadyFocused = currentRoots.Count == 1 && currentRoots[ 0 ] == targetNodeId;
		return new FocusNodePlan(
			SelectEntryIndex: entryIndex,
			ClearListSelection: entryIndex is null,
			ShouldReloadRoots: !alreadyFocused );
	}

	public static int ToLimit( double value )
		=> double.IsFinite( value ) ? Math.Max( 0, (int)Math.Round( value ) ) : 0;

	public static string FormatLimitsSummary( GraphLimits limits )
	{
		if( !limits.Any )
			return "Limits";
		List<string> parts = new( 3 );
		if( limits.MaxDepth > 0 )
			parts.Add( $"depth {limits.MaxDepth}" );
		if( limits.MaxBreadth > 0 )
			parts.Add( $"breadth {limits.MaxBreadth}" );
		if( limits.MaxBranchDepth > 0 )
			parts.Add( $"branches {limits.MaxBranchDepth}" );
		return string.Join( " · ", parts );
	}

	public static string FormatPathFocusText( IReadOnlyList<int> pathTargets, Func<int, string?> resolveName )
	{
		if( pathTargets.Count == 0 )
			return string.Empty;
		if( pathTargets.Count == 1 && resolveName( pathTargets[ 0 ] ) is { Length: > 0 } name )
			return $"Paths to {name}";
		return $"Paths to {pathTargets.Count} files";
	}

	public static string FormatStatusText(
		DependencyGraph graph,
		GraphDirection direction,
		int hiddenNodes,
		GraphNode? selectedNode )
	{
		if( graph.Nodes.Count == 0 )
			return string.Empty;

		int others = graph.Nodes.Count - graph.Roots.Count;
		string what = direction switch
		{
			GraphDirection.Children => others == 1 ? "1 file used" : $"{others} files used",
			GraphDirection.Parents => others == 1 ? "used by 1 file" : $"used by {others} files",
			_ => others == 1 ? "1 related file" : $"{others} related files",
		};
		string text = $"{graph.Roots.Count} selected · {what} · {graph.Edges.Count} links";
		if( hiddenNodes > 0 )
			text += hiddenNodes == 1 ? " · 1 hidden" : $" · {hiddenNodes} hidden";
		if( graph.Truncated )
			text += " · stopped early (too many files), not everything is shown";
		if( selectedNode is { } node )
			text += $"   |   {node.Path}  ({ByteSize.Format( node.Size, " " )})";
		return text;
	}

	public static string FormatRelatedSummary(
		IReadOnlyList<int>? ids,
		GraphDirection currentDirection,
		GraphDirection hiddenInDirection,
		Func<int, string?> resolveName )
	{
		if( ids is null || ids.Count == 0 )
			return currentDirection == hiddenInDirection ? "not shown in this view" : "nothing";

		HashSet<int> seen = [];
		List<string> names = new( ids.Count );
		for( int i = 0; i < ids.Count; i++ )
		{
			int id = ids[ i ];
			if( seen.Add( id ) && resolveName( id ) is { Length: > 0 } found )
				names.Add( found );
		}
		if( names.Count == 0 )
			return currentDirection == hiddenInDirection ? "not shown in this view" : "nothing";
		names.Sort( StringComparer.OrdinalIgnoreCase );
		string list = string.Join( ", ", names.Take( 4 ) ) + ( names.Count > 4 ? $", +{names.Count - 4} more" : "" );
		return names.Count == 1 ? list : $"{names.Count} files: {list}";
	}

	public static (Dictionary<int, GraphNode> NodesById, Dictionary<int, List<int>> ChildrenByParent, Dictionary<int, List<int>> ParentsByChild) IndexGraph( DependencyGraph graph )
	{
		Dictionary<int, GraphNode> nodesById = new( graph.Nodes.Count );
		for( int i = 0; i < graph.Nodes.Count; i++ )
			nodesById[ graph.Nodes[ i ].Id ] = graph.Nodes[ i ];

		Dictionary<int, List<int>> childrenByParent = [];
		Dictionary<int, List<int>> parentsByChild = [];
		for( int i = 0; i < graph.Edges.Count; i++ )
		{
			GraphEdge edge = graph.Edges[ i ];
			if( !childrenByParent.TryGetValue( edge.Parent, out List<int>? children ) )
				childrenByParent[ edge.Parent ] = children = [];
			children.Add( edge.Child );

			if( !parentsByChild.TryGetValue( edge.Child, out List<int>? parents ) )
				parentsByChild[ edge.Child ] = parents = [];
			parents.Add( edge.Parent );
		}
		return (nodesById, childrenByParent, parentsByChild);
	}
}
