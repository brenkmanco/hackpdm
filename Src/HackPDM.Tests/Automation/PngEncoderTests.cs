using System.Buffers.Binary;
using System.IO.Compression;
using System.IO.Hashing;
using System.Text;

using HackPDM.Core.Automation;

namespace HackPDM.Tests.Automation;

public class PngEncoderTests
{
	private static readonly byte[] PngMagic = [ 137, 80, 78, 71, 13, 10, 26, 10 ];

	[Fact]
	public void FromBgra_ProducesValidPngWithCrc32AndUnpremultipliedRgba()
	{
		// 2x2 premultiplied BGRA: blue, half-transparent green, transparent, red.
		byte[] bgra =
		[
			255, 0, 0, 255,   0, 128, 0, 128,
			0, 0, 0, 0,       0, 0, 255, 255,
		];

		byte[] png = PngEncoder.FromBgra( bgra, 2, 2 );
		Assert.True( png.Length > PngMagic.Length );
		Assert.Equal( PngMagic, png[ ..8 ] );

		List<(string Type, byte[] Data)> chunks = ParseAndVerifyChunks( png );
		Assert.Equal( [ "IHDR", "IDAT", "IEND" ], chunks.Select( c => c.Type ).ToArray() );

		byte[] ihdr = chunks[ 0 ].Data;
		Assert.Equal( 13, ihdr.Length );
		Assert.Equal( 2u, BinaryPrimitives.ReadUInt32BigEndian( ihdr.AsSpan( 0, 4 ) ) );
		Assert.Equal( 2u, BinaryPrimitives.ReadUInt32BigEndian( ihdr.AsSpan( 4, 4 ) ) );
		Assert.Equal( [ (byte)8, (byte)6, (byte)0, (byte)0, (byte)0 ], ihdr[ 8..13 ] );

		using MemoryStream idatStream = new( chunks[ 1 ].Data );
		using ZLibStream zlib = new( idatStream, CompressionMode.Decompress );
		using MemoryStream decompressed = new();
		zlib.CopyTo( decompressed );

		byte[] expected =
		[
			0,  0, 0, 255, 255,   0, 255, 0, 128,
			0,  0, 0, 0, 0,       255, 0, 0, 255,
		];
		Assert.Equal( expected, decompressed.ToArray() );
		Assert.Empty( chunks[ 2 ].Data );
	}

	[Fact]
	public void FromBgra_SpanOverloadMatchesArrayOverload()
	{
		byte[] bgra = [ 10, 20, 30, 255, 40, 50, 60, 255 ];
		Assert.Equal( PngEncoder.FromBgra( bgra, 2, 1 ), PngEncoder.FromBgra( bgra.AsSpan(), 2, 1 ) );
	}

	[Theory]
	[InlineData( -1, 1, 1, typeof( ArgumentNullException ) )]
	[InlineData( 4, 0, 1, typeof( ArgumentOutOfRangeException ) )]
	[InlineData( 4, 1, 0, typeof( ArgumentOutOfRangeException ) )]
	[InlineData( 4, -2, 1, typeof( ArgumentOutOfRangeException ) )]
	[InlineData( 4, 1, -3, typeof( ArgumentOutOfRangeException ) )]
	[InlineData( 15, 2, 2, typeof( ArgumentException ) )]
	[InlineData( 4, 600_000_000, 1, typeof( ArgumentException ) )]
	public void FromBgra_ValidatesInputs( int byteLength, int width, int height, Type expectedException )
	{
		byte[]? bgra = byteLength < 0 ? null : new byte[ byteLength ];
		Assert.Throws( expectedException, () => PngEncoder.FromBgra( bgra!, width, height ) );
	}

	private static List<(string Type, byte[] Data)> ParseAndVerifyChunks( byte[] png )
	{
		List<(string, byte[])> chunks = [];
		int offset = PngMagic.Length;
		while( offset < png.Length )
		{
			uint length = BinaryPrimitives.ReadUInt32BigEndian( png.AsSpan( offset, 4 ) );
			string type = Encoding.ASCII.GetString( png, offset + 4, 4 );
			byte[] data = png[ ( offset + 8 )..( offset + 8 + (int)length ) ];
			uint expectedCrc = BinaryPrimitives.ReadUInt32BigEndian( png.AsSpan( offset + 8 + (int)length, 4 ) );

			Crc32 crc = new();
			crc.Append( png.AsSpan( offset + 4, 4 + (int)length ) );
			Assert.Equal( expectedCrc, crc.GetCurrentHashAsUInt32() );

			chunks.Add( ( type, data ) );
			offset += 12 + (int)length;
		}
		Assert.Equal( png.Length, offset );
		return chunks;
	}
}
