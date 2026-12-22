using System.Diagnostics.CodeAnalysis;

#if HAS_SWDOCMGR
using SolidWorks.Interop.swdocumentmgr;
#endif

namespace HackPDM.Core.SolidWorks;

/// <summary>How a stored SolidWorks reference path was matched to a local file.</summary>
public enum ResolutionTier
{
	/// <summary>No confirmed local match was found.</summary>
	Unresolved = 0,
	/// <summary>Matched the path after the vault root folder name under the local vault.</summary>
	VaultRelative = 1,
	/// <summary>Matched a file with the same name next to the referencing document.</summary>
	Sibling = 2,
	/// <summary>Matched the stored path directly on the local filesystem.</summary>
	DirectPath = 3,
	/// <summary>Matched via a vault-wide filename scan.</summary>
	VaultSearch = 4,
}

/// <summary>Detailed outcome of resolving a stored SolidWorks reference path to a local file.</summary>
public readonly record struct SwReferenceResolution(
	string? LocalPath,
	ResolutionTier Tier,
	int SharedParentFolders = 0,
	bool IsAmbiguous = false,
	IReadOnlyList<string>? AmbiguousCandidates = null )
{
	/// <summary>
	/// True when a local file was matched deterministically (Tiers 1–3) or via a unique Tier-4 match
	/// sharing at least one parent folder.
	/// </summary>
	public bool IsConfirmed => this.LocalPath is not null
		&& !this.IsAmbiguous
		&& ( this.Tier != ResolutionTier.VaultSearch || this.SharedParentFolders >= 1 );

	/// <summary>
	/// True when Tier-4 vault search found candidates that cannot be persisted automatically without
	/// confirmation (ambiguous tie or zero shared parent folders).
	/// </summary>
	public bool RequiresConfirmation => this.Tier == ResolutionTier.VaultSearch && ( this.IsAmbiguous || this.SharedParentFolders < 1 );

	/// <summary>An unresolved outcome with no matching candidates.</summary>
	public static SwReferenceResolution Unresolved => new( null, ResolutionTier.Unresolved );
}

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
	private enum SwDocumentKind
	{
		Unknown = 0,
		Part = 1,
		Assembly = 2,
		Drawing = 3,
	}

	private static SwDocumentKind Classify( string? pathOrName )
	{
		if( string.IsNullOrEmpty( pathOrName ) ) {
			return SwDocumentKind.Unknown;
		}
		ReadOnlySpan<char> ext = Path.GetExtension( pathOrName.AsSpan() );
		if( ext.Length != 7 || ext[ 0 ] != '.' ) {
			return SwDocumentKind.Unknown;
		}
		return MatchBareExtension( ext[ 1.. ] );
	}

#if HAS_SWDOCMGR
	/// <summary>Determines the SolidWorks document type of a file from its extension (any case).</summary>
	public static SwDmDocumentType Of( string? pathOrName )
	{
		return Classify( pathOrName ) switch {
			SwDocumentKind.Part => SwDmDocumentType.swDmDocumentPart,
			SwDocumentKind.Assembly => SwDmDocumentType.swDmDocumentAssembly,
			SwDocumentKind.Drawing => SwDmDocumentType.swDmDocumentDrawing,
			_ => SwDmDocumentType.swDmDocumentUnknown,
		};
	}
#endif

	/// <summary>Checks whether a file is a SolidWorks part, assembly or drawing, by extension (any case). The file isn't opened.</summary>
	public static bool IsSolidWorks( [NotNullWhen( true )] string? pathOrName )
	{
		return Classify( pathOrName ) != SwDocumentKind.Unknown;
	}

	/// <summary>Checks whether a file is a SolidWorks drawing (<c>.slddrw</c>), by extension (any case). The file isn't opened.</summary>
	public static bool IsDrawing( [NotNullWhen( true )] string? pathOrName )
	{
		return Classify( pathOrName ) == SwDocumentKind.Drawing;
	}

	/// <summary>Checks whether an extension ("sldprt", ".SLDASM", ...) is a SolidWorks document's.</summary>
	public static bool IsSolidWorksExtension( [NotNullWhen( true )] string? extension )
	{
		if( string.IsNullOrEmpty( extension ) ) {
			return false;
		}
		ReadOnlySpan<char> span = extension.AsSpan();
		if( span[ 0 ] == '.' ) {
			span = span[ 1.. ];
		}
		return span.Length == 6 && MatchBareExtension( span ) != SwDocumentKind.Unknown;
	}

	private static SwDocumentKind MatchBareExtension( ReadOnlySpan<char> ext )
	{
		if( ext.Equals( "sldprt", StringComparison.OrdinalIgnoreCase ) ) {
			return SwDocumentKind.Part;
		}
		if( ext.Equals( "sldasm", StringComparison.OrdinalIgnoreCase ) ) {
			return SwDocumentKind.Assembly;
		}
		if( ext.Equals( "slddrw", StringComparison.OrdinalIgnoreCase ) ) {
			return SwDocumentKind.Drawing;
		}
		return SwDocumentKind.Unknown;
	}
}

/// <summary>A SolidWorks file's references, each with where it is on this machine.</summary>
public static class SwDependencies
{
	/// <summary>One reference: the path stored in the file (from the machine that saved it), and the local file it resolves to, if found.</summary>
	public readonly record struct Reference( string Stored, string? Local )
	{
		/// <summary>How the reference was resolved (or <see cref="ResolutionTier.Unresolved"/> when no match was found).</summary>
		public ResolutionTier Tier { get; init; }

		/// <summary>Number of trailing parent folders shared between the stored path and the matched local path.</summary>
		public int SharedParentFolders { get; init; }

		/// <summary>True when Tier-4 vault search found ambiguous or zero-shared-parent candidates.</summary>
		public bool IsAmbiguous { get; init; }

		/// <summary>Candidate local paths when <see cref="IsAmbiguous"/> is true.</summary>
		public IReadOnlyList<string>? AmbiguousCandidates { get; init; }

		/// <summary>Creates a reference populated from a detailed resolution outcome.</summary>
		public Reference( string stored, SwReferenceResolution resolution )
			: this( stored, resolution.IsConfirmed ? resolution.LocalPath : null )
		{
			this.Tier = resolution.Tier;
			this.SharedParentFolders = resolution.SharedParentFolders;
			this.IsAmbiguous = resolution.IsAmbiguous;
			this.AmbiguousCandidates = resolution.AmbiguousCandidates;
		}
	}

	/// <summary>Lists the non-virtual references of <paramref name="file"/> and resolves each to a local file.</summary>
	public static List<Reference> Of( string file, SwReferenceResolver resolver, CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		if( SolidWorksUtil.DocMgr?.GetDependencies( file ) is not { Count: > 0 } dependencies )
			return [];
		List<Reference> resolved = new( dependencies.Count );
		for( int i = 0; i < dependencies.Count; i++ ) {
			token.ThrowIfCancellationRequested();
			string stored = dependencies[ i ][ 1 ];
			resolved.Add( new Reference( stored, resolver.ResolveDetailed( stored, file, token ) ) );
		}
		return resolved;
	}
}