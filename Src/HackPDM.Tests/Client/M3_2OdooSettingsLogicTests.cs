using HackPDM.Settings;

namespace HackPDM.Tests.Client;

public sealed class M3_2OdooSettingsLogicTests
{
	[Fact]
	public void ValidateAndNormalizeEndpoint_SyncsSchemeAndPorts_AndRejectsMalformedInputs()
	{
		// http://host with UseHttps=true syncs EffectiveUseHttps=false and strips scheme cleanly.
		EndpointValidationResult httpWithHttpsChecked = OdooSettingsRules.ValidateAndNormalizeEndpoint( "http://pdm.example.com", "", useHttps: true );
		Assert.True( httpWithHttpsChecked.IsValid );
		Assert.False( httpWithHttpsChecked.EffectiveUseHttps );
		Assert.Equal( "pdm.example.com", httpWithHttpsChecked.NormalizedAddress );
		Assert.Equal( "http://pdm.example.com", httpWithHttpsChecked.BuiltUrl );
		Assert.True( OdooSettingsRules.RequiresPlainHttpConfirmation( httpWithHttpsChecked.BuiltUrl, httpWithHttpsChecked.EffectiveUseHttps ) );

		// https://host with explicit Port=8443 preserves port 8443.
		EndpointValidationResult httpsWithPortField = OdooSettingsRules.ValidateAndNormalizeEndpoint( "https://pdm.example.com", "8443", useHttps: false );
		Assert.True( httpsWithPortField.IsValid );
		Assert.True( httpsWithPortField.EffectiveUseHttps );
		Assert.Equal( "8443", httpsWithPortField.EffectivePort );
		Assert.Equal( "https://pdm.example.com:8443", httpsWithPortField.BuiltUrl );
		Assert.False( OdooSettingsRules.RequiresPlainHttpConfirmation( httpsWithPortField.BuiltUrl, httpsWithPortField.EffectiveUseHttps ) );

		// https://host:8443 with empty Port adopts 8443.
		EndpointValidationResult adoptsUriPort = OdooSettingsRules.ValidateAndNormalizeEndpoint( "https://pdm.example.com:8443/", "", useHttps: false );
		Assert.True( adoptsUriPort.IsValid );
		Assert.Equal( "8443", adoptsUriPort.EffectivePort );
		Assert.Equal( "pdm.example.com", adoptsUriPort.NormalizedAddress );
		Assert.Equal( "https://pdm.example.com:8443", adoptsUriPort.BuiltUrl );

		// Loopback http://localhost:8069 does not require non-loopback plain-HTTP warning.
		EndpointValidationResult loopback = OdooSettingsRules.ValidateAndNormalizeEndpoint( "http://localhost:8069", "", useHttps: true );
		Assert.True( loopback.IsValid );
		Assert.False( loopback.EffectiveUseHttps );
		Assert.False( OdooSettingsRules.RequiresPlainHttpConfirmation( loopback.BuiltUrl, loopback.EffectiveUseHttps ) );

		// Conflicting explicit ports fail (including explicit default ports :443 / :80).
		Assert.False( OdooSettingsRules.ValidateAndNormalizeEndpoint( "https://pdm.example.com:8069", "8443", useHttps: true ).IsValid );
		Assert.False( OdooSettingsRules.ValidateAndNormalizeEndpoint( "https://pdm.example.com:443", "8069", useHttps: true ).IsValid );
		Assert.False( OdooSettingsRules.ValidateAndNormalizeEndpoint( "http://pdm.example.com:80", "8069", useHttps: false ).IsValid );

		// Subpath + port in URL, subpath + port field, scheme-less host/path + port field, and IPv6 subpath + port.
		EndpointValidationResult subpathWithUrlPort = OdooSettingsRules.ValidateAndNormalizeEndpoint( "https://pdm.example.com:8443/odoo", "", useHttps: true );
		Assert.True( subpathWithUrlPort.IsValid );
		Assert.Equal( "8443", subpathWithUrlPort.EffectivePort );
		Assert.Equal( "pdm.example.com/odoo", subpathWithUrlPort.NormalizedAddress );
		Assert.Equal( "https://pdm.example.com:8443/odoo", subpathWithUrlPort.BuiltUrl );

		EndpointValidationResult subpathWithPortField = OdooSettingsRules.ValidateAndNormalizeEndpoint( "https://pdm.example.com/odoo", "8443", useHttps: true );
		Assert.True( subpathWithPortField.IsValid );
		Assert.Equal( "8443", subpathWithPortField.EffectivePort );
		Assert.Equal( "https://pdm.example.com:8443/odoo", subpathWithPortField.BuiltUrl );

		EndpointValidationResult schemelessSubpathWithPort = OdooSettingsRules.ValidateAndNormalizeEndpoint( "pdm.example.com/odoo", "8443", useHttps: true );
		Assert.True( schemelessSubpathWithPort.IsValid );
		Assert.Equal( "8443", schemelessSubpathWithPort.EffectivePort );
		Assert.Equal( "https://pdm.example.com:8443/odoo", schemelessSubpathWithPort.BuiltUrl );

		EndpointValidationResult ipv6SubpathWithPort = OdooSettingsRules.ValidateAndNormalizeEndpoint( "https://[::1]:8443/odoo", "", useHttps: true );
		Assert.True( ipv6SubpathWithPort.IsValid );
		Assert.Equal( "https://[::1]:8443/odoo", ipv6SubpathWithPort.BuiltUrl );

		// Out-of-range / non-numeric authority ports in URL fail instead of being silently stripped.
		Assert.False( OdooSettingsRules.ValidateAndNormalizeEndpoint( "https://pdm.example.com:0", "", useHttps: true ).IsValid );
		Assert.False( OdooSettingsRules.ValidateAndNormalizeEndpoint( "https://pdm.example.com:70000", "", useHttps: true ).IsValid );
		Assert.False( OdooSettingsRules.ValidateAndNormalizeEndpoint( "https://pdm.example.com:abc", "", useHttps: true ).IsValid );
		Assert.False( OdooSettingsRules.ValidateAndNormalizeEndpoint( "https://pdm.example.com:", "", useHttps: true ).IsValid );

		// Unsupported schemes, userinfo, query, fragments, spaces, and bad ports fail.
		Assert.False( OdooSettingsRules.ValidateAndNormalizeEndpoint( "ftp://pdm.example.com", "", useHttps: true ).IsValid );
		Assert.False( OdooSettingsRules.ValidateAndNormalizeEndpoint( "https://user:pass@pdm.example.com", "", useHttps: true ).IsValid );
		Assert.False( OdooSettingsRules.ValidateAndNormalizeEndpoint( "https://pdm.example.com?x=1", "", useHttps: true ).IsValid );
		Assert.False( OdooSettingsRules.ValidateAndNormalizeEndpoint( "https://pdm.example.com#frag", "", useHttps: true ).IsValid );
		Assert.False( OdooSettingsRules.ValidateAndNormalizeEndpoint( "pdm example.com", "", useHttps: true ).IsValid );
		Assert.False( OdooSettingsRules.ValidateAndNormalizeEndpoint( "pdm.example.com", "0", useHttps: true ).IsValid );
		Assert.False( OdooSettingsRules.ValidateAndNormalizeEndpoint( "pdm.example.com", "70000", useHttps: true ).IsValid );
		Assert.False( OdooSettingsRules.ValidateAndNormalizeEndpoint( "pdm.example.com", "abc", useHttps: true ).IsValid );
	}

	[Fact]
	public void ResolveCredentials_PreservesExistingWhenLoadFailed_SavesWhenNonEmpty_AndDeletesWhenCleared()
	{
		// S5-07: keyring load failed and user did not edit user/pass -> never blank existing values!
		CredentialSavePlan failedLoadUntouched = OdooSettingsRules.ResolveCredentials(
			uiUser: "",
			uiPass: "",
			userDirty: false,
			passDirty: false,
			loadSucceeded: false,
			existingUser: "alice",
			existingPass: "secret" );
		Assert.Equal( "alice", failedLoadUntouched.EffectiveUser );
		Assert.Equal( "secret", failedLoadUntouched.EffectivePass );
		Assert.Equal( CredentialPersistenceAction.None, failedLoadUntouched.Action );
		Assert.Null( failedLoadUntouched.ErrorMessage );

		// S5-07: keyring load failed and user edited only ONE field -> reject partial edit with error!
		CredentialSavePlan failedLoadUserOnly = OdooSettingsRules.ResolveCredentials(
			uiUser: "bob",
			uiPass: "",
			userDirty: true,
			passDirty: false,
			loadSucceeded: false,
			existingUser: null,
			existingPass: null );
		Assert.Equal( CredentialPersistenceAction.None, failedLoadUserOnly.Action );
		Assert.NotNull( failedLoadUserOnly.ErrorMessage );

		CredentialSavePlan failedLoadPassOnly = OdooSettingsRules.ResolveCredentials(
			uiUser: "",
			uiPass: "newpass",
			userDirty: false,
			passDirty: true,
			loadSucceeded: false,
			existingUser: null,
			existingPass: null );
		Assert.Equal( CredentialPersistenceAction.None, failedLoadPassOnly.Action );
		Assert.NotNull( failedLoadPassOnly.ErrorMessage );

		// S5-07: keyring load failed and user entered BOTH user and pass -> Save normally!
		CredentialSavePlan failedLoadBothEntered = OdooSettingsRules.ResolveCredentials(
			uiUser: "bob",
			uiPass: "newpass",
			userDirty: true,
			passDirty: true,
			loadSucceeded: false,
			existingUser: null,
			existingPass: null );
		Assert.Equal( "bob", failedLoadBothEntered.EffectiveUser );
		Assert.Equal( "newpass", failedLoadBothEntered.EffectivePass );
		Assert.Equal( CredentialPersistenceAction.Save, failedLoadBothEntered.Action );
		Assert.Null( failedLoadBothEntered.ErrorMessage );

		// S5-07: keyring load failed and user explicitly cleared BOTH fields -> Delete!
		CredentialSavePlan failedLoadBothCleared = OdooSettingsRules.ResolveCredentials(
			uiUser: "",
			uiPass: "",
			userDirty: true,
			passDirty: true,
			loadSucceeded: false,
			existingUser: null,
			existingPass: null );
		Assert.Equal( CredentialPersistenceAction.Delete, failedLoadBothCleared.Action );
		Assert.Null( failedLoadBothCleared.ErrorMessage );

		// S5-06: non-empty user + pass after load/edit -> Save.
		CredentialSavePlan savePlan = OdooSettingsRules.ResolveCredentials(
			uiUser: " alice ",
			uiPass: "new-pass",
			userDirty: false,
			passDirty: true,
			loadSucceeded: true,
			existingUser: "alice",
			existingPass: "old-pass" );
		Assert.Equal( "alice", savePlan.EffectiveUser );
		Assert.Equal( "new-pass", savePlan.EffectivePass );
		Assert.Equal( CredentialPersistenceAction.Save, savePlan.Action );

		// S5-06: explicitly cleared user -> Delete keyring entry.
		CredentialSavePlan clearedUser = OdooSettingsRules.ResolveCredentials(
			uiUser: "   ",
			uiPass: "old-pass",
			userDirty: true,
			passDirty: false,
			loadSucceeded: true,
			existingUser: "alice",
			existingPass: "old-pass" );
		Assert.Equal( "", clearedUser.EffectiveUser );
		Assert.Equal( CredentialPersistenceAction.Delete, clearedUser.Action );

		// S5-06: explicitly cleared password -> Delete keyring entry.
		CredentialSavePlan clearedPass = OdooSettingsRules.ResolveCredentials(
			uiUser: "alice",
			uiPass: "",
			userDirty: false,
			passDirty: true,
			loadSucceeded: true,
			existingUser: "alice",
			existingPass: "old-pass" );
		Assert.Equal( CredentialPersistenceAction.Delete, clearedPass.Action );
	}

	[Fact]
	public void HasConnectionChanged_DetectsUrlDbUserAndPasswordDiffs_AndSkipsCredDiffWhenDisabled()
	{
		Assert.False( OdooSettingsRules.HasConnectionChanged(
			"https://pdm.example.com", "HTTPS://PDM.EXAMPLE.COM",
			"odoopdm", "odoopdm",
			"alice", "alice",
			"secret", "secret" ) );

		Assert.True( OdooSettingsRules.HasConnectionChanged(
			"https://pdm.example.com", "https://pdm2.example.com",
			"odoopdm", "odoopdm",
			"alice", "alice",
			"secret", "secret" ) );

		Assert.True( OdooSettingsRules.HasConnectionChanged(
			"https://pdm.example.com", "https://pdm.example.com",
			"odoopdm", "odoopdm_staging",
			"alice", "alice",
			"secret", "secret" ) );

		Assert.True( OdooSettingsRules.HasConnectionChanged(
			"https://pdm.example.com", "https://pdm.example.com",
			"odoopdm", "odoopdm",
			"alice", "bob",
			"secret", "secret" ) );

		Assert.False( OdooSettingsRules.HasConnectionChanged(
			"https://pdm.example.com", "https://pdm.example.com",
			"odoopdm", "odoopdm",
			"alice", "",
			"secret", "",
			compareCredentials: false ) );
	}
}
