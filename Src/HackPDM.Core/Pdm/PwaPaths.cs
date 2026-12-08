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

	public static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
		? StringComparer.OrdinalIgnoreCase
		: StringComparer.Ordinal;

	public static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
		? StringComparison.OrdinalIgnoreCase
		: StringComparison.Ordinal;

	private static readonly char[] AnySeparator = [ '\\', '/' ];
	private static readonly string[] MixedSeparators = [ DirectorySeparator, "\\", "/" ];
	private static readonly char[] OsSeparators = Path.DirectorySeparatorChar == Path.AltDirectorySeparatorChar
		? [ Path.DirectorySeparatorChar ]
		: [ Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar ];
	private static readonly EnumerationOptions CaseInsensitiveSegmentOptions = new()
	{
		RecurseSubdirectories = false,
		IgnoreInaccessible = true,
		ReturnSpecialDirectories = false,
		AttributesToSkip = FileAttributes.ReparsePoint,
	};
	private static VaultFullCache? _vaultFullCache;

	private sealed record VaultFullCache( string Raw, string Full );

	public static string Vault => HackDefaults.Instance.PwaPathAbsolute;

	public static string[] Segments( string? serverPath )
	{
		if( string.IsNullOrEmpty( serverPath ) )
			return [];
		string[] segments = serverPath.Split( MixedSeparators, StringSplitOptions.RemoveEmptyEntries );
		return segments is [ var first, .. ] && IsRootName( first.AsSpan() ) ? segments[ 1.. ] : segments;
	}

	/// <summary>Splits an Odoo <c>hp.directory.complete_name</c> (<c>"root / Sub / Leaf"</c>) into segments below the root folder.</summary>
	public static string[] SegmentsBelowRoot( string? completeName )
	{
		if( string.IsNullOrWhiteSpace( completeName ) )
			return [];
		string[] parts = completeName.Split( MixedSeparators, StringSplitOptions.RemoveEmptyEntries );
		return parts.Length <= 1 ? [] : parts[ 1.. ];
	}

	private static bool IsRootName( ReadOnlySpan<char> segment )
		=> segment.Equals( Root, StringComparison.OrdinalIgnoreCase )
			|| ( HackDefaults.Instance?.PwaPathRelative is { Length: > 0 } rel
				&& segment.Equals( rel, StringComparison.OrdinalIgnoreCase ) );

	private ref struct SegmentEnumerator
	{
		private ReadOnlySpan<char> _remaining;
		private bool _firstChecked;

		public ReadOnlySpan<char> Current { get; private set; }

		public SegmentEnumerator( ReadOnlySpan<char> path )
		{
			_remaining = path;
			_firstChecked = false;
			Current = default;
		}

		public bool MoveNext()
		{
			while( !_remaining.IsEmpty )
			{
				int idxDir = _remaining.IndexOf( DirectorySeparator, StringComparison.Ordinal );
				int idxSlash = _remaining.IndexOfAny( '\\', '/' );
				ReadOnlySpan<char> seg;
				if( idxDir >= 0 && ( idxSlash < 0 || idxDir <= idxSlash ) )
				{
					seg = _remaining[ ..idxDir ];
					_remaining = _remaining[ ( idxDir + DirectorySeparator.Length ).. ];
				}
				else if( idxSlash >= 0 )
				{
					seg = _remaining[ ..idxSlash ];
					_remaining = _remaining[ ( idxSlash + 1 ).. ];
				}
				else
				{
					seg = _remaining;
					_remaining = default;
				}

				if( seg.IsEmpty )
					continue;
				if( !_firstChecked )
				{
					_firstChecked = true;
					if( IsRootName( seg ) )
						continue;
				}
				Current = seg;
				return true;
			}
			return false;
		}
	}

	public static bool SameTreePath( string? a, string? b )
	{
		if( a is null || b is null )
			return false;
		if( string.Equals( a, b, StringComparison.OrdinalIgnoreCase ) )
			return true;

		SegmentEnumerator ea = new( a.AsSpan() );
		SegmentEnumerator eb = new( b.AsSpan() );
		while( true )
		{
			bool ha = ea.MoveNext();
			bool hb = eb.MoveNext();
			if( ha != hb )
				return false;
			if( !ha )
				return true;
			if( !ea.Current.Equals( eb.Current, StringComparison.OrdinalIgnoreCase ) )
				return false;
		}
	}

	public static bool IsSameOrAncestorTreePath( string? ancestor, string? descendant )
	{
		if( ancestor is null || descendant is null )
			return false;

		SegmentEnumerator ea = new( ancestor.AsSpan() );
		SegmentEnumerator ed = new( descendant.AsSpan() );
		while( ea.MoveNext() )
		{
			if( !ed.MoveNext() )
				return false;
			if( !ea.Current.Equals( ed.Current, StringComparison.OrdinalIgnoreCase ) )
				return false;
		}
		return true;
	}

	public static string ToRelative( string? serverPath )
	{
		if( string.IsNullOrEmpty( serverPath ) )
			return "";

		SegmentEnumerator e = new( serverPath.AsSpan() );
		if( !e.MoveNext() )
			return "";

		ReadOnlySpan<char> first = e.Current;
		if( !e.MoveNext() )
			return first.ToString();

		Span<char> stack = stackalloc char[ 260 ];
		StringBuilder? sb = null;
		int pos = 0;

		AppendSegment( first, ref stack, ref sb, ref pos, addSep: false );
		do
		{
			AppendSegment( e.Current, ref stack, ref sb, ref pos, addSep: true );
		}
		while( e.MoveNext() );

		return sb is not null ? sb.ToString() : new string( stack[ ..pos ] );
	}

	public static string? ToAbsolute( string? serverPath )
		=> ResolveVaultPath( serverPath, matchExistingCase: true );

	internal static string? ResolveVaultPath( string? serverPath, bool matchExistingCase = true )
	{
		if( serverPath is null )
			return null;
		string vault = Vault;
		if( string.IsNullOrWhiteSpace( vault ) || ContainsTraversalSegment( serverPath ) )
			return null;
		string relative = ToRelative( serverPath );
		return ResolveRelativeInRoot( vault, relative, matchExistingCase, allowRoot: true );
	}

	internal static string? ResolveRelativeInRoot( string rootDirectory, string relativePath, bool matchExistingCase = true, bool allowRoot = false )
	{
		string? resolved = ResolveInsideRoot( rootDirectory, relativePath, allowRoot );
		if( resolved is null || !matchExistingCase || OperatingSystem.IsWindows() || string.IsNullOrEmpty( relativePath ) )
			return resolved;
		return ResolveExistingSegmentsCaseInsensitive( rootDirectory, relativePath, resolved, allowRoot );
	}

	internal static string? ResolveVaultSubpath( string? directory, string? fileName = null, bool allowRoot = false )
	{
		string vault = Vault;
		if( string.IsNullOrWhiteSpace( vault ) || directory is null )
			return null;
		string rel = directory
			.Replace( '\\', Path.DirectorySeparatorChar )
			.Replace( '/', Path.DirectorySeparatorChar )
			.TrimStart( Path.DirectorySeparatorChar );
		if( Path.IsPathRooted( rel ) )
			return null;
		if( fileName is not null )
		{
			if( !LocalFileWriter.IsSingleSafeFileName( fileName ) )
				return null;
			rel = rel.Length == 0 ? fileName : Path.Combine( rel, fileName );
		}
		return ContainsTraversalSegment( rel )
			? null
			: ResolveRelativeInRoot( vault, rel, matchExistingCase: true, allowRoot: allowRoot );
	}

	internal static string ToTreeFolderPath( string? localFolderPath )
		=> Path.Combine( [ Root, .. LocalSegments( localFolderPath ) ?? [] ] );

	private static string? ResolveExistingSegmentsCaseInsensitive( string rootDirectory, string relativePath, string exactTarget, bool allowRoot )
	{
		if( Path.Exists( exactTarget ) )
			return exactTarget;

		try
		{
			string current = Path.TrimEndingDirectorySeparator( Path.GetFullPath( rootDirectory ) );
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
					if( isLast ? Path.Exists( exactSeg ) : Directory.Exists( exactSeg ) )
					{
						current = exactSeg;
						continue;
					}
					if( Directory.Exists( current ) )
					{
						string? matched = FindCaseInsensitiveEntry( current, seg, directoriesOnly: !isLast );
						if( matched is not null )
						{
							current = matched;
							continue;
						}
					}
					stillExists = false;
				}
				current = Path.Combine( current, seg );
			}
			string full = Path.TrimEndingDirectorySeparator( Path.GetFullPath( current ) );
			return IsInsideDirectory( full, rootDirectory, allowRoot ) ? full : null;
		}
		catch
		{
			return exactTarget;
		}
	}

	private static string? FindCaseInsensitiveEntry( string parentDir, string targetName, bool directoriesOnly )
	{
		string? best = null;
		string? bestName = null;
		IEnumerable<string> entries = directoriesOnly
			? Directory.EnumerateDirectories( parentDir, "*", CaseInsensitiveSegmentOptions )
			: Directory.EnumerateFileSystemEntries( parentDir, "*", CaseInsensitiveSegmentOptions );
		foreach( string candidate in entries )
		{
			string name = Path.GetFileName( candidate );
			if( string.Equals( name, targetName, StringComparison.OrdinalIgnoreCase )
				&& ( bestName is null || StringComparer.Ordinal.Compare( name, bestName ) < 0 ) )
			{
				best = candidate;
				bestName = name;
			}
		}
		return best;
	}

	internal static bool ContainsTraversalSegment( string path )
	{
		SegmentEnumerator e = new( path.AsSpan() );
		while( e.MoveNext() )
		{
			if( e.Current is "." or ".." )
				return true;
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

	private static bool IsOsSeparator( char c )
		=> c == Path.DirectorySeparatorChar || c == Path.AltDirectorySeparatorChar;

	private static bool ContainsOsDotDotSegment( string path )
	{
		foreach( string seg in path.Split( OsSeparators, StringSplitOptions.RemoveEmptyEntries ) )
		{
			if( seg == ".." )
				return true;
		}
		return false;
	}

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
			else
			{
				if( !trimmedRoot.AsSpan( ri, 1 ).Equals( candidatePath.AsSpan( ci, 1 ), PathComparison ) )
					return false;
				ri++;
				ci++;
			}
		}
		if( ri < trimmedRoot.Length )
			return false;
		if( ci == candidatePath.Length )
			return true;
		if( IsOsSeparator( trimmedRoot[ ^1 ] ) || IsOsSeparator( candidatePath[ ci ] ) )
		{
			suffix = candidatePath[ ci.. ];
			return true;
		}
		return false;
	}

	private static bool HasDisallowedSymlinkBelowRoot( string normalizedRoot, string relativeBelowRoot )
	{
		string[] segments = relativeBelowRoot.Split( AnySeparator, StringSplitOptions.RemoveEmptyEntries );
		string current = normalizedRoot;
		for( int i = 0; i < segments.Length; i++ )
		{
			current = Path.Combine( current, segments[ i ] );
			if( IsReparsePointOrSymlink( current ) )
				return true;
			if( !Path.Exists( current ) )
				break;
		}
		return false;
	}

	private static bool HasDisallowedSymlinkInUncollapsedPath( string candidatePath, string normalizedRoot, string rawRoot, string fallbackRelative )
	{
		if( IsReparsePointOrSymlink( normalizedRoot ) )
			return true;

		if( TryExtractUncollapsedSuffix( candidatePath, normalizedRoot, out string suffix )
			|| TryExtractUncollapsedSuffix( candidatePath, rawRoot, out suffix ) )
		{
			string[] segments = suffix.Split( OsSeparators, StringSplitOptions.RemoveEmptyEntries );
			List<string> stack = new( segments.Length );
			for( int i = 0; i < segments.Length; i++ )
			{
				string seg = segments[ i ];
				if( seg == "." )
					continue;
				if( seg == ".." )
				{
					if( stack.Count == 0 )
						return true;
					stack.RemoveAt( stack.Count - 1 );
					continue;
				}
				stack.Add( seg );
				string current = normalizedRoot;
				for( int j = 0; j < stack.Count; j++ )
					current = Path.Combine( current, stack[ j ] );
				if( IsReparsePointOrSymlink( current ) )
					return true;
			}
			return false;
		}

		if( ContainsOsDotDotSegment( candidatePath ) )
			return true;

		return HasDisallowedSymlinkBelowRoot( normalizedRoot, fallbackRelative );
	}

	internal static bool IsLexicallyInsideVault( string? localPath )
	{
		string vault = Vault;
		if( string.IsNullOrWhiteSpace( localPath ) || string.IsNullOrWhiteSpace( vault )
			|| !Path.IsPathFullyQualified( localPath ) || !Path.IsPathFullyQualified( vault ) )
			return false;
		try
		{
			string normalizedRoot = Path.TrimEndingDirectorySeparator( Path.GetFullPath( vault ) );
			string normalizedTarget = Path.TrimEndingDirectorySeparator( Path.GetFullPath( localPath ) );
			if( string.Equals( normalizedTarget, normalizedRoot, PathComparison ) )
				return true;
			string prefix = normalizedRoot.EndsWith( Path.DirectorySeparatorChar )
				? normalizedRoot
				: normalizedRoot + Path.DirectorySeparatorChar;
			return normalizedTarget.StartsWith( prefix, PathComparison );
		}
		catch
		{
			return false;
		}
	}

	internal static bool IsInsideDirectory( [NotNullWhen( true )] string? candidatePath, string? rootDirectory, bool allowRoot = false )
	{
		if( string.IsNullOrWhiteSpace( candidatePath ) || string.IsNullOrWhiteSpace( rootDirectory ) )
			return false;
		try
		{
			string normalizedRoot = Path.TrimEndingDirectorySeparator( Path.GetFullPath( rootDirectory ) );
			if( IsReparsePointOrSymlink( normalizedRoot ) )
				return false;
			string normalizedTarget = Path.TrimEndingDirectorySeparator( Path.GetFullPath( candidatePath ) );
			if( string.Equals( normalizedTarget, normalizedRoot, PathComparison ) )
			{
				if( !allowRoot )
					return false;
				return !HasDisallowedSymlinkInUncollapsedPath( candidatePath, normalizedRoot, rootDirectory, "" );
			}
			string prefix = normalizedRoot.EndsWith( Path.DirectorySeparatorChar )
				? normalizedRoot
				: normalizedRoot + Path.DirectorySeparatorChar;
			if( !normalizedTarget.StartsWith( prefix, PathComparison ) )
				return false;
			return !HasDisallowedSymlinkInUncollapsedPath( candidatePath, normalizedRoot, rootDirectory, normalizedTarget[ prefix.Length.. ] );
		}
		catch
		{
			return false;
		}
	}

	internal static string? ResolveInsideRoot( string rootDirectory, string relativePath, bool allowRoot = false )
	{
		if( string.IsNullOrWhiteSpace( rootDirectory ) )
			return null;
		try
		{
			string normalizedRoot = Path.TrimEndingDirectorySeparator( Path.GetFullPath( rootDirectory ) );
			string combined = string.IsNullOrEmpty( relativePath ) ? normalizedRoot : Path.Combine( normalizedRoot, relativePath );
			string normalizedTarget = Path.TrimEndingDirectorySeparator( Path.GetFullPath( combined ) );
			return IsInsideDirectory( normalizedTarget, normalizedRoot, allowRoot ) ? normalizedTarget : null;
		}
		catch
		{
			return null;
		}
	}

	public static string FolderOf( string? serverName )
	{
		if( string.IsNullOrEmpty( serverName ) )
			return "";

		SegmentEnumerator e = new( serverName.AsSpan() );
		if( !e.MoveNext() )
			return "";
		ReadOnlySpan<char> prev = e.Current;
		if( !e.MoveNext() )
			return "";

		Span<char> stack = stackalloc char[ 260 ];
		StringBuilder? sb = null;
		int pos = 0;
		bool any = false;

		do
		{
			AppendSegment( prev, ref stack, ref sb, ref pos, addSep: any );
			any = true;
			prev = e.Current;
		}
		while( e.MoveNext() );

		return sb is not null ? sb.ToString() : new string( stack[ ..pos ] );
	}

	private static void AppendSegment(
		ReadOnlySpan<char> seg,
		ref Span<char> stack,
		ref StringBuilder? sb,
		ref int pos,
		bool addSep )
	{
		int needed = seg.Length + ( addSep ? 1 : 0 );
		if( sb is null && pos + needed <= stack.Length )
		{
			if( addSep )
				stack[ pos++ ] = Path.DirectorySeparatorChar;
			seg.CopyTo( stack[ pos.. ] );
			pos += seg.Length;
			return;
		}

		if( sb is null )
		{
			sb = new StringBuilder( pos + needed + 64 );
			sb.Append( stack[ ..pos ] );
		}
		if( addSep )
			sb.Append( Path.DirectorySeparatorChar );
		sb.Append( seg );
	}

	private static string? TryGetRelativeToVault( string? localPath )
	{
		string vault = Vault;
		if( string.IsNullOrWhiteSpace( localPath ) || string.IsNullOrWhiteSpace( vault )
			|| !Path.IsPathFullyQualified( localPath ) || !Path.IsPathFullyQualified( vault ) )
			return null;

		string normalizedVault;
		string normalizedPath;
		try
		{
			VaultFullCache? cached = _vaultFullCache;
			if( cached is not null && string.Equals( cached.Raw, vault, StringComparison.Ordinal ) )
				normalizedVault = cached.Full;
			else
			{
				normalizedVault = Path.GetFullPath( vault );
				_vaultFullCache = new VaultFullCache( vault, normalizedVault );
			}
			normalizedPath = Path.GetFullPath( localPath );
		}
		catch
		{
			return null;
		}

		string normalizedRoot = Path.TrimEndingDirectorySeparator( normalizedVault );
		string normalizedTarget = Path.TrimEndingDirectorySeparator( normalizedPath );
		string relative = Path.GetRelativePath( normalizedRoot, normalizedTarget );
		if( relative != "."
			&& ( relative == ".."
				|| ( relative.Length >= 3 && relative[ 0 ] == '.' && relative[ 1 ] == '.' && relative[ 2 ] == Path.DirectorySeparatorChar )
				|| Path.IsPathRooted( relative ) ) )
			return null;
		if( HasDisallowedSymlinkInUncollapsedPath( localPath, normalizedRoot, vault, relative == "." ? "" : relative ) )
			return null;
		return relative == "." ? "" : relative;
	}

	public static string[]? LocalSegments( string? localPath )
	{
		string? relative = TryGetRelativeToVault( localPath );
		if( relative is null )
			return null;
		return relative.Length == 0
			? []
			: relative.Split( AnySeparator, StringSplitOptions.RemoveEmptyEntries );
	}

	public static bool IsInside( [NotNullWhen( true )] string? localPath )
		=> TryGetRelativeToVault( localPath ) is not null;

	public static string ToServerName( IEnumerable<string> segments )
	{
		StringBuilder sb = new( Root );
		foreach( string seg in segments )
			sb.Append( NameSeparator ).Append( seg );
		return sb.ToString();
	}

	public static string? ToServerName( string? localPath )
	{
		string? relative = TryGetRelativeToVault( localPath );
		if( relative is null )
			return null;
		ReadOnlySpan<char> trimmed = relative.AsSpan().Trim( AnySeparator );
		if( trimmed.IsEmpty )
			return Root;
		return trimmed.Contains( '/' )
			? string.Concat( Root, "\\", trimmed ).Replace( '/', '\\' )
			: string.Concat( Root, "\\", trimmed );
	}

	public static string? ToServerDirectory( string? localPath )
	{
		string? relative = TryGetRelativeToVault( localPath );
		if( relative is null )
			return null;
		ReadOnlySpan<char> trimmed = relative.AsSpan().Trim( AnySeparator );
		if( trimmed.IsEmpty )
			return Root;

		StringBuilder sb = new( Root.Length + trimmed.Length + 16 );
		sb.Append( Root );
		while( !trimmed.IsEmpty )
		{
			int idx = trimmed.IndexOfAny( '\\', '/' );
			ReadOnlySpan<char> seg;
			if( idx < 0 )
			{
				seg = trimmed;
				trimmed = default;
			}
			else
			{
				seg = trimmed[ ..idx ];
				trimmed = trimmed[ ( idx + 1 ).. ];
			}
			if( !seg.IsEmpty )
				sb.Append( DirectorySeparator ).Append( seg );
		}
		return sb.ToString();
	}

	internal static string EscapeLikeLiteral( string value )
		=> value
			.Replace( "\\", "\\\\", StringComparison.Ordinal )
			.Replace( "%", "\\%", StringComparison.Ordinal )
			.Replace( "_", "\\_", StringComparison.Ordinal );

	internal static string[] DirectorySegments( HackFile hack )
		=> LocalSegments( hack.FullPath is { Length: > 0 } full ? Path.GetDirectoryName( full ) : hack.DirectoryName ) ?? [];

	internal static string ServerWindowsName( HackFile hack )
		=> ToServerName( [ .. DirectorySegments( hack ), hack.Name ?? "" ] );
}
