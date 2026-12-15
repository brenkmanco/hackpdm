using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

using HackPDM.Core.Pdm;
using HackPDM.Core.SolidWorks.Format;

namespace HackPDM.Core.SolidWorks;

/// <summary>
/// Reads SolidWorks references and custom properties straight from the file, on any OS, without
/// SolidWorks or its Document Manager. Works on 2014-and-earlier (OLE) and 2015+ (chunked) files.
/// </summary>
public sealed partial class SwFileReader : ISwDocumentReader
{

	/// <summary>One custom property read from a SolidWorks file.</summary>
	/// <param name="Configuration">The configuration name, or "" for a file-level property.</param>
	/// <param name="Name">The property name.</param>
	/// <param name="Type">"text", "number", "date", "yesno", or "" when the type isn't recognised.</param>
	/// <param name="Value">The value: string, decimal, DateTime or bool to match <paramref name="Type"/>; the raw text or value otherwise.</param>
	public readonly record struct SwProperty( string Configuration, string Name, string Type, object Value );

	/// <summary>Lists the direct file references of a SolidWorks document (excluding virtual components and self).</summary>
	public List<string[]>? GetDependencies( string fileName, bool deep = false, bool noInterrupt = false )
		=> OpenStore( fileName, noInterrupt ) is { } store
			? FormatDependencyPairs( store, fileName )
			: null;

	internal static List<string[]> FormatDependencyPairs( SwStreamStore store, string fileName )
		=> [ .. GetReferences( store, Path.GetFileName( fileName ) )
			.Select( static path => new[] { SwReferenceResolver.FileName( path ), path } ) ];

	/// <summary>Reads file-level and per-configuration custom properties straight from the file.</summary>
	public List<Tuple<string, string, string, object>>? GetProperties( string fileName )
		=> OpenStore( fileName, noInterrupt: false ) is { } store
			? [ .. ReadProperties( store, includeConfigurations: !SwDocumentTypes.IsDrawing( fileName ) )
				.Select( static p => Tuple.Create( p.Configuration, p.Name, p.Type, p.Value ) ) ]
			: null;

	/// <summary>Reads the preview image saved in a SolidWorks file.</summary>
	public byte[]? GetPreviewPng( string fileName )
		=> OpenStore( fileName, noInterrupt: true ) is { } store ? GetPreviewPng( store ) : null;

	/// <summary>Gets the "PreviewPNG" stream when it starts with the PNG signature.</summary>
	public static byte[]? GetPreviewPng( SwStreamStore store )
		=> store.Get( "PreviewPNG" ) is { } png && PreviewImageValidator.IsPng( png ) ? png : null;

	/// <summary>Extracts referenced document paths in stored order, skipping duplicates, virtual components, and self.</summary>
	public static List<string> GetReferences( SwStreamStore store, string? ownFileName = null )
	{
		List<string> paths = [];
		HashSet<string> seen = new( StringComparer.OrdinalIgnoreCase );
		bool IsSelf( string path ) => ownFileName is not null && SwReferenceResolver.FileName( path ).Equals( ownFileName, StringComparison.OrdinalIgnoreCase );
		void TryAddRef( string path )
		{
			if( !SwReferenceResolver.FileName( path ).Contains( '^' ) && !IsSelf( path ) && seen.Add( path ) ) // "Part1^Assem1.sldprt" is a virtual component
				paths.Add( path );
		}

		if( store.Get( "SwDocContentMgr/SwDocContentMgrInfo" ) is { } contentMgr ) {
			bool first = true;
			foreach( string path in Utf16Paths( contentMgr, allowNullDelimitedUnicode: true ) ) {
				if( first ) {
					first = false;
					seen.Add( path );
					continue;
				}
				TryAddRef( path );
			}
			if( !first )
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

	/// <summary>Reads file-level custom properties followed by each configuration's in index order.</summary>
	public static List<SwProperty> ReadProperties( SwStreamStore store, bool includeConfigurations = true )
	{
		List<SwProperty> result = [];

		// file level: 2015+ XML when valid, else the OLE user-defined property set
		if( ParseXml( store.GetText( "docProps/custom.xml" ) ) is { } customDoc )
			result.AddRange( MapXmlProperties( customDoc, "" ) );
		else if( store.Get( "\u0005DocumentSummaryInformation" ) is { } summary )
			result.AddRange( MapOleProperties( summary, "" ) );

		if( !includeConfigurations )
			return result;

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
					result.AddRange( MapXmlProperties( text, config ) );
			}
			else if( store.Get( stream ) is { } bytes )
			{
				result.AddRange( MapOleProperties( bytes, config ) );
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

	// Open & read helpers

	internal static SwStreamStore? OpenStore( string fileName, bool noInterrupt )
	{
		if( !SwDocumentTypes.IsSolidWorks( fileName ) )
			return null;
		try {
			SwStreamStore store = SwStreamStore.Open( fileName );
			if( store.Format == SwStreamStore.ContainerFormat.Unknown )
				throw new InvalidDataException( $"not a recognised SolidWorks file format: {fileName}" );
			return store;
		} catch( Exception e ) when( noInterrupt && e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or NotSupportedException ) {
			return null;
		}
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

	private static IEnumerable<string> Utf16Paths( byte[] stream, bool allowNullDelimitedUnicode )
	{
		// match on the bytes as Latin-1 so each byte is one char; decode UTF-16 directly from stream
		string bytes = Encoding.Latin1.GetString( stream );
		Regex pattern = allowNullDelimitedUnicode ? Utf16NullDelimitedPathPattern() : Utf16PathPattern();
		foreach( Match m in pattern.Matches( bytes ) )
			yield return Encoding.Unicode.GetString( stream, m.Index, m.Length );
	}

	private static IEnumerable<string> TreePaths( XDocument doc )
		=> doc.Descendants()
			.Where( static e => e.Name.LocalName == "swFile" )
			.Select( static e => e.Attribute( "swPath" )?.Value )
			.Where( static path => !string.IsNullOrEmpty( path ) )!;

	private static XDocument? ParseXml( string? xml )
	{
		if( xml is null )
			return null;
		try
		{
			return XDocument.Parse( xml );
		}
		catch( System.Xml.XmlException )
		{
			return null;
		}
	}

	// Pure mapping helpers

	private static IEnumerable<SwProperty> MapXmlProperties( string xml, string configuration )
		=> ParseXml( xml ) is { } doc ? MapXmlProperties( doc, configuration ) : [];

	private static IEnumerable<SwProperty> MapXmlProperties( XDocument doc, string configuration )
	{
		XElement? section = doc.Descendants().FirstOrDefault( static e => e.Name.LocalName == "propertySection" && (string?)e.Attribute( "name" ) == "UserDefinedProperties" );
		if( section is null )
			yield break;
		foreach( XElement property in section.Elements().Where( static e => e.Name.LocalName == "property" ) ) {
			string name = (string?)property.Attribute( "name" ) ?? "";
			if( name.Length == 0 )
				continue;
			XElement? raw = property.Elements().FirstOrDefault( static e => e.Name.LocalName != "FPVals" );
			XElement? evaluated = property.Elements().FirstOrDefault( static e => e.Name.LocalName == "FPVals" )?.Elements().FirstOrDefault();
			XElement? value = evaluated ?? raw;
			if( value is null )
				continue;
			(string type, object converted) = MapXmlValue( value.Name.LocalName, value.Value );
			yield return new( configuration, name, type, converted );
		}
	}

	private static IEnumerable<SwProperty> MapOleProperties( byte[] stream, string configuration )
	{
		foreach( (string name, ushort varType, object? value) in OlePropertySet.ReadUserDefined( stream ) ) {
			if( name.Length == 0 || value is null )
				continue;
			(string type, object converted) = varType switch {
				OlePropertySet.VarType.LpStr or OlePropertySet.VarType.LpWStr or OlePropertySet.VarType.BStr => ( "text", value ),
				OlePropertySet.VarType.Bool => ( "yesno", value ),
				OlePropertySet.VarType.Date or OlePropertySet.VarType.FileTime => ( "date", value ),
				OlePropertySet.VarType.I1 or OlePropertySet.VarType.UI1
					or OlePropertySet.VarType.I2 or OlePropertySet.VarType.UI2
					or OlePropertySet.VarType.I4 or OlePropertySet.VarType.Int
					or OlePropertySet.VarType.UI4 or OlePropertySet.VarType.UInt
					or OlePropertySet.VarType.I8 or OlePropertySet.VarType.UI8
					or OlePropertySet.VarType.R4 or OlePropertySet.VarType.R8
					or OlePropertySet.VarType.Cy
					=> TryToDecimal( value, out decimal num ) ? ( "number", (object)num ) : ( "", value ),
				_ => ( "", value ),
			};
			yield return new( configuration, name, type, converted );
		}
	}

	private static (string Type, object Value) MapXmlValue( string vt, string text ) => vt switch {
		"lpstr" or "lpwstr" or "bstr" => ( "text", text ),
		"bool" => ( "yesno", text.Trim().ToLowerInvariant() is "yes" or "true" or "1" or "-1" ),
		"filetime" or "date" => DateTime.TryParse( text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out DateTime date )
			? ( "date", date )
			: string.Equals( vt, "filetime", StringComparison.Ordinal )
				&& TryFromFileTimeUtc( text, out DateTime ftDate )
				? ( "date", ftDate )
				: ( "", text ),
		"i1" or "i2" or "i4" or "i8" or "ui1" or "ui2" or "ui4" or "ui8" or "int" or "uint" or "r4" or "r8" or "decimal" or "cy"
			=> decimal.TryParse( text, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal number )
				? ( "number", number )
				: ( "", text ),
		_ => ( "", text ),
	};

	private static bool TryFromFileTimeUtc( string text, out DateTime date )
	{
		if( long.TryParse( text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long ft ) && ft >= 0 ) {
			try {
				date = DateTime.FromFileTimeUtc( ft );
				return true;
			} catch( ArgumentOutOfRangeException ) {
			}
		}
		date = default;
		return false;
	}

	private static bool TryToDecimal( object value, out decimal result )
	{
		if( ( value is double d && !double.IsFinite( d ) ) || ( value is float f && !float.IsFinite( f ) ) )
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

	[GeneratedRegex( @"^docProps/Config-(\d+)-Properties\.xml$" )]
	private static partial Regex ConfigXmlStream();

	[GeneratedRegex( @"^Config-(\d+)-Properties$" )]
	private static partial Regex ConfigOleStream();
}