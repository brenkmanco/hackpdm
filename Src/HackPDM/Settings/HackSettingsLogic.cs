using System;
using System.Collections.Generic;
using System.IO;

using HackPDM.Core.Pdm;

namespace HackPDM.Settings;

/// <summary>Pure WinUI-free folder path validation, overlap detection, and vault-change comparison logic.</summary>
internal static class HackSettingsLogic
{
	public const string OverlapErrorMessage = "temporary folder cannot be the same as, inside, or a parent of the PWA folder";

	public static bool IsValidDirectoryPath( string? path )
	{
		if( string.IsNullOrWhiteSpace( path ) || !Path.IsPathFullyQualified( path ) )
			return false;
		try
		{
			_ = Path.GetFullPath( path );
			return true;
		}
		catch( Exception ex ) when( ex is ArgumentException or NotSupportedException or PathTooLongException )
		{
			return false;
		}
	}

	public static string NormalizeDirectoryPath( string path )
	{
		string full = Path.GetFullPath( path );
		string resolved = ResolveExistingSymlinkPrefix( full );
		return Path.TrimEndingDirectorySeparator( resolved );
	}

	public static bool ArePathsOverlapping( string pwaPath, string tempPath )
	{
		if( !IsValidDirectoryPath( pwaPath ) || !IsValidDirectoryPath( tempPath ) )
			return false;

		string normPwa = NormalizeDirectoryPath( pwaPath );
		string normTemp = NormalizeDirectoryPath( tempPath );
		return IsSameOrInside( normTemp, normPwa ) || IsSameOrInside( normPwa, normTemp );
	}

	public static (string PwaPath, string TempPath, List<string> Errors) ValidateFolders( string? rawPwaPath, string? rawTempPath )
	{
		string pwa = rawPwaPath?.Trim() ?? string.Empty;
		string temp = rawTempPath?.Trim() ?? string.Empty;
		List<string> errors = [];

		bool pwaValid = IsValidDirectoryPath( pwa );
		bool tempValid = IsValidDirectoryPath( temp );
		if( !pwaValid )
			errors.Add( "invalid pwa directory path" );
		if( !tempValid )
			errors.Add( "invalid temporary directory path" );
		if( pwaValid && tempValid && ArePathsOverlapping( pwa, temp ) )
			errors.Add( OverlapErrorMessage );

		return (pwa, temp, errors);
	}

	public static bool HasVaultPathChanged( string? previousPwa, string newPwa )
	{
		string prev = previousPwa?.Trim() ?? string.Empty;
		string next = newPwa.Trim();
		if( prev.Length == 0 )
			return next.Length > 0;

		string normPrev = IsValidDirectoryPath( prev ) ? NormalizeDirectoryPath( prev ) : Path.TrimEndingDirectorySeparator( prev );
		string normNext = IsValidDirectoryPath( next ) ? NormalizeDirectoryPath( next ) : Path.TrimEndingDirectorySeparator( next );
		return !string.Equals( normPrev, normNext, PwaPaths.PathComparison );
	}

	private static bool IsSameOrInside( string candidate, string root )
	{
		if( string.Equals( candidate, root, PwaPaths.PathComparison ) )
			return true;
		string prefix = root.EndsWith( Path.DirectorySeparatorChar )
			? root
			: root + Path.DirectorySeparatorChar;
		return candidate.StartsWith( prefix, PwaPaths.PathComparison );
	}

	private static string ResolveExistingSymlinkPrefix( string fullPath, int depth = 0 )
	{
		if( depth >= 32 )
			return fullPath;
		try
		{
			string? root = Path.GetPathRoot( fullPath );
			if( string.IsNullOrEmpty( root ) )
				return fullPath;

			string relative = fullPath[ root.Length.. ];
			string[] segments = relative.Split(
				[ Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar ],
				StringSplitOptions.RemoveEmptyEntries );
			if( segments.Length == 0 )
				return fullPath;

			string current = root;
			for( int i = 0; i < segments.Length; i++ )
			{
				string next = Path.Combine( current, segments[ i ] );
				if( TryResolveLinkTarget( next ) is { } resolvedTarget )
				{
					current = ResolveExistingSymlinkPrefix( Path.GetFullPath( resolvedTarget ), depth + 1 );
					continue;
				}

				if( !Directory.Exists( next ) && !File.Exists( next ) )
				{
					current = next;
					for( int j = i + 1; j < segments.Length; j++ )
						current = Path.Combine( current, segments[ j ] );
					return Path.GetFullPath( current );
				}

				current = next;
			}

			return Path.GetFullPath( current );
		}
		catch
		{
			return fullPath;
		}
	}

	private static string? TryResolveLinkTarget( string path )
	{
		try
		{
			if( Directory.ResolveLinkTarget( path, returnFinalTarget: true ) is { } dirTarget )
				return dirTarget.FullName;
		}
		catch
		{
		}

		try
		{
			if( File.ResolveLinkTarget( path, returnFinalTarget: true ) is { } fileTarget )
				return fileTarget.FullName;
		}
		catch
		{
		}

		return null;
	}
}
