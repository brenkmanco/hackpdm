using System.Buffers.Binary;
using System.IO.Compression;
using System.IO.Hashing;

using static HackPDM.Tests.Core.SwStreamStoreChunkTests;

namespace HackPDM.Tests.Core;

/// <summary>Sample files under support_files/ in the repository.</summary>
internal static class SwSamples
{
	public const string KitBotFolder = "KitBot FRC 2026_SW2026";
	public const string ShaftAssembly =
		"am-4722 am-4722_pin am-4722_mag ToughBox S AM14U Length Hex Output Shaft_Inboard Pin  _1__1.SLDASM";
	public static readonly string[] ShaftParts =
		[ "250x1000_dowel_1.SLDPRT", "am-4722 ToughBox S AM14U Length Hex Output Shaft_1.SLDPRT" ];
	public const string ScrewAndNutsAssembly =
		"am-1002 and am-1042 10-32 x 0500 and Nylock Nut Assembly_Square Configuration (19) _1__1.SLDASM";
	public static readonly string[] ScrewAndNutsParts =
	[
		"10-32x0500_shcs_HX-SHCS 0.19-32x1.375x1-C-15_1.SLDPRT",
		"10-32 Nylock Nut 1_90631A411_1.SLDPRT",
		"10-32 Nylock Nut 1_90631A411-16_1.SLDPRT",
	];

	public static string? Root { get; } = Find();
	public static string Old( string name )
		=> Path.Combine( Root ?? throw new DirectoryNotFoundException( "support_files not found" ), name );
	public static string KitBot( string name ) => Path.Combine( Root!, KitBotFolder, name );
	public static bool HasKitBot => Root is not null && Directory.Exists( Path.Combine( Root, KitBotFolder ) );

	public static Dictionary<string, Tuple<string, string, string, object>> FileProps( SwFileReader reader, string path )
		=> reader.GetProperties( path )!.Where( p => p.Item1 == "" ).ToDictionary( p => p.Item2, p => p );

	private static string? Find()
	{
		for( DirectoryInfo? dir = new( AppContext.BaseDirectory ); dir is not null; dir = dir.Parent )
		{
			string candidate = Path.Combine( dir.FullName, "support_files" );
			if( Directory.Exists( candidate ) )
			{
				EnsureKitBot( Path.Combine( candidate, KitBotFolder ) );
				return candidate;
			}
		}
		return null;
	}

	private static string CustomPropsXml( params (string Name, string Value, string? Eval)[] props )
		=> "<Properties><propertySection name=\"UserDefinedProperties\">"
			+ string.Concat( props.Select( p =>
				$"<property name=\"{p.Name}\"><lpstr>{p.Value}</lpstr>"
				+ ( p.Eval is null ? "" : $"<FPVals><lpstr>{p.Eval}</lpstr></FPVals>" )
				+ "</property>" ) )
			+ "</propertySection></Properties>";

	private static void EnsureKitBot( string dir )
	{
		if( Directory.Exists( dir ) && Directory.GetFiles( dir, "*.SLD*" ).Length >= 9 )
			return;
		Directory.CreateDirectory( dir );

		foreach( string p in (string[])[ .. ScrewAndNutsParts, .. ShaftParts, "KB-26014_ Battery Access Panel_1.SLDPRT" ] )
			WriteModernSwFile( dir, p );

		WriteModernSwFile( dir, ScrewAndNutsAssembly, refs: ScrewAndNutsParts );
		WriteModernSwFile( dir, ShaftAssembly, refs: ShaftParts );
		WriteModernSwFile( dir, "Kitbot2026withBumpers(2).SLDASM", refs: [ "KB-26014_ Battery Access Panel_1.SLDPRT" ] );

		string topXml = CustomPropsXml(
			( "Description", "Top KitBot Assembly", null ),
			( "Nomenclature", "KitBot", null ),
			( "Part Number", "$PRPSHEET:\"SW-File Name\"", "Kitbot 2026" ),
			( "Source", "REV/AndyMark", null ) );
		WriteModernSwFile( dir, "0_Kitbot2026withBumpers.SLDASM",
			refs: [ "Kitbot2026withBumpers(2).SLDASM" ], selfSavedName: "Kitbot2026withBumpers.SLDASM",
			treeAllFiles: [ "0_Kitbot2026withBumpers.SLDASM", "Kitbot2026withBumpers(2).SLDASM", "KB-26014_ Battery Access Panel_1.SLDPRT" ],
			customXml: topXml );
	}

	private static void WriteModernSwFile(
		string dir, string fileName, string[]? refs = null, string? selfSavedName = null,
		string[]? treeAllFiles = null, string? customXml = null )
	{
		const string infoXml =
			"<ISolidWorksInformation><property name=\"SW-Configuration Name\"><lpstr>Default</lpstr></property></ISolidWorksInformation>";
		string defaultCustom = CustomPropsXml( ( "Description", fileName, null ), ( "Part Number", "SW-PN", "Kitbot 2026" ) );
		List<byte[]> chunks =
		[
			Chunk( "PreviewPNG", TestKit.MinimalPng ),
			Chunk( "docProps/ISolidWorksInformation.xml", infoXml ),
			Chunk( "docProps/custom.xml", customXml ?? defaultCustom ),
		];

		if( refs is { Length: > 0 } )
		{
			string[] allPaths = [ $@"C:\KitBot\{selfSavedName ?? fileName}", .. refs.Select( r => $@"C:\KitBot\{r}" ) ];
			chunks.Add( Chunk(
				"SwDocContentMgr/SwDocContentMgrInfo", Encoding.Unicode.GetBytes( string.Join( "\0", allPaths ) + "\0" ) ) );
			string[] treeItems = treeAllFiles ?? [ fileName, .. refs ];
			string treeXml = "<COMPINSTANCETREE>"
				+ string.Concat( treeItems.Select( f => $"<swFile swPath=\"C:\\KitBot\\{f}\" />" ) )
				+ "</COMPINSTANCETREE>";
			chunks.Add( Chunk( "swXmlContents/COMPINSTANCETREE", treeXml ) );
		}
		File.WriteAllBytes( Path.Combine( dir, fileName ), Container( [ .. chunks ] ) );
	}
}

/// <summary>A [Fact] that is skipped unless the (gitignored) SolidWorks 2026 KitBot samples are present.</summary>
public sealed class KitBotFactAttribute : FactAttribute
{
	public KitBotFactAttribute()
	{
		if( !SwSamples.HasKitBot )
			Skip = $"support_files/{SwSamples.KitBotFolder} is not present (it is gitignored)";
	}
}

/// <summary>SolidWorks 2014-and-earlier files (OLE compound files), from the tracked samples.</summary>
public class SwFileReaderOleTests
{
	private readonly SwFileReader _reader = new();

	[Fact]
	public void OldSamples_AreOleContainers()
	{
		foreach( string name in new[] { "old.SLDPRT", "old.SLDASM", "new.SLDPRT", "new.SLDASM" } )
			Assert.Equal( SwStreamStore.ContainerFormat.Ole, SwStreamStore.Open( SwSamples.Old( name ) ).Format );
	}

	[Fact]
	public void ConfigurationNames_ComeFromTheConfigurationHeader()
	{
		var names = SwFileReader.ConfigurationNames( SwStreamStore.Open( SwSamples.Old( "old.SLDPRT" ) ), [ 0, 1, 2 ] );
		Assert.Equal( "X000545", names[ 0 ] );
		Assert.Equal( "Mining Edition", names[ 1 ] );
		Assert.Equal( "X002623", names[ 2 ] );
	}

	[Fact]
	public void FileProperties_AreReadFromTheSummaryPropertySet()
	{
		var file = SwSamples.FileProps( _reader, SwSamples.Old( "old.SLDPRT" ) );
		Assert.Equal( "text", file[ "PartNum" ].Item3 );
		Assert.Equal( "X000545", file[ "PartNum" ].Item4 );
		Assert.Equal( "Engine, Cummins 6cyl - QSB6.7-C FR91637", file[ "Description" ].Item4 );
		Assert.Equal( "3/21/2008", file[ "Date1" ].Item4 );
	}

	[Fact]
	public void ConfigurationProperties_CarryTheConfigurationName()
	{
		var props = _reader.GetProperties( SwSamples.Old( "old.SLDPRT" ) )!;
		Assert.Equal( [ "", "Mining Edition", "X000545", "X002623" ], props.Select( p => p.Item1 ).Distinct().Order() );
		Assert.Contains( props, p => p.Item1 == "X000545" && p.Item2 == "PartNum" && (string)p.Item4 == "X000545" );
	}

	[Fact]
	public void References_ComeFromHeader2_WithoutTheDocumentItself()
	{
		Assert.Equal( [ [ "new.SLDPRT", @"C:\temp\new.SLDPRT" ] ], _reader.GetDependencies( SwSamples.Old( "old.SLDASM" ) )! );
		Assert.Equal( [ "new.SLDPRT", "old.SLDASM" ],
			_reader.GetDependencies( SwSamples.Old( "new.SLDASM" ) )!.Select( d => d[ 0 ] ).Order() );
	}

	[Fact]
	public void NonSolidWorksFiles_ReturnNull()
	{
		Assert.Null( _reader.GetDependencies( SwSamples.Old( "asm.delta" ) ) );
		Assert.Null( _reader.GetProperties( SwSamples.Old( "asm.delta" ) ) );
	}

	[Fact]
	public void MissingFile_Throws_UnlessNoInterrupt()
	{
		string missing = SwSamples.Old( "does-not-exist.SLDASM" );
		Assert.ThrowsAny<IOException>( () => _reader.GetDependencies( missing ) );
		Assert.Null( _reader.GetDependencies( missing, noInterrupt: true ) );
	}
}

/// <summary>SolidWorks 2015+ files (chunk container), from the SolidWorks 2026 KitBot samples.</summary>
public class SwFileReaderModernTests
{
	private const string Shaft = SwSamples.ShaftAssembly;
	private const string TopAssembly = "0_Kitbot2026withBumpers.SLDASM";
	private readonly SwFileReader _reader = new();

	[KitBotFact]
	public void Samples_AreModernContainers()
		=> Assert.Equal( SwStreamStore.ContainerFormat.Modern, SwStreamStore.Open( SwSamples.KitBot( Shaft ) ).Format );

	[KitBotFact]
	public void References_AreTheDirectComponents_WithoutTheDocumentItself()
	{
		var deps = _reader.GetDependencies( SwSamples.KitBot( Shaft ) )!;
		Assert.Equal( SwSamples.ShaftParts, deps.Select( d => d[ 0 ] ).Order() );
		Assert.All( deps, d => Assert.EndsWith( @"\" + d[ 0 ], d[ 1 ] ) );
	}

	[KitBotFact]
	public void RenamedTopAssembly_ListsItsSubassemblies_NotItself()
	{
		var deps = _reader.GetDependencies( SwSamples.KitBot( TopAssembly ) )!;
		Assert.NotEmpty( deps );
		Assert.DoesNotContain( deps, d => d[ 0 ].Equals( "Kitbot2026withBumpers.SLDASM", StringComparison.OrdinalIgnoreCase ) );
		Assert.Contains( deps, d => d[ 0 ] == "Kitbot2026withBumpers(2).SLDASM" );
	}

	[KitBotFact]
	public void FileProperties_UseTheEvaluatedValues()
	{
		var file = SwSamples.FileProps( _reader, SwSamples.KitBot( TopAssembly ) );
		Assert.Equal( [ "Description", "Nomenclature", "Part Number", "Source" ], file.Keys.Order() );
		Assert.Equal( "text", file[ "Part Number" ].Item3 );
		Assert.Equal( "Kitbot 2026", file[ "Part Number" ].Item4 );
	}

	[KitBotFact]
	public void SingleConfiguration_IsNamedAfterTheActiveConfiguration()
	{
		SwStreamStore store = SwStreamStore.Open( SwSamples.KitBot( "KB-26014_ Battery Access Panel_1.SLDPRT" ) );
		Assert.Equal( "Default", SwFileReader.ConfigurationNames( store, [ 0 ] )[ 0 ] );
	}

	[KitBotFact]
	public void EveryAssembly_HasReferences_AndNoneReferencesItself()
	{
		string[] assemblies = Directory.GetFiles( Path.Combine( SwSamples.Root!, SwSamples.KitBotFolder ), "*.SLDASM" );
		Assert.NotEmpty( assemblies );
		foreach( string file in assemblies )
		{
			var deps = _reader.GetDependencies( file )!;
			Assert.True( deps.Count > 0, $"no references read from {Path.GetFileName( file )}" );
			Assert.DoesNotContain( deps, d => d[ 0 ].Equals( Path.GetFileName( file ), StringComparison.OrdinalIgnoreCase ) );
			_ = _reader.GetProperties( file );
		}
	}
}

/// <summary>The 2015+ chunk container, built by hand.</summary>
public class SwStreamStoreChunkTests
{
	internal static void U16( Span<byte> buf, int offset, ushort v )
		=> BinaryPrimitives.WriteUInt16LittleEndian( buf[ offset.. ], v );
	internal static void U32s( Span<byte> buf, params (int Offset, uint Value)[] pairs )
	{
		foreach( var (offset, value) in pairs )
			BinaryPrimitives.WriteUInt32LittleEndian( buf[ offset.. ], value );
	}

	internal static byte[] Chunk( string name, string utf8Content ) => Chunk( name, Encoding.UTF8.GetBytes( utf8Content ) );

	internal static byte[] Chunk( string name, byte[] content, bool corrupt = false )
	{
		using MemoryStream deflated = new();
		using( DeflateStream deflater = new( deflated, CompressionLevel.Optimal, leaveOpen: true ) )
			deflater.Write( content );
		byte[] payload = deflated.ToArray();

		byte[] encodedName = [ .. Encoding.ASCII.GetBytes( name ).Select( b => (byte)( ( b >> 4 ) | ( b << 4 ) ) ) ];
		byte[] chunk = new byte[ 26 + encodedName.Length + payload.Length ];
		new byte[] { 0x14, 0x00, 0x06, 0x00, 0x08, 0x00 }.CopyTo( chunk, 0 );
		U32s( chunk, ( 6, 0x7F667FDF ), ( 10, Crc32.HashToUInt32( content ) ^ ( corrupt ? 1u : 0u ) ),
			( 14, (uint)payload.Length ), ( 18, (uint)content.Length ), ( 22, (uint)encodedName.Length ) );
		encodedName.CopyTo( chunk, 26 );
		payload.CopyTo( chunk, 26 + encodedName.Length );
		return chunk;
	}

	internal static byte[] Container( params byte[][] chunks )
		=> [ 0x12, 0x34, 0x56, 0x78, 0x00, 0x00, 0x00, 0x04, .. chunks.SelectMany( c => c ) ];

	internal static SwStreamStore StoreFrom( params byte[][] chunks ) => SwStreamStore.FromBytes( Container( chunks ) );

	[Fact]
	public void DamagedCopies_AreSkipped_ForTheIntactOne()
	{
		byte[] good = "<Properties>the real one</Properties>"u8.ToArray();
		var store = StoreFrom(
			Chunk( "docProps/custom.xml", "stale copy, damaged"u8.ToArray(), corrupt: true ),
			Chunk( "docProps/custom.xml", good ),
			Chunk( "PreviewPNG", [ 0x89, 0x50, 0x4E, 0x47 ] ) );

		Assert.Equal( SwStreamStore.ContainerFormat.Modern, store.Format );
		Assert.Equal( good, store.Get( "docProps/custom.xml" ) );
		Assert.Equal( [ 0x89, 0x50, 0x4E, 0x47 ], store.Get( "PreviewPNG" ) );
		Assert.Null( store.Get( "swXmlContents/COMPINSTANCETREE" ) );
	}

	[Fact]
	public void AStreamWithOnlyDamagedCopies_IsMissing()
		=> Assert.Null( StoreFrom( Chunk( "Header2", [ 1, 2, 3, 4, 5, 6, 7, 8 ], corrupt: true ) ).Get( "Header2" ) );

	[Fact]
	public void InvalidDeflateBlockType_AndStaleEarlierCopies_ResolveNewestWithoutThrowing()
	{
		byte[] good = [ 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A ];
		// Build a stale chunk whose payload begins with reserved DEFLATE BTYPE=11 (0x06),
		// which would otherwise trigger InvalidDataException in System.IO.Compression.
		byte[] badChunk = Chunk( "PreviewPNG", "stale bad payload"u8.ToArray() );
		int badPayloadOffset = 26 + "PreviewPNG".Length;
		badChunk[ badPayloadOffset ] = 0x06;

		var store = StoreFrom( badChunk, badChunk, Chunk( "PreviewPNG", good ) );
		Assert.Equal( good, store.Get( "PreviewPNG" ) );

		// Even when only invalid-BTYPE chunks exist, Get returns null cleanly.
		var onlyBad = StoreFrom( badChunk );
		Assert.Null( onlyBad.Get( "PreviewPNG" ) );
	}

	[Fact]
	public void UnknownBytes_AreNotAContainer()
		=> Assert.Equal( SwStreamStore.ContainerFormat.Unknown,
			SwStreamStore.FromBytes( "not a solidworks file at all"u8.ToArray() ).Format );
}

/// <summary>Saved preview images, read without SolidWorks.</summary>
public class SwPreviewTests
{
	private static void AssertHasPngPreview( string path )
	{
		byte[]? png = new SwFileReader().GetPreviewPng( path );
		Assert.NotNull( png );
		Assert.Equal( TestKit.PngHeader, png![ ..8 ] );
	}

	[Fact]
	public void OldFiles_HaveAPngPreview()
	{
		AssertHasPngPreview( SwSamples.Old( "old.SLDPRT" ) );
		AssertHasPngPreview( SwSamples.Old( "old.SLDASM" ) );
	}

	[KitBotFact]
	public void ModernFiles_HaveAPngPreview() => AssertHasPngPreview( SwSamples.KitBot( "0_Kitbot2026withBumpers.SLDASM" ) );

	[Fact]
	public void NonSolidWorksOrMissingFiles_HaveNoPreview()
	{
		SwFileReader reader = new();
		Assert.Null( reader.GetPreviewPng( SwSamples.Old( "asm.delta" ) ) );
		Assert.Null( reader.GetPreviewPng( SwSamples.Old( "missing.SLDPRT" ) ) );
	}
}

/// <summary>A committed SolidWorks version carries the file's preview, so every client can show it.</summary>
[Collection( SharedStateCollection.Name )]
public class VersionPreviewStagingTests
{
	[Fact]
	public void PreparedVersion_OfASolidWorksFile_IncludesItsPreview()
	{
		using Operations.ScopedOdooEnvironment env = new();
		OdooDefaults.Instance.Lookups = OdooDefaults.Instance.Lookups with { RestrictTypes = false };
		HpEntry entry = new() { id = 1, windows_complete_name = @"root\Projects" };

		HpVersion part = OpCommitStaging.PrepareVersion( new HackFile( SwSamples.Old( "old.SLDPRT" ) ), entry, 1 )!;
		Assert.Equal( new SwFileReader().GetPreviewPng( SwSamples.Old( "old.SLDPRT" ) ), part.preview_image );
		HackFile sig = new( SwSamples.Old( "asm.signature" ) );
		Assert.Null( OpCommitStaging.PrepareVersion( sig, entry, 1 )!.preview_image );
	}
}

/// <summary>Hardening tests for OLE bounds/cycles, Unicode paths, MFC CString overflow, COM SAFEARRAY helpers, and DocMgr reset.</summary>
[Collection( SharedStateCollection.Name )]
public sealed class SwHardeningTests : IDisposable
{
	private static readonly byte[] OleSig = [ 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 ];
	private readonly TempDir _dir = new( "sw-hard" );
	public void Dispose() => _dir.Dispose();

	private static byte[] InitOleHeader( int sectorCount, uint fatSectors, uint dirStart, uint difatStart, uint difatSectors )
	{
		byte[] data = new byte[ 512 * sectorCount ];
		OleSig.CopyTo( data, 0 );
		U16( data, 0x1E, 9 );
		U16( data, 0x20, 6 );
		U32s( data,
			( 0x2C, fatSectors ), ( 0x30, dirStart ), ( 0x38, 4096 ),
			( 0x3C, 0xFFFFFFFE ), ( 0x44, difatStart ), ( 0x48, difatSectors ) );
		for( int i = 0; i < 109; i++ )
			BinaryPrimitives.WriteUInt32LittleEndian( data.AsSpan( 0x4C + i * 4 ), 0xFFFFFFFF );
		return data;
	}

	[Fact]
	public void SwStreamStore_TruncatedOleHeader_ThrowsInvalidDataException_AndNoInterruptReturnsNull()
	{
		byte[] truncatedOle = [ .. OleSig, 0x00, 0x00 ];
		Assert.Throws<InvalidDataException>( () => SwStreamStore.FromBytes( truncatedOle ) );

		string path = _dir.WriteBytes( "short.SLDPRT", truncatedOle );
		SwFileReader reader = new();
		Assert.Throws<InvalidDataException>( () => reader.GetDependencies( path, noInterrupt: false ) );
		Assert.Null( reader.GetDependencies( path, noInterrupt: true ) );
	}

	[Fact]
	public void SwStreamStore_CyclicDifat_ThrowsInvalidDataExceptionWithoutOom()
	{
		byte[] data = InitOleHeader( sectorCount: 2, fatSectors: 200_000, dirStart: 0, difatStart: 0, difatSectors: 1_000_000 );
		U32s( data, ( 512 + 508, 0 ) );
		Assert.Throws<InvalidDataException>( () => SwStreamStore.FromBytes( data ) );
	}

	[Fact]
	public void SwStreamStore_OversizedStreamAndMiniSectorOverflow_ReturnNullWithoutThrowing()
	{
		byte[] data = InitOleHeader( sectorCount: 4, fatSectors: 1, dirStart: 1, difatStart: 0xFFFFFFFE, difatSectors: 0 );
		U32s( data, ( 0x4C, 0 ), ( 512, 0xFFFFFFFD ), ( 516, 0xFFFFFFFE ), ( 520, 0xFFFFFFFE ) );

		static void WriteDirEntry( Span<byte> entry, string name, byte type, uint left, uint right, uint child, uint start, uint size )
		{
			byte[] utf16 = Encoding.Unicode.GetBytes( name + "\0" );
			utf16.CopyTo( entry );
			U16( entry, 0x40, (ushort)utf16.Length );
			entry[ 0x42 ] = type;
			U32s( entry, ( 0x44, left ), ( 0x48, right ), ( 0x4C, child ), ( 0x74, start ), ( 0x78, size ) );
		}

		WriteDirEntry( data.AsSpan( 1024, 128 ), "Root Entry", 5, 0xFFFFFFFF, 0xFFFFFFFF, 1, 2, 0x80000040 );
		WriteDirEntry( data.AsSpan( 1152, 128 ), "HugeStream", 2, 0xFFFFFFFF, 2, 0xFFFFFFFF, 2, 0x80001000 );
		WriteDirEntry( data.AsSpan( 1280, 128 ), "BadMini", 2, 0xFFFFFFFF, 0xFFFFFFFF, 0xFFFFFFFF, 0x04000000, 16 );

		var store = SwStreamStore.FromBytes( data );
		Assert.Equal( SwStreamStore.ContainerFormat.Ole, store.Format );
		Assert.Null( store.Get( "HugeStream" ) );
		Assert.Null( store.Get( "BadMini" ) );
	}

	[Fact]
	public void SwStreamStore_DeepNonCyclicOleChain_IndexesWithoutStackOverflow()
	{
		const int chainLength = 15000;
		const int totalEntries = chainLength + 1;
		const int sectorSize = 512;
		const int dirSectorCount = ( totalEntries + 3 ) / 4;
		const int streamSectorCount = 8; // 4096 bytes >= miniCutoff so no mini-stream/mini-FAT is needed
		const int totalDataSectors = dirSectorCount + streamSectorCount;
		const int fatSectorCount = ( totalDataSectors + 126 ) / 127;
		const uint streamStart = (uint)fatSectorCount;
		const uint dirStart = streamStart + streamSectorCount;

		byte[] data = InitOleHeader(
			sectorCount: 1 + fatSectorCount + totalDataSectors,
			fatSectors: (uint)fatSectorCount,
			dirStart: dirStart,
			difatStart: 0xFFFFFFFE,
			difatSectors: 0 );
		for( int f = 0; f < fatSectorCount; f++ ) {
			BinaryPrimitives.WriteUInt32LittleEndian( data.AsSpan( 0x4C + f * 4 ), (uint)f );
		}

		static void WriteFatEntry( byte[] buf, int fatCount, uint sectorIndex, uint value )
		{
			int fatSector = (int)( sectorIndex / 128 );
			int slot = (int)( sectorIndex % 128 );
			if( fatSector < fatCount ) {
				BinaryPrimitives.WriteUInt32LittleEndian( buf.AsSpan( ( 1 + fatSector ) * sectorSize + slot * 4 ), value );
			}
		}

		for( uint f = 0; f < fatSectorCount; f++ ) {
			WriteFatEntry( data, fatSectorCount, f, 0xFFFFFFFD );
		}
		for( uint i = 0; i < streamSectorCount; i++ ) {
			WriteFatEntry( data, fatSectorCount, streamStart + i, i == streamSectorCount - 1 ? 0xFFFFFFFE : streamStart + i + 1 );
		}
		for( uint i = 0; i < dirSectorCount; i++ ) {
			WriteFatEntry( data, fatSectorCount, dirStart + i, i == dirSectorCount - 1 ? 0xFFFFFFFE : dirStart + i + 1 );
		}

		byte[] expectedPayload = new byte[ streamSectorCount * sectorSize ];
		for( int i = 0; i < expectedPayload.Length; i++ ) {
			expectedPayload[ i ] = (byte)( ( i * 31 + 7 ) & 0xFF );
		}
		expectedPayload.CopyTo( data, ( 1 + (int)streamStart ) * sectorSize );

		static void WriteDirEntry( Span<byte> entry, string name, byte type, uint right, uint child, uint start, uint size )
		{
			byte[] utf16 = Encoding.Unicode.GetBytes( name + "\0" );
			utf16.CopyTo( entry );
			U16( entry, 0x40, (ushort)utf16.Length );
			entry[ 0x42 ] = type;
			U32s( entry, ( 0x44, 0xFFFFFFFF ), ( 0x48, right ), ( 0x4C, child ), ( 0x74, start ), ( 0x78, size ) );
		}

		int dirByteBase = ( 1 + (int)dirStart ) * sectorSize;
		WriteDirEntry( data.AsSpan( dirByteBase, 128 ), "Root Entry", 5, 0xFFFFFFFF, 1, 0xFFFFFFFE, 0 );
		for( int i = 1; i < chainLength; i++ ) {
			WriteDirEntry( data.AsSpan( dirByteBase + i * 128, 128 ), $"S{i}", 2, (uint)( i + 1 ), 0xFFFFFFFF, 0xFFFFFFFE, 0 );
		}
		WriteDirEntry(
			data.AsSpan( dirByteBase + chainLength * 128, 128 ),
			"DeepLeaf",
			2,
			0xFFFFFFFF,
			0xFFFFFFFF,
			streamStart,
			(uint)expectedPayload.Length );

		SwStreamStore store = SwStreamStore.FromBytes( data );
		Assert.Equal( SwStreamStore.ContainerFormat.Ole, store.Format );
		Assert.Equal( expectedPayload, store.Get( "DeepLeaf" ) );
		Assert.Equal( Array.Empty<byte>(), store.Get( "S1" ) );
	}

	[Fact]
	public void SwStreamStore_Open_ReadsFileHeldWithReadWriteShare()
	{
		string path = _dir.WriteBytes( "locked.SLDPRT", Container( Chunk( "docProps/custom.xml", "<Properties />" ) ) );
		using FileStream cadLock = new( path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete );
		var store = SwStreamStore.Open( path );
		Assert.Equal( SwStreamStore.ContainerFormat.Modern, store.Format );
		Assert.Equal( "<Properties />", store.GetText( "docProps/custom.xml" ) );
	}

	[Fact]
	public void SwFileReader_PreservesNonLatin1UnicodePaths()
	{
		const string unicodeRef = @"C:\Projects\Robot – 2026\Śruba_łódź_部品_деталь.SLDPRT";
		byte[] contentMgrBytes = Encoding.Unicode.GetBytes( $"C:\\Projects\\Top.SLDASM\0{unicodeRef}\0" );
		SwStreamStore cmStore = StoreFrom( Chunk( "SwDocContentMgr/SwDocContentMgrInfo", contentMgrBytes ) );
		Assert.Equal( [ unicodeRef ], SwFileReader.GetReferences( cmStore, "Top.SLDASM" ) );

		byte[] header2Bytes = [ 0x01, 0x00, 0x00, 0x00, .. Encoding.Unicode.GetBytes( unicodeRef + "\0" ) ];
		Assert.Equal( [ unicodeRef ], SwFileReader.GetReferences( StoreFrom( Chunk( "Header2", header2Bytes ) ), "Top.SLDASM" ) );
	}

	[Fact]
	public void ConfigHeaderReader_CStringOverflow_DoesNotThrowArgumentOutOfRange()
	{
		byte[] payload =
		[
			0xFF, 0xFF, 0x01, 0x00, 0x00, 0x00, 0x01, 0x00, 0xFF, 0xFF, 0x01, 0x00, 0x00, 0x00,
			0x00, 0x00, 0x00, 0x00, 0xFF, 0xFE, 0xFF, 0xFF, 0xFF, 0xFF, 0x01, 0x00, 0x00, 0x40,
		];
		Assert.Empty( ConfigHeaderReader.ReadNames(
			StoreFrom( Chunk( "_MO_VERSION_13000/stub", [ 1 ] ), Chunk( "Contents/CMgrHdr2", payload ) ) ) );
	}

	[Fact]
	public void SwDocMgr_ComArrayHelpers_HandleVariantArraysAndEmptyRefs()
	{
		Assert.Empty( SwDocMgr.ExtractDependencies( null, null ) );
		object[] deps = [ @"C:\vault\part1.SLDPRT", @"C:\vault\Virt^asm.SLDPRT", @"D:\lib\bolt.SLDPRT" ];
		var parsed = SwDocMgr.ExtractDependencies( deps, new object[] { 0, -1, 0 } );
		Assert.Equal( 2, parsed.Count );
		Assert.Equal( [ "part1.SLDPRT", @"C:\vault\part1.SLDPRT" ], parsed[ 0 ] );
		Assert.Equal( [ "bolt.SLDPRT", @"D:\lib\bolt.SLDPRT" ], parsed[ 1 ] );
		Assert.Equal( [ "PartNo", "Material" ], SwDocMgr.AsStrings( new object?[] { "PartNo", null, "", "Material" } ).ToArray() );
	}

	[Fact]
	public void SolidWorksUtil_DocMgr_SupportsExplicitOverrideAndLazyReset()
	{
		ISwDocumentReader prevDocMgr = SolidWorksUtil.DocMgr;
		OdooLookupCache prevLookups = OdooDefaults.Instance.Lookups;
		try
		{
			SolidWorksUtil.Reset();
			OdooDefaults.Instance.Lookups = prevLookups with { SwApi = "" };
			Assert.IsType<SwFileReader>( SolidWorksUtil.DocMgr );

			SwFileReader explicitReader = new();
			SolidWorksUtil.DocMgr = explicitReader;
			OdooDefaults.Instance.Lookups = prevLookups with { SwApi = "DUMMY-INVALID-KEY" };
			Assert.Same( explicitReader, SolidWorksUtil.DocMgr );

			SolidWorksUtil.Reset();
			Assert.NotNull( SolidWorksUtil.DocMgr );
		}
		finally
		{
			OdooDefaults.Instance.Lookups = prevLookups;
			SolidWorksUtil.DocMgr = prevDocMgr;
			SolidWorksUtil.Reset();
		}
	}

	private static byte[] BuildZlbPayload( byte[] uncompressed, uint hintedSize )
	{
		using MemoryStream compressed = new();
		using( ZLibStream zlib = new( compressed, CompressionLevel.Optimal, leaveOpen: true ) )
			zlib.Write( uncompressed );
		byte[] body = compressed.ToArray();
		byte[] raw = new byte[ 24 + body.Length ];
		BinaryPrimitives.WriteUInt32LittleEndian( raw.AsSpan( 16 ), hintedSize );
		BinaryPrimitives.WriteUInt32LittleEndian( raw.AsSpan( 20 ), (uint)body.Length );
		body.CopyTo( raw, 24 );
		return raw;
	}

	private static void WriteOleDirEntry( Span<byte> entry, string name, byte type, uint left, uint right, uint child, uint start, uint size )
	{
		byte[] utf16 = Encoding.Unicode.GetBytes( name + "\0" );
		utf16.CopyTo( entry );
		BinaryPrimitives.WriteUInt16LittleEndian( entry[ 0x40.. ], (ushort)utf16.Length );
		entry[ 0x42 ] = type;
		BinaryPrimitives.WriteUInt32LittleEndian( entry[ 0x44.. ], left );
		BinaryPrimitives.WriteUInt32LittleEndian( entry[ 0x48.. ], right );
		BinaryPrimitives.WriteUInt32LittleEndian( entry[ 0x4C.. ], child );
		BinaryPrimitives.WriteUInt32LittleEndian( entry[ 0x74.. ], start );
		BinaryPrimitives.WriteUInt32LittleEndian( entry[ 0x78.. ], size );
	}

	private static byte[] BuildOleFile(
		IReadOnlyList<(string Name, byte Type, uint Left, uint Right, uint Child, byte[] Data)> dirEntries )
	{
		const int sectorSize = 512;
		const uint endOfChain = 0xFFFFFFFE;
		const uint freeSector = 0xFFFFFFFF;
		const uint fatSectTag = 0xFFFFFFFD;

		int dirSectors = (int)Math.Ceiling( dirEntries.Count / 4.0 );
		int dataSectors = 0;
		foreach( var e in dirEntries )
			dataSectors += e.Type == 2 && e.Data.Length > 0 ? (int)Math.Ceiling( e.Data.Length / (double)sectorSize ) : 0;

		int nonFatSectors = dirSectors + dataSectors;
		int fatSectors = 1;
		while( fatSectors * 128 < nonFatSectors + fatSectors )
			fatSectors++;
		Assert.True( fatSectors <= 109, "helper supports up to 109 inline FAT sectors" );

		int totalSectors = fatSectors + dirSectors + dataSectors;
		byte[] data = new byte[ ( 1 + totalSectors ) * sectorSize ];
		new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 }.CopyTo( data, 0 );
		BinaryPrimitives.WriteUInt16LittleEndian( data.AsSpan( 0x1E ), 9 );
		BinaryPrimitives.WriteUInt16LittleEndian( data.AsSpan( 0x20 ), 6 );
		BinaryPrimitives.WriteUInt32LittleEndian( data.AsSpan( 0x2C ), (uint)fatSectors );
		BinaryPrimitives.WriteUInt32LittleEndian( data.AsSpan( 0x30 ), (uint)fatSectors );
		BinaryPrimitives.WriteUInt32LittleEndian( data.AsSpan( 0x38 ), 0 );
		BinaryPrimitives.WriteUInt32LittleEndian( data.AsSpan( 0x3C ), endOfChain );
		BinaryPrimitives.WriteUInt32LittleEndian( data.AsSpan( 0x44 ), endOfChain );
		for( int i = 0; i < 109; i++ )
			BinaryPrimitives.WriteUInt32LittleEndian( data.AsSpan( 0x4C + i * 4 ), i < fatSectors ? (uint)i : freeSector );

		uint[] fat = new uint[ fatSectors * 128 ];
		Array.Fill( fat, freeSector );
		for( int s = 0; s < fatSectors; s++ )
			fat[ s ] = fatSectTag;
		for( int s = 0; s < dirSectors; s++ )
		{
			uint id = (uint)( fatSectors + s );
			fat[ id ] = s + 1 < dirSectors ? id + 1 : endOfChain;
		}

		uint nextDataSector = (uint)( fatSectors + dirSectors );
		int dirOffsetBase = ( 1 + fatSectors ) * sectorSize;
		for( int i = 0; i < dirEntries.Count; i++ )
		{
			var e = dirEntries[ i ];
			uint start = endOfChain;
			uint size = 0;
			if( e.Type == 2 && e.Data.Length > 0 )
			{
				start = nextDataSector;
				size = (uint)e.Data.Length;
				int count = (int)Math.Ceiling( e.Data.Length / (double)sectorSize );
				for( int s = 0; s < count; s++ )
				{
					uint id = nextDataSector++;
					fat[ id ] = s + 1 < count ? id + 1 : endOfChain;
					int srcOff = s * sectorSize;
					int take = Math.Min( sectorSize, e.Data.Length - srcOff );
					e.Data.AsSpan( srcOff, take ).CopyTo( data.AsSpan( ( 1 + (int)id ) * sectorSize ) );
				}
			}
			WriteOleDirEntry( data.AsSpan( dirOffsetBase + i * 128, 128 ), e.Name, e.Type, e.Left, e.Right, e.Child, start, size );
		}

		for( int i = 0; i < fat.Length; i++ )
			BinaryPrimitives.WriteUInt32LittleEndian( data.AsSpan( sectorSize + i * 4 ), fat[ i ] );

		return data;
	}

	[Fact]
	public void SwStreamStore_ExceedsDeflateRatio_AndModernForgedHeader_EnforceCaps()
	{
		Assert.False( SwStreamStore.ExceedsDeflateRatio( 1024 * 1024, compressedLength: 10 ) );
		Assert.True( SwStreamStore.ExceedsDeflateRatio( 2 * 1024 * 1024, compressedLength: 100 ) );
		Assert.True( SwStreamStore.ExceedsDeflateRatio( 16, compressedLength: 0 ) );
		Assert.True( SwStreamStore.ExceedsDeflateRatio( 16, compressedLength: -5 ) );

		// Modern chunk claiming 50 MiB uncompressed from a tiny payload must return null without allocating.
		byte[] crafted = Chunk( "PreviewPNG", "tiny"u8.ToArray() );
		U32s( crafted, ( 18, 50u * 1024u * 1024u ) );
		SwStreamStore store = StoreFrom( crafted );
		Assert.Null( store.Get( "PreviewPNG" ) );
	}

	[Fact]
	public void SwStreamStore_ZlbBomb_ReturnsNullWithoutOom_AndUntrustedHintStillInflates()
	{
		byte[] bombRaw;
		using( MemoryStream compressed = new() )
		{
			using( ZLibStream zlib = new( compressed, CompressionLevel.Optimal, leaveOpen: true ) )
			{
				byte[] zeros = new byte[ 65536 ];
				for( int i = 0; i < 64; i++ )
					zlib.Write( zeros );
			}
			byte[] body = compressed.ToArray();
			bombRaw = new byte[ 24 + body.Length ];
			BinaryPrimitives.WriteUInt32LittleEndian( bombRaw.AsSpan( 16 ), 16 );
			BinaryPrimitives.WriteUInt32LittleEndian( bombRaw.AsSpan( 20 ), (uint)body.Length );
			body.CopyTo( bombRaw, 24 );
		}

		Assert.Null( SwStreamStore.InflateZlb( bombRaw, maxOutputBytes: 1024 * 1024 ) );
		Assert.Null( SwStreamStore.InflateZlb( new byte[ 24 ], maxOutputBytes: 1024 * 1024 ) );

		byte[] expectedZero = "hello-zero"u8.ToArray();
		byte[] expectedMax = "hello-max"u8.ToArray();
		byte[] ole = BuildOleFile(
		[
			( "Root Entry", 5, 0xFFFFFFFF, 0xFFFFFFFF, 1, [] ),
			( "HintZero__ZLB", 2, 0xFFFFFFFF, 2, 0xFFFFFFFF, BuildZlbPayload( expectedZero, hintedSize: 0 ) ),
			( "HintMax__ZLB", 2, 0xFFFFFFFF, 0xFFFFFFFF, 0xFFFFFFFF, BuildZlbPayload( expectedMax, hintedSize: uint.MaxValue ) ),
		] );

		SwStreamStore store = SwStreamStore.FromBytes( ole );
		Assert.Equal( expectedZero, store.Get( "HintZero" ) );
		Assert.Equal( expectedMax, store.Get( "HintMax" ) );
	}

	[Fact]
	public void SwStreamStore_SkewedRbTreeWith10kSiblings_ParsesInOrderWithoutStackOverflow()
	{
		const int count = 10_000;
		List<(string, byte, uint, uint, uint, byte[])> entries = new( count + 1 )
		{
			( "Root Entry", 5, 0xFFFFFFFF, 0xFFFFFFFF, 1, [] ),
		};
		for( int i = 1; i <= count; i++ )
			entries.Add( ( $"S{i:D5}", 2, 0xFFFFFFFF, i < count ? (uint)( i + 1 ) : 0xFFFFFFFF, 0xFFFFFFFF, [] ) );

		SwStreamStore store = SwStreamStore.FromBytes( BuildOleFile( entries ) );
		string[] names = store.Names.ToArray();
		Assert.Equal( count, names.Length );
		Assert.Equal( "S00001", names[ 0 ] );
		Assert.Equal( "S10000", names[ ^1 ] );
	}

	[Fact]
	public void SwStreamStore_DeeplyNestedStorages_ThrowsInvalidDataException()
	{
		const int depth = 100;
		List<(string, byte, uint, uint, uint, byte[])> entries = new( depth + 2 )
		{
			( "Root Entry", 5, 0xFFFFFFFF, 0xFFFFFFFF, 1, [] ),
		};
		for( int i = 1; i <= depth; i++ )
			entries.Add( ( $"D{i:D3}", 1, 0xFFFFFFFF, 0xFFFFFFFF, (uint)( i + 1 ), [] ) );
		entries.Add( ( "leaf", 2, 0xFFFFFFFF, 0xFFFFFFFF, 0xFFFFFFFF, [] ) );

		Assert.Throws<InvalidDataException>( () => SwStreamStore.FromBytes( BuildOleFile( entries ) ) );
	}
}

/// <summary>
/// Builds minimal, spec-compliant MS-CFB (OLE2) SolidWorks test containers for deterministic unit tests.
/// </summary>
internal sealed class SyntheticOleBuilder
{
	private static readonly byte[] OleSignature = [ 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 ];
	private static readonly Guid UserDefinedFmtId = new( "D5CDD505-2E9C-101B-9397-08002B2CF9AE" );
	private const uint FreeSect = 0xFFFFFFFF;
	private const uint EndOfChain = 0xFFFFFFFE;
	private const uint FatSect = 0xFFFFFFFD;
	private const uint NoStream = 0xFFFFFFFF;
	private const int SectorSize = 512;
	private const int MiniSectorSize = 64;
	private const int MiniCutoff = 4096;

	private sealed class Node( string name, bool isStorage )
	{
		public string Name { get; } = name;
		public bool IsStorage { get; } = isStorage;
		public byte[]? Data { get; set; }
		public List<Node> Children { get; } = [];
		public int DirIndex { get; set; } = -1;
		public uint Left { get; set; } = NoStream;
		public uint Right { get; set; } = NoStream;
		public uint Child { get; set; } = NoStream;
		public uint Start { get; set; } = EndOfChain;
		public uint Size { get; set; }
	}

	private readonly Node _root = new( "Root Entry", isStorage: true );

	public SyntheticOleBuilder AddStream( string path, byte[] data )
	{
		string[] parts = path.Split( '/', StringSplitOptions.RemoveEmptyEntries );
		if( parts.Length == 0 )
			throw new ArgumentException( "Stream path cannot be empty.", nameof( path ) );

		Node current = this._root;
		for( int i = 0; i < parts.Length - 1; i++ ) {
			Node? next = current.Children.FirstOrDefault( c => c.Name == parts[ i ] );
			if( next is null ) {
				next = new Node( parts[ i ], isStorage: true );
				current.Children.Add( next );
			}
			current = next;
		}
		Node leaf = new( parts[ ^1 ], isStorage: false ) { Data = data };
		current.Children.RemoveAll( c => c.Name == leaf.Name );
		current.Children.Add( leaf );
		return this;
	}

	public SyntheticOleBuilder AddZlbStream( string path, byte[] uncompressed )
		=> this.AddStream( path + "__ZLB", BuildZlbPayload( uncompressed ) );

	public static byte[] BuildZlbPayload( byte[] uncompressed )
	{
		using MemoryStream compressed = new();
		using( ZLibStream z = new( compressed, CompressionLevel.Optimal, leaveOpen: true ) )
			z.Write( uncompressed );
		byte[] zlibBytes = compressed.ToArray();
		byte[] payload = new byte[ 24 + zlibBytes.Length ];
		BinaryPrimitives.WriteUInt32LittleEndian( payload.AsSpan( 16 ), (uint)uncompressed.Length );
		BinaryPrimitives.WriteUInt32LittleEndian( payload.AsSpan( 20 ), (uint)zlibBytes.Length );
		zlibBytes.CopyTo( payload, 24 );
		return payload;
	}

	public byte[] Build()
	{
		List<Node> flat = [ this._root ];
		AssignTree( this._root, flat );

		List<byte> miniStream = [];
		List<uint> miniFat = [];
		List<Node> largeStreams = [];

		foreach( Node node in flat ) {
			if( node == this._root || node.IsStorage )
				continue;
			byte[] data = node.Data ?? [];
			node.Size = (uint)data.Length;
			if( data.Length == 0 ) {
				node.Start = EndOfChain;
			} else if( data.Length < MiniCutoff ) {
				node.Start = AllocateChain( data, MiniSectorSize, miniStream, miniFat );
			} else {
				largeStreams.Add( node );
			}
		}

		int dataSectorCount =
			( miniStream.Count > 0 ? ( miniStream.Count + SectorSize - 1 ) / SectorSize : 0 )
			+ ( miniFat.Count > 0 ? ( miniFat.Count * 4 + SectorSize - 1 ) / SectorSize : 0 )
			+ largeStreams.Sum( static s => Math.Max( 1, ( s.Data!.Length + SectorSize - 1 ) / SectorSize ) )
			+ ( ( flat.Count + 3 ) / 4 );
		int fatSectorCount = Math.Max( 1, ( dataSectorCount + 126 ) / 127 );
		if( fatSectorCount > 109 )
			throw new InvalidOperationException( "SyntheticOleBuilder exceeded 109 header FAT sectors." );

		List<uint> fat = new( fatSectorCount + dataSectorCount );
		List<byte[]> allSectors = new( fatSectorCount + dataSectorCount );
		for( int f = 0; f < fatSectorCount; f++ ) {
			fat.Add( FatSect );
			allSectors.Add( new byte[ SectorSize ] );
		}

		uint AllocateRegular( byte[] bytes )
		{
			int count = Math.Max( 1, ( bytes.Length + SectorSize - 1 ) / SectorSize );
			uint first = (uint)allSectors.Count;
			for( int i = 0; i < count; i++ ) {
				byte[] sec = new byte[ SectorSize ];
				int offset = i * SectorSize;
				int take = Math.Min( SectorSize, bytes.Length - offset );
				if( take > 0 )
					bytes.AsSpan( offset, take ).CopyTo( sec );
				allSectors.Add( sec );
				fat.Add( i == count - 1 ? EndOfChain : (uint)( first + i + 1 ) );
			}
			return first;
		}

		if( miniStream.Count > 0 ) {
			this._root.Size = (uint)miniStream.Count;
			this._root.Start = AllocateRegular( [ .. miniStream ] );
		}

		uint miniFatStart = EndOfChain;
		uint miniFatSectorCount = 0;
		if( miniFat.Count > 0 ) {
			byte[] miniFatBytes = new byte[ miniFat.Count * 4 ];
			for( int i = 0; i < miniFat.Count; i++ )
				BinaryPrimitives.WriteUInt32LittleEndian( miniFatBytes.AsSpan( i * 4 ), miniFat[ i ] );
			miniFatStart = AllocateRegular( miniFatBytes );
			miniFatSectorCount = (uint)( ( miniFatBytes.Length + SectorSize - 1 ) / SectorSize );
		}

		foreach( Node large in largeStreams )
			large.Start = AllocateRegular( large.Data! );

		byte[] dirBytes = new byte[ ( ( flat.Count + 3 ) / 4 ) * SectorSize ];
		for( int i = 0; i < flat.Count; i++ )
			WriteDirEntry( dirBytes.AsSpan( i * 128, 128 ), flat[ i ] );
		uint dirStart = AllocateRegular( dirBytes );

		for( int f = 0; f < fatSectorCount; f++ ) {
			byte[] fatSector = allSectors[ f ];
			for( int i = 0; i < 128; i++ ) {
				int idx = f * 128 + i;
				BinaryPrimitives.WriteUInt32LittleEndian( fatSector.AsSpan( i * 4 ), idx < fat.Count ? fat[ idx ] : FreeSect );
			}
		}

		byte[] output = new byte[ SectorSize + allSectors.Count * SectorSize ];
		WriteHeader( output.AsSpan( 0, SectorSize ), (uint)fatSectorCount, dirStart, miniFatStart, miniFatSectorCount );
		for( int i = 0; i < allSectors.Count; i++ )
			allSectors[ i ].CopyTo( output, SectorSize + i * SectorSize );
		return output;
	}

	private static uint AllocateChain( byte[] data, int unitSize, List<byte> backing, List<uint> chain )
	{
		uint first = (uint)( backing.Count / unitSize );
		int count = ( data.Length + unitSize - 1 ) / unitSize;
		for( int i = 0; i < count; i++ ) {
			int offset = i * unitSize;
			int take = Math.Min( unitSize, data.Length - offset );
			for( int b = 0; b < take; b++ )
				backing.Add( data[ offset + b ] );
			for( int b = take; b < unitSize; b++ )
				backing.Add( 0 );
			chain.Add( i == count - 1 ? EndOfChain : (uint)( first + i + 1 ) );
		}
		return first;
	}

	private static void AssignTree( Node parent, List<Node> flat )
	{
		if( parent.Children.Count == 0 )
			return;
		List<Node> sorted = [ .. parent.Children.OrderBy( c => c.Name, StringComparer.Ordinal ) ];
		foreach( Node child in sorted ) {
			child.DirIndex = flat.Count;
			flat.Add( child );
		}
		parent.Child = BuildBalancedBst( sorted, 0, sorted.Count - 1 );
		foreach( Node child in sorted ) {
			if( child.IsStorage )
				AssignTree( child, flat );
		}
	}

	private static uint BuildBalancedBst( List<Node> nodes, int lo, int hi )
	{
		if( lo > hi )
			return NoStream;
		int mid = lo + ( hi - lo ) / 2;
		Node n = nodes[ mid ];
		n.Left = BuildBalancedBst( nodes, lo, mid - 1 );
		n.Right = BuildBalancedBst( nodes, mid + 1, hi );
		return (uint)n.DirIndex;
	}

	private static void WriteHeader(
		Span<byte> h, uint fatSectors, uint dirStart, uint miniFatStart, uint miniFatSectors )
	{
		OleSignature.CopyTo( h );
		BinaryPrimitives.WriteUInt16LittleEndian( h[ 0x18.. ], 0x003E );
		BinaryPrimitives.WriteUInt16LittleEndian( h[ 0x1A.. ], 0x0003 );
		BinaryPrimitives.WriteUInt16LittleEndian( h[ 0x1C.. ], 0xFFFE );
		BinaryPrimitives.WriteUInt16LittleEndian( h[ 0x1E.. ], 9 );
		BinaryPrimitives.WriteUInt16LittleEndian( h[ 0x20.. ], 6 );
		BinaryPrimitives.WriteUInt32LittleEndian( h[ 0x2C.. ], fatSectors );
		BinaryPrimitives.WriteUInt32LittleEndian( h[ 0x30.. ], dirStart );
		BinaryPrimitives.WriteUInt32LittleEndian( h[ 0x38.. ], MiniCutoff );
		BinaryPrimitives.WriteUInt32LittleEndian( h[ 0x3C.. ], miniFatStart );
		BinaryPrimitives.WriteUInt32LittleEndian( h[ 0x40.. ], miniFatSectors );
		BinaryPrimitives.WriteUInt32LittleEndian( h[ 0x44.. ], EndOfChain );
		BinaryPrimitives.WriteUInt32LittleEndian( h[ 0x48.. ], 0 );
		for( int i = 0; i < 109; i++ )
			BinaryPrimitives.WriteUInt32LittleEndian( h[ ( 0x4C + i * 4 ).. ], i < fatSectors ? (uint)i : FreeSect );
	}

	private static void WriteDirEntry( Span<byte> entry, Node node )
	{
		byte[] utf16 = Encoding.Unicode.GetBytes( node.Name + "\0" );
		utf16.CopyTo( entry );
		BinaryPrimitives.WriteUInt16LittleEndian( entry[ 0x40.. ], (ushort)utf16.Length );
		entry[ 0x42 ] = node.Name == "Root Entry" ? (byte)5 : node.IsStorage ? (byte)1 : (byte)2;
		entry[ 0x43 ] = 1; // black node
		BinaryPrimitives.WriteUInt32LittleEndian( entry[ 0x44.. ], node.Left );
		BinaryPrimitives.WriteUInt32LittleEndian( entry[ 0x48.. ], node.Right );
		BinaryPrimitives.WriteUInt32LittleEndian( entry[ 0x4C.. ], node.Child );
		BinaryPrimitives.WriteUInt32LittleEndian( entry[ 0x74.. ], node.Start );
		BinaryPrimitives.WriteUInt32LittleEndian( entry[ 0x78.. ], node.Size );
	}

	/// <summary>Builds a valid MS-OLEPS user-defined property set stream (<c>\u0005DocumentSummaryInformation</c> / <c>Config-N-Properties</c>).</summary>
	public static byte[] BuildOlePropertySet(
		IEnumerable<(string Name, ushort VarType, object Value)> properties,
		int codePage = 1252 )
	{
		List<(string Name, ushort VarType, object Value)> propList = [ .. properties ];
		Encoding enc = codePage switch {
			65001 => Encoding.UTF8,
			1200 => Encoding.Unicode,
			_ => Encoding.Latin1,
		};

		using MemoryStream dict = new();
		WriteU32( dict, (uint)propList.Count );
		for( int i = 0; i < propList.Count; i++ ) {
			uint pid = (uint)( i + 2 );
			byte[] nameBytes = enc.GetBytes( propList[ i ].Name + "\0" );
			WriteU32( dict, pid );
			WriteU32( dict, codePage == 1200 ? (uint)( nameBytes.Length / 2 ) : (uint)nameBytes.Length );
			dict.Write( nameBytes );
			if( codePage == 1200 ) {
				while( ( dict.Length & 3 ) != 0 )
					dict.WriteByte( 0 );
			}
		}

		List<(uint Pid, byte[] Blob)> entries =
		[
			( 0u, dict.ToArray() ),
			( 1u, BuildScalarBlob( OlePropertySet.VarType.I2, (short)codePage, codePage, enc ) ),
		];
		for( int i = 0; i < propList.Count; i++ ) {
			(string _, ushort vt, object val) = propList[ i ];
			entries.Add( ( (uint)( i + 2 ), BuildScalarBlob( vt, val, codePage, enc ) ) );
		}

		int dirTableBytes = entries.Count * 8;
		int bodyOffset = 8 + dirTableBytes;
		using MemoryStream section = new();
		section.SetLength( bodyOffset );
		section.Position = bodyOffset;

		List<(uint Pid, uint RelOffset)> offsets = [];
		foreach( (uint pid, byte[] blob) in entries ) {
			offsets.Add( ( pid, (uint)section.Position ) );
			section.Write( blob );
			while( ( section.Position & 3 ) != 0 )
				section.WriteByte( 0 );
		}

		section.Position = 0;
		WriteU32( section, (uint)section.Length );
		WriteU32( section, (uint)entries.Count );
		foreach( (uint pid, uint relOffset) in offsets ) {
			WriteU32( section, pid );
			WriteU32( section, relOffset );
		}

		byte[] sectionBytes = section.ToArray();
		byte[] stream = new byte[ 48 + sectionBytes.Length ];
		BinaryPrimitives.WriteUInt16LittleEndian( stream.AsSpan( 0 ), 0xFFFE );
		BinaryPrimitives.WriteUInt32LittleEndian( stream.AsSpan( 24 ), 1 );
		UserDefinedFmtId.TryWriteBytes( stream.AsSpan( 28, 16 ) );
		BinaryPrimitives.WriteUInt32LittleEndian( stream.AsSpan( 44 ), 48 );
		sectionBytes.CopyTo( stream, 48 );
		return stream;
	}

	/// <summary>Builds an OLE <c>Header2</c> payload holding UTF-16LE external reference paths.</summary>
	public static byte[] BuildOleHeader2Refs( params string[] paths )
	{
		using MemoryStream ms = new();
		WriteU32( ms, 1 );
		foreach( string path in paths )
			ms.Write( Encoding.Unicode.GetBytes( path + "\0" ) );
		return ms.ToArray();
	}

	private static byte[] BuildScalarBlob( ushort vt, object value, int codePage, Encoding enc )
	{
		using MemoryStream ms = new();
		WriteU16( ms, vt );
		WriteU16( ms, 0 );
		switch( vt ) {
			case OlePropertySet.VarType.I1:
				ms.WriteByte( unchecked((byte)Convert.ToSByte( value )) );
				break;
			case OlePropertySet.VarType.UI1:
				ms.WriteByte( Convert.ToByte( value ) );
				break;
			case OlePropertySet.VarType.I2:
				WriteU16( ms, unchecked((ushort)Convert.ToInt16( value )) );
				break;
			case OlePropertySet.VarType.UI2:
				WriteU16( ms, Convert.ToUInt16( value ) );
				break;
			case OlePropertySet.VarType.I4:
			case OlePropertySet.VarType.Int:
				WriteU32( ms, unchecked((uint)Convert.ToInt32( value )) );
				break;
			case OlePropertySet.VarType.UI4:
			case OlePropertySet.VarType.UInt:
				WriteU32( ms, Convert.ToUInt32( value ) );
				break;
			case OlePropertySet.VarType.I8:
				WriteU64( ms, unchecked((ulong)Convert.ToInt64( value )) );
				break;
			case OlePropertySet.VarType.UI8:
				WriteU64( ms, Convert.ToUInt64( value ) );
				break;
			case OlePropertySet.VarType.R4: {
				Span<byte> b = stackalloc byte[ 4 ];
				BinaryPrimitives.WriteSingleLittleEndian( b, Convert.ToSingle( value ) );
				ms.Write( b );
				break;
			}
			case OlePropertySet.VarType.R8: {
				Span<byte> b = stackalloc byte[ 8 ];
				BinaryPrimitives.WriteDoubleLittleEndian( b, Convert.ToDouble( value ) );
				ms.Write( b );
				break;
			}
			case OlePropertySet.VarType.Cy:
				WriteU64( ms, unchecked((ulong)decimal.ToInt64( decimal.Round( Convert.ToDecimal( value ) * 10_000m ) )) );
				break;
			case OlePropertySet.VarType.Bool:
				WriteU16( ms, Convert.ToBoolean( value ) ? (ushort)0xFFFF : (ushort)0x0000 );
				break;
			case OlePropertySet.VarType.Date: {
				Span<byte> b = stackalloc byte[ 8 ];
				BinaryPrimitives.WriteDoubleLittleEndian( b, ( (DateTime)value ).ToOADate() );
				ms.Write( b );
				break;
			}
			case OlePropertySet.VarType.FileTime:
				WriteU64( ms, unchecked((ulong)( (DateTime)value ).ToFileTimeUtc()) );
				break;
			case OlePropertySet.VarType.LpWStr: {
				string text = (string)value + "\0";
				WriteU32( ms, (uint)text.Length );
				ms.Write( Encoding.Unicode.GetBytes( text ) );
				break;
			}
			case OlePropertySet.VarType.LpStr:
			case OlePropertySet.VarType.BStr: {
				string text = (string)value + "\0";
				byte[] bytes = enc.GetBytes( text );
				WriteU32( ms, codePage == 1200 ? (uint)( bytes.Length / 2 ) : (uint)bytes.Length );
				ms.Write( bytes );
				break;
			}
			default:
				throw new NotSupportedException( $"Unsupported synthetic VarType {vt}" );
		}
		return ms.ToArray();
	}

	private static void WriteU16( Stream s, ushort v )
	{
		Span<byte> b = stackalloc byte[ 2 ];
		BinaryPrimitives.WriteUInt16LittleEndian( b, v );
		s.Write( b );
	}

	private static void WriteU32( Stream s, uint v )
	{
		Span<byte> b = stackalloc byte[ 4 ];
		BinaryPrimitives.WriteUInt32LittleEndian( b, v );
		s.Write( b );
	}

	private static void WriteU64( Stream s, ulong v )
	{
		Span<byte> b = stackalloc byte[ 8 ];
		BinaryPrimitives.WriteUInt64LittleEndian( b, v );
		s.Write( b );
	}
}

/// <summary>Edge-case and binary-format robustness tests for <see cref="SwFileReader"/>, <see cref="OlePropertySet"/>, and <see cref="SwStreamStore"/>.</summary>
public sealed class SwFileReaderRobustnessTests : IDisposable
{
	private readonly TempDir _dir = new( "sw-robust" );
	private readonly SwFileReader _reader = new();
	public void Dispose() => this._dir.Dispose();

	[Theory]
	[InlineData( "part.SLDPRT", true, false )]
	[InlineData( "part.sldprt", true, false )]
	[InlineData( "assy.SLDASM", true, false )]
	[InlineData( "drawing.SLDDRW", true, true )]
	[InlineData( "notes.txt", false, false )]
	[InlineData( "", false, false )]
	[InlineData( null, false, false )]
	public void SwDocumentTypes_IsSolidWorks_And_IsDrawing_MatchExpectedKind( string? path, bool expectedSolidWorks, bool expectedDrawing )
	{
		Assert.Equal( expectedSolidWorks, SwDocumentTypes.IsSolidWorks( path ) );
		Assert.Equal( expectedDrawing, SwDocumentTypes.IsDrawing( path ) );
	}

	[Fact]
	public void GetReferences_PreservesCaretInDirectoryName_WhileExcludingVirtualComponents()
	{
		byte[] bytes = Container(
			Chunk(
				"SwDocContentMgr/SwDocContentMgrInfo",
				Encoding.Unicode.GetBytes(
					@"C:\Vault\Rev^2\Top.SLDASM" + "\0" +
					@"C:\Vault\Rev^2\Bracket.SLDPRT" + "\0" +
					@"C:\Vault\Rev^2\VirtPart^Top.SLDPRT" + "\0" ) ) );
		SwStreamStore store = SwStreamStore.FromBytes( bytes );

		List<string> refs = SwFileReader.GetReferences( store, "Top.SLDASM" );
		Assert.Equal( [ @"C:\Vault\Rev^2\Bracket.SLDPRT" ], refs );
	}

	[Fact]
	public void GetReferences_FallbackAndStandaloneBehavior_ForSwDocContentMgrInfo()
	{
		// Empty/corrupt SwDocContentMgrInfo (no valid UTF-16 paths) falls back to Header2
		byte[] fallbackBytes = Container(
			Chunk( "SwDocContentMgr/SwDocContentMgrInfo", [ 0x00, 0x01, 0x02 ] ),
			Chunk( "Header2", SyntheticOleBuilder.BuildOleHeader2Refs( @"C:\Vault\Fallback.SLDPRT" ) ) );
		Assert.Equal(
			[ @"C:\Vault\Fallback.SLDPRT" ],
			SwFileReader.GetReferences( SwStreamStore.FromBytes( fallbackBytes ), "Top.SLDASM" ) );

		// Valid standalone part (only self-path in SwDocContentMgrInfo) does NOT leak stale Header2 refs
		byte[] standaloneBytes = Container(
			Chunk( "SwDocContentMgr/SwDocContentMgrInfo", Encoding.Unicode.GetBytes( @"C:\Vault\Standalone.SLDPRT" + "\0" ) ),
			Chunk( "Header2", SyntheticOleBuilder.BuildOleHeader2Refs( @"C:\Vault\Stale.SLDPRT" ) ) );
		Assert.Empty( SwFileReader.GetReferences( SwStreamStore.FromBytes( standaloneBytes ), "Standalone.SLDPRT" ) );
	}

	[Fact]
	public void Drawing_ReadsDependenciesAndFileProperties_AndSkipsConfigurationProperties()
	{
		string path = this._dir.WriteBytes( "sheet.SLDDRW", Container(
			Chunk( "SwDocContentMgr/SwDocContentMgrInfo",
				Encoding.Unicode.GetBytes( @"C:\Vault\sheet.SLDDRW" + "\0" + @"C:\Vault\model.SLDASM" + "\0" ) ),
			Chunk( "docProps/custom.xml",
				"<Properties><propertySection name=\"UserDefinedProperties\"><property name=\"DrawnBy\"><lpstr>JJ</lpstr></property></propertySection></Properties>" ),
			Chunk( "docProps/Config-0-Properties.xml",
				"<Properties><propertySection name=\"UserDefinedProperties\"><property name=\"ShouldSkip\"><lpstr>No</lpstr></property></propertySection></Properties>" ) ) );

		Assert.Equal( [ [ "model.SLDASM", @"C:\Vault\model.SLDASM" ] ], this._reader.GetDependencies( path ) );
		List<Tuple<string, string, string, object>> props = this._reader.GetProperties( path )!;
		Tuple<string, string, string, object> single = Assert.Single( props );
		Assert.Equal( ( "", "DrawnBy", "text", (object)"JJ" ), ( single.Item1, single.Item2, single.Item3, single.Item4 ) );
	}

	[Fact]
	public void MalformedCustomXml_FallsBackToOleDocumentSummaryInformation()
	{
		byte[] bytes = new SyntheticOleBuilder()
			.AddStream( "docProps/custom.xml", "<Properties><broken"u8.ToArray() )
			.AddStream( "\u0005DocumentSummaryInformation", SyntheticOleBuilder.BuildOlePropertySet(
			[
				( "FallbackProp", OlePropertySet.VarType.LpStr, "FromOle" ),
			] ) )
			.Build();

		List<SwFileReader.SwProperty> props = SwFileReader.ReadProperties( SwStreamStore.FromBytes( bytes ) );
		SwFileReader.SwProperty p = Assert.Single( props );
		Assert.Equal( ( "", "FallbackProp", "text", (object)"FromOle" ), ( p.Configuration, p.Name, p.Type, p.Value ) );
	}

	[Fact]
	public void ModernXmlProperties_MapAllTypesIncludingNumericFileTimeAndFallbacks()
	{
		long ft = new DateTime( 2025, 06, 15, 12, 0, 0, DateTimeKind.Utc ).ToFileTimeUtc();
		string xml = $"""
			<Properties><propertySection name="UserDefinedProperties">
			  <property name="TextA"><lpstr>Hello</lpstr></property>
			  <property name="TextB"><lpwstr>World</lpwstr></property>
			  <property name="TextC"><bstr>BStrVal</bstr></property>
			  <property name="BoolYes"><bool>yes</bool></property>
			  <property name="BoolNegOne"><bool>-1</bool></property>
			  <property name="BoolFalse"><bool>no</bool></property>
			  <property name="DateIso"><date>2025-01-02T03:04:05Z</date></property>
			  <property name="FileTimeNumeric"><filetime>{ft}</filetime></property>
			  <property name="BadFileTime"><filetime>not-a-date</filetime></property>
			  <property name="IntVal"><i4>42</i4></property>
			  <property name="DecVal"><decimal>12.5</decimal></property>
			  <property name="BadNum"><r8>NaN</r8></property>
			</propertySection></Properties>
			""";
		Dictionary<string, SwFileReader.SwProperty> props = SwFileReader.ReadProperties( SwStreamStore.FromBytes( Container(
			Chunk( "docProps/custom.xml", xml ) ) ) ).ToDictionary( p => p.Name );

		Assert.Equal( ( "text", (object)"Hello" ), ( props[ "TextA" ].Type, props[ "TextA" ].Value ) );
		Assert.Equal( ( "text", (object)"World" ), ( props[ "TextB" ].Type, props[ "TextB" ].Value ) );
		Assert.Equal( ( "text", (object)"BStrVal" ), ( props[ "TextC" ].Type, props[ "TextC" ].Value ) );
		Assert.Equal( ( "yesno", (object)true ), ( props[ "BoolYes" ].Type, props[ "BoolYes" ].Value ) );
		Assert.Equal( ( "yesno", (object)true ), ( props[ "BoolNegOne" ].Type, props[ "BoolNegOne" ].Value ) );
		Assert.Equal( ( "yesno", (object)false ), ( props[ "BoolFalse" ].Type, props[ "BoolFalse" ].Value ) );
		Assert.Equal( "date", props[ "DateIso" ].Type );
		Assert.Equal( ( "date", (object)DateTime.FromFileTimeUtc( ft ) ), ( props[ "FileTimeNumeric" ].Type, props[ "FileTimeNumeric" ].Value ) );
		Assert.Equal( ( "", (object)"not-a-date" ), ( props[ "BadFileTime" ].Type, props[ "BadFileTime" ].Value ) );
		Assert.Equal( ( "number", (object)42m ), ( props[ "IntVal" ].Type, props[ "IntVal" ].Value ) );
		Assert.Equal( ( "number", (object)12.5m ), ( props[ "DecVal" ].Type, props[ "DecVal" ].Value ) );
		Assert.Equal( "", props[ "BadNum" ].Type );
	}

	[Fact]
	public void OleProperties_DecodeExtendedVarTypes_AndUnicodeCodePage1200()
	{
		DateTime oaDate = new( 2024, 3, 4, 0, 0, 0, DateTimeKind.Utc );
		DateTime ftDate = new( 2025, 7, 8, 9, 10, 0, DateTimeKind.Utc );
		byte[] stream = SyntheticOleBuilder.BuildOlePropertySet(
		[
			( "SignedByte", OlePropertySet.VarType.I1, (sbyte)-7 ),
			( "UnsignedByte", OlePropertySet.VarType.UI1, (byte)200 ),
			( "ShortVal", OlePropertySet.VarType.I2, (short)-123 ),
			( "UShortVal", OlePropertySet.VarType.UI2, (ushort)50000 ),
			( "IntVal", OlePropertySet.VarType.I4, -99 ),
			( "UIntVal", OlePropertySet.VarType.UI4, 3000000000u ),
			( "LongVal", OlePropertySet.VarType.I8, -5000000000L ),
			( "ULongVal", OlePropertySet.VarType.UI8, 9000000000UL ),
			( "FloatVal", OlePropertySet.VarType.R4, 1.5f ),
			( "DoubleVal", OlePropertySet.VarType.R8, 2.25 ),
			( "CurrencyVal", OlePropertySet.VarType.Cy, 123.4567m ),
			( "BoolVal", OlePropertySet.VarType.Bool, true ),
			( "DateVal", OlePropertySet.VarType.Date, oaDate ),
			( "FileTimeVal", OlePropertySet.VarType.FileTime, ftDate ),
			( "BStrVal", OlePropertySet.VarType.BStr, "Unicode_Śruba" ),
		], codePage: 1200 );

		byte[] container = new SyntheticOleBuilder().AddStream( "\u0005DocumentSummaryInformation", stream ).Build();
		Dictionary<string, SwFileReader.SwProperty> props = SwFileReader.ReadProperties( SwStreamStore.FromBytes( container ) ).ToDictionary( p => p.Name );

		Assert.Equal( -7m, props[ "SignedByte" ].Value );
		Assert.Equal( 200m, props[ "UnsignedByte" ].Value );
		Assert.Equal( -123m, props[ "ShortVal" ].Value );
		Assert.Equal( 50000m, props[ "UShortVal" ].Value );
		Assert.Equal( -99m, props[ "IntVal" ].Value );
		Assert.Equal( 3000000000m, props[ "UIntVal" ].Value );
		Assert.Equal( -5000000000m, props[ "LongVal" ].Value );
		Assert.Equal( 9000000000m, props[ "ULongVal" ].Value );
		Assert.Equal( 1.5m, props[ "FloatVal" ].Value );
		Assert.Equal( 2.25m, props[ "DoubleVal" ].Value );
		Assert.Equal( 123.4567m, props[ "CurrencyVal" ].Value );
		Assert.Equal( true, props[ "BoolVal" ].Value );
		Assert.Equal( oaDate, props[ "DateVal" ].Value );
		Assert.Equal( DateTimeKind.Utc, Assert.IsType<DateTime>( props[ "DateVal" ].Value ).Kind );
		Assert.Equal( ftDate, props[ "FileTimeVal" ].Value );
		Assert.Equal( DateTimeKind.Utc, Assert.IsType<DateTime>( props[ "FileTimeVal" ].Value ).Kind );
		Assert.Equal( ( "text", (object)"Unicode_Śruba" ), ( props[ "BStrVal" ].Type, props[ "BStrVal" ].Value ) );
	}

	[Fact]
	public void OlePropertySet_CodePage1252_DecodesWindowsAnsiCharacters()
	{
		// SyntheticOleBuilder writes CP1252 strings via Latin-1 bytes; 0x80='€', 0x97='—', 0x94='”' in Windows-1252.
		byte[] stream = SyntheticOleBuilder.BuildOlePropertySet(
		[
			( "AnsiText", OlePropertySet.VarType.LpStr, "\u0080100\u0097\u0094" ),
		], codePage: 1252 );

		List<(string Name, ushort VarType, object? Value)> props = OlePropertySet.ReadUserDefined( stream );
		(string Name, ushort VarType, object? Value) ansi = Assert.Single( props );
		Assert.Equal( "AnsiText", ansi.Name );
		Assert.Equal( "\u20AC100\u2014\u201D", ansi.Value );
	}

	[Fact]
	public void OlePropertySet_InvalidOaDateAndFileTime_ReturnNullWithoutThrowing()
	{
		byte[] stream = BuildOlePropertySetWithInvalidDates();
		Dictionary<string, object?> byName = OlePropertySet.ReadUserDefined( stream ).ToDictionary( p => p.Name, p => p.Value );
		Assert.True( byName.ContainsKey( "BadOaDate" ) );
		Assert.True( byName.ContainsKey( "BadFileTime" ) );
		Assert.Null( byName[ "BadOaDate" ] );
		Assert.Null( byName[ "BadFileTime" ] );
	}

	internal static byte[] BuildOlePropertySetWithInvalidDates()
	{
		DateTime sentinelOa = new( 2024, 3, 4, 5, 6, 7, DateTimeKind.Utc );
		DateTime sentinelFt = new( 2025, 7, 8, 9, 10, 11, DateTimeKind.Utc );
		byte[] stream = SyntheticOleBuilder.BuildOlePropertySet(
		[
			( "BadOaDate", OlePropertySet.VarType.Date, sentinelOa ),
			( "BadFileTime", OlePropertySet.VarType.FileTime, sentinelFt ),
		], codePage: 1252 );

		byte[] oaNeedle = new byte[ 8 ];
		BinaryPrimitives.WriteDoubleLittleEndian( oaNeedle, sentinelOa.ToOADate() );
		int oaPos = stream.AsSpan().IndexOf( oaNeedle );
		Assert.True( oaPos >= 0 );
		BinaryPrimitives.WriteDoubleLittleEndian( stream.AsSpan( oaPos, 8 ), double.NaN );

		byte[] ftNeedle = new byte[ 8 ];
		BinaryPrimitives.WriteInt64LittleEndian( ftNeedle, sentinelFt.ToFileTimeUtc() );
		int ftPos = stream.AsSpan().IndexOf( ftNeedle );
		Assert.True( ftPos >= 0 );
		BinaryPrimitives.WriteInt64LittleEndian( stream.AsSpan( ftPos, 8 ), -1L );

		return stream;
	}

	[Fact]
	public void SwStreamStore_FileBackedMode_StreamsModernAndOleContainersWithoutFullMemoryBuffer()
	{
		byte[] padding = new byte[ 80 * 1024 ];
		new Random( 42 ).NextBytes( padding );
		const string expectedXml = "<Properties><property name=\"PartNo\"><lpstr>BIG-ASM-01</lpstr></property></Properties>";
		byte[] modernBytes = Container(
			Chunk( "Body/LargePayload", padding ),
			Chunk( "docProps/custom.xml", expectedXml ) );

		string modernPath = this._dir.WriteBytes( "large-modern.SLDASM", modernBytes );
		using( FileStream held = new( modernPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete ) ) {
			SwStreamStore modernStore = SwStreamStore.Open( modernPath, inMemoryThresholdBytes: 1024 );
			Assert.True( modernStore.IsFileBacked );
			Assert.Equal( SwStreamStore.ContainerFormat.Modern, modernStore.Format );
			Assert.Equal( expectedXml, modernStore.GetText( "docProps/custom.xml" ) );
			Assert.Equal( padding, modernStore.Get( "Body/LargePayload" ) );
		}

		byte[] regularPayload = new byte[ 5000 ];
		for( int i = 0; i < regularPayload.Length; i++ )
			regularPayload[ i ] = (byte)( i & 0xFF );
		byte[] miniPayload = Encoding.UTF8.GetBytes( "small-mini-stream-payload" );
		byte[] zlbPayload = SyntheticOleBuilder.BuildOleHeader2Refs( @"C:\Vault\StreamedRef.SLDPRT" );
		byte[] oleBytes = new SyntheticOleBuilder()
			.AddStream( "Contents/LargeRegular", regularPayload )
			.AddStream( "Contents/SmallMini", miniPayload )
			.AddZlbStream( "Header2", zlbPayload )
			.Build();

		string olePath = this._dir.WriteBytes( "large-ole.SLDASM", oleBytes );
		SwStreamStore oleStore = SwStreamStore.Open( olePath, inMemoryThresholdBytes: 1024 );
		Assert.True( oleStore.IsFileBacked );
		Assert.Equal( SwStreamStore.ContainerFormat.Ole, oleStore.Format );
		Assert.Equal( regularPayload, oleStore.Get( "Contents/LargeRegular" ) );
		Assert.Equal( miniPayload, oleStore.Get( "Contents/SmallMini" ) );
		Assert.Equal( zlbPayload, oleStore.Get( "Header2" ) );
	}

	[Fact]
	public void OleZlbStreams_RoundTripValidPayload_AndRejectOversizedBomb()
	{
		byte[] expected = SyntheticOleBuilder.BuildOleHeader2Refs( @"C:\Vault\ZlibRef.SLDPRT" );
		byte[] zlbOle = new SyntheticOleBuilder().AddZlbStream( "Header2", expected ).Build();
		Assert.Equal( expected, SwStreamStore.FromBytes( zlbOle ).Get( "Header2" ) );

		// >128 MiB compressed payload of zeros (~130 MiB uncompressed) stays tiny compressed (~130 KB)
		byte[] bombPayload = new byte[ 129 * 1024 * 1024 ];
		byte[] bombOle = new SyntheticOleBuilder().AddZlbStream( "Header2", bombPayload ).Build();
		Assert.Null( SwStreamStore.FromBytes( bombOle ).Get( "Header2" ) );
	}

	[Fact]
	public void ConfigurationNames_ResolveCutlistActiveAndFallbackNames()
	{
		SwStreamStore cutlistStore = SwStreamStore.FromBytes( Container(
			Chunk( "docProps/Config-0-Cutlist-Properties.xml",
				"<CutList><Configuration Name=\"Weldment-A\" /></CutList>" ) ) );
		Assert.Equal( "Weldment-A", SwFileReader.ConfigurationNames( cutlistStore, [ 0 ] )[ 0 ] );

		SwStreamStore activeStore = SwStreamStore.FromBytes( Container(
			Chunk( "docProps/ISolidWorksInformation.xml",
				"<ISolidWorksInformation><property name=\"SW-Configuration Name\"><lpstr>ActiveCfg</lpstr></property></ISolidWorksInformation>" ) ) );
		Assert.Equal( "ActiveCfg", SwFileReader.ConfigurationNames( activeStore, [ 0 ] )[ 0 ] );

		SwStreamStore emptyStore = SwStreamStore.FromBytes( Container(
			Chunk( "PreviewPNG", TestKit.MinimalPng ) ) );
		Assert.Equal( "Config-2", SwFileReader.ConfigurationNames( emptyStore, [ 2 ] )[ 2 ] );
	}

	[Fact]
	public void GetReferences_AdversarialLongContiguousAsciiRun_CompletesFastWithoutBacktrackingStall()
	{
		string longAsciiA = new( 'A', 200_000 );
		byte[] headerNoMatch = Encoding.Unicode.GetBytes( longAsciiA );
		SwStreamStore noMatchHeaderStore = SwStreamStore.FromBytes( Container(
			Chunk( "Header2", headerNoMatch ) ) );

		System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
		List<string> noMatchHeaderRefs = SwFileReader.GetReferences( noMatchHeaderStore );
		sw.Stop();

		Assert.Empty( noMatchHeaderRefs );
		Assert.True( sw.Elapsed < TimeSpan.FromSeconds( 2 ), $"Header2 no-match scan took {sw.Elapsed.TotalMilliseconds:F1}ms" );

		byte[] headerWithTrailingPath =
		[
			.. headerNoMatch,
			0x00, 0x00,
			.. Encoding.Unicode.GetBytes( @"C:\Vault\ActualPart.SLDPRT" + "\0" ),
		];
		SwStreamStore headerTrailingStore = SwStreamStore.FromBytes( Container(
			Chunk( "Header2", headerWithTrailingPath ) ) );

		sw.Restart();
		List<string> headerTrailingRefs = SwFileReader.GetReferences( headerTrailingStore );
		sw.Stop();

		Assert.Equal( [ @"C:\Vault\ActualPart.SLDPRT" ], headerTrailingRefs );
		Assert.True( sw.Elapsed < TimeSpan.FromSeconds( 2 ), $"Header2 trailing-path scan took {sw.Elapsed.TotalMilliseconds:F1}ms" );

		string longAsciiB = new( 'B', 200_000 );
		byte[] contentMgrBytes = Encoding.Unicode.GetBytes(
			longAsciiB + "\0" + @"C:\Vault\Top.SLDASM" + "\0" + @"C:\Vault\Sub.SLDPRT" + "\0" );
		SwStreamStore contentMgrStore = SwStreamStore.FromBytes( Container(
			Chunk( "SwDocContentMgr/SwDocContentMgrInfo", contentMgrBytes ) ) );

		sw.Restart();
		List<string> contentMgrRefs = SwFileReader.GetReferences( contentMgrStore, "Top.SLDASM" );
		sw.Stop();

		Assert.Equal( [ @"C:\Vault\Sub.SLDPRT" ], contentMgrRefs );
		Assert.True( sw.Elapsed < TimeSpan.FromSeconds( 2 ), $"SwDocContentMgrInfo scan took {sw.Elapsed.TotalMilliseconds:F1}ms" );
	}

	[Fact]
	public void GetReferences_ExtractsWindowsUncForwardSlashMfcUnicodeAndNullDelimitedPaths()
	{
		byte[] headerBytes =
		[
			.. Encoding.Unicode.GetBytes( @"\\fileserver\cad\Frame.SLDASM" + "\0" + "D:/Projects/Bracket.sldprt" + "\0" ),
			0xFF, 0xFE, 0xFF, 0x01,
			.. Encoding.Unicode.GetBytes( "日本語_Sheet.SlDdRw" + "\0" ),
		];
		SwStreamStore headerStore = SwStreamStore.FromBytes( Container(
			Chunk( "Header2", headerBytes ) ) );

		List<string> headerRefs = SwFileReader.GetReferences( headerStore );
		Assert.Equal(
			[ @"\\fileserver\cad\Frame.SLDASM", "D:/Projects/Bracket.sldprt", "日本語_Sheet.SlDdRw" ],
			headerRefs );

		byte[] contentMgrBytes = Encoding.Unicode.GetBytes( "日本語_Top.SLDASM\0日本語_Sub.SLDPRT\0" );
		SwStreamStore contentMgrStore = SwStreamStore.FromBytes( Container(
			Chunk( "SwDocContentMgr/SwDocContentMgrInfo", contentMgrBytes ) ) );

		List<string> contentMgrRefs = SwFileReader.GetReferences( contentMgrStore, "日本語_Top.SLDASM" );
		Assert.Equal( [ "日本語_Sub.SLDPRT" ], contentMgrRefs );
	}
}

/// <summary>Verifies SolidWorks format parser fallback warnings are emitted via <see cref="HackLogger"/>.</summary>
[Collection( SharedStateCollection.Name )]
public sealed class SwFormatLoggingTests : IAsyncLifetime
{
	private readonly TempDir _logDir = new( "sw-format-log" );

	public async Task InitializeAsync()
	{
		await HackLogger.FlushAsync();
		HackLogger.Configure( this._logDir.Path, HackLogLevel.Warning, maxFileBytes: 64 * 1024, maxRetainedFiles: 2 );
	}

	public async Task DisposeAsync()
	{
		try {
			await HackLogger.FlushAsync();
		} catch {
		}
		HackLogger.ResetToDefaults();
		this._logDir.Dispose();
	}

	private string ReadLogs()
		=> string.Concat( Directory.GetFiles( this._logDir.Path, "hackpdm-*.log" ).Select( File.ReadAllText ) );

	[Fact]
	public async Task OlePropertySet_InvalidDates_LogWarningsToHackLogger()
	{
		byte[] stream = SwFileReaderRobustnessTests.BuildOlePropertySetWithInvalidDates();
		_ = OlePropertySet.ReadUserDefined( stream );

		await HackLogger.FlushAsync();
		string logs = this.ReadLogs();
		Assert.Contains( "[OlePropertySet]", logs );
		Assert.Contains( "VT_DATE", logs );
		Assert.Contains( "VT_FILETIME", logs );
	}

	[Fact]
	public async Task ConfigHeaderReader_MalformedStream_LogsWarningToHackLogger()
	{
		byte[] badHeader = [ 0xFF, 0xFF, 0x01, 0x00, 0x02, 0x00, (byte)'A', (byte)'B', 0x01, 0x00, 0x00, 0x00 ];
		SwStreamStore store = StoreFrom(
			Chunk( "_MO_VERSION_12500/Header", [ 0 ] ),
			Chunk( "Contents/CMgrHdr2", badHeader ) );

		Assert.Empty( ConfigHeaderReader.ReadNames( store ) );

		await HackLogger.FlushAsync();
		string logs = this.ReadLogs();
		Assert.Contains( "[ConfigHeaderReader]", logs );
	}
}