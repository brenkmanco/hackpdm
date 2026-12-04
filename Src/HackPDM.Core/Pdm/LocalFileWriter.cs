using System.Diagnostics.CodeAnalysis;

using HackPDM.Core.Configuration;

namespace HackPDM.Core.Pdm;

/// <summary>Shared safe file-system and stream helpers.</summary>
public static class FileOps
{
	public static void TryDelete( string? path )
	{
		if( string.IsNullOrEmpty( path ) )
			return;
		try
		{
			ClearReadOnlyIfPresent( path );
			File.Delete( path );
		}
		catch( Exception e ) when( e is IOException or UnauthorizedAccessException )
		{
		}
	}

	/// <summary>Writes <paramref name="bytes"/> to a unique temp file beside <paramref name="path"/>, then moves it over
	/// <paramref name="path"/>; the temp file is deleted if any step fails. <paramref name="unixMode"/> is applied to the
	/// temp file before the move.</summary>
	public static void WriteAtomic( string path, ReadOnlySpan<byte> bytes, bool flushToDisk = false, UnixFileMode? unixMode = null )
	{
		string tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
		try
		{
			using( FileStream stream = new( tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096 ) )
			{
				stream.Write( bytes );
				stream.Flush( flushToDisk );
			}
			MoveOver( tempPath, path, unixMode );
		}
		catch
		{
			TryDelete( tempPath );
			throw;
		}
	}

	/// <inheritdoc cref="WriteAtomic"/>
	public static async Task WriteAtomicAsync( string path, byte[] bytes, UnixFileMode? unixMode = null, CancellationToken token = default )
	{
		string tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
		try
		{
			FileStream stream = new( tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true );
			await using( stream.ConfigureAwait( false ) )
			{
				await stream.WriteAsync( bytes, token ).ConfigureAwait( false );
				await stream.FlushAsync( token ).ConfigureAwait( false );
			}
			MoveOver( tempPath, path, unixMode );
		}
		catch
		{
			TryDelete( tempPath );
			throw;
		}
	}

	private static void MoveOver( string tempPath, string path, UnixFileMode? unixMode )
	{
		if( unixMode is { } mode && !OperatingSystem.IsWindows() )
			File.SetUnixFileMode( tempPath, mode );
		File.Move( tempPath, path, overwrite: true );
	}

	public static void ClearReadOnlyIfPresent( string path )
	{
		if( string.IsNullOrEmpty( path ) || !Path.Exists( path ) )
			return;
		try
		{
			FileAttributes attributes = File.GetAttributes( path );
			if( ( attributes & FileAttributes.ReadOnly ) != 0 )
				File.SetAttributes( path, attributes & ~FileAttributes.ReadOnly );
		}
		catch( Exception e ) when( e is FileNotFoundException or DirectoryNotFoundException or IOException or UnauthorizedAccessException )
		{
		}
	}

	public static void ClearReadOnlyRecursive( string directory )
	{
		try
		{
			if( !Directory.Exists( directory ) )
				return;
			ClearReadOnlyIfPresent( directory );
			EnumerationOptions opts = new()
			{
				RecurseSubdirectories = true,
				IgnoreInaccessible = true,
				AttributesToSkip = FileAttributes.ReparsePoint,
			};
			foreach( string entry in Directory.EnumerateFileSystemEntries( directory, "*", opts ) )
				ClearReadOnlyIfPresent( entry );
		}
		catch( Exception e ) when( e is IOException or UnauthorizedAccessException )
		{
		}
	}

	public static byte[] ToByteArrayZeroCopy( this MemoryStream stream )
		=> stream.TryGetBuffer( out ArraySegment<byte> seg ) && seg.Offset == 0 && seg.Array is { } arr && seg.Count == arr.Length
			? arr
			: stream.ToArray();
}

/// <summary>Safely writes downloaded file contents into the working folder.</summary>
public static class LocalFileWriter
{
	internal static bool IsSingleSafeFileName( [NotNullWhen( true )] string? name )
		=> !string.IsNullOrWhiteSpace( name )
			&& name is not ( "." or ".." )
			&& name.IndexOfAny( [ '\\', '/' ] ) < 0
			&& !Path.IsPathRooted( name );

	public static long? Write( HackFile file )
		=> WriteInRoot( file, PwaPaths.Vault );

	internal static long? WriteInRoot( HackFile file, string? allowedRoot )
	{
		if( file.FileContents is null || file.DirectoryName is not { Length: > 0 } dir || !IsSingleSafeFileName( file.Name ) )
		{
			HackLogger.Warn( nameof( LocalFileWriter ), $"{file.Name} missing contents, folder, or valid file name" );
			return null;
		}
		try
		{
			string rawTarget = Path.Combine( dir, file.Name );
			if( !PwaPaths.IsInsideDirectory( rawTarget, allowedRoot ) )
			{
				HackLogger.Warn( nameof( LocalFileWriter ), $"Refused writing '{file.Name}' outside allowed root '{allowedRoot}'" );
				return null;
			}
			string target = Path.GetFullPath( rawTarget );
			Directory.CreateDirectory( Path.GetDirectoryName( target )! );
			FileOps.ClearReadOnlyIfPresent( target );
			FileOps.WriteAtomic( target, file.FileContents );

			file.FullPath = target;
			file.Info = null;
			file.ApplyModifiedDateToLocal();
			file.ApplyNonOwnerReadOnly();
			return file.FileSize ?? file.FileContents.Length;
		}
		catch( Exception e ) when( e is UnauthorizedAccessException or IOException or ArgumentException or NotSupportedException )
		{
			HackLogger.Error( nameof( LocalFileWriter ), $"Failed writing '{file.Name}': {e.Message}", e );
			return null;
		}
	}

	public static Task<bool> WriteAsync( HackFile file )
	{
		if( file.FileContents is null )
		{
			HackLogger.Warn( nameof( LocalFileWriter ), $"{file.Name} file contents empty" );
			return Task.FromResult( false );
		}
		return PlaceBytesAsync( file, LocalTargetPath( file ), file.FileContents );
	}

	internal static async Task<long?> WriteInRootAsync( HackFile file, string? allowedRoot, CancellationToken token = default )
	{
		if( file.FileContents is null || file.DirectoryName is not { Length: > 0 } dir || !IsSingleSafeFileName( file.Name ) )
		{
			HackLogger.Warn( nameof( LocalFileWriter ), $"{file.Name} missing contents, folder, or valid file name" );
			return null;
		}
		string? target = ResolveTargetInRoot( dir, file.Name, allowedRoot );
		if( target is null )
			return null;

		byte[] contents = file.FileContents;
		return await PlaceBytesAsync( file, target, contents, token ).ConfigureAwait( false )
			? file.FileSize ?? contents.Length
			: null;
	}

	public static Task<bool> WriteFromFileAsync( HackFile file, string sourcePath )
		=> PlaceMoveAsync( file, LocalTargetPath( file ), sourcePath );

	internal static Task<bool> WriteFromFileInRootAsync( HackFile file, string sourcePath, string allowedRoot )
		=> PlaceMoveAsync( file, ResolveTargetInRoot( file.DirectoryName, file.Name, allowedRoot, warnOnReject: false ), sourcePath );

	private static string? ResolveTargetInRoot( string? dir, string? name, string? allowedRoot, bool warnOnReject = true )
	{
		if( dir is not { Length: > 0 } || !IsSingleSafeFileName( name ) )
			return null;
		try
		{
			string rawTarget = Path.Combine( dir, name );
			if( PwaPaths.IsInsideDirectory( rawTarget, allowedRoot ) )
				return Path.GetFullPath( rawTarget );
			if( warnOnReject )
				HackLogger.Warn( nameof( LocalFileWriter ), $"Refused writing '{name}' outside allowed root '{allowedRoot}'" );
			return null;
		}
		catch
		{
			return null;
		}
	}

	private static Task<bool> PlaceMoveAsync( HackFile file, string? targetPath, string sourcePath )
	{
		if( targetPath is null )
			return Task.FromResult( false );

		return Task.Run( () =>
		{
			try
			{
				Directory.CreateDirectory( Path.GetDirectoryName( targetPath )! );
				FileOps.ClearReadOnlyIfPresent( targetPath );
				File.Move( sourcePath, targetPath, overwrite: true );
				FinalizePlacement( file, targetPath );
				return true;
			}
			catch( Exception e ) when( e is UnauthorizedAccessException or IOException or ArgumentException )
			{
				HackLogger.Error( nameof( LocalFileWriter ), $"Failed placing '{file.Name}': {e.Message}", e );
				return false;
			}
		} );
	}

	private static async Task<bool> PlaceBytesAsync( HackFile file, string? targetPath, byte[] bytes, CancellationToken token = default )
	{
		if( targetPath is null )
			return false;

		try
		{
			await Task.Run( () =>
			{
				token.ThrowIfCancellationRequested();
				Directory.CreateDirectory( Path.GetDirectoryName( targetPath )! );
				FileOps.ClearReadOnlyIfPresent( targetPath );
			}, token ).ConfigureAwait( false );

			if( !await WriteBytesAtomicAsync( targetPath, bytes, token ).ConfigureAwait( false ) )
				return false;

			FinalizePlacement( file, targetPath );
			return true;
		}
		catch( Exception e ) when( e is UnauthorizedAccessException or IOException or ArgumentException )
		{
			HackLogger.Error( nameof( LocalFileWriter ), $"Failed placing '{file.Name}': {e.Message}", e );
			return false;
		}
	}

	private static void FinalizePlacement( HackFile file, string targetPath )
	{
		file.FullPath = targetPath;
		file.Info = null;
		file.ApplyModifiedDateToLocal();
		file.ApplyNonOwnerReadOnly();
	}

	internal static string? LocalTargetPath( HackFile file )
	{
		if( file.DirectoryName is null || !IsSingleSafeFileName( file.Name ) )
			return null;
		string rawRoot = HackDefaults.Instance?.PwaPathAbsolute ?? "";
		if( string.IsNullOrWhiteSpace( rawRoot ) )
			return null;

		string relative = file.DirectoryName
			.Replace( '\\', Path.DirectorySeparatorChar )
			.Replace( '/', Path.DirectorySeparatorChar )
			.TrimStart( Path.DirectorySeparatorChar );
		if( Path.IsPathRooted( relative ) )
			return null;
		string combined = relative.Length == 0 ? file.Name : Path.Combine( relative, file.Name );
		if( PwaPaths.ContainsTraversalSegment( combined ) )
			return null;
		return PwaPaths.ResolveRelativeInRoot( rawRoot, combined, matchExistingCase: true, allowRoot: false );
	}

	private static async Task<bool> WriteBytesAtomicAsync( string path, byte[] bytes, CancellationToken token = default )
	{
		if( string.IsNullOrEmpty( path ) )
			throw new ArgumentException( "Empty path", nameof( path ) );
		ArgumentNullException.ThrowIfNull( bytes );

		try
		{
			await FileOps.WriteAtomicAsync( path, bytes, token: token ).ConfigureAwait( false );
			return true;
		}
		catch( Exception e ) when( e is UnauthorizedAccessException or IOException )
		{
			HackLogger.Error( nameof( LocalFileWriter ), $"Failed writing '{path}': {e.Message}", e );
			return false;
		}
	}
}
