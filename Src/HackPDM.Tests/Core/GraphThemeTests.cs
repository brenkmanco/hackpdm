using HackPDM.Core.Graph;
using HackPDM.Core.Theming;

namespace HackPDM.Tests.Core;

public class GraphThemeTests
{
	public static TheoryData<PaletteName> PaletteNames => [ .. Enum.GetValues<PaletteName>() ];
	public static TheoryData<FormName> FormNames => [ .. Enum.GetValues<FormName>() ];

	[Fact]
	public void TheChosenPresetsExist()
	{
		Assert.Equal( [ "Dark", "Light", "Navy blue" ], GraphThemes.Palettes.Select( p => p.Title ) );
		Assert.Equal( [ "Compact", "Default", "Modern", "Fancy" ], GraphThemes.Forms.Select( f => f.Title ) );
	}

	[Theory]
	[MemberData( nameof( PaletteNames ) )]
	public void Palette_IsReadable( PaletteName name )
	{
		GraphPalette p = GraphThemes.Palette( name );
		foreach( NodeKind kind in Enum.GetValues<NodeKind>() )
			Assert.True( ThemePresets.Contrast( p.HeaderText, p.Header( kind ) ) >= 4.5, $"{name}: header text on {kind}" );
		(uint Fg, uint Bg, double Min, string What)[] checks =
		[
			( p.Text, p.Body, 7, "text" ),
			( p.SubText, p.Body, 4.5, "folder line" ),
			( p.Link | 0xFF000000, p.Backdrop, 3, "links" ),
			( p.LinkHighlight, p.Backdrop, 3, "highlighted links" ),
			( p.Port, p.Backdrop, 2.5, "ports" ),
			( p.SelectedBorder, p.Body, 3, "selected border" ),
			( p.RootBorder, p.Body, 2.5, "selected-file border" ),
		];
		foreach( var (fg, bg, min, what) in checks )
			Assert.True( ThemePresets.Contrast( fg, bg ) >= min, $"{name}: {what}" );
		Assert.True( ThemePresets.Contrast( p.GridLine, p.Backdrop ) < 1.5, $"{name}: the grid stays in the background" );
	}

	[Theory]
	[MemberData( nameof( FormNames ) )]
	public void Form_WorksWithEveryPalette_AndLaysOutWithoutOverlaps( FormName name )
	{
		GraphForm form = GraphThemes.Form( name );
		Assert.True( form.HeaderHeight <= form.Layout.MinHeight, "the header fits the smallest box" );
		Assert.True( form.Layout.MinWidth < form.Layout.MaxWidth );
		Assert.True( form.Layout.MinHeight < form.Layout.MaxHeight );
		foreach( GraphPalette palette in GraphThemes.Palettes )
		{
			GraphTheme built = new( palette, form );
			Assert.Equal( palette, built.Palette );
			Assert.Equal( form, built.Form );
		}

		DependencyGraph graph = new(
			[ 1 ],
			[
				GraphTestKit.Node( 1, 5_000_000 ), GraphTestKit.Node( 2, 200 ),
				GraphTestKit.Node( 3, 90_000_000 ), GraphTestKit.Node( 4, 40_000 ),
			],
			[ new( 1, 2 ), new( 1, 3 ), new( 3, 4 ), new( 1, 4 ) ],
			false );
		GraphTestKit.AssertNoOverlaps( GraphLayout.Arrange( graph, GraphDirection.Children, form.Layout ) );
	}

	[Fact]
	public void Compact_IsSmallerThanDefault_AndFancyRoomier()
	{
		LayoutOptions compact = GraphThemes.Form( FormName.Compact ).Layout;
		LayoutOptions normal = GraphThemes.Form( FormName.Default ).Layout;
		LayoutOptions fancy = GraphThemes.Form( FormName.Fancy ).Layout;
		Assert.True( compact.MaxWidth < normal.MaxWidth );
		Assert.True( compact.MaxHeight < normal.MaxHeight );
		Assert.True( compact.ColumnGap < normal.ColumnGap );
		Assert.True( fancy.ColumnGap > normal.ColumnGap );
		Assert.True( fancy.MinHeight > normal.MinHeight );
		Assert.Equal( new LayoutOptions(), normal );
	}

	[Theory]
	[InlineData( "NavyBlue", "Fancy", PaletteName.NavyBlue, FormName.Fancy )]
	[InlineData( "Light", "Compact", PaletteName.Light, FormName.Compact )]
	[InlineData( null, null, PaletteName.Dark, FormName.Default )]
	[InlineData( "Purple", "Huge", PaletteName.Dark, FormName.Default )]
	[InlineData( "7", "-1", PaletteName.Dark, FormName.Default )]
	public void From_SavedNames_FallsBackToDarkDefault( string? palette, string? form, PaletteName p, FormName f )
	{
		GraphTheme theme = GraphThemes.From( ThemePresets.ParsePalette( palette ), ThemePresets.ParseForm( form ) );
		Assert.Equal( p, theme.Palette.Name );
		Assert.Equal( f, theme.Form.Name );
	}

	[Theory]
	[InlineData( "sldasm", false, NodeKind.Assembly )]
	[InlineData( "sldprt", false, NodeKind.Part )]
	[InlineData( "slddrw", false, NodeKind.Drawing )]
	[InlineData( "pdf", false, NodeKind.Pdf )]
	[InlineData( "txt", false, NodeKind.Other )]
	[InlineData( "sldprt", true, NodeKind.Deleted )]
	public void Kinds_FromExtension( string ext, bool deleted, NodeKind expected )
		=> Assert.Equal( expected, GraphThemes.KindOf( new GraphNode( 1, "x." + ext, ext, 1, "", 1, deleted, false, "" ) ) );

	[Fact]
	public void Contrast_KnownValues()
	{
		Assert.Equal( 21, ThemePresets.Contrast( 0xFF000000, 0xFFFFFFFF ), 3 );
		Assert.Equal( 1, ThemePresets.Contrast( 0xFF336699, 0xFF336699 ), 6 );
	}

	[Fact]
	public void OutOfRangeEnumCasts_FallBackSafelyWithoutThrowing()
	{
		GraphTheme theme = GraphThemes.From( (PaletteName)99, (FormName)99 );
		Assert.Equal( PaletteName.Dark, theme.Palette.Name );
		Assert.Equal( FormName.Default, theme.Form.Name );
	}

	[Theory]
	[MemberData( nameof( PaletteNames ) )]
	public void Palette_FollowsTheAppsMaterialScheme( PaletteName name )
	{
		IReadOnlyDictionary<string, uint> scheme = ThemePresets.Palette( name ).Scheme;
		GraphPalette p = GraphThemes.Palette( name );
		Assert.Equal( scheme[ MaterialRoles.Surface ], p.Backdrop );
		Assert.Equal( scheme[ MaterialRoles.SurfaceContainer ], p.Body );
		Assert.Equal( scheme[ MaterialRoles.OutlineVariant ], p.BodyBorder );
		Assert.Equal( scheme[ MaterialRoles.OnSurface ], p.Text );
		Assert.Equal( scheme[ MaterialRoles.Outline ], p.Link );
		Assert.Equal( scheme[ MaterialRoles.Primary ], p.LinkHighlight );
		Assert.Equal( scheme[ MaterialRoles.Tertiary ], p.RootBorder );
	}

	[Fact]
	public void From_Scheme_FollowsThemeEditorChanges_AndKeepsThePresetWhenUnchanged()
	{
		IReadOnlyDictionary<string, uint> scheme = ThemePresets.Palette( PaletteName.Light ).Scheme;
		Assert.Same( GraphThemes.Palette( PaletteName.Light ), GraphThemes.From( PaletteName.Light, FormName.Default, scheme ).Palette );

		Dictionary<string, uint> edited = new( scheme ) { [ MaterialRoles.Primary ] = 0xFF00796B };
		GraphTheme theme = GraphThemes.From( PaletteName.Light, FormName.Default, edited );
		Assert.Equal( 0xFF00796Bu, theme.Palette.LinkHighlight );
		Assert.Equal( GraphThemes.Palette( PaletteName.Light ).Headers, theme.Palette.Headers );
		Assert.NotEqual( GraphThemes.From( PaletteName.Light, FormName.Default ), theme );
	}
}
