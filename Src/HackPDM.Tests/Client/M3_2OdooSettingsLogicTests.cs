using HackPDM.Settings;

namespace HackPDM.Tests.Client;

public sealed class M3_2OdooSettingsLogicTests
{
	[Theory]
	[InlineData( "http://pdm.example.com", "", true, false, null, "pdm.example.com", "http://pdm.example.com", true )]
	[InlineData( "https://pdm.example.com", "8443", false, true, "8443", null, "https://pdm.example.com:8443", false )]
	[InlineData( "https://pdm.example.com:8443/", "", false, true, "8443", "pdm.example.com", "https://pdm.example.com:8443", null )]
	[InlineData( "http://localhost:8069", "", true, false, null, null, null, false )]
	[InlineData( "https://pdm.example.com:8443/odoo", "", true, true, "8443", "pdm.example.com/odoo", "https://pdm.example.com:8443/odoo", null )]
	[InlineData( "https://pdm.example.com/odoo", "8443", true, true, "8443", null, "https://pdm.example.com:8443/odoo", null )]
	[InlineData( "pdm.example.com/odoo", "8443", true, true, "8443", null, "https://pdm.example.com:8443/odoo", null )]
	[InlineData( "https://[::1]:8443/odoo", "", true, true, null, null, "https://[::1]:8443/odoo", null )]
	public void ValidateAndNormalizeEndpoint_AcceptsAndNormalizesValidInputs(
		string address,
		string port,
		bool useHttps,
		bool expectedUseHttps,
		string? expectedPort,
		string? expectedNormalized,
		string? expectedUrl,
		bool? expectedPlainHttpConfirm )
	{
		EndpointValidationResult result = OdooSettingsRules.ValidateAndNormalizeEndpoint( address, port, useHttps );
		Assert.True( result.IsValid );
		Assert.Equal( expectedUseHttps, result.EffectiveUseHttps );
		if( expectedPort is not null )
			Assert.Equal( expectedPort, result.EffectivePort );
		if( expectedNormalized is not null )
			Assert.Equal( expectedNormalized, result.NormalizedAddress );
		if( expectedUrl is not null )
			Assert.Equal( expectedUrl, result.BuiltUrl );
		if( expectedPlainHttpConfirm.HasValue )
		{
			bool needsConfirm = OdooSettingsRules.RequiresPlainHttpConfirmation( result.BuiltUrl, result.EffectiveUseHttps );
			Assert.Equal( expectedPlainHttpConfirm.Value, needsConfirm );
		}
	}

	[Theory]
	[InlineData( "https://pdm.example.com:8069", "8443", true )]
	[InlineData( "https://pdm.example.com:443", "8069", true )]
	[InlineData( "http://pdm.example.com:80", "8069", false )]
	[InlineData( "https://pdm.example.com:0", "", true )]
	[InlineData( "https://pdm.example.com:70000", "", true )]
	[InlineData( "https://pdm.example.com:abc", "", true )]
	[InlineData( "https://pdm.example.com:", "", true )]
	[InlineData( "ftp://pdm.example.com", "", true )]
	[InlineData( "https://user:pass@pdm.example.com", "", true )]
	[InlineData( "https://pdm.example.com?x=1", "", true )]
	[InlineData( "https://pdm.example.com#frag", "", true )]
	[InlineData( "pdm example.com", "", true )]
	[InlineData( "pdm.example.com", "0", true )]
	[InlineData( "pdm.example.com", "70000", true )]
	[InlineData( "pdm.example.com", "abc", true )]
	public void ValidateAndNormalizeEndpoint_RejectsMalformedOrConflictingInputs( string address, string port, bool useHttps )
		=> Assert.False( OdooSettingsRules.ValidateAndNormalizeEndpoint( address, port, useHttps ).IsValid );

	[Theory]
	[InlineData( "", "", false, false, false, "alice", "secret", nameof( CredentialPersistenceAction.None ), "alice", "secret", false )]
	[InlineData( "bob", "", true, false, false, null, null, nameof( CredentialPersistenceAction.None ), null, null, true )]
	[InlineData( "", "newpass", false, true, false, null, null, nameof( CredentialPersistenceAction.None ), null, null, true )]
	[InlineData( "bob", "newpass", true, true, false, null, null, nameof( CredentialPersistenceAction.Save ), "bob", "newpass", false )]
	[InlineData( "", "", true, true, false, null, null, nameof( CredentialPersistenceAction.Delete ), null, null, false )]
	[InlineData( " alice ", "new-pass", false, true, true, "alice", "old-pass", nameof( CredentialPersistenceAction.Save ), "alice", "new-pass", false )]
	[InlineData( "   ", "old-pass", true, false, true, "alice", "old-pass", nameof( CredentialPersistenceAction.Delete ), "", null, false )]
	[InlineData( "alice", "", false, true, true, "alice", "old-pass", nameof( CredentialPersistenceAction.Delete ), null, null, false )]
	public void ResolveCredentials_PreservesExistingWhenLoadFailed_SavesWhenNonEmpty_AndDeletesWhenCleared(
		string uiUser,
		string uiPass,
		bool userDirty,
		bool passDirty,
		bool loadSucceeded,
		string? existingUser,
		string? existingPass,
		string expectedAction,
		string? expectedUser,
		string? expectedPass,
		bool expectError )
	{
		CredentialSavePlan plan = OdooSettingsRules.ResolveCredentials(
			uiUser, uiPass, userDirty, passDirty, loadSucceeded, existingUser, existingPass );

		Assert.Equal( Enum.Parse<CredentialPersistenceAction>( expectedAction ), plan.Action );
		if( expectError )
			Assert.NotNull( plan.ErrorMessage );
		else
			Assert.Null( plan.ErrorMessage );
		if( expectedUser is not null )
			Assert.Equal( expectedUser, plan.EffectiveUser );
		if( expectedPass is not null )
			Assert.Equal( expectedPass, plan.EffectivePass );
	}

	[Theory]
	[InlineData( "https://pdm.example.com", "HTTPS://PDM.EXAMPLE.COM", "odoopdm", "odoopdm", "alice", "alice", "secret", "secret", true, false )]
	[InlineData( "https://pdm.example.com", "https://pdm2.example.com", "odoopdm", "odoopdm", "alice", "alice", "secret", "secret", true, true )]
	[InlineData( "https://pdm.example.com", "https://pdm.example.com", "odoopdm", "odoopdm_staging", "alice", "alice", "secret", "secret", true, true )]
	[InlineData( "https://pdm.example.com", "https://pdm.example.com", "odoopdm", "odoopdm", "alice", "bob", "secret", "secret", true, true )]
	[InlineData( "https://pdm.example.com", "https://pdm.example.com", "odoopdm", "odoopdm", "alice", "", "secret", "", false, false )]
	public void HasConnectionChanged_DetectsUrlDbUserAndPasswordDiffs_AndSkipsCredDiffWhenDisabled(
		string urlA, string urlB,
		string dbA, string dbB,
		string userA, string userB,
		string passA, string passB,
		bool compareCredentials,
		bool expectedChanged )
		=> Assert.Equal(
			expectedChanged,
			OdooSettingsRules.HasConnectionChanged( urlA, urlB, dbA, dbB, userA, userB, passA, passB, compareCredentials ) );
}
