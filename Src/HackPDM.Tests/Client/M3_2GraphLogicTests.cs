using HackPDM.Core.Graph;
using HackPDM.Core.Theming;
using HackPDM.Graph;

namespace HackPDM.Tests.Client;

public sealed class M3_2GraphLogicTests
{
	private static readonly GraphTheme DarkDefault = GraphThemes.From( PaletteName.Dark, FormName.Default );
	private static readonly GraphTheme LightDefault = GraphThemes.From( PaletteName.Light, FormName.Default );
	private static readonly GraphTheme NavyFancy = GraphThemes.From( PaletteName.NavyBlue, FormName.Fancy );

	[Theory]
	[InlineData( PaletteName.NavyBlue, FormName.Fancy, 0, nameof( GraphThemeTransitionKind.ApplyThemeOnly ) )]
	[InlineData( PaletteName.Light, FormName.Default, 5, nameof( GraphThemeTransitionKind.RecolorSync ) )]
	[InlineData( PaletteName.NavyBlue, FormName.Fancy, 5, nameof( GraphThemeTransitionKind.ArrangeAsync ) )]
	[InlineData( PaletteName.Dark, FormName.Default, 5, nameof( GraphThemeTransitionKind.CancelPendingOnly ) )]
	public void EvaluateThemeTransition_HandlesEmptySameLayoutDifferentLayoutAndRevertRace(
		PaletteName targetPalette, FormName targetForm, int nodeCount, string expectedKind )
	{
		GraphTheme next = GraphThemes.From( targetPalette, targetForm );
		Assert.Equal(
			Enum.Parse<GraphThemeTransitionKind>( expectedKind ),
			GraphViewRules.EvaluateThemeTransition( DarkDefault, next, nodeCount, nodeCount ).Kind );
	}

	[Theory]
	[InlineData( false, false, true, true, 3, 3, true )]
	[InlineData( false, false, true, false, 3, 4, false )]
	[InlineData( false, false, true, true, 3, 5, false )]
	[InlineData( true, false, true, true, 1, 1, false )]
	[InlineData( false, true, true, true, 1, 1, false )]
	[InlineData( false, false, false, true, 1, 1, false )]
	public void CanCommitThemeArrangement_RejectsStaleThemeSupersededGenerationOrLeftView(
		bool isLeft, bool isCancelled, bool hasLayout, bool sameTheme, int expectedGen, int currentGen, bool expected )
	{
		GraphLayoutResult? arranged = hasLayout ? new GraphLayoutResult( [], [], 100, 100 ) : null;
		GraphTheme liveTheme = sameTheme ? NavyFancy : DarkDefault;
		Assert.Equal( expected, GraphViewRules.CanCommitThemeArrangement(
			isLeft, isCancelled, arranged, NavyFancy, liveTheme, expectedGen, currentGen ) );
	}

	[Fact]
	public void NeedsLayoutRearrange_DetectsFormLayoutChangesMidLoad()
	{
		LayoutOptions def = GraphThemes.Form( FormName.Default ).Layout;
		LayoutOptions fancy = GraphThemes.Form( FormName.Fancy ).Layout;
		LayoutOptions compact = GraphThemes.Form( FormName.Compact ).Layout;

		Assert.False( GraphViewRules.NeedsLayoutRearrange( def, GraphThemes.Form( FormName.Default ).Layout ) );
		Assert.True( GraphViewRules.NeedsLayoutRearrange( def, fancy ) );
		Assert.True( GraphViewRules.NeedsLayoutRearrange( compact, fancy ) );
	}

	[Fact]
	public void ResolveFinalRenderTheme_AdoptsMidLoadPaletteChangeWhenLayoutMatches_AndKeepsArrangedWhenLayoutDiffers()
	{
		Assert.Equal( LightDefault, GraphViewRules.ResolveFinalRenderTheme( DarkDefault, LightDefault ) );
		Assert.Equal( DarkDefault, GraphViewRules.ResolveFinalRenderTheme( DarkDefault, NavyFancy ) );
	}

	[Theory]
	[InlineData( new[] { 10, 20 }, 20, 1, false, true )]
	[InlineData( new[] { 20 }, 20, 1, false, false )]
	[InlineData( new[] { 10 }, 999, null, true, true )]
	[InlineData( new[] { 999 }, 999, null, true, false )]
	public void ComputeFocusPlan_AvoidsRedundantReloadWhenAlreadySoleRoot_AndClearsOnlyWhenMissingFromEntries(
		int[] currentRoots, int targetNodeId, int? expectedIndex, bool expectedClear, bool expectedReload )
	{
		FocusNodePlan plan = GraphViewRules.ComputeFocusPlan( [ 10, 20, 30 ], currentRoots, targetNodeId );
		Assert.Equal( expectedIndex, plan.SelectEntryIndex );
		Assert.Equal( expectedClear, plan.ClearListSelection );
		Assert.Equal( expectedReload, plan.ShouldReloadRoots );
	}

	[Fact]
	public void FormatStatusText_AndIndexGraph_ProduceAccurateCountsAndIndices()
	{
		GraphNode n1 = new( 1, "assy.sldasm", "sldasm", 2048, "CAD", 10, false, false, @"root\assy.sldasm" );
		GraphNode n2 = new( 2, "part.sldprt", "sldprt", 1024, "CAD", 11, false, true, @"root\part.sldprt" );
		GraphNode n3 = new( 3, "sub.sldprt", "sldprt", 512, "CAD", 12, false, false, @"root\sub.sldprt" );
		DependencyGraph graph = new( [ 1 ], [ n1, n2, n3 ], [ new GraphEdge( 1, 2 ), new GraphEdge( 1, 3 ) ], Truncated: true );

		Assert.Equal( string.Empty, GraphViewRules.FormatStatusText( DependencyGraph.Empty, GraphDirection.Children, 0, null ) );

		string status = GraphViewRules.FormatStatusText( graph, GraphDirection.Children, hiddenNodes: 2, selectedNode: n2 );
		foreach( string expected in new[] { "1 selected", "2 files used", "2 links", "2 hidden", "stopped early", @"root\part.sldprt" } )
			Assert.Contains( expected, status );

		var (nodesById, childrenByParent, parentsByChild) = GraphViewRules.IndexGraph( graph );
		Assert.Equal( 3, nodesById.Count );
		Assert.Equal( [ 2, 3 ], childrenByParent[ 1 ] );
		Assert.Equal( [ 1 ], parentsByChild[ 2 ] );
		Assert.Equal( [ 1 ], parentsByChild[ 3 ] );
	}
}
