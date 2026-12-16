using HackPDM.Tests.Compatibility;

namespace HackPDM.Tests.Core;

public sealed class AtomicFileStoreTests : IDisposable
{
	private readonly TempDir _temp = new( "atomic-store" );

	public void Dispose() => this._temp.Dispose();

	[Fact]
	public void EnsureDirectory_CreatesNestedDirectories_AndIgnoresBareFileName()
	{
		string nestedFile = this._temp.Combine( "a", "b", "c", "settings.json" );
		string nestedDir = Path.GetDirectoryName( nestedFile )!;
		Assert.False( Directory.Exists( nestedDir ) );

		AtomicFileStore.EnsureDirectory( nestedFile );
		Assert.True( Directory.Exists( nestedDir ) );

		// Bare filename has empty directory part; should be a safe no-op.
		AtomicFileStore.EnsureDirectory( "bare-file.txt" );
		AtomicFileStore.EnsureDirectory( string.Empty );
	}

	[Fact]
	public void WriteAtomic_String_WritesUtf8WithoutBom_AndOverwritesAtomically()
	{
		string path = this._temp.Combine( "sub", "config.txt" );

		AtomicFileStore.WriteAtomic( path, "hello — world" );
		byte[] firstBytes = File.ReadAllBytes( path );
		Assert.Equal( "hello — world", Encoding.UTF8.GetString( firstBytes ) );
		Assert.False( firstBytes.AsSpan().StartsWith( Encoding.UTF8.Preamble ) );

		AtomicFileStore.WriteAtomic( path, "updated", flushToDisk: true );
		Assert.Equal( "updated", File.ReadAllText( path ) );
		Assert.Empty( Directory.GetFiles( Path.GetDirectoryName( path )!, "*.tmp" ) );
	}

	[Fact]
	public void WriteAtomic_String_RespectsCustomEncoding()
	{
		string path = this._temp.Combine( "utf16.txt" );
		AtomicFileStore.WriteAtomic( path, "abc", Encoding.Unicode );

		byte[] bytes = File.ReadAllBytes( path );
		Assert.Equal( Encoding.Unicode.GetBytes( "abc" ), bytes );
	}

	[Fact]
	public void WriteAtomic_Bytes_WritesEmptyAndBinaryPayloads()
	{
		string emptyPath = this._temp.Combine( "empty.bin" );
		AtomicFileStore.WriteAtomic( emptyPath, ReadOnlySpan<byte>.Empty );
		Assert.Empty( File.ReadAllBytes( emptyPath ) );

		string binPath = this._temp.Combine( "data.bin" );
		byte[] payload = [ 0x00, 0x7F, 0x80, 0xFF, 0x10, 0x20 ];
		AtomicFileStore.WriteAtomic( binPath, payload.AsSpan(), flushToDisk: true );
		Assert.Equal( payload, File.ReadAllBytes( binPath ) );
	}

	[Fact]
	public void WriteAtomic_InvokesPrepareTempFileBeforeOverwrite_AndCleansTempOnFailure()
	{
		string path = this._temp.WriteText( "target.json", "{\"v\":1}" );
		string? seenTempPath = null;

		AtomicFileStore.WriteAtomic(
			path,
			"{\"v\":2}",
			prepareTempFile: tempPath => {
				seenTempPath = tempPath;
				Assert.True( File.Exists( tempPath ) );
				Assert.EndsWith( ".tmp", tempPath, StringComparison.Ordinal );
				// Original target has not been replaced yet while prepareTempFile runs.
				Assert.Equal( "{\"v\":1}", File.ReadAllText( path ) );
			} );

		Assert.NotNull( seenTempPath );
		Assert.False( File.Exists( seenTempPath ) );
		Assert.Equal( "{\"v\":2}", File.ReadAllText( path ) );

		InvalidOperationException ex = Assert.Throws<InvalidOperationException>( () =>
			AtomicFileStore.WriteAtomic(
				path,
				"{\"v\":3}",
				prepareTempFile: _ => throw new InvalidOperationException( "boom" ) ) );
		Assert.Equal( "boom", ex.Message );
		Assert.Equal( "{\"v\":2}", File.ReadAllText( path ) );
		Assert.Empty( Directory.GetFiles( this._temp.Path, "*.tmp" ) );
	}

	[UnixFact]
	public void WriteAtomic_AppliesUnixFileModeOnUnix()
	{
		if( OperatingSystem.IsWindows() ) {
			return;
		}
		string path = this._temp.Combine( "secret.json" );
		UnixFileMode expected = UnixFileMode.UserRead | UnixFileMode.UserWrite;

		AtomicFileStore.WriteAtomic( path, "secret", unixMode: expected );
		Assert.Equal( expected, File.GetUnixFileMode( path ) );
	}

	[Fact]
	public async Task WriteAtomicAsync_WritesBytes_AndHonorsCancellationWithoutCorruptingTarget()
	{
		string path = this._temp.Combine( "async", "state.bin" );
		byte[] first = [ 1, 2, 3, 4 ];
		byte[] second = [ 5, 6, 7, 8, 9 ];

		await AtomicFileStore.WriteAtomicAsync( path, first, flushToDisk: false );
		Assert.Equal( first, File.ReadAllBytes( path ) );

		await AtomicFileStore.WriteAtomicAsync( path, second, flushToDisk: true );
		Assert.Equal( second, File.ReadAllBytes( path ) );
		Assert.Empty( Directory.GetFiles( Path.GetDirectoryName( path )!, "*.tmp" ) );

		await Assert.ThrowsAnyAsync<OperationCanceledException>( () =>
			AtomicFileStore.WriteAtomicAsync( path, [ 99 ], token: TestKit.Canceled ) );
		Assert.Equal( second, File.ReadAllBytes( path ) );
		Assert.Empty( Directory.GetFiles( Path.GetDirectoryName( path )!, "*.tmp" ) );
	}

	[Fact]
	public void TryDelete_RemovesNormalAndReadOnlyFiles_AndIgnoresMissingOrNull()
	{
		AtomicFileStore.TryDelete( null );
		AtomicFileStore.TryDelete( string.Empty );
		AtomicFileStore.TryDelete( this._temp.Combine( "does-not-exist.txt" ) );

		string normal = this._temp.WriteText( "normal.txt", "data" );
		AtomicFileStore.TryDelete( normal );
		Assert.False( File.Exists( normal ) );

		string readOnly = this._temp.WriteText( "readonly.txt", "locked-attr" );
		File.SetAttributes( readOnly, File.GetAttributes( readOnly ) | FileAttributes.ReadOnly );
		AtomicFileStore.TryDelete( readOnly );
		Assert.False( File.Exists( readOnly ) );

		// Trying to File.Delete a non-empty directory throws IOException/UnauthorizedAccessException and must be swallowed.
		string nonEmptyDir = this._temp.SubDir( "dir-with-file" );
		this._temp.WriteText( "dir-with-file/child.txt", "keep" );
		AtomicFileStore.TryDelete( nonEmptyDir );
		Assert.True( Directory.Exists( nonEmptyDir ) );
	}

	[Fact]
	public void TryBackUp_And_HasBackup_HandleMissingCollisionsAndSuffixes()
	{
		string missing = this._temp.Combine( "missing.json" );
		Assert.Null( AtomicFileStore.TryBackUp( missing ) );
		Assert.False( AtomicFileStore.HasBackup( missing ) );

		string file = this._temp.WriteText( "settings.json", "{\"broken\":true}" );
		Assert.False( AtomicFileStore.HasBackup( file ) );

		string? firstBackup = AtomicFileStore.TryBackUp( file, suffix: "corrupt", useUtcTimestamp: true );
		Assert.NotNull( firstBackup );
		Assert.True( File.Exists( firstBackup ) );
		Assert.Equal( "{\"broken\":true}", File.ReadAllText( firstBackup ) );
		Assert.True( AtomicFileStore.HasBackup( file, suffix: "corrupt" ) );
		Assert.False( AtomicFileStore.HasBackup( file, suffix: "other" ) );

		// Same-second collision creates a distinct GUID-disambiguated backup instead of overwriting.
		File.WriteAllText( file, "{\"broken\":2}" );
		string? secondBackup = AtomicFileStore.TryBackUp( file, suffix: "corrupt", useUtcTimestamp: true );
		Assert.NotNull( secondBackup );
		Assert.NotEqual( firstBackup, secondBackup );
		Assert.True( File.Exists( firstBackup ) );
		Assert.True( File.Exists( secondBackup ) );
		Assert.Equal( "{\"broken\":2}", File.ReadAllText( secondBackup ) );
	}
}