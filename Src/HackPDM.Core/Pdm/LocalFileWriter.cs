using System.Diagnostics.CodeAnalysis;

using HackPDM.Core.Configuration;

namespace HackPDM.Core.Pdm;

/// <summary>Shared safe file-system and stream helpers.</summary>
public static class FileOps
{
	internal static readonly EnumerationOptions ShallowEnumOptions = CreateEnumOptions( recurse: false );
	internal static readonly EnumerationOptions RecursiveEnumOptions = CreateEnumOptions( recurse: true );

	internal static int DiskParallelism => Math.Clamp( Environment.ProcessorCount, 2, 8 );

	public static void TryDelete( string? path ) => AtomicFileStore.TryDelete( path );

	public static void WriteAtomic(
		string path,
		ReadOnlySpan<byte> bytes,
		bool flushToDisk = false,
		UnixFileMode? unixMode = null )
		=> AtomicFileStore.WriteAtomic( path, bytes, flushToDisk, unixMode );

	public static Task WriteAtomicAsync(
		string path,
		byte[] bytes,
		UnixFileMode? unixMode = null,
		CancellationToken token = default )
		=> AtomicFileStore.WriteAtomicAsync( path, bytes, unixMode: unixMode, token: token );

	public static void ClearReadOnlyIfPresent( string path ) => SetReadOnly( path, readOnly: false );

	internal static void SetReadOnly( string? path, bool readOnly )
	{
		if( string.IsNullOrEmpty( path ) || !( readOnly ? File.Exists( path ) : Path.Exists( path ) ) )
			return;
		try
		{
			FileAttributes current = File.GetAttributes( path );
			FileAttributes updated = readOnly ? ( current | FileAttributes.ReadOnly ) : ( current & ~FileAttributes.ReadOnly );
			if( updated != current )
				File.SetAttributes( path, updated );
		}
		catch( Exception ex ) when(
			ex is FileNotFoundException or DirectoryNotFoundException or IOException or UnauthorizedAccessException )
		{
			if( readOnly && ex is IOException or UnauthorizedAccessException )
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
			foreach( string entry in Directory.EnumerateFileSystemEntries( directory, "*", RecursiveEnumOptions ) )
				ClearReadOnlyIfPresent( entry );
		}
		catch( Exception e ) when( e is IOException or UnauthorizedAccessException )
		{
		}
	}

	public static byte[] ToByteArrayZeroCopy( this MemoryStream stream )
		=> stream.TryGetBuffer( out ArraySegment<byte> seg )
			&& seg.Offset == 0 && seg.Array is { } arr && seg.Count == arr.Length
			? arr
			: stream.ToArray();

	private static EnumerationOptions CreateEnumOptions( bool recurse ) => new()
	{
		RecurseSubdirectories = recurse,
		IgnoreInaccessible = true,
		ReturnSpecialDirectories = false,
		AttributesToSkip = FileAttributes.ReparsePoint,
	};
}

/// <summary>Safely writes downloaded file contents into the working folder.</summary>
public static class LocalFileWriter
{
	internal static bool IsSingleSafeFileName( [NotNullWhen( true )] string? name )
		=> !string.IsNullOrWhiteSpace( name )
			&& name is not ( "." or ".." )
			&& name.IndexOfAny( [ '\\', '/' ] ) < 0
			&& !Path.IsPathRooted( name );

	public static long? Write( HackFile file ) => WriteInRoot( file, PwaPaths.Vault );

	internal static long? WriteInRoot( HackFile file, string? allowedRoot )
	{
		if( !TryPrepareWriteTarget( file, allowedRoot, out byte[] contents, out string target ) )
			return null;
		try
		{
			PrepareDestination( target );
			AtomicFileStore.WriteAtomic( target, contents );
			FinalizePlacement( file, target );
			return file.FileSize ?? contents.Length;
		}
		catch( Exception e ) when( e is UnauthorizedAccessException or IOException or ArgumentException or NotSupportedException )
		{
			HackLogger.Error( nameof( LocalFileWriter ), $"Failed writing '{file.Name}': {e.Message}", e );
			return null;
		}
	}

	public static Task<bool> WriteAsync( HackFile file )
	{
		if( file.FileContents is not null )
			return PlaceAsync( file, LocalTargetPath( file ), target => WriteBytesAsync( target, file.FileContents, default ) );
		HackLogger.Warn( nameof( LocalFileWriter ), $"{file.Name} file contents empty" );
		return Task.FromResult( false );
	}

	internal static async Task<long?> WriteInRootAsync( HackFile file, string? allowedRoot, CancellationToken token = default )
		=> TryPrepareWriteTarget( file, allowedRoot, out byte[] contents, out string target )
			&& await PlaceAsync( file, target, t => WriteBytesAsync( t, contents, token ) ).ConfigureAwait( false )
			? file.FileSize ?? contents.Length
			: null;

	public static Task<bool> WriteFromFileAsync( HackFile file, string sourcePath )
		=> PlaceMoveAsync( file, LocalTargetPath( file ), sourcePath );

	internal static Task<bool> WriteFromFileInRootAsync( HackFile file, string sourcePath, string allowedRoot )
		=> PlaceMoveAsync(
			file, ResolveTargetInRoot( file.DirectoryName, file.Name, allowedRoot, warnOnReject: false ), sourcePath );

	internal static string? LocalTargetPath( HackFile file )
		=> file.DirectoryName is null || !IsSingleSafeFileName( file.Name )
			? null
			: PwaPaths.ResolveVaultSubpath( file.DirectoryName, file.Name, allowRoot: false );

	private static bool TryPrepareWriteTarget( HackFile file, string? allowedRoot, out byte[] contents, out string target )
	{
		contents = [];
		target = string.Empty;
		if( file.FileContents is null || file.DirectoryName is not { Length: > 0 } dir || !IsSingleSafeFileName( file.Name ) )
		{
			HackLogger.Warn( nameof( LocalFileWriter ), $"{file.Name} missing contents, folder, or valid file name" );
			return false;
		}
		if( ResolveTargetInRoot( dir, file.Name, allowedRoot ) is not { } resolved )
			return false;
		contents = file.FileContents;
		target = resolved;
		return true;
	}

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
		=> PlaceAsync( file, targetPath, target => Task.Run( () =>
		{
			PrepareDestination( target );
			File.Move( sourcePath, target, overwrite: true );
		} ) );

	private static async Task WriteBytesAsync( string targetPath, byte[] bytes, CancellationToken token )
	{
		await Task.Run( () =>
		{
			token.ThrowIfCancellationRequested();
			PrepareDestination( targetPath );
		}, token ).ConfigureAwait( false );
		await AtomicFileStore.WriteAtomicAsync( targetPath, bytes, token: token ).ConfigureAwait( false );
	}

	private static async Task<bool> PlaceAsync( HackFile file, string? targetPath, Func<string, Task> write )
	{
		if( targetPath is null )
			return false;
		try
		{
			await write( targetPath ).ConfigureAwait( false );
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
}
