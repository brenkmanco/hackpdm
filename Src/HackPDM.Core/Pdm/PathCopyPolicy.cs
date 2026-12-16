using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using HackPDM.Core.Services;

namespace HackPDM.Core.Pdm;

/// <summary>Pure-C# resolution and formatting of relative (breadcrumb/vault) and absolute paths for folders and entries.</summary>
public static class PathCopyPolicy
{
	private static readonly string[] s_mixedSeparators = [ PwaPaths.DirectorySeparator, "\\", "/" ];

	public static string? ResolveFolderRelativePath( string? treePath, IEnumerable<string?>? breadcrumbNames = null )
	{
		if( CollectSegments( breadcrumbNames ) is { Count: > 0 } trail ) {
			return string.Join( PwaPaths.NameSeparator, trail );
		}

		string[] segments = SplitSegments( treePath );
		return segments.Length > 0 ? string.Join( PwaPaths.NameSeparator, segments ) : null;
	}

	public static string? ResolveFolderAbsolutePath(
		string? vaultPath,
		string? treePath,
		IEnumerable<string?>? breadcrumbNames = null )
	{
		if( string.IsNullOrWhiteSpace( vaultPath ) ) {
			return null;
		}

		if( CollectSegments( breadcrumbNames ) is { Count: > 0 } trail ) {
			string serverPath = trail.Count == 1
				? PwaPaths.Root
				: PwaPaths.ToServerName( trail.Skip( 1 ) );
			return ResolveVaultPath( vaultPath, serverPath );
		}

		return string.IsNullOrWhiteSpace( treePath ) ? null : ResolveVaultPath( vaultPath, treePath );
	}

	public static string? ResolveEntryRelativePath(
		string? vaultPath,
		EntryRow? entry,
		string? currentFolderTreePath = null,
		IEnumerable<string?>? breadcrumbNames = null )
	{
		if( entry is null ) {
			return null;
		}

		string rootName = FirstNonEmpty( breadcrumbNames )
			?? FirstSegment( currentFolderTreePath )
			?? PwaPaths.Root;

		if( entry.FullName is { Length: > 0 } fullName ) {
			if( entry.ReprType == EntryReprType.Local || Path.IsPathFullyQualified( fullName ) ) {
				if( GetLocalSegments( vaultPath, fullName ) is { Length: > 0 } localSegments ) {
					return string.Join( PwaPaths.NameSeparator, localSegments.Prepend( rootName ) );
				}
			} else {
				string[] segments = SplitSegments( fullName );
				if( segments.Length > 0 ) {
					return string.Join( PwaPaths.NameSeparator, segments );
				}
			}
		}

		if( entry.Name is { Length: > 0 } name ) {
			string? folder = ResolveFolderRelativePath( currentFolderTreePath, breadcrumbNames );
			return folder is { Length: > 0 } ? $"{folder}{PwaPaths.NameSeparator}{name}" : name;
		}

		return null;
	}

	public static string? ResolveEntryAbsolutePath(
		string? vaultPath,
		EntryRow? entry,
		string? currentFolderTreePath = null,
		IEnumerable<string?>? breadcrumbNames = null )
	{
		if( entry is null ) {
			return null;
		}

		if( entry.FullName is { Length: > 0 } fullName ) {
			if( Path.IsPathFullyQualified( fullName ) ) {
				return PwaPaths.TryFullPath( fullName );
			}

			if( entry.ReprType != EntryReprType.Local ) {
				string[] segments = SplitSegments( fullName );
				if( segments.Length > 0 ) {
					string? customRoot = FirstNonEmpty( breadcrumbNames ) ?? FirstSegment( currentFolderTreePath );
					string serverPath = customRoot is not null
						&& !string.Equals( customRoot, PwaPaths.Root, StringComparison.OrdinalIgnoreCase )
						&& string.Equals( segments[ 0 ], customRoot, StringComparison.OrdinalIgnoreCase )
						? PwaPaths.ToServerName( segments.Skip( 1 ) )
						: fullName;
					if( ResolveVaultPath( vaultPath, serverPath ) is { Length: > 0 } resolved ) {
						return resolved;
					}
				}
			}
		}

		if( LocalFileWriter.IsSingleSafeFileName( entry.Name )
			&& ResolveFolderAbsolutePath( vaultPath, currentFolderTreePath, breadcrumbNames ) is { Length: > 0 } folderAbs ) {
			return Path.Combine( folderAbs, entry.Name );
		}

		return null;
	}

	public static string? FormatEntryPaths(
		string? vaultPath,
		IReadOnlyList<EntryRow> entries,
		bool absolute,
		string? currentFolderTreePath = null,
		IEnumerable<string?>? breadcrumbNames = null )
	{
		ArgumentNullException.ThrowIfNull( entries );
		if( entries.Count == 0 ) {
			return null;
		}

		List<string> paths = new( entries.Count );
		for( int i = 0; i < entries.Count; i++ ) {
			string? resolved = absolute
				? ResolveEntryAbsolutePath( vaultPath, entries[ i ], currentFolderTreePath, breadcrumbNames )
				: ResolveEntryRelativePath( vaultPath, entries[ i ], currentFolderTreePath, breadcrumbNames );
			if( !string.IsNullOrWhiteSpace( resolved ) ) {
				paths.Add( resolved );
			}
		}

		return paths.Count == 0 ? null : string.Join( Environment.NewLine, paths );
	}

	public static bool CanCopyEntryPaths(
		string? vaultPath,
		IReadOnlyList<EntryRow> entries,
		bool absolute,
		string? currentFolderTreePath = null,
		IEnumerable<string?>? breadcrumbNames = null )
	{
		ArgumentNullException.ThrowIfNull( entries );
		for( int i = 0; i < entries.Count; i++ ) {
			string? resolved = absolute
				? ResolveEntryAbsolutePath( vaultPath, entries[ i ], currentFolderTreePath, breadcrumbNames )
				: ResolveEntryRelativePath( vaultPath, entries[ i ], currentFolderTreePath, breadcrumbNames );
			if( !string.IsNullOrWhiteSpace( resolved ) ) {
				return true;
			}
		}
		return false;
	}

	private static string? ResolveVaultPath( string? vaultPath, string? serverPath )
	{
		if( serverPath is null || string.IsNullOrWhiteSpace( vaultPath ) || PwaPaths.ContainsTraversalSegment( serverPath ) ) {
			return null;
		}

		string[] segments = SplitSegments( serverPath );
		int start = segments.Length > 0 && string.Equals( segments[ 0 ], PwaPaths.Root, StringComparison.OrdinalIgnoreCase ) ? 1 : 0;
		string relative = start >= segments.Length ? string.Empty : Path.Combine( segments[ start.. ] );
		return PwaPaths.ResolveRelativeInRoot( vaultPath, relative, matchExistingCase: true, allowRoot: true );
	}

	private static string[]? GetLocalSegments( string? vaultPath, string? localPath )
	{
		if( string.IsNullOrWhiteSpace( localPath )
			|| string.IsNullOrWhiteSpace( vaultPath )
			|| !Path.IsPathFullyQualified( localPath )
			|| !Path.IsPathFullyQualified( vaultPath )
			|| !PwaPaths.IsInsideDirectory( localPath, vaultPath, allowRoot: true ) ) {
			return null;
		}

		try {
			string normalizedRoot = PwaPaths.NormalizeFull( vaultPath );
			string normalizedTarget = PwaPaths.NormalizeFull( localPath );
			if( string.Equals( normalizedTarget, normalizedRoot, PwaPaths.PathComparison ) ) {
				return [];
			}

			string prefix = normalizedRoot.EndsWith( Path.DirectorySeparatorChar )
				? normalizedRoot
				: normalizedRoot + Path.DirectorySeparatorChar;
			if( !normalizedTarget.StartsWith( prefix, PwaPaths.PathComparison ) ) {
				return null;
			}

			string relative = normalizedTarget[ prefix.Length.. ];
			return relative.Length == 0 ? [] : relative.Split( PwaPaths.AnySeparator, StringSplitOptions.RemoveEmptyEntries );
		} catch {
			return null;
		}
	}

	private static List<string>? CollectSegments( IEnumerable<string?>? names )
	{
		if( names is null ) {
			return null;
		}
		List<string> result = [];
		foreach( string? name in names ) {
			if( !string.IsNullOrEmpty( name ) ) {
				result.Add( name );
			}
		}
		return result;
	}

	private static string[] SplitSegments( string? path )
	{
		return string.IsNullOrWhiteSpace( path )
			? []
			: path.Split( s_mixedSeparators, StringSplitOptions.RemoveEmptyEntries );
	}

	private static string? FirstNonEmpty( IEnumerable<string?>? names )
	{
		if( names is null ) {
			return null;
		}
		foreach( string? name in names ) {
			if( !string.IsNullOrEmpty( name ) ) {
				return name;
			}
		}
		return null;
	}

	private static string? FirstSegment( string? path )
	{
		string[] segments = SplitSegments( path );
		return segments.Length > 0 ? segments[ 0 ] : null;
	}
}