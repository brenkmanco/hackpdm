using HackPDM.Core.Automation;

namespace HackPDM.Tests.Automation;

public class AutomationRegistryHardeningTests
{
	[Fact]
	public async Task Shared_ConcurrentAccess_ReturnsSingleInstance()
	{
		AutomationRegistry?[] instances = await Task.WhenAll(
			Enumerable.Range( 0, 32 ).Select( _ => Task.Run( static () => AutomationRegistry.Shared ) ) );
		AutomationRegistry first = Assert.IsType<AutomationRegistry>( instances[ 0 ] );
		Assert.All( instances, i => Assert.Same( first, i ) );
	}

	[Theory]
	[InlineData( "odoo.create", """{"model":"hp.entry","values":{"name":"x"}}""" )]
	[InlineData( "odoo.write", """{"model":"hp.entry","ids":[1],"values":{"name":"x"}}""" )]
	[InlineData( "odoo.unlink", """{"model":"hp.entry","ids":[1]}""" )]
	[InlineData( "odoo.execute", """{"model":"hp.directory","method":"get_entries"}""" )]
	[InlineData( "odoo.call", """{"service":"common","method":"version"}""" )]
	[InlineData( "entries.upload_preview", """{"version_id":1,"base64":"AAAA"}""" )]
	[InlineData( "pdm.delete", """{"entry_ids":[1]}""" )]
	[InlineData( "pdm.permanent_delete", """{"entry_ids":[1]}""" )]
	[InlineData( "pdm.download_versions", """{"version_ids":[1]}""" )]
	public async Task Policy_AllowDestructiveFalse_RefusesDestructiveCommands( string command, string argsJson )
	{
		AutomationRegistry registry = AutomationTestKit.CreateCoreRegistry( allowDestructive: false );
		Assert.True( registry.TryGet( command, out IAutomationCommand cmd ) );
		Assert.True( cmd.Info.IsDestructive );
		await registry.InvokeErrorAsync( command, argsJson, AutomationErrorCodes.Disabled );
	}

	[Fact]
	public async Task OdooModels_AndExecuteDescription_MatchActualServerSchema()
	{
		AutomationRegistry registry = AutomationTestKit.CreateCoreRegistry();
		JsonArray models = ( await registry.InvokeOkAsync( "odoo.models" ) ).AsArray();

		Assert.DoesNotContain( "hp.version.relationship", models.Select( m => m![ "model" ]!.GetValue<string>() ) );
		string PurposeOf( string model )
			=> models.Single( m => m![ "model" ]!.GetValue<string>() == model )![ "purpose" ]!.GetValue<string>();
		Assert.Contains( "hp_version_relationship", PurposeOf( "hp.version" ) );

		string releasePurpose = PurposeOf( "hp.release" );
		Assert.DoesNotContain( "release module", releasePurpose, StringComparison.OrdinalIgnoreCase );
		Assert.Contains( "hackpdm", releasePurpose, StringComparison.OrdinalIgnoreCase );

		Assert.True( registry.TryGet( "odoo.execute", out IAutomationCommand executeCmd ) );
		Assert.Contains( "hp.directory", executeCmd.Info.Description );
		Assert.DoesNotContain( "model=hp.entry method=get_entries", executeCmd.Info.Description );
	}

	[Fact]
	public async Task Policy_Denied_MatchesCaseInsensitivelyWithDefaultHashSet()
	{
		AutomationRegistry registry = new()
		{
			Policy = new AutomationPolicy { Denied = new HashSet<string> { "automation.describe", "events.*" } },
		};

		foreach( string denied in new[] { "AUTOMATION.DESCRIBE", "EVENTS.POLL" } )
			await registry.InvokeErrorAsync( denied, "{}", AutomationErrorCodes.Disabled );
		await registry.InvokeOkAsync( "automation.list" );
	}

	[Fact]
	public async Task InvokeAsync_InternalOperationCanceledException_MapsToCancelled()
	{
		AutomationRegistry registry = new();
		registry.Register( "test.internal_cancel_task", "Internal Cancel Task", "Returns canceled task",
			null, AutomationHints.ReadOnly, ( _, _, _ ) => Task.FromCanceled<object?>( TestKit.Canceled ) );
		registry.Register( "test.internal_cancel_throw", "Internal Cancel Throw", "Throws OperationCanceledException",
			null, AutomationHints.ReadOnly,
			( _, _, _ ) => Task.FromException<object?>( new OperationCanceledException( "internal abort" ) ) );

		await registry.InvokeErrorAsync( "test.internal_cancel_task", "{}", AutomationErrorCodes.Cancelled );
		AutomationResult r2 = await registry.InvokeErrorAsync(
			"test.internal_cancel_throw", "{}", AutomationErrorCodes.Cancelled );
		Assert.Equal( "internal abort", r2.ErrorMessage );
	}
}
