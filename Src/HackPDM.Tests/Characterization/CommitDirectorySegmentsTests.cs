namespace HackPDM.Tests.Characterization;

/// <summary>Which server directories a local file belongs in (no server needed).</summary>
[Collection( SharedStateCollection.Name )]
public class CommitDirectorySegmentsTests
{
	[Theory]
	[InlineData( true, new[] { "Projects", "Parts", "bracket.txt" }, new[] { "Projects", "Parts" } )]
	[InlineData( true, new[] { "readme.txt" }, new string[ 0 ] )]
	[InlineData( false, new[] { "elsewhere", "x.txt" }, new string[ 0 ] )]
	public void DirectorySegments_ExtractsOnlyFoldersInsideWorkingFolder( bool insideVault, string[] parts, string[] expected )
	{
		using PwaScope pwa = new( create: true );
		string baseDir = insideVault ? pwa.Absolute : Path.GetTempPath();
		HackFile hack = new( Path.Combine( [ baseDir, .. parts ] ) );
		Assert.Equal( expected, OpCommit.DirectorySegments( hack ).Cast<string>() );
	}
}
