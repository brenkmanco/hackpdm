using System.Diagnostics.CodeAnalysis;

using HackPDM.Core.Configuration;

namespace HackPDM.Core.Pdm;

/// <summary>Shared safe file-system and stream helpers.</summary>
public static class FileOps
{
	public static void TryDelete( string? path )
		=> AtomicFileStore.TryDelete( path );

	/// <inheritdoc cref="AtomicFileStore.WriteAtomic(string, ReadOnlySpan{byte}, bool, UnixFileMode?, Action{string}?)"/>
	public static void WriteAtomic( string path, ReadOnlySpan<byte> bytes, bool flushToDisk = false, UnixFileMode? unixMode = null )
		=> AtomicFileStore.WriteAtomic( path, bytes, flushToDisk, unixMode );

	/// <inheritdoc cref="AtomicFileStore.WriteAtomicAsync"/>
	public static Task WriteAtomicAsync( string path, byte[] bytes, UnixFileMode? unixMode = null, CancellationToken token = default )
		=> AtomicFileStore.WriteAtomicAsync( path, bytes, unixMode: unixMode, token: token );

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

	internal static void SetReadOnly( string? path, bool readOnly )
	{
		if( string.IsNullOrEmpty( path ) )
			return;
		if( !readOnly )
		{
			ClearReadOnlyIfPresent( path );
			return;
		}
		if( !File.Exists( path ) )
			return;
		try
		{
			FileAttributes attributes = File.GetAttributes( path );
			if( ( attributes & FileAttributes.ReadOnly ) == 0 )
				File.SetAttributes( path, attributes | FileAttributes.ReadOnly );
		}
		catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException )
		{
			HackLogger.Warn( nameof( FileOps ), $"Could not set read-only on '{path}': {ex.Message}", ex );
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
			PrepareDestination( target );
			AtomicFileStore.WriteAtomic( target, file.FileContents );

			FinalizePlacement( file, target );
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
				PrepareDestination( targetPath );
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
				PrepareDestination( targetPath );
			}, token ).ConfigureAwait( false );

			await AtomicFileStore.WriteAtomicAsync( targetPath, bytes, token: token ).ConfigureAwait( false );
			FinalizePlacement( file, targetPath );
			return true;
		}
		catch( Exception e ) when( e is UnauthorizedAccessException or IOException or ArgumentException )
		{
			HackLogger.Error( nameof( LocalFileWriter ), $"Failed placing '{file.Name}': {e.Message}", e );
			return false;
		}
	}

	private static void PrepareDestination( string targetPath )
	{
		AtomicFileStore.EnsureDirectory( targetPath );
		FileOps.ClearReadOnlyIfPresent( targetPath );
	}

	private static void FinalizePlacement( HackFile file, string targetPath )
	{
		file.FullPath = targetPath;
		file.Info = null;
		file.ApplyModifiedDateToLocal();
		file.ApplyNonOwnerReadOnly();
	}

	internal static string? LocalTargetPath( HackFile file )
		=> file.DirectoryName is null || !IsSingleSafeFileName( file.Name )
			? null
			: PwaPaths.ResolveVaultSubpath( file.DirectoryName, file.Name, allowRoot: false );
}
