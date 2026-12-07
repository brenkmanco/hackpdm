using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

using HackPDM.Core.Automation;
using HackPDM.Tests.Characterization;

namespace HackPDM.Tests.Automation;

[Collection( SharedStateCollection.Name )]
public class CoreAutomationCommandsTests
{
	private sealed class FakeWorkflowService : IPdmWorkflowService
	{
		public event Action? ResumableDownloadChanged { add { } remove { } }
		public bool HasActiveCommit => false;
		public bool ThrowInternalCancel { get; set; }
		public TaskCompletionSource Entered { get; } = new( TaskCreationOptions.RunContinuationsAsynchronously );
		public TaskCompletionSource Gate { get; } = new( TaskCreationOptions.RunContinuationsAsynchronously );

		private async Task WaitOrCancelAsync( CancellationToken token = default )
		{
			token.ThrowIfCancellationRequested();
			Entered.TrySetResult();
			if( ThrowInternalCancel )
				throw new OperationCanceledException( "user clicked cancel" );
			await Gate.Task.WaitAsync( token );
		}

		public Task<IReadOnlyList<int>> GetDirectoryEntryIdsAsync( int directoryId, bool withSubdirectories, bool withDeleted = false )
			=> GetDirectoryEntryIdsAsync( directoryId, withSubdirectories, withDeleted, CancellationToken.None );

		public async Task<IReadOnlyList<int>> GetDirectoryEntryIdsAsync( int directoryId, bool withSubdirectories, bool withDeleted, CancellationToken token )
		{
			await WaitOrCancelAsync( token );
			return [ 1, 2 ];
		}

		public Task GetLatestAsync( IReadOnlyList<int> entryIds ) => WaitOrCancelAsync();
		public Task GetLatestAsync( IReadOnlyList<int> entryIds, CancellationToken token ) => WaitOrCancelAsync( token );
		public Task CheckoutAsync( IReadOnlyList<int> entryIds ) => WaitOrCancelAsync();
		public Task CheckoutAsync( IReadOnlyList<int> entryIds, CancellationToken token ) => WaitOrCancelAsync( token );
		public Task CheckoutAsync( IReadOnlyList<int> entryIds, bool includeDependencies, CancellationToken token = default ) => WaitOrCancelAsync( token );
		public Task CheckoutLatestAsync( IReadOnlyList<int> entryIds ) => WaitOrCancelAsync();
		public Task CheckoutLatestAsync( IReadOnlyList<int> entryIds, CancellationToken token ) => WaitOrCancelAsync( token );
		public Task CheckoutLatestAsync( IReadOnlyList<int> entryIds, bool includeDependencies, CancellationToken token = default ) => WaitOrCancelAsync( token );
		public Task UnCheckoutAsync( IReadOnlyList<int> entryIds ) => WaitOrCancelAsync();
		public Task UnCheckoutAsync( IReadOnlyList<int> entryIds, CancellationToken token ) => WaitOrCancelAsync( token );
		public Task UnCheckoutAsync( IReadOnlyList<int> entryIds, bool includeDependencies, bool revertLocalChanges = false, CancellationToken token = default ) => WaitOrCancelAsync( token );
		public async Task<CheckoutPlan> PlanCheckoutAsync( IReadOnlyList<int> entryIds, bool checkout, bool includeDependencies = false, CancellationToken token = default )
		{
			await WaitOrCancelAsync( token );
			return new CheckoutPlan( entryIds, [], [] );
		}
		public Task CommitAsync( IEnumerable<HackFile> hackFiles ) => WaitOrCancelAsync();
		public Task CommitAsync( IEnumerable<HackFile> hackFiles, CancellationToken token ) => WaitOrCancelAsync( token );
		public Task<HashSet<HackFile>> CollectCommitFilesAsync( IEnumerable<EntryRow> entries, CancellationToken token = default )
		{
			token.ThrowIfCancellationRequested();
			return Task.FromResult<HashSet<HackFile>>( [ new HackFile { FullPath = "C:\\fake\\part.sldprt", Name = "part.sldprt" } ] );
		}
		public Task<List<HackFile>> CollectFolderCommitFilesAsync( string folderPath, CancellationToken token = default )
		{
			token.ThrowIfCancellationRequested();
			return Task.FromResult<List<HackFile>>( [ new HackFile { FullPath = Path.Combine( folderPath, "part.sldprt" ), Name = "part.sldprt" } ] );
		}
		public Task LogicalDeleteAsync( IReadOnlyList<int> entryIds ) => WaitOrCancelAsync();
		public Task LogicalDeleteAsync( IReadOnlyList<int> entryIds, CancellationToken token ) => WaitOrCancelAsync( token );
		public Task RestoreDeletedInDirectoryAsync( int directoryId, bool withSubdirectories = false ) => WaitOrCancelAsync();
		public Task RestoreDeletedInDirectoryAsync( int directoryId, bool withSubdirectories, CancellationToken token ) => WaitOrCancelAsync( token );
		public Task<bool> IsCurrentUserPdmAdminAsync() => IsCurrentUserPdmAdminAsync( CancellationToken.None );
		public async Task<bool> IsCurrentUserPdmAdminAsync( CancellationToken token ) { await WaitOrCancelAsync( token ); return true; }
		public Task<bool> PermanentDeleteAsync( IReadOnlyList<int> entryIds ) => PermanentDeleteAsync( entryIds, CancellationToken.None );
		public async Task<bool> PermanentDeleteAsync( IReadOnlyList<int> entryIds, CancellationToken token ) { await WaitOrCancelAsync( token ); return true; }
		public Task<VersionDownloadPlan?> PlanVersionDownloadAsync( int versionId ) => PlanVersionDownloadAsync( versionId, CancellationToken.None );
		public async Task<VersionDownloadPlan?> PlanVersionDownloadAsync( int versionId, CancellationToken token ) { await WaitOrCancelAsync( token ); return null; }
		public Task<IReadOnlyList<int>> DownloadVersionsAsync( IReadOnlyList<int> versionIds ) => DownloadVersionsAsync( versionIds, CancellationToken.None );
		public async Task<IReadOnlyList<int>> DownloadVersionsAsync( IReadOnlyList<int> versionIds, CancellationToken token ) { await WaitOrCancelAsync( token ); return versionIds; }
		public DownloadResumeState? GetResumableDownload() => null;
		public Task<bool> ResumeDownloadAsync() => ResumeDownloadAsync( CancellationToken.None );
		public async Task<bool> ResumeDownloadAsync( CancellationToken token ) { await WaitOrCancelAsync( token ); return true; }
		public void ClearResumableDownload() { }
		public bool PrepareForShutdown() => true;
		public Task WaitActiveCommitCleanupAsync( TimeSpan timeout ) => Task.CompletedTask;
	}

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
		public bool OpenFile( string path ) { OpenFileCalled = true; return true; }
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

	private sealed class FakeEntryListService : IEntryListService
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
		FakeWorkflowService wf = new();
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
		AutomationResult result = await registry.InvokeAsync( "pdm.commit", JsonSerializer.Serialize( new { paths = new[] { pwa.Absolute } } ), token: cts.Token );
		Assert.False( result.Ok );
		Assert.Equal( AutomationErrorCodes.Cancelled, result.ErrorCode );
	}

	[Fact]
	public async Task InputValidation_MalformedArguments_ReturnExpectedAutomationErrorCodes()
	{
		var (registry, _, _) = Setup();

		AutomationResult badCreate = await registry.InvokeAsync( "odoo.create", """{"model":"hp.entry","values":[1,2]}""" );
		Assert.Equal( AutomationErrorCodes.InvalidArguments, badCreate.ErrorCode );

		AutomationResult badWrite = await registry.InvokeAsync( "odoo.write", """{"model":"hp.entry","ids":[1],"values":"nope"}""" );
		Assert.Equal( AutomationErrorCodes.InvalidArguments, badWrite.ErrorCode );

		AutomationResult badSearch = await registry.InvokeAsync( "search.entries", """{"properties":[{"property_id":"not-int","value":"x"}]}""" );
		Assert.Equal( AutomationErrorCodes.InvalidArguments, badSearch.ErrorCode );

		AutomationResult badSearchOp = await registry.InvokeAsync( "search.entries", """{"properties":[{"property_id":1,"operator":"BogusOp","value":"x"}]}""" );
		Assert.Equal( AutomationErrorCodes.InvalidArguments, badSearchOp.ErrorCode );

		AutomationResult badBase64 = await registry.InvokeAsync( "entries.upload_preview", """{"version_id":1,"base64":"***not-base64***"}""" );
		Assert.Equal( AutomationErrorCodes.InvalidArguments, badBase64.ErrorCode );

		string missingFile = Path.Combine( Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.png" );
		AutomationResult missingUpload = await registry.InvokeAsync( "entries.upload_preview", System.Text.Json.JsonSerializer.Serialize( new { version_id = 1, file = missingFile } ) );
		Assert.Equal( AutomationErrorCodes.NotFound, missingUpload.ErrorCode );

		AutomationResult tailZeroLines = await registry.InvokeAsync( "logs.tail", """{"lines":0}""" );
		Assert.True( tailZeroLines.Ok, tailZeroLines.ErrorMessage );
	}

	[Fact]
	public async Task Bridge_PdmTimeout_TriggersCancelHookAndMapsToTimeout()
	{
		int cancelCount = 0;
		var (registry, wf, _) = Setup( () => Interlocked.Increment( ref cancelCount ) );
		AutomationOptions options = new()
		{
			BridgeEnabled = true,
			PipeName = $"hackpdm-pdm-timeout-{Guid.NewGuid():N}"[ ..40 ],
			Token = AutomationOptions.NewToken(),
		};
		await using AutomationBridgeServer server = new( registry, options );
		server.Start();

		using NamedPipeClientStream pipe = new( ".", options.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly );
		await pipe.ConnectAsync( 5000 );
		using StreamReader reader = new( pipe, Encoding.UTF8, false, 4096, leaveOpen: true );

		async Task<JsonObject> RequestAsync( int id, string method, JsonObject @params )
		{
			JsonObject req = new() { [ "jsonrpc" ] = "2.0", [ "id" ] = id, [ "method" ] = method, [ "params" ] = @params };
			byte[] bytes = Encoding.UTF8.GetBytes( req.ToJsonString() + "\n" );
			await pipe.WriteAsync( bytes );
			await pipe.FlushAsync();
			while( true )
			{
				string? line = await reader.ReadLineAsync().WaitAsync( TimeSpan.FromSeconds( 10 ) );
				JsonObject msg = (JsonObject)JsonNode.Parse( line! )!;
				if( msg[ "id" ] is JsonValue v && v.TryGetValue( out int msgId ) && msgId == id )
					return msg;
			}
		}

		await RequestAsync( 1, "initialize", new JsonObject { [ "token" ] = options.Token } );
		JsonObject reply = await RequestAsync( 2, "commands.invoke", new JsonObject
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
		var (registry, wf, files) = Setup();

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

		foreach( var (cmd, args) in new[]
		{
			( "pdm.is_admin", "{}" ),
			( "pdm.plan_version_download", """{"version_id":11}""" ),
			( "entries.directory_entry_ids", """{"directory_id":3}""" ),
		} )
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
