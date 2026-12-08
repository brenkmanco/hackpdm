using System.Security.Cryptography;

namespace HackPDM.Tests.Operations;

public class ClientUpdateTests : IDisposable
{
	private static readonly string DummySha = new( 'a', 64 );
	private readonly TempDir _dir = new( "update-test" );
	public void Dispose() => _dir.Dispose();

	[Theory]
	[InlineData( "1.1.0.0", "1.0.0.27", false )]
	[InlineData( "1.1.0.0", "1.1", false )]
	[InlineData( "1.1.0.0", "1.1.0", false )]
	[InlineData( "1.1.0.0", "1.1.0.1", true )]
	[InlineData( "1.1.0.0", "1.2", true )]
	[InlineData( "1.1.0.0", "2.0.0", true )]
	[InlineData( "1.1.0.0", "", false )]
	[InlineData( "1.1.0.0", null, false )]
	[InlineData( "1.1.0.0", "not a version", false )]
	[InlineData( "1.1.0.0", " 1.2.0 ", true )]
	public void IsOutdated_ComparesWithTheServersMinimum( string current, string? required, bool outdated )
		=> Assert.Equal( outdated, ClientUpdate.IsOutdated( Version.Parse( current ), required ) );

	[Theory]
	[InlineData( "1.1.0.0", "1.1.0", true )]
	[InlineData( "1.1.0.0", "1.1", true )]
	[InlineData( "1.1.0.0", "==1.1.0", true )]
	[InlineData( "1.1.0.0", "1.0.0.27", false )]
	[InlineData( "1.1.0.0", "1.2.0", false )]
	[InlineData( "1.1.0.0", ">=1.1.0", true )]
	[InlineData( "1.1.0.0", ">= 1.0.0", true )]
	[InlineData( "1.1.0.0", ">1.1.0", false )]
	[InlineData( "1.2.0.0", ">1.1.0", true )]
	[InlineData( "1.1.0.0", "<=1.1.0", true )]
	[InlineData( "1.1.0.0", "<=1.3.0", true )]
	[InlineData( "1.1.0.0", "<1.1.0", false )]
	[InlineData( "2.0.0.0", "<2.0.0", false )]
	[InlineData( "1.1.0.0", ">=1.1.0, <2.0.0", true )]
	[InlineData( "1.9.5.0", ">=1.1.0, <2.0.0", true )]
	[InlineData( "1.0.9.0", ">=1.1.0, <2.0.0", false )]
	[InlineData( "2.0.0.0", ">=1.1.0, <2.0.0", false )]
	[InlineData( "1.2.0.0", ">=1.1.0 <=1.3.0", true )]
	[InlineData( "1.4.0.0", ">=1.1.0 <=1.3.0", false )]
	[InlineData( "1.1.0.0", "1.1.0 - 1.3.0", true )]
	[InlineData( "1.3.0.0", "1.1.0 - 1.3.0", true )]
	[InlineData( "1.0.9.0", "1.1.0 - 1.3.0", false )]
	[InlineData( "1.3.1.0", "1.1.0 - 1.3.0", false )]
	[InlineData( "1.1.0.0", "", true )]
	[InlineData( "1.1.0.0", null, true )]
	[InlineData( "1.1.0.0", "not-a-version", false )]
	[InlineData( "1.1.0.0", "2.0.0 - 1.0.0", false )]
	public void CheckVersion_SupportsExactAndWorkableRanges( string current, string? requirement, bool expectedAllowed )
	{
		Version v = Version.Parse( current );
		VersionCheckResult result = ClientUpdate.CheckVersion( v, requirement );
		Assert.Equal( expectedAllowed, result.IsAllowed );
		Assert.Equal( !expectedAllowed, ClientUpdate.IsVersionMismatch( v, requirement ) );
		if( !expectedAllowed )
			Assert.False( string.IsNullOrWhiteSpace( result.Reason ) );
	}

	[Fact]
	public void Current_IsTheBuildVersion()
	{
		Assert.True( ClientUpdate.Current >= new Version( 1, 1 ), ClientUpdate.Current.ToString() );
		Assert.StartsWith( $"{ClientUpdate.Current.Major}.{ClientUpdate.Current.Minor}.", ClientUpdate.CurrentText );
	}

	private (string Path, string Sha256) Installer( string name = "HackPDM-setup.exe" )
	{
		byte[] bytes = RandomNumberGenerator.GetBytes( 70_000 );
		return ( _dir.WriteBytes( $"published/{name}", bytes ), Convert.ToHexStringLower( SHA256.HashData( bytes ) ) );
	}

	private async Task AssertDownloadFailsEmptyAsync( string source, string expectedError )
	{
		string target = _dir.Combine( "out" );
		var got = await ClientUpdate.DownloadInstallerAsync( source, DummySha, target );
		Assert.False( got.Ok );
		Assert.Contains( expectedError, got.Error );
		Assert.Empty( Directory.EnumerateFileSystemEntries( target ) );
	}

	[Fact]
	public async Task Download_FromAPathOrFileUri_ChecksTheHash()
	{
		var (published, sha) = Installer();
		foreach( string source in new[] { published, new Uri( published ).AbsoluteUri } )
		{
			string target = _dir.Combine( Guid.NewGuid().ToString( "N" ) );
			var got = await ClientUpdate.DownloadInstallerAsync( source, sha.ToUpperInvariant(), target );
			Assert.True( got.Ok, got.Error );
			Assert.Equal( Path.Combine( target, "HackPDM-setup.exe" ), got.Value );
			Assert.Equal( File.ReadAllBytes( published ), File.ReadAllBytes( got.Value! ) );
		}
	}

	[Fact]
	public Task Download_WithTheWrongHash_LeavesNothing()
		=> AssertDownloadFailsEmptyAsync( Installer().Path, "does not match" );

	[Theory]
	[InlineData( null, "x" )]
	[InlineData( "", "x" )]
	[InlineData( "C:/setup.exe", null )]
	[InlineData( "C:/setup.exe", "" )]
	[InlineData( "C:/setup.exe", "abc" )]
	[InlineData( "C:/setup.exe", "zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz" )]
	public async Task Download_NeedsAPlaceAndAHash( string? source, string? sha256 )
		=> Assert.False( ( await ClientUpdate.DownloadInstallerAsync( source, sha256, _dir.Combine( "out" ) ) ).Ok );

	[Fact]
	public Task Download_OfAMissingFile_FailsCleanly()
		=> AssertDownloadFailsEmptyAsync( _dir.Combine( "nope.exe" ), "could not download" );

	[Theory]
	[InlineData( "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef  HackPDM-1.2.0-win-x64-setup.exe\n", "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef" )]
	[InlineData( "ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789", "abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789" )]
	[InlineData( "", null )]
	[InlineData( "not-a-hash  file.exe", null )]
	public void ParseSha256File_ExtractsValidDigest( string content, string? expected )
		=> Assert.Equal( expected, ClientUpdate.ParseSha256File( content ) );
}
