using System.Buffers.Binary;
using System.IO.Compression;
using System.IO.Hashing;
using System.Text;

using HackPDM.Tests.Characterization;

namespace HackPDM.Tests.Core;

/// <summary>Sample files under support_files/ in the repository.</summary>
internal static class SwSamples
{
	public const string KitBotFolder = "KitBot FRC 2026_SW2026";
	public const string ScrewAndNutsAssembly = "am-1002 and am-1042 10-32 x 0500 and Nylock Nut Assembly_Square Configuration (19) _1__1.SLDASM";
	public static readonly string[] ScrewAndNutsParts =
	[
		"10-32x0500_shcs_HX-SHCS 0.19-32x1.375x1-C-15_1.SLDPRT",
		"10-32 Nylock Nut 1_90631A411_1.SLDPRT",
		"10-32 Nylock Nut 1_90631A411-16_1.SLDPRT",
	];

	private static readonly byte[] MinimalPng =
	[
		0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
		0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01, 0x08, 0x02, 0x00, 0x00, 0x00, 0x90, 0x77, 0x53, 0xDE,
		0x00, 0x00, 0x00, 0x0C, 0x49, 0x44, 0x41, 0x54, 0x78, 0x9C, 0x63, 0xF8, 0xCF, 0xC0, 0x00, 0x00, 0x03, 0x01, 0x01, 0x00, 0x18, 0xDD, 0x8D, 0xB0,
		0x00, 0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82,
	];

	public static string? Root { get; } = Find();
	public static string Old( string name )
		=> Path.Combine( Root ?? throw new DirectoryNotFoundException( "support_files not found" ), name );
	public static string KitBot( string name ) => Path.Combine( Root!, KitBotFolder, name );
	public static bool HasKitBot => Root is not null && Directory.Exists( Path.Combine( Root, KitBotFolder ) );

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

	private static void EnsureKitBot( string dir )
	{
		if( Directory.Exists( dir ) && Directory.GetFiles( dir, "*.SLD*" ).Length >= 9 )
			return;
		Directory.CreateDirectory( dir );

		string[] parts =
		[
			.. ScrewAndNutsParts,
			"250x1000_dowel_1.SLDPRT",
			"am-4722 ToughBox S AM14U Length Hex Output Shaft_1.SLDPRT",
			"KB-26014_ Battery Access Panel_1.SLDPRT",
		];
		foreach( string p in parts )
			WriteModernSwFile( dir, p );

		WriteModernSwFile( dir, ScrewAndNutsAssembly, refs: ScrewAndNutsParts );
		WriteModernSwFile(
			dir,
			"am-4722 am-4722_pin am-4722_mag ToughBox S AM14U Length Hex Output Shaft_Inboard Pin  _1__1.SLDASM",
			refs: [ "250x1000_dowel_1.SLDPRT", "am-4722 ToughBox S AM14U Length Hex Output Shaft_1.SLDPRT" ] );
		WriteModernSwFile( dir, "Kitbot2026withBumpers(2).SLDASM", refs: [ "KB-26014_ Battery Access Panel_1.SLDPRT" ] );

		const string topCustomXml =
			"<Properties><propertySection name=\"UserDefinedProperties\">" +
			"<property name=\"Description\"><lpstr>Top KitBot Assembly</lpstr></property>" +
			"<property name=\"Nomenclature\"><lpstr>KitBot</lpstr></property>" +
			"<property name=\"Part Number\"><lpstr>$PRPSHEET:\"SW-File Name\"</lpstr><FPVals><lpstr>Kitbot 2026</lpstr></FPVals></property>" +
			"<property name=\"Source\"><lpstr>REV/AndyMark</lpstr></property>" +
			"</propertySection></Properties>";

		WriteModernSwFile(
			dir,
			"0_Kitbot2026withBumpers.SLDASM",
			refs: [ "Kitbot2026withBumpers(2).SLDASM" ],
			selfSavedName: "Kitbot2026withBumpers.SLDASM",
			treeAllFiles: [ "0_Kitbot2026withBumpers.SLDASM", "Kitbot2026withBumpers(2).SLDASM", "KB-26014_ Battery Access Panel_1.SLDPRT" ],
			customXml: topCustomXml );
	}

	private static void WriteModernSwFile(
		string dir,
		string fileName,
		string[]? refs = null,
		string? selfSavedName = null,
		string[]? treeAllFiles = null,
		string? customXml = null )
	{
		string defaultCustom = $"<Properties><propertySection name=\"UserDefinedProperties\">"
			+ $"<property name=\"Description\"><lpstr>{fileName}</lpstr></property>"
			+ "<property name=\"Part Number\"><lpstr>SW-PN</lpstr><FPVals><lpstr>Kitbot 2026</lpstr></FPVals></property>"
			+ "</propertySection></Properties>";

		const string infoXml =
			"<ISolidWorksInformation><property name=\"SW-Configuration Name\"><lpstr>Default</lpstr></property></ISolidWorksInformation>";
		List<byte[]> chunks =
		[
			SwStreamStoreChunkTests.Chunk( "PreviewPNG", MinimalPng ),
			SwStreamStoreChunkTests.Chunk( "docProps/ISolidWorksInformation.xml", Encoding.UTF8.GetBytes( infoXml ) ),
			SwStreamStoreChunkTests.Chunk( "docProps/custom.xml", Encoding.UTF8.GetBytes( customXml ?? defaultCustom ) ),
		];

		if( refs is { Length: > 0 } )
		{
			string[] allPaths = [ $@"C:\KitBot\{selfSavedName ?? fileName}", .. refs.Select( r => $@"C:\KitBot\{r}" ) ];
			byte[] contentMgrBytes = Encoding.Unicode.GetBytes( string.Join( "\0", allPaths ) + "\0" );
			chunks.Add( SwStreamStoreChunkTests.Chunk( "SwDocContentMgr/SwDocContentMgrInfo", contentMgrBytes ) );
			string[] treeItems = treeAllFiles ?? [ fileName, .. refs ];
			string treeXml = "<COMPINSTANCETREE>"
				+ string.Join( "", treeItems.Select( f => $"<swFile swPath=\"C:\\KitBot\\{f}\" />" ) )
				+ "</COMPINSTANCETREE>";
			chunks.Add( SwStreamStoreChunkTests.Chunk( "swXmlContents/COMPINSTANCETREE", Encoding.UTF8.GetBytes( treeXml ) ) );
		}

		File.WriteAllBytes( Path.Combine( dir, fileName ), SwStreamStoreChunkTests.Container( [ .. chunks ] ) );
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
		var file = _reader.GetProperties( SwSamples.Old( "old.SLDPRT" ) )!
			.Where( p => p.Item1 == "" )
			.ToDictionary( p => p.Item2, p => p );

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
		var newAsmDeps = _reader.GetDependencies( SwSamples.Old( "new.SLDASM" ) )!.Select( d => d[ 0 ] ).Order();
		Assert.Equal( [ "new.SLDPRT", "old.SLDASM" ], newAsmDeps );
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
	private const string Shaft = "am-4722 am-4722_pin am-4722_mag ToughBox S AM14U Length Hex Output Shaft_Inboard Pin  _1__1.SLDASM";
	private const string TopAssembly = "0_Kitbot2026withBumpers.SLDASM";
	private readonly SwFileReader _reader = new();

	[KitBotFact]
	public void Samples_AreModernContainers()
		=> Assert.Equal( SwStreamStore.ContainerFormat.Modern, SwStreamStore.Open( SwSamples.KitBot( Shaft ) ).Format );

	[KitBotFact]
	public void References_AreTheDirectComponents_WithoutTheDocumentItself()
	{
		var deps = _reader.GetDependencies( SwSamples.KitBot( Shaft ) )!;
		string[] expected = [ "250x1000_dowel_1.SLDPRT", "am-4722 ToughBox S AM14U Length Hex Output Shaft_1.SLDPRT" ];
		Assert.Equal( expected, deps.Select( d => d[ 0 ] ).Order() );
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
		var file = _reader.GetProperties( SwSamples.KitBot( TopAssembly ) )!
			.Where( p => p.Item1 == "" )
			.ToDictionary( p => p.Item2, p => p );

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
	internal static byte[] Chunk( string name, byte[] content, bool corrupt = false )
	{
		using MemoryStream deflated = new();
		using( DeflateStream deflater = new( deflated, CompressionLevel.Optimal, leaveOpen: true ) )
			deflater.Write( content );
		byte[] payload = deflated.ToArray();

		byte[] encodedName = [ .. Encoding.ASCII.GetBytes( name ).Select( b => (byte)( ( b >> 4 ) | ( b << 4 ) ) ) ];
		byte[] chunk = new byte[ 26 + encodedName.Length + payload.Length ];
		new byte[] { 0x14, 0x00, 0x06, 0x00, 0x08, 0x00 }.CopyTo( chunk, 0 );
		BinaryPrimitives.WriteUInt32LittleEndian( chunk.AsSpan( 6 ), 0x7F667FDF );
		BinaryPrimitives.WriteUInt32LittleEndian( chunk.AsSpan( 10 ), Crc32.HashToUInt32( content ) ^ ( corrupt ? 1u : 0u ) );
		BinaryPrimitives.WriteUInt32LittleEndian( chunk.AsSpan( 14 ), (uint)payload.Length );
		BinaryPrimitives.WriteUInt32LittleEndian( chunk.AsSpan( 18 ), (uint)content.Length );
		BinaryPrimitives.WriteUInt32LittleEndian( chunk.AsSpan( 22 ), (uint)encodedName.Length );
		encodedName.CopyTo( chunk, 26 );
		payload.CopyTo( chunk, 26 + encodedName.Length );
		return chunk;
	}

	internal static byte[] Container( params byte[][] chunks )
		=> [ 0x12, 0x34, 0x56, 0x78, 0x00, 0x00, 0x00, 0x04, .. chunks.SelectMany( c => c ) ];

	[Fact]
	public void DamagedCopies_AreSkipped_ForTheIntactOne()
	{
		byte[] stale = "stale copy, damaged"u8.ToArray();
		byte[] good = "<Properties>the real one</Properties>"u8.ToArray();
		var store = SwStreamStore.FromBytes( Container(
			Chunk( "docProps/custom.xml", stale, corrupt: true ),
			Chunk( "docProps/custom.xml", good ),
			Chunk( "PreviewPNG", [ 0x89, 0x50, 0x4E, 0x47 ] ) ) );

		Assert.Equal( SwStreamStore.ContainerFormat.Modern, store.Format );
		Assert.Equal( good, store.Get( "docProps/custom.xml" ) );
		Assert.Equal( [ 0x89, 0x50, 0x4E, 0x47 ], store.Get( "PreviewPNG" ) );
		Assert.Null( store.Get( "swXmlContents/COMPINSTANCETREE" ) );
	}

	[Fact]
	public void AStreamWithOnlyDamagedCopies_IsMissing()
	{
		byte[] damaged = Container( Chunk( "Header2", [ 1, 2, 3, 4, 5, 6, 7, 8 ], corrupt: true ) );
		Assert.Null( SwStreamStore.FromBytes( damaged ).Get( "Header2" ) );
	}

	[Fact]
	public void UnknownBytes_AreNotAContainer()
	{
		var format = SwStreamStore.FromBytes( "not a solidworks file at all"u8.ToArray() ).Format;
		Assert.Equal( SwStreamStore.ContainerFormat.Unknown, format );
	}
}

/// <summary>Saved preview images, read without SolidWorks.</summary>
public class SwPreviewTests
{
	private static readonly byte[] PngSignature = [ 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A ];

	private static void AssertHasPngPreview( string path )
	{
		byte[]? png = new SwFileReader().GetPreviewPng( path );
		Assert.NotNull( png );
		Assert.Equal( PngSignature, png![ ..8 ] );
	}

	[Fact]
	public void OldFiles_HaveAPngPreview()
	{
		AssertHasPngPreview( SwSamples.Old( "old.SLDPRT" ) );
		AssertHasPngPreview( SwSamples.Old( "old.SLDASM" ) );
	}

	[KitBotFact]
	public void ModernFiles_HaveAPngPreview()
		=> AssertHasPngPreview( SwSamples.KitBot( "0_Kitbot2026withBumpers.SLDASM" ) );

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
		OdooDefaults defaults = OdooDefaults.Instance;
		OdooLookupCache lookups = defaults.Lookups;
		try
		{
			defaults.Lookups = lookups with { RestrictTypes = false };
			HpEntry entry = new() { id = 1, windows_complete_name = @"root\Projects" };

			HpVersion part = OpCommitStaging.PrepareVersion( new HackFile( SwSamples.Old( "old.SLDPRT" ) ), entry, 1 )!;
			Assert.Equal( new SwFileReader().GetPreviewPng( SwSamples.Old( "old.SLDPRT" ) ), part.preview_image );

			HpVersion other = OpCommitStaging.PrepareVersion( new HackFile( SwSamples.Old( "asm.signature" ) ), entry, 1 )!;
			Assert.Null( other.preview_image );
		}
		finally
		{
			defaults.Lookups = lookups;
		}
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
		BinaryPrimitives.WriteUInt16LittleEndian( data.AsSpan( 0x1E ), 9 );
		BinaryPrimitives.WriteUInt16LittleEndian( data.AsSpan( 0x20 ), 6 );
		BinaryPrimitives.WriteUInt32LittleEndian( data.AsSpan( 0x2C ), fatSectors );
		BinaryPrimitives.WriteUInt32LittleEndian( data.AsSpan( 0x30 ), dirStart );
		BinaryPrimitives.WriteUInt32LittleEndian( data.AsSpan( 0x38 ), 4096 );
		BinaryPrimitives.WriteUInt32LittleEndian( data.AsSpan( 0x3C ), 0xFFFFFFFE );
		BinaryPrimitives.WriteUInt32LittleEndian( data.AsSpan( 0x44 ), difatStart );
		BinaryPrimitives.WriteUInt32LittleEndian( data.AsSpan( 0x48 ), difatSectors );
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
		BinaryPrimitives.WriteUInt32LittleEndian( data.AsSpan( 512 + 508 ), 0 );
		Assert.Throws<InvalidDataException>( () => SwStreamStore.FromBytes( data ) );
	}

	[Fact]
	public void SwStreamStore_OversizedStreamAndMiniSectorOverflow_ReturnNullWithoutThrowing()
	{
		byte[] data = InitOleHeader( sectorCount: 4, fatSectors: 1, dirStart: 1, difatStart: 0xFFFFFFFE, difatSectors: 0 );
		BinaryPrimitives.WriteUInt32LittleEndian( data.AsSpan( 0x4C ), 0 );
		BinaryPrimitives.WriteUInt32LittleEndian( data.AsSpan( 512 ), 0xFFFFFFFD );
		BinaryPrimitives.WriteUInt32LittleEndian( data.AsSpan( 516 ), 0xFFFFFFFE );
		BinaryPrimitives.WriteUInt32LittleEndian( data.AsSpan( 520 ), 0xFFFFFFFE );

		static void WriteDirEntry( Span<byte> entry, string name, byte type, uint left, uint right, uint child, uint start, uint size )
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
		string path = _dir.WriteBytes( "locked.SLDPRT",
			SwStreamStoreChunkTests.Container( SwStreamStoreChunkTests.Chunk( "docProps/custom.xml", "<Properties />"u8.ToArray() ) ) );

		using FileStream cadLock = new( path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete );
		var store = SwStreamStore.Open( path );
		Assert.Equal( SwStreamStore.ContainerFormat.Modern, store.Format );
		Assert.Equal( "<Properties />", store.GetText( "docProps/custom.xml" ) );
	}

	[Fact]
	public void SwFileReader_PreservesNonLatin1UnicodePaths()
	{
		const string unicodeRef = @"C:\Projects\Robot – 2026\Śruba_łódź_部品_деталь.SLDPRT";
		byte[] contentMgrBytes = Encoding.Unicode.GetBytes( $@"C:\Projects\Top.SLDASM\0{unicodeRef}\0".Replace( @"\0", "\0" ) );
		var store = SwStreamStore.FromBytes( SwStreamStoreChunkTests.Container(
			SwStreamStoreChunkTests.Chunk( "SwDocContentMgr/SwDocContentMgrInfo", contentMgrBytes ) ) );
		Assert.Equal( [ unicodeRef ], SwFileReader.GetReferences( store, "Top.SLDASM" ) );

		byte[] header2Bytes = [ 0x01, 0x00, 0x00, 0x00, .. Encoding.Unicode.GetBytes( unicodeRef + "\0" ) ];
		var oleLike = SwStreamStore.FromBytes( SwStreamStoreChunkTests.Container(
			SwStreamStoreChunkTests.Chunk( "Header2", header2Bytes ) ) );
		Assert.Equal( [ unicodeRef ], SwFileReader.GetReferences( oleLike, "Top.SLDASM" ) );
	}

	[Fact]
	public void ConfigHeaderReader_CStringOverflow_DoesNotThrowArgumentOutOfRange()
	{
		byte[] payload =
		[
			0xFF, 0xFF, 0x01, 0x00, 0x00, 0x00, 0x01, 0x00,
			0xFF, 0xFF, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00,
			0x00, 0x00, 0xFF, 0xFE, 0xFF, 0xFF, 0xFF, 0xFF,
			0x01, 0x00, 0x00, 0x40,
		];
		var store = SwStreamStore.FromBytes( SwStreamStoreChunkTests.Container(
			SwStreamStoreChunkTests.Chunk( "_MO_VERSION_13000/stub", [ 1 ] ),
			SwStreamStoreChunkTests.Chunk( "Contents/CMgrHdr2", payload ) ) );
		Assert.Empty( ConfigHeaderReader.ReadNames( store ) );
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
