using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

using HackPDM.Core.SolidWorks.Format;

namespace HackPDM.Core.SolidWorks;

/// <summary>
/// Reads SolidWorks references and custom properties straight from the file, on any OS, without
/// SolidWorks or its Document Manager. Works on 2014-and-earlier (OLE) and 2015+ (chunked) files.
/// </summary>
public sealed partial class SwFileReader : ISwDocumentReader
{
	private static SwStreamStore? OpenStore( string fileName, bool noInterrupt )
	{
		if( !SwDocumentTypes.IsSolidWorks( fileName ) )
			return null;
		try
		{
			SwStreamStore store = SwStreamStore.Open( fileName );
			if( store.Format == SwStreamStore.ContainerFormat.Unknown )
				throw new InvalidDataException( $"not a recognised SolidWorks file format: {fileName}" );
			return store;
		}
		catch( Exception e ) when( noInterrupt && e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentOutOfRangeException )
		{
			return null;
		}
	}

	#region References

	/// <summary>Lists the direct file references of a SolidWorks document (excluding virtual components and self).</summary>
	public List<string[]>? GetDependencies( string fileName, bool deep = false, bool noInterrupt = false )
	{
		if( OpenStore( fileName, noInterrupt ) is not { } store )
			return null;
		return [ .. GetReferences( store, Path.GetFileName( fileName ) ).Select( path => new[] { SwReferenceResolver.FileName( path ), path } ) ];
	}

	/// <summary>Extracts referenced document paths in stored order, skipping duplicates, virtual components, and self.</summary>
	public static List<string> GetReferences( SwStreamStore store, string? ownFileName = null )
	{
		List<string> paths = [];
		HashSet<string> seen = new( StringComparer.OrdinalIgnoreCase );
		bool IsSelf( string path ) => ownFileName is not null && SwReferenceResolver.FileName( path ).Equals( ownFileName, StringComparison.OrdinalIgnoreCase );
		void TryAddRef( string path )
		{
			if( !path.Contains( '^' ) && !IsSelf( path ) && seen.Add( path ) ) // "Part1^Assem1.sldprt" is a virtual component
				paths.Add( path );
		}

		if( store.Get( "SwDocContentMgr/SwDocContentMgrInfo" ) is { } contentMgr )
		{
			bool first = true;
			foreach( string path in Utf16Paths( contentMgr, allowNullDelimitedUnicode: true ) )
			{
				if( first )
				{
					first = false;
					seen.Add( path );
					continue;
				}
				TryAddRef( path );
			}
			return paths;
		}

		// Only decompress & parse COMPINSTANCETREE when SwDocContentMgrInfo is absent (pre-2015 or fallback)
		List<string>? tree = ParseXml( store.GetText( "swXmlContents/COMPINSTANCETREE" ) ) is { } treeDoc
			? [ .. TreePaths( treeDoc ) ]
			: null;
		if( store.Get( "Header2" ) is { } header )
		{
			HashSet<string>? inTree = tree is null ? null : new HashSet<string>( tree, StringComparer.OrdinalIgnoreCase );
			foreach( string path in Utf16Paths( header, allowNullDelimitedUnicode: false ) )
			{
				if( inTree is null || inTree.Contains( path ) )
					TryAddRef( path );
			}
		}
		else if( tree is not null )
		{
			foreach( string path in tree )
				TryAddRef( path );
		}
		return paths;
	}

	private const string Utf16CodeUnit = @"(?:[\x20-\x7E\xA0-\xFF]\x00|[\x00-\xFF][\x01-\xFD]|[\x00-\xFE]\xFE|[\x00-\xFD]\xFF)";
	private const string SwUtf16Ext = @"\.\x00[sS]\x00[lL]\x00[dD]\x00(?:[pP]\x00[rR]\x00[tT]|[aA]\x00[sS]\x00[mM]|[dD]\x00[rR]\x00[wW])\x00";
	private const string WindowsRootPrefix = @"(?:[A-Za-z]\x00:\x00[\\/]\x00|\\\x00\\\x00)";
	private const string MfcUnicodePrefix = @"(?<=\xFF\xFE\xFF[\x01-\xFE])";
	private const string AsciiUtf16Unit = @"[\x20-\x7E\xA0-\xFF]\x00";

	[GeneratedRegex(
		WindowsRootPrefix + Utf16CodeUnit + @"*?" + SwUtf16Ext +
		@"|" + MfcUnicodePrefix + Utf16CodeUnit + @"+?" + SwUtf16Ext +
		@"|" + AsciiUtf16Unit + @"+?" + SwUtf16Ext )]
	private static partial Regex Utf16PathPattern();

	[GeneratedRegex(
		WindowsRootPrefix + Utf16CodeUnit + @"*?" + SwUtf16Ext +
		@"|(?<=\x00\x00|\A)" + Utf16CodeUnit + @"+?" + SwUtf16Ext +
		@"|" + AsciiUtf16Unit + @"+?" + SwUtf16Ext )]
	private static partial Regex Utf16NullDelimitedPathPattern();

	private static IEnumerable<string> Utf16Paths( byte[] stream, bool allowNullDelimitedUnicode )
	{
		// match on the bytes as Latin-1 so each byte is one char; decode UTF-16 directly from stream
		string bytes = Encoding.Latin1.GetString( stream );
		Regex pattern = allowNullDelimitedUnicode ? Utf16NullDelimitedPathPattern() : Utf16PathPattern();
		foreach( Match m in pattern.Matches( bytes ) )
			yield return Encoding.Unicode.GetString( stream, m.Index, m.Length );
	}

	private static XDocument? ParseXml( string? xml )
	{
		if( xml is null )
			return null;
		try { return XDocument.Parse( xml ); }
		catch( System.Xml.XmlException ) { return null; }
	}

	private static IEnumerable<string> TreePaths( XDocument doc )
	{
		foreach( XElement file in doc.Descendants().Where( static e => e.Name.LocalName == "swFile" ) )
		{
			if( file.Attribute( "swPath" )?.Value is { Length: > 0 } path )
				yield return path;
		}
	}

	#endregion

	#region Preview

	private static ReadOnlySpan<byte> PngSignature => [ 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A ];

	/// <summary>Reads the preview image saved in a SolidWorks file.</summary>
	public byte[]? GetPreviewPng( string fileName )
		=> OpenStore( fileName, noInterrupt: true ) is { } store ? GetPreviewPng( store ) : null;

	/// <summary>Gets the "PreviewPNG" stream when it starts with the PNG signature.</summary>
	public static byte[]? GetPreviewPng( SwStreamStore store )
		=> store.Get( "PreviewPNG" ) is { } png && png.AsSpan().StartsWith( PngSignature ) ? png : null;

	#endregion
	#region Properties

	/// <summary>Reads file-level and per-configuration custom properties straight from the file.</summary>
	public List<Tuple<string, string, string, object>>? GetProperties( string fileName )
	{
		if( OpenStore( fileName, noInterrupt: false ) is not { } store )
			return null;
		List<SwProperty> props = ReadProperties( store );
		List<Tuple<string, string, string, object>> result = new( props.Count );
		for( int i = 0; i < props.Count; i++ )
		{
			SwProperty p = props[ i ];
			result.Add( Tuple.Create( p.Configuration, p.Name, p.Type, p.Value ) );
		}
		return result;
	}

	/// <summary>One custom property read from a SolidWorks file.</summary>
	/// <param name="Configuration">The configuration name, or "" for a file-level property.</param>
	/// <param name="Name">The property name.</param>
	/// <param name="Type">"text", "number", "date", "yesno", or "" when the type isn't recognised.</param>
	/// <param name="Value">The value: string, decimal, DateTime or bool to match <paramref name="Type"/>; the raw text or value otherwise.</param>
	public readonly record struct SwProperty( string Configuration, string Name, string Type, object Value );

	[GeneratedRegex( @"^docProps/Config-(\d+)-Properties\.xml$" )]
	private static partial Regex ConfigXmlStream();

	[GeneratedRegex( @"^Config-(\d+)-Properties$" )]
	private static partial Regex ConfigOleStream();

	/// <summary>Reads file-level custom properties followed by each configuration's in index order.</summary>
	public static List<SwProperty> ReadProperties( SwStreamStore store )
	{
		List<SwProperty> result = [];

		// file level: 2015+ XML, else the OLE user-defined property set
		if( store.GetText( "docProps/custom.xml" ) is { } customXml )
			result.AddRange( FromXml( customXml, "" ) );
		else if( store.Get( "\u0005DocumentSummaryInformation" ) is { } summary )
			result.AddRange( FromPropertySet( summary, "" ) );

		// configurations: "docProps/Config-N-Properties.xml" (2015+) or "Config-N-Properties" (OLE)
		SortedDictionary<int, (string Name, bool Xml)> configStreams = [];
		foreach( string name in store.Names )
		{
			if( ConfigXmlStream().Match( name ) is { Success: true } x && int.TryParse( x.Groups[ 1 ].Value, CultureInfo.InvariantCulture, out int xIdx ) )
				configStreams[ xIdx ] = ( name, true );
			else if( ConfigOleStream().Match( name ) is { Success: true } o && int.TryParse( o.Groups[ 1 ].Value, CultureInfo.InvariantCulture, out int oIdx ) )
				configStreams.TryAdd( oIdx, ( name, false ) );
		}
		if( configStreams.Count == 0 )
			return result;

		Dictionary<int, string> names = ConfigurationNames( store, configStreams.Keys );
		foreach( (int index, (string stream, bool xml)) in configStreams )
		{
			string config = names[ index ];
			if( xml )
			{
				if( store.GetText( stream ) is { } text )
					result.AddRange( FromXml( text, config ) );
			}
			else if( store.Get( stream ) is { } bytes )
			{
				result.AddRange( FromPropertySet( bytes, config ) );
			}
		}
		return result;
	}

	/// <summary>Maps configuration indexes (the N in "Config-N-...") to configuration names.</summary>
	public static Dictionary<int, string> ConfigurationNames( SwStreamStore store, IEnumerable<int> indexes )
	{
		Dictionary<int, string> names = ConfigHeaderReader.ReadNames( store );
		Dictionary<int, string> result = [];
		List<int> list = [ .. indexes ];
		foreach( int index in list )
		{
			if( names.TryGetValue( index, out string? name ) || ( name = CutListName( store, index ) ) is not null )
				result[ index ] = name;
		}
		if( list.Count == 1 && !result.ContainsKey( list[ 0 ] ) && ActiveConfiguration( store ) is { } active )
			result[ list[ 0 ] ] = active;
		foreach( int index in list )
			result.TryAdd( index, $"Config-{index}" );
		return result;
	}

	private static string? CutListName( SwStreamStore store, int index )
		=> ParseXml( store.GetText( $"docProps/Config-{index}-Cutlist-Properties.xml" ) )?.Descendants()
			.FirstOrDefault( static e => e.Name.LocalName == "Configuration" )?.Attribute( "Name" )?.Value is { Length: > 0 } n
			? n
			: null;

	private static string? ActiveConfiguration( SwStreamStore store )
		=> ParseXml( store.GetText( "docProps/ISolidWorksInformation.xml" ) )?.Descendants()
			.Where( static e => e.Name.LocalName == "property" && (string?)e.Attribute( "name" ) == "SW-Configuration Name" )
			.Select( static e => e.Elements().FirstOrDefault()?.Value )
			.FirstOrDefault( static v => !string.IsNullOrEmpty( v ) );

	private static IEnumerable<SwProperty> FromXml( string xml, string configuration )
	{
		if( ParseXml( xml ) is not { } doc )
			yield break;

		XElement? section = doc.Descendants().FirstOrDefault( static e => e.Name.LocalName == "propertySection" && (string?)e.Attribute( "name" ) == "UserDefinedProperties" );
		if( section is null )
			yield break;
		foreach( XElement property in section.Elements().Where( static e => e.Name.LocalName == "property" ) )
		{
			string name = (string?)property.Attribute( "name" ) ?? "";
			if( name.Length == 0 )
				continue;
			XElement? raw = property.Elements().FirstOrDefault( static e => e.Name.LocalName != "FPVals" );
			XElement? evaluated = property.Elements().FirstOrDefault( static e => e.Name.LocalName == "FPVals" )?.Elements().FirstOrDefault();
			XElement? value = evaluated ?? raw;
			if( value is null )
				continue;
			(string type, object converted) = Convert( value.Name.LocalName, value.Value );
			yield return new( configuration, name, type, converted );
		}
	}

	private static IEnumerable<SwProperty> FromPropertySet( byte[] stream, string configuration )
	{
		foreach( (string name, ushort varType, object? value) in OlePropertySet.ReadUserDefined( stream ) )
		{
			if( name.Length == 0 || value is null )
				continue;
			(string type, object converted) = varType switch
			{
				OlePropertySet.VarType.LpStr or OlePropertySet.VarType.LpWStr => ( "text", value ),
				OlePropertySet.VarType.Bool => ( "yesno", value ),
				OlePropertySet.VarType.Date or OlePropertySet.VarType.FileTime => ( "date", value ),
				OlePropertySet.VarType.I2 or OlePropertySet.VarType.I4 or OlePropertySet.VarType.Int
					or OlePropertySet.VarType.UI4 or OlePropertySet.VarType.UInt or OlePropertySet.VarType.I8
					or OlePropertySet.VarType.R4 or OlePropertySet.VarType.R8
					=> TryToDecimal( value, out decimal num ) ? ( "number", (object)num ) : ( "", value ),
				_ => ( "", value ),
			};
			yield return new( configuration, name, type, converted );
		}
	}

	private static bool TryToDecimal( object value, out decimal result )
	{
		if( value is double d && !double.IsFinite( d ) || value is float f && !float.IsFinite( f ) )
		{
			result = 0;
			return false;
		}
		try
		{
			result = System.Convert.ToDecimal( value, CultureInfo.InvariantCulture );
			return true;
		}
		catch( Exception e ) when( e is OverflowException or FormatException or InvalidCastException )
		{
			result = 0;
			return false;
		}
	}

	private static (string Type, object Value) Convert( string vt, string text )
	{
		switch( vt )
		{
			case "lpstr" or "lpwstr" or "bstr":
				return ( "text", text );
			case "bool":
				return ( "yesno", text.Trim().ToLowerInvariant() is "yes" or "true" or "1" or "-1" );
			case "filetime" or "date":
				return DateTime.TryParse( text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out DateTime date )
					? ( "date", date )
					: ( "", text );
			case "i1" or "i2" or "i4" or "i8" or "ui1" or "ui2" or "ui4" or "ui8" or "int" or "uint" or "r4" or "r8" or "decimal" or "cy":
				return decimal.TryParse( text, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal number )
					? ( "number", number )
					: ( "", text );
			default:
				return ( "", text );
		}
	}

	#endregion
}
