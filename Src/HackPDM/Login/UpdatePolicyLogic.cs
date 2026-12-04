using System;

using HackPDM.Core.Pdm;

namespace HackPDM.Login;

/// <summary>Pure WinUI-free server update policy evaluation and compatibility validation logic.</summary>
internal static class UpdatePolicyLogic
{
	public const string DefaultReleaseNotesUrl = "https://github.com/moonxbears/wyrmpdm/releases";

	public static UpdateInfo? ResolveServerUpdateInfo(
		Version current,
		string? requiredRequirement,
		string? latestVersion,
		string? downloadUrl,
		string? rawSha256,
		bool isMandatory,
		out string? rejectionReason )
	{
		rejectionReason = null;
		string? sha = ClientUpdate.ParseSha256File( rawSha256 );
		if( string.IsNullOrWhiteSpace( downloadUrl ) || sha is null )
			return null;

		string? latest = latestVersion?.Trim();
		if( !string.IsNullOrWhiteSpace( latest ) )
		{
			if( ContainsWhitespace( latest ) || !Version.TryParse( latest, out Version? latestVer ) )
			{
				rejectionReason = $"Server client_latest_version '{latest}' is not a valid version.";
				return null;
			}

			VersionCheckResult compat = ClientUpdate.CheckVersion( latestVer, requiredRequirement );
			if( !compat.IsAllowed )
			{
				rejectionReason = $"Server published version '{latest}' does not satisfy required client_version '{requiredRequirement}': {compat.Reason}";
				return null;
			}
		}

		if( !isMandatory && !ClientUpdate.IsOutdated( current, latest ) )
			return null;

		string versionLabel = !string.IsNullOrWhiteSpace( latest )
			? latest
			: ( requiredRequirement?.Trim() ?? "latest" );

		return new UpdateInfo(
			Version: versionLabel,
			DownloadUrl: downloadUrl.Trim(),
			Sha256: sha,
			ReleaseNotesUrl: DefaultReleaseNotesUrl,
			Source: "Odoo Server",
			IsMandatory: isMandatory );
	}

	private static bool ContainsWhitespace( string value )
	{
		for( int i = 0; i < value.Length; i++ )
		{
			if( char.IsWhiteSpace( value[ i ] ) )
				return true;
		}
		return false;
	}
}
