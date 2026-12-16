using System;

using HackPDM.Core.Odoo;

namespace HackPDM.Tests.Core;

public sealed class OdooSettingsPolicyTests
{
	[Theory]
	[InlineData( null, "", true, "Invalid Server Address" )]
	[InlineData( "   ", "", true, "Invalid Server Address" )]
	[InlineData( "odoo.example.com /path", "", true, "Invalid Server Address" )]
	[InlineData( "odoo.example.com", "0", true, "Invalid Port" )]
	[InlineData( "odoo.example.com", "65536", true, "Invalid Port" )]
	[InlineData( "odoo.example.com", "abc", true, "Invalid Port" )]
	[InlineData( "odoo.example.com", "-1", true, "Invalid Port" )]
	[InlineData( "https://odoo.example.com:99999", "", true, "Invalid Port" )]
	[InlineData( "https://odoo.example.com:abc", "", true, "Invalid Port" )]
	[InlineData( "ftp://odoo.example.com", "", true, "Invalid Server Address" )]
	[InlineData( "https://user:pass@odoo.example.com", "", true, "Invalid Server Address" )]
	[InlineData( "https://odoo.example.com?db=prod", "", true, "Invalid Server Address" )]
	[InlineData( "https://odoo.example.com#frag", "", true, "Invalid Server Address" )]
	[InlineData( "https://odoo.example.com:8069", "8443", true, "Port Conflict" )]
	public void ValidateAndNormalizeEndpoint_RejectsInvalidOrConflictingInputs(
		string? rawAddress,
		string? rawPort,
		bool useHttps,
		string expectedTitle )
	{
		EndpointValidationResult result = OdooSettingsPolicy.ValidateAndNormalizeEndpoint( rawAddress, rawPort, useHttps );

		Assert.False( result.IsValid );
		Assert.Equal( expectedTitle, result.ErrorTitle );
		Assert.False( string.IsNullOrWhiteSpace( result.ErrorMessage ) );
		Assert.Equal( string.Empty, result.BuiltUrl );
	}

	[Theory]
	[InlineData( "odoo.example.com", "", true, "odoo.example.com", "", true, "https://odoo.example.com" )]
	[InlineData( "  https://odoo.example.com/pdm/  ", "", false, "odoo.example.com/pdm", "", true, "https://odoo.example.com/pdm" )]
	[InlineData( "http://odoo.example.com:8069/", "", true, "odoo.example.com", "8069", false, "http://odoo.example.com:8069" )]
	[InlineData( "https://odoo.example.com:443", "", true, "odoo.example.com", "", true, "https://odoo.example.com" )]
	[InlineData( "odoo.example.com:8069", "8069", false, "odoo.example.com", "8069", false, "http://odoo.example.com:8069" )]
	[InlineData( "[::1]:8069", "", false, "[::1]", "8069", false, "http://[::1]:8069" )]
	[InlineData( "https://[2001:db8::1]/api/", "", false, "[2001:db8::1]/api", "", true, "https://[2001:db8::1]/api" )]
	public void ValidateAndNormalizeEndpoint_NormalizesValidEndpoints(
		string rawAddress,
		string rawPort,
		bool useHttps,
		string expectedAddress,
		string expectedPort,
		bool expectedHttps,
		string expectedUrl )
	{
		EndpointValidationResult result = OdooSettingsPolicy.ValidateAndNormalizeEndpoint( rawAddress, rawPort, useHttps );

		Assert.True( result.IsValid );
		Assert.Null( result.ErrorTitle );
		Assert.Null( result.ErrorMessage );
		Assert.Equal( expectedAddress, result.NormalizedAddress );
		Assert.Equal( expectedPort, result.EffectivePort );
		Assert.Equal( expectedHttps, result.EffectiveUseHttps );
		Assert.Equal( expectedUrl, result.BuiltUrl );
	}

	[Fact]
	public void RequiresPlainHttpConfirmation_DistinguishesLoopbackRemoteAndHttps()
	{
		Assert.Throws<ArgumentNullException>( () => OdooSettingsPolicy.RequiresPlainHttpConfirmation( null!, false ) );
		Assert.True( OdooSettingsPolicy.RequiresPlainHttpConfirmation( "http://odoo.example.com:8069", false ) );
		Assert.True( OdooSettingsPolicy.RequiresPlainHttpConfirmation( "http://odoo.example.com", true ) );
		Assert.False( OdooSettingsPolicy.RequiresPlainHttpConfirmation( "http://localhost:8069", false ) );
		Assert.False( OdooSettingsPolicy.RequiresPlainHttpConfirmation( "http://127.0.0.1:8069", false ) );
		Assert.False( OdooSettingsPolicy.RequiresPlainHttpConfirmation( "https://odoo.example.com", true ) );
	}

	[Fact]
	public void ResolveCredentials_WhenLoadFailed_HandlesDirtyAndErrorCases()
	{
		CredentialSavePlan untouched = OdooSettingsPolicy.ResolveCredentials(
			"", "", userDirty: false, passDirty: false, loadSucceeded: false, existingUser: "alice", existingPass: "secret" );
		Assert.Equal( CredentialPersistenceAction.None, untouched.Action );
		Assert.Equal( "alice", untouched.EffectiveUser );
		Assert.Equal( "secret", untouched.EffectivePass );
		Assert.Null( untouched.ErrorMessage );

		CredentialSavePlan singleDirty = OdooSettingsPolicy.ResolveCredentials(
			"bob", "", userDirty: true, passDirty: false, loadSucceeded: false, existingUser: "alice", existingPass: "secret" );
		Assert.Equal( CredentialPersistenceAction.None, singleDirty.Action );
		Assert.NotNull( singleDirty.ErrorMessage );

		CredentialSavePlan replaceBoth = OdooSettingsPolicy.ResolveCredentials(
			"  bob  ", "newpass", userDirty: true, passDirty: true, loadSucceeded: false, existingUser: "alice", existingPass: "secret" );
		Assert.Equal( CredentialPersistenceAction.Save, replaceBoth.Action );
		Assert.Equal( "bob", replaceBoth.EffectiveUser );
		Assert.Equal( "newpass", replaceBoth.EffectivePass );
		Assert.Null( replaceBoth.ErrorMessage );

		CredentialSavePlan clearBoth = OdooSettingsPolicy.ResolveCredentials(
			"   ", "", userDirty: true, passDirty: true, loadSucceeded: false, existingUser: "alice", existingPass: "secret" );
		Assert.Equal( CredentialPersistenceAction.Delete, clearBoth.Action );
		Assert.Equal( string.Empty, clearBoth.EffectiveUser );
		Assert.Equal( string.Empty, clearBoth.EffectivePass );
		Assert.Null( clearBoth.ErrorMessage );

		CredentialSavePlan partialBoth = OdooSettingsPolicy.ResolveCredentials(
			"bob", "", userDirty: true, passDirty: true, loadSucceeded: false, existingUser: "alice", existingPass: "secret" );
		Assert.Equal( CredentialPersistenceAction.None, partialBoth.Action );
		Assert.NotNull( partialBoth.ErrorMessage );
	}

	[Fact]
	public void ResolveCredentials_WhenLoadSucceeded_PlansSaveDeleteOrNone()
	{
		CredentialSavePlan keepExisting = OdooSettingsPolicy.ResolveCredentials(
			null, null, userDirty: false, passDirty: false, loadSucceeded: true, existingUser: "alice", existingPass: "secret" );
		Assert.Equal( CredentialPersistenceAction.Save, keepExisting.Action );
		Assert.Equal( "alice", keepExisting.EffectiveUser );
		Assert.Equal( "secret", keepExisting.EffectivePass );

		CredentialSavePlan updateUser = OdooSettingsPolicy.ResolveCredentials(
			"  bob  ", null, userDirty: true, passDirty: false, loadSucceeded: true, existingUser: "alice", existingPass: "secret" );
		Assert.Equal( CredentialPersistenceAction.Save, updateUser.Action );
		Assert.Equal( "bob", updateUser.EffectiveUser );
		Assert.Equal( "secret", updateUser.EffectivePass );

		CredentialSavePlan deleteOnClearedUser = OdooSettingsPolicy.ResolveCredentials(
			"  ", null, userDirty: true, passDirty: false, loadSucceeded: true, existingUser: "alice", existingPass: "secret" );
		Assert.Equal( CredentialPersistenceAction.Delete, deleteOnClearedUser.Action );

		CredentialSavePlan deleteOnClearedPass = OdooSettingsPolicy.ResolveCredentials(
			null, "", userDirty: false, passDirty: true, loadSucceeded: true, existingUser: "alice", existingPass: "secret" );
		Assert.Equal( CredentialPersistenceAction.Delete, deleteOnClearedPass.Action );

		CredentialSavePlan emptyUntouched = OdooSettingsPolicy.ResolveCredentials(
			"", "", userDirty: false, passDirty: false, loadSucceeded: true, existingUser: "", existingPass: "" );
		Assert.Equal( CredentialPersistenceAction.None, emptyUntouched.Action );
	}

	[Fact]
	public void HasConnectionChanged_RespectsUrlCaseInsensitivityDbCaseAndCredentialFlag()
	{
		Assert.False( OdooSettingsPolicy.HasConnectionChanged(
			"HTTPS://Odoo.Example.Com",
			"https://odoo.example.com",
			"pdm_db",
			"pdm_db",
			"alice",
			"alice",
			"pw",
			"pw" ) );

		Assert.True( OdooSettingsPolicy.HasConnectionChanged(
			"https://odoo.example.com",
			"https://odoo.example.com",
			"pdm_db",
			"PDM_DB",
			"alice",
			"alice",
			"pw",
			"pw" ) );

		Assert.True( OdooSettingsPolicy.HasConnectionChanged(
			"https://odoo.example.com",
			"https://odoo.example.com",
			"pdm_db",
			"pdm_db",
			"alice",
			"bob",
			"pw",
			"pw",
			compareCredentials: true ) );

		Assert.False( OdooSettingsPolicy.HasConnectionChanged(
			"https://odoo.example.com",
			"https://odoo.example.com",
			"pdm_db",
			"pdm_db",
			"alice",
			"bob",
			"pw",
			"other",
			compareCredentials: false ) );
	}
}