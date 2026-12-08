using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.Dialogs;

namespace HackPDM.Login;

/// <summary>
/// Checks server <c>client_version</c> policy, offers non-blocking prompts for <c>client_latest_version</c>,
/// and supports on-demand checks against Odoo or GitHub Releases.
/// </summary>
internal static class HackUpdater
{
	private const string LogCategory = "Updater";
	private static bool _promptedRecommendedThisSession;

	public static string? RequiredVersionRequirement => Setting( PdmConstants.ClientVersionKey );
	public static string? LatestServerVersion => Setting( PdmConstants.ClientLatestVersionKey );

	private static string? Setting( string name )
		=> OdooDefaults.Instance?.HpSettings?.FirstOrDefault( s => s.name == name )?.char_value;

	public static async Task<bool> EnsureUpdatedAsync( bool showOutdatedUpdater = false, CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		VersionCheckResult check = ClientUpdate.CheckVersion( ClientUpdate.Current, RequiredVersionRequirement );
		if( !check.IsAllowed )
		{
			HackLogger.Warn( LogCategory, $"Client version check denied access: {check.Reason}" );
			if( showOutdatedUpdater )
				await NotifyVersionDeniedAsync( check.Reason, token );
			return false;
		}

		if( showOutdatedUpdater && !_promptedRecommendedThisSession && GetServerUpdateInfo( isMandatory: false ) is { } serverUpdate )
		{
			_promptedRecommendedThisSession = true;
			HackLogger.Info(
				LogCategory,
				$"Recommended client update {serverUpdate.Version} available from server (current {ClientUpdate.CurrentText})." );
			await PromptInstallAsync(
				serverUpdate,
				$"A newer version of HackPDM ({serverUpdate.Version}) is available (you are running {ClientUpdate.CurrentText}).\n\nDownload and install the update now?",
				"HackPDM Update Available",
				MessageBoxIcon.Information,
				token );
		}
		return true;
	}

	public static async Task<Result<UpdateInfo?>> CheckForUpdateAsync( bool allowGitHubFallback = true, CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		VersionCheckResult serverCheck = ClientUpdate.CheckVersion( ClientUpdate.Current, RequiredVersionRequirement );
		if( GetServerUpdateInfo( isMandatory: !serverCheck.IsAllowed ) is { } serverUpdate )
			return Result<UpdateInfo?>.Success( serverUpdate );

		return allowGitHubFallback
			? await Task.Run( () => ClientUpdate.CheckGitHubLatestReleaseAsync( token: token ), token )
			: Result<UpdateInfo?>.Success( null );
	}

	public static async Task<bool> InstallUpdateAsync( UpdateInfo update, CancellationToken token = default )
	{
		IDialogService dialogs = AppComposition.Dialogs;
		HackLogger.Info( LogCategory, $"Starting client update download from '{update.DownloadUrl ?? "(unset)"}'" );
		Result<string> installer = await Task.Run(
			() => ClientUpdate.DownloadInstallerAsync( update.DownloadUrl, update.Sha256, token: token ), token );
		token.ThrowIfCancellationRequested();
		if( !installer.Ok )
		{
			HackLogger.Error( LogCategory, $"Client update aborted: {installer.Error}" );
			await dialogs.ShowMessageAsync( $"The update was not installed: {installer.Error}", "Update", MessageBoxButtons.OK, MessageBoxIcon.Warning );
			return false;
		}

		string installerPath = installer.Value!;
		HackLogger.Info( LogCategory, $"Verified update package ready at '{installerPath}'" );
		bool started = await Task.Run( () => OperatingSystem.IsWindows()
			? LaunchWindowsInstaller( installerPath )
			: ShellLauncher.OpenFolder( Path.GetDirectoryName( installerPath )! ), token );

		if( !started )
		{
			HackLogger.Warn( LogCategory, $"Could not launch verified update at '{installerPath}'" );
			await dialogs.ShowMessageAsync(
				$"The update was downloaded to {installerPath} but could not be opened; run it from there.",
				"Update",
				MessageBoxButtons.OK,
				MessageBoxIcon.Warning );
			return false;
		}

		if( OperatingSystem.IsWindows() )
		{
			HackLogger.Info( LogCategory, "Installer launched; exiting HackPDM for upgrade." );
			await HackApp.ShutdownForUpdateAsync( CancellationToken.None );
			Environment.Exit( 0 );
		}
		else
		{
			await dialogs.ShowMessageAsync(
				$"The checked update is in {installerPath}. Close HackPDM and install it.",
				"Update",
				MessageBoxButtons.OK,
				MessageBoxIcon.Information );
		}
		return true;
	}

	private static Task NotifyVersionDeniedAsync( string? reason, CancellationToken token )
	{
		const string title = "Version Mismatch — Update Required";
		string baseMsg = $"{reason}\nAccess is denied until you update HackPDM to a compatible version.";
		return GetServerUpdateInfo( isMandatory: true ) is { } mandatoryUpdate
			? PromptInstallAsync(
				mandatoryUpdate,
				$"{baseMsg}\n\nDownload and install the published version now?",
				title,
				MessageBoxIcon.Warning,
				token )
			: AppComposition.Dialogs.ShowMessageAsync( baseMsg, title, MessageBoxButtons.OK, MessageBoxIcon.Warning );
	}

	private static async Task PromptInstallAsync(
		UpdateInfo update,
		string message,
		string caption,
		MessageBoxIcon icon,
		CancellationToken token )
	{
		if( await AppComposition.Dialogs.ShowMessageAsync( message, caption, MessageBoxButtons.YesNo, icon ) == DialogResult.Yes )
			await InstallUpdateAsync( update, token );
	}

	private static UpdateInfo? GetServerUpdateInfo( bool isMandatory )
	{
		UpdateInfo? info = UpdateRules.ResolveServerUpdateInfo(
			ClientUpdate.Current, RequiredVersionRequirement, LatestServerVersion,
			Setting( PdmConstants.ClientDownloadUrlKey ), Setting( PdmConstants.ClientDownloadSha256Key ),
			isMandatory, out string? rejectionReason );
		if( rejectionReason is not null )
			HackLogger.Warn( LogCategory, rejectionReason );
		return info;
	}

	private static bool LaunchWindowsInstaller( string path )
	{
		try
		{
			if( path.EndsWith( ".exe", StringComparison.OrdinalIgnoreCase ) )
			{
				using Process? _ = Process.Start( new ProcessStartInfo( path ) { Arguments = "/CLOSEAPPLICATIONS", UseShellExecute = true } );
				return true;
			}
		}
		catch
		{
		}
		return ShellLauncher.OpenFile( path );
	}
}
