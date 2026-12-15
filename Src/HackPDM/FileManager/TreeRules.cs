using System;
using System.Collections.Generic;
using System.Threading;

using HackPDM.Core.Pdm;

namespace HackPDM.FileManager;

public enum PlannedFolderOrigin
{
	Synced,
	LocalOnly,
	RemoteOnly,
}

internal sealed record TreePlanNode(
	string Name,
	string FullPath,
	int DirectoryId,
	PlannedFolderOrigin Origin,
	int Depth,
	int SiblingIndex,
	bool IsLastSibling,
	bool[] AncestorContinuations,
	bool IsExpanded,
	IReadOnlyList<TreePlanNode> Children,
	bool ChildrenLoaded = true,
	bool HasUnrealizedChildren = false,
	int KnownSubfolderCount = 0 )
{
	public bool HasSubfolders => this.Children.Count > 0 || this.HasUnrealizedChildren;
}

/// <summary>Pure-C# immutable directory tree snapshot and branch-continuation rules.</summary>
internal static class TreeRules
{
	private static readonly bool[] EmptyContinuations = [];

	public static TreePlanNode BuildPlan(
		DirectoryNode root,
		IReadOnlySet<string>? expandedPaths = null,
		bool expandAll = false,
		CancellationToken token = default )
	{
		ArgumentNullException.ThrowIfNull( root );
		return BuildNode(
			root, parentPath: null, depth: 0, siblingIndex: 0, isLastSibling: true,
			EmptyContinuations, expandedPaths, expandAll, token, throwOnCancel: true )!;
	}

	public static TreePlanNode? TryBuildPlan(
		DirectoryNode root,
		IReadOnlySet<string>? expandedPaths = null,
		bool expandAll = false,
		CancellationToken token = default )
	{
		ArgumentNullException.ThrowIfNull( root );
		return BuildNode(
			root, parentPath: null, depth: 0, siblingIndex: 0, isLastSibling: true,
			EmptyContinuations, expandedPaths, expandAll, token, throwOnCancel: false );
	}

	public static IReadOnlyList<TreePlanNode> BuildChildrenPlan(
		DirectoryNode parent,
		string parentFullPath,
		int parentDepth,
		bool parentIsLastSibling,
		bool[] parentAncestorContinuations,
		IReadOnlySet<string>? expandedPaths = null,
		CancellationToken token = default )
	{
		ArgumentNullException.ThrowIfNull( parent );
		ArgumentException.ThrowIfNullOrEmpty( parentFullPath );
		ArgumentNullException.ThrowIfNull( parentAncestorContinuations );
		if( token.IsCancellationRequested || parent.Children.Count == 0 ) {
			return [];
		}

		int childCount = parent.Children.Count;
		TreePlanNode[] children = new TreePlanNode[ childCount ];
		bool[] childContinuations = parentDepth >= 1
			? [ .. parentAncestorContinuations, !parentIsLastSibling ]
			: EmptyContinuations;

		for( int i = 0; i < childCount; i++ ) {
			if( token.IsCancellationRequested ) {
				return [];
			}
			DirectoryNode child = parent.Children[ i ];
			string childFullPath = $"{parentFullPath}\\{child.Name}";
			bool childLoaded = child.ChildrenLoaded;
			int grandChildCount = child.Children.Count;
			bool hasUnrealized = ( !childLoaded && child.HasChildrenHint ) || grandChildCount > 0;
			int knownSubfolderCount = childLoaded ? grandChildCount : 0;

			children[ i ] = new TreePlanNode(
				child.Name,
				childFullPath,
				child.DirectoryId,
				ResolveOrigin( child ),
				parentDepth + 1,
				SiblingIndex: i,
				IsLastSibling: i == childCount - 1,
				AncestorContinuations: childContinuations,
				IsExpanded: false,
				Children: [],
				ChildrenLoaded: childLoaded,
				HasUnrealizedChildren: hasUnrealized,
				KnownSubfolderCount: knownSubfolderCount );
		}

		return children;
	}

	public static (TreePlanNode? Plan, int ShownCount, int TotalCount) FilterAndBuildPlan(
		DirectoryNode root,
		string? query,
		IReadOnlySet<string>? expandedPaths = null,
		CancellationToken token = default )
	{
		ArgumentNullException.ThrowIfNull( root );
		token.ThrowIfCancellationRequested();

		int totalCount = root.CountRecursive();
		string term = query?.Trim() ?? string.Empty;
		if( term.Length == 0 ) {
			return (BuildPlan( root, expandedPaths, expandAll: false, token ), totalCount, totalCount);
		}

		DirectoryNode? filtered = root.Filter( term );
		if( filtered is null ) {
			return (null, 0, totalCount);
		}

		token.ThrowIfCancellationRequested();
		return (BuildPlan( filtered, expandedPaths: null, expandAll: true, token ), filtered.CountRecursive(), totalCount);
	}

	public static (TreePlanNode? Plan, int ShownCount, int TotalCount) TryFilterAndBuildPlan(
		DirectoryNode root,
		string? query,
		IReadOnlySet<string>? expandedPaths = null,
		CancellationToken token = default )
	{
		ArgumentNullException.ThrowIfNull( root );
		if( token.IsCancellationRequested ) {
			return (null, 0, 0);
		}

		int totalCount = root.CountRecursive();
		string term = query?.Trim() ?? string.Empty;
		if( term.Length == 0 ) {
			return (TryBuildPlan( root, expandedPaths, expandAll: false, token ), totalCount, totalCount);
		}

		DirectoryNode? filtered = root.Filter( term );
		if( filtered is null || token.IsCancellationRequested ) {
			return (null, 0, totalCount);
		}

		TreePlanNode? plan = TryBuildPlan( filtered, expandedPaths: null, expandAll: true, token );
		return plan is null ? (null, 0, totalCount) : (plan, filtered.CountRecursive(), totalCount);
	}

	public static PlannedFolderOrigin ResolveOrigin( DirectoryNode node )
		=> !node.IsRemote ? PlannedFolderOrigin.LocalOnly
			: node.ExistsLocally ? PlannedFolderOrigin.Synced
			: PlannedFolderOrigin.RemoteOnly;

	public static string? FindNearestAncestorPath( string? path, TreePlanNode? root )
	{
		if( root is null ) {
			return null;
		}
		string[] parts = string.IsNullOrEmpty( path ) ? [] : PwaPaths.Segments( path );
		if( parts.Length == 0 ) {
			return root.FullPath;
		}

		TreePlanNode current = root;
		int startIdx = string.Equals( parts[ 0 ], root.Name, StringComparison.OrdinalIgnoreCase ) ? 1 : 0;
		for( int i = startIdx; i < parts.Length; i++ ) {
			TreePlanNode? next = null;
			for( int c = 0; c < current.Children.Count; c++ ) {
				if( string.Equals( current.Children[ c ].Name, parts[ i ], StringComparison.OrdinalIgnoreCase ) ) {
					next = current.Children[ c ];
					break;
				}
			}
			if( next is null ) {
				break;
			}
			current = next;
		}
		return current.FullPath;
	}

	private static TreePlanNode? BuildNode(
		DirectoryNode node,
		string? parentPath,
		int depth,
		int siblingIndex,
		bool isLastSibling,
		bool[] ancestorContinuations,
		IReadOnlySet<string>? expandedPaths,
		bool expandAll,
		CancellationToken token,
		bool throwOnCancel )
	{
		if( token.IsCancellationRequested ) {
			if( throwOnCancel ) {
				token.ThrowIfCancellationRequested();
			}
			return null;
		}

		string fullPath = parentPath is null ? node.Name : $"{parentPath}\\{node.Name}";
		bool childrenLoaded = node.ChildrenLoaded;
		int childCount = node.Children.Count;
		bool hasHintedUnrealized = !childrenLoaded && node.HasChildrenHint;
		bool hasAnySubfolders = childCount > 0 || hasHintedUnrealized;
		int knownSubfolderCount = childrenLoaded ? childCount : 0;

		bool shouldExpand = hasAnySubfolders
			&& ( expandAll
				|| ( expandedPaths is not null && expandedPaths.Contains( fullPath ) )
				|| ( depth == 0 && ( expandedPaths is null || expandedPaths.Count == 0 ) ) );

		bool materializeChildren = shouldExpand && childCount > 0;
		TreePlanNode[] children = materializeChildren ? new TreePlanNode[ childCount ] : [];
		bool isExpanded = false;
		bool hasUnrealizedChildren;

		if( materializeChildren ) {
			bool[] childContinuations = depth >= 1 ? [ .. ancestorContinuations, !isLastSibling ] : EmptyContinuations;
			for( int i = 0; i < childCount; i++ ) {
				TreePlanNode? child = BuildNode(
					node.Children[ i ], fullPath, depth + 1, siblingIndex: i, isLastSibling: i == childCount - 1,
					childContinuations, expandedPaths, expandAll, token, throwOnCancel );
				if( child is null ) {
					return null;
				}
				children[ i ] = child;
			}
			isExpanded = true;
			hasUnrealizedChildren = false;
		} else {
			hasUnrealizedChildren = hasAnySubfolders;
		}

		return new TreePlanNode(
			node.Name,
			fullPath,
			node.DirectoryId,
			ResolveOrigin( node ),
			depth,
			siblingIndex,
			isLastSibling,
			ancestorContinuations,
			isExpanded,
			children,
			ChildrenLoaded: childrenLoaded,
			HasUnrealizedChildren: hasUnrealizedChildren,
			KnownSubfolderCount: knownSubfolderCount );
	}
}