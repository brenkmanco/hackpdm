using HackPDM.Core.Odoo;

namespace HackPDM.Settings;

/// <summary>Client facade over <see cref="OdooSettingsPolicy"/> for endpoint validation, credential planning, and diffing.</summary>
internal static class OdooSettingsRules
{
	public static EndpointValidationResult ValidateAndNormalizeEndpoint( string? rawAddress, string? rawPort, bool useHttps )
	{
		return OdooSettingsPolicy.ValidateAndNormalizeEndpoint( rawAddress, rawPort, useHttps );
	}

	public static bool RequiresPlainHttpConfirmation( string url, bool effectiveUseHttps )
	{
		return OdooSettingsPolicy.RequiresPlainHttpConfirmation( url, effectiveUseHttps );
	}

	public static CredentialSavePlan ResolveCredentials(
		string? uiUser,
		string? uiPass,
		bool userDirty,
		bool passDirty,
		bool loadSucceeded,
		string? existingUser,
		string? existingPass )
	{
		return OdooSettingsPolicy.ResolveCredentials(
			uiUser,
			uiPass,
			userDirty,
			passDirty,
			loadSucceeded,
			existingUser,
			existingPass );
	}

	public static bool HasConnectionChanged(
		string? previousUrl,
		string nextUrl,
		string? previousDb,
		string nextDb,
		string? previousUser,
		string nextUser,
		string? previousPass,
		string nextPass,
		bool compareCredentials = true )
	{
		return OdooSettingsPolicy.HasConnectionChanged(
			previousUrl,
			nextUrl,
			previousDb,
			nextDb,
			previousUser,
			nextUser,
			previousPass,
			nextPass,
			compareCredentials );
	}
}