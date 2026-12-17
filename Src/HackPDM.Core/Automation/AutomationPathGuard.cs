using HackPDM.Core.Pdm;

namespace HackPDM.Core.Automation;

/// <summary>Validates automation screenshot save paths against symlinks/reparse points and enforces overwrite policy.</summary>
internal static class AutomationPathGuard
{
	public static string ValidateScreenshotSavePath( string rawPath )
	{
		if( string.IsNullOrWhiteSpace( rawPath ) ) {
			throw AutomationException.Invalid( "'save_path' must not be empty or whitespace" );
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
		policy.ThrowIfRefused( "ui.screenshot.save_path", isReadOnly: false, isDestructive: false, "ui.screenshot" );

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

		string validated = ValidateScreenshotSavePath( savePath );
		string directory = Path.GetDirectoryName( validated )!;
		Directory.CreateDirectory( directory );

		if( policy.AllowDestructive ) {
			await File.WriteAllBytesAsync( validated, png, token ).ConfigureAwait( false );
			return;
		}

		try {
			await using FileStream stream = new(
				validated, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 16 * 1024, useAsync: true );
			await stream.WriteAsync( png.AsMemory(), token ).ConfigureAwait( false );
		} catch( IOException ) when( File.Exists( validated ) ) {
			policy.ThrowIfRefused(
				"ui.screenshot.save_path.overwrite",
				isReadOnly: false,
				isDestructive: true,
				"ui.screenshot.save_path",
				"ui.screenshot" );
			throw;
		}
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