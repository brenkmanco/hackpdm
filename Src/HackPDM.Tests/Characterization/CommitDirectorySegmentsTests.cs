namespace HackPDM.Tests.Characterization;

/// <summary>Which server directories a local file belongs in (no server needed).</summary>
[Collection( SharedStateCollection.Name )]
public class CommitDirectorySegmentsTests
{
	[Theory]
	[InlineData( new[] { "Projects", "Parts", "bracket.txt" }, new[] { "Projects", "Parts" } )]
	[InlineData( new[] { "readme.txt" }, new string[ 0 ] )]
	public void DirectorySegments_ExtractsOnlyFoldersInsideWorkingFolder( string[] parts, string[] expected )
	{
		using PwaScope pwa = new( create: true );
		HackFile hack = new( Path.Combine( [ pwa.Absolute, .. parts ] ) );
		Assert.Equal( expected, OpCommit.DirectorySegments( hack ).Cast<string>() );
	}

	[Fact]
	public void DirectorySegments_FileOutsideWorkingFolder_ThrowsInvalidOperationException()
	{
		using PwaScope pwa = new( create: true );
		HackFile hack = new( Path.Combine( Path.GetTempPath(), "elsewhere", "x.txt" ) );
		Assert.Throws<InvalidOperationException>( () => OpCommit.DirectorySegments( hack ) );
	}

	[Fact]
	public void DirectorySegments_UnsetWorkingFolder_ThrowsInvalidOperationException()
	{
		using PwaScope pwa = new( create: true );
		HackFile hack = new( Path.Combine( pwa.Absolute, "readme.txt" ) );
		string previous = HackDefaults.Instance.PwaPathAbsolute;
		try
		{
			HackDefaults.Instance.PwaPathAbsolute = "";
			Assert.Throws<InvalidOperationException>( () => OpCommit.DirectorySegments( hack ) );
		}
		finally
		{
			HackDefaults.Instance.PwaPathAbsolute = previous;
		}
	}

	[SymlinkFact]
	public void DirectorySegments_SymlinkEscapeDirectory_ThrowsInvalidOperationException()
	{
		using SymlinkVaultScope scope = new( "commit-dir-symlink" );
		scope.RequireLinkDir( "EscapeDir", scope.Outside );
		string escapedFile = scope.WriteOutside( "secret.txt", "data" );
		_ = escapedFile;
		HackFile hack = new( Path.Combine( scope.Vault, "EscapeDir", "secret.txt" ) );
		Assert.Throws<InvalidOperationException>( () => OpCommit.DirectorySegments( hack ) );
	}
}
