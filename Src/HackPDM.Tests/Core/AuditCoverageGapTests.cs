using System.Buffers.Binary;
using System.IO.Compression;
using System.IO.Hashing;
using System.Net;
using System.Security.Cryptography;

using HackPDM.Core.Automation;
using HackPDM.Core.Ops;
using HackPDM.Tests.Operations;

namespace HackPDM.Tests.Core;

/// <summary>Offline unit tests covering OpRunner lifecycle, PngEncoder, and ClientUpdate HTTP paths.</summary>
public sealed class AuditCoverageGapTests
{
	[Fact]
	public async Task OpRunner_UserCancellation_InvokesRollbackOnCancelledFinallyAndComplete()
	{
		RecordingReporter reporter = new();
		List<string> events = [];
		Exception? rollbackTrigger = new InvalidOperationException( "sentinel" );
		DelegateOp op = new(
			onPrep: () => events.Add( "prep" ),
			onExecute: async ctx =>
			{
				events.Add( "execute" );
				reporter.Cancel();
				ctx.Token.ThrowIfCancellationRequested();
				await Task.CompletedTask;
			},
			onRollback: () =>
			{
				events.Add( "rollback" );
				return Task.CompletedTask;
			} );

		OpRunResult<int> result = await OpRunner.RunAsync(
			op,
			request: 7,
			new OpContext( reporter ),
			new OpRunOptions(
				OperationName: "CancelTest",
				OnRollback: ex =>
				{
					rollbackTrigger = ex;
					events.Add( "onRollback" );
				},
				OnCancelledAsync: _ =>
				{
					events.Add( "onCancelled" );
					return Task.CompletedTask;
				},
				FinallyAction: () => events.Add( "finally" ) ) );

		Assert.False( result.Completed );
		Assert.Equal( 0, result.Value );
		Assert.Equal( [ "prep", "execute", "rollback", "onRollback", "onCancelled", "finally" ], events );
		Assert.Null( rollbackTrigger );
		Assert.Equal( 1, reporter.CompletedCount );
	}

	[Fact]
	public async Task OpRunner_ExternalCancellation_InvokesOnCancelledAndPropagatesOperationCanceledException()
	{
		RecordingReporter reporter = new();
		bool rollbackCalled = false;
		bool onCancelledCalled = false;
		bool finallyCalled = false;
		using CancellationTokenSource externalCts = new();
		DelegateOp op = new(
			onExecute: async ctx =>
			{
				externalCts.Cancel();
				await Task.Delay( TestKit.Timeout, ctx.Token );
			},
			onRollback: () =>
			{
				rollbackCalled = true;
				return Task.CompletedTask;
			} );

		await Assert.ThrowsAnyAsync<OperationCanceledException>( () => OpRunner.RunAsync(
			op,
			request: 1,
			new OpContext( reporter ),
			new OpRunOptions(
				OperationName: "ExternalCancelTest",
				OnCancelledAsync: _ =>
				{
					onCancelledCalled = true;
					return Task.CompletedTask;
				},
				FinallyAction: () => finallyCalled = true ),
			externalCts.Token ) );

		Assert.True( rollbackCalled );
		Assert.True( onCancelledCalled );
		Assert.True( finallyCalled );
		Assert.Equal( 1, reporter.CompletedCount );
	}

	[Fact]
	public async Task OpRunner_ThrowingRollback_PreservesPrimaryExceptionAndRunsCleanup()
	{
		RecordingReporter reporter = new();
		Exception? observedRollbackTrigger = null;
		bool finallyCalled = false;
		DelegateOp op = new(
			onExecute: _ => throw new InvalidOperationException( "primary-op-failure" ),
			onRollback: () => throw new IOException( "rollback-secondary-failure" ) );

		InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>( () => OpRunner.RunAsync(
			op,
			request: 1,
			new OpContext( reporter ),
			new OpRunOptions(
				OperationName: "RollbackFailureTest",
				OnRollback: err => observedRollbackTrigger = err,
				FinallyAction: () => finallyCalled = true ) ) );

		Assert.Equal( "primary-op-failure", ex.Message );
		Assert.Same( ex, observedRollbackTrigger );
		Assert.True( finallyCalled );
		Assert.Equal( 1, reporter.CompletedCount );
	}

	[Fact]
	public async Task OpRunner_LockContention_ThrowsBusyWithoutRunningOpOrReporter()
	{
		PdmOperationLock opLock = new();
		RecordingReporter reporter = new();
		bool prepCalled = false;
		DelegateOp op = new(
			onPrep: () => prepCalled = true,
			onExecute: _ => Task.CompletedTask );

		await using( await TestKit.HoldLockAsync( opLock, "Commit" ) ) {
			PdmOperationInProgressException ex = await Assert.ThrowsAsync<PdmOperationInProgressException>(
				() => OpRunner.RunAsync(
					op,
					request: 1,
					new OpContext( reporter, operationLock: opLock ),
					new OpRunOptions( OperationName: "Get Latest" ) ) );

			Assert.Equal( "Commit", ex.ActiveOperation );
			Assert.Equal( "Get Latest", ex.AttemptedOperation );
		}

		Assert.False( prepCalled );
		Assert.Equal( 0, reporter.BeginCount );
		Assert.Equal( 0, reporter.CompletedCount );
		Assert.False( opLock.IsLocked );
	}

	[Fact]
	public async Task OpRunner_SuspendWatcher_DisposesSuspendLeaseOnError()
	{
		RecordingReporter reporter = new();
		TrackingFileWatcher watcher = new();
		bool suspendedDuringExecute = false;
		DelegateOp op = new(
			onExecute: _ =>
			{
				suspendedDuringExecute = watcher.ActiveSuspensions == 1;
				throw new InvalidOperationException( "op-boom" );
			} );

		await Assert.ThrowsAsync<InvalidOperationException>( () => OpRunner.RunAsync(
			op,
			request: 1,
			new OpContext( reporter, localFiles: watcher ),
			new OpRunOptions( OperationName: "WatcherSuspendTest", SuspendWatcher: true ) ) );

		Assert.True( suspendedDuringExecute );
		Assert.Equal( 1, watcher.TotalSuspensions );
		Assert.Equal( 0, watcher.ActiveSuspensions );
	}

	[Fact]
	public void PngEncoder_FromBgra_EncodesValidRgbaPngWithCrcAndUnpremultiplication()
	{
		// 2x2 premultiplied BGRA:
		// (0,0) opaque red:      B=0,   G=0,   R=255, A=255 -> RGBA(255, 0, 0, 255)
		// (1,0) transparent:     B=10,  G=20,  R=30,  A=0   -> RGBA(30, 20, 10, 0)
		// (0,1) half green:      B=0,   G=64,  R=0,   A=128 -> RGBA(0, 127, 0, 128) (64*255/128 = 127)
		// (1,1) clamped blue:    B=200, G=0,   R=0,   A=100 -> RGBA(0, 0, 255, 100) (200*255/100 clamped to 255)
		byte[] bgra =
		[
			0, 0, 255, 255,
			10, 20, 30, 0,
			0, 64, 0, 128,
			200, 0, 0, 100,
		];

		byte[] png = PngEncoder.FromBgra( bgra, width: 2, height: 2 );

		Assert.True( png.AsSpan( 0, 8 ).SequenceEqual( TestKit.PngHeader ) );

		int pos = 8;
		List<(string Type, byte[] Data)> chunks = [];
		while( pos < png.Length ) {
			int length = checked( (int)BinaryPrimitives.ReadUInt32BigEndian( png.AsSpan( pos, 4 ) ) );
			string type = Encoding.ASCII.GetString( png, pos + 4, 4 );
			byte[] data = png.AsSpan( pos + 8, length ).ToArray();
			uint expectedCrc = BinaryPrimitives.ReadUInt32BigEndian( png.AsSpan( pos + 8 + length, 4 ) );

			Crc32 crc = new();
			crc.Append( png.AsSpan( pos + 4, 4 + length ) );
			Assert.Equal( crc.GetCurrentHashAsUInt32(), expectedCrc );

			chunks.Add( ( type, data ) );
			pos += 12 + length;
		}

		Assert.Equal( [ "IHDR", "IDAT", "IEND" ], chunks.Select( static c => c.Type ).ToArray() );

		byte[] ihdr = chunks[ 0 ].Data;
		Assert.Equal( 13, ihdr.Length );
		Assert.Equal( 2u, BinaryPrimitives.ReadUInt32BigEndian( ihdr.AsSpan( 0, 4 ) ) );
		Assert.Equal( 2u, BinaryPrimitives.ReadUInt32BigEndian( ihdr.AsSpan( 4, 4 ) ) );
		Assert.Equal( 8, ihdr[ 8 ] );
		Assert.Equal( 6, ihdr[ 9 ] );
		Assert.Empty( chunks[ 2 ].Data );

		using MemoryStream compressed = new( chunks[ 1 ].Data );
		using ZLibStream zlib = new( compressed, CompressionMode.Decompress );
		using MemoryStream decoded = new();
		zlib.CopyTo( decoded );
		byte[] expectedScanlines =
		[
			0, 255, 0, 0, 255, 30, 20, 10, 0,
			0, 0, 127, 0, 128, 0, 0, 255, 100,
		];
		Assert.Equal( expectedScanlines, decoded.ToArray() );
	}

	[Fact]
	public void PngEncoder_FromBgra_RejectsNullDimensionsAndShortBuffers()
	{
		Assert.Throws<ArgumentNullException>( () => PngEncoder.FromBgra( (byte[])null!, 1, 1 ) );
		Assert.Throws<ArgumentOutOfRangeException>( () => PngEncoder.FromBgra( new byte[ 4 ], 0, 1 ) );
		Assert.Throws<ArgumentOutOfRangeException>( () => PngEncoder.FromBgra( new byte[ 4 ], 1, -1 ) );
		Assert.Throws<ArgumentException>( () => PngEncoder.FromBgra( new byte[ 12 ], 2, 2 ) );
	}

	[Fact]
	public async Task ClientUpdate_DownloadInstallerAsync_HandlesHttpErrorRedirectAndCancellation()
	{
		using TempDir dir = new( "client-update-http" );
		string fileName = OperatingSystem.IsWindows() ? "HackPDM-setup.exe" : "HackPDM-setup.tar.gz";
		byte[] payload = RandomNumberGenerator.GetBytes( 16_384 );
		string expectedSha = Convert.ToHexStringLower( SHA256.HashData( payload ) );

		// 1) HTTPS 404 returns failure and leaves no .download artifact.
		using( StubHttpMessageHandler handler404 = new( _ => new HttpResponseMessage( HttpStatusCode.NotFound ) ) ) {
			string target404 = dir.Combine( "err404" );
			Result<string> res404 = await ClientUpdate.DownloadInstallerWithHandlerAsync(
				$"https://example.com/{fileName}", expectedSha, handler404, target404 );

			Assert.False( res404.Ok );
			Assert.Contains( "404", res404.Error, StringComparison.Ordinal );
			Assert.Equal( 1, handler404.RequestCount );
			Assert.False( Directory.Exists( target404 ) );
		}

		// 2) HTTPS 302 redirect to a safe HTTPS URL succeeds and verifies SHA-256.
		using( StubHttpMessageHandler redirectHandler = new( req => {
			if( req.RequestUri?.AbsolutePath == $"/redirect/{fileName}" ) {
				HttpResponseMessage redirect = new( HttpStatusCode.Found );
				redirect.Headers.Location = new Uri( $"https://cdn.example.com/actual/{fileName}" );
				return redirect;
			}
			return new HttpResponseMessage( HttpStatusCode.OK ) {
				Content = new ByteArrayContent( payload ),
			};
		} ) ) {
			string targetRedirect = dir.Combine( "redir-ok" );
			Result<string> resRedirect = await ClientUpdate.DownloadInstallerWithHandlerAsync(
				$"https://example.com/redirect/{fileName}", expectedSha, redirectHandler, targetRedirect );

			Assert.True( resRedirect.Ok, resRedirect.Error );
			Assert.Equal( 2, redirectHandler.RequestCount );
			Assert.Equal( payload, File.ReadAllBytes( resRedirect.Value! ) );
		}

		// 3) Mid-stream cancellation propagates OperationCanceledException and deletes partial .download file.
		using ManualResetEventSlim sentFirstChunk = new( false );
		using( StubHttpMessageHandler slowHandler = new( _ => new HttpResponseMessage( HttpStatusCode.OK ) {
			Content = new MidStreamCancelContent( payload, 1024, sentFirstChunk ),
		} ) ) {
			string targetCancel = dir.Combine( "cancel-mid" );
			using CancellationTokenSource cancelDownload = new();
			Task<Result<string>> dlTask = ClientUpdate.DownloadInstallerWithHandlerAsync(
				$"https://example.com/{fileName}", expectedSha, slowHandler, targetCancel, token: cancelDownload.Token );

			Assert.True( sentFirstChunk.Wait( TestKit.Timeout ) );
			cancelDownload.Cancel();
			await Assert.ThrowsAnyAsync<OperationCanceledException>( () => dlTask.Wait5s() );
			Assert.Empty( Directory.EnumerateFileSystemEntries( targetCancel ) );
		}
	}

	private sealed class StubHttpMessageHandler( Func<HttpRequestMessage, HttpResponseMessage> respond ) : HttpMessageHandler
	{
		private int _requestCount;
		public int RequestCount => Volatile.Read( ref _requestCount );

		protected override Task<HttpResponseMessage> SendAsync( HttpRequestMessage request, CancellationToken cancellationToken )
		{
			Interlocked.Increment( ref _requestCount );
			cancellationToken.ThrowIfCancellationRequested();
			return Task.FromResult( respond( request ) );
		}
	}

	private sealed class MidStreamCancelContent( byte[] payload, int firstChunkLength, ManualResetEventSlim sentFirstChunk ) : HttpContent
	{
		protected override Task SerializeToStreamAsync( Stream stream, TransportContext? context )
			=> stream.WriteAsync( payload ).AsTask();

		protected override bool TryComputeLength( out long length )
		{
			length = payload.Length;
			return true;
		}

		protected override Task<Stream> CreateContentReadStreamAsync( CancellationToken cancellationToken )
			=> Task.FromResult<Stream>( new MidStreamCancelStream( payload, firstChunkLength, sentFirstChunk ) );
	}

	private sealed class MidStreamCancelStream( byte[] payload, int firstChunkLength, ManualResetEventSlim sentFirstChunk ) : Stream
	{
		private bool _sentFirst;

		public override bool CanRead => true;
		public override bool CanSeek => false;
		public override bool CanWrite => false;
		public override long Length => payload.Length;
		public override long Position {
			get => _sentFirst ? firstChunkLength : 0;
			set => throw new NotSupportedException();
		}

		public override async ValueTask<int> ReadAsync( Memory<byte> buffer, CancellationToken cancellationToken = default )
		{
			if( !_sentFirst ) {
				_sentFirst = true;
				int count = Math.Min( firstChunkLength, buffer.Length );
				payload.AsMemory( 0, count ).CopyTo( buffer );
				sentFirstChunk.Set();
				return count;
			}
			await Task.Delay( Timeout.Infinite, cancellationToken ).ConfigureAwait( false );
			return 0;
		}

		public override void Flush() { }
		public override int Read( byte[] buffer, int offset, int count ) => throw new NotSupportedException();
		public override long Seek( long offset, SeekOrigin origin ) => throw new NotSupportedException();
		public override void SetLength( long value ) => throw new NotSupportedException();
		public override void Write( byte[] buffer, int offset, int count ) => throw new NotSupportedException();
	}

	[Fact]
	public async Task ClientUpdate_CheckGitHubLatestReleaseAsync_HonorsCanceledTokenOffline()
	{
		await Assert.ThrowsAnyAsync<OperationCanceledException>(
			() => ClientUpdate.CheckGitHubLatestReleaseAsync( token: TestKit.Canceled ) );
	}

	private sealed class DelegateOp(
		Action? onPrep = null,
		Func<OpContext, Task>? onExecute = null,
		Func<Task>? onRollback = null ) : IOp<int, int, int, int>
	{
		public ValueTask<int> PrepAsync( int request, OpContext context )
		{
			onPrep?.Invoke();
			return ValueTask.FromResult( request );
		}

		public async Task<int> ExecuteAsync( int plan, OpContext context )
		{
			if( onExecute is not null ) {
				await onExecute( context ).ConfigureAwait( false );
			}
			return plan;
		}

		public ValueTask<int> FinishAsync( int outcome, OpContext context ) => ValueTask.FromResult( outcome );

		public Task RollbackAsync( int plan, OpContext context )
			=> onRollback is not null ? onRollback() : Task.CompletedTask;
	}

	private sealed class TrackingFileWatcher : ILocalFileWatcher
	{
		private int _active;
		private int _total;

		public event Action<IReadOnlyList<LocalFileChange>>? Changed { add { } remove { } }
		public event Action? Overflowed { add { } remove { } }

		public int ActiveSuspensions => Volatile.Read( ref this._active );
		public int TotalSuspensions => Volatile.Read( ref this._total );

		public void Watch( string? folder ) { }

		public IDisposable Suspend()
		{
			Interlocked.Increment( ref this._total );
			Interlocked.Increment( ref this._active );
			return new DisposeAction( () => Interlocked.Decrement( ref this._active ) );
		}
	}
}

/// <summary>Shared-state offline unit tests covering OdooRpc mutation non-retry and CoreAutomationCommands.Vault.</summary>
[Collection( SharedStateCollection.Name )]
public sealed class AuditSharedStateCoverageGapTests
{
	[Theory]
	[InlineData( 502, "Bad Gateway", false )]
	[InlineData( 503, "Service Unavailable", false )]
	[InlineData( 504, "Gateway Timeout", false )]
	[InlineData( 200, "OK", true )]
	public async Task OdooRpc_MutatingMethods_NeverRetryOn5xxOrTruncatedResponses(
		int statusCode, string statusText, bool truncateBody )
	{
		int attempts = 0;
		await using OdooTestHost host = new( (RpcCall _) =>
		{
			Interlocked.Increment( ref attempts );
			return new MockHttpResponse( statusCode, statusText, """{"jsonrpc":"2.0","id":null,"result":true}""", TruncateBody: truncateBody );
		} );

		Result<int> createRes = await OdooRpc.CreateAsync( HpEntry.ModelName, new Dictionary<string, object?> { [ "name" ] = "a.txt" } );
		Assert.False( createRes.Ok );
		Assert.Equal( 1, Volatile.Read( ref attempts ) );

		Interlocked.Exchange( ref attempts, 0 );
		Result<bool> writeRes = await OdooRpc.WriteAsync( HpEntry.ModelName, [ 1 ], new Dictionary<string, object?> { [ "name" ] = "b.txt" } );
		Assert.False( writeRes.Ok );
		Assert.Equal( 1, Volatile.Read( ref attempts ) );

		Interlocked.Exchange( ref attempts, 0 );
		Result<bool> unlinkRes = await OdooRpc.UnlinkAsync( HpEntry.ModelName, [ 1 ] );
		Assert.False( unlinkRes.Ok );
		Assert.Equal( 1, Volatile.Read( ref attempts ) );

		Interlocked.Exchange( ref attempts, 0 );
		Result<bool> permDeleteRes = await OdooRpc.ExecuteAsync<bool>( HpEntry.ModelName, "permanent_delete", [ new[] { 1 } ] );
		Assert.False( permDeleteRes.Ok );
		Assert.Equal( 1, Volatile.Read( ref attempts ) );
	}

	[Fact]
	public async Task OdooRpc_IdempotentSearch_RetriesOnTransient502AndSucceeds()
	{
		int attempts = 0;
		await using OdooTestHost host = new( (RpcCall _) =>
		{
			int attempt = Interlocked.Increment( ref attempts );
			return attempt == 1
				? new MockHttpResponse( 502, "Bad Gateway", "" )
				: new MockHttpResponse( 200, "OK", JsonRpc.SerializeJsonRpcResult( new[] { 10, 20 } ) );
		} );

		Result<IReadOnlyList<int>> searchRes = await OdooRpc.SearchAsync( HpEntry.ModelName, OdooDomain.All );
		Assert.True( searchRes.Ok, searchRes.Error );
		Assert.Equal( [ 10, 20 ], searchRes.Value );
		Assert.Equal( 2, Volatile.Read( ref attempts ) );
	}

	[Fact]
	public async Task CoreAutomationCommands_Vault_SessionDirsSearchGraphFilesAndPaths_WorkOffline()
	{
		await using OdooTestHost host = OdooMock.Create()
			.On( HpDirectory.ModelName, "get_children_directories_by_id", new
			{
				id = 1,
				name = "root",
				child_directories = new object[]
				{
					new { id = 2, name = "Parts", child_directories = Array.Empty<object>() },
				},
			} )
			.OnRows( HpDirectory.ModelName, "search_read",
				new { id = 2, name = "Parts", complete_name = "root / Parts", parent_id = OdooRows.M2O( 1, "root" ) } )
			.On( HpEntry.ModelName, "get_entries", new[]
			{
				OdooRows.GetEntriesItem( 10, "sldprt", @"root\Parts\bolt.sldprt", 128, 101, new string( 'a', 40 ) ),
			} )
			.OnRows( HpEntry.ModelName, "search_read",
				OdooRows.Entry( 10, "bolt.sldprt", latestVersionId: 101, wcn: @"root\Parts\bolt.sldprt", dirCompleteName: "root / Parts" ) )
			.On( HpEntry.ModelName, "dependency_graph", new
			{
				roots = new[] { 10 },
				truncated = false,
				nodes = new object[]
				{
					new { id = 10, name = "bolt.sldprt", ext = "sldprt", size = 128L, version_id = 101L, path = @"root\Parts\bolt.sldprt" },
					new { id = 11, name = "nut.sldprt", ext = "sldprt", size = 64L, version_id = 102L, path = @"root\Parts\nut.sldprt" },
				},
				edges = new object[] { new[] { 10, 11 } },
			} )
			.Default( Array.Empty<object>() )
			.Host()
			.WithRootDir()
			.WithLookups( new OdooLookupCache
			{
				HpDirectoryRoot = new HpDirectory { id = 1, name = "root", IsRecord = true },
				MyNode = new HpNode { id = 5, name = "workstation" },
				HpProperties = [ new HpProperty { id = 7, name = "Material", prop_type = "text" } ],
				IdToProp = new Dictionary<int, HpProperty> { [ 7 ] = new HpProperty { id = 7, name = "Material", prop_type = "text" } },
				ExtToProp = new Dictionary<string, HpProperty>( StringComparer.OrdinalIgnoreCase )
				{
					[ "Material" ] = new HpProperty { id = 7, name = "Material", prop_type = "text" },
				},
			} );

		string localPart = host.WriteVaultText( "Parts/local_only.txt", "local-part" );
		string partsDir = Path.GetDirectoryName( localPart )!;
		AutomationRegistry registry = AutomationTestKit.CreateCoreRegistry(
			new CoreAutomationServices { Workflow = () => host.Workflow() } );

		// session.status & session.lookups
		JsonNode status = await registry.InvokeOkAsync( "session.status" );
		Assert.True( status[ "loggedIn" ]!.GetValue<bool>() );
		Assert.Equal( 10L, status[ "uid" ]!.GetValue<long>() );
		Assert.Equal( host.Vault, status[ "vault" ]!.GetValue<string>() );
		Assert.DoesNotContain( "secret", status.ToJsonString(), StringComparison.Ordinal );

		JsonNode lookups = await registry.InvokeOkAsync( "session.lookups", """{"tables":["properties"]}""" );
		Assert.NotNull( lookups[ "properties" ] );
		Assert.Null( lookups[ "users" ] );

		// dirs.tree & dirs.find
		JsonNode tree = await registry.InvokeOkAsync( "dirs.tree", """{"max_depth":2}""" );
		Assert.Equal( "root", tree[ "name" ]!.GetValue<string>() );
		Assert.Contains( tree[ "children" ]!.AsArray(), static c => c?[ "name" ]?.GetValue<string>() == "Parts" );
		await registry.InvokeErrorAsync( "dirs.tree", """{"path":"DoesNotExist"}""", AutomationErrorCodes.NotFound );

		JsonNode foundDirs = await registry.InvokeOkAsync( "dirs.find", """{"name":"Parts"}""" );
		Assert.Single( foundDirs.AsArray() );

		// entries.list
		JsonNode entries = await registry.InvokeOkAsync( "entries.list", """{"path":"Parts","name_filter":"local"}""" );
		Assert.Equal( 1L, entries[ "returned" ]!.GetValue<long>() );

		// files.list_local (safe paths inside the vault)
		JsonNode listed = await registry.InvokeOkAsync( "files.list_local", JsonSerializer.Serialize( new { path = partsDir } ) );
		Assert.Contains( listed.AsArray(), static item => item?[ "name" ]?.GetValue<string>() == "local_only.txt" );
		await registry.InvokeErrorAsync(
			"files.list_local",
			JsonSerializer.Serialize( new { path = Path.Combine( host.Vault, "MissingSubdir" ) } ),
			AutomationErrorCodes.NotFound );

		// search.properties & search.entries
		JsonNode props = await registry.InvokeOkAsync( "search.properties" );
		Assert.Contains( props.AsArray(), static p => p?[ "name" ]?.GetValue<string>() == "Material" );

		JsonNode searchResults = await registry.InvokeOkAsync( "search.entries", """{"file_name":"bolt"}""" );
		Assert.Single( searchResults.AsArray() );
		Assert.Equal( "bolt.sldprt", searchResults[ 0 ]![ "name" ]!.GetValue<string>() );
		await registry.InvokeErrorAsync(
			"search.entries",
			"""{"properties":[{"property_id":7,"operator":"NotAnOp","value":"Steel"}]}""",
			AutomationErrorCodes.InvalidArguments );

		// graph.load
		JsonNode graph = await registry.InvokeOkAsync( "graph.load", """{"entry_ids":[10],"direction":"Children"}""" );
		Assert.Equal( 2, graph[ "Nodes" ]!.AsArray().Count );
		Assert.Single( graph[ "Edges" ]!.AsArray() );

		// paths.convert & config.get
		JsonNode toLocal = await registry.InvokeOkAsync( "paths.convert", """{"server_path":"root\\Parts\\bolt.sldprt"}""" );
		Assert.Equal( Path.Combine( host.Vault, "Parts", "bolt.sldprt" ), toLocal[ "localPath" ]!.GetValue<string>() );

		JsonNode toServer = await registry.InvokeOkAsync( "paths.convert", JsonSerializer.Serialize( new { local_path = localPart } ) );
		Assert.True( toServer[ "insideVault" ]!.GetValue<bool>() );
		Assert.Equal( @"root\Parts\local_only.txt", toServer[ "serverPath" ]!.GetValue<string>() );

		JsonNode config = await registry.InvokeOkAsync( "config.get" );
		Assert.True( config[ "odoo" ]![ "hasPassword" ]!.GetValue<bool>() );
		Assert.DoesNotContain( "secret", config.ToJsonString(), StringComparison.Ordinal );
	}
}