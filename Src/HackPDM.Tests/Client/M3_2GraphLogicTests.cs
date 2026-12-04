using HackPDM.Core.Graph;
using HackPDM.Core.Theming;
using HackPDM.Graph;

namespace HackPDM.Tests.Client;

public sealed class M3_2GraphLogicTests
{
	[Fact]
	public void EvaluateThemeTransition_HandlesEmptySameLayoutDifferentLayoutAndRevertRace()
	{
		GraphTheme darkDefault = GraphThemes.From( PaletteName.Dark, FormName.Default );
		GraphTheme lightDefault = GraphThemes.From( PaletteName.Light, FormName.Default );
		GraphTheme navyFancy = GraphThemes.From( PaletteName.NavyBlue, FormName.Fancy );

		// Empty graph only applies theme without scheduling layout work.
		Assert.Equal(
			GraphThemeTransitionKind.ApplyThemeOnly,
			GraphViewLogic.EvaluateThemeTransition( darkDefault, navyFancy, loadedNodeCount: 0, layoutNodeCount: 0 ).Kind );

		// Same layout palette switch applies synchronously without async arrange.
		Assert.Equal(
			GraphThemeTransitionKind.RecolorSync,
			GraphViewLogic.EvaluateThemeTransition( darkDefault, lightDefault, loadedNodeCount: 5, layoutNodeCount: 5 ).Kind );

		// Different layout switches require async arrange before mutating Graph.Theme.
		Assert.Equal(
			GraphThemeTransitionKind.ArrangeAsync,
			GraphViewLogic.EvaluateThemeTransition( darkDefault, navyFancy, loadedNodeCount: 5, layoutNodeCount: 5 ).Kind );

		// T0 -> T1 -> T0 revert while T1 is in flight still sees Graph.Theme == T0; must cancel pending T1!
		Assert.Equal(
			GraphThemeTransitionKind.CancelPendingOnly,
			GraphViewLogic.EvaluateThemeTransition( darkDefault, darkDefault, loadedNodeCount: 5, layoutNodeCount: 5 ).Kind );
	}

	[Fact]
	public void CanCommitThemeArrangement_RejectsStaleThemeSupersededGenerationOrLeftView()
	{
		GraphTheme darkDefault = GraphThemes.From( PaletteName.Dark, FormName.Default );
		GraphTheme navyFancy = GraphThemes.From( PaletteName.NavyBlue, FormName.Fancy );
		GraphLayoutResult layout = new( [], [], 100, 100 );

		Assert.True( GraphViewLogic.CanCommitThemeArrangement(
			isLeft: false,
			isCancelled: false,
			arranged: layout,
			targetTheme: navyFancy,
			liveAppTheme: navyFancy,
			expectedGeneration: 3,
			currentGeneration: 3 ) );

		// Reverted or switched to another theme mid-flight:
		Assert.False( GraphViewLogic.CanCommitThemeArrangement(
			isLeft: false,
			isCancelled: false,
			arranged: layout,
			targetTheme: navyFancy,
			liveAppTheme: darkDefault,
			expectedGeneration: 3,
			currentGeneration: 4 ) );

		// Same theme after T0 -> T1 -> T0 -> T1, superseded generation:
		Assert.False( GraphViewLogic.CanCommitThemeArrangement(
			isLeft: false,
			isCancelled: false,
			arranged: layout,
			targetTheme: navyFancy,
			liveAppTheme: navyFancy,
			expectedGeneration: 3,
			currentGeneration: 5 ) );

		// Left view, cancelled, or null arrangement:
		Assert.False( GraphViewLogic.CanCommitThemeArrangement( true, false, layout, navyFancy, navyFancy, 1, 1 ) );
		Assert.False( GraphViewLogic.CanCommitThemeArrangement( false, true, layout, navyFancy, navyFancy, 1, 1 ) );
		Assert.False( GraphViewLogic.CanCommitThemeArrangement( false, false, null, navyFancy, navyFancy, 1, 1 ) );
	}

	[Fact]
	public void NeedsLayoutRearrange_DetectsFormLayoutChangesMidLoad()
	{
		LayoutOptions def = GraphThemes.Form( FormName.Default ).Layout;
		LayoutOptions fancy = GraphThemes.Form( FormName.Fancy ).Layout;
		LayoutOptions compact = GraphThemes.Form( FormName.Compact ).Layout;

		Assert.False( GraphViewLogic.NeedsLayoutRearrange( def, GraphThemes.Form( FormName.Default ).Layout ) );
		Assert.True( GraphViewLogic.NeedsLayoutRearrange( def, fancy ) );
		Assert.True( GraphViewLogic.NeedsLayoutRearrange( compact, fancy ) );
	}

	[Fact]
	public void ResolveFinalRenderTheme_AdoptsMidLoadPaletteChangeWhenLayoutMatches_AndKeepsArrangedWhenLayoutDiffers()
	{
		GraphTheme darkDefault = GraphThemes.From( PaletteName.Dark, FormName.Default );
		GraphTheme lightDefault = GraphThemes.From( PaletteName.Light, FormName.Default );
		GraphTheme navyFancy = GraphThemes.From( PaletteName.NavyBlue, FormName.Fancy );

		// Mid-load / mid-refilter palette-only change (Dark/Default -> Light/Default): emit live Light/Default palette!
		Assert.Equal( lightDefault, GraphViewLogic.ResolveFinalRenderTheme( darkDefault, lightDefault ) );

		// Layout mismatch (Default boxes vs Fancy live theme): preserve arranged theme until rearranged!
		Assert.Equal( darkDefault, GraphViewLogic.ResolveFinalRenderTheme( darkDefault, navyFancy ) );
	}

	[Fact]
	public void ComputeFocusPlan_AvoidsRedundantReloadWhenAlreadySoleRoot_AndClearsOnlyWhenMissingFromEntries()
	{
		int[] entries = [ 10, 20, 30 ];

		// Multi-root graph focusing an entry in the list: select in list + reload roots to [20].
		FocusNodePlan focusOther = GraphViewLogic.ComputeFocusPlan( entries, currentRoots: [ 10, 20 ], targetNodeId: 20 );
		Assert.Equal( 1, focusOther.SelectEntryIndex );
		Assert.False( focusOther.ClearListSelection );
		Assert.True( focusOther.ShouldReloadRoots );

		// Already sole root [20]: select in list without reloading roots (prevents closing details / flicker).
		FocusNodePlan alreadyFocused = GraphViewLogic.ComputeFocusPlan( entries, currentRoots: [ 20 ], targetNodeId: 20 );
		Assert.Equal( 1, alreadyFocused.SelectEntryIndex );
		Assert.False( alreadyFocused.ClearListSelection );
		Assert.False( alreadyFocused.ShouldReloadRoots );

		// Node from another folder not in Entries: clear list selection + reload roots.
		FocusNodePlan externalNode = GraphViewLogic.ComputeFocusPlan( entries, currentRoots: [ 10 ], targetNodeId: 999 );
		Assert.Null( externalNode.SelectEntryIndex );
		Assert.True( externalNode.ClearListSelection );
		Assert.True( externalNode.ShouldReloadRoots );

		// External node already sole root: clear list selection without redundant reload.
		FocusNodePlan externalAlreadyFocused = GraphViewLogic.ComputeFocusPlan( entries, currentRoots: [ 999 ], targetNodeId: 999 );
		Assert.Null( externalAlreadyFocused.SelectEntryIndex );
		Assert.True( externalAlreadyFocused.ClearListSelection );
		Assert.False( externalAlreadyFocused.ShouldReloadRoots );
	}

	[Fact]
	public void FormatStatusText_AndIndexGraph_ProduceAccurateCountsAndIndices()
	{
		GraphNode n1 = new( 1, "assy.sldasm", "sldasm", 2048, "CAD", 10, false, false, @"root\assy.sldasm" );
		GraphNode n2 = new( 2, "part.sldprt", "sldprt", 1024, "CAD", 11, false, true, @"root\part.sldprt" );
		GraphNode n3 = new( 3, "sub.sldprt", "sldprt", 512, "CAD", 12, false, false, @"root\sub.sldprt" );
		DependencyGraph graph = new( [ 1 ], [ n1, n2, n3 ], [ new GraphEdge( 1, 2 ), new GraphEdge( 1, 3 ) ], Truncated: true );

		Assert.Equal( string.Empty, GraphViewLogic.FormatStatusText( DependencyGraph.Empty, GraphDirection.Children, 0, null ) );

		string status = GraphViewLogic.FormatStatusText( graph, GraphDirection.Children, hiddenNodes: 2, selectedNode: n2 );
		Assert.Contains( "1 selected", status );
		Assert.Contains( "2 files used", status );
		Assert.Contains( "2 links", status );
		Assert.Contains( "2 hidden", status );
		Assert.Contains( "stopped early", status );
		Assert.Contains( @"root\part.sldprt", status );

		var (nodesById, childrenByParent, parentsByChild) = GraphViewLogic.IndexGraph( graph );
		Assert.Equal( 3, nodesById.Count );
		Assert.Equal( [ 2, 3 ], childrenByParent[ 1 ] );
		Assert.Equal( [ 1 ], parentsByChild[ 2 ] );
		Assert.Equal( [ 1 ], parentsByChild[ 3 ] );
	}
}
