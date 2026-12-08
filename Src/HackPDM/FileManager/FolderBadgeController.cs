using System;
using System.Collections.Generic;

using HackPDM.Controls;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.Storage;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

using Windows.UI;

using TreeView = Microsoft.UI.Xaml.Controls.TreeView;

namespace HackPDM.FileManager;

/// <summary>
/// Renders transient "( + ) created", "( . ) updated", and "( - ) deleted" badges on tree rows
/// with sliding-window rate limiting and coalescing via <see cref="FolderBadgeRules"/>.
/// </summary>
internal sealed class FolderBadgeController
{
	private const string ChangeBadgeTag = "change-badge";

	private static readonly SolidColorBrush CreatedBadgeBrush = new( Color.FromArgb( 255, 0x2E, 0x9E, 0x44 ) );
	private static readonly SolidColorBrush DeletedBadgeBrush = new( Color.FromArgb( 255, 0xD1, 0x34, 0x38 ) );
	private static readonly SolidColorBrush UpdatedBadgeBrush = new( Color.FromArgb( 255, 0xC7, 0x84, 0x00 ) );

	private readonly Dictionary<TreeViewNode, (long Tick, LocalChangeKind Kind)> _recentBadges = [];
	private readonly List<(Storyboard Story, Panel Panel, TextBlock Badge, EventHandler<object> Completed)> _activeBadgeStoryboards = [];
	private long _badgeWindowStartTick;
	private int _badgesInWindow;

	public int BadgesShown { get; private set; }

	public void ClearRecent() => _recentBadges.Clear();

	public void ShowBadge( TreeView tree, string treePath, LocalChangeKind kind, bool isLeft )
	{
		if( isLeft
			|| VisibleNodeFor( tree, treePath ) is not { } node
			|| tree.ContainerFromNode( node ) is not TreeViewItem { Content: Panel panel } item
			|| !item.IsLoaded )
		{
			return;
		}

		long now = Environment.TickCount64;
		(long Tick, LocalChangeKind Kind)? recent = _recentBadges.TryGetValue( node, out (long Tick, LocalChangeKind Kind) prev ) ? prev : null;
		if( !FolderBadgeRules.ShouldShowBadge( now, recent, kind, ref _badgeWindowStartTick, ref _badgesInWindow ) )
			return;

		_recentBadges[ node ] = (now, kind);

		RemoveBadges( panel );
		(string text, SolidColorBrush brush) = kind switch
		{
			LocalChangeKind.Created => ("( + ) created", CreatedBadgeBrush),
			LocalChangeKind.Deleted => ("( - ) deleted", DeletedBadgeBrush),
			_ => ("( . ) updated", UpdatedBadgeBrush),
		};
		TextBlock badge = new()
		{
			Text = text,
			Tag = ChangeBadgeTag,
			FontSize = Math.Max( 9, UIStorage.ColumnsInfo.FontSize - 1 ),
			Margin = new Thickness( 8, 0, 0, 0 ),
			VerticalAlignment = VerticalAlignment.Center,
			Foreground = brush,
			Opacity = 0,
		};
		panel.Children.Add( badge );

		DoubleAnimationUsingKeyFrames fade = new();
		fade.KeyFrames.Add( new LinearDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds( 200 ), Value = 1 } );
		fade.KeyFrames.Add( new LinearDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds( 2400 ), Value = 1 } );
		fade.KeyFrames.Add( new LinearDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds( 3200 ), Value = 0 } );
		Storyboard.SetTarget( fade, badge );
		Storyboard.SetTargetProperty( fade, nameof( UIElement.Opacity ) );
		Storyboard story = new();
		story.Children.Add( fade );
		EventHandler<object>? onCompleted = null;
		onCompleted = ( _, _ ) =>
		{
			story.Completed -= onCompleted;
			RemoveBadgeEntry( story );
			panel.Children.Remove( badge );
		};
		_activeBadgeStoryboards.Add( (story, panel, badge, onCompleted) );
		story.Completed += onCompleted;
		story.Begin();
		BadgesShown++;
	}

	public void RemoveBadges( Panel panel )
	{
		for( int i = _activeBadgeStoryboards.Count - 1; i >= 0; i-- )
		{
			if( ReferenceEquals( _activeBadgeStoryboards[ i ].Panel, panel ) )
				StopBadgeAt( i, removeFromList: true );
		}
		for( int i = panel.Children.Count - 1; i >= 0; i-- )
		{
			if( panel.Children[ i ] is TextBlock tb && ChangeBadgeTag.Equals( tb.Tag ) )
				panel.Children.RemoveAt( i );
		}
	}

	public void StopAll()
	{
		for( int i = _activeBadgeStoryboards.Count - 1; i >= 0; i-- )
			StopBadgeAt( i, removeFromList: false );
		_activeBadgeStoryboards.Clear();
		_recentBadges.Clear();
	}

	private void StopBadgeAt( int index, bool removeFromList )
	{
		(Storyboard story, Panel panel, TextBlock badge, EventHandler<object> completed) = _activeBadgeStoryboards[ index ];
		story.Completed -= completed;
		story.Stop();
		panel.Children.Remove( badge );
		if( removeFromList )
			_activeBadgeStoryboards.RemoveAt( index );
	}

	private static TreeViewNode? VisibleNodeFor( TreeView tree, string treePath )
	{
		if( tree.RootNodes.Count == 0 )
			return null;
		return FolderBadgeRules.ResolveVisibleNode(
			tree.RootNodes[ 0 ],
			PwaPaths.Segments( treePath ),
			static n => n.IsExpanded,
			static n => n.Children,
			static n => n.LinkedData.Name );
	}

	private void RemoveBadgeEntry( Storyboard story )
	{
		for( int i = _activeBadgeStoryboards.Count - 1; i >= 0; i-- )
		{
			if( ReferenceEquals( _activeBadgeStoryboards[ i ].Story, story ) )
				_activeBadgeStoryboards.RemoveAt( i );
		}
	}
}
