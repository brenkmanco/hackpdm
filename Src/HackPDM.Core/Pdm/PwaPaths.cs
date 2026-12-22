using System.Diagnostics.CodeAnalysis;
using System.Text;

using HackPDM.Core.Configuration;

namespace HackPDM.Core.Pdm;

/// <summary>Converts between server names (root\a\b\file), server directories (root / a / b), and local paths.</summary>
public static class PwaPaths
{
	public const string Root = "root";
	public const char NameSeparator = '\\';
	public const string DirectorySeparator = " / ";

	public static readonly StringComparer PathComparer =
		OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
	public static readonly StringComparison PathComparison =
		OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

	internal static readonly char[] AnySeparator = [ '\\', '/' ];
	private static readonly string[] DirectorySeparatorOnly = [ DirectorySeparator ];
	private static readonly string[] MixedSeparators = [ DirectorySeparator, "\\", "/" ];
	private static readonly char[] OsSeparators = Path.DirectorySeparatorChar == Path.AltDirectorySeparatorChar
		? [ Path.DirectorySeparatorChar ]
		: [ Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar ];
	private static VaultFullCache? _vaultFullCache;

	private sealed record VaultFullCache( string Raw, string Normalized );

	public static string Vault => HackDefaults.Instance.PwaPathAbsolute;

	public static string[] Segments( string? serverPath )
	{
		if( string.IsNullOrEmpty( serverPath ) )
			return [];
		string[] segments = SplitServerPath( serverPath );
		return segments is [ var first, .. ] && IsRootName( first.AsSpan() ) ? segments[ 1.. ] : segments;
	}

	/// <summary>Splits an Odoo <c>hp.directory.complete_name</c> (<c>"root / Sub / Leaf"</c>) into segments below the root folder.</summary>
	public static string[] SegmentsBelowRoot( string? completeName )
	{
		if( string.IsNullOrWhiteSpace( completeName ) )
			return [];
		string[] parts = SplitServerPath( completeName );
		return parts.Length <= 1 ? [] : parts[ 1.. ];
	}

	private static string[] SplitServerPath( string serverPath )
		=> serverPath.Contains( DirectorySeparator, StringComparison.Ordinal ) && !serverPath.Contains( '\\' )
			? serverPath.Split( DirectorySeparatorOnly, StringSplitOptions.RemoveEmptyEntries )
			: serverPath.Split( MixedSeparators, StringSplitOptions.RemoveEmptyEntries );

	public static bool SameTreePath( string? a, string? b ) => MatchTreePath( a, b, exact: true );
	public static bool IsSameOrAncestorTreePath( string? ancestor, string? descendant )
		=> MatchTreePath( ancestor, descendant, exact: false );
	public static string ToRelative( string? serverPath ) => JoinSegments( serverPath, dropLast: false );
	public static string FolderOf( string? serverName ) => JoinSegments( serverName, dropLast: true );
	public static string? ToAbsolute( string? serverPath ) => ResolveVaultPath( serverPath, matchExistingCase: true );

	internal static string NormalizeFull( string path ) => Path.TrimEndingDirectorySeparator( Path.GetFullPath( path ) );

	internal static string TryFullPath( string path )
	{
		try
		{
			return Path.GetFullPath( path );
		}
		catch
		{
			return path;
		}
	}

	internal static string? ResolveVaultPath( string? serverPath, bool matchExistingCase = true )
		=> serverPath is not null && !string.IsNullOrWhiteSpace( Vault ) && !ContainsTraversalSegment( serverPath )
			? ResolveRelativeInRoot( Vault, ToRelative( serverPath ), matchExistingCase, allowRoot: true ) : null;

	internal static string? ResolveRelativeInRoot(
		string rootDirectory, string relativePath, bool matchExistingCase = true, bool allowRoot = false )
	{
		string? resolved = ResolveInsideRoot( rootDirectory, relativePath, allowRoot );
		return resolved is null || !matchExistingCase || string.IsNullOrEmpty( relativePath )
			? resolved
			: ResolveExistingSegmentsCaseInsensitive( rootDirectory, relativePath, resolved, allowRoot );
	}

	private static bool HasDisallowedRootOrDrivePrefix( string path )
	{
		string trimmed = path.TrimStart();
		return path.Contains( ':' )
			|| trimmed.StartsWith( @"\\", StringComparison.Ordinal )
			|| trimmed.StartsWith( "//", StringComparison.Ordinal )
			|| trimmed.StartsWith( '\\' )
			|| trimmed.StartsWith( '/' )
			|| Path.IsPathRooted( path )
			|| Path.IsPathFullyQualified( path );
	}

	public static string? ResolveVaultFilePath( string? basePath, string? name )
	{
		if( !LocalFileWriter.IsSingleSafeFileName( name ) )
			return null;
		string vault = Vault;
		if( string.IsNullOrWhiteSpace( vault ) )
			return null;

		string relativeDir = "";
		if( !string.IsNullOrWhiteSpace( basePath ) )
		{
			if( HasDisallowedRootOrDrivePrefix( basePath ) || ContainsTraversalSegment( basePath ) )
				return null;
			relativeDir = ToRelative( basePath );
		}

		string relative = relativeDir.Length == 0 ? name : Path.Combine( relativeDir, name );
		string? resolved = ResolveRelativeInRoot( vault, relative, matchExistingCase: true, allowRoot: false );
		return resolved is null || IsReparsePointOrSymlink( resolved ) ? null : resolved;
	}

	internal static string? ResolveVaultSubpath( string? directory, string? fileName = null, bool allowRoot = false )
	{
		if( string.IsNullOrWhiteSpace( Vault ) || directory is null )
			return null;
		if( !string.IsNullOrWhiteSpace( directory ) && HasDisallowedRootOrDrivePrefix( directory ) )
			return null;
		string rel = directory.Replace( '\\', Path.DirectorySeparatorChar )
			.Replace( '/', Path.DirectorySeparatorChar );
		if( Path.IsPathRooted( rel ) )
			return null;
		if( fileName is not null )
		{
			if( !LocalFileWriter.IsSingleSafeFileName( fileName ) )
				return null;
			rel = rel.Length == 0 ? fileName : Path.Combine( rel, fileName );
		}
		return ContainsTraversalSegment( rel )
			? null : ResolveRelativeInRoot( Vault, rel, matchExistingCase: true, allowRoot: allowRoot );
	}

	internal static string ToTreeFolderPath( string? localFolderPath )
		=> Path.Combine( [ Root, .. LocalSegments( localFolderPath ) ?? [] ] );

	internal static bool ContainsTraversalSegment( string path )
	{
		SegmentEnumerator e = new( path.AsSpan(), splitAllSeparators: true );
		while( e.MoveNext() ) {
			ReadOnlySpan<char> trimmed = e.Current.Trim();
			if( trimmed is "." or ".." ) {
				return true;
			}
		}
		return false;
	}

	internal static bool IsReparsePointOrSymlink( string path )
	{
		try
		{
			FileInfo info = new( path );
			if( info.LinkTarget is not null )
				return true;
			FileAttributes attrs = info.Attributes;
			return attrs != (FileAttributes)( -1 ) && ( attrs & FileAttributes.ReparsePoint ) != 0;
		}
		catch( Exception ex ) when( ex is FileNotFoundException or DirectoryNotFoundException )
		{
			return false;
		}
		catch
		{
			return true;
		}
	}

	internal static bool IsLexicallyInsideVault( string? localPath )
		=> TryGetLexicalVaultRelative( localPath, out _, out _, out _ );

	internal static bool IsInsideDirectory(
		[NotNullWhen( true )] string? candidatePath, string? rootDirectory, bool allowRoot = false )
		=> !string.IsNullOrWhiteSpace( candidatePath ) && !string.IsNullOrWhiteSpace( rootDirectory )
			&& TryGetLexicalRelative( candidatePath, rootDirectory, false, out string normalizedRoot, out string relative )
			&& ( relative.Length > 0 || allowRoot )
			&& !HasDisallowedSymlinkInUncollapsedPath( candidatePath, normalizedRoot, rootDirectory, relative );

	internal static string? ResolveInsideRoot( string rootDirectory, string relativePath, bool allowRoot = false )
	{
		if( string.IsNullOrWhiteSpace( rootDirectory ) || ContainsTraversalSegment( relativePath ) ) {
			return null;
		}
		if( !string.IsNullOrEmpty( relativePath ) && Path.IsPathRooted( relativePath ) ) {
			return null;
		}
		try {
			string normalizedRoot = NormalizeFull( rootDirectory );
			string combined = string.IsNullOrEmpty( relativePath )
				? normalizedRoot : Path.Combine( normalizedRoot, relativePath );
			if( !IsInsideDirectory( combined, normalizedRoot, allowRoot ) ) {
				return null;
			}
			string normalizedTarget = NormalizeFull( combined );
			return IsInsideDirectory( normalizedTarget, normalizedRoot, allowRoot ) ? normalizedTarget : null;
		} catch( Exception ex ) when( ex is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException ) {
			return null;
		}
	}

	public static string[]? LocalSegments( string? localPath )
		=> TryGetRelativeToVault( localPath ) is { } relative
			? ( relative.Length == 0 ? [] : relative.Split( AnySeparator, StringSplitOptions.RemoveEmptyEntries ) )
			: null;

	public static bool IsInside( [NotNullWhen( true )] string? localPath ) => TryGetRelativeToVault( localPath ) is not null;

	public static string ToServerName( IEnumerable<string> segments ) => string.Join( NameSeparator, segments.Prepend( Root ) );

	public static string? ToServerName( string? localPath )
	{
		if( TryGetRelativeToVault( localPath ) is not { } relative )
			return null;
		ReadOnlySpan<char> trimmed = relative.AsSpan().Trim( AnySeparator );
		return trimmed.IsEmpty ? Root : string.Concat( Root, "\\", trimmed ).Replace( '/', '\\' );
	}

	public static string? ToServerDirectory( string? localPath )
	{
		if( TryGetRelativeToVault( localPath ) is not { } relative )
			return null;
		string[] segments = relative.Split( AnySeparator, StringSplitOptions.RemoveEmptyEntries );
		return segments.Length == 0 ? Root : $"{Root}{DirectorySeparator}{string.Join( DirectorySeparator, segments )}";
	}

	internal static string EscapeLikeLiteral( string value )
		=> value.Replace( "\\", "\\\\", StringComparison.Ordinal )
			.Replace( "%", "\\%", StringComparison.Ordinal )
			.Replace( "_", "\\_", StringComparison.Ordinal );

	internal static string[] DirectorySegments( HackFile hack )
		=> LocalSegments( hack.FullPath is { Length: > 0 } full ? Path.GetDirectoryName( full ) : hack.DirectoryName )
			?? throw new InvalidOperationException(
				$"Cannot commit '{hack.Name ?? hack.FullPath}': path is outside the working folder or traverses a symlink." );

	internal static string ServerWindowsName( HackFile hack )
		=> ToServerName( [ .. DirectorySegments( hack ), hack.Name ?? "" ] );

	private static bool IsRootName( ReadOnlySpan<char> segment )
		=> segment.Equals( Root, StringComparison.OrdinalIgnoreCase )
			|| ( HackDefaults.Instance?.PwaPathRelative is { Length: > 0 } rel
				&& segment.Equals( rel, StringComparison.OrdinalIgnoreCase ) );

	private static bool MatchTreePath( string? a, string? b, bool exact )
	{
		if( a is null || b is null )
			return false;
		if( exact && string.Equals( a, b, StringComparison.OrdinalIgnoreCase ) )
			return true;

		SegmentEnumerator ea = new( a.AsSpan() );
		SegmentEnumerator eb = new( b.AsSpan() );
		while( ea.MoveNext() )
		{
			if( !eb.MoveNext() || !ea.Current.Equals( eb.Current, StringComparison.OrdinalIgnoreCase ) )
				return false;
		}
		return !exact || !eb.MoveNext();
	}

	private static string JoinSegments( string? serverPath, bool dropLast )
	{
		if( string.IsNullOrEmpty( serverPath ) )
			return "";
		SegmentEnumerator e = new( serverPath.AsSpan() );
		if( !e.MoveNext() )
			return "";
		ReadOnlySpan<char> prev = e.Current;
		if( !e.MoveNext() )
			return dropLast ? "" : prev.ToString();

		StringBuilder sb = new( serverPath.Length );
		sb.Append( prev );
		prev = e.Current;
		while( e.MoveNext() )
		{
			sb.Append( Path.DirectorySeparatorChar ).Append( prev );
			prev = e.Current;
		}
		if( !dropLast )
			sb.Append( Path.DirectorySeparatorChar ).Append( prev );
		return sb.ToString();
	}

	private static bool TryGetLexicalVaultRelative(
		string? localPath, out string vault, out string normalizedRoot, out string relative )
	{
		vault = Vault;
		normalizedRoot = string.Empty;
		relative = string.Empty;
		return !string.IsNullOrWhiteSpace( localPath ) && !string.IsNullOrWhiteSpace( vault )
			&& Path.IsPathFullyQualified( localPath ) && Path.IsPathFullyQualified( vault )
			&& TryGetLexicalRelative( localPath, vault, useVaultCache: true, out normalizedRoot, out relative );
	}

	private static string? TryGetRelativeToVault( string? localPath )
		=> TryGetLexicalVaultRelative( localPath, out string vault, out string normalizedRoot, out string relative )
			&& !HasDisallowedSymlinkInUncollapsedPath( localPath!, normalizedRoot, vault, relative )
			? relative : null;

	private static bool TryGetLexicalRelative(
		string candidatePath, string rootDirectory, bool useVaultCache, out string normalizedRoot, out string relative )
	{
		normalizedRoot = string.Empty;
		relative = string.Empty;
		try
		{
			normalizedRoot = GetNormalizedRoot( rootDirectory, useVaultCache );
			string normalizedTarget = NormalizeFull( candidatePath );
			if( string.Equals( normalizedTarget, normalizedRoot, PathComparison ) )
				return true;
			string prefix = normalizedRoot.EndsWith( Path.DirectorySeparatorChar )
				? normalizedRoot : normalizedRoot + Path.DirectorySeparatorChar;
			if( !normalizedTarget.StartsWith( prefix, PathComparison ) )
				return false;
			relative = normalizedTarget[ prefix.Length.. ];
			return true;
		}
		catch
		{
			return false;
		}
	}

	private static string GetNormalizedRoot( string rootDirectory, bool useVaultCache )
	{
		if( useVaultCache && _vaultFullCache is { } cached
			&& string.Equals( cached.Raw, rootDirectory, StringComparison.Ordinal ) )
			return cached.Normalized;
		string normalized = NormalizeFull( rootDirectory );
		if( useVaultCache )
			_vaultFullCache = new VaultFullCache( rootDirectory, normalized );
		return normalized;
	}

	private static string? ResolveExistingSegmentsCaseInsensitive(
		string rootDirectory, string relativePath, string exactTarget, bool allowRoot )
	{
		bool caseSensitiveFs = !OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS();
		if( caseSensitiveFs && Path.Exists( exactTarget ) )
			return exactTarget;
		try
		{
			string current = NormalizeFull( rootDirectory );
			if( !Directory.Exists( current ) )
				return exactTarget;

			string[] segments = relativePath.Split( AnySeparator, StringSplitOptions.RemoveEmptyEntries );
			bool stillExists = true;
			for( int i = 0; i < segments.Length; i++ )
			{
				string seg = segments[ i ];
				bool isLast = i == segments.Length - 1;
				if( stillExists )
				{
					string exactSeg = Path.Combine( current, seg );
					if( caseSensitiveFs && ( isLast ? Path.Exists( exactSeg ) : Directory.Exists( exactSeg ) ) )
					{
						current = exactSeg;
						continue;
					}
					if( Directory.Exists( current ) && FindCaseInsensitiveEntry( current, seg, !isLast ) is { } matched )
					{
						current = matched;
						continue;
					}
					stillExists = false;
				}
				current = Path.Combine( current, seg );
			}
			return IsInsideDirectory( current, rootDirectory, allowRoot ) ? NormalizeFull( current ) : null;
		}
		catch
		{
			return exactTarget;
		}
	}

	private static string? FindCaseInsensitiveEntry( string parentDir, string targetName, bool directoriesOnly )
	{
		string pattern = OperatingSystem.IsWindows() && !targetName.AsSpan().ContainsAny( '*', '?' )
			? targetName
			: "*";
		IEnumerable<string> entries = directoriesOnly
			? Directory.EnumerateDirectories( parentDir, pattern, FileOps.ShallowEnumOptions )
			: Directory.EnumerateFileSystemEntries( parentDir, pattern, FileOps.ShallowEnumOptions );
		return entries
			.Where( c => string.Equals( Path.GetFileName( c ), targetName, StringComparison.OrdinalIgnoreCase ) )
			.OrderBy( Path.GetFileName, StringComparer.Ordinal )
			.FirstOrDefault();
	}

	private static bool IsOsSeparator( char c )
		=> c == Path.DirectorySeparatorChar || c == Path.AltDirectorySeparatorChar;

	private static bool TryExtractUncollapsedSuffix( string candidatePath, string root, out string suffix )
	{
		suffix = "";
		if( string.IsNullOrEmpty( root ) )
			return false;
		string trimmedRoot = Path.TrimEndingDirectorySeparator( root );
		int ri = 0;
		int ci = 0;
		while( ri < trimmedRoot.Length && ci < candidatePath.Length )
		{
			if( IsOsSeparator( trimmedRoot[ ri ] ) )
			{
				if( !IsOsSeparator( candidatePath[ ci ] ) )
					return false;
				while( ri < trimmedRoot.Length && IsOsSeparator( trimmedRoot[ ri ] ) )
					ri++;
				while( ci < candidatePath.Length && IsOsSeparator( candidatePath[ ci ] ) )
					ci++;
			}
			else if( !trimmedRoot.AsSpan( ri++, 1 ).Equals( candidatePath.AsSpan( ci++, 1 ), PathComparison ) )
			{
				return false;
			}
		}
		if( ri < trimmedRoot.Length )
			return false;
		if( ci == candidatePath.Length )
			return true;
		if( !IsOsSeparator( trimmedRoot[ ^1 ] ) && !IsOsSeparator( candidatePath[ ci ] ) )
			return false;
		suffix = candidatePath[ ci.. ];
		return true;
	}

	private static bool HasDisallowedSymlinkInUncollapsedPath(
		string candidatePath, string normalizedRoot, string rawRoot, string fallbackRelative )
	{
		if( IsReparsePointOrSymlink( normalizedRoot ) )
			return true;

		if( TryExtractUncollapsedSuffix( candidatePath, normalizedRoot, out string suffix )
			|| TryExtractUncollapsedSuffix( candidatePath, rawRoot, out suffix ) )
		{
			List<string> stack = [];
			foreach( string seg in suffix.Split( OsSeparators, StringSplitOptions.RemoveEmptyEntries ) )
			{
				if( seg == "." )
					continue;
				if( seg == ".." )
				{
					if( stack.Count == 0 )
						return true;
					stack.RemoveAt( stack.Count - 1 );
					continue;
				}
				string current = Path.Combine( stack.Count == 0 ? normalizedRoot : stack[ ^1 ], seg );
				stack.Add( current );
				if( IsReparsePointOrSymlink( current ) )
					return true;
			}
			return false;
		}

		if( candidatePath.Split( OsSeparators, StringSplitOptions.RemoveEmptyEntries ).Contains( ".." ) )
			return true;

		string walk = normalizedRoot;
		foreach( string seg in fallbackRelative.Split( AnySeparator, StringSplitOptions.RemoveEmptyEntries ) )
		{
			walk = Path.Combine( walk, seg );
			if( IsReparsePointOrSymlink( walk ) )
				return true;
			if( !Path.Exists( walk ) )
				break;
		}
		return false;
	}

	private ref struct SegmentEnumerator( ReadOnlySpan<char> path, bool splitAllSeparators = false )
	{
		private readonly bool _useDirectorySeparatorOnly =
			!splitAllSeparators && path.Contains( DirectorySeparator, StringComparison.Ordinal ) && !path.Contains( '\\' );
		private ReadOnlySpan<char> _remaining = path;
		private bool _firstChecked;
		public ReadOnlySpan<char> Current { get; private set; }

		public bool MoveNext()
		{
			while( !this._remaining.IsEmpty ) {
				int splitAt;
				int sepLen;
				if( this._useDirectorySeparatorOnly ) {
					splitAt = this._remaining.IndexOf( DirectorySeparator, StringComparison.Ordinal );
					sepLen = DirectorySeparator.Length;
				} else {
					int idxDir = this._remaining.IndexOf( DirectorySeparator, StringComparison.Ordinal );
					int idxSlash = this._remaining.IndexOfAny( '\\', '/' );
					splitAt = idxDir >= 0 && ( idxSlash < 0 || idxDir <= idxSlash ) ? idxDir : idxSlash;
					sepLen = splitAt == idxDir && idxDir >= 0 ? DirectorySeparator.Length : 1;
				}
				ReadOnlySpan<char> seg = splitAt >= 0 ? this._remaining[ ..splitAt ] : this._remaining;
				this._remaining = splitAt >= 0 ? this._remaining[ ( splitAt + sepLen ).. ] : default;
				if( seg.IsEmpty ) {
					continue;
				}
				if( !this._firstChecked ) {
					this._firstChecked = true;
					if( IsRootName( seg ) ) {
						continue;
					}
				}
				this.Current = seg;
				return true;
			}
			return false;
		}
	}
}
