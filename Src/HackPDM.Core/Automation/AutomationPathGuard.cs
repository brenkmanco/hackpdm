using HackPDM.Core.Configuration;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;

namespace HackPDM.Core.Automation;

/// <summary>Validates automation screenshot save paths against containment, extensions, and symlinks/reparse points and enforces policy.</summary>
internal static class AutomationPathGuard
{
	public static string ValidateScreenshotSavePath( string rawPath )
	{
		if( string.IsNullOrWhiteSpace( rawPath ) || ShellLauncher.HasControlChars( rawPath ) ) {
			throw AutomationException.Invalid( "'save_path' must not be empty, whitespace, or contain control characters" );
		}
		if( !Path.IsPathFullyQualified( rawPath ) ) {
			throw AutomationException.Invalid( "'save_path' must be a fully qualified absolute path" );
		}
		if( Path.EndsInDirectorySeparator( rawPath ) ) {
			throw AutomationException.Invalid( "'save_path' must specify a .png file path, not a directory" );
		}
		if( !string.Equals( Path.GetExtension( rawPath ), ".png", StringComparison.OrdinalIgnoreCase ) ) {
			throw AutomationException.Invalid( "'save_path' must have a .png extension" );
		}

		string allowedRoot = AutomationOptions.ScreenshotDir;
		if( !PwaPaths.IsInsideDirectory( rawPath, allowedRoot, allowRoot: false ) ) {
			throw AutomationException.Invalid(
				$"'save_path' must be inside the allowed screenshot directory '{allowedRoot}' and must not traverse symlinks" );
		}

		string fullPath;
		try {
			fullPath = Path.GetFullPath( rawPath );
		} catch( Exception ex ) when( ex is ArgumentException or NotSupportedException or PathTooLongException ) {
			throw AutomationException.Invalid( $"'save_path' is not a valid path: {ex.Message}" );
		}

		string? directory = Path.GetDirectoryName( fullPath );
		string fileName = Path.GetFileName( fullPath );
		if( string.IsNullOrEmpty( directory ) || string.IsNullOrEmpty( fileName ) ) {
			throw AutomationException.Invalid( "'save_path' must specify a file path with a parent directory" );
		}
		if( !string.Equals( Path.GetExtension( fullPath ), ".png", StringComparison.OrdinalIgnoreCase ) ) {
			throw AutomationException.Invalid( "'save_path' must have a .png extension" );
		}
		if( !PwaPaths.IsInsideDirectory( fullPath, allowedRoot, allowRoot: false ) ) {
			throw AutomationException.Invalid(
				$"'save_path' must be inside the allowed screenshot directory '{allowedRoot}' and must not traverse symlinks" );
		}
		if( Directory.Exists( fullPath ) ) {
			throw AutomationException.Invalid( "'save_path' points to a directory, not a file" );
		}
		if( PwaPaths.IsReparsePointOrSymlink( fullPath ) ) {
			throw AutomationException.Invalid( "'save_path' must not be a symbolic link or reparse point" );
		}

		ValidateAncestorDirectoriesNotSymlinks( directory, Path.GetPathRoot( fullPath ) );
		return fullPath;
	}

	public static string EnforceScreenshotSavePolicy( AutomationPolicy policy, string rawSavePath )
	{
		ArgumentNullException.ThrowIfNull( policy );
		policy.ThrowIfRefused( "ui.screenshot.save_path", isReadOnly: false, isDestructive: true, "ui.screenshot" );

		string savePath = ValidateScreenshotSavePath( rawSavePath );
		if( File.Exists( savePath ) ) {
			policy.ThrowIfRefused(
				"ui.screenshot.save_path.overwrite",
				isReadOnly: false,
				isDestructive: true,
				"ui.screenshot.save_path",
				"ui.screenshot" );
		}
		return savePath;
	}

	public static async Task WriteScreenshotFileAsync(
		string savePath, byte[] png, AutomationPolicy policy, CancellationToken token )
	{
		ArgumentNullException.ThrowIfNull( png );
		ArgumentNullException.ThrowIfNull( policy );

		policy.ThrowIfRefused( "ui.screenshot.save_path", isReadOnly: false, isDestructive: true, "ui.screenshot" );
		string validated = ValidateScreenshotSavePath( savePath );
		string directory = Path.GetDirectoryName( validated )!;
		Directory.CreateDirectory( directory );
		validated = ValidateScreenshotSavePath( validated );

		UnixFileMode? unixMode = OperatingSystem.IsWindows() ? null : UnixFileMode.UserRead | UnixFileMode.UserWrite;
		await AtomicFileStore.WriteAtomicAsync( validated, png, unixMode: unixMode, token: token ).ConfigureAwait( false );
	}

	private static void ValidateAncestorDirectoriesNotSymlinks( string directory, string? root )
	{
		string? current = directory;
		while( !string.IsNullOrEmpty( current ) ) {
			if( !string.IsNullOrEmpty( root )
				&& string.Equals( current, root, PwaPaths.PathComparison ) ) {
				break;
			}
			if( !IsMacOsStandardSystemSymlink( current )
				&& Path.Exists( current )
				&& PwaPaths.IsReparsePointOrSymlink( current ) ) {
				throw AutomationException.Invalid( "'save_path' must not traverse a symbolic link or reparse point" );
			}
			string? parent = Path.GetDirectoryName( current );
			if( string.Equals( parent, current, PwaPaths.PathComparison ) ) {
				break;
			}
			current = parent;
		}
	}

	private static bool IsMacOsStandardSystemSymlink( string path )
	{
		return OperatingSystem.IsMacOS()
			&& path is "/var" or "/tmp" or "/etc";
	}
}