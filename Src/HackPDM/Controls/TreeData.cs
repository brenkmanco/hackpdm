using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Pdm;
using HackPDM.FileManager;
using HackPDM.Infrastructure;

using CommunityToolkit.Mvvm.ComponentModel;

using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;

using Windows.UI.Text;

namespace HackPDM.Controls;

public enum FolderOriginKind
{
	Synced,
	LocalOnly,
	RemoteOnly,
}

[Bindable]
public sealed partial class TreeData : ObservableObject
{
	private static readonly bool[] EmptyContinuations = [];

	private string? _cachedFullPath;
	private string? _cachedTooltipText;
	private int _cachedTooltipSubfolderCount = -1;
	private bool _cachedTooltipHasSubfolders;
	private int _knownSubfolderCount;
	private bool _hasUnrealizedChildren;

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( NameFontWeight ) )]
	public partial bool IsSelectedInTree { get; internal set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( OriginLabel ), nameof( TooltipText ) )]
	public partial FolderOriginKind Origin { get; internal set; }

	partial void OnOriginChanged( FolderOriginKind value )
	{
		this._cachedTooltipText = null;
	}

	[ObservableProperty] public partial bool IsLastSibling { get; private set; }
	[ObservableProperty] public partial bool[] AncestorContinuations { get; private set; }
	[ObservableProperty] public partial int BranchRevision { get; private set; }

	public TreeData( string? name )
	{
		Name = name;
		IsLastSibling = true;
		AncestorContinuations = EmptyContinuations;
	}

	public TreeView? ParentTree { get; internal set; }
	public TreeViewNode? Node { get; internal set; }
	public TreeData? Parent => Node?.Depth <= 0 ? null : Node?.Parent?.LinkedData;
	public int? DirectoryId { get; set; }
	public int SiblingIndex { get; private set; }
	public bool HasSubfoldersHint { get; internal set; }

	public string? Name
	{
		get => field ??= Depth < 0 ? null : PdmConstants.EmptyPlaceholder;
		set
		{
			if( field == value )
				return;
			field = value;
			this.InvalidateFullPathCache();
			this.OnPropertyChanged( nameof( this.Name ) );
		}
	}

	public string? FullPath
	{
		get
		{
			if( _cachedFullPath is not null )
				return _cachedFullPath;
			if( Depth < 0 )
				return null;
			TreeData? parent = Parent;
			return _cachedFullPath = parent is null ? Name : $"{parent.FullPath}\\{Name}";
		}
	}

	public int Depth => this.Node?.Depth ?? -1;
	public bool IsRootNode => this.Depth == 0;
	public int SubfolderCount
	{
		get
		{
			int realizedCount = this.Node?.Children.Count ?? 0;
			return realizedCount > 0 ? realizedCount : this._knownSubfolderCount;
		}
	}
	public bool HasUnrealizedChildren => this._hasUnrealizedChildren || ( this.Node?.HasUnrealizedChildren ?? false );
	public bool HasSubfolders => this.SubfolderCount > 0 || this.HasSubfoldersHint || this.HasUnrealizedChildren;
	public string SubfolderCountText => this.SubfolderCount > 0 ? this.SubfolderCount.ToString() : string.Empty;
	public Visibility SubfolderCountVisibility => ( this.SubfolderCount > 0 ).ToVisibility();
	public FontWeight NameFontWeight => this.IsRootNode || this.IsSelectedInTree ? FontWeights.SemiBold : FontWeights.Normal;

	public string OriginLabel => this.Origin switch
	{
		FolderOriginKind.LocalOnly => "Local only",
		FolderOriginKind.RemoteOnly => "Server only",
		_ => "Synced",
	};

	public string TooltipText
	{
		get
		{
			int count = this.SubfolderCount;
			bool hasSubfolders = this.HasSubfolders;
			if( this._cachedTooltipText is not null
				&& this._cachedTooltipSubfolderCount == count
				&& this._cachedTooltipHasSubfolders == hasSubfolders ) {
				return this._cachedTooltipText;
			}
			this._cachedTooltipSubfolderCount = count;
			this._cachedTooltipHasSubfolders = hasSubfolders;
			string subfolderSuffix = count > 0
				? $" · {count} subfolder{( count == 1 ? "" : "s" )}"
				: hasSubfolders ? " · Has subfolders" : string.Empty;
			return this._cachedTooltipText = $"{this.FullPath ?? this.Name}\n{this.OriginLabel}{subfolderSuffix}";
		}
	}

	public bool IsExpanded
	{
		get => Node?.IsExpanded ?? false;
		set
		{
			if( Node is null || Node.IsExpanded == value )
				return;
			Node.IsExpanded = value;
			NotifyBranchChanged();
		}
	}

	internal void InvalidateFullPathCache()
	{
		_cachedFullPath = null;
		_cachedTooltipText = null;
		if( Node is not { Children.Count: > 0 } node )
			return;
		for( int i = 0; i < node.Children.Count; i++ )
			node.Children[ i ].LinkedData.InvalidateFullPathCache();
	}

	internal void ApplyPrecomputedBranchState( bool isLastSibling, bool[] ancestorContinuations, int siblingIndex, string? fullPath )
	{
		this.SiblingIndex = siblingIndex;
		this.IsLastSibling = isLastSibling;
		this.AncestorContinuations = ancestorContinuations;
		this._cachedFullPath = fullPath;
		this._cachedTooltipText = null;
		this.BranchRevision++;
	}

	internal void ApplySubfolderState( bool hasSubfoldersHint, int knownSubfolderCount, bool hasUnrealizedChildren )
	{
		this.HasSubfoldersHint = hasSubfoldersHint;
		this._knownSubfolderCount = Math.Max( 0, knownSubfolderCount );
		this._hasUnrealizedChildren = hasUnrealizedChildren;
		this._cachedTooltipText = null;
	}

	internal void NotifyBranchChanged()
	{
		this._cachedTooltipText = null;
		this.BranchRevision++;
		this.OnPropertyChanged( nameof( this.IsExpanded ) );
		this.OnPropertyChanged( nameof( this.SubfolderCount ) );
		this.OnPropertyChanged( nameof( this.HasUnrealizedChildren ) );
		this.OnPropertyChanged( nameof( this.HasSubfolders ) );
		this.OnPropertyChanged( nameof( this.SubfolderCountText ) );
		this.OnPropertyChanged( nameof( this.SubfolderCountVisibility ) );
		this.OnPropertyChanged( nameof( this.TooltipText ) );
	}
}

public static class TreeViewExtensions
{
	private static readonly ConditionalWeakTable<TreeViewNode, TreeData> LinkedNodeData = new();

	extension( TreeViewNode node )
	{
		public TreeData LinkedData
		{
			get
			{
				if( node.Content is TreeData existing && ReferenceEquals( existing.Node, node ) )
					return existing;
				TreeData? content = node.Content as TreeData;
				LinkedNodeData.TryGetValue( node, out TreeData? linked );
				if( linked is not null && content is not null && linked != content )
					linked.Name ??= content.Name;
				linked ??= content ?? new( "" );
				LinkedNodeData.AddOrUpdate( node, linked );
				linked.Node = node;
				node.Content = linked;
				return linked;
			}
		}
	}

	extension( TreeViewNode? node )
	{
		public void UpdateBreadCrumbCollection( ObservableCollection<TreeData>? collection )
		{
			if( collection is null )
				return;
			if( node is null )
			{
				if( collection is RangeObservableCollection<TreeData> range )
					range.ClearIfNonEmpty();
				else
					collection.Clear();
				return;
			}

			List<TreeViewNode> steps = node.GetNodePath();
			List<TreeData> items = new( steps.Count );
			for( int i = 0; i < steps.Count; i++ )
				items.Add( steps[ i ].LinkedData );

			if( collection is RangeObservableCollection<TreeData> rangeCol )
			{
				rangeCol.ReplaceAll( items );
				return;
			}
			collection.Clear();
			for( int i = 0; i < items.Count; i++ )
				collection.Add( items[ i ] );
		}

		public List<TreeViewNode> GetNodePath()
		{
			List<TreeViewNode> path = [];
			for( TreeViewNode? current = node; current is { Depth: >= 0 }; current = current.Parent )
				path.Add( current );
			path.Reverse();
			return path;
		}
	}

	extension( TreeData node )
	{
		public void EnsureVisible( TreeView tree )
		{
			ArgumentNullException.ThrowIfNull( node );
			ArgumentNullException.ThrowIfNull( tree );
			for( TreeData? current = node.Parent; current is not null; current = current.Parent )
				current.IsExpanded = true;
			tree.SelectedNode = node.Node;
			( tree.ContainerFromNode( node.Node ) as TreeViewItem )?.StartBringIntoView();
		}
	}

	public static TreeData? FindTreeNode( this TreeView view, string path )
	{
		ArgumentNullException.ThrowIfNull( view );
		if( string.IsNullOrEmpty( path ) )
			return null;
		string[] parts = path.Split( '\\', StringSplitOptions.RemoveEmptyEntries );
		if( parts.Length == 0 )
			return null;

		TreeViewNode? node = FindByName( view.RootNodes, parts[ 0 ] );
		if( node is null && view.RootNodes.Count == 1 && string.Equals( parts[ 0 ], PwaPaths.Root, StringComparison.OrdinalIgnoreCase ) )
			node = view.RootNodes[ 0 ];
		for( int p = 1; p < parts.Length && node is not null; p++ )
			node = FindByName( node.Children, parts[ p ] );
		return node?.LinkedData;
	}

	public static void SetAllExpanded( this TreeView view, bool expanded )
	{
		ArgumentNullException.ThrowIfNull( view );
		for( int i = 0; i < view.RootNodes.Count; i++ )
			SetSubtreeExpanded( view.RootNodes[ i ], expanded, keepRootOpen: !expanded );
	}

	private static TreeViewNode? FindByName( IList<TreeViewNode> nodes, string name )
	{
		for( int i = 0; i < nodes.Count; i++ )
		{
			if( string.Equals( nodes[ i ].LinkedData.Name, name, StringComparison.OrdinalIgnoreCase ) )
				return nodes[ i ];
		}
		return null;
	}

	private static void SetSubtreeExpanded( TreeViewNode node, bool expanded, bool keepRootOpen )
	{
		bool targetExpanded = ( keepRootOpen && node.Depth == 0 ) || expanded;
		bool canApply = targetExpanded
			? node.Children.Count > 0 && !node.HasUnrealizedChildren
			: node.IsExpanded;
		if( canApply && node.IsExpanded != targetExpanded ) {
			node.LinkedData.IsExpanded = targetExpanded;
		}
		for( int i = 0; i < node.Children.Count; i++ ) {
			SetSubtreeExpanded( node.Children[ i ], expanded, keepRootOpen: false );
		}
	}
}

internal static class DirectoryTreeBuilder
{
	private const int DefaultSliceBudgetMs = 4;
	private const int SliceCheckBatch = 8;

	public static async Task BuildSlicedAsync(
		TreeView tree,
		TreePlanNode plan,
		int sliceBudgetMs = DefaultSliceBudgetMs,
		CancellationToken token = default )
	{
		ArgumentNullException.ThrowIfNull( tree );
		ArgumentNullException.ThrowIfNull( plan );
		if( token.IsCancellationRequested ) {
			return;
		}

		bool materializeRootChildren = plan.IsExpanded && plan.Children.Count > 0;
		bool rootHasUnrealized = !materializeRootChildren && ( plan.Children.Count > 0 || plan.HasUnrealizedChildren );
		TreeViewNode rootNode = CreateNodeFromPlan( tree, plan, rootHasUnrealized );
		if( materializeRootChildren ) {
			Stack<(TreePlanNode Plan, TreeViewNode UiNode)> stack = new();
			stack.Push( (plan, rootNode) );
			Stopwatch sw = Stopwatch.StartNew();
			int opsInSlice = 0;

			while( stack.Count > 0 ) {
				if( token.IsCancellationRequested ) {
					return;
				}
				(TreePlanNode currentPlan, TreeViewNode currentUi) = stack.Pop();
				for( int i = 0; i < currentPlan.Children.Count; i++ ) {
					TreePlanNode childPlan = currentPlan.Children[ i ];
					bool materializeGrandChildren = childPlan.IsExpanded && childPlan.Children.Count > 0;
					bool childHasUnrealized = !materializeGrandChildren && ( childPlan.Children.Count > 0 || childPlan.HasUnrealizedChildren );
					TreeViewNode childUi = CreateNodeFromPlan( tree, childPlan, childHasUnrealized );
					currentUi.Children.Add( childUi );

					if( materializeGrandChildren ) {
						childUi.IsExpanded = true;
						stack.Push( (childPlan, childUi) );
					}

					if( ++opsInSlice >= SliceCheckBatch ) {
						opsInSlice = 0;
						if( sw.ElapsedMilliseconds >= sliceBudgetMs ) {
							if( !await UiDispatcher.TryYieldSliceAsync( token ) ) {
								return;
							}
							sw.Restart();
						}
					}
				}
			}

			rootNode.IsExpanded = true;
		}

		if( token.IsCancellationRequested ) {
			return;
		}
		tree.RootNodes.Clear();
		tree.RootNodes.Add( rootNode );
	}

	public static async Task PopulateChildrenLayerAsync(
		TreeView tree,
		TreeViewNode parentUi,
		IReadOnlyList<TreePlanNode> childPlans,
		int sliceBudgetMs = DefaultSliceBudgetMs,
		CancellationToken token = default )
	{
		ArgumentNullException.ThrowIfNull( tree );
		ArgumentNullException.ThrowIfNull( parentUi );
		ArgumentNullException.ThrowIfNull( childPlans );
		if( token.IsCancellationRequested ) {
			return;
		}

		if( parentUi.Children.Count == 0 ) {
			await AppendChildrenLayerSlicedAsync( tree, parentUi, childPlans, sliceBudgetMs, token );
		} else {
			await ReconcileChildrenLayerSlicedAsync( tree, parentUi, childPlans, sliceBudgetMs, token );
		}

		if( token.IsCancellationRequested ) {
			return;
		}

		parentUi.HasUnrealizedChildren = false;
		if( childPlans.Count == 0 && parentUi.IsExpanded ) {
			parentUi.IsExpanded = false;
		}
		TreeData parentData = parentUi.LinkedData;
		parentData.ApplySubfolderState( hasSubfoldersHint: childPlans.Count > 0, knownSubfolderCount: childPlans.Count, hasUnrealizedChildren: false );
		parentData.NotifyBranchChanged();
	}

	private static async Task AppendChildrenLayerSlicedAsync(
		TreeView tree,
		TreeViewNode parentUi,
		IReadOnlyList<TreePlanNode> childPlans,
		int sliceBudgetMs,
		CancellationToken token )
	{
		Stopwatch sw = Stopwatch.StartNew();
		int opsInSlice = 0;
		for( int i = 0; i < childPlans.Count; i++ ) {
			if( token.IsCancellationRequested ) {
				return;
			}
			TreePlanNode childPlan = childPlans[ i ];
			bool childHasUnrealized = childPlan.Children.Count > 0 || childPlan.HasUnrealizedChildren;
			TreeViewNode childUi = CreateNodeFromPlan( tree, childPlan, childHasUnrealized );
			parentUi.Children.Add( childUi );

			if( ++opsInSlice >= SliceCheckBatch ) {
				opsInSlice = 0;
				if( sw.ElapsedMilliseconds >= sliceBudgetMs ) {
					if( !await UiDispatcher.TryYieldSliceAsync( token ) ) {
						return;
					}
					sw.Restart();
				}
			}
		}
	}

	private static async Task ReconcileChildrenLayerSlicedAsync(
		TreeView tree,
		TreeViewNode parentUi,
		IReadOnlyList<TreePlanNode> childPlans,
		int sliceBudgetMs,
		CancellationToken token )
	{
		Dictionary<string, TreeViewNode> existingByName = new( parentUi.Children.Count, PwaPaths.PathComparer );
		for( int i = 0; i < parentUi.Children.Count; i++ ) {
			TreeViewNode existing = parentUi.Children[ i ];
			if( existing.LinkedData.Name is { Length: > 0 } existingName ) {
				existingByName.TryAdd( existingName, existing );
			}
		}

		HashSet<string> wantedNames = new( childPlans.Count, PwaPaths.PathComparer );
		for( int i = 0; i < childPlans.Count; i++ ) {
			wantedNames.Add( childPlans[ i ].Name );
		}

		for( int i = parentUi.Children.Count - 1; i >= 0; i-- ) {
			string? existingName = parentUi.Children[ i ].LinkedData.Name;
			if( existingName is null || !wantedNames.Contains( existingName ) ) {
				parentUi.Children.RemoveAt( i );
			}
		}

		Stopwatch sw = Stopwatch.StartNew();
		int opsInSlice = 0;
		for( int i = 0; i < childPlans.Count; i++ ) {
			if( token.IsCancellationRequested ) {
				return;
			}
			TreePlanNode childPlan = childPlans[ i ];
			if( existingByName.TryGetValue( childPlan.Name, out TreeViewNode? existing ) ) {
				bool wasLastSibling = existing.LinkedData.IsLastSibling;
				bool hasUnrealized = existing.Children.Count == 0
					&& ( childPlan.Children.Count > 0 || childPlan.HasUnrealizedChildren );
				ApplyPlanMetadata( tree, existing, childPlan, hasUnrealized );
				if( wasLastSibling != childPlan.IsLastSibling && existing.Children.Count > 0 ) {
					UpdateDescendantContinuations( existing, childPlan.Depth, !childPlan.IsLastSibling );
				}
				existing.LinkedData.NotifyBranchChanged();
				EnsureChildAtIndex( parentUi.Children, existing, i );
			} else {
				bool childHasUnrealized = childPlan.Children.Count > 0 || childPlan.HasUnrealizedChildren;
				TreeViewNode childUi = CreateNodeFromPlan( tree, childPlan, childHasUnrealized );
				if( i < parentUi.Children.Count ) {
					parentUi.Children.Insert( i, childUi );
				} else {
					parentUi.Children.Add( childUi );
				}
			}

			if( ++opsInSlice >= SliceCheckBatch ) {
				opsInSlice = 0;
				if( sw.ElapsedMilliseconds >= sliceBudgetMs ) {
					if( !await UiDispatcher.TryYieldSliceAsync( token ) ) {
						return;
					}
					sw.Restart();
				}
			}
		}
	}

	private static void EnsureChildAtIndex( IList<TreeViewNode> children, TreeViewNode target, int targetIndex )
	{
		if( targetIndex < children.Count && ReferenceEquals( children[ targetIndex ], target ) ) {
			return;
		}
		int currentIndex = children.IndexOf( target );
		if( currentIndex >= 0 ) {
			children.RemoveAt( currentIndex );
		}
		if( targetIndex <= children.Count ) {
			children.Insert( targetIndex, target );
		} else {
			children.Add( target );
		}
	}

	private static void UpdateDescendantContinuations( TreeViewNode ancestor, int ancestorDepth, bool hasContinuation )
	{
		if( ancestorDepth < 1 ) {
			return;
		}
		int continuationColumn = ancestorDepth - 1;
		Stack<TreeViewNode> stack = new();
		for( int i = 0; i < ancestor.Children.Count; i++ ) {
			stack.Push( ancestor.Children[ i ] );
		}

		while( stack.Count > 0 ) {
			TreeViewNode current = stack.Pop();
			TreeData data = current.LinkedData;
			bool[] prev = data.AncestorContinuations;
			if( continuationColumn < prev.Length && prev[ continuationColumn ] != hasContinuation ) {
				bool[] updated = [ .. prev ];
				updated[ continuationColumn ] = hasContinuation;
				data.ApplyPrecomputedBranchState( data.IsLastSibling, updated, data.SiblingIndex, data.FullPath );
			}
			for( int i = 0; i < current.Children.Count; i++ ) {
				stack.Push( current.Children[ i ] );
			}
		}
	}

	private static TreeViewNode CreateNodeFromPlan( TreeView tree, TreePlanNode plan, bool hasUnrealized )
	{
		TreeViewNode node = new();
		ApplyPlanMetadata( tree, node, plan, hasUnrealized );
		return node;
	}

	private static void ApplyPlanMetadata( TreeView tree, TreeViewNode node, TreePlanNode plan, bool hasUnrealized )
	{
		node.HasUnrealizedChildren = hasUnrealized;
		TreeData data = node.LinkedData;
		data.ParentTree = tree;
		data.Name = plan.Name;
		data.DirectoryId = plan.DirectoryId;
		data.Origin = (FolderOriginKind)plan.Origin;
		int knownCount = plan.ChildrenLoaded
			? Math.Max( plan.KnownSubfolderCount, plan.Children.Count )
			: 0;
		bool hasHint = plan.HasSubfolders || knownCount > 0 || hasUnrealized;
		data.ApplySubfolderState( hasHint, knownCount, hasUnrealized );
		data.ApplyPrecomputedBranchState( plan.IsLastSibling, plan.AncestorContinuations, plan.SiblingIndex, plan.FullPath );
	}
}