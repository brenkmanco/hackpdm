namespace HackPDM.Tests.Characterization;

/// <summary>Pins what each <see cref="HackFile"/> construction path populates.</summary>
[Collection( SharedStateCollection.Name )]
public sealed class HackFileConstructionTests : IDisposable
{
	private const string HelloSha1 = "aaf4c61ddcc5e8a2dabede0f3b482cd9aea9434d";
	private readonly PwaScope _pwa = new( create: true );
	public void Dispose() => _pwa.Dispose();

	private string CreateFile( string content = "hello" )
	{
		string dir = Directory.CreateDirectory( Path.Combine( _pwa.Absolute, "Projects", "Parts" ) ).FullName;
		string path = Path.Combine( dir, "bracket.txt" );
		File.WriteAllText( path, content );
		return path;
	}

	[Fact]
	public void FromExistingPath_FillsFileInfoChecksumAndRelativePath()
	{
		string path = CreateFile();
		HackFile hack = new( path );

		Assert.Equal( "bracket.txt", hack.Name );
		Assert.Equal( path, hack.FullPath );
		Assert.Equal( Path.GetDirectoryName( path ), hack.DirectoryName );
		Assert.Equal( ".txt", hack.TypeExt );
		Assert.Equal( 5, hack.FileSize );
		Assert.NotNull( hack.Info );
		Assert.Equal( HelloSha1, hack.Checksum?.ToLowerInvariant() );
		Assert.Equal( Path.Combine( "root", "Projects", "Parts" ), hack.RelativePath );
	}

	[Fact]
	public void FromMissingPath_BuildsWithoutSizeOrChecksum()
	{
		string path = Path.Combine( _pwa.Absolute, "missing.txt" );
		HackFile hack = new( path );

		Assert.Equal( "missing.txt", hack.Name );
		Assert.Equal( path, hack.FullPath );
		Assert.Null( hack.FileSize );
		Assert.Null( hack.Checksum );
		Assert.Equal( default, hack.ModifiedDate );
		Assert.False( hack.Exists );
	}

	[Fact]
	public void Equality_IsThePath_AndMatchesTheHash()
	{
		string path = CreateFile();
		HackFile hashed = new( path );
		HackFile unhashed = HackFile.GetFromPath( path, computeChecksum: false )!;

		Assert.Equal( hashed, unhashed );
		Assert.Equal( hashed.GetHashCode(), unhashed.GetHashCode() );
		Assert.Single( new HashSet<HackFile> { hashed, unhashed } );

		string copy = Path.Combine( Path.GetDirectoryName( path )!, "copy" + Path.GetExtension( path ) );
		File.Copy( path, copy );
		Assert.NotEqual( hashed, new HackFile( copy ) );
	}

	[Fact]
	public void GetFromPath_MissingFile_WithoutFileInfo_Works()
	{
		string missing = Path.Combine( _pwa.Absolute, "Projects", "missing.txt" );
		HackFile hack = HackFile.GetFromPath( missing, initWithFileInfo: false )!;
		Assert.Equal( "missing.txt", hack.Name );
		Assert.Equal( Path.Combine( "root", "Projects" ), hack.RelativePath );
	}

	[Fact]
	public void GetFromPath_WithoutFileInfo_DoesNotHashButSetsRelativePath()
	{
		HackFile? hack = HackFile.GetFromPath( CreateFile(), initWithFileInfo: false );
		Assert.NotNull( hack );
		Assert.Equal( "bracket.txt", hack.Name );
		Assert.Null( hack.Info );
		Assert.Null( hack.Checksum );
		Assert.Equal( Path.Combine( "root", "Projects", "Parts" ), hack.RelativePath );
	}

	[Fact]
	public void FromFileInfo_WithoutChecksum_HashesOnDemand()
	{
		HackFile hack = new( new FileInfo( CreateFile() ), computeChecksum: false );
		Assert.Null( hack.Checksum );
		Assert.Equal( Path.Combine( "Projects", "Parts", "bracket.txt" ), hack.RelativePath );
		Assert.Equal( HelloSha1, hack.GetChecksum()?.ToLowerInvariant() );
	}

	[Fact]
	public void FromNullFileInfo_IsEmpty()
	{
		HackFile hack = new( (FileInfo?)null );
		Assert.Null( hack.Name );
		Assert.Null( hack.FullPath );
		Assert.Null( hack.Info );
	}

	[Fact]
	public void FromFields_UsesBasePathAsDirectoryName()
	{
		HackFile hack = new( "bracket.txt", fullPath: null, typeExt: ".txt",
			basePath: "dir", relativePath: "rel", hpVersionId: 10, hpEntryId: 42 );

		Assert.Equal( "bracket.txt", hack.Name );
		Assert.Equal( "dir", hack.DirectoryName );
		Assert.Equal( "rel", hack.RelativePath );
		Assert.Equal( 10, hack.HpVersionId );
		Assert.Equal( 42, hack.HpEntryId );
		Assert.Null( hack.Info );
	}
}
