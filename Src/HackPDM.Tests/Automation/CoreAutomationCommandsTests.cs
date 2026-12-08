using System.Text.Json;
using System.Text.Json.Nodes;

using HackPDM.Core.Automation;
using HackPDM.Tests.Characterization;

namespace HackPDM.Tests.Automation;

[Collection( SharedStateCollection.Name )]
public class CoreAutomationCommandsTests
{
	private sealed class FakeEntryFileService : IEntryFileService
	{
		public TaskCompletionSource Entered { get; } = new( TaskCreationOptions.RunContinuationsAsynchronously );
		public TaskCompletionSource Gate { get; } = new( TaskCreationOptions.RunContinuationsAsynchronously );
		public bool OpenFileCalled { get; private set; }
		public CancellationToken LastToken { get; private set; }

		public string? ResolveLocalDirectory( string? nodePath ) => nodePath ?? "";
		public Task<IReadOnlyList<string>> OpenEntriesAsync( IEnumerable<EntryRow> entries, EntryOpenMode mode, CancellationToken token = default )
		{
			LastToken = token;
			token.ThrowIfCancellationRequested();
			return Task.FromResult<IReadOnlyList<string>>( [] );
		}
		public void OpenContainingFolders( IEnumerable<EntryRow> entries ) { }
		public bool OpenFolder( string path ) => true;
		public bool OpenFile( string path )
		{
			OpenFileCalled = true;
			return true;
		}
		public async Task OpenLatestRemoteAsync( int entryId, CancellationToken token = default )
		{
			LastToken = token;
			token.ThrowIfCancellationRequested();
			Entered.TrySetResult();
			await Gate.Task.WaitAsync( token );
		}
		public List<FileInfo> FindLocalFiles( string directory, IEnumerable<EntryRow> entries ) => [];
		public void DeleteFiles( IEnumerable<FileInfo> files ) { }
		public int? CountFiles( string directory ) => 0;
		public void DeleteDirectory( string directory ) { }
		public Task<HpVersion?> GetVersionAsync( int versionId ) => Task.FromResult<HpVersion?>( null );
		public bool HasConflictingLocalCopy( HpVersion version ) => false;
		public Task<string> DownloadVersionAsync( HpVersion version, bool toTemp ) => Task.FromResult( "" );
		public VersionMovePlan PlanMove( HpVersion version, bool toTemp ) => throw new NotImplementedException();
		public Task ExecuteMoveAsync( HpVersion version, VersionMovePlan plan ) => Task.CompletedTask;
	}

	private sealed class FakeEntryListService : IQueryEntryList
	{
		public Task<EntryListResult> LoadAsync( int? directoryId, string? treePath, bool includeDeleted, bool filterUnknownTypes, CancellationToken token )
			=> Task.FromResult( new EntryListResult( [], 0, 0, 0 ) );
		public Task<EntryRow?> RefreshRowAsync( EntryRow? existing, string localPath, bool filterUnknownTypes, CancellationToken token = default )
		{
			token.ThrowIfCancellationRequested();
			return Task.FromResult<EntryRow?>( new EntryRow { Name = Path.GetFileName( localPath ), FullName = localPath } );
		}
	}

	private static (AutomationRegistry Registry, FakeWorkflowService Workflow, FakeEntryFileService Files) Setup( Action? cancelHook = null )
	{
		FakeWorkflowService wf = new( waitOnGate: true );
		FakeEntryFileService files = new();
		AutomationRegistry registry = new() { IsLoggedIn = static () => true };
		CoreAutomationCommands.Register( registry, new CoreAutomationServices
		{
			Workflow = () => wf,
			EntryFiles = files,
			EntryList = new FakeEntryListService(),
			CancelOperation = cancelHook,
		} );
		return ( registry, wf, files );
	}

	[Theory]
	[InlineData( "pdm.get_latest", """{"entry_ids":[1]}""" )]
	[InlineData( "pdm.checkout", """{"entry_ids":[1]}""" )]
	[InlineData( "pdm.undo_checkout", """{"entry_ids":[1]}""" )]
	[InlineData( "pdm.delete", """{"entry_ids":[1]}""" )]
	[InlineData( "pdm.restore", """{"directory_id":1}""" )]
	[InlineData( "pdm.permanent_delete", """{"entry_ids":[1]}""" )]
	[InlineData( "pdm.is_admin", "{}" )]
	[InlineData( "pdm.plan_version_download", """{"version_id":1}""" )]
	[InlineData( "pdm.download_versions", """{"version_ids":[1]}""" )]
	[InlineData( "pdm.resume_download", "{}" )]
	[InlineData( "entries.directory_entry_ids", """{"directory_id":1}""" )]
	public async Task PdmAndDirectoryCommands_PreCancelledToken_ReturnsCancelledWithoutHanging( string command, string argsJson )
	{
		var (registry, wf, _) = Setup();
		using CancellationTokenSource cts = new();
		cts.Cancel();

		AutomationResult result = await registry.InvokeAsync( command, argsJson, token: cts.Token );
		Assert.False( result.Ok );
		Assert.Equal( AutomationErrorCodes.Cancelled, result.ErrorCode );
		Assert.False( wf.Entered.Task.IsCompleted );
	}

	[Fact]
	public async Task FilesOpen_PreCancelledToken_DoesNotLaunchFile()
	{
		var (registry, _, files) = Setup();
		using CancellationTokenSource cts = new();
		cts.Cancel();

		AutomationResult result = await registry.InvokeAsync( "files.open", """{"path":"C:\\temp\\a.txt"}""", token: cts.Token );
		Assert.False( result.Ok );
		Assert.Equal( AutomationErrorCodes.Cancelled, result.ErrorCode );
		Assert.False( files.OpenFileCalled );
	}

	[Fact]
	public async Task RunOperation_MidOperationCancel_TriggersCancelHook_UnblocksAndEmitsOperationCompleted()
	{
		int cancelHookCount = 0;
		var (registry, wf, _) = Setup( () => Interlocked.Increment( ref cancelHookCount ) );

		using CancellationTokenSource cts = new();
		long seqBefore = registry.Events.LastSequence;
		Task<AutomationResult> call = registry.InvokeAsync( "pdm.get_latest", """{"entry_ids":[42]}""", token: cts.Token );

		await wf.Entered.Task.WaitAsync( TimeSpan.FromSeconds( 5 ) );
		cts.Cancel();

		AutomationResult result = await call.WaitAsync( TimeSpan.FromSeconds( 5 ) );
		Assert.False( result.Ok );
		Assert.Equal( AutomationErrorCodes.Cancelled, result.ErrorCode );
		Assert.Equal( 1, cancelHookCount );

		IReadOnlyList<AutomationEvent> events = registry.Events.Since( seqBefore, 50, "operation." );
		Assert.Contains( events, e => e.Kind == "operation.started" );
		AutomationEvent completed = Assert.Single( events, e => e.Kind == "operation.completed" );
		Assert.True( completed.Payload![ "WasCancelled" ]!.GetValue<bool>() );
	}

	[Fact]
	public async Task RunOperation_InternalOperationCanceled_ReturnsOutcomeCancelledTrue()
	{
		var (registry, wf, _) = Setup();
		wf.ThrowInternalCancel = true;

		AutomationResult result = await registry.InvokeAsync( "pdm.get_latest", """{"entry_ids":[42]}""" );
		Assert.True( result.Ok, result.ErrorMessage );
		Assert.True( result.Value![ "cancelled" ]!.GetValue<bool>() );
	}

	[Fact]
	public async Task PdmCommit_PreCancelledToken_AndSchemaHasNoComment()
	{
		using PwaScope pwa = new( create: true );
		var (registry, _, _) = Setup();

		Assert.True( registry.TryGet( "pdm.commit", out IAutomationCommand commitCmd ) );
		JsonObject props = commitCmd.Info.InputSchema[ "properties" ]!.AsObject();
		Assert.True( props.ContainsKey( "paths" ) );
		Assert.True( props.ContainsKey( "dialogs" ) );
		Assert.False( props.ContainsKey( "comment" ) );

		using CancellationTokenSource cts = new();
		cts.Cancel();
		string args = JsonSerializer.Serialize( new { paths = new[] { pwa.Absolute } } );
		AutomationResult result = await registry.InvokeAsync( "pdm.commit", args, token: cts.Token );
		Assert.False( result.Ok );
		Assert.Equal( AutomationErrorCodes.Cancelled, result.ErrorCode );
	}

	[Theory]
	[InlineData( "odoo.create", """{"model":"hp.entry","values":[1,2]}""" )]
	[InlineData( "odoo.write", """{"model":"hp.entry","ids":[1],"values":"nope"}""" )]
	[InlineData( "search.entries", """{"properties":[{"property_id":"not-int","value":"x"}]}""" )]
	[InlineData( "search.entries", """{"properties":[{"property_id":1,"operator":"BogusOp","value":"x"}]}""" )]
	[InlineData( "entries.upload_preview", """{"version_id":1,"base64":"***not-base64***"}""" )]
	public async Task InputValidation_MalformedArguments_ReturnInvalidArguments( string command, string argsJson )
	{
		var (registry, _, _) = Setup();
		AutomationResult result = await registry.InvokeAsync( command, argsJson );
		Assert.Equal( AutomationErrorCodes.InvalidArguments, result.ErrorCode );
	}

	[Fact]
	public async Task InputValidation_MissingUploadFileAndZeroLineTail_ReturnExpectedResults()
	{
		var (registry, _, _) = Setup();

		string missingFile = Path.Combine( Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.png" );
		string uploadArgs = JsonSerializer.Serialize( new { version_id = 1, file = missingFile } );
		AutomationResult missingUpload = await registry.InvokeAsync( "entries.upload_preview", uploadArgs );
		Assert.Equal( AutomationErrorCodes.NotFound, missingUpload.ErrorCode );

		AutomationResult tailZeroLines = await registry.InvokeAsync( "logs.tail", """{"lines":0}""" );
		Assert.True( tailZeroLines.Ok, tailZeroLines.ErrorMessage );
	}

	[Fact]
	public async Task Bridge_PdmTimeout_TriggersCancelHookAndMapsToTimeout()
	{
		int cancelCount = 0;
		var (registry, wf, _) = Setup( () => Interlocked.Increment( ref cancelCount ) );
		await using BridgeSession session = await AutomationPipeClient.StartSessionAsync( registry, "pdm-timeout" );

		JsonObject reply = await session.Client.RequestAsync( "commands.invoke", new JsonObject
		{
			[ "name" ] = "pdm.get_latest",
			[ "arguments" ] = new JsonObject { [ "entry_ids" ] = new JsonArray( 1 ) },
			[ "timeoutMs" ] = 150,
		} );

		JsonObject res = reply[ "result" ]!.AsObject();
		Assert.False( res[ "ok" ]!.GetValue<bool>() );
		Assert.Equal( AutomationErrorCodes.Timeout, res[ "error" ]![ "code" ]!.GetValue<string>() );
		Assert.True( wf.Entered.Task.IsCompleted );
		Assert.Equal( 1, cancelCount );
	}

	[Fact]
	public async Task ConfigGet_OmitsOdooAreaFactor_AndReadCommandsObserveMidFlightCancellation()
	{
		var (registry, _, files) = Setup();

		AutomationResult cfg = await registry.InvokeAsync( "config.get", "{}" );
		Assert.True( cfg.Ok, cfg.ErrorMessage );
		JsonObject odoo = cfg.Value![ "odoo" ]!.AsObject();
		Assert.False( odoo.ContainsKey( "OdooAreaFactor" ) );
		Assert.False( odoo.ContainsKey( "OdooSwKey" ) );

		using CancellationTokenSource openCts = new();
		Task<AutomationResult> openTask = registry.InvokeAsync( "files.open", """{"entry_id":7}""", token: openCts.Token );
		await files.Entered.Task.WaitAsync( TimeSpan.FromSeconds( 5 ) );
		Assert.True( files.LastToken.CanBeCanceled );
		openCts.Cancel();
		AutomationResult openRes = await openTask.WaitAsync( TimeSpan.FromSeconds( 5 ) );
		Assert.False( openRes.Ok );
		Assert.Equal( AutomationErrorCodes.Cancelled, openRes.ErrorCode );

		(string Cmd, string Args)[] readCalls =
		[
			( "pdm.is_admin", "{}" ),
			( "pdm.plan_version_download", """{"version_id":11}""" ),
			( "entries.directory_entry_ids", """{"directory_id":3}""" ),
		];
		foreach( var (cmd, args) in readCalls )
		{
			var (reg2, wf2, _) = Setup();
			using CancellationTokenSource cts2 = new();
			Task<AutomationResult> call = reg2.InvokeAsync( cmd, args, token: cts2.Token );
			await wf2.Entered.Task.WaitAsync( TimeSpan.FromSeconds( 5 ) );
			cts2.Cancel();
			AutomationResult r = await call.WaitAsync( TimeSpan.FromSeconds( 5 ) );
			Assert.False( r.Ok );
			Assert.Equal( AutomationErrorCodes.Cancelled, r.ErrorCode );
		}
	}
}
