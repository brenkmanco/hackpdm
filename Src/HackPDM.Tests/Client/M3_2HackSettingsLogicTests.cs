using HackPDM.Settings;

namespace HackPDM.Tests.Client;

public sealed class M3_2HackSettingsLogicTests : IDisposable
{
	private readonly TempDir _temp = new( "m32-hacksettings" );
	public void Dispose() => _temp.Dispose();

	private static IReadOnlyList<string> ValidateErrors( string pwa, string temp )
	{
		var (_, _, errors) = HackSettingsRules.ValidateFolders( pwa, temp );
		return errors;
	}

	[Fact]
	public void ValidateFolders_RejectsEqualNestedParentAndTrailingSlashOverlaps()
	{
		string vault = _temp.Combine( "vault" );
		string[] overlappingTemps =
		[
			vault, vault + Path.DirectorySeparatorChar, Path.Combine( vault, "temp" ),
			_temp.Path, _temp.Combine( "other", "..", "vault", "sub" ), Path.GetPathRoot( _temp.Path )!,
		];
		foreach( string temp in overlappingTemps )
			Assert.Contains( HackSettingsRules.OverlapErrorMessage, ValidateErrors( vault, temp ) );
	}

	[Fact]
	public void ValidateFolders_AllowsSiblingPrefixDirectories()
		=> Assert.Empty( ValidateErrors( _temp.Combine( "vault" ), _temp.Combine( "vault2" ) ) );

	[Fact]
	public void ValidateFolders_RejectsRelativeOrEmptyPaths()
	{
		Assert.Contains( "invalid pwa directory path", ValidateErrors( "relative/vault", _temp.Combine( "temp" ) ) );
		Assert.Contains( "invalid temporary directory path", ValidateErrors( _temp.Combine( "vault" ), "   " ) );
	}

	[Fact]
	public void HasVaultPathChanged_RespectsPlatformCaseSensitivityAndIgnoresTrailingSeparator()
	{
		string baseDir = _temp.Combine( "MyVault" );
		Assert.False( HackSettingsRules.HasVaultPathChanged( baseDir, baseDir + Path.DirectorySeparatorChar ) );
		Assert.True( HackSettingsRules.HasVaultPathChanged( "", baseDir ) );
		Assert.Equal( !OperatingSystem.IsWindows(), HackSettingsRules.HasVaultPathChanged( baseDir, _temp.Combine( "myvault" ) ) );
	}

	[Fact]
	public void ArePathsOverlapping_DetectsSymlinkPointingToVaultWhenSupported()
	{
		string realVault = _temp.SubDir( "real_vault" );
		string linkTemp = _temp.Combine( "link_temp" );
		if( !SymlinkVaultScope.TryLinkDirectory( linkTemp, realVault ) )
			return;
		Assert.True( HackSettingsRules.ArePathsOverlapping( realVault, linkTemp ) );
		Assert.True( HackSettingsRules.ArePathsOverlapping( realVault, Path.Combine( linkTemp, "sub" ) ) );
	}

	[Fact]
	public void ArePathsOverlapping_DetectsAncestorDirectorySymlinksForExistingAndMissingLeaves()
	{
		string caseRoot = _temp.SubDir( $"ancestor-{Guid.NewGuid():N}" );
		string realParent = Path.Combine( caseRoot, "real_parent" );
		string realVault = Path.Combine( realParent, "vault" );
		string linkParent = Path.Combine( caseRoot, "link_parent" );
		Directory.CreateDirectory( realVault );
		if( !SymlinkVaultScope.TryLinkDirectory( linkParent, realParent ) )
			return;

		string linkedVault = Path.Combine( linkParent, "vault" );
		Assert.True( HackSettingsRules.ArePathsOverlapping( realVault, linkedVault ) );
		Assert.True( HackSettingsRules.ArePathsOverlapping( realVault, Path.Combine( linkedVault, "sub2" ) ) );
		Assert.True( HackSettingsRules.ArePathsOverlapping( linkedVault, realVault ) );
	}
}
