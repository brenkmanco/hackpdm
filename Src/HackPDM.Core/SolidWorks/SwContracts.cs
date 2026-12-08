using System.Diagnostics.CodeAnalysis;

using SolidWorks.Interop.swdocumentmgr;

namespace HackPDM.Core.SolidWorks;

/// <summary>Reads references and custom properties from SolidWorks files.</summary>
public interface ISwDocumentReader
{
	/// <summary>
	/// Lists the files this document references (assembly components, derived/base parts, drawing models),
	/// excluding virtual components.
	/// </summary>
	List<string[]>? GetDependencies( string fileName, bool deep = false, bool noInterrupt = false );

	/// <summary>Reads the document's custom properties: file-level ones first, then each configuration's.</summary>
	List<Tuple<string, string, string, object>>? GetProperties( string fileName );

	/// <summary>Reads the preview image SolidWorks saved in the document.</summary>
	byte[]? GetPreviewPng( string fileName );
}

/// <summary>Which files are SolidWorks documents, and of what kind: the one extension map.</summary>
public static class SwDocumentTypes
{
	/// <summary>Determines the SolidWorks document type of a file from its extension (any case).</summary>
	public static SwDmDocumentType Of( string? pathOrName )
	{
		if( string.IsNullOrEmpty( pathOrName ) )
			return SwDmDocumentType.swDmDocumentUnknown;
		ReadOnlySpan<char> ext = Path.GetExtension( pathOrName.AsSpan() );
		if( ext.Length != 7 || ext[ 0 ] != '.' )
			return SwDmDocumentType.swDmDocumentUnknown;
		return MatchBareExtension( ext[ 1.. ] );
	}

	/// <summary>Checks whether a file is a SolidWorks part, assembly or drawing, by extension (any case). The file isn't opened.</summary>
	public static bool IsSolidWorks( [NotNullWhen( true )] string? pathOrName )
		=> Of( pathOrName ) != SwDmDocumentType.swDmDocumentUnknown;

	/// <summary>Checks whether an extension ("sldprt", ".SLDASM", ...) is a SolidWorks document's.</summary>
	public static bool IsSolidWorksExtension( [NotNullWhen( true )] string? extension )
	{
		if( string.IsNullOrEmpty( extension ) )
			return false;
		ReadOnlySpan<char> span = extension.AsSpan();
		if( span[ 0 ] == '.' )
			span = span[ 1.. ];
		return span.Length == 6 && MatchBareExtension( span ) != SwDmDocumentType.swDmDocumentUnknown;
	}

	private static SwDmDocumentType MatchBareExtension( ReadOnlySpan<char> ext )
	{
		if( ext.Equals( "sldprt", StringComparison.OrdinalIgnoreCase ) )
			return SwDmDocumentType.swDmDocumentPart;
		if( ext.Equals( "sldasm", StringComparison.OrdinalIgnoreCase ) )
			return SwDmDocumentType.swDmDocumentAssembly;
		if( ext.Equals( "slddrw", StringComparison.OrdinalIgnoreCase ) )
			return SwDmDocumentType.swDmDocumentDrawing;
		return SwDmDocumentType.swDmDocumentUnknown;
	}
}

/// <summary>A SolidWorks file's references, each with where it is on this machine.</summary>
public static class SwDependencies
{
	/// <summary>One reference: the path stored in the file (from the machine that saved it), and the local file it resolves to, if found.</summary>
	public readonly record struct Reference( string Stored, string? Local );

	/// <summary>Lists the non-virtual references of <paramref name="file"/> and resolves each to a local file.</summary>
	public static List<Reference> Of( string file, SwReferenceResolver resolver, CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		if( SolidWorksUtil.DocMgr?.GetDependencies( file ) is not { Count: > 0 } dependencies )
			return [];
		List<Reference> resolved = new( dependencies.Count );
		for( int i = 0; i < dependencies.Count; i++ )
		{
			token.ThrowIfCancellationRequested();
			string stored = dependencies[ i ][ 1 ];
			resolved.Add( new Reference( stored, resolver.Resolve( stored, file, token ) ) );
		}
		return resolved;
	}
}
