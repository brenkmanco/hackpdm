using System.Collections.Generic;

using HackPDM.Core.Configuration;

namespace HackPDM.Settings;

/// <summary>Client facade over <see cref="HackSettingsPolicy"/> for local folder validation and vault-change checks.</summary>
internal static class HackSettingsRules
{
	public const string OverlapErrorMessage = HackSettingsPolicy.OverlapErrorMessage;

	public static bool IsValidDirectoryPath( string? path )
	{
		return HackSettingsPolicy.IsValidDirectoryPath( path );
	}

	public static string NormalizeDirectoryPath( string path )
	{
		return HackSettingsPolicy.NormalizeDirectoryPath( path );
	}

	public static bool ArePathsOverlapping( string pwaPath, string tempPath )
	{
		return HackSettingsPolicy.ArePathsOverlapping( pwaPath, tempPath );
	}

	public static (string PwaPath, string TempPath, List<string> Errors) ValidateFolders( string? rawPwaPath, string? rawTempPath )
	{
		return HackSettingsPolicy.ValidateFolders( rawPwaPath, rawTempPath );
	}

	public static bool HasVaultPathChanged( string? previousPwa, string newPwa )
	{
		return HackSettingsPolicy.HasVaultPathChanged( previousPwa, newPwa );
	}
}