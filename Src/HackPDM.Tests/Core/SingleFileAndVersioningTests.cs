using System.Net;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using System.Xml.Linq;

namespace HackPDM.Tests.Core;

public sealed class SingleFileAndVersioningTests
{
	private const string ValidSha = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

	[Fact]
	public void Current_AndCurrentText_AreConsistentValidSemVer()
	{
		Version current = ClientUpdate.Current;
		string currentText = ClientUpdate.CurrentText;

		Assert.True( current >= new Version( 1, 1, 0, 0 ), $"Unexpected ClientUpdate.Current: {current}" );
		Assert.Equal( 0, current.Revision );
		Assert.False( string.IsNullOrWhiteSpace( currentText ) );
		Assert.True( ClientUpdate.CheckVersion( currentText, currentText ).IsAllowed );

		string expectedPrefix = $"{current.Major}.{current.Minor}.{Math.Max( 0, current.Build )}";
		string numericPart = StripSemVerSuffix( currentText );
		Assert.Equal( expectedPrefix, numericPart );
	}

	[Fact]
	public void ResolveVersionText_PrefersInformationalVersionAndFormatsFallbackCleanly()
	{
		Assembly coreAssembly = typeof( ClientUpdate ).Assembly;
		string resolved = ClientUpdate.ResolveVersionText( coreAssembly, new Version( 9, 8, 7, 0 ) );
		Assert.Equal( ClientUpdate.CurrentText, resolved );

		AssemblyBuilder noInfoAssembly = AssemblyBuilder.DefineDynamicAssembly(
			new AssemblyName( "HackPDM.Tests.NoInfoVersion" ),
			AssemblyBuilderAccess.Run );

		Assert.Equal( "2.3.4", ClientUpdate.ResolveVersionText( noInfoAssembly, new Version( 2, 3, 4, 0 ) ) );
		Assert.Equal( "2.3.4.5", ClientUpdate.ResolveVersionText( noInfoAssembly, new Version( 2, 3, 4, 5 ) ) );

		Assert.Throws<ArgumentNullException>( () => ClientUpdate.ResolveVersionText( null!, new Version( 1, 0, 0, 0 ) ) );
		Assert.Throws<ArgumentNullException>( () => ClientUpdate.ResolveVersionText( coreAssembly, null! ) );
	}

	[Fact]
	public async Task CheckGitHubLatestRelease_SelectsPlatformInstaller_WhenStandaloneExeAlsoPublished()
	{
		const string tag = "v9.9.9";
		const string baseDownload = "https://github.com/moonxbears/wyrmpdm/releases/download/v9.9.9/";
		string[] assetNames =
		[
			"HackPDM-9.9.9-win-x64-setup.exe",
			"HackPDM-9.9.9-win-x64-setup.exe.sha256",
			"HackPDM-9.9.9-win-x64.exe",
			"HackPDM-9.9.9-win-x64.exe.sha256",
			"HackPDM-9.9.9-win-x64.zip",
			"HackPDM-9.9.9-win-x64.zip.sha256",
			"HackPDM-9.9.9-linux-x64.tar.gz",
			"HackPDM-9.9.9-linux-x64.tar.gz.sha256",
			"HackPDM-9.9.9-osx-arm64.tar.gz",
			"HackPDM-9.9.9-osx-arm64.tar.gz.sha256",
			"HackPDM-9.9.9-osx-x64.tar.gz",
			"HackPDM-9.9.9-osx-x64.tar.gz.sha256",
		];

		StringBuilder assetsJson = new();
		assetsJson.Append( '[' );
		for( int i = 0; i < assetNames.Length; i++ ) {
			if( i > 0 ) {
				assetsJson.Append( ',' );
			}
			string name = assetNames[ i ];
			assetsJson.Append( $"{{\"name\":\"{name}\",\"browser_download_url\":\"{baseDownload}{name}\"}}" );
		}
		assetsJson.Append( ']' );

		string releaseJson =
			$"{{\"tag_name\":\"{tag}\",\"draft\":false,\"prerelease\":false,\"html_url\":\"https://github.com/moonxbears/wyrmpdm/releases/tag/{tag}\",\"assets\":{assetsJson}}}";

		string expectedSuffix = ClientUpdate.GetPlatformAssetSuffix();
		string expectedFileName = $"HackPDM-9.9.9{expectedSuffix}";
		using StubReleaseHandler handler = new( releaseJson, $"{ValidSha}  {expectedFileName}\n" );

		Result<UpdateInfo?> result = await ClientUpdate.CheckGitHubLatestReleaseWithHandlerAsync(
			"moonxbears/wyrmpdm",
			handler );

		Assert.True( result.Ok, result.Error );
		Assert.NotNull( result.Value );
		Assert.Equal( "9.9.9", result.Value!.Version );
		Assert.Equal( $"{baseDownload}{expectedFileName}", result.Value.DownloadUrl );
		Assert.Equal( ValidSha, result.Value.Sha256 );
		Assert.Equal( "GitHub Releases", result.Value.Source );
	}

	[Fact]
	public void DirectoryBuildProps_AndPackageAppxManifest_DefineAlignedCanonicalVersion()
	{
		string repoRoot = LocateRepositoryRoot();
		XDocument propsDoc = XDocument.Load( Path.Combine( repoRoot, "Directory.Build.props" ) );
		string? propsVersion = propsDoc
			.Descendants( "HackPdmVersion" )
			.Select( static element => element.Value.Trim() )
			.FirstOrDefault( static value => !string.IsNullOrEmpty( value ) );

		Assert.False( string.IsNullOrWhiteSpace( propsVersion ) );
		Assert.True( ClientUpdate.CheckVersion( propsVersion, propsVersion ).IsAllowed );

		string numericVersion = StripSemVerSuffix( propsVersion! );
		string expectedFourPart = $"{numericVersion}.0";

		XDocument manifestDoc = XDocument.Load( Path.Combine( repoRoot, "Src", "HackPDM", "Package.appxmanifest" ) );
		XElement? identity = manifestDoc
			.Descendants()
			.FirstOrDefault( static element => element.Name.LocalName == "Identity" );
		Assert.NotNull( identity );
		Assert.Equal( expectedFourPart, identity!.Attribute( "Version" )?.Value );

		Assert.True(
			ClientUpdate.Current >= Version.Parse( expectedFourPart ),
			$"Compiled version {ClientUpdate.Current} is older than Directory.Build.props version {expectedFourPart}." );
	}

	[Theory]
	[InlineData( "win-x64.pubxml", "win-x64" )]
	[InlineData( "win-x86.pubxml", "win-x86" )]
	[InlineData( "win-arm64.pubxml", "win-arm64" )]
	public void WindowsPublishProfiles_ConfigurePortableSingleFileUnpackaged( string fileName, string expectedRid )
	{
		string repoRoot = LocateRepositoryRoot();
		string profilePath = Path.Combine( repoRoot, "Src", "HackPDM", "Properties", "PublishProfiles", fileName );
		Assert.True( File.Exists( profilePath ), $"Missing publish profile: {profilePath}" );

		XDocument doc = XDocument.Load( profilePath );
		Assert.Equal( expectedRid, ReadXmlElement( doc, "RuntimeIdentifier" ) );
		Assert.Equal( "true", ReadXmlElement( doc, "SelfContained" ), ignoreCase: true );
		Assert.Equal( "true", ReadXmlElement( doc, "PublishSingleFile" ), ignoreCase: true );
		Assert.Equal( "true", ReadXmlElement( doc, "IncludeNativeLibrariesForSelfExtract" ), ignoreCase: true );
		Assert.Equal( "true", ReadXmlElement( doc, "IncludeAllContentForSelfExtract" ), ignoreCase: true );
		Assert.Equal( "true", ReadXmlElement( doc, "EnableCompressionInSingleFile" ), ignoreCase: true );
		Assert.Equal( "None", ReadXmlElement( doc, "WindowsPackageType" ) );
	}

	[Fact]
	public void AppContextBaseDirectory_IsRootedAndUsableWithoutAssemblyLocation()
	{
		Assert.False( string.IsNullOrWhiteSpace( AppContext.BaseDirectory ) );
		Assert.True( Path.IsPathRooted( AppContext.BaseDirectory ) );
		Assert.True( Directory.Exists( AppContext.BaseDirectory ) );
	}

	private static string StripSemVerSuffix( string version )
	{
		string core = version.Trim();
		int plusIndex = core.IndexOf( '+' );
		if( plusIndex >= 0 ) {
			core = core[ ..plusIndex ];
		}
		int dashIndex = core.IndexOf( '-' );
		if( dashIndex >= 0 ) {
			core = core[ ..dashIndex ];
		}
		return core;
	}

	private static string? ReadXmlElement( XDocument doc, string localName )
		=> doc.Descendants().FirstOrDefault( element => element.Name.LocalName == localName )?.Value.Trim();

	private static string LocateRepositoryRoot()
	{
		DirectoryInfo? dir = new( AppContext.BaseDirectory );
		while( dir is not null ) {
			if( File.Exists( Path.Combine( dir.FullName, "HackPDM.sln" ) ) ) {
				return dir.FullName;
			}
			dir = dir.Parent;
		}
		throw new InvalidOperationException( "Could not locate HackPDM.sln from test base directory." );
	}

	private sealed class StubReleaseHandler( string releaseJson, string checksumBody ) : HttpMessageHandler
	{
		protected override Task<HttpResponseMessage> SendAsync( HttpRequestMessage request, CancellationToken cancellationToken )
		{
			Uri uri = request.RequestUri ?? throw new InvalidOperationException( "Missing request URI." );
			if( uri.AbsolutePath.EndsWith( "/releases/latest", StringComparison.Ordinal ) ) {
				return Task.FromResult( new HttpResponseMessage( HttpStatusCode.OK ) {
					Content = new StringContent( releaseJson, Encoding.UTF8, "application/json" ),
				} );
			}
			if( uri.AbsolutePath.EndsWith( ".sha256", StringComparison.OrdinalIgnoreCase ) ) {
				return Task.FromResult( new HttpResponseMessage( HttpStatusCode.OK ) {
					Content = new StringContent( checksumBody, Encoding.UTF8, "text/plain" ),
				} );
			}
			return Task.FromResult( new HttpResponseMessage( HttpStatusCode.NotFound ) );
		}
	}
}