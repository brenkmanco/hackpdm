using System;
using System.Diagnostics;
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
/// Checks server <c>client_version</c> and <c>client_releases_json</c> policy, offers non-blocking prompts for newer
/// releases, and supports on-demand checks against Odoo or GitHub Releases.
/// </summary>
internal static class HackUpdater
{
	private const string LogCategory = "Updater";
	private static bool s_promptedRecommendedThisSession;

	public static string? RequiredVersionRequirement
		=> ClientUpdate.ResolveRequiredVersion( Setting( PdmConstants.ClientVersionKey ), ClientReleasesJson );

	public static string? LatestServerVersion
		=> ClientUpdate.ResolveLatestVersion( Setting( PdmConstants.ClientLatestVersionKey ), ClientReleasesJson );

	private static string? ClientReleasesJson
		=> OdooDefaults.Instance?.ClientReleasesJson ?? Setting( PdmConstants.ClientReleasesJsonKey );

	private static string? Setting( string name )
		=> OdooDefaults.Instance?.HpSettings?.FirstOrDefault( s => s.name == name )?.char_value;

	public static async Task<bool> EnsureUpdatedAsync( bool showOutdatedUpdater = false, CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		VersionCheckResult protocolCheck = ClientUpdate.CheckProtocolVersion( OdooDefaults.Instance?.ProtocolVersion );
		if( !protocolCheck.IsAllowed ) {
			HackLogger.Warn( LogCategory, $"Protocol version check denied access: {protocolCheck.Reason}" );
			if( showOutdatedUpdater ) {
				await NotifyVersionDeniedAsync( protocolCheck.Reason, token );
			}
			return false;
		}

		VersionCheckResult check = ClientUpdate.CheckVersion( ClientUpdate.Current, RequiredVersionRequirement );
		if( !check.IsAllowed ) {
			HackLogger.Warn( LogCategory, $"Client version check denied access: {check.Reason}" );
			if( showOutdatedUpdater ) {
				await NotifyVersionDeniedAsync( check.Reason, token );
			}
			return false;
		}

		if( showOutdatedUpdater && !s_promptedRecommendedThisSession && GetServerUpdateInfo( isMandatory: false ) is { } serverUpdate ) {
			s_promptedRecommendedThisSession = true;
			HackLogger.Info(
				LogCategory,
				$"Recommended client update {serverUpdate.Version} available from server (current {ClientUpdate.CurrentText})." );
			await PromptInstallAsync(
				serverUpdate,
				UpdateRules.FormatRecommendedUpdatePrompt( serverUpdate, ClientUpdate.CurrentText ),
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
		if( GetServerUpdateInfo( isMandatory: !serverCheck.IsAllowed ) is { } serverUpdate ) {
			return Result<UpdateInfo?>.Success( serverUpdate );
		}

		return allowGitHubFallback
			? await Task.Run( () => ClientUpdate.CheckGitHubLatestReleaseAsync( token: token ), token )
			: Result<UpdateInfo?>.Success( null );
	}

	public static async Task<bool> InstallUpdateAsync( UpdateInfo update, CancellationToken token = default )
	{
		ArgumentNullException.ThrowIfNull( update );
		IDialogService dialogs = AppComposition.Dialogs;
		HackLogger.Info( LogCategory, $"Starting client update download from '{update.DownloadUrl ?? "(unset)"}'" );
		Result<string> installer = await Task.Run(
			() => ClientUpdate.DownloadInstallerAsync( update.DownloadUrl, update.Sha256, token: token ), token );
		token.ThrowIfCancellationRequested();
		if( !installer.Ok ) {
			HackLogger.Error( LogCategory, $"Client update aborted: {installer.Error}" );
			await dialogs.ShowMessageAsync(
				UpdateRules.FormatDownloadFailedMessage( installer.Error, update.DownloadUrl ),
				"Update",
				MessageBoxButtons.OK,
				MessageBoxIcon.Warning );
			return false;
		}

		string installerPath = installer.Value!;
		HackLogger.Info( LogCategory, $"Verified update package ready at '{installerPath}'" );
		UpdateDownloadAction action = UpdateRules.GetDownloadAction( installerPath );

		if( action == UpdateDownloadAction.LaunchWindowsInstaller ) {
			bool started = await Task.Run( () => LaunchWindowsInstaller( installerPath ), token );
			if( !started ) {
				HackLogger.Warn( LogCategory, $"Could not launch verified update at '{installerPath}'" );
				await dialogs.ShowMessageAsync(
					UpdateRules.FormatLaunchFailedMessage( installerPath ),
					"Update",
					MessageBoxButtons.OK,
					MessageBoxIcon.Warning );
				return false;
			}

			HackLogger.Info( LogCategory, "Installer launched; exiting HackPDM for upgrade." );
			await HackApp.ShutdownForUpdateAsync( CancellationToken.None );
			Environment.Exit( 0 );
			return true;
		}

		string? folderPath = UpdateRules.ResolveDownloadFolderPath( installerPath );
		bool folderOpened = !string.IsNullOrWhiteSpace( folderPath )
			&& await Task.Run( () => ShellLauncher.OpenFolder( folderPath ), token );
		if( !folderOpened ) {
			HackLogger.Warn(
				LogCategory,
				$"Could not open download folder '{folderPath ?? "(unresolved)"}' for verified archive '{installerPath}'." );
		}

		await dialogs.ShowMessageAsync(
			UpdateRules.FormatManualExtractMessage( installerPath, folderOpened ),
			"Update Downloaded",
			MessageBoxButtons.OK,
			folderOpened ? MessageBoxIcon.Information : MessageBoxIcon.Warning );
		return true;
	}

	private static Task NotifyVersionDeniedAsync( string? reason, CancellationToken token )
	{
		const string title = "Version Mismatch — Update Required";
		string baseMsg = $"{reason}\nAccess is denied until you update HackPDM to a compatible version.";
		return GetServerUpdateInfo( isMandatory: true ) is { } mandatoryUpdate
			? PromptInstallAsync(
				mandatoryUpdate,
				UpdateRules.FormatMandatoryUpdatePrompt( mandatoryUpdate, reason ),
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
		if( await AppComposition.Dialogs.ShowMessageAsync( message, caption, MessageBoxButtons.YesNo, icon ) == DialogResult.Yes ) {
			await InstallUpdateAsync( update, token );
		}
	}

	private static UpdateInfo? GetServerUpdateInfo( bool isMandatory )
	{
		UpdateInfo? info = UpdateRules.ResolveServerUpdateInfo(
			ClientUpdate.Current,
			Setting( PdmConstants.ClientVersionKey ),
			ClientReleasesJson,
			Setting( PdmConstants.ClientLatestVersionKey ),
			Setting( PdmConstants.ClientDownloadUrlKey ),
			Setting( PdmConstants.ClientDownloadSha256Key ),
			isMandatory,
			out string? rejectionReason );
		if( rejectionReason is not null ) {
			HackLogger.Warn( LogCategory, rejectionReason );
		}
		return info;
	}

	private static bool LaunchWindowsInstaller( string path )
	{
		if( path.EndsWith( ".exe", StringComparison.OrdinalIgnoreCase ) ) {
			try {
				using Process? _ = Process.Start( new ProcessStartInfo( path ) { Arguments = "/CLOSEAPPLICATIONS", UseShellExecute = true } );
				return true;
			} catch( Exception ex ) {
				HackLogger.Warn( LogCategory, $"Direct Windows installer launch failed for '{path}': {ex.Message}", ex );
				return false;
			}
		}
		return ShellLauncher.OpenFile( path );
	}
}