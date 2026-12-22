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
	private readonly record struct StreamSource( SourceKind Kind, long Start, int Length, uint UncompressedOrSize, uint Crc );

	/// <summary>Files larger than this threshold are indexed and read on demand from disk instead of buffered whole in RAM.</summary>
	internal const long DefaultInMemoryThresholdBytes = 4 * 1024 * 1024;

	/// <summary>Maximum decoded bytes allowed for any single stream.</summary>
	internal const int DefaultMaxStreamDecodedBytes = 64 * 1024 * 1024;

	/// <summary>Maximum aggregate decoded bytes cached across all streams in a single store instance.</summary>
	internal const long DefaultMaxTotalDecodedBytes = 128L * 1024 * 1024;

	private const ulong RatioGraceBytes = 1024 * 1024;
	private const ulong MaxDeflateExpansionRatio = 1032UL;
	private const int MaxOleDepth = 64;

	internal static bool ExceedsDeflateRatio( ulong decoded, int compressedLength )
		=> compressedLength <= 0
			|| ( decoded > RatioGraceBytes && decoded > ( ulong )compressedLength * MaxDeflateExpansionRatio + 1024 );

	private readonly byte[]? _data;
	private readonly string? _filePath;
	private readonly long _length;
	private readonly long _maxTotalDecodedBytes;
	private readonly int _maxStreamDecodedBytes;
	private long _retainedStructuralBytes;
	private long _decodedBytes;
	// candidate locations per stream name, in file order (the modern format can hold stale copies)
	private readonly Dictionary<string, List<StreamSource>> _sources = new( StringComparer.Ordinal );
	private readonly Dictionary<string, byte[]?> _decoded = new( StringComparer.Ordinal );

	/// <summary>The detected container layout; <see cref="ContainerFormat.Unknown"/> means no streams were indexed.</summary>
	public ContainerFormat Format { get; }

	/// <summary>True when stream payloads are read on demand from disk rather than held as a full-file byte array in memory.</summary>
	internal bool IsFileBacked => this._data is null && this._filePath is not null;

	/// <summary>Total decoded bytes currently cached in this store.</summary>
	internal long DecodedBytes => this._decodedBytes;

	private SwStreamStore(
		byte[] data,
		long maxTotalDecodedBytes = DefaultMaxTotalDecodedBytes,
		int maxStreamDecodedBytes = DefaultMaxStreamDecodedBytes )
	{
		ArgumentOutOfRangeException.ThrowIfNegative( maxTotalDecodedBytes );
		ArgumentOutOfRangeException.ThrowIfNegative( maxStreamDecodedBytes );
		this._data = data;
		this._length = data.Length;
		this._maxTotalDecodedBytes = maxTotalDecodedBytes;
		this._maxStreamDecodedBytes = maxStreamDecodedBytes;
		this.Format = DetectFormat( data );
		if( this.Format == ContainerFormat.Ole ) {
			this.IndexOle( stream: null );
		} else if( this.Format == ContainerFormat.Modern ) {
			this.IndexModernFromMemory( data );
		}
	}

	private SwStreamStore(
		string filePath,
		FileStream stream,
		long maxTotalDecodedBytes = DefaultMaxTotalDecodedBytes,
		int maxStreamDecodedBytes = DefaultMaxStreamDecodedBytes )
	{
		ArgumentOutOfRangeException.ThrowIfNegative( maxTotalDecodedBytes );
		ArgumentOutOfRangeException.ThrowIfNegative( maxStreamDecodedBytes );
		this._filePath = filePath;
		this._length = stream.Length;
		this._maxTotalDecodedBytes = maxTotalDecodedBytes;
		this._maxStreamDecodedBytes = maxStreamDecodedBytes;
		byte[] probe = new byte[ (int)Math.Min( this._length, 64 ) ];
		int probeLen = ReadAtMost( stream, probe );
		this.Format = DetectFormat( probe.AsSpan( 0, probeLen ) );
		if( this.Format == ContainerFormat.Ole ) {
			this.IndexOle( stream );
		} else if( this.Format == ContainerFormat.Modern ) {
			this.IndexModernFromStream( stream );
		}
	}

	/// <summary>Indexes a SolidWorks file's streams for lazy decompression, streaming large files from disk without copying them whole into RAM.</summary>
	public static SwStreamStore Open( string path ) => Open( path, DefaultInMemoryThresholdBytes );

	internal static SwStreamStore Open(
		string path,
		long inMemoryThresholdBytes,
		long maxTotalDecodedBytes = DefaultMaxTotalDecodedBytes,
		int maxStreamDecodedBytes = DefaultMaxStreamDecodedBytes )
	{
		using FileStream stream = OpenReadStream( path );
		if( stream.CanSeek && stream.Length > inMemoryThresholdBytes ) {
			return new( path, stream, maxTotalDecodedBytes, maxStreamDecodedBytes );
		}
		if( stream.CanSeek && stream.Length > int.MaxValue ) {
			return new( path, stream, maxTotalDecodedBytes, maxStreamDecodedBytes );
		}
		using MemoryStream copy = new( stream.CanSeek ? (int)stream.Length : 0 );
		stream.CopyTo( copy );
		return new( copy.ToByteArrayZeroCopy(), maxTotalDecodedBytes, maxStreamDecodedBytes );
	}

	/// <summary>Indexes the streams of a SolidWorks file already in memory.</summary>
	public static SwStreamStore FromBytes( byte[] data ) => new( data );

	internal static SwStreamStore FromBytes(
		byte[] data,
		long maxTotalDecodedBytes,
		int maxStreamDecodedBytes = DefaultMaxStreamDecodedBytes )
	{
		return new( data, maxTotalDecodedBytes, maxStreamDecodedBytes );
	}

	/// <summary>Names of all indexed streams.</summary>
	public IEnumerable<string> Names => this._sources.Keys;

	/// <summary>Gets a stream's decompressed contents, caching the result on first read.</summary>
	public byte[]? Get( string name )
	{
		if( this._decoded.TryGetValue( name, out byte[]? cached ) ) {
			return cached;
		}
		long remainingBudget = Math.Max( 0L, this._maxTotalDecodedBytes - this._retainedStructuralBytes - this._decodedBytes );
		long maxStreamBytes = Math.Min( this._maxStreamDecodedBytes, remainingBudget );
		byte[]? result = null;
		if( this._sources.TryGetValue( name, out List<StreamSource>? candidates ) ) {
			// Modern SolidWorks files append updated copies later in the file, leaving stale/damaged
			// copies earlier; scan newest-to-oldest so intact streams resolve first without errors.
			for( int i = candidates.Count - 1; i >= 0; i-- ) {
				try {
					if( ( result = this.ReadSource( candidates[ i ], maxStreamBytes ) ) is not null ) {
						break;
					}
				} catch( Exception e ) when( e is InvalidDataException or ArgumentOutOfRangeException ) {
				}
			}
		}
		if( result is not null ) {
			if( result.Length > remainingBudget ) {
				result = null;
			} else {
				this._decodedBytes += result.Length;
			}
		}
		this._decoded[ name ] = result;
		return result;
	}

	/// <summary>Gets a stream's contents decoded as UTF-8 text.</summary>
	public string? GetText( string name ) => this.Get( name ) is { } bytes ? Encoding.UTF8.GetString( bytes ) : null;

	/// <summary>Identifies the container layout from the first bytes of a file.</summary>
	public static ContainerFormat DetectFormat( ReadOnlySpan<byte> data )
	{
		if( data.Length >= 8 && data[ ..8 ].SequenceEqual( OleSignature ) ) {
			return ContainerFormat.Ole;
		}
		// the first chunk marker sits within the first few dozen bytes (after the 8-byte file header)
		if( data.Length >= 8 && data[ ..Math.Min( data.Length, 64 ) ].IndexOf( ChunkMarker ) >= 0 ) {
			return ContainerFormat.Modern;
		}
		return ContainerFormat.Unknown;
	}

	private byte[]? ReadSource( StreamSource src, long maxOutputBytes ) => src.Kind switch {
		SourceKind.Modern => this.InflateChecked( src.Start, src.Length, src.UncompressedOrSize, src.Crc, maxOutputBytes ),
		SourceKind.OleRaw => src.UncompressedOrSize <= ( ulong )maxOutputBytes
			? this.ReadOleRaw( ( uint )src.Start, src.UncompressedOrSize )
			: null,
		SourceKind.OleZlb => src.UncompressedOrSize <= ( ulong )this._maxStreamDecodedBytes
			&& this.ReadOleRaw( ( uint )src.Start, src.UncompressedOrSize ) is { Length: > 24 } raw
			? InflateZlb( raw, maxOutputBytes )
			: null,
		_ => null,
	};

	private void Add( string name, StreamSource source )
	{
		if( !this._sources.TryGetValue( name, out List<StreamSource>? list ) )
			this._sources[ name ] = list = [];
		list.Add( source );
	}

	private static int ReadAtMost( Stream stream, Span<byte> destination )
	{
		int total = 0;
		while( total < destination.Length ) {
			int n = stream.Read( destination[ total.. ] );
			if( n <= 0 )
				break;
			total += n;
		}
		return total;
	}

	private static bool TryReadExactAt( Stream stream, long offset, Span<byte> destination )
	{
		if( offset < 0 || offset + destination.Length > stream.Length )
			return false;
		stream.Position = offset;
		return ReadAtMost( stream, destination ) == destination.Length;
	}

	private static FileStream OpenReadStream( string path )
		=> new( path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete );

	private byte[]? ReadFileRange( long offset, int length )
	{
		if( this._filePath is null || offset < 0 || length < 0 )
			return null;
		try {
			using FileStream stream = OpenReadStream( this._filePath );
			byte[] buffer = new byte[ length ];
			return TryReadExactAt( stream, offset, buffer ) ? buffer : null;
		} catch( Exception e ) when( e is IOException or UnauthorizedAccessException ) {
			return null;
		}
	}

	#region Modern container (2015+)

	private static ReadOnlySpan<byte> ChunkMarker => [ 0x14, 0x00, 0x06, 0x00, 0x08, 0x00 ];
	private const int ChunkHeaderSize = 26;
	private const int MaxNameSize = 512;

	private static bool TryParseModernHeader(
		ReadOnlySpan<byte> header, long marker, long totalLength,
		out uint crc, out uint compressed, out uint uncompressed, out uint nameSize, out long nameStart, out long payloadStart )
	{
		crc = U32( header, 10 );
		compressed = U32( header, 14 );
		uncompressed = U32( header, 18 );
		nameSize = U32( header, 22 );
		nameStart = marker + ChunkHeaderSize;
		payloadStart = nameStart + nameSize;
		return nameSize is > 0 and <= MaxNameSize
			&& compressed <= int.MaxValue
			&& payloadStart + compressed <= totalLength;
	}

	private void IndexModernFromMemory( byte[] backing )
	{
		if( backing.Length < 8 )
			return;
		// stream names are bit-rotated left by the key stored in byte 7 (4 in every file seen so far)
		int key = backing[ 7 ] & 7;
		ReadOnlySpan<byte> data = backing.AsSpan();
		int pos = 0;
		while( pos < data.Length ) {
			int found = data[ pos.. ].IndexOf( ChunkMarker );
			if( found < 0 )
				break;
			int marker = pos + found;
			pos = marker + ChunkMarker.Length;
			if( marker + ChunkHeaderSize > data.Length )
				break;

			if( !TryParseModernHeader(
				data.Slice( marker, ChunkHeaderSize ), marker, data.Length,
				out uint crc, out uint compressed, out uint uncompressed, out uint nameSize, out long nameStart, out long payloadStart ) ) {
				continue;
			}
			if( DecodeName( data.Slice( ( int )nameStart, ( int )nameSize ), key ) is not { } name )
				continue;

			this.Add( name, new StreamSource( SourceKind.Modern, payloadStart, ( int )compressed, uncompressed, crc ) );
			pos = ( int )( payloadStart + compressed );
		}
	}

	private void IndexModernFromStream( FileStream stream )
	{
		if( this._length < 8 )
			return;
		byte[] prefix = new byte[ 8 ];
		if( !TryReadExactAt( stream, 0, prefix ) )
			return;
		// stream names are bit-rotated left by the key stored in byte 7 (4 in every file seen so far)
		int key = prefix[ 7 ] & 7;

		const int ScanBufferSize = 65536;
		byte[] scanBuf = new byte[ ScanBufferSize ];
		byte[] metaBuf = new byte[ ChunkHeaderSize + MaxNameSize ];
		long bufFileStart = -1;
		int bufLen = 0;
		long pos = 0;

		while( pos < this._length ) {
			long marker = this.FindMarker( stream, pos, scanBuf, ref bufFileStart, ref bufLen );
			if( marker < 0 )
				break;
			pos = marker + ChunkMarker.Length;
			if( marker + ChunkHeaderSize > this._length )
				break;

			ReadOnlySpan<byte> header = ReadMetadataSlice( stream, marker, ChunkHeaderSize, scanBuf, bufFileStart, bufLen, metaBuf );
			if( header.Length < ChunkHeaderSize )
				break;

			if( !TryParseModernHeader(
				header, marker, this._length,
				out uint crc, out uint compressed, out uint uncompressed, out uint nameSize, out long nameStart, out long payloadStart ) ) {
				continue;
			}

			ReadOnlySpan<byte> nameBytes = ReadMetadataSlice( stream, nameStart, (int)nameSize, scanBuf, bufFileStart, bufLen, metaBuf );
			if( nameBytes.Length < ( int )nameSize )
				continue;
			if( DecodeName( nameBytes, key ) is not { } name )
				continue;

			this.Add( name, new StreamSource( SourceKind.Modern, payloadStart, ( int )compressed, uncompressed, crc ) );
			pos = payloadStart + compressed;
		}
	}

	private long FindMarker( FileStream stream, long fromPos, byte[] scanBuf, ref long bufFileStart, ref int bufLen )
	{
		while( fromPos < this._length ) {
			if( bufFileStart < 0 || fromPos < bufFileStart || fromPos + ChunkMarker.Length > bufFileStart + bufLen ) {
				stream.Position = fromPos;
				bufFileStart = fromPos;
				bufLen = ReadAtMost( stream, scanBuf );
				if( bufLen < ChunkMarker.Length )
					return -1;
			}

			int offsetInBuf = (int)( fromPos - bufFileStart );
			int found = scanBuf.AsSpan( offsetInBuf, bufLen - offsetInBuf ).IndexOf( ChunkMarker );
			if( found >= 0 )
				return fromPos + found;

			long bufEnd = bufFileStart + bufLen;
			if( bufEnd >= this._length || bufLen < scanBuf.Length )
				return -1;
			fromPos = bufEnd - ( ChunkMarker.Length - 1 );
		}
		return -1;
	}

	private static ReadOnlySpan<byte> ReadMetadataSlice(
		FileStream stream, long offset, int length, byte[] scanBuf, long bufFileStart, int bufLen, byte[] metaBuf )
	{
		if( bufFileStart >= 0 && offset >= bufFileStart && offset + length <= bufFileStart + bufLen )
			return scanBuf.AsSpan( ( int )( offset - bufFileStart ), length );
		return TryReadExactAt( stream, offset, metaBuf.AsSpan( 0, length ) )
			? metaBuf.AsSpan( 0, length )
			: [];
	}

	private static string? DecodeName( ReadOnlySpan<byte> encoded, int key )
	{
		Span<char> chars = stackalloc char[ encoded.Length ];
		for( int i = 0; i < encoded.Length; i++ ) {
			byte b = (byte)( ( encoded[ i ] << key ) | ( encoded[ i ] >> ( 8 - key ) ) );
			if( b is < 0x20 or >= 0x7F )
				return null;
			chars[ i ] = ( char )b;
		}
		return new string( chars );
	}

	private byte[]? InflateChecked( long start, int length, uint expectedSize, uint expectedCrc, long maxOutputBytes )
	{
		if( expectedSize > ( ulong )maxOutputBytes ) {
			return null;
		}
		if( expectedSize == 0 ) {
			return expectedCrc == 0 ? [] : null;
		}
		if( length <= 0 || length > this._maxStreamDecodedBytes || start < 0 || start + length > this._length ) {
			return null;
		}
		// DEFLATE max theoretical expansion ratio is ~1032:1
		if( ExceedsDeflateRatio( expectedSize, length ) ) {
			return null;
		}

		byte[] sourceBuffer;
		int sourceOffset;
		if( this._data is not null ) {
			sourceBuffer = this._data;
			sourceOffset = ( int )start;
		} else {
			byte[]? loaded = this.ReadFileRange( start, length );
			if( loaded is null )
				return null;
			sourceBuffer = loaded;
			sourceOffset = 0;
		}

		ReadOnlySpan<byte> payload = sourceBuffer.AsSpan( sourceOffset, length );
		if( ( uint )length == expectedSize && Crc32.HashToUInt32( payload ) == expectedCrc )
			return this._data is null ? sourceBuffer : payload.ToArray();
		if( !HasValidDeflateHeader( payload ) )
			return null;

		int expected = (int)expectedSize;
		using MemoryStream input = new( sourceBuffer, sourceOffset, length, writable: false );
		using DeflateStream inflater = new( input, CompressionMode.Decompress );
		using MemoryStream ms = new( (int)Math.Min( expected, Math.Max( (long)length * 4, 65536L ) ) );
		byte[] buf = new byte[ Math.Clamp( expected, 1, 65536 ) ];
		long total = 0;
		int chunk;
		while( ( chunk = inflater.Read( buf, 0, buf.Length ) ) > 0 ) {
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

	private static bool HasValidDeflateHeader( ReadOnlySpan<byte> payload )
	{
		if( payload.Length == 0 )
			return false;
		// RFC 1951: bits 1..2 encode BTYPE (00=stored, 01=fixed Huffman, 10=dynamic Huffman, 11=reserved/invalid)
		int btype = ( payload[ 0 ] >> 1 ) & 0x03;
		if( btype == 3 )
			return false;
		if( btype == 0 ) {
			if( payload.Length < 5 )
				return false;
			ushort len = U16( payload, 1 );
			ushort nlen = U16( payload, 3 );
			return ( ushort )~len == nlen && 5 + len <= payload.Length;
		}
		return true;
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

	private void IndexOle( FileStream? stream )
	{
		if( this._length < 512 )
			throw new InvalidDataException( "OLE file is shorter than its 512-byte header" );
		byte[]? headerBuf = this._data is null ? new byte[ 512 ] : null;
		ReadOnlySpan<byte> header = this.ReadSpanAt( 0, 512, stream, headerBuf, "OLE file header could not be read" );

		ushort sectorShift = U16( header, 0x1E );
		ushort miniShift = U16( header, 0x20 );
		if( sectorShift is < 7 or > 16 || miniShift is < 3 or > 16 || miniShift > sectorShift )
			throw new InvalidDataException( $"invalid OLE sector shift ({sectorShift}/{miniShift})" );
		this._sectorSize = 1 << sectorShift;
		this._miniSectorSize = 1 << miniShift;
		this._miniCutoff = U32( header, 0x38 );

		byte[]? sectorBuf = this._data is null ? new byte[ this._sectorSize ] : null;
		this.LoadFat( header, U32( header, 0x2C ), U32( header, 0x44 ), U32( header, 0x48 ), stream, sectorBuf );
		long structuralBytesUsed = 0;
		if( U32( header, 0x40 ) > 0 ) {
			this._miniFat = ReadUInt32Array( this.Chain( U32( header, 0x3C ), stream, sectorBuf, ref structuralBytesUsed ) );
		}

		List<DirEntry> entries = ParseDirectory( this.Chain( U32( header, 0x30 ), stream, sectorBuf, ref structuralBytesUsed ) );
		if( entries.Count == 0 ) {
			this._retainedStructuralBytes = ( long )this._miniFat.Length * sizeof( uint );
			return;
		}

		DirEntry root = entries[ 0 ];
		if( root.Start < EndOfChain ) {
			this._miniStream = this.Chain( root.Start, stream, sectorBuf, ref structuralBytesUsed, root.Size );
		}
		this._retainedStructuralBytes = ( long )this._miniFat.Length * sizeof( uint ) + this._miniStream.Length;

		// Walk the red-black tree of each storage iteratively to build "Storage/Stream" paths without recursion overflow.
		HashSet<uint> visited = [];
		Stack<(uint Index, string Prefix, int Depth)> stack = new();
		if( root.Child < ( uint )entries.Count ) {
			stack.Push( (root.Child, "", 0) );
		}
		while( stack.Count > 0 ) {
			(uint index, string prefix, int depth) = stack.Pop();
			if( depth > MaxOleDepth ) {
				throw new InvalidDataException( $"OLE storage nesting exceeds maximum depth ({MaxOleDepth})" );
			}
			if( index >= ( uint )entries.Count || !visited.Add( index ) ) {
				continue;
			}
			DirEntry entry = entries[ (int)index ];
			string path = prefix + entry.Name;
			if( entry.Right < ( uint )entries.Count ) {
				stack.Push( (entry.Right, prefix, depth) );
			}
			if( entry.Type == 1 && entry.Child < ( uint )entries.Count ) {
				stack.Push( (entry.Child, path + "/", depth + 1) );
			} else if( entry.Type == 2 ) {
				this.AddOleStream( path, entry );
			}
			if( entry.Left < ( uint )entries.Count ) {
				stack.Push( (entry.Left, prefix, depth) );
			}
		}
	}

	private void LoadFat( ReadOnlySpan<byte> header, uint fatSectors, uint difatStart, uint difatSectors, FileStream? stream, byte[]? sectorBuf )
	{
		// First 109 FAT sector numbers are in the header, the rest in DIFAT sectors
		List<uint> fatSectorIds = new( 109 );
		for( int i = 0; i < 109; i++ )
			fatSectorIds.Add( U32( header, 0x4C + i * 4 ) );

		uint difat = difatStart;
		HashSet<uint> visitedDifat = [];
		int perSector = this._sectorSize / 4;
		for( uint n = 0; n < difatSectors && difat < EndOfChain && ( uint )fatSectorIds.Count < fatSectors; n++ ) {
			if( !visitedDifat.Add( difat ) )
				throw new InvalidDataException( "cyclic DIFAT chain in OLE header" );
			ReadOnlySpan<byte> sector = this.Sector( difat, stream, sectorBuf );
			for( int i = 0; i < perSector - 1 && ( uint )fatSectorIds.Count < fatSectors; i++ )
				fatSectorIds.Add( U32( sector, i * 4 ) );
			difat = U32( sector, ( perSector - 1 ) * 4 );
		}

		int fatCount = (int)Math.Min( fatSectors, (uint)fatSectorIds.Count );
		if( ( long )fatCount * perSector > int.MaxValue / 4 || fatCount > ( this._length / this._sectorSize ) + 109 )
			throw new InvalidDataException( "OLE FAT table exceeds file bounds" );
		this._fat = new uint[ fatCount * perSector ];
		int fatIdx = 0;
		for( int f = 0; f < fatCount; f++ ) {
			ReadOnlySpan<byte> sector = this.Sector( fatSectorIds[ f ], stream, sectorBuf );
			for( int i = 0; i + 4 <= sector.Length; i += 4 )
				this._fat[ fatIdx++ ] = U32( sector, i );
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
		for( int off = 0; off + 128 <= directory.Length; off += 128 ) {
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
		this.Add(
			isZlb ? path[ ..^zlb.Length ] : path,
			new StreamSource( isZlb ? SourceKind.OleZlb : SourceKind.OleRaw, entry.Start, 0, entry.Size, 0 ) );
	}

	private byte[]? ReadOleRaw( uint start, uint size )
	{
		if( size < this._miniCutoff )
			return ReadChainExact( this._miniStream, this._miniFat, this._miniSectorSize, sectorBase: 0, start, size, requireFullSector: false );
		if( this._data is not null )
			return ReadChainExact( this._data, this._fat, this._sectorSize, sectorBase: 1, start, size, requireFullSector: true );
		return this.ReadChainExactFromFile( start, size );
	}

	internal static int ComputeZlbInitialCapacity( uint hinted, int rawLength, long maxOutputBytes = DefaultMaxStreamDecodedBytes )
	{
		if( maxOutputBytes <= 0 ) {
			return 0;
		}
		long boundedHintCap = Math.Min( maxOutputBytes, Math.Max( (long)rawLength * 4, 65536L ) );
		if( hinted > 0 ) {
			return ( int )Math.Min( hinted, boundedHintCap );
		}
		return ( int )Math.Min( maxOutputBytes, Math.Min( ( long )rawLength * 2, 65536L ) );
	}

	internal static byte[]? InflateZlb( byte[] raw, long maxOutputBytes )
	{
		// 24-byte header (uncompressed size at 16, compressed size at 20), then an RFC 1950 zlib stream
		if( raw.Length < 26 || maxOutputBytes < 0 ) {
			return null;
		}
		int compressedLength = raw.Length - 24;
		if( compressedLength <= 0 ) {
			return null;
		}
		byte cmf = raw[ 24 ];
		byte flg = raw[ 25 ];
		if( ( cmf & 0x0F ) != 8 || ( cmf >> 4 ) > 7 || ( ( ( cmf << 8 ) | flg ) % 31 ) != 0 ) {
			return null;
		}
		uint hinted = U32( raw, 16 );
		int capacity = ComputeZlbInitialCapacity( hinted, raw.Length, maxOutputBytes );
		using MemoryStream input = new( raw, 24, compressedLength, writable: false );
		using ZLibStream inflater = new( input, CompressionMode.Decompress );
		using MemoryStream output = new( capacity );
		byte[] buffer = new byte[ 65536 ];
		long total = 0;
		int read;
		while( ( read = inflater.Read( buffer, 0, buffer.Length ) ) > 0 ) {
			total += read;
			if( total > maxOutputBytes || ExceedsDeflateRatio( ( ulong )total, compressedLength ) ) {
				return null;
			}
			output.Write( buffer, 0, read );
		}
		return output.ToByteArrayZeroCopy();
	}

	private ReadOnlySpan<byte> Sector( uint id, FileStream? stream, byte[]? sectorBuf )
	{
		long offset = ( (long)id + 1 ) * this._sectorSize;
		if( offset + this._sectorSize > this._length )
			throw new InvalidDataException( $"sector {id} is past the end of the file" );
		return this.ReadSpanAt( offset, this._sectorSize, stream, sectorBuf, $"sector {id} could not be read from file" );
	}

	private ReadOnlySpan<byte> ReadSpanAt( long offset, int length, FileStream? stream, byte[]? scratch, string errorMessage )
	{
		if( this._data is not null )
			return this._data.AsSpan( ( int )offset, length );
		if( stream is null || scratch is null || !TryReadExactAt( stream, offset, scratch.AsSpan( 0, length ) ) )
			throw new InvalidDataException( errorMessage );
		return scratch.AsSpan( 0, length );
	}

	private byte[] Chain( uint start, FileStream? stream, byte[]? sectorBuf, ref long structuralBytesUsed, long maxBytes = -1 )
	{
		long remainingTotal = Math.Max( 0L, this._maxTotalDecodedBytes - structuralBytesUsed );
		long allowedBytes = Math.Min( this._maxStreamDecodedBytes, remainingTotal );
		long targetLimit = maxBytes >= 0 ? Math.Min( maxBytes, this._length ) : this._length;
		long boundedMax = Math.Min( targetLimit, allowedBytes );
		int initialCapacity = maxBytes > 0
			? (int)Math.Min( boundedMax, 16 * 1024 * 1024 )
			: (int)Math.Min( Math.Min( this._sectorSize * 4L, boundedMax ), Math.Max( this._length, 0 ) );
		using MemoryStream output = new( initialCapacity );
		uint sector = start;
		HashSet<uint> visited = [];
		for( int guard = 0; sector < EndOfChain && guard <= this._fat.Length; guard++ ) {
			if( !visited.Add( sector ) ) {
				throw new InvalidDataException( "cyclic FAT chain in OLE file" );
			}
			long targetRemaining = targetLimit - output.Length;
			if( targetRemaining <= 0 ) {
				break;
			}
			ReadOnlySpan<byte> bytes = this.Sector( sector, stream, sectorBuf );
			int take = (int)Math.Min( bytes.Length, targetRemaining );
			if( output.Length + take > allowedBytes ) {
				throw new InvalidDataException( "OLE structural stream exceeds decoded byte budget" );
			}
			output.Write( take == bytes.Length ? bytes : bytes[ ..take ] );
			sector = sector < this._fat.Length ? this._fat[ sector ] : EndOfChain;
		}
		structuralBytesUsed += output.Length;
		return output.ToByteArrayZeroCopy();
	}

	private byte[]? ReadChainExactFromFile( uint start, uint size )
	{
		if( this._filePath is null || size > ( ulong )this._length || size > int.MaxValue )
			return null;
		int total = (int)size;
		try {
			using FileStream stream = OpenReadStream( this._filePath );
			if( size > ( ulong )stream.Length )
				return null;
			byte[] output = new byte[ total ];
			int written = 0;
			uint sector = start;
			HashSet<uint> visited = [];
			for( int guard = 0; sector < EndOfChain && written < total && guard <= this._fat.Length; guard++ ) {
				if( !visited.Add( sector ) )
					return null;
				long offset = ( (long)sector + 1 ) * this._sectorSize;
				int take = Math.Min( this._sectorSize, total - written );
				if( offset < 0 || offset + this._sectorSize > stream.Length )
					return null;
				if( !TryReadExactAt( stream, offset, output.AsSpan( written, take ) ) )
					return null;
				written += take;
				sector = sector < this._fat.Length ? this._fat[ sector ] : EndOfChain;
			}
			return written == total ? output : null;
		} catch( Exception e ) when( e is IOException or UnauthorizedAccessException ) {
			return null;
		}
	}

	private static byte[]? ReadChainExact(
		byte[] backing, uint[] fat, int sectorSize, int sectorBase, uint start, uint size, bool requireFullSector )
	{
		if( size > ( uint )backing.Length )
			return null;
		int total = (int)size;
		byte[] output = new byte[ total ];
		int written = 0;
		uint sector = start;
		HashSet<uint> visited = [];
		for( int guard = 0; sector < EndOfChain && written < total && guard <= fat.Length; guard++ ) {
			if( !visited.Add( sector ) )
				return null;
			long offset = ( (long)sector + sectorBase ) * sectorSize;
			int take = Math.Min( sectorSize, total - written );
			int needed = requireFullSector ? sectorSize : take;
			if( offset < 0 || offset + needed > backing.Length )
				return null;
			backing.AsSpan( ( int )offset, take ).CopyTo( output.AsSpan( written ) );
			written += take;
			sector = sector < fat.Length ? fat[ sector ] : EndOfChain;
		}
		return written == total ? output : null;
	}

	private readonly record struct DirEntry( string Name, byte Type, uint Left, uint Right, uint Child, uint Start, uint Size );

	#endregion
}