using System.Buffers.Binary;
using System.IO.Compression;
using System.IO.Hashing;
using System.Text;

using HackPDM.Core.Pdm;

namespace HackPDM.Core.SolidWorks.Format;

/// <summary>Reads named streams from OLE (pre-2015) and chunked (2015+) SolidWorks files, decompressing on first use.</summary>
public sealed class SwStreamStore
{
	/// <summary>The container layout of a SolidWorks file.</summary>
	public enum ContainerFormat { Unknown, Ole, Modern }

	private enum SourceKind : byte { Modern, OleRaw, OleZlb }
	private readonly record struct StreamSource( SourceKind Kind, uint Start, int Length, uint UncompressedOrSize, uint Crc );

	private readonly byte[] _data;
	// candidate locations per stream name, in file order (the modern format can hold stale copies)
	private readonly Dictionary<string, List<StreamSource>> _sources = new( StringComparer.Ordinal );
	private readonly Dictionary<string, byte[]?> _decoded = new( StringComparer.Ordinal );

	/// <summary>The detected container layout; <see cref="ContainerFormat.Unknown"/> means no streams were indexed.</summary>
	public ContainerFormat Format { get; }

	private SwStreamStore( byte[] data )
	{
		_data = data;
		Format = DetectFormat( data );
		if( Format == ContainerFormat.Ole )
			IndexOle();
		else if( Format == ContainerFormat.Modern )
			IndexModern();
	}

	/// <summary>Reads a file into memory and indexes its streams for lazy decompression.</summary>
	public static SwStreamStore Open( string path )
	{
		using FileStream stream = new( path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete );
		if( stream.CanSeek && stream.Length > int.MaxValue )
			throw new InvalidDataException( $"SolidWorks file exceeds maximum in-memory size: {path}" );
		using MemoryStream copy = new( stream.CanSeek ? (int)stream.Length : 0 );
		stream.CopyTo( copy );
		return new( copy.ToByteArrayZeroCopy() );
	}

	/// <summary>Indexes the streams of a SolidWorks file already in memory.</summary>
	public static SwStreamStore FromBytes( byte[] data ) => new( data );

	/// <summary>Names of all indexed streams.</summary>
	public IEnumerable<string> Names => _sources.Keys;

	/// <summary>Gets a stream's decompressed contents, caching the result on first read.</summary>
	public byte[]? Get( string name )
	{
		if( _decoded.TryGetValue( name, out byte[]? cached ) )
			return cached;
		byte[]? result = null;
		if( _sources.TryGetValue( name, out List<StreamSource>? candidates ) )
		{
			for( int i = 0; i < candidates.Count; i++ )
			{
				try
				{
					if( ( result = ReadSource( candidates[ i ] ) ) is not null )
						break;
				}
				catch( Exception e ) when( e is InvalidDataException or ArgumentOutOfRangeException )
				{
				}
			}
		}
		_decoded[ name ] = result;
		return result;
	}

	/// <summary>Gets a stream's contents decoded as UTF-8 text.</summary>
	public string? GetText( string name ) => Get( name ) is { } bytes ? Encoding.UTF8.GetString( bytes ) : null;

	/// <summary>Identifies the container layout from the first bytes of a file.</summary>
	public static ContainerFormat DetectFormat( ReadOnlySpan<byte> data )
	{
		if( data.Length >= 8 && data[ ..8 ].SequenceEqual( OleSignature ) )
			return ContainerFormat.Ole;
		// the first chunk marker sits within the first few dozen bytes
		if( data[ ..Math.Min( data.Length, 64 ) ].IndexOf( ChunkMarker ) >= 0 )
			return ContainerFormat.Modern;
		return ContainerFormat.Unknown;
	}

	private byte[]? ReadSource( StreamSource src ) => src.Kind switch
	{
		SourceKind.Modern => InflateChecked( (int)src.Start, src.Length, src.UncompressedOrSize, src.Crc ),
		SourceKind.OleRaw => ReadOleRaw( src.Start, src.UncompressedOrSize ),
		SourceKind.OleZlb => ReadOleRaw( src.Start, src.UncompressedOrSize ) is { Length: > 24 } raw ? InflateZlb( raw ) : null,
		_ => null,
	};

	private void Add( string name, StreamSource source )
	{
		if( !_sources.TryGetValue( name, out List<StreamSource>? list ) )
			_sources[ name ] = list = [];
		list.Add( source );
	}

	#region Modern container (2015+)

	private static ReadOnlySpan<byte> ChunkMarker => [ 0x14, 0x00, 0x06, 0x00, 0x08, 0x00 ];
	private const int ChunkHeaderSize = 26;
	private const int MaxNameSize = 512;

	private void IndexModern()
	{
		if( _data.Length < 8 )
			return;
		// stream names are bit-rotated left by the key stored in byte 7 (4 in every file seen so far)
		int key = _data[ 7 ] & 7;
		ReadOnlySpan<byte> data = _data.AsSpan();
		int pos = 0;
		while( pos < data.Length )
		{
			int found = data[ pos.. ].IndexOf( ChunkMarker );
			if( found < 0 )
				break;
			int marker = pos + found;
			pos = marker + ChunkMarker.Length;
			if( marker + ChunkHeaderSize > data.Length )
				break;

			uint crc = U32( data, marker + 10 );
			uint compressed = U32( data, marker + 14 );
			uint uncompressed = U32( data, marker + 18 );
			uint nameSize = U32( data, marker + 22 );
			if( nameSize is 0 or > MaxNameSize )
				continue;
			long nameStart = marker + ChunkHeaderSize;
			long payloadStart = nameStart + nameSize;
			if( payloadStart + compressed > data.Length )
				continue;
			if( DecodeName( data.Slice( (int)nameStart, (int)nameSize ), key ) is not { } name )
				continue;

			Add( name, new StreamSource( SourceKind.Modern, (uint)payloadStart, (int)compressed, uncompressed, crc ) );
			pos = (int)( payloadStart + compressed );
		}
	}

	private static string? DecodeName( ReadOnlySpan<byte> encoded, int key )
	{
		Span<char> chars = stackalloc char[ encoded.Length ];
		for( int i = 0; i < encoded.Length; i++ )
		{
			byte b = (byte)( ( encoded[ i ] << key ) | ( encoded[ i ] >> ( 8 - key ) ) );
			if( b is < 0x20 or >= 0x7F )
				return null;
			chars[ i ] = (char)b;
		}
		return new string( chars );
	}

	private byte[]? InflateChecked( int start, int length, uint expectedSize, uint expectedCrc )
	{
		if( expectedSize > 512 * 1024 * 1024 )
			return null;
		// DEFLATE max theoretical expansion ratio is ~1032:1
		if( expectedSize > 1024 * 1024 && (ulong)expectedSize > (ulong)Math.Max( length, 1 ) * 1032 + 1024 )
			return null;

		int expected = (int)expectedSize;
		using MemoryStream input = new( _data, start, length, writable: false );
		using DeflateStream inflater = new( input, CompressionMode.Decompress );
		using MemoryStream ms = new( Math.Min( expected, Math.Max( length * 4, 65536 ) ) );
		byte[] buf = new byte[ Math.Clamp( expected, 1, 65536 ) ];
		long total = 0;
		int chunk;
		while( ( chunk = inflater.Read( buf, 0, buf.Length ) ) > 0 )
		{
			total += chunk;
			if( total > expected )
				return null;
			ms.Write( buf, 0, chunk );
		}
		if( total != expected )
			return null;
		byte[] result = ms.ToByteArrayZeroCopy();
		return Crc32.HashToUInt32( result ) == expectedCrc ? result : null;
	}

	#endregion

	#region OLE compound file (2014 and earlier)

	private static ReadOnlySpan<byte> OleSignature => [ 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 ];
	private const uint EndOfChain = 0xFFFFFFFE;

	private int _sectorSize, _miniSectorSize;
	private uint _miniCutoff;
	private uint[] _fat = [], _miniFat = [];
	private byte[] _miniStream = [];

	internal static ushort U16( ReadOnlySpan<byte> span, int offset = 0 )
		=> BinaryPrimitives.ReadUInt16LittleEndian( span[ offset.. ] );

	internal static uint U32( ReadOnlySpan<byte> span, int offset = 0 )
		=> BinaryPrimitives.ReadUInt32LittleEndian( span[ offset.. ] );

	private void IndexOle()
	{
		if( _data.Length < 512 )
			throw new InvalidDataException( "OLE file is shorter than its 512-byte header" );
		ReadOnlySpan<byte> header = _data.AsSpan( 0, 512 );
		ushort sectorShift = U16( header, 0x1E );
		ushort miniShift = U16( header, 0x20 );
		if( sectorShift is < 7 or > 16 || miniShift is < 3 or > 16 || miniShift > sectorShift )
			throw new InvalidDataException( $"invalid OLE sector shift ({sectorShift}/{miniShift})" );
		_sectorSize = 1 << sectorShift;
		_miniSectorSize = 1 << miniShift;
		_miniCutoff = U32( header, 0x38 );

		LoadFat( header, U32( header, 0x2C ), U32( header, 0x44 ), U32( header, 0x48 ) );
		if( U32( header, 0x40 ) > 0 )
			_miniFat = ReadUInt32Array( Chain( U32( header, 0x3C ) ) );

		List<DirEntry> entries = ParseDirectory( Chain( U32( header, 0x30 ) ) );
		if( entries.Count == 0 )
			return;

		DirEntry root = entries[ 0 ];
		if( root.Start < EndOfChain )
			_miniStream = Chain( root.Start, root.Size );

		// Walk the red-black tree of each storage to build "Storage/Stream" paths
		HashSet<uint> visited = [];
		void Walk( uint index, string prefix )
		{
			if( index >= entries.Count || !visited.Add( index ) )
				return;
			DirEntry entry = entries[ (int)index ];
			Walk( entry.Left, prefix );
			string path = prefix + entry.Name;
			if( entry.Type == 1 )
				Walk( entry.Child, path + "/" );
			else if( entry.Type == 2 )
				AddOleStream( path, entry );
			Walk( entry.Right, prefix );
		}
		Walk( root.Child, "" );
	}

	private void LoadFat( ReadOnlySpan<byte> header, uint fatSectors, uint difatStart, uint difatSectors )
	{
		// First 109 FAT sector numbers are in the header, the rest in DIFAT sectors
		List<uint> fatSectorIds = new( 109 );
		for( int i = 0; i < 109; i++ )
			fatSectorIds.Add( U32( header, 0x4C + i * 4 ) );

		uint difat = difatStart;
		HashSet<uint> visitedDifat = [];
		int perSector = _sectorSize / 4;
		for( uint n = 0; n < difatSectors && difat < EndOfChain && (uint)fatSectorIds.Count < fatSectors; n++ )
		{
			if( !visitedDifat.Add( difat ) )
				throw new InvalidDataException( "cyclic DIFAT chain in OLE header" );
			ReadOnlySpan<byte> sector = Sector( difat );
			for( int i = 0; i < perSector - 1 && (uint)fatSectorIds.Count < fatSectors; i++ )
				fatSectorIds.Add( U32( sector, i * 4 ) );
			difat = U32( sector, ( perSector - 1 ) * 4 );
		}

		int fatCount = (int)Math.Min( fatSectors, (uint)fatSectorIds.Count );
		if( (long)fatCount * perSector > int.MaxValue / 4 || fatCount > ( _data.Length / _sectorSize ) + 109 )
			throw new InvalidDataException( "OLE FAT table exceeds file bounds" );
		_fat = new uint[ fatCount * perSector ];
		int fatIdx = 0;
		for( int f = 0; f < fatCount; f++ )
		{
			ReadOnlySpan<byte> sector = Sector( fatSectorIds[ f ] );
			for( int i = 0; i + 4 <= sector.Length; i += 4 )
				_fat[ fatIdx++ ] = U32( sector, i );
		}
	}

	private static uint[] ReadUInt32Array( ReadOnlySpan<byte> raw )
	{
		uint[] values = new uint[ raw.Length / 4 ];
		for( int i = 0; i < values.Length; i++ )
			values[ i ] = U32( raw, i * 4 );
		return values;
	}

	private static List<DirEntry> ParseDirectory( ReadOnlySpan<byte> directory )
	{
		List<DirEntry> entries = new( directory.Length / 128 );
		for( int off = 0; off + 128 <= directory.Length; off += 128 )
		{
			ReadOnlySpan<byte> e = directory.Slice( off, 128 );
			int nameLen = Math.Max( U16( e, 0x40 ) - 2, 0 );
			entries.Add( new DirEntry(
				Encoding.Unicode.GetString( e[ ..Math.Min( nameLen, 64 ) ] ),
				e[ 0x42 ],
				U32( e, 0x44 ),
				U32( e, 0x48 ),
				U32( e, 0x4C ),
				U32( e, 0x74 ),
				// version 3 files only use the low 32 bits of the size
				U32( e, 0x78 ) ) );
		}
		return entries;
	}

	private void AddOleStream( string path, DirEntry entry )
	{
		const string zlb = "__ZLB";
		bool isZlb = path.EndsWith( zlb, StringComparison.Ordinal );
		Add(
			isZlb ? path[ ..^zlb.Length ] : path,
			new StreamSource( isZlb ? SourceKind.OleZlb : SourceKind.OleRaw, entry.Start, 0, entry.Size, 0 ) );
	}

	private byte[]? ReadOleRaw( uint start, uint size )
		=> size < _miniCutoff
			? ReadChainExact( _miniStream, _miniFat, _miniSectorSize, sectorBase: 0, start, size, requireFullSector: false )
			: ReadChainExact( _data, _fat, _sectorSize, sectorBase: 1, start, size, requireFullSector: true );

	private static byte[] InflateZlb( byte[] raw )
	{
		// 24-byte header (uncompressed size at 16, compressed size at 20), then a zlib stream
		uint hinted = U32( raw, 16 );
		int capacity = hinted is > 0 and <= 64 * 1024 * 1024 ? (int)hinted : Math.Min( raw.Length * 2, 64 * 1024 );
		using MemoryStream input = new( raw, 24, raw.Length - 24, writable: false );
		using ZLibStream inflater = new( input, CompressionMode.Decompress );
		using MemoryStream output = new( capacity );
		inflater.CopyTo( output );
		return output.ToByteArrayZeroCopy();
	}

	private ReadOnlySpan<byte> Sector( uint id )
	{
		long offset = ( (long)id + 1 ) * _sectorSize;
		if( offset + _sectorSize > _data.Length )
			throw new InvalidDataException( $"sector {id} is past the end of the file" );
		return _data.AsSpan( (int)offset, _sectorSize );
	}

	private byte[] Chain( uint start, long maxBytes = -1 )
	{
		long boundedMax = maxBytes >= 0 ? Math.Min( maxBytes, _data.Length ) : _data.Length;
		int initialCapacity = maxBytes > 0
			? (int)Math.Min( boundedMax, 16 * 1024 * 1024 )
			: Math.Min( _sectorSize * 4, Math.Max( _data.Length, 0 ) );
		using MemoryStream output = new( initialCapacity );
		uint sector = start;
		HashSet<uint> visited = [];
		for( int guard = 0; sector < EndOfChain && guard <= _fat.Length; guard++ )
		{
			if( !visited.Add( sector ) )
				throw new InvalidDataException( "cyclic FAT chain in OLE file" );
			ReadOnlySpan<byte> bytes = Sector( sector );
			long remaining = boundedMax - output.Length;
			if( remaining <= 0 )
				break;
			output.Write( bytes.Length > remaining ? bytes[ ..(int)remaining ] : bytes );
			sector = sector < _fat.Length ? _fat[ sector ] : EndOfChain;
		}
		return output.ToByteArrayZeroCopy();
	}

	private static byte[]? ReadChainExact(
		byte[] backing, uint[] fat, int sectorSize, int sectorBase, uint start, uint size, bool requireFullSector )
	{
		if( size > (uint)backing.Length )
			return null;
		int total = (int)size;
		byte[] output = new byte[ total ];
		int written = 0;
		uint sector = start;
		HashSet<uint> visited = [];
		for( int guard = 0; sector < EndOfChain && written < total && guard <= fat.Length; guard++ )
		{
			if( !visited.Add( sector ) )
				return null;
			long offset = ( (long)sector + sectorBase ) * sectorSize;
			int take = Math.Min( sectorSize, total - written );
			int needed = requireFullSector ? sectorSize : take;
			if( offset < 0 || offset + needed > backing.Length )
				return null;
			backing.AsSpan( (int)offset, take ).CopyTo( output.AsSpan( written ) );
			written += take;
			sector = sector < fat.Length ? fat[ sector ] : EndOfChain;
		}
		return written == total ? output : null;
	}

	private readonly record struct DirEntry( string Name, byte Type, uint Left, uint Right, uint Child, uint Start, uint Size );

	#endregion
}
