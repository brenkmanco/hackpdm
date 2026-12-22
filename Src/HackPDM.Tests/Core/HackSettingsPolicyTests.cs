using System;
using System.Collections.Generic;
using System.IO;

using HackPDM.Core.Configuration;
using HackPDM.Core.Pdm;
using HackPDM.Tests.TestHelpers;

namespace HackPDM.Tests.Core;

public sealed class HackSettingsPolicyTests
{
	[Theory]
	[InlineData( null, false )]
	[InlineData( "", false )]
	[InlineData( "   ", false )]
	[InlineData( "relative/path", false )]
	[InlineData( @"relative\path", false )]
	[InlineData( ".", false )]
	public void IsValidDirectoryPath_RejectsNullEmptyAndRelativePaths( string? path, bool expected )
	{
		Assert.Equal( expected, HackSettingsPolicy.IsValidDirectoryPath( path ) );
	}

	[Fact]
	public void IsValidDirectoryPath_AcceptsFullyQualifiedPathAndRejectsNullChar()
	{
		using TempDir root = new( "hacksettings-valid" );
		string nested = root.Combine( "vault", "sub" );
		Assert.True( HackSettingsPolicy.IsValidDirectoryPath( nested ) );
		Assert.False( HackSettingsPolicy.IsValidDirectoryPath( Path.Combine( root.Path, "bad\0dir" ) ) );
	}

	[Theory]
	[InlineData( null )]
	[InlineData( "" )]
	[InlineData( "   " )]
	public void NormalizeDirectoryPath_ThrowsOnNullOrWhitespace( string? path )
	{
		Assert.ThrowsAny<ArgumentException>( () => HackSettingsPolicy.NormalizeDirectoryPath( path! ) );
	}

	[Fact]
	public void NormalizeDirectoryPath_TrimsTrailingSeparatorsAndCollapsesSegments()
	{
		using TempDir root = new( "hacksettings-norm" );
		string target = root.SubDir( "vault", "sub" );
		string unnormalized = Path.Combine( target, "inner", "..", ".." ) + Path.DirectorySeparatorChar;
		string expected = Path.TrimEndingDirectorySeparator( Path.GetFullPath( root.Combine( "vault" ) ) );

		Assert.Equal( expected, HackSettingsPolicy.NormalizeDirectoryPath( unnormalized ) );
	}

	[SymlinkFact]
	public void NormalizeDirectoryPath_ResolvesExistingSymlinkPrefixWhenSupported()
	{
		using TempDir root = new( "hacksettings-symlink" );
		string realTarget = root.SubDir( "real-vault" );
		string linkPath = root.Combine( "linked-vault" );
		SymlinkVaultScope.RequireDirectoryLink( linkPath, realTarget );

		string candidate = Path.Combine( linkPath, "nested", "folder" );
		string expected = Path.Combine( Path.TrimEndingDirectorySeparator( Path.GetFullPath( realTarget ) ), "nested", "folder" );
		Assert.Equal( expected, HackSettingsPolicy.NormalizeDirectoryPath( candidate ) );
	}

	[Fact]
	public void ArePathsOverlapping_DetectsSameChildParentButNotSiblings()
	{
		using TempDir root = new( "hacksettings-overlap" );
		string pwa = root.SubDir( "vault" );
		string inside = root.SubDir( "vault", "temp" );
		string parent = root.Path;
		string siblingPrefix = root.SubDir( "vault-temp" );

		Assert.True( HackSettingsPolicy.ArePathsOverlapping( pwa, pwa + Path.DirectorySeparatorChar ) );
		Assert.True( HackSettingsPolicy.ArePathsOverlapping( pwa, inside ) );
		Assert.True( HackSettingsPolicy.ArePathsOverlapping( pwa, parent ) );
		Assert.False( HackSettingsPolicy.ArePathsOverlapping( pwa, siblingPrefix ) );
		Assert.False( HackSettingsPolicy.ArePathsOverlapping( null, pwa ) );
		Assert.False( HackSettingsPolicy.ArePathsOverlapping( pwa, "relative" ) );
	}

	[SymlinkFact]
	public void ArePathsOverlapping_DetectsSymlinkOverlap()
	{
		using TempDir root = new( "hacksettings-overlap-sym" );
		string realVault = root.SubDir( "real-vault" );
		string linkedVault = root.Combine( "linked-vault" );
		SymlinkVaultScope.RequireDirectoryLink( linkedVault, realVault );

		string tempInsideLinkedVault = Path.Combine( linkedVault, "temp" );
		Assert.True( HackSettingsPolicy.ArePathsOverlapping( realVault, linkedVault ) );
		Assert.True( HackSettingsPolicy.ArePathsOverlapping( realVault, tempInsideLinkedVault ) );

		(_, _, List<string> errors) = HackSettingsPolicy.ValidateFolders( realVault, tempInsideLinkedVault );
		Assert.Equal( [ HackSettingsPolicy.OverlapErrorMessage ], errors );
	}

	[Fact]
	public void ValidateFolders_TrimsInputsAndReportsAllApplicableErrors()
	{
		using TempDir root = new( "hacksettings-validate" );
		string pwa = root.SubDir( "vault" );
		string temp = root.SubDir( "temp" );

		(string normPwa, string normTemp, List<string> okErrors) =
			HackSettingsPolicy.ValidateFolders( $"  {pwa}  ", $"  {temp}  " );
		Assert.Equal( pwa, normPwa );
		Assert.Equal( temp, normTemp );
		Assert.Empty( okErrors );

		(_, _, List<string> bothInvalid) = HackSettingsPolicy.ValidateFolders( "rel1", "" );
		Assert.Equal( [ "invalid pwa directory path", "invalid temporary directory path" ], bothInvalid );

		string nestedTemp = root.SubDir( "vault", "subtemp" );
		(_, _, List<string> overlapErrors) = HackSettingsPolicy.ValidateFolders( pwa, nestedTemp );
		Assert.Equal( [ HackSettingsPolicy.OverlapErrorMessage ], overlapErrors );
	}

	[Fact]
	public void HasVaultPathChanged_ComparesNormalizedPathsAndHandlesEmptyValues()
	{
		using TempDir root = new( "hacksettings-changed" );
		string pwa = root.SubDir( "vault" );
		string other = root.SubDir( "other" );

		Assert.False( HackSettingsPolicy.HasVaultPathChanged( null, "" ) );
		Assert.False( HackSettingsPolicy.HasVaultPathChanged( "   ", "   " ) );
		Assert.True( HackSettingsPolicy.HasVaultPathChanged( null, pwa ) );
		Assert.True( HackSettingsPolicy.HasVaultPathChanged( pwa, "" ) );
		Assert.False( HackSettingsPolicy.HasVaultPathChanged( pwa, pwa + Path.DirectorySeparatorChar ) );
		Assert.False( HackSettingsPolicy.HasVaultPathChanged( pwa, Path.Combine( pwa, "sub", ".." ) ) );
		Assert.True( HackSettingsPolicy.HasVaultPathChanged( pwa, other ) );

		if( PwaPaths.PathComparison == StringComparison.OrdinalIgnoreCase ) {
			Assert.False( HackSettingsPolicy.HasVaultPathChanged( pwa.ToLowerInvariant(), pwa.ToUpperInvariant() ) );
		}
	}
}