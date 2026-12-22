using System;

using HackPDM.Core.Pdm;

namespace HackPDM.Tests.Core;

public sealed class UpdateHandoffPolicyTests
{
	[Theory]
	[InlineData( null, false )]
	[InlineData( "", false )]
	[InlineData( "   ", false )]
	[InlineData( "https://example.com/HackPDM-1.0.0-win-x64-setup.exe", false )]
	[InlineData( "https://example.com/HackPDM-1.0.0-linux-x64.zip", false )]
	[InlineData( "https://example.com/HackPDM-1.0.0-linux-x64.tar.gz", true )]
	[InlineData( "https://example.com/HackPDM-1.0.0-linux-x64.TAR.GZ?token=abc#frag", true )]
	[InlineData( "/tmp/HackPDM-1.0.0.tgz", true )]
	public void IsArchivePackage_DetectsTarGzAndTgzIgnoringQueryOrFragment( string? input, bool expected )
	{
		Assert.Equal( expected, UpdateHandoffPolicy.IsArchivePackage( input ) );
	}

	[Theory]
	[InlineData( "https://example.com/setup.exe", true, UpdateDownloadAction.LaunchWindowsInstaller )]
	[InlineData( "https://example.com/setup.msi", true, UpdateDownloadAction.LaunchWindowsInstaller )]
	[InlineData( "https://example.com/setup.exe?token=abc", true, UpdateDownloadAction.LaunchWindowsInstaller )]
	[InlineData( "https://example.com/app.zip", true, UpdateDownloadAction.OpenArchiveFolderForManualInstall )]
	[InlineData( "https://example.com/script.bat", true, UpdateDownloadAction.OpenArchiveFolderForManualInstall )]
	[InlineData( "https://example.com/script.ps1", true, UpdateDownloadAction.OpenArchiveFolderForManualInstall )]
	[InlineData( "https://example.com/app.tar.gz", true, UpdateDownloadAction.OpenArchiveFolderForManualInstall )]
	[InlineData( "https://example.com/app.tgz", true, UpdateDownloadAction.OpenArchiveFolderForManualInstall )]
	[InlineData( "https://example.com/setup.exe", false, UpdateDownloadAction.OpenArchiveFolderForManualInstall )]
	[InlineData( "https://example.com/app.tar.gz", false, UpdateDownloadAction.OpenArchiveFolderForManualInstall )]
	[InlineData( null, true, UpdateDownloadAction.LaunchWindowsInstaller )]
	[InlineData( null, false, UpdateDownloadAction.OpenArchiveFolderForManualInstall )]
	public void GetDownloadAction_SelectsInstallerOnlyOnWindowsExeOrMsi(
		string? pathOrUrl,
		bool isWindows,
		UpdateDownloadAction expected )
	{
		Assert.Equal( expected, UpdateHandoffPolicy.GetDownloadAction( pathOrUrl, isWindows ) );
	}

	[Theory]
	[InlineData( "HackPDM-setup.exe", true )]
	[InlineData( "HackPDM-setup.msi", true )]
	[InlineData( "https://example.com/HackPDM-setup.exe?sig=1", true )]
	[InlineData( "https://example.com/HackPDM-setup.msi#top", true )]
	[InlineData( "CON.exe", false )]
	[InlineData( "HackPDM-setup.bat", false )]
	[InlineData( "HackPDM-setup.zip", false )]
	[InlineData( "HackPDM-setup.tar.gz", false )]
	[InlineData( null, false )]
	[InlineData( "", false )]
	public void IsAllowedWindowsInstallerExtension_AllowsOnlySafeExeAndMsi( string? pathOrUrl, bool expected )
	{
		Assert.Equal( expected, UpdateHandoffPolicy.IsAllowedWindowsInstallerExtension( pathOrUrl ) );
	}

	[Theory]
	[InlineData( null, true, null )]
	[InlineData( "   ", false, null )]
	[InlineData( "/home/user/downloads/HackPDM.tar.gz", false, "/home/user/downloads" )]
	[InlineData( "/HackPDM.tar.gz", false, "/" )]
	[InlineData( "sub/dir/HackPDM.tar.gz", false, "sub/dir" )]
	[InlineData( "HackPDM.tar.gz", false, null )]
	[InlineData( @"C:\Users\me\Downloads\HackPDM-setup.exe", false, @"C:\Users\me\Downloads" )]
	[InlineData( @"C:\HackPDM-setup.exe", false, @"C:\" )]
	[InlineData( @"\HackPDM-setup.exe", false, null )]
	[InlineData( "/tmp/HackPDM.tar.gz", true, "/tmp" )]
	public void ResolveDownloadFolderPath_HandlesWindowsAndPosixPathsDeterministically(
		string? packagePath,
		bool isWindows,
		string? expected )
	{
		Assert.Equal( expected, UpdateHandoffPolicy.ResolveDownloadFolderPath( packagePath, isWindows ) );
	}

	[Fact]
	public void FormatRecommendedAndMandatoryPrompts_ValidateInputsAndVaryByAction()
	{
		UpdateInfo winUpdate = new( "2.1.0", "https://example.com/HackPDM-setup.exe", "abc", null, "test", false );
		UpdateInfo archiveUpdate = new( "2.1.0", "https://example.com/HackPDM-linux-x64.tar.gz", "abc", null, "test", true );

		Assert.Throws<ArgumentNullException>( () => UpdateHandoffPolicy.FormatRecommendedUpdatePrompt( null!, "2.0.0", true ) );
		Assert.ThrowsAny<ArgumentException>( () => UpdateHandoffPolicy.FormatRecommendedUpdatePrompt( winUpdate, "  ", true ) );
		Assert.Throws<ArgumentNullException>( () => UpdateHandoffPolicy.FormatMandatoryUpdatePrompt( null!, "too old", true ) );

		string winRec = UpdateHandoffPolicy.FormatRecommendedUpdatePrompt( winUpdate, "2.0.0", isWindows: true );
		Assert.Contains( "2.1.0", winRec );
		Assert.Contains( "2.0.0", winRec );
		Assert.Contains( "Download and install the update now?", winRec );

		string archiveRec = UpdateHandoffPolicy.FormatRecommendedUpdatePrompt( archiveUpdate, "2.0.0", isWindows: true );
		Assert.Contains( "extract the .tar.gz archive manually", archiveRec );

		string winMand = UpdateHandoffPolicy.FormatMandatoryUpdatePrompt( winUpdate, "Client too old", isWindows: true );
		Assert.Contains( "Client too old", winMand );
		Assert.Contains( "Download and install the published version now?", winMand );

		string linuxMand = UpdateHandoffPolicy.FormatMandatoryUpdatePrompt( archiveUpdate, "Client too old", isWindows: false );
		Assert.Contains( "Download and verify the published update archive now?", linuxMand );
	}

	[Fact]
	public void FormatFailureAndManualExtractMessages_HandleValidationAndPlatforms()
	{
		Assert.ThrowsAny<ArgumentException>( () => UpdateHandoffPolicy.FormatManualExtractMessage( " ", true ) );
		Assert.ThrowsAny<ArgumentException>( () => UpdateHandoffPolicy.FormatLaunchFailedMessage( "", true ) );

		Assert.Equal(
			"The update was not installed: checksum mismatch",
			UpdateHandoffPolicy.FormatDownloadFailedMessage( "checksum mismatch", "https://example.com/setup.exe", isWindows: true ) );
		Assert.Equal(
			"The update archive could not be downloaded: network timeout",
			UpdateHandoffPolicy.FormatDownloadFailedMessage( "network timeout", "https://example.com/app.tar.gz", isWindows: true ) );

		string openedMsg = UpdateHandoffPolicy.FormatManualExtractMessage( "/tmp/updates/app.tar.gz", folderOpened: true, isWindows: false );
		Assert.Contains( "(app.tar.gz)", openedMsg );
		Assert.Contains( "The download folder has been opened.", openedMsg );

		string notOpenedMsg = UpdateHandoffPolicy.FormatManualExtractMessage( "/tmp/updates/app.tar.gz", folderOpened: false, isWindows: false );
		Assert.Contains( "(/tmp/updates)", notOpenedMsg );
		Assert.Contains( "Could not open the download folder automatically", notOpenedMsg );

		string winLaunchFailed = UpdateHandoffPolicy.FormatLaunchFailedMessage( @"C:\Temp\setup.exe", isWindows: true );
		Assert.Contains( "could not be opened; run it from there.", winLaunchFailed );

		string archiveLaunchFailed = UpdateHandoffPolicy.FormatLaunchFailedMessage( "/tmp/updates/app.tar.gz", isWindows: false );
		Assert.Contains( "Could not open the download folder automatically (/tmp/updates)", archiveLaunchFailed );
	}

	[Fact]
	public void ForwardingHelpers_ExposeClientUpdateContracts()
	{
		Assert.Equal( ClientUpdate.DefaultReleaseNotesUrl, UpdateHandoffPolicy.DefaultReleaseNotesUrl );
		Assert.False( string.IsNullOrWhiteSpace( UpdateHandoffPolicy.CurrentRuntimeIdentifier() ) );
		Assert.True( UpdateHandoffPolicy.TryNormalizeHttpUrl( "https://github.com/moonxbears/wyrmpdm/releases", out string? safe ) );
		Assert.Equal( "https://github.com/moonxbears/wyrmpdm/releases", safe );
		Assert.False( UpdateHandoffPolicy.TryNormalizeHttpUrl( "javascript:alert(1)", out _ ) );

		UpdateInfo? info = UpdateHandoffPolicy.ResolveServerUpdateInfo(
			new Version( 1, 0, 0 ),
			">=1.0.0",
			"2.0.0",
			"https://example.com/HackPDM-setup.exe",
			new string( 'a', 64 ),
			isMandatory: false,
			out string? rejection );
		Assert.NotNull( info );
		Assert.Null( rejection );
		Assert.Equal( "2.0.0", info.Version );
	}
}