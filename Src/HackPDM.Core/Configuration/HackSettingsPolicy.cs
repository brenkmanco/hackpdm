using System;
using System.Collections.Generic;
using System.IO;

using HackPDM.Core.Pdm;

namespace HackPDM.Core.Configuration;

/// <summary>Pure WinUI-free folder path validation, overlap detection, and vault-change comparison rules.</summary>
public static class HackSettingsPolicy
{
	public const string OverlapErrorMessage = "temporary folder cannot be the same as, inside, or a parent of the PWA folder";

	public static bool IsValidDirectoryPath( string? path )
	{
		if( string.IsNullOrWhiteSpace( path ) || !Path.IsPathFullyQualified( path ) ) {
			return false;
		}
		try {
			_ = Path.GetFullPath( path );
			return true;
		} catch( Exception ex ) when( ex is ArgumentException or NotSupportedException or PathTooLongException ) {
			return false;
		}
	}

	public static string NormalizeDirectoryPath( string path )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( path );
		return Path.TrimEndingDirectorySeparator( ResolveExistingSymlinkPrefix( Path.GetFullPath( path ) ) );
	}

	public static bool ArePathsOverlapping( string? pwaPath, string? tempPath )
	{
		if( !IsValidDirectoryPath( pwaPath ) || !IsValidDirectoryPath( tempPath ) ) {
			return false;
		}
		string normPwa = NormalizeDirectoryPath( pwaPath! );
		string normTemp = NormalizeDirectoryPath( tempPath! );
		return IsSameOrInside( normTemp, normPwa ) || IsSameOrInside( normPwa, normTemp );
	}

	public static (string PwaPath, string TempPath, List<string> Errors) ValidateFolders( string? rawPwaPath, string? rawTempPath )
	{
		string pwa = rawPwaPath?.Trim() ?? string.Empty;
		string temp = rawTempPath?.Trim() ?? string.Empty;
		List<string> errors = [];

		bool pwaValid = IsValidDirectoryPath( pwa );
		bool tempValid = IsValidDirectoryPath( temp );
		if( !pwaValid ) {
			errors.Add( "invalid pwa directory path" );
		}
		if( !tempValid ) {
			errors.Add( "invalid temporary directory path" );
		}
		if( pwaValid && tempValid && ArePathsOverlapping( pwa, temp ) ) {
			errors.Add( OverlapErrorMessage );
		}

		return (pwa, temp, errors);
	}

	public static bool HasVaultPathChanged( string? previousPwa, string? newPwa )
	{
		string prev = previousPwa?.Trim() ?? string.Empty;
		string next = newPwa?.Trim() ?? string.Empty;
		if( prev.Length == 0 ) {
			return next.Length > 0;
		}
		return !string.Equals( NormalizeOrTrim( prev ), NormalizeOrTrim( next ), PwaPaths.PathComparison );
	}

	private static string NormalizeOrTrim( string path )
	{
		return IsValidDirectoryPath( path ) ? NormalizeDirectoryPath( path ) : Path.TrimEndingDirectorySeparator( path );
	}

	private static bool IsSameOrInside( string candidate, string root )
	{
		if( string.Equals( candidate, root, PwaPaths.PathComparison ) ) {
			return true;
		}
		string prefix = root.EndsWith( Path.DirectorySeparatorChar ) ? root : root + Path.DirectorySeparatorChar;
		return candidate.StartsWith( prefix, PwaPaths.PathComparison );
	}

	private static string ResolveExistingSymlinkPrefix( string fullPath, int depth = 0 )
	{
		if( depth >= 32 ) {
			return fullPath;
		}
		try {
			string? root = Path.GetPathRoot( fullPath );
			if( string.IsNullOrEmpty( root ) ) {
				return fullPath;
			}

			string[] segments = fullPath[ root.Length.. ].Split(
				[ Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar ],
				StringSplitOptions.RemoveEmptyEntries );
			string current = root;
			for( int i = 0; i < segments.Length; i++ ) {
				string next = Path.Combine( current, segments[ i ] );
				if( TryResolveLinkTarget( next ) is { } resolvedTarget ) {
					current = ResolveExistingSymlinkPrefix( Path.GetFullPath( resolvedTarget ), depth + 1 );
					continue;
				}
				if( !Directory.Exists( next ) && !File.Exists( next ) ) {
					current = Path.Combine( [ next, .. segments[ ( i + 1 ).. ] ] );
					break;
				}
				current = next;
			}
			return Path.GetFullPath( current );
		} catch {
			return fullPath;
		}
	}

	private static string? TryResolveLinkTarget( string path )
	{
		return TryResolve( () => Directory.ResolveLinkTarget( path, returnFinalTarget: true )?.FullName )
			?? TryResolve( () => File.ResolveLinkTarget( path, returnFinalTarget: true )?.FullName );
	}

	private static string? TryResolve( Func<string?> probe )
	{
		try {
			return probe();
		} catch {
			return null;
		}
	}
}