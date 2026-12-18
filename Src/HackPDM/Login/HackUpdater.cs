using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.Dialogs;

using Microsoft.Win32.SafeHandles;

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

		VersionCheckResult check = ClientUpdate.CheckVersion( ClientUpdate.CurrentText, RequiredVersionRequirement );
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
		VersionCheckResult serverCheck = ClientUpdate.CheckVersion( ClientUpdate.CurrentText, RequiredVersionRequirement );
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
		string safeUrl = ClientUpdate.RedactUrlForLog( update.DownloadUrl );
		HackLogger.Info( LogCategory, $"Starting client update download from '{safeUrl}'" );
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
			token.ThrowIfCancellationRequested();
			HackLogger.Info( LogCategory, $"Preparing shutdown before launching verified installer '{installerPath}'." );
			await HackApp.PrepareForUpdateExitAsync( CancellationToken.None );

			(bool started, string? launchError, bool deleteFile) = await Task.Run(
				() => LaunchWindowsInstaller( installerPath, update.Sha256 ), CancellationToken.None );
			if( !started ) {
				HackApp.AbortUpdateExit();
				if( deleteFile ) {
					FileOps.TryDelete( installerPath );
				}
				HackLogger.Warn( LogCategory, $"Could not launch verified update at '{installerPath}': {launchError}" );
				await dialogs.ShowMessageAsync(
					launchError ?? UpdateRules.FormatLaunchFailedMessage( installerPath ),
					"Update",
					MessageBoxButtons.OK,
					MessageBoxIcon.Warning );
				return false;
			}

			HackLogger.Info( LogCategory, "Installer launched; exiting HackPDM for upgrade." );
			await HackApp.CompleteUpdateExitAsync( CancellationToken.None );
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
			ClientUpdate.CurrentText,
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

	internal static bool IsAllowedWindowsInstallerExtension( string? path )
		=> UpdateRules.IsAllowedWindowsInstallerExtension( path );

	private static (bool Started, string? Error, bool DeleteFile) LaunchWindowsInstaller( string path, string? expectedSha256 )
	{
		if( !IsAllowedWindowsInstallerExtension( path ) ) {
			return (false, "The downloaded update is not an allowed Windows installer (.exe or .msi) and was not run.", true);
		}

		string? normalizedExpected = ClientUpdate.ParseSha256File( expectedSha256 );
		if( normalizedExpected is null ) {
			return (false, "The update checksum is missing or invalid; the installer was not run.", true);
		}

		try {
			using FileStream lockStream = new( path, FileMode.Open, FileAccess.Read, FileShare.Read );

			byte[] expectedBytes = Convert.FromHexString( normalizedExpected );
			byte[] actualBytes = SHA256.HashData( lockStream );
			if( !CryptographicOperations.FixedTimeEquals( actualBytes, expectedBytes ) ) {
				return (false, "The installer failed SHA-256 re-verification before launch and was deleted.", true);
			}
			lockStream.Position = 0;

			int trustStatus = VerifyAuthenticode( lockStream.SafeFileHandle, path );
			if( trustStatus == TrustENoSignature ) {
#if DEBUG
				HackLogger.Warn( LogCategory, $"Authenticode signature missing on '{path}'; allowing unsigned installer in DEBUG build only." );
#else
				return (false, "The installer is not Authenticode-signed and was blocked from running.", true);
#endif
			} else if( trustStatus != 0 ) {
				return (false, $"The installer failed Authenticode signature verification (0x{trustStatus:X8}) and was deleted.", true);
			}

			ProcessStartInfo psi;
			if( path.EndsWith( ".msi", StringComparison.OrdinalIgnoreCase ) ) {
				string msiExec = Path.Combine( Environment.SystemDirectory, "msiexec.exe" );
				psi = new ProcessStartInfo( msiExec ) { UseShellExecute = false };
				psi.ArgumentList.Add( "/i" );
				psi.ArgumentList.Add( path );
			} else {
				psi = new ProcessStartInfo( path ) { UseShellExecute = false };
				psi.ArgumentList.Add( "/CLOSEAPPLICATIONS" );
			}

			using Process? proc = Process.Start( psi );
			if( proc is null ) {
				return (false, $"The installer at {path} could not be started.", false);
			}
			return (true, null, false);
		} catch( Win32Exception ex ) when( ex.NativeErrorCode == 1223 ) {
			HackLogger.Warn( LogCategory, $"Installer launch cancelled by user for '{path}'." );
			return (false, "The installer launch was cancelled.", false);
		} catch( Win32Exception ex ) when( ex.NativeErrorCode == 740 ) {
			HackLogger.Warn( LogCategory, $"Installer requires elevation for '{path}' (Win32 error 740)." );
			return (false, $"The installer requires administrator elevation and could not be started automatically. Verify and run it manually from {path}.", false);
		} catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException ) {
			HackLogger.Error( LogCategory, $"Failed to verify or launch installer '{path}': {ex.Message}", ex );
			return (false, $"The installer at {path} could not be started: {ex.Message}", false);
		}
	}

	private const uint WtdUiNone = 2;
	private const uint WtdRevokeWholeChain = 1;
	private const uint WtdChoiceFile = 1;
	private const uint WtdStateActionVerify = 1;
	private const uint WtdStateActionClose = 2;
	private const uint WtdRevocationCheckChainExcludeRoot = 0x00000080;
	private const uint WtdCacheOnlyUrlRetrieval = 0x00001000;
	private const uint WtdUiContextExecute = 0;
	private const int TrustENoSignature = unchecked( (int)0x800B0100 );
	private const int CertERevocationFailure = unchecked( (int)0x800B010E );
	private const int CryptERevocationOffline = unchecked( (int)0x80092013 );
	private static readonly Guid WintrustActionGenericVerifyV2 = new( "00aac56b-cd44-11d0-8cc2-00c04fc295ee" );

	[StructLayout( LayoutKind.Sequential )]
	private struct WintrustFileInfo
	{
		public uint cbStruct;
		public IntPtr pcwszFilePath;
		public IntPtr hFile;
		public IntPtr pgKnownSubject;
	}

	[StructLayout( LayoutKind.Sequential )]
	private struct WintrustData
	{
		public uint cbStruct;
		public IntPtr pPolicyCallbackData;
		public IntPtr pSIPClientData;
		public uint dwUIChoice;
		public uint fdwRevocationChecks;
		public uint dwUnionChoice;
		public IntPtr pFile;
		public uint dwStateAction;
		public IntPtr hWVTStateData;
		public IntPtr pwszURLReference;
		public uint dwProvFlags;
		public uint dwUIContext;
		public IntPtr pSignatureSettings;
	}

	[DllImport( "wintrust.dll", ExactSpelling = true, SetLastError = false )]
	private static extern int WinVerifyTrust(
		IntPtr hwnd,
		ref Guid pgActionId,
		ref WintrustData pWvtData );

	private static int VerifyAuthenticode( SafeFileHandle fileHandle, string filePath )
	{
		int status = InvokeWinVerifyTrust( fileHandle, filePath, WtdRevocationCheckChainExcludeRoot );
		if( status is CertERevocationFailure or CryptERevocationOffline ) {
			status = InvokeWinVerifyTrust( fileHandle, filePath, WtdRevocationCheckChainExcludeRoot | WtdCacheOnlyUrlRetrieval );
		}
		return status;
	}

	private static int InvokeWinVerifyTrust( SafeFileHandle fileHandle, string filePath, uint provFlags )
	{
		bool addedRef = false;
		IntPtr pathPtr = IntPtr.Zero;
		IntPtr fileInfoPtr = IntPtr.Zero;
		Guid actionId = WintrustActionGenericVerifyV2;
		WintrustData data = default;

		try {
			fileHandle.DangerousAddRef( ref addedRef );
			pathPtr = Marshal.StringToCoTaskMemUni( filePath );
			WintrustFileInfo fileInfo = new()
			{
				cbStruct = (uint)Marshal.SizeOf<WintrustFileInfo>(),
				pcwszFilePath = pathPtr,
				hFile = fileHandle.DangerousGetHandle(),
				pgKnownSubject = IntPtr.Zero,
			};
			fileInfoPtr = Marshal.AllocCoTaskMem( Marshal.SizeOf<WintrustFileInfo>() );
			Marshal.StructureToPtr( fileInfo, fileInfoPtr, fDeleteOld: false );

			data = new WintrustData
			{
				cbStruct = (uint)Marshal.SizeOf<WintrustData>(),
				dwUIChoice = WtdUiNone,
				fdwRevocationChecks = WtdRevokeWholeChain,
				dwUnionChoice = WtdChoiceFile,
				pFile = fileInfoPtr,
				dwStateAction = WtdStateActionVerify,
				dwProvFlags = provFlags,
				dwUIContext = WtdUiContextExecute,
			};

			return WinVerifyTrust( IntPtr.Zero, ref actionId, ref data );
		} finally {
			if( fileInfoPtr != IntPtr.Zero && data.cbStruct != 0 ) {
				data.dwStateAction = WtdStateActionClose;
				_ = WinVerifyTrust( IntPtr.Zero, ref actionId, ref data );
			}
			if( fileInfoPtr != IntPtr.Zero ) {
				Marshal.FreeCoTaskMem( fileInfoPtr );
			}
			if( pathPtr != IntPtr.Zero ) {
				Marshal.FreeCoTaskMem( pathPtr );
			}
			if( addedRef ) {
				fileHandle.DangerousRelease();
			}
		}
	}
}