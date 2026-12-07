using System.Text.Json.Nodes;

using HackPDM.Core.Automation;

namespace HackPDM.Tests.Automation;

public class AutomationRegistryHardeningTests
{
	private sealed class StubWorkflowService : IPdmWorkflowService
	{
		public event Action? ResumableDownloadChanged { add { } remove { } }
		public bool HasActiveCommit => false;
		public Task<IReadOnlyList<int>> GetDirectoryEntryIdsAsync( int directoryId, bool withSubdirectories, bool withDeleted = false ) => Task.FromResult<IReadOnlyList<int>>( [] );
		public Task<IReadOnlyList<int>> GetDirectoryEntryIdsAsync( int directoryId, bool withSubdirectories, bool withDeleted, CancellationToken token ) => Task.FromResult<IReadOnlyList<int>>( [] );
		public Task GetLatestAsync( IReadOnlyList<int> entryIds ) => Task.CompletedTask;
		public Task GetLatestAsync( IReadOnlyList<int> entryIds, CancellationToken token ) => Task.CompletedTask;
		public Task CheckoutAsync( IReadOnlyList<int> entryIds ) => Task.CompletedTask;
		public Task CheckoutAsync( IReadOnlyList<int> entryIds, CancellationToken token ) => Task.CompletedTask;
		public Task CheckoutAsync( IReadOnlyList<int> entryIds, bool includeDependencies, CancellationToken token = default ) => Task.CompletedTask;
		public Task CheckoutLatestAsync( IReadOnlyList<int> entryIds ) => Task.CompletedTask;
		public Task CheckoutLatestAsync( IReadOnlyList<int> entryIds, CancellationToken token ) => Task.CompletedTask;
		public Task CheckoutLatestAsync( IReadOnlyList<int> entryIds, bool includeDependencies, CancellationToken token = default ) => Task.CompletedTask;
		public Task UnCheckoutAsync( IReadOnlyList<int> entryIds ) => Task.CompletedTask;
		public Task UnCheckoutAsync( IReadOnlyList<int> entryIds, CancellationToken token ) => Task.CompletedTask;
		public Task UnCheckoutAsync( IReadOnlyList<int> entryIds, bool includeDependencies, bool revertLocalChanges = false, CancellationToken token = default ) => Task.CompletedTask;
		public Task<CheckoutPlan> PlanCheckoutAsync( IReadOnlyList<int> entryIds, bool checkout, bool includeDependencies = false, CancellationToken token = default ) => Task.FromResult( new CheckoutPlan( entryIds, [], [] ) );
		public Task CommitAsync( IEnumerable<HackFile> hackFiles ) => Task.CompletedTask;
		public Task CommitAsync( IEnumerable<HackFile> hackFiles, CancellationToken token ) => Task.CompletedTask;
		public Task<HashSet<HackFile>> CollectCommitFilesAsync( IEnumerable<EntryRow> entries, CancellationToken token = default ) => Task.FromResult<HashSet<HackFile>>( [] );
		public Task<List<HackFile>> CollectFolderCommitFilesAsync( string folderPath, CancellationToken token = default ) => Task.FromResult<List<HackFile>>( [] );
		public Task LogicalDeleteAsync( IReadOnlyList<int> entryIds ) => Task.CompletedTask;
		public Task LogicalDeleteAsync( IReadOnlyList<int> entryIds, CancellationToken token ) => Task.CompletedTask;
		public Task RestoreDeletedInDirectoryAsync( int directoryId, bool withSubdirectories = false ) => Task.CompletedTask;
		public Task RestoreDeletedInDirectoryAsync( int directoryId, bool withSubdirectories, CancellationToken token ) => Task.CompletedTask;
		public Task<bool> IsCurrentUserPdmAdminAsync() => Task.FromResult( false );
		public Task<bool> IsCurrentUserPdmAdminAsync( CancellationToken token ) => Task.FromResult( false );
		public Task<bool> PermanentDeleteAsync( IReadOnlyList<int> entryIds ) => Task.FromResult( false );
		public Task<bool> PermanentDeleteAsync( IReadOnlyList<int> entryIds, CancellationToken token ) => Task.FromResult( false );
		public Task<VersionDownloadPlan?> PlanVersionDownloadAsync( int versionId ) => Task.FromResult<VersionDownloadPlan?>( null );
		public Task<VersionDownloadPlan?> PlanVersionDownloadAsync( int versionId, CancellationToken token ) => Task.FromResult<VersionDownloadPlan?>( null );
		public Task<IReadOnlyList<int>> DownloadVersionsAsync( IReadOnlyList<int> versionIds ) => Task.FromResult<IReadOnlyList<int>>( [] );
		public Task<IReadOnlyList<int>> DownloadVersionsAsync( IReadOnlyList<int> versionIds, CancellationToken token ) => Task.FromResult<IReadOnlyList<int>>( [] );
		public DownloadResumeState? GetResumableDownload() => null;
		public Task<bool> ResumeDownloadAsync() => Task.FromResult( false );
		public Task<bool> ResumeDownloadAsync( CancellationToken token ) => Task.FromResult( false );
		public void ClearResumableDownload() { }
		public bool PrepareForShutdown() => true;
		public Task WaitActiveCommitCleanupAsync( TimeSpan timeout ) => Task.CompletedTask;
	}

	private static AutomationRegistry CreateCoreRegistry( bool allowDestructive = true )
	{
		AutomationRegistry registry = new()
		{
			Policy = new AutomationPolicy { AllowDestructive = allowDestructive },
			IsLoggedIn = static () => true,
		};
		CoreAutomationCommands.Register( registry, new CoreAutomationServices { Workflow = static () => new StubWorkflowService() } );
		return registry;
	}

	[Fact]
	public async Task Shared_ConcurrentAccess_ReturnsSingleInstance()
	{
		AutomationRegistry?[] instances = await Task.WhenAll(
			Enumerable.Range( 0, 32 ).Select( _ => Task.Run( static () => AutomationRegistry.Shared ) ) );
		AutomationRegistry first = Assert.IsType<AutomationRegistry>( instances[ 0 ] );
		foreach( AutomationRegistry? instance in instances )
			Assert.Same( first, instance );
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
		AutomationRegistry registry = CreateCoreRegistry( allowDestructive: false );
		Assert.True( registry.TryGet( command, out IAutomationCommand cmd ) );
		Assert.True( cmd.Info.IsDestructive );

		AutomationResult result = await registry.InvokeAsync( command, argsJson );
		Assert.False( result.Ok );
		Assert.Equal( AutomationErrorCodes.Disabled, result.ErrorCode );
	}

	[Fact]
	public async Task OdooModels_AndExecuteDescription_MatchActualServerSchema()
	{
		AutomationRegistry registry = CreateCoreRegistry();

		AutomationResult modelsResult = await registry.InvokeAsync( "odoo.models", "{}" );
		Assert.True( modelsResult.Ok, modelsResult.ErrorMessage );
		JsonArray models = modelsResult.Value!.AsArray();
		List<string> modelNames = models.Select( m => m![ "model" ]!.GetValue<string>() ).ToList();

		Assert.DoesNotContain( "hp.version.relationship", modelNames );
		JsonObject versionEntry = models.Single( m => m![ "model" ]!.GetValue<string>() == "hp.version" )!.AsObject();
		Assert.Contains( "hp_version_relationship", versionEntry[ "purpose" ]!.GetValue<string>() );

		JsonObject releaseEntry = models.Single( m => m![ "model" ]!.GetValue<string>() == "hp.release" )!.AsObject();
		Assert.DoesNotContain( "release module", releaseEntry[ "purpose" ]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase );
		Assert.Contains( "hackpdm", releaseEntry[ "purpose" ]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase );

		Assert.True( registry.TryGet( "odoo.execute", out IAutomationCommand executeCmd ) );
		Assert.Contains( "hp.directory", executeCmd.Info.Description );
		Assert.DoesNotContain( "model=hp.entry method=get_entries", executeCmd.Info.Description );
	}

	[Fact]
	public async Task Policy_Denied_MatchesCaseInsensitivelyWithDefaultHashSet()
	{
		AutomationRegistry registry = new()
		{
			Policy = new AutomationPolicy
			{
				// Default HashSet<string> uses ordinal case-sensitive comparer
				Denied = new HashSet<string> { "automation.describe", "events.*" },
			},
		};

		AutomationResult exactDiffCase = await registry.InvokeAsync( "AUTOMATION.DESCRIBE", "{}" );
		Assert.False( exactDiffCase.Ok );
		Assert.Equal( AutomationErrorCodes.Disabled, exactDiffCase.ErrorCode );

		AutomationResult wildcardDiffCase = await registry.InvokeAsync( "EVENTS.POLL", "{}" );
		Assert.False( wildcardDiffCase.Ok );
		Assert.Equal( AutomationErrorCodes.Disabled, wildcardDiffCase.ErrorCode );

		AutomationResult allowed = await registry.InvokeAsync( "automation.list", "{}" );
		Assert.True( allowed.Ok, allowed.ErrorMessage );
	}

	[Fact]
	public async Task InvokeAsync_InternalOperationCanceledException_MapsToCancelled()
	{
		AutomationRegistry registry = new();
		registry.Register( "test.internal_cancel_task", "Internal Cancel Task", "Returns canceled task", null, AutomationHints.ReadOnly,
			( _, _, _ ) => Task.FromCanceled<object?>( new CancellationToken( canceled: true ) ) );
		registry.Register( "test.internal_cancel_throw", "Internal Cancel Throw", "Throws OperationCanceledException", null, AutomationHints.ReadOnly,
			( _, _, _ ) => Task.FromException<object?>( new OperationCanceledException( "internal abort" ) ) );

		AutomationResult r1 = await registry.InvokeAsync( "test.internal_cancel_task", "{}", token: CancellationToken.None );
		Assert.False( r1.Ok );
		Assert.Equal( AutomationErrorCodes.Cancelled, r1.ErrorCode );

		AutomationResult r2 = await registry.InvokeAsync( "test.internal_cancel_throw", "{}", token: CancellationToken.None );
		Assert.False( r2.Ok );
		Assert.Equal( AutomationErrorCodes.Cancelled, r2.ErrorCode );
		Assert.Equal( "internal abort", r2.ErrorMessage );
	}
}
