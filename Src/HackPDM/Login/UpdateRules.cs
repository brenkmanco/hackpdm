using System;

using HackPDM.Core.Pdm;

namespace HackPDM.Login;

/// <summary>Client facade over <see cref="UpdateHandoffPolicy"/> for update evaluation, URL validation, and platform handoff.</summary>
internal static class UpdateRules
{
	public const string DefaultReleaseNotesUrl = UpdateHandoffPolicy.DefaultReleaseNotesUrl;

	public static bool TryNormalizeHttpUrl( string? raw, out string? safeUrl )
	{
		return UpdateHandoffPolicy.TryNormalizeHttpUrl( raw, out safeUrl );
	}

	public static string CurrentRuntimeIdentifier()
	{
		return UpdateHandoffPolicy.CurrentRuntimeIdentifier();
	}

	public static bool IsArchivePackage( string? packagePathOrUrl )
	{
		return UpdateHandoffPolicy.IsArchivePackage( packagePathOrUrl );
	}

	public static bool IsAllowedWindowsInstallerExtension( string? pathOrUrl )
	{
		return UpdateHandoffPolicy.IsAllowedWindowsInstallerExtension( pathOrUrl );
	}

	public static UpdateDownloadAction GetDownloadAction( string? packagePathOrUrl = null, bool? isWindows = null )
	{
		return UpdateHandoffPolicy.GetDownloadAction( packagePathOrUrl, isWindows );
	}

	public static string? ResolveDownloadFolderPath( string? packagePath )
	{
		return UpdateHandoffPolicy.ResolveDownloadFolderPath( packagePath );
	}

	public static string FormatRecommendedUpdatePrompt( UpdateInfo update, string currentVersion, bool? isWindows = null )
	{
		return UpdateHandoffPolicy.FormatRecommendedUpdatePrompt( update, currentVersion, isWindows );
	}

	public static string FormatMandatoryUpdatePrompt( UpdateInfo update, string? denialReason, bool? isWindows = null )
	{
		return UpdateHandoffPolicy.FormatMandatoryUpdatePrompt( update, denialReason, isWindows );
	}

	public static string FormatDownloadFailedMessage( string? error, string? packageUrl = null, bool? isWindows = null )
	{
		return UpdateHandoffPolicy.FormatDownloadFailedMessage( error, packageUrl, isWindows );
	}

	public static string FormatManualExtractMessage( string packagePath, bool folderOpened )
	{
		return UpdateHandoffPolicy.FormatManualExtractMessage( packagePath, folderOpened );
	}

	public static string FormatLaunchFailedMessage( string packagePath, bool? isWindows = null )
	{
		return UpdateHandoffPolicy.FormatLaunchFailedMessage( packagePath, isWindows );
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
		return UpdateHandoffPolicy.ResolveServerUpdateInfo(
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
		return UpdateHandoffPolicy.ResolveServerUpdateInfo(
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
		return UpdateHandoffPolicy.ResolveServerUpdateInfo(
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
		return UpdateHandoffPolicy.ResolveServerUpdateInfo(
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
}