using System;
using System.Collections.Generic;

using HackPDM.Core.Services;

namespace HackPDM.FileManager;

/// <summary>
/// Pure-C# rate-limiting and visible-ancestor depth resolution for folder change badges.
/// </summary>
internal static class FolderBadgePolicy
{
	public const int BadgeCooldownMs = 150;
	public const int BadgeMinIntervalMs = 50;
	public const int MaxBadgesPerWindow = 12;

	public static bool ShouldShowBadge(
		long nowTick,
		(long Tick, LocalChangeKind Kind)? recent,
		LocalChangeKind kind,
		ref long windowStartTick,
		ref int badgesInWindow )
	{
		if( recent is { } prev )
		{
			long sinceLast = nowTick - prev.Tick;
			if( sinceLast < BadgeMinIntervalMs || ( prev.Kind == kind && sinceLast < BadgeCooldownMs ) )
				return false;
		}

		if( nowTick - windowStartTick >= BadgeCooldownMs )
		{
			windowStartTick = nowTick;
			badgesInWindow = 0;
		}
		if( badgesInWindow >= MaxBadgesPerWindow )
			return false;

		badgesInWindow++;
		return true;
	}

	public static TNode? ResolveVisibleNode<TNode>(
		TNode? root,
		string[] segments,
		Func<TNode, bool> isExpanded,
		Func<TNode, IList<TNode>> getChildren,
		Func<TNode, string?> getName ) where TNode : class
	{
		if( root is null )
			return null;

		TNode current = root;
		for( int p = 0; p < segments.Length; p++ )
		{
			if( !isExpanded( current ) )
				break;
			string part = segments[ p ];
			IList<TNode> children = getChildren( current );
			TNode? next = null;
			for( int i = 0; i < children.Count; i++ )
			{
				if( string.Equals( getName( children[ i ] ), part, StringComparison.OrdinalIgnoreCase ) )
				{
					next = children[ i ];
					break;
				}
			}
			if( next is null )
				break;
			current = next;
		}
		return current;
	}
}
