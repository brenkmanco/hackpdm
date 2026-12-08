using System.Runtime.InteropServices;

namespace HackPDM.Tests.Compatibility;

/// <summary>
/// Cross-platform compatibility and adapter checks across Windows, Linux, and macOS.
/// </summary>
public sealed class PlatformCompatibilityTests : IDisposable
{
	private readonly TempDir _temp = new( "plat-compat" );
	public void Dispose() => _temp.Dispose();

	[Fact]
	public void OperatingSystem_Detection_IdentifiesCurrentPlatformWithoutCrashing()
	{
		bool isWindows = OperatingSystem.IsWindows();
		bool isLinux = OperatingSystem.IsLinux();
		bool isMacOS = OperatingSystem.IsMacOS();
		Assert.True( isWindows || isLinux || isMacOS );
		OSPlatform expected = isWindows ? OSPlatform.Windows : isLinux ? OSPlatform.Linux : OSPlatform.OSX;
		Assert.True( RuntimeInformation.IsOSPlatform( expected ) );
	}

	[Fact]
	public void CrossPlatformCredentialManager_FallbackEncryption_RoundTripsSecurely()
	{
		const string plainText = "SuperP@ssw0rd!#_2026_Unicode_\u2713";
		byte[] encrypted = CrossPlatformCredentialManager.Encrypt( plainText );
		Assert.NotNull( encrypted );
		Assert.NotEmpty( encrypted );
		Assert.Equal( plainText, CrossPlatformCredentialManager.Decrypt( encrypted ) );
	}

	[Fact]
	public void CrossPlatformCredentialManager_FallbackAdapter_WritesAndReadsOnAnyPlatform()
	{
		string file = _temp.Combine( "cred-rw.dat" );
		CrossPlatformCredentialManager.WriteFallback( "test_odoo_server_linux", "cad_engineer_linux", "VaultPassword456$!", file );
		Assert.True( File.Exists( file ) );
		Assert.Equal( ( "cad_engineer_linux", "VaultPassword456$!" ),
			CrossPlatformCredentialManager.ReadFallback( "test_odoo_server_linux", file ) );
	}

	[Fact]
	public void CrossPlatformCredentialManager_FallbackAdapter_MissingTargetReturnsNullGracefully()
	{
		string file = _temp.Combine( "cred-missing.dat" );
		Assert.Null( CrossPlatformCredentialManager.ReadFallback( "unknown_target", file ) );
		CrossPlatformCredentialManager.WriteFallback( "target_A", "userA", "passA", file );
		Assert.Null( CrossPlatformCredentialManager.ReadFallback( "target_B", file ) );
	}

	[Fact]
	public void CrossPlatformCredentialManager_ForceFallback_ExecutesEndToEnd()
	{
		string file = _temp.Combine( "cred-force.dat" );
		CrossPlatformCredentialManager.WriteCredential(
			"odoo.company.internal", "linux_worker", "SecretP@ss789", forceFallback: true, customFilePath: file );
		Assert.Equal( ( "linux_worker", "SecretP@ss789" ),
			CrossPlatformCredentialManager.ReadCredential( "odoo.company.internal", forceFallback: true, customFilePath: file ) );
	}

	[Theory]
	[InlineData( @"root\Mechanical\Gears\Pinion.sldprt" )]
	[InlineData( "root/Mechanical/Gears/Pinion.sldprt" )]
	[InlineData( @"root\Mechanical/Gears\Pinion.sldprt" )]
	public void PathNormalization_WindowsAndLinuxSeparators_ProducePlatformSeparators( string input )
		=> Assert.Equal( Path.Combine( "Mechanical", "Gears", "Pinion.sldprt" ), PwaPaths.ToRelative( input ) );

	[Fact]
	public void PathNormalization_NullInput_ReturnsNullGracefully()
	{
		Assert.Null( PwaPaths.ToAbsolute( null ) );
		Assert.Equal( "", PwaPaths.ToRelative( null ) );
	}

	[Fact]
	public void SolidWorksAdapter_OnAnyPlatform_ReturnsValidReaderWithoutThrowing()
	{
		ISwDocumentReader docMgr = SolidWorksUtil.DocMgr;
		Assert.NotNull( docMgr );
		if( !OperatingSystem.IsWindows() )
			Assert.IsType<SwFileReader>( docMgr );
		else
			Assert.True( docMgr is SwFileReader or SwDocMgr );

		Assert.Null( docMgr.GetDependencies( "not-a-solidworks-file.txt", noInterrupt: true ) );
	}

	[Fact]
	public void AppDataPaths_ResolveRootedDirectories()
	{
		Assert.True( Path.IsPathRooted( AppDataPaths.Config ) );
		Assert.True( Path.IsPathRooted( AppDataPaths.Data ) );
		Assert.EndsWith( AppDataPaths.FolderName, AppDataPaths.Config, StringComparison.Ordinal );
		Assert.EndsWith( AppDataPaths.FolderName, AppDataPaths.Data, StringComparison.Ordinal );
	}
}
