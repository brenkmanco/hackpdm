using System.Buffers;
using System.Runtime.InteropServices;

using HackPDM.Core.Pdm;

namespace HackPDM.Core.SolidWorks;

/// <summary>
/// Finds the local file for a reference stored in a SolidWorks document. Stored references are
/// absolute Windows paths from the machine that saved the file (e.g.
/// <c>C:\Users\someone\Desktop\Robot\shaft.SLDPRT</c>), so they rarely exist as-is, and never on
/// Linux or macOS. Tried in order, matching names case-insensitively:
/// <list type="number">
/// <item>the part of the stored path after the vault folder's name, under the local vault;</item>
/// <item>the same file name next to the referencing document (where SolidWorks also looks);</item>
/// <item>the stored path itself, when it is a safe local non-UNC, non-symlink path (and inside the vault when a vault root is configured);</item>
/// <item>a file of that name anywhere in the vault, requiring a unique best match sharing at least
/// one parent folder with the stored path (otherwise flagged as ambiguous / unconfirmed).</item>
/// </list>
/// The vault index for the last step is built on first use and can be cleared with <see cref="InvalidateIndex"/>.
/// </summary>
/// <param name="vaultRoot">The local working folder (vault root); null or empty disables the vault-based steps 1 and 4.</param>
public sealed class SwReferenceResolver( string? vaultRoot )
{
	private static readonly SearchValues<char> s_invalidSegmentChars = SearchValues.Create( "*?\0:" );
	private static readonly EnumerationOptions CaseInsensitiveSimple = new()
	{
		MatchCasing = MatchCasing.CaseInsensitive,
		IgnoreInaccessible = true,
		MatchType = MatchType.Simple,
		AttributesToSkip = FileAttributes.ReparsePoint,
	};
	private static readonly EnumerationOptions Recursive = new()
	{
		RecurseSubdirectories = true,
		IgnoreInaccessible = true,
		MatchCasing = MatchCasing.CaseInsensitive,
		AttributesToSkip = FileAttributes.ReparsePoint,
	};

	private readonly string? _vaultRoot = string.IsNullOrEmpty( vaultRoot ) ? null : Path.TrimEndingDirectorySeparator( vaultRoot );
	private readonly string? _vaultName = string.IsNullOrEmpty( vaultRoot ) ? null : Path.GetFileName( Path.TrimEndingDirectorySeparator( vaultRoot ) );
	private readonly Lock _indexGate = new();
	private Dictionary<string, List<string>>? _byName;

	/// <summary>Clears the cached Tier-4 vault filename index so subsequent lookups see newly created, moved, or deleted files.</summary>
	public void InvalidateIndex()
	{
		lock( this._indexGate ) {
			Volatile.Write( ref this._byName, null );
		}
	}

	/// <summary>Finds the local file for a stored reference, trying the steps listed on <see cref="SwReferenceResolver"/> in order.</summary>
	/// <param name="storedPath">The path as stored in the referencing document.</param>
	/// <param name="referencingFile">The local path of the document that holds the reference; enables the "next to the referencing document" step.</param>
	/// <returns>The confirmed local path of the referenced file, or null when it can't be confirmed unambiguously.</returns>
	/// <remarks>The last step scans every <c>*.sld*</c> file under the vault once (skipping inaccessible folders and reparse points) and caches the index until <see cref="InvalidateIndex"/> is called.</remarks>
	public string? Resolve( string storedPath, string? referencingFile = null, CancellationToken token = default )
	{
		SwReferenceResolution resolution = this.ResolveDetailed( storedPath, referencingFile, token );
		return resolution.IsConfirmed ? resolution.LocalPath : null;
	}

	/// <summary>
	/// Resolves a stored reference and returns full tier, shared-parent-folder count, and ambiguity details
	/// so callers can distinguish deterministic matches from unconfirmed Tier-4 candidates.
	/// </summary>
	public SwReferenceResolution ResolveDetailed( string storedPath, string? referencingFile = null, CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		if( string.IsNullOrWhiteSpace( storedPath ) )
			return SwReferenceResolution.Unresolved;
		string[] segments = NormalizeSegments( Segments( storedPath ) );
		if( segments.Length == 0 )
			return SwReferenceResolution.Unresolved;
		string name = segments[ ^1 ];
		if( IsInvalidLookupSegment( name ) )
			return SwReferenceResolution.Unresolved;

		if( this._vaultRoot is not null && this._vaultName is not null ) {
			for( int i = 0; i < segments.Length - 1; i++ ) {
				if( segments[ i ].Equals( this._vaultName, StringComparison.OrdinalIgnoreCase )
					&& Find( this._vaultRoot, segments.AsSpan( i + 1 ) ) is { } inVault )
					return new SwReferenceResolution( inVault, ResolutionTier.VaultRelative );
			}
		}

		if( Path.GetDirectoryName( referencingFile ) is { Length: > 0 } siblingDir
			&& Find( siblingDir, MemoryMarshal.CreateReadOnlySpan( ref name, 1 ) ) is { } sibling )
			return new SwReferenceResolution( sibling, ResolutionTier.Sibling );

		if( this.TryResolveDirectPath( storedPath ) is { } directPath ) {
			return new SwReferenceResolution( directPath, ResolutionTier.DirectPath );
		}

		return this.SearchVaultDetailed( name, segments, token );
	}

	/// <summary>Splits a stored path on both separators: stored paths are Windows paths whatever the OS.</summary>
	/// <param name="storedPath">The path as stored in a SolidWorks document.</param>
	/// <returns>The non-empty path segments, drive (e.g. <c>C:</c>) included.</returns>
	public static string[] Segments( string storedPath )
	{
		return storedPath.Split( PwaPaths.AnySeparator, StringSplitOptions.RemoveEmptyEntries );
	}

	/// <summary>Gets the file name of a stored Windows path on any OS (where <see cref="Path.GetFileName(string)"/> wouldn't split on backslashes).</summary>
	/// <param name="storedPath">The path as stored in a SolidWorks document.</param>
	/// <returns>The last segment, or "" for an empty path.</returns>
	public static string FileName( string storedPath )
	{
		ReadOnlySpan<char> trimmed = storedPath.AsSpan().TrimEnd( PwaPaths.AnySeparator );
		if( trimmed.IsEmpty )
			return "";
		int sep = trimmed.LastIndexOfAny( '\\', '/' );
		return sep < 0 ? trimmed.ToString() : trimmed[ ( sep + 1 ).. ].ToString();
	}

	// File-system resolution & vault index steps

	private string? TryResolveDirectPath( string storedPath )
	{
		if( IsUncOrDevicePath( storedPath ) ) {
			return null;
		}
		try {
			if( !Path.IsPathFullyQualified( storedPath ) ) {
				return null;
			}
			if( this._vaultRoot is not null ) {
				if( !PwaPaths.IsInsideDirectory( storedPath, this._vaultRoot, allowRoot: false ) ) {
					return null;
				}
				string vaultFullPath = Path.GetFullPath( storedPath );
				return !PwaPaths.IsReparsePointOrSymlink( vaultFullPath ) && File.Exists( vaultFullPath )
					? vaultFullPath
					: null;
			}

			if( HasSymlinkInUncollapsedPath( storedPath ) ) {
				return null;
			}
			string fullPath = Path.GetFullPath( storedPath );
			return !PwaPaths.IsReparsePointOrSymlink( fullPath )
				&& !HasSymlinkInAncestors( fullPath )
				&& File.Exists( fullPath )
				? fullPath
				: null;
		} catch( Exception e ) when( e is ArgumentException or NotSupportedException or UnauthorizedAccessException or IOException ) {
			return null;
		}
	}

	internal static bool IsUncOrDevicePath( string path )
	{
		ReadOnlySpan<char> span = path.AsSpan().TrimStart();
		if( span.Length < 2 || span[ 0 ] is not ( '\\' or '/' ) ) {
			return false;
		}
		return span[ 1 ] is '\\' or '/'
			|| span.StartsWith( @"\??\", StringComparison.Ordinal )
			|| span.StartsWith( "/??/", StringComparison.Ordinal );
	}

	private static bool HasSymlinkInUncollapsedPath( string path )
	{
		string? root = Path.GetPathRoot( path );
		if( string.IsNullOrEmpty( root ) ) {
			return false;
		}
		string remainder = path[ root.Length.. ];
		List<string> stack = [];
		foreach( string seg in remainder.Split( PwaPaths.AnySeparator, StringSplitOptions.RemoveEmptyEntries ) ) {
			if( seg == "." ) {
				continue;
			}
			if( seg == ".." ) {
				if( stack.Count > 0 ) {
					stack.RemoveAt( stack.Count - 1 );
				}
				continue;
			}
			string current = Path.Combine( stack.Count == 0 ? root : stack[ ^1 ], seg );
			stack.Add( current );
			if( !IsMacOsStandardSystemSymlink( current )
				&& Path.Exists( current )
				&& PwaPaths.IsReparsePointOrSymlink( current ) ) {
				return true;
			}
		}
		return false;
	}

	private static bool HasSymlinkInAncestors( string fullPath )
	{
		string? root = Path.GetPathRoot( fullPath );
		string? current = Path.GetDirectoryName( fullPath );
		while( !string.IsNullOrEmpty( current ) ) {
			if( !string.IsNullOrEmpty( root )
				&& string.Equals( current, root, PwaPaths.PathComparison ) ) {
				break;
			}
			if( !IsMacOsStandardSystemSymlink( current )
				&& Path.Exists( current )
				&& PwaPaths.IsReparsePointOrSymlink( current ) ) {
				return true;
			}
			string? parent = Path.GetDirectoryName( current );
			if( string.Equals( parent, current, PwaPaths.PathComparison ) ) {
				break;
			}
			current = parent;
		}
		return false;
	}

	private static bool IsMacOsStandardSystemSymlink( string path )
	{
		return OperatingSystem.IsMacOS()
			&& path is "/var" or "/tmp" or "/etc";
	}

	private static string? Find( string root, ReadOnlySpan<string> segments )
	{
		if( segments.IsEmpty )
			return null;
		for( int i = 0; i < segments.Length; i++ ) {
			if( IsInvalidLookupSegment( segments[ i ] ) )
				return null;
		}
		if( OperatingSystem.IsWindows() ) {
			string direct = root;
			for( int i = 0; i < segments.Length; i++ )
				direct = Path.Combine( direct, segments[ i ] );
			if( !File.Exists( direct ) )
				return null;
		}
		try {
			string current = root;
			for( int i = 0; i < segments.Length; i++ ) {
				string segment = segments[ i ];
				bool last = i == segments.Length - 1;
				if( !Directory.Exists( current ) )
					return null;
				IEnumerable<string> entries = last
					? Directory.EnumerateFiles( current, segment, CaseInsensitiveSimple )
					: Directory.EnumerateDirectories( current, segment, CaseInsensitiveSimple );
				string? match = entries.FirstOrDefault(
					e => Path.GetFileName( e ).Equals( segment, StringComparison.OrdinalIgnoreCase ) );
				if( match is null )
					return null;
				current = match;
			}
			return current;
		} catch( Exception e ) when( e is UnauthorizedAccessException or IOException or ArgumentException ) {
			return null;
		}
	}

	private SwReferenceResolution SearchVaultDetailed( string name, string[] storedSegments, CancellationToken token )
	{
		if( this._vaultRoot is null || !Directory.Exists( this._vaultRoot ) )
			return SwReferenceResolution.Unresolved;
		Dictionary<string, List<string>> index = Volatile.Read( ref this._byName ) ?? this.GetOrBuildIndex( this._vaultRoot, token );
		if( !index.TryGetValue( name, out List<string>? candidates ) || candidates.Count == 0 )
			return SwReferenceResolution.Unresolved;

		int bestScore = -1;
		List<string> bestCandidates = [];
		for( int i = 0; i < candidates.Count; i++ ) {
			string candidate = candidates[ i ];
			int score = SharedParentFolders( Segments( candidate ), storedSegments );
			if( score > bestScore ) {
				bestScore = score;
				bestCandidates.Clear();
				bestCandidates.Add( candidate );
			} else if( score == bestScore ) {
				bestCandidates.Add( candidate );
			}
		}

		if( bestCandidates.Count > 1 )
			bestCandidates.Sort( StringComparer.Ordinal );

		if( bestScore >= 1 && bestCandidates.Count == 1 )
			return new SwReferenceResolution( bestCandidates[ 0 ], ResolutionTier.VaultSearch, SharedParentFolders: bestScore );

		return new SwReferenceResolution(
			LocalPath: null,
			Tier: ResolutionTier.VaultSearch,
			SharedParentFolders: Math.Max( bestScore, 0 ),
			IsAmbiguous: true,
			AmbiguousCandidates: bestCandidates );
	}

	private Dictionary<string, List<string>> GetOrBuildIndex( string root, CancellationToken token )
	{
		lock( this._indexGate ) {
			if( this._byName is { } existing )
				return existing;
			Dictionary<string, List<string>> built = IndexVault( root, token );
			Volatile.Write( ref this._byName, built );
			return built;
		}
	}

	private static Dictionary<string, List<string>> IndexVault( string root, CancellationToken token )
	{
		Dictionary<string, List<string>> index = new( StringComparer.OrdinalIgnoreCase );
		try {
			foreach( string file in Directory.EnumerateFiles( root, "*.sld*", Recursive ) ) {
				token.ThrowIfCancellationRequested();
				string name = Path.GetFileName( file );
				if( !index.TryGetValue( name, out List<string>? list ) )
					index[ name ] = list = [];
				list.Add( file );
			}
		} catch( Exception e ) when( e is UnauthorizedAccessException or IOException or ArgumentException ) {
		}
		return index;
	}

	// Pure segment normalization & folder matching

	private static string[] NormalizeSegments( string[] rawSegments )
	{
		if( rawSegments.Length == 0 )
			return rawSegments;
		bool hasDrivePrefix = rawSegments[ 0 ].Length == 2 && rawSegments[ 0 ][ 1 ] == ':';
		int minPopDepth = hasDrivePrefix ? 1 : 0;
		List<string> normalized = new( rawSegments.Length );
		foreach( string seg in rawSegments ) {
			if( seg == "." )
				continue;
			if( seg == ".." ) {
				if( normalized.Count > minPopDepth && normalized[ ^1 ] != ".." )
					normalized.RemoveAt( normalized.Count - 1 );
				else if( !hasDrivePrefix )
					normalized.Add( seg );
				continue;
			}
			normalized.Add( seg );
		}
		return [ .. normalized ];
	}

	private static bool IsInvalidLookupSegment( string segment )
	{
		return string.IsNullOrEmpty( segment )
			|| segment is "." or ".."
			|| segment.AsSpan().ContainsAny( s_invalidSegmentChars );
	}

	private static int SharedParentFolders( string[] a, string[] b )
	{
		int count = 0;
		for( int i = 2; i <= Math.Min( a.Length, b.Length ); i++ ) {
			string segA = a[ ^i ];
			string segB = b[ ^i ];
			if( ( segA.Length == 2 && segA[ 1 ] == ':' ) || ( segB.Length == 2 && segB[ 1 ] == ':' ) )
				break;
			if( !segA.Equals( segB, StringComparison.OrdinalIgnoreCase ) )
				break;
			count++;
		}
		return count;
	}
}