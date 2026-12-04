using System.Buffers.Binary;
using System.IO.Compression;
using System.IO.Hashing;

namespace HackPDM.Core.Automation;

/// <summary>Minimal RGBA PNG encoder for off-UI-thread screenshot compression and unit tests.</summary>
public static class PngEncoder
{
	private static ReadOnlySpan<byte> PngSignature => [ 137, 80, 78, 71, 13, 10, 26, 10 ];

	/// <summary>Encodes premultiplied BGRA pixels (as <c>RenderTargetBitmap</c> returns them) into PNG bytes.</summary>
	public static byte[] FromBgra( byte[] bgra, int width, int height )
	{
		ArgumentNullException.ThrowIfNull( bgra );
		return FromBgra( bgra.AsSpan(), width, height );
	}

	/// <summary>Encodes premultiplied BGRA pixel spans into PNG bytes.</summary>
	public static byte[] FromBgra( ReadOnlySpan<byte> bgra, int width, int height )
	{
		ArgumentOutOfRangeException.ThrowIfNegativeOrZero( width );
		ArgumentOutOfRangeException.ThrowIfNegativeOrZero( height );

		long required = checked( (long)width * height * 4 );
		if( bgra.Length < required )
			throw new ArgumentException( $"{bgra.Length} bytes provided for {width}x{height} BGRA image (expected at least {required})", nameof( bgra ) );

		using MemoryStream raw = new();
		using( ZLibStream z = new( raw, CompressionLevel.Fastest, leaveOpen: true ) )
		{
			byte[] row = new byte[ checked( 1 + width * 4 ) ];
			for( int y = 0; y < height; y++ )
			{
				row[ 0 ] = 0; // filter: None
				int rowStart = y * width * 4;
				for( int x = 0; x < width; x++ )
				{
					int i = rowStart + x * 4;
					int o = 1 + x * 4;
					byte a = bgra[ i + 3 ];
					row[ o ] = Unpremultiply( bgra[ i + 2 ], a );
					row[ o + 1 ] = Unpremultiply( bgra[ i + 1 ], a );
					row[ o + 2 ] = Unpremultiply( bgra[ i ], a );
					row[ o + 3 ] = a;
				}
				z.Write( row );
			}
		}

		using MemoryStream png = new();
		png.Write( PngSignature );

		Span<byte> ihdr = stackalloc byte[ 13 ];
		BinaryPrimitives.WriteUInt32BigEndian( ihdr[ ..4 ], (uint)width );
		BinaryPrimitives.WriteUInt32BigEndian( ihdr[ 4..8 ], (uint)height );
		ihdr[ 8 ] = 8; // bit depth
		ihdr[ 9 ] = 6; // color type: RGBA
		ihdr[ 10 ] = 0; // compression
		ihdr[ 11 ] = 0; // filter
		ihdr[ 12 ] = 0; // interlace
		WriteChunk( png, "IHDR"u8, ihdr );

		byte[] compressed = raw.ToArray();
		WriteChunk( png, "IDAT"u8, compressed );
		WriteChunk( png, "IEND"u8, [] );
		return png.ToArray();
	}

	private static byte Unpremultiply( byte c, byte a )
		=> a is 0 or 255 ? c : (byte)Math.Min( 255, c * 255 / a );

	private static void WriteChunk( Stream stream, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data )
	{
		Span<byte> header = stackalloc byte[ 8 ];
		BinaryPrimitives.WriteUInt32BigEndian( header[ ..4 ], (uint)data.Length );
		type.CopyTo( header[ 4..8 ] );
		stream.Write( header );
		stream.Write( data );

		Crc32 crc = new();
		crc.Append( type );
		crc.Append( data );
		Span<byte> tail = stackalloc byte[ 4 ];
		BinaryPrimitives.WriteUInt32BigEndian( tail, crc.GetCurrentHashAsUInt32() );
		stream.Write( tail );
	}
}
