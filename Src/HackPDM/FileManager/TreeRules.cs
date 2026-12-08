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
	IReadOnlyList<TreePlanNode> Children )
{
	public bool HasSubfolders => Children.Count > 0;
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
			EmptyContinuations, expandedPaths, expandAll, token );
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
		if( term.Length == 0 )
			return (BuildPlan( root, expandedPaths, expandAll: false, token ), totalCount, totalCount);

		DirectoryNode? filtered = root.Filter( term );
		if( filtered is null )
			return (null, 0, totalCount);

		token.ThrowIfCancellationRequested();
		return (BuildPlan( filtered, expandedPaths: null, expandAll: true, token ), filtered.CountRecursive(), totalCount);
	}

	public static PlannedFolderOrigin ResolveOrigin( DirectoryNode node )
		=> !node.IsRemote ? PlannedFolderOrigin.LocalOnly
			: node.ExistsLocally ? PlannedFolderOrigin.Synced
			: PlannedFolderOrigin.RemoteOnly;

	public static string? FindNearestAncestorPath( string? path, TreePlanNode? root )
	{
		if( root is null )
			return null;
		string[] parts = string.IsNullOrEmpty( path ) ? [] : PwaPaths.Segments( path );
		if( parts.Length == 0 )
			return root.FullPath;

		TreePlanNode current = root;
		int startIdx = string.Equals( parts[ 0 ], root.Name, StringComparison.OrdinalIgnoreCase ) ? 1 : 0;
		for( int i = startIdx; i < parts.Length; i++ )
		{
			TreePlanNode? next = null;
			for( int c = 0; c < current.Children.Count; c++ )
			{
				if( string.Equals( current.Children[ c ].Name, parts[ i ], StringComparison.OrdinalIgnoreCase ) )
				{
					next = current.Children[ c ];
					break;
				}
			}
			if( next is null )
				break;
			current = next;
		}
		return current.FullPath;
	}

	private static TreePlanNode BuildNode(
		DirectoryNode node,
		string? parentPath,
		int depth,
		int siblingIndex,
		bool isLastSibling,
		bool[] ancestorContinuations,
		IReadOnlySet<string>? expandedPaths,
		bool expandAll,
		CancellationToken token )
	{
		token.ThrowIfCancellationRequested();
		string fullPath = parentPath is null ? node.Name : $"{parentPath}\\{node.Name}";
		int childCount = node.Children.Count;
		TreePlanNode[] children = childCount > 0 ? new TreePlanNode[ childCount ] : [];
		bool isExpanded = false;

		if( childCount > 0 )
		{
			bool[] childContinuations = depth >= 1 ? [ .. ancestorContinuations, !isLastSibling ] : EmptyContinuations;
			for( int i = 0; i < childCount; i++ )
			{
				children[ i ] = BuildNode(
					node.Children[ i ], fullPath, depth + 1, siblingIndex: i, isLastSibling: i == childCount - 1,
					childContinuations, expandedPaths, expandAll, token );
			}
			isExpanded = expandAll || expandedPaths?.Contains( fullPath ) == true;
		}

		return new TreePlanNode(
			node.Name, fullPath, node.DirectoryId, ResolveOrigin( node ),
			depth, siblingIndex, isLastSibling, ancestorContinuations, isExpanded, children );
	}
}
