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
		GraphThemeTransitionKind kind = ( targetTheme == currentTheme, loadedNodeCount == 0 || layoutNodeCount == 0 ) switch
		{
			( true, _ ) => GraphThemeTransitionKind.CancelPendingOnly,
			( false, true ) => GraphThemeTransitionKind.ApplyThemeOnly,
			_ when targetTheme.Form.Layout == currentTheme.Form.Layout => GraphThemeTransitionKind.RecolorSync,
			_ => GraphThemeTransitionKind.ArrangeAsync,
		};
		return new GraphThemeTransition( kind );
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
		=> !NeedsLayoutRearrange( arrangedTheme.Form.Layout, liveTheme.Form.Layout ) ? liveTheme : arrangedTheme;

	public static FocusNodePlan ComputeFocusPlan(
		IReadOnlyList<int> entryIds,
		IReadOnlyList<int> currentRoots,
		int targetNodeId )
	{
		int? entryIndex = null;
		for( int i = 0; i < entryIds.Count; i++ ) {
			if( entryIds[ i ] == targetNodeId ) {
				entryIndex = i;
				break;
			}
		}

		bool alreadyFocused = currentRoots.Count == 1 && currentRoots[ 0 ] == targetNodeId;
		return new FocusNodePlan( entryIndex, ClearListSelection: entryIndex is null, ShouldReloadRoots: !alreadyFocused );
	}

	public static int ToLimit( double value )
		=> double.IsFinite( value ) ? Math.Max( 0, ( int )Math.Round( value ) ) : 0;

	public static string FormatLimitsSummary( GraphLimits limits )
	{
		if( !limits.Any )
			return "Limits";
		(int Value, string Label)[] fields =
		[
			(limits.MaxDepth, "depth"),
			(limits.MaxBreadth, "breadth"),
			(limits.MaxBranchDepth, "branches"),
		];
		return string.Join( " · ", fields.Where( static f => f.Value > 0 ).Select( static f => $"{f.Label} {f.Value}" ) );
	}

	public static string FormatPathFocusText( IReadOnlyList<int> pathTargets, Func<int, string?> resolveName )
		=> pathTargets.Count == 0 ? string.Empty
			: pathTargets.Count == 1 && resolveName( pathTargets[ 0 ] ) is { Length: > 0 } name ? $"Paths to {name}"
			: $"Paths to {pathTargets.Count} files";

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
		string emptyText = currentDirection == hiddenInDirection ? "not shown in this view" : "nothing";
		if( ids is null || ids.Count == 0 )
			return emptyText;

		List<string> names =
		[
			.. ids.Distinct()
				.Select( resolveName )
				.OfType<string>()
				.Where( static n => n.Length > 0 )
				.OrderBy( static n => n, StringComparer.OrdinalIgnoreCase )
		];
		if( names.Count == 0 )
			return emptyText;

		string list = string.Join( ", ", names.Take( 4 ) ) + ( names.Count > 4 ? $", +{names.Count - 4} more" : "" );
		return names.Count == 1 ? list : $"{names.Count} files: {list}";
	}

	public static (
		Dictionary<int, GraphNode> NodesById,
		Dictionary<int, List<int>> ChildrenByParent,
		Dictionary<int, List<int>> ParentsByChild) IndexGraph( DependencyGraph graph )
	{
		Dictionary<int, GraphNode> nodesById = new( graph.Nodes.Count );
		foreach( GraphNode node in graph.Nodes )
			nodesById[ node.Id ] = node;
		Dictionary<int, List<int>> childrenByParent = [];
		Dictionary<int, List<int>> parentsByChild = [];
		foreach( GraphEdge edge in graph.Edges ) {
			AddEdge( childrenByParent, edge.Parent, edge.Child );
			AddEdge( parentsByChild, edge.Child, edge.Parent );
		}
		return (nodesById, childrenByParent, parentsByChild);

		static void AddEdge( Dictionary<int, List<int>> map, int key, int value )
		{
			if( !map.TryGetValue( key, out List<int>? list ) )
				map[ key ] = list = [];
			list.Add( value );
		}
	}

	public static bool CanLocateNode( GraphNode? node, bool isOperationBusy = false )
		=> EntryActionRules.CanLocateGraphNode( node, isOperationBusy );

	public static bool CanFocusNode(
		GraphNode? node,
		IReadOnlyList<int>? currentRoots = null,
		bool isOperationBusy = false )
		=> EntryActionRules.CanFocusGraphNode( node, currentRoots, isOperationBusy );

	public static bool CanShowPathsToNode(
		GraphNode? node,
		IReadOnlyList<int>? currentPathTargets = null,
		bool isOperationBusy = false )
		=> EntryActionRules.CanShowPathsToGraphNode( node, currentPathTargets, isOperationBusy );

	public static bool CanShowPathsToSelection(
		IReadOnlyList<int> selectedIds,
		IReadOnlyList<int>? currentPathTargets = null,
		bool isOperationBusy = false )
		=> EntryActionRules.CanShowPathsToGraphSelection( selectedIds, currentPathTargets, isOperationBusy );

	public static bool CanShowFullGraph( bool isPathFocused, bool isOperationBusy = false )
		=> EntryActionRules.CanShowFullGraph( isPathFocused, isOperationBusy );
}