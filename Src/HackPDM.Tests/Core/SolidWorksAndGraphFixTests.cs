using HackPDM.Core.Graph;

using static HackPDM.Tests.Core.SwStreamStoreChunkTests;

namespace HackPDM.Tests.Core;

/// <summary>
/// Regression tests for High findings #4 (<see cref="SwReferenceResolver"/>),
/// #5 (<see cref="SwStreamStore"/>), #6 (<see cref="LinkRaster"/>), and #8 (<see cref="SwDocMgr"/>).
/// </summary>
[Collection( SharedStateCollection.Name )]
public sealed class SolidWorksAndGraphFixTests : IDisposable
{
	private readonly TempDir _dir = new( "sw-graph-fixes" );

	public void Dispose()
	{
		this._dir.Dispose();
	}

	// ------------------------------------------------------------------ #4: SwReferenceResolver

	[Theory]
	[InlineData( @"\\server\share\part.SLDPRT" )]
	[InlineData( @"\\?\C:\Windows\System32\part.SLDPRT" )]
	[InlineData( @"\\.\C:\Windows\System32\part.SLDPRT" )]
	[InlineData( "//server/share/part.SLDPRT" )]
	[InlineData( @"\/server\share\part.SLDPRT" )]
	[InlineData( @"/\server\share\part.SLDPRT" )]
	[InlineData( @"\??\C:\Windows\System32\part.SLDPRT" )]
	public void SwReferenceResolver_DirectPath_RejectsUncAndDevicePaths( string uncOrDevicePath )
	{
		string vault = this._dir.SubDir( "pwa" );
		SwReferenceResolver vaultResolver = new( vault );
		SwReferenceResolver noVaultResolver = new( null );

		Assert.Equal( SwReferenceResolution.Unresolved, vaultResolver.ResolveDetailed( uncOrDevicePath ) );
		Assert.Equal( SwReferenceResolution.Unresolved, noVaultResolver.ResolveDetailed( uncOrDevicePath ) );
	}

	[Fact]
	public void SwReferenceResolver_DirectPath_EnforcesVaultContainmentWhenVaultRootSet()
	{
		string vault = this._dir.SubDir( "pwa" );
		string assembly = this._dir.WriteText( "pwa/Asm/top.SLDASM", "" );
		string outside = this._dir.WriteText( "External/outside.SLDPRT", "" );

		SwReferenceResolver vaultResolver = new( vault );
		SwReferenceResolution withVault = vaultResolver.ResolveDetailed( outside, assembly );
		Assert.Equal( ResolutionTier.Unresolved, withVault.Tier );
		Assert.Null( withVault.LocalPath );
		Assert.False( withVault.IsConfirmed );

		// Without a vault root configured, safe local direct paths still resolve via Tier 3.
		SwReferenceResolver noVaultResolver = new( null );
		SwReferenceResolution withoutVault = noVaultResolver.ResolveDetailed( outside, assembly );
		Assert.Equal( ResolutionTier.DirectPath, withoutVault.Tier );
		Assert.Equal( Path.GetFullPath( outside ), withoutVault.LocalPath );
		Assert.True( withoutVault.IsConfirmed );
	}

	[SymlinkFact]
	public void SwReferenceResolver_DirectPath_RejectsFileAndDirectorySymlinks()
	{
		using SymlinkVaultScope scope = new( "sw-direct-symlink" );
		string outsideTarget = Path.Combine( scope.Outside, "secret.SLDPRT" );
		File.WriteAllText( outsideTarget, "" );
		scope.RequireLinkFile( "link_part.SLDPRT", outsideTarget );
		scope.RequireLinkDir( "link_dir", scope.Outside );
		string fileLink = Path.Combine( scope.Vault, "link_part.SLDPRT" );
		string dirLink = Path.Combine( scope.Vault, "link_dir" );
		string throughDirLink = Path.Combine( dirLink, "secret.SLDPRT" );
		string vaultInside = Path.Combine( scope.Vault, "legit.SLDPRT" );
		File.WriteAllText( vaultInside, "" );
		string uncollapsedThroughLink = Path.Combine( dirLink, "..", "vault", "legit.SLDPRT" );

		SwReferenceResolver vaultResolver = new( scope.Vault );
		SwReferenceResolver noVaultResolver = new( null );

		Assert.Equal( ResolutionTier.Unresolved, vaultResolver.ResolveDetailed( fileLink ).Tier );
		Assert.Equal( ResolutionTier.Unresolved, vaultResolver.ResolveDetailed( throughDirLink ).Tier );
		Assert.Equal( ResolutionTier.Unresolved, noVaultResolver.ResolveDetailed( fileLink ).Tier );
		Assert.Equal( ResolutionTier.Unresolved, noVaultResolver.ResolveDetailed( throughDirLink ).Tier );
		Assert.Equal( ResolutionTier.Unresolved, noVaultResolver.ResolveDetailed( uncollapsedThroughLink ).Tier );
	}

	[Fact]
	public void SwReferenceResolver_InvalidLookupSegment_RejectsColonAndDriveRelativeSegments()
	{
		string vault = this._dir.SubDir( "pwa" );
		string assembly = this._dir.WriteText( "pwa/Asm/top.SLDASM", "" );
		SwReferenceResolver resolver = new( vault );

		// Drive-relative segment after vault name and NTFS ADS-style filename containing ':'.
		Assert.Equal( SwReferenceResolution.Unresolved, resolver.ResolveDetailed( @"C:\Work\pwa\D:\evil.SLDPRT", assembly ) );
		Assert.Equal( SwReferenceResolution.Unresolved, resolver.ResolveDetailed( @"C:\Work\pwa\Asm\part.SLDPRT:hidden", assembly ) );
		Assert.Equal( SwReferenceResolution.Unresolved, resolver.ResolveDetailed( "D:", assembly ) );
	}

	// ------------------------------------------------------------------ #5: SwStreamStore OLE Chain Budgets

	[Fact]
	public void SwStreamStore_FileBackedOle_ThrowsInvalidDataExceptionWhenSingleStructuralChainExceedsPerStreamBudget()
	{
		// Build an OLE container with 20 small streams so directory + mini-stream span multiple 512-byte sectors.
		SyntheticOleBuilder builder = new();
		byte[] miniPayload = new byte[ 512 ];
		Array.Fill( miniPayload, ( byte )0x5A );
		for( int i = 0; i < 20; i++ ) {
			builder.AddStream( $"Mini_{i:D2}", miniPayload );
		}
		byte[] oleBytes = builder.Build();
		string olePath = this._dir.WriteBytes( "oversized_struct.SLDPRT", oleBytes );

		// Directory is >= 6 sectors (3072 bytes) and mini-stream is 10240 bytes; cap single stream at 1024 bytes.
		Assert.Throws<InvalidDataException>( () => SwStreamStore.Open(
			olePath,
			inMemoryThresholdBytes: 512,
			maxTotalDecodedBytes: 1024 * 1024,
			maxStreamDecodedBytes: 1024 ) );

		// Same enforcement on the in-memory path.
		Assert.Throws<InvalidDataException>( () => SwStreamStore.FromBytes(
			oleBytes,
			maxTotalDecodedBytes: 1024 * 1024,
			maxStreamDecodedBytes: 1024 ) );
	}

	[Fact]
	public void SwStreamStore_FileBackedOle_ChargesStructuralBuffersAgainstTotalDecodedBudget()
	{
		// Build an OLE container whose individual structural buffers each fit under maxStreamDecodedBytes (4096)
		// while their combined structural size (_miniFat + directory + _miniStream) exceeds maxTotalDecodedBytes (4500).
		SyntheticOleBuilder builder = new();
		byte[] smallPayload = new byte[ 3000 ];
		Array.Fill( smallPayload, ( byte )0x2A );
		builder.AddStream( "SmallStream", smallPayload );
		for( int i = 0; i < 12; i++ ) {
			builder.AddStream( $"Empty_{i:D2}", [] );
		}
		byte[] oleBytes = builder.Build();
		string olePath = this._dir.WriteBytes( "aggregate_struct.SLDPRT", oleBytes );

		// _miniFat (512) + directory (2048) + _miniStream (3008) = 5568 bytes > 4500 total budget.
		Assert.Throws<InvalidDataException>( () => SwStreamStore.Open(
			olePath,
			inMemoryThresholdBytes: 512,
			maxTotalDecodedBytes: 4500,
			maxStreamDecodedBytes: 4096 ) );

		// With an adequate budget, file-backed OLE opens cleanly and retains structural budget accounting for Get().
		SwStreamStore store = SwStreamStore.Open(
			olePath,
			inMemoryThresholdBytes: 512,
			maxTotalDecodedBytes: 6500,
			maxStreamDecodedBytes: 4096 );
		Assert.True( store.IsFileBacked );
		Assert.Equal( SwStreamStore.ContainerFormat.Ole, store.Format );
		// Retained structural bytes = _miniFat (512) + _miniStream (3008) = 3520 -> remaining = 2980 < 3000.
		Assert.Null( store.Get( "SmallStream" ) );

		SwStreamStore roomy = SwStreamStore.Open(
			olePath,
			inMemoryThresholdBytes: 512,
			maxTotalDecodedBytes: 8192,
			maxStreamDecodedBytes: 4096 );
		Assert.True( roomy.IsFileBacked );
		Assert.Equal( smallPayload, roomy.Get( "SmallStream" ) );
	}

	// ------------------------------------------------------------------ #6: LinkRaster

	[Fact]
	public void LinkRaster_FillRect_OffscreenBoxesDoNotPaintOnePixelEdgeStrips()
	{
		RasterBox[] offscreenBoxes =
		[
			new( X: -50, Y: 10, Width: 20, Height: 20, Fill: 0xFFFF0000 ),
			new( X: -20, Y: 10, Width: 20, Height: 20, Fill: 0xFFFF0000 ),
			new( X: 10, Y: -50, Width: 20, Height: 20, Fill: 0xFF00FF00 ),
			new( X: 10, Y: -20, Width: 20, Height: 20, Fill: 0xFF00FF00 ),
			new( X: 100, Y: 10, Width: 20, Height: 20, Fill: 0xFF0000FF ),
			new( X: 10, Y: 80, Width: 20, Height: 20, Fill: 0xFFFFFF00 ),
			new( X: -1e20, Y: -1e20, Width: 1e10, Height: 1e10, Fill: 0xFFFFFFFF ),
		];

		LinkRasterRequest request = new(
			Routes: [],
			Style: LinkStyle.Curve,
			X: 0,
			Y: 0,
			Width: 100,
			Height: 80,
			Scale: 1.0,
			Thickness: 2.0,
			LineColor: 0xFFFFFFFF,
			GlowColor: 0,
			Boxes: offscreenBoxes );

		LinkRasterImage image = LinkRaster.Render( request );
		Assert.All( image.Bgra, b => Assert.Equal( 0, b ) );
	}

	[Fact]
	public void LinkRaster_Render_And_PixelSize_FailFastOnInvalidParameters()
	{
		Assert.Throws<ArgumentNullException>( () => LinkRaster.Render( null! ) );
		Assert.Throws<ArgumentOutOfRangeException>( () => LinkRaster.PixelSize( double.NaN, 1.0 ) );
		Assert.Throws<ArgumentOutOfRangeException>( () => LinkRaster.PixelSize( 10.0, double.PositiveInfinity ) );

		LinkRasterRequest valid = new(
			Routes: [],
			Style: LinkStyle.Curve,
			X: 0,
			Y: 0,
			Width: 50,
			Height: 50,
			Scale: 1.0,
			Thickness: 1.0,
			LineColor: 0xFFFFFFFF,
			GlowColor: 0 );

		Assert.Throws<ArgumentNullException>( () => LinkRaster.Render( valid with { Routes = null! } ) );
		Assert.Throws<ArgumentOutOfRangeException>( () => LinkRaster.Render( valid with { Scale = 0 } ) );
		Assert.Throws<ArgumentOutOfRangeException>( () => LinkRaster.Render( valid with { Scale = -1 } ) );
		Assert.Throws<ArgumentOutOfRangeException>( () => LinkRaster.Render( valid with { Scale = double.NaN } ) );
		Assert.Throws<ArgumentOutOfRangeException>( () => LinkRaster.Render( valid with { Width = 0 } ) );
		Assert.Throws<ArgumentOutOfRangeException>( () => LinkRaster.Render( valid with { Width = double.NaN } ) );
		Assert.Throws<ArgumentOutOfRangeException>( () => LinkRaster.Render( valid with { Height = -5 } ) );
		Assert.Throws<ArgumentOutOfRangeException>( () => LinkRaster.Render( valid with { Height = double.PositiveInfinity } ) );
		Assert.Throws<ArgumentOutOfRangeException>( () => LinkRaster.Render( valid with { X = double.NaN } ) );
		Assert.Throws<ArgumentOutOfRangeException>( () => LinkRaster.Render( valid with { Y = double.NegativeInfinity } ) );
		Assert.Throws<ArgumentOutOfRangeException>( () => LinkRaster.Render( valid with { Thickness = -0.1 } ) );
		Assert.Throws<ArgumentOutOfRangeException>( () => LinkRaster.Render( valid with { GridSpacing = -10 } ) );
		Assert.Throws<ArgumentOutOfRangeException>( () => LinkRaster.Render( valid with { GridSpacing = double.PositiveInfinity } ) );
		Assert.Throws<ArgumentOutOfRangeException>( () => LinkRaster.Render( valid with { X = double.MaxValue, Width = double.MaxValue } ) );
		Assert.Throws<ArgumentOutOfRangeException>( () => LinkRaster.Render( valid with { Boxes = [ new RasterBox( double.NaN, 0, 10, 10, 0xFFFFFFFF ) ] } ) );
		Assert.Throws<ArgumentOutOfRangeException>( () => LinkRaster.Render( valid with { Routes = [ new EdgeRoute( new GraphEdge( 1, 2 ), double.NaN, 10, 50, 50 ) ] } ) );
	}

	[Fact]
	public void LinkRaster_GridUnder_TerminatesCleanlyWhenSpacingBelowCoordinateUlp()
	{
		// At X = 1e18, ULP(X) = 128 > GridSpacing (10), so floating-point x += GridSpacing would hang infinitely.
		LinkRasterRequest hugeOrigin = new(
			Routes: [],
			Style: LinkStyle.Curve,
			X: 1e18,
			Y: 1e18,
			Width: 100,
			Height: 100,
			Scale: 1.0,
			Thickness: 1.0,
			LineColor: 0xFFFFFFFF,
			GlowColor: 0,
			GridSpacing: 10,
			GridColor: 0x80FFFFFF );

		LinkRasterImage hugeImage = LinkRaster.Render( hugeOrigin );
		Assert.Equal( 100, hugeImage.Width );
		Assert.Equal( 100, hugeImage.Height );

		// At X = 1e13, GridSpacing = 20 is representable and draws deterministic grid lines via integer index.
		LinkRasterRequest largeRepresentable = hugeOrigin with { X = 1e13, Y = 1e13, Width = 60, Height = 60, GridSpacing = 20 };
		LinkRasterImage gridImage = LinkRaster.Render( largeRepresentable );
		int lit = CountLitPixels( gridImage.Bgra );
		Assert.True( lit > 0, "Expected representable large-offset grid lines to render." );
	}

	[Fact]
	public void LinkRaster_Wu_ClampsExtremeOffscreenCoordinatesWithoutOverflow()
	{
		EdgeRoute hugeHorizontal = new( new GraphEdge( 1, 2 ), -1e12, 30, 1e12, 30 );
		EdgeRoute hugeVertical = new( new GraphEdge( 2, 3 ), 40, -1e12, 40, 1e12 );
		EdgeRoute hugeDiagonal = new( new GraphEdge( 3, 4 ), -1e12, -1e12 + 10, 1e12, 1e12 + 10 );

		LinkRasterRequest request = new(
			Routes: [ hugeHorizontal, hugeVertical, hugeDiagonal ],
			Style: LinkStyle.Elbow,
			X: 0,
			Y: 0,
			Width: 80,
			Height: 60,
			Scale: 1.0,
			Thickness: 2.0,
			LineColor: 0xFF00AAFF,
			GlowColor: 0 );

		LinkRasterImage image = LinkRaster.Render( request );
		Assert.True( CountLitPixels( image.Bgra ) > 50, "Expected huge crossing routes to clamp and render across the viewport." );
		AssertValidPremultipliedBgra( image.Bgra );

		// Extreme thickness must also clamp stroke pass count without integer overflow.
		LinkRasterImage thickImage = LinkRaster.Render( request with { Routes = [ new EdgeRoute( new GraphEdge( 4, 5 ), 10, 30, 70, 30 ) ], Thickness = 1e9 } );
		Assert.True( CountLitPixels( thickImage.Bgra ) > 50 );
		AssertValidPremultipliedBgra( thickImage.Bgra );
	}

	// ------------------------------------------------------------------ #8: SwDocMgr

	[Fact]
	public void SwDocMgr_HasNoProductionTestOnlyHooksAndFailsClosedWithoutLicense()
	{
		// Verify removed production test-only types/hooks are absent from SwDocMgr.
		Assert.Null( typeof( SwDocMgr ).GetNestedType( "TestSwDmAppProxy" ) );
		Assert.Null( typeof( SwDocMgr ).GetMethod( "TryUseTestApplicationFactory", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public ) );

#if HAS_SWDOCMGR
		SwDocMgr emptyKey = new( "" );
		Assert.False( emptyKey.IsInitialized );
		Assert.Null( emptyKey.GetDependencies( "readme.txt", noInterrupt: true ) );
		Assert.Throws<InvalidOperationException>( () => emptyKey.GetDependencies( "part.SLDPRT", noInterrupt: false ) );

		string previewFile = this._dir.WriteBytes( "preview.SLDPRT", Container( Chunk( "PreviewPNG", TestKit.MinimalPng ) ) );
		Assert.Equal( TestKit.MinimalPng, emptyKey.GetPreviewPng( previewFile ) );

		// If SolidWorks Document Manager is installed locally, verify noInterrupt: true suppresses COM errors cleanly under concurrency.
		SwDocMgr probe = new( "NONEXISTENT-PROBE-KEY" );
		if( probe.IsInitialized ) {
			string missingPath = this._dir.Combine( "does_not_exist.SLDPRT" );
			Parallel.For( 0, 8, _ => Assert.Null( probe.GetDependencies( missingPath, noInterrupt: true ) ) );
			Exception thrown = Assert.ThrowsAny<Exception>( () => probe.GetDependencies( missingPath, noInterrupt: false ) );
			Assert.True( thrown is System.Runtime.InteropServices.COMException or InvalidOperationException );
		}
		SwDocMgr.ClearCachedApplication();
#endif
	}

	[Fact]
	public void SwDocMgr_ComArrayHelpers_HandleMalformedConvertibleValuesWithoutThrowing()
	{
		object[] deps = [ @"C:\vault\part1.SLDPRT", @"C:\vault\part2.SLDPRT", @"C:\vault\virt.SLDPRT" ];
		object[] virtualFlags = [ "not-a-bool", false, (short)-1 ];

		List<string[]> parsed = SwDocMgr.ExtractDependencies( deps, virtualFlags );
		Assert.Equal( 2, parsed.Count );
		Assert.Equal( [ "part1.SLDPRT", @"C:\vault\part1.SLDPRT" ], parsed[ 0 ] );
		Assert.Equal( [ "part2.SLDPRT", @"C:\vault\part2.SLDPRT" ], parsed[ 1 ] );
		Assert.False( SwDocMgr.IsVirtualAt( virtualFlags, -1 ) );
		Assert.False( SwDocMgr.IsVirtualAt( virtualFlags, 99 ) );
	}

	private static int CountLitPixels( byte[] bgra )
	{
		int count = 0;
		for( int o = 3; o < bgra.Length; o += 4 ) {
			if( bgra[ o ] > 0 ) {
				count++;
			}
		}
		return count;
	}

	private static void AssertValidPremultipliedBgra( byte[] bgra )
	{
		for( int o = 0; o < bgra.Length; o += 4 ) {
			byte a = bgra[ o + 3 ];
			Assert.True( bgra[ o ] <= a );
			Assert.True( bgra[ o + 1 ] <= a );
			Assert.True( bgra[ o + 2 ] <= a );
		}
	}
}