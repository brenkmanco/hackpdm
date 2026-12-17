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
	internal const int DefaultMaxDecodedChars = 4 * 1024 * 1024;
	private const int MaxSections = 64;
	private const int MaxProperties = 65_536;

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
		return ReadUserDefined( stream, DefaultMaxDecodedChars );
	}

	internal static List<(string Name, ushort VarType, object? Value)> ReadUserDefined( byte[] stream, int maxDecodedChars )
	{
		ArgumentNullException.ThrowIfNull( stream );
		ArgumentOutOfRangeException.ThrowIfNegative( maxDecodedChars );

		List<(string, ushort, object?)> result = [];
		ReadOnlySpan<byte> data = stream.AsSpan();
		if( data.Length < 28 || SwStreamStore.U16( data ) != 0xFFFE ) {
			return result;
		}

		uint sections = Math.Min( SwStreamStore.U32( data, 24 ), MaxSections );
		int remainingChars = maxDecodedChars;
		for( int s = 0; s < sections && 28L + (long)s * 20 + 20 <= data.Length; s++ ) {
			int off = 28 + s * 20;
			if( new Guid( data.Slice( off, 16 ) ) != UserDefined ) {
				continue;
			}
			uint rawStart = SwStreamStore.U32( data, off + 16 );
			if( rawStart < (uint)data.Length ) {
				ReadSection( data, (int)rawStart, result, ref remainingChars );
				break;
			}
		}
		return result;
	}

	private static void ReadSection(
		ReadOnlySpan<byte> data,
		int start,
		List<(string, ushort, object?)> result,
		ref int remainingChars )
	{
		if( start < 0 || start + 8 > data.Length ) {
			return;
		}
		uint count = Math.Min( SwStreamStore.U32( data, start + 4 ), MaxProperties );
		Dictionary<uint, int> offsets = new( (int)Math.Min( count, 4096 ) );
		for( int i = 0; i < count && (long)start + 8 + (long)i * 8 + 8 <= data.Length; i++ ) {
			int entry = start + 8 + i * 8;
			long target = (long)start + SwStreamStore.U32( data, entry + 4 );
			if( target <= data.Length ) {
				offsets[ SwStreamStore.U32( data, entry ) ] = (int)target;
			}
		}

		int codePage = offsets.TryGetValue( PidCodePage, out int cpAt ) && cpAt + 6 <= data.Length
			? SwStreamStore.U16( data, cpAt + 4 )
			: 1252;
		Encoding encoding = EncodingFor( codePage );
		if( !offsets.TryGetValue( PidDictionary, out int dictAt ) ) {
			return;
		}

		List<(uint Pid, string Name)> dictEntries = ReadDictionary( data, dictAt, codePage, encoding, ref remainingChars, out bool budgetExceeded );
		result.EnsureCapacity( result.Count + dictEntries.Count );
		foreach( (uint pid, string name) in dictEntries ) {
			if( pid is PidDictionary or PidCodePage || !offsets.TryGetValue( pid, out int valueAt ) ) {
				continue;
			}
			(ushort type, object? value, bool valueBudgetExceeded) = ReadValue( data, valueAt, codePage, encoding, name, ref remainingChars );
			if( valueBudgetExceeded ) {
				budgetExceeded = true;
				break;
			}
			result.Add( ( name, type, value ) );
		}

		if( budgetExceeded ) {
			HackLogger.Warn( nameof( OlePropertySet ), "Truncated OLE property set after reaching decoded-character budget." );
		}
	}

	private static List<(uint Pid, string Name)> ReadDictionary(
		ReadOnlySpan<byte> data,
		int at,
		int codePage,
		Encoding encoding,
		ref int remainingChars,
		out bool budgetExceeded )
	{
		budgetExceeded = false;
		if( at + 4 > data.Length ) {
			return [];
		}
		uint count = Math.Min( SwStreamStore.U32( data, at ), MaxProperties );
		List<(uint, string)> names = new( (int)Math.Min( count, 4096 ) );
		HashSet<uint> seenPids = [];
		int pos = at + 4;
		for( int i = 0; i < count && pos + 8 <= data.Length; i++ ) {
			uint pid = SwStreamStore.U32( data, pos );
			uint rawLen = SwStreamStore.U32( data, pos + 4 );
			pos += 8;
			long bytes = codePage == 1200 ? (long)rawLen * 2 : rawLen;
			if( bytes > data.Length - pos ) {
				break;
			}

			int byteLen = (int)bytes;
			ReadOnlySpan<byte> rawName = data.Slice( pos, byteLen );
			pos += byteLen;
			if( codePage == 1200 ) {
				pos = ( pos + 3 ) & ~3; // Unicode entries are padded to 4 bytes
			}

			if( pid is PidDictionary or PidCodePage || !seenPids.Add( pid ) ) {
				continue;
			}

			if( !TryDecodeBoundedString( rawName, encoding, ref remainingChars, out string name ) ) {
				budgetExceeded = true;
				break;
			}
			names.Add( ( pid, name ) );
		}
		return names;
	}

	private static (ushort Type, object? Value, bool BudgetExceeded) ReadValue(
		ReadOnlySpan<byte> data,
		int at,
		int codePage,
		Encoding encoding,
		string propertyName,
		ref int remainingChars )
	{
		if( at + 4 > data.Length ) {
			return ( 0, null, false );
		}
		ushort type = SwStreamStore.U16( data, at );
		ReadOnlySpan<byte> v = data[ ( at + 4 ).. ];
		try {
			if( type is VarType.LpStr or VarType.BStr ) {
				return TryReadLengthPrefixedString( v, codePage == 1200, encoding, ref remainingChars, out string text )
					? ( type, text, false )
					: ( type, null, true );
			}
			if( type == VarType.LpWStr ) {
				return TryReadLengthPrefixedString( v, unicode: true, Encoding.Unicode, ref remainingChars, out string text )
					? ( type, text, false )
					: ( type, null, true );
			}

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
				_ => null,
			};
			return ( type, value, false );
		} catch( ArgumentException e ) {
			if( type is VarType.Date or VarType.FileTime ) {
				string kind = type == VarType.Date ? "VT_DATE" : "VT_FILETIME";
				HackLogger.Warn( nameof( OlePropertySet ), $"Dropped invalid OLE {kind} value for property '{propertyName}': {e.Message}" );
			}
			return ( type, null, false );
		}
	}

	private static bool TryReadLengthPrefixedString(
		ReadOnlySpan<byte> v,
		bool unicode,
		Encoding encoding,
		ref int remainingChars,
		out string decoded )
	{
		if( v.Length < 4 ) {
			throw new ArgumentOutOfRangeException( nameof( v ) );
		}
		uint count = SwStreamStore.U32( v );
		long bytes = unicode ? (long)count * 2 : count;
		if( bytes > v.Length - 4 ) {
			throw new ArgumentOutOfRangeException( nameof( v ) );
		}
		return TryDecodeBoundedString( v.Slice( 4, (int)bytes ), unicode ? Encoding.Unicode : encoding, ref remainingChars, out decoded );
	}

	private static bool TryDecodeBoundedString(
		ReadOnlySpan<byte> rawBytes,
		Encoding encoding,
		ref int remainingChars,
		out string decoded )
	{
		int minPossibleChars = rawBytes.Length / 4;
		if( minPossibleChars > remainingChars ) {
			decoded = string.Empty;
			return false;
		}
		int charCount = encoding.GetCharCount( rawBytes );
		if( charCount > remainingChars ) {
			decoded = string.Empty;
			return false;
		}
		remainingChars -= charCount;
		decoded = encoding.GetString( rawBytes ).TrimEnd( '\0' );
		return true;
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