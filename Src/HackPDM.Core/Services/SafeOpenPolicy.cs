using HackPDM.Core.Pdm;

namespace HackPDM.Core.Services;

/// <summary>
/// Enforces vault/temporary-directory containment, non-symlink checks, executable/launcher
/// extension blocking, and Unix execute-bit checks (exempting CAD formats for CIFS/FAT mounts).
/// </summary>
public static class SafeOpenPolicy
{
	private static readonly HashSet<string> BlockedExtensions = new( StringComparer.OrdinalIgnoreCase )
	{
		".desktop",
		".sh",
		".bash",
		".zsh",
		".fish",
		".command",
		".app",
		".appimage",
		".run",
		".bin",
		".elf",
		".exe",
		".dll",
		".ocx",
		".sys",
		".bat",
		".cmd",
		".com",
		".pif",
		".scr",
		".msi",
		".msp",
		".mst",
		".msc",
		".ps1",
		".psm1",
		".psd1",
		".vbs",
		".vbe",
		".vb",
		".js",
		".jse",
		".wsf",
		".wsh",
		".hta",
		".jar",
		".py",
		".pyw",
		".rb",
		".pl",
		".lnk",
		".url",
		".webloc",
		".reg",
		".inf",
		".workflow",
		".action",
		".dmg",
		".pkg",
		".deb",
		".rpm",
		".flatpakref",
		".snap",
		".gadget",
		".cpl",
		".scf",
		".sct",
		".chm",
		".appref-ms",
		".application",
	};

	private static readonly HashSet<string> CadExtensions = new( StringComparer.OrdinalIgnoreCase )
	{
		".sldprt",
		".sldasm",
		".slddrw",
		".sldlfp",
		".sldblk",
		".prtdot",
		".asmdot",
		".drwdot",
		".sldmat",
		".sldclr",
		".step",
		".stp",
		".iges",
		".igs",
		".dxf",
		".dwg",
		".stl",
		".3mf",
		".x_t",
		".x_b",
		".sat",
		".obj",
		".amf",
		".ipt",
		".iam",
		".idw",
		".prt",
		".asm",
		".drw",
		".catpart",
		".catproduct",
		".catdrawing",
	};

	public static bool IsBlockedExtension( string? pathOrName )
	{
		if( string.IsNullOrWhiteSpace( pathOrName ) )
			return false;
		string ext = Path.GetExtension( pathOrName );
		if( ext.Length > 0 && BlockedExtensions.Contains( ext ) )
			return true;
		string trimmed = pathOrName.TrimEnd( ' ', '.' );
		if( trimmed.Length != pathOrName.Length )
		{
			string trimmedExt = Path.GetExtension( trimmed );
			return trimmedExt.Length > 0 && BlockedExtensions.Contains( trimmedExt );
		}
		return false;
	}

	public static bool IsCadExtension( string? pathOrName )
	{
		if( string.IsNullOrWhiteSpace( pathOrName ) )
			return false;
		return CadExtensions.Contains( Path.GetExtension( pathOrName ) );
	}

	public static bool IsInsideVaultOrTemp( string? rawPath, bool allowRoot, out string? normalizedPath, out string? error )
	{
		normalizedPath = null;
		error = null;

		if( string.IsNullOrWhiteSpace( rawPath ) || ShellLauncher.HasControlChars( rawPath ) )
		{
			error = "Path is empty or contains invalid control characters.";
			return false;
		}
		if( !Path.IsPathFullyQualified( rawPath ) )
		{
			error = "Path must be absolute.";
			return false;
		}
		if( rawPath.StartsWith( '-' ) )
		{
			error = "Path must not start with '-'.";
			return false;
		}
		if( PwaPaths.IsReparsePointOrSymlink( rawPath ) )
		{
			error = "Path must not be a symbolic link or reparse point.";
			return false;
		}
		bool insideVault = PwaPaths.IsInsideDirectory( rawPath, PwaPaths.Vault, allowRoot );
		bool insideTemp = !insideVault && PwaPaths.IsInsideDirectory( rawPath, PdmConstants.TemporaryPath, allowRoot );
		if( !insideVault && !insideTemp )
		{
			error = "Path must be inside the vault or temporary directory and must not traverse symlinks.";
			return false;
		}
		if( !ShellLauncher.TryNormalizeLocalPath( rawPath, out string normalized ) )
		{
			error = "Path could not be normalized safely.";
			return false;
		}
		if( PwaPaths.IsReparsePointOrSymlink( normalized ) )
		{
			error = "Path must not be a symbolic link or reparse point.";
			return false;
		}
		normalizedPath = normalized;
		return true;
	}

	public static bool HasDisallowedUnixExecuteBit( string path )
	{
		if( OperatingSystem.IsWindows() || IsCadExtension( path ) )
			return false;
		try
		{
			UnixFileMode mode = File.GetUnixFileMode( path );
			return ( mode & ( UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute ) ) != 0;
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

	public static bool CanOpenFile( string? rawPath, out string normalizedPath, out string error )
	{
		normalizedPath = "";
		if( !IsInsideVaultOrTemp( rawPath, allowRoot: false, out string? insidePath, out string? containError ) )
		{
			error = containError ?? "Refused opening path outside allowed directories.";
			return false;
		}
		if( IsBlockedExtension( rawPath ) || IsBlockedExtension( insidePath ) )
		{
			string trimmed = ( rawPath ?? insidePath! ).TrimEnd( ' ', '.' );
			error = $"Refused opening executable or launcher file type '{Path.GetExtension( trimmed )}'.";
			return false;
		}
		if( File.Exists( insidePath ) && HasDisallowedUnixExecuteBit( insidePath! ) )
		{
			error = "Refused opening file with Unix execute permission set.";
			return false;
		}
		normalizedPath = insidePath!;
		error = "";
		return true;
	}

	public static bool CanOpenFolder( string? rawPath, out string normalizedPath, out string error )
	{
		normalizedPath = "";
		if( !IsInsideVaultOrTemp( rawPath, allowRoot: true, out string? insidePath, out string? containError ) )
		{
			error = containError ?? "Refused opening folder outside allowed directories.";
			return false;
		}
		normalizedPath = insidePath!;
		error = "";
		return true;
	}
}
