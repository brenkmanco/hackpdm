using System;
using System.Collections.Generic;
using System.Linq;

using HackPDM.Core.Graph;
using HackPDM.Core.Theming;

using Xunit;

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
		Assert.True( ThemePresets.Contrast( p.Text, p.Body ) >= 7, $"{name}: text" );
		Assert.True( ThemePresets.Contrast( p.SubText, p.Body ) >= 4.5, $"{name}: folder line" );
		Assert.True( ThemePresets.Contrast( p.Link | 0xFF000000, p.Backdrop ) >= 3, $"{name}: links" );
		Assert.True( ThemePresets.Contrast( p.LinkHighlight, p.Backdrop ) >= 3, $"{name}: highlighted links" );
		Assert.True( ThemePresets.Contrast( p.Port, p.Backdrop ) >= 2.5, $"{name}: ports" );
		Assert.True( ThemePresets.Contrast( p.SelectedBorder, p.Body ) >= 3, $"{name}: selected border" );
		Assert.True( ThemePresets.Contrast( p.RootBorder, p.Body ) >= 2.5, $"{name}: selected-file border" );
		Assert.True( ThemePresets.Contrast( p.GridLine, p.Backdrop ) < 1.5, $"{name}: the grid stays in the background" );
	}

	[Theory]
	[MemberData( nameof( FormNames ) )]
	public void Form_WorksWithEveryPalette_AndLaysOutWithoutOverlaps( FormName name )
	{
		GraphForm form = GraphThemes.Form( name );
		Assert.True( form.HeaderHeight <= form.Layout.MinHeight, "the header fits the smallest box" );
		Assert.True( form.Layout.MinWidth < form.Layout.MaxWidth && form.Layout.MinHeight < form.Layout.MaxHeight );
		foreach( GraphPalette palette in GraphThemes.Palettes )
			Assert.Equal( (palette, form), (new GraphTheme( palette, form ).Palette, new GraphTheme( palette, form ).Form) );

		GraphNode Node( int id, long size ) => new( id, $"f{id}.sldprt", "sldprt", size, "", id, false, false, $@"root\f{id}.sldprt" );
		var graph = new DependencyGraph( [ 1 ], [ Node( 1, 5_000_000 ), Node( 2, 200 ), Node( 3, 90_000_000 ), Node( 4, 40_000 ) ],
			[ new( 1, 2 ), new( 1, 3 ), new( 3, 4 ), new( 1, 4 ) ], false );
		var r = GraphLayout.Arrange( graph, GraphDirection.Children, form.Layout );
		foreach( var a in r.Nodes )
			foreach( var b in r.Nodes.Where( b => b != a ) )
				Assert.False( a.X < b.X + b.Width && b.X < a.X + a.Width && a.Y < b.Y + b.Height && b.Y < a.Y + a.Height );
	}

	[Fact]
	public void Compact_IsSmallerThanDefault_AndFancyRoomier()
	{
		LayoutOptions compact = GraphThemes.Form( FormName.Compact ).Layout;
		LayoutOptions normal = GraphThemes.Form( FormName.Default ).Layout;
		LayoutOptions fancy = GraphThemes.Form( FormName.Fancy ).Layout;
		Assert.True( compact.MaxWidth < normal.MaxWidth && compact.MaxHeight < normal.MaxHeight && compact.ColumnGap < normal.ColumnGap );
		Assert.True( fancy.ColumnGap > normal.ColumnGap && fancy.MinHeight > normal.MinHeight );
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
		Assert.Equal( (p, f), (theme.Palette.Name, theme.Form.Name) );
	}

	[Fact]
	public void Kinds_FromExtension()
	{
		GraphNode Node( string ext, bool deleted = false ) => new( 1, "x." + ext, ext, 1, "", 1, deleted, false, "" );
		Assert.Equal( NodeKind.Assembly, GraphThemes.KindOf( Node( "sldasm" ) ) );
		Assert.Equal( NodeKind.Part, GraphThemes.KindOf( Node( "sldprt" ) ) );
		Assert.Equal( NodeKind.Drawing, GraphThemes.KindOf( Node( "slddrw" ) ) );
		Assert.Equal( NodeKind.Pdf, GraphThemes.KindOf( Node( "pdf" ) ) );
		Assert.Equal( NodeKind.Other, GraphThemes.KindOf( Node( "txt" ) ) );
		Assert.Equal( NodeKind.Deleted, GraphThemes.KindOf( Node( "sldprt", deleted: true ) ) );
	}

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
