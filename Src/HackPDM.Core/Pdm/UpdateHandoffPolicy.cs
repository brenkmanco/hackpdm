using System;
using System.IO;

namespace HackPDM.Core.Pdm;

/// <summary>How a verified update package should be handed off to the user on the active platform.</summary>
public enum UpdateDownloadAction
{
	LaunchWindowsInstaller,
	OpenArchiveFolderForManualInstall,
}

/// <summary>Pure WinUI-free server update evaluation, URL validation, and platform update handoff rules.</summary>
public static class UpdateHandoffPolicy
{
	public const string DefaultReleaseNotesUrl = ClientUpdate.DefaultReleaseNotesUrl;

	public static bool TryNormalizeHttpUrl( string? raw, out string? safeUrl )
	{
		return ClientUpdate.TryNormalizeHttpUrl( raw, out safeUrl );
	}

	public static string CurrentRuntimeIdentifier()
	{
		return ClientUpdate.CurrentRuntimeIdentifier();
	}

	public static bool IsArchivePackage( string? packagePathOrUrl )
	{
		if( string.IsNullOrWhiteSpace( packagePathOrUrl ) ) {
			return false;
		}
		string cleaned = packagePathOrUrl.Trim();
		int cut = cleaned.IndexOfAny( [ '?', '#' ] );
		if( cut >= 0 ) {
			cleaned = cleaned[ ..cut ];
		}
		return cleaned.EndsWith( ".tar.gz", StringComparison.OrdinalIgnoreCase )
			|| cleaned.EndsWith( ".tgz", StringComparison.OrdinalIgnoreCase );
	}

	public static bool IsAllowedWindowsInstallerExtension( string? pathOrUrl )
	{
		if( string.IsNullOrWhiteSpace( pathOrUrl ) ) {
			return false;
		}
		string cleaned = pathOrUrl.Trim();
		int cut = cleaned.IndexOfAny( [ '?', '#' ] );
		if( cut >= 0 ) {
			cleaned = cleaned[ ..cut ];
		}
		int sep = cleaned.LastIndexOfAny( [ '/', '\\' ] );
		string fileName = sep >= 0 ? cleaned[ ( sep + 1 ).. ] : cleaned;
		return ClientUpdate.IsSafeInstallerFileName( fileName, isWindows: true );
	}

	public static UpdateDownloadAction GetDownloadAction( string? packagePathOrUrl = null, bool? isWindows = null )
	{
		bool windows = isWindows ?? OperatingSystem.IsWindows();
		if( !windows || IsArchivePackage( packagePathOrUrl ) ) {
			return UpdateDownloadAction.OpenArchiveFolderForManualInstall;
		}
		return packagePathOrUrl is null || IsAllowedWindowsInstallerExtension( packagePathOrUrl )
			? UpdateDownloadAction.LaunchWindowsInstaller
			: UpdateDownloadAction.OpenArchiveFolderForManualInstall;
	}

	public static string? ResolveDownloadFolderPath( string? packagePath, bool? isWindows = null )
	{
		if( string.IsNullOrWhiteSpace( packagePath ) ) {
			return null;
		}
		string trimmed = packagePath.Trim();
		bool windows = isWindows ?? OperatingSystem.IsWindows();
		if( !windows && !trimmed.Contains( '\\' ) ) {
			int lastSlash = trimmed.LastIndexOf( '/' );
			if( lastSlash < 0 ) {
				return null;
			}
			return lastSlash == 0 ? ( trimmed.StartsWith( '/' ) ? "/" : null ) : trimmed[ ..lastSlash ];
		}
		if( trimmed.StartsWith( '/' ) && !trimmed.Contains( '\\' ) ) {
			int lastSlash = trimmed.LastIndexOf( '/' );
			return lastSlash <= 0 ? "/" : trimmed[ ..lastSlash ];
		}
		if( windows || !trimmed.Contains( '\\' ) ) {
			string? dir = Path.GetDirectoryName( trimmed );
			return string.IsNullOrWhiteSpace( dir ) ? null : dir;
		}
		int lastBackslash = trimmed.LastIndexOf( '\\' );
		if( lastBackslash <= 0 ) {
			return null;
		}
		if( lastBackslash == 2 && trimmed[ 1 ] == ':' ) {
			return trimmed[ ..3 ];
		}
		return trimmed[ ..lastBackslash ];
	}

	public static string FormatRecommendedUpdatePrompt( UpdateInfo update, string currentVersion, bool? isWindows = null )
	{
		ArgumentNullException.ThrowIfNull( update );
		ArgumentException.ThrowIfNullOrWhiteSpace( currentVersion );
		UpdateDownloadAction action = GetDownloadAction( update.DownloadUrl, isWindows );
		string header = $"A newer version of HackPDM ({update.Version}) is available (you are running {currentVersion}).";
		return action == UpdateDownloadAction.LaunchWindowsInstaller
			? $"{header}\n\nDownload and install the update now?"
			: $"{header}\n\nDownload and verify the update archive now? HackPDM will open the download folder so you can close the app and extract the .tar.gz archive manually.";
	}

	public static string FormatMandatoryUpdatePrompt( UpdateInfo update, string? denialReason, bool? isWindows = null )
	{
		ArgumentNullException.ThrowIfNull( update );
		string baseMsg = $"{denialReason}\nAccess is denied until you update HackPDM to a compatible version.";
		UpdateDownloadAction action = GetDownloadAction( update.DownloadUrl, isWindows );
		return action == UpdateDownloadAction.LaunchWindowsInstaller
			? $"{baseMsg}\n\nDownload and install the published version now?"
			: $"{baseMsg}\n\nDownload and verify the published update archive now? HackPDM will open the download folder so you can close the app and extract the .tar.gz archive manually.";
	}

	public static string FormatDownloadFailedMessage( string? error, string? packageUrl = null, bool? isWindows = null )
	{
		return GetDownloadAction( packageUrl, isWindows ) == UpdateDownloadAction.LaunchWindowsInstaller
			? $"The update was not installed: {error}"
			: $"The update archive could not be downloaded: {error}";
	}

	public static string FormatManualExtractMessage( string packagePath, bool folderOpened, bool? isWindows = null )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( packagePath );
		string trimmed = packagePath.Trim();
		string fileName = ExtractPackageFileName( trimmed );
		string? folder = ResolveDownloadFolderPath( trimmed, isWindows );
		if( folderOpened ) {
			return $"The verified update archive ({fileName}) was saved to:\n{trimmed}\n\n"
				+ "The download folder has been opened. Close HackPDM, extract the .tar.gz archive, and replace your existing HackPDM installation files.";
		}
		string folderHint = folder is not null ? $" ({folder})" : string.Empty;
		return $"The verified update archive ({fileName}) was saved to:\n{trimmed}\n\n"
			+ $"Could not open the download folder automatically{folderHint}. Open that folder, close HackPDM, extract the .tar.gz archive, and replace your existing HackPDM installation files.";
	}

	public static string FormatLaunchFailedMessage( string packagePath, bool? isWindows = null )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( packagePath );
		return GetDownloadAction( packagePath, isWindows ) == UpdateDownloadAction.LaunchWindowsInstaller
			? $"The update was downloaded to {packagePath} but could not be opened; run it from there."
			: FormatManualExtractMessage( packagePath, folderOpened: false, isWindows );
	}

	public static UpdateInfo? ResolveServerUpdateInfo(
		Version current,
		string? requiredRequirement,
		string? latestVersion,
		string? downloadUrl,
		string? rawSha256,
		bool isMandatory,
		out string? rejectionReason )
	{
		return ClientUpdate.ResolveServerUpdateInfo(
			current,
			requiredRequirement,
			latestVersion,
			downloadUrl,
			rawSha256,
			isMandatory,
			out rejectionReason );
	}

	public static UpdateInfo? ResolveServerUpdateInfo(
		string current,
		string? requiredRequirement,
		string? latestVersion,
		string? downloadUrl,
		string? rawSha256,
		bool isMandatory,
		out string? rejectionReason )
	{
		return ClientUpdate.ResolveServerUpdateInfo(
			current,
			requiredRequirement,
			latestVersion,
			downloadUrl,
			rawSha256,
			isMandatory,
			out rejectionReason );
	}

	public static UpdateInfo? ResolveServerUpdateInfo(
		Version current,
		string? requiredRequirement,
		string? clientReleasesJson,
		string? legacyLatestVersion,
		string? legacyDownloadUrl,
		string? legacyRawSha256,
		bool isMandatory,
		out string? rejectionReason,
		string? edition = null,
		string? runtimeIdentifier = null )
	{
		return ClientUpdate.ResolveServerUpdateInfo(
			current,
			requiredRequirement,
			clientReleasesJson,
			legacyLatestVersion,
			legacyDownloadUrl,
			legacyRawSha256,
			isMandatory,
			out rejectionReason,
			edition,
			runtimeIdentifier );
	}

	public static UpdateInfo? ResolveServerUpdateInfo(
		string current,
		string? requiredRequirement,
		string? clientReleasesJson,
		string? legacyLatestVersion,
		string? legacyDownloadUrl,
		string? legacyRawSha256,
		bool isMandatory,
		out string? rejectionReason,
		string? edition = null,
		string? runtimeIdentifier = null )
	{
		return ClientUpdate.ResolveServerUpdateInfo(
			current,
			requiredRequirement,
			clientReleasesJson,
			legacyLatestVersion,
			legacyDownloadUrl,
			legacyRawSha256,
			isMandatory,
			out rejectionReason,
			edition,
			runtimeIdentifier );
	}

	private static string ExtractPackageFileName( string packagePath )
	{
		int sep = packagePath.LastIndexOfAny( [ '/', '\\' ] );
		return sep >= 0 && sep + 1 < packagePath.Length
			? packagePath[ ( sep + 1 ).. ]
			: packagePath;
	}
}