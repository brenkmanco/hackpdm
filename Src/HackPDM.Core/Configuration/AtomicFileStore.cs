using System.Globalization;
using System.Text;

namespace HackPDM.Core.Configuration;

/// <summary>Atomic file write, backup, and safe-delete helpers shared across settings, credentials, checkpoints, and IPC discovery.</summary>
public static class AtomicFileStore
{
	public static void EnsureDirectory( string filePath )
	{
		if( Path.GetDirectoryName( filePath ) is { Length: > 0 } dir )
			Directory.CreateDirectory( dir );
	}

	public static void WriteAtomic(
		string path,
		string contents,
		Encoding? encoding = null,
		bool flushToDisk = false,
		UnixFileMode? unixMode = null,
		Action<string>? prepareTempFile = null )
		=> WriteAtomic(
			path,
			( encoding ?? Encoding.UTF8 ).GetBytes( contents ).AsSpan(),
			flushToDisk,
			unixMode,
			prepareTempFile );

	public static void WriteAtomic(
		string path,
		ReadOnlySpan<byte> bytes,
		bool flushToDisk = false,
		UnixFileMode? unixMode = null,
		Action<string>? prepareTempFile = null )
	{
		EnsureDirectory( path );
		string tempPath = CreateTempPath( path );
		try
		{
			FileStreamOptions options = CreateTempOptions( unixMode, asyncIo: false );
			using( FileStream stream = new( tempPath, options ) )
			{
				stream.Write( bytes );
				stream.Flush( flushToDisk );
			}
			FinalizeMove( tempPath, path, unixMode, prepareTempFile );
		}
		catch
		{
			TryDelete( tempPath );
			throw;
		}
	}

	public static async Task WriteAtomicAsync(
		string path,
		byte[] bytes,
		bool flushToDisk = false,
		UnixFileMode? unixMode = null,
		CancellationToken token = default )
	{
		EnsureDirectory( path );
		string tempPath = CreateTempPath( path );
		try
		{
			FileStreamOptions options = CreateTempOptions( unixMode, asyncIo: true );
			FileStream stream = new( tempPath, options );
			await using( stream.ConfigureAwait( false ) )
			{
				await stream.WriteAsync( bytes, token ).ConfigureAwait( false );
				if( flushToDisk )
					stream.Flush( flushToDisk: true );
				else
					await stream.FlushAsync( token ).ConfigureAwait( false );
			}
			FinalizeMove( tempPath, path, unixMode, prepareTempFile: null );
		}
		catch
		{
			TryDelete( tempPath );
			throw;
		}
	}

	public static void TryDelete( string? path )
	{
		if( string.IsNullOrEmpty( path ) )
			return;
		try
		{
			if( Path.Exists( path ) )
			{
				FileAttributes attrs = File.GetAttributes( path );
				if( ( attrs & FileAttributes.ReadOnly ) != 0 )
					File.SetAttributes( path, attrs & ~FileAttributes.ReadOnly );
			}
			File.Delete( path );
		}
		catch( Exception e ) when( e is IOException or UnauthorizedAccessException )
		{
		}
	}

	public static string? TryBackUp( string filePath, string suffix = "unreadable", bool useUtcTimestamp = false )
	{
		try
		{
			if( !File.Exists( filePath ) )
				return null;
			DateTime stamp = useUtcTimestamp ? DateTime.UtcNow : DateTime.Now;
			string backupPath = $"{filePath}.{suffix}-{stamp.ToString( "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture )}";
			if( File.Exists( backupPath ) )
				backupPath = $"{backupPath}-{Guid.NewGuid():N}";
			File.Copy( filePath, backupPath, overwrite: false );
			return backupPath;
		}
		catch( Exception e ) when( e is IOException or UnauthorizedAccessException )
		{
			return null;
		}
	}

	public static bool HasBackup( string filePath, string suffix = "unreadable" )
	{
		try
		{
			string? dir = Path.GetDirectoryName( filePath );
			string fileName = Path.GetFileName( filePath );
			if( string.IsNullOrEmpty( dir ) || !Directory.Exists( dir ) )
				return false;
			foreach( string _ in Directory.EnumerateFiles( dir, $"{fileName}.{suffix}-*" ) )
				return true;
		}
		catch( Exception e ) when( e is IOException or UnauthorizedAccessException )
		{
		}
		return false;
	}

	private static string CreateTempPath( string filePath )
	{
		string? dir = Path.GetDirectoryName( filePath );
		return string.IsNullOrEmpty( dir )
			? $"{filePath}.{Guid.NewGuid():N}.tmp"
			: Path.Combine( dir, $"{Path.GetFileName( filePath )}.{Guid.NewGuid():N}.tmp" );
	}

	private static FileStreamOptions CreateTempOptions( UnixFileMode? unixMode, bool asyncIo )
	{
		FileStreamOptions options = new()
		{
			Mode = FileMode.CreateNew,
			Access = FileAccess.Write,
			Share = FileShare.None,
			BufferSize = 4096,
			Options = asyncIo ? FileOptions.Asynchronous : FileOptions.None,
		};
		if( unixMode is { } mode && !OperatingSystem.IsWindows() )
			options.UnixCreateMode = mode;
		return options;
	}

	private static void FinalizeMove(
		string tempPath,
		string path,
		UnixFileMode? unixMode,
		Action<string>? prepareTempFile )
	{
		if( unixMode is { } mode && !OperatingSystem.IsWindows() )
			File.SetUnixFileMode( tempPath, mode );
		prepareTempFile?.Invoke( tempPath );
		File.Move( tempPath, path, overwrite: true );
	}
}
