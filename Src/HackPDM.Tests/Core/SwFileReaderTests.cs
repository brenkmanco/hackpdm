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
}
