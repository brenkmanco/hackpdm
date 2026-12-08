using System.IO;

using HackPDM.Settings;

namespace HackPDM.Tests.Client;

public sealed class M3_2HackSettingsLogicTests : IDisposable
{
	private readonly string _tempRoot;

	public M3_2HackSettingsLogicTests()
	{
		_tempRoot = Path.Combine( Path.GetTempPath(), $"hackpdm-m32-hacksettings-{Guid.NewGuid():N}" );
		Directory.CreateDirectory( _tempRoot );
	}

	public void Dispose()
	{
		try
		{
			if( Directory.Exists( _tempRoot ) )
				Directory.Delete( _tempRoot, recursive: true );
		}
		catch
		{
		}
	}

	[Fact]
	public void ValidateFolders_RejectsEqualNestedParentAndTrailingSlashOverlaps()
	{
		string vault = Path.Combine( _tempRoot, "vault" );
		string vaultTrailing = vault + Path.DirectorySeparatorChar;
		string nestedTemp = Path.Combine( vault, "temp" );
		string parentTemp = _tempRoot;
		string dotEscapeTemp = Path.Combine( _tempRoot, "other", "..", "vault", "sub" );

		// Equal paths
		var (_, _, eqErrors) = HackSettingsRules.ValidateFolders( vault, vault );
		Assert.Contains( HackSettingsRules.OverlapErrorMessage, eqErrors );

		// Trailing separator equal
		var (_, _, trailErrors) = HackSettingsRules.ValidateFolders( vault, vaultTrailing );
		Assert.Contains( HackSettingsRules.OverlapErrorMessage, trailErrors );

		// Temp inside PWA
		var (_, _, insideErrors) = HackSettingsRules.ValidateFolders( vault, nestedTemp );
		Assert.Contains( HackSettingsRules.OverlapErrorMessage, insideErrors );

		// PWA inside Temp (Temp is parent of PWA)
		var (_, _, parentErrors) = HackSettingsRules.ValidateFolders( vault, parentTemp );
		Assert.Contains( HackSettingsRules.OverlapErrorMessage, parentErrors );

		// Relative dot segments resolving inside PWA
		var (_, _, dotErrors) = HackSettingsRules.ValidateFolders( vault, dotEscapeTemp );
		Assert.Contains( HackSettingsRules.OverlapErrorMessage, dotErrors );

		// Root directory as Temp or PWA overlaps with anything under root
		string root = Path.GetPathRoot( _tempRoot )!;
		var (_, _, rootErrors) = HackSettingsRules.ValidateFolders( vault, root );
		Assert.Contains( HackSettingsRules.OverlapErrorMessage, rootErrors );
	}

	[Fact]
	public void ValidateFolders_AllowsSiblingPrefixDirectories()
	{
		string vault = Path.Combine( _tempRoot, "vault" );
		string sibling = Path.Combine( _tempRoot, "vault2" );

		var (_, _, errors) = HackSettingsRules.ValidateFolders( vault, sibling );
		Assert.Empty( errors );
	}

	[Fact]
	public void ValidateFolders_RejectsRelativeOrEmptyPaths()
	{
		var (_, _, relErrors) = HackSettingsRules.ValidateFolders( "relative/vault", Path.Combine( _tempRoot, "temp" ) );
		Assert.Contains( "invalid pwa directory path", relErrors );

		var (_, _, emptyErrors) = HackSettingsRules.ValidateFolders( Path.Combine( _tempRoot, "vault" ), "   " );
		Assert.Contains( "invalid temporary directory path", emptyErrors );
	}

	[Fact]
	public void HasVaultPathChanged_RespectsPlatformCaseSensitivityAndIgnoresTrailingSeparator()
	{
		string baseDir = Path.Combine( _tempRoot, "MyVault" );
		string withTrailing = baseDir + Path.DirectorySeparatorChar;
		string differentCase = Path.Combine( _tempRoot, "myvault" );

		Assert.False( HackSettingsRules.HasVaultPathChanged( baseDir, withTrailing ) );
		Assert.True( HackSettingsRules.HasVaultPathChanged( "", baseDir ) );

		bool caseChanged = HackSettingsRules.HasVaultPathChanged( baseDir, differentCase );
		if( OperatingSystem.IsWindows() )
			Assert.False( caseChanged );
		else
			Assert.True( caseChanged );
	}

	[Fact]
	public void ArePathsOverlapping_DetectsSymlinkPointingToVaultWhenSupported()
	{
		string realVault = Path.Combine( _tempRoot, "real_vault" );
		string linkTemp = Path.Combine( _tempRoot, "link_temp" );
		Directory.CreateDirectory( realVault );

		try
		{
			Directory.CreateSymbolicLink( linkTemp, realVault );
		}
		catch
		{
			// Windows without Developer Mode / privileges may deny symlink creation; skip assertion gracefully.
			return;
		}

		Assert.True( HackSettingsRules.ArePathsOverlapping( realVault, linkTemp ) );
		Assert.True( HackSettingsRules.ArePathsOverlapping( realVault, Path.Combine( linkTemp, "sub" ) ) );
	}

	[Fact]
	public void ArePathsOverlapping_DetectsAncestorDirectorySymlinksForExistingAndMissingLeaves()
	{
		string caseRoot = Path.Combine( _tempRoot, $"ancestor-{Guid.NewGuid():N}" );
		string realParent = Path.Combine( caseRoot, "real_parent" );
		string realVault = Path.Combine( realParent, "vault" );
		string linkParent = Path.Combine( caseRoot, "link_parent" );
		Directory.CreateDirectory( realVault );

		try
		{
			try
			{
				Directory.CreateSymbolicLink( linkParent, realParent );
			}
			catch
			{
				// Windows without Developer Mode / privileges may deny symlink creation; skip assertion gracefully.
				return;
			}

			string linkedVault = Path.Combine( linkParent, "vault" );
			string linkedMissingChild = Path.Combine( linkedVault, "sub2" );

			Assert.True( HackSettingsRules.ArePathsOverlapping( realVault, linkedVault ) );
			Assert.True( HackSettingsRules.ArePathsOverlapping( realVault, linkedMissingChild ) );
			Assert.True( HackSettingsRules.ArePathsOverlapping( linkedVault, realVault ) );
		}
		finally
		{
			try
			{
				if( Directory.Exists( caseRoot ) )
					Directory.Delete( caseRoot, recursive: true );
			}
			catch
			{
			}
		}
	}
}
