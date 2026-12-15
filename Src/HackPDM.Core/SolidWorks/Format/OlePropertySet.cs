using System.Buffers.Binary;
using System.Text;

using HackPDM.Core.Configuration;

namespace HackPDM.Core.SolidWorks.Format;

/// <summary>
/// Reads the user-defined section of an OLE property set (MS-OLEPS), as stored in pre-2015
/// SolidWorks files: "\u0005DocumentSummaryInformation" for file properties and
/// "Config-N-Properties" for each configuration's properties.
/// </summary>
public static class OlePropertySet
{
	/// <summary>FMTID_UserDefinedProperties {D5CDD505-2E9C-101B-9397-08002B2CF9AE}.</summary>
	private static readonly Guid UserDefined = new( "D5CDD505-2E9C-101B-9397-08002B2CF9AE" );

	private const uint PidDictionary = 0, PidCodePage = 1;

	static OlePropertySet()
	{
		Encoding.RegisterProvider( CodePagesEncodingProvider.Instance );
	}

	/// <summary>Reads the named properties of the user-defined section of an OLE property set stream.</summary>
	/// <param name="stream">The raw property set stream, e.g. "\u0005DocumentSummaryInformation" or "Config-N-Properties".</param>
	/// <returns>
	/// (name, VT type, value) for each named property, in dictionary order. The value is a short, int, uint, long, float,
	/// double, bool, UTC <see cref="DateTime"/> or string for the types in <see cref="VarType"/>, and null for other types or a
	/// truncated/invalid value. Empty when the stream isn't a property set or has no user-defined section.
	/// </returns>
	/// <remarks>Strings use the section's code page (including Windows ANSI code pages via <see cref="CodePagesEncodingProvider"/>), falling back to Latin-1 only for unrecognized code pages.</remarks>
	public static List<(string Name, ushort VarType, object? Value)> ReadUserDefined( byte[] stream )
	{
		List<(string, ushort, object?)> result = [];
		ReadOnlySpan<byte> data = stream.AsSpan();
		if( data.Length < 28 || SwStreamStore.U16( data ) != 0xFFFE )
			return result;

		uint sections = SwStreamStore.U32( data, 24 );
		for( int s = 0; s < sections && 28 + s * 20 + 20 <= data.Length; s++ )
		{
			int off = 28 + s * 20;
			if( new Guid( data.Slice( off, 16 ) ) != UserDefined )
				continue;
			uint rawStart = SwStreamStore.U32( data, off + 16 );
			if( rawStart < (uint)data.Length )
				ReadSection( data, (int)rawStart, result );
		}
		return result;
	}

	private static void ReadSection( ReadOnlySpan<byte> data, int start, List<(string, ushort, object?)> result )
	{
		if( start < 0 || start + 8 > data.Length )
			return;
		uint count = SwStreamStore.U32( data, start + 4 );
		Dictionary<uint, int> offsets = new( (int)Math.Min( count, 4096 ) );
		for( int i = 0; i < count && start + 8 + i * 8 + 8 <= data.Length; i++ )
		{
			int entry = start + 8 + i * 8;
			long target = (long)start + SwStreamStore.U32( data, entry + 4 );
			if( target <= data.Length )
				offsets[ SwStreamStore.U32( data, entry ) ] = (int)target;
		}

		int codePage = offsets.TryGetValue( PidCodePage, out int cpAt ) && cpAt + 6 <= data.Length
			? SwStreamStore.U16( data, cpAt + 4 )
			: 1252;
		Encoding encoding = EncodingFor( codePage );
		if( !offsets.TryGetValue( PidDictionary, out int dictAt ) )
			return;

		List<(uint Pid, string Name)> dictEntries = ReadDictionary( data, dictAt, codePage, encoding );
		result.EnsureCapacity( result.Count + dictEntries.Count );
		foreach( (uint pid, string name) in dictEntries )
		{
			if( pid is PidDictionary or PidCodePage || !offsets.TryGetValue( pid, out int valueAt ) )
				continue;
			(ushort type, object? value) = ReadValue( data, valueAt, codePage, encoding, name );
			result.Add( ( name, type, value ) );
		}
	}

	private static List<(uint Pid, string Name)> ReadDictionary( ReadOnlySpan<byte> data, int at, int codePage, Encoding encoding )
	{
		if( at + 4 > data.Length )
			return [];
		uint count = SwStreamStore.U32( data, at );
		List<(uint, string)> names = new( (int)Math.Min( count, 4096 ) );
		int pos = at + 4;
		for( int i = 0; i < count && pos + 8 <= data.Length; i++ )
		{
			uint pid = SwStreamStore.U32( data, pos );
			uint rawLen = SwStreamStore.U32( data, pos + 4 );
			pos += 8;
			long bytes = codePage == 1200 ? (long)rawLen * 2 : rawLen;
			if( bytes > data.Length - pos )
				break;
			names.Add( ( pid, encoding.GetString( data.Slice( pos, (int)bytes ) ).TrimEnd( '\0' ) ) );
			pos += (int)bytes;
			if( codePage == 1200 )
				pos = ( pos + 3 ) & ~3; // Unicode entries are padded to 4 bytes
		}
		return names;
	}

	private static (ushort Type, object? Value) ReadValue( ReadOnlySpan<byte> data, int at, int codePage, Encoding encoding, string propertyName )
	{
		if( at + 4 > data.Length )
			return ( 0, null );
		ushort type = SwStreamStore.U16( data, at );
		ReadOnlySpan<byte> v = data[ ( at + 4 ).. ];
		try {
			object? value = type switch {
				VarType.I1 => v.Length >= 1 ? (sbyte)v[ 0 ] : throw new ArgumentOutOfRangeException( nameof( v ) ),
				VarType.UI1 => v.Length >= 1 ? v[ 0 ] : throw new ArgumentOutOfRangeException( nameof( v ) ),
				VarType.I2 => BinaryPrimitives.ReadInt16LittleEndian( v ),
				VarType.UI2 => SwStreamStore.U16( v ),
				VarType.I4 or VarType.Int => BinaryPrimitives.ReadInt32LittleEndian( v ),
				VarType.UI4 or VarType.UInt => SwStreamStore.U32( v ),
				VarType.I8 => BinaryPrimitives.ReadInt64LittleEndian( v ),
				VarType.UI8 => BinaryPrimitives.ReadUInt64LittleEndian( v ),
				VarType.R4 => BinaryPrimitives.ReadSingleLittleEndian( v ),
				VarType.R8 => BinaryPrimitives.ReadDoubleLittleEndian( v ),
				VarType.Cy => BinaryPrimitives.ReadInt64LittleEndian( v ) / 10_000m,
				VarType.Bool => BinaryPrimitives.ReadInt16LittleEndian( v ) != 0,
				VarType.Date => DateTime.SpecifyKind( DateTime.FromOADate( BinaryPrimitives.ReadDoubleLittleEndian( v ) ), DateTimeKind.Utc ),
				VarType.FileTime => DateTime.FromFileTimeUtc( BinaryPrimitives.ReadInt64LittleEndian( v ) ),
				VarType.LpStr or VarType.BStr => ReadLengthPrefixedString( v, codePage == 1200, encoding ),
				VarType.LpWStr => ReadLengthPrefixedString( v, unicode: true, Encoding.Unicode ),
				_ => null,
			};
			return ( type, value );
		} catch( ArgumentException e ) {
			if( type is VarType.Date or VarType.FileTime ) {
				string kind = type == VarType.Date ? "VT_DATE" : "VT_FILETIME";
				HackLogger.Warn( nameof( OlePropertySet ), $"Dropped invalid OLE {kind} value for property '{propertyName}': {e.Message}" );
			}
			return ( type, null );
		}
	}

	private static string ReadLengthPrefixedString( ReadOnlySpan<byte> v, bool unicode, Encoding encoding )
	{
		uint count = SwStreamStore.U32( v );
		long bytes = unicode ? (long)count * 2 : count;
		if( bytes > v.Length - 4 )
			throw new ArgumentOutOfRangeException( nameof( v ) );
		return ( unicode ? Encoding.Unicode : encoding ).GetString( v.Slice( 4, (int)bytes ) ).TrimEnd( '\0' );
	}

	private static Encoding EncodingFor( int codePage )
	{
		try {
			return codePage switch {
				65001 => Encoding.UTF8,
				1200 => Encoding.Unicode,
				_ => Encoding.GetEncoding( codePage ),
			};
		} catch( Exception e ) when( e is ArgumentException or NotSupportedException ) {
			HackLogger.Warn( nameof( OlePropertySet ), $"Unsupported OLE property code page {codePage}; falling back to Latin-1: {e.Message}" );
			return Encoding.Latin1;
		}
	}

	/// <summary>The VARENUM codes property sets use (also the TypeID in the 2015+ XML).</summary>
	public static class VarType
	{
		public const ushort I2 = 2, I4 = 3, R4 = 4, R8 = 5, Cy = 6, Date = 7, BStr = 8, Bool = 11,
			I1 = 16, UI1 = 17, UI2 = 18, UI4 = 19, I8 = 20, UI8 = 21, Int = 22, UInt = 23,
			LpStr = 30, LpWStr = 31, FileTime = 64;
	}
}