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

internal sealed class DirectoryTreePlanNode(
	string name,
	string fullPath,
	int directoryId,
	PlannedFolderOrigin origin,
	int depth,
	int siblingIndex,
	bool isLastSibling,
	bool[] ancestorContinuations,
	bool isExpanded,
	IReadOnlyList<DirectoryTreePlanNode> children )
{
	public string Name { get; } = name;
	public string FullPath { get; } = fullPath;
	public int DirectoryId { get; } = directoryId;
	public PlannedFolderOrigin Origin { get; } = origin;
	public int Depth { get; } = depth;
	public int SiblingIndex { get; } = siblingIndex;
	public bool IsLastSibling { get; } = isLastSibling;
	public bool[] AncestorContinuations { get; } = ancestorContinuations;
	public bool IsExpanded { get; } = isExpanded;
	public IReadOnlyList<DirectoryTreePlanNode> Children { get; } = children;
	public bool HasSubfolders => Children.Count > 0;
}

/// <summary>
/// Pure-C# immutable directory tree snapshot and branch-continuation planner.
/// Built off the UI thread (under <c>_treeLock</c>) to avoid UI races (<c>S3-14</c>) and
/// move path/continuation allocations out of UI frames (<c>F9</c>).
/// </summary>
internal static class DirectoryTreePlan
{
	private static readonly bool[] EmptyContinuations = [];

	public static DirectoryTreePlanNode BuildPlan(
		DirectoryNode root,
		IReadOnlySet<string>? expandedPaths = null,
		bool expandAll = false,
		CancellationToken token = default )
	{
		ArgumentNullException.ThrowIfNull( root );
		return BuildNode(
			root,
			parentPath: null,
			depth: 0,
			siblingIndex: 0,
			isLastSibling: true,
			ancestorContinuations: EmptyContinuations,
			expandedPaths,
			expandAll,
			token );
	}

	public static (DirectoryTreePlanNode? Plan, int ShownCount, int TotalCount) FilterAndBuildPlan(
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
		{
			DirectoryTreePlanNode fullPlan = BuildPlan( root, expandedPaths, expandAll: false, token );
			return (fullPlan, totalCount, totalCount);
		}

		DirectoryNode? filtered = root.Filter( term );
		if( filtered is null )
			return (null, 0, totalCount);

		token.ThrowIfCancellationRequested();
		int shownCount = filtered.CountRecursive();
		DirectoryTreePlanNode filteredPlan = BuildPlan( filtered, expandedPaths: null, expandAll: true, token );
		return (filteredPlan, shownCount, totalCount);
	}

	public static PlannedFolderOrigin ResolveOrigin( DirectoryNode node )
		=> !node.IsRemote
			? PlannedFolderOrigin.LocalOnly
			: node.ExistsLocally
				? PlannedFolderOrigin.Synced
				: PlannedFolderOrigin.RemoteOnly;

	public static string? FindNearestAncestorPath( string? path, DirectoryTreePlanNode? root )
	{
		if( root is null )
			return null;
		if( string.IsNullOrEmpty( path ) )
			return root.FullPath;

		string[] parts = PwaPaths.Segments( path );
		if( parts.Length == 0 )
			return root.FullPath;

		DirectoryTreePlanNode current = root;
		int startIdx = string.Equals( parts[ 0 ], root.Name, StringComparison.OrdinalIgnoreCase ) ? 1 : 0;
		for( int i = startIdx; i < parts.Length; i++ )
		{
			DirectoryTreePlanNode? next = null;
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

	private static DirectoryTreePlanNode BuildNode(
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
		DirectoryTreePlanNode[] children;
		bool isExpanded = false;

		if( childCount > 0 )
		{
			bool[] childContinuations = depth >= 1 ? [ .. ancestorContinuations, !isLastSibling ] : EmptyContinuations;
			children = new DirectoryTreePlanNode[ childCount ];
			for( int i = 0; i < childCount; i++ )
			{
				children[ i ] = BuildNode(
					node.Children[ i ],
					fullPath,
					depth + 1,
					siblingIndex: i,
					isLastSibling: i == childCount - 1,
					childContinuations,
					expandedPaths,
					expandAll,
					token );
			}
			isExpanded = expandAll || ( expandedPaths is not null && expandedPaths.Contains( fullPath ) );
		}
		else
		{
			children = [];
		}

		return new DirectoryTreePlanNode(
			node.Name,
			fullPath,
			node.DirectoryId,
			ResolveOrigin( node ),
			depth,
			siblingIndex,
			isLastSibling,
			ancestorContinuations,
			isExpanded,
			children );
	}
}
