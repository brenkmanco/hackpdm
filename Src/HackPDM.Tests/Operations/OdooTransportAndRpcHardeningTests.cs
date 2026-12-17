using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Text;

using HackPDM.Tests.Core;

namespace HackPDM.Tests.Operations;

[Collection( SharedStateCollection.Name )]
public sealed class OdooTransportAndRpcHardeningTests
{
	[Theory]
	[InlineData( 307 )]
	[InlineData( 308 )]
	public async Task OdooTransport_SendJsonAsync_DoesNotFollowRedirectsOrReplayCredentials( int redirectStatus )
	{
		int targetConnections = 0;
		using TcpListener targetListener = new( IPAddress.Loopback, 0 );
		targetListener.Start();
		int targetPort = ( (IPEndPoint)targetListener.LocalEndpoint ).Port;
		using CancellationTokenSource stop = new();
		Task acceptTarget = Task.Run( async () =>
		{
			try
			{
				while( !stop.IsCancellationRequested )
				{
					using TcpClient client = await targetListener.AcceptTcpClientAsync( stop.Token );
					Interlocked.Increment( ref targetConnections );
				}
			}
			catch( Exception ex ) when( ex is OperationCanceledException or SocketException )
			{
			}
		} );

		using TcpListener redirectListener = new( IPAddress.Loopback, 0 );
		redirectListener.Start();
		int redirectPort = ( (IPEndPoint)redirectListener.LocalEndpoint ).Port;
		int redirectHits = 0;
		Task serveRedirect = Task.Run( async () =>
		{
			try {
				while( !stop.IsCancellationRequested ) {
					using TcpClient client = await redirectListener.AcceptTcpClientAsync( stop.Token );
					Interlocked.Increment( ref redirectHits );
					NetworkStream stream = client.GetStream();
					byte[] buf = new byte[ 4096 ];
					_ = await stream.ReadAsync( buf, stop.Token );
					string responseText =
						$"HTTP/1.1 {redirectStatus} Redirect\r\n" +
						$"Location: http://127.0.0.1:{targetPort}/jsonrpc\r\n" +
						"Content-Length: 0\r\n" +
						"Connection: close\r\n\r\n";
					byte[] respBytes = Encoding.ASCII.GetBytes( responseText );
					await stream.WriteAsync( respBytes, stop.Token );
					await stream.FlushAsync( stop.Token );
				}
			} catch( Exception ex ) when( ex is OperationCanceledException or SocketException ) {
			}
		} );

		try
		{
			JsonRpcRequest req = new()
			{
				Params = new() { Service = "common", Method = "login", Args = [ "db", "alice", "super-secret-pass" ] },
			};
			HttpRequestException ex = await Assert.ThrowsAsync<HttpRequestException>(
				() => req.SendJsonAsync( $"http://127.0.0.1:{redirectPort}/jsonrpc", timeout: 5000 ) );
			Assert.Equal( (HttpStatusCode)redirectStatus, ex.StatusCode );
			Assert.Equal( 0, Volatile.Read( ref targetConnections ) );

			using ScopedOdooEnvironment env = new( $"http://127.0.0.1:{redirectPort}" );
			OdooDefaults.Instance.OdooId = 44;
			Result<int> loginRes = await OdooRpc.LoginAsync( timeoutMs: 5000 );
			Assert.False( loginRes.Ok );
			Assert.Contains( redirectStatus.ToString(), loginRes.Error, StringComparison.Ordinal );
			Assert.Equal( 0, OdooDefaults.Instance.OdooId );
			Assert.Equal( 2, Volatile.Read( ref redirectHits ) );
			Assert.Equal( 0, Volatile.Read( ref targetConnections ) );
		}
		finally
		{
			await stop.CancelAsync();
			redirectListener.Stop();
			targetListener.Stop();
			await Task.WhenAll( serveRedirect, acceptTarget );
		}
	}

	[Fact]
	public async Task OdooTransport_SerializeRequest_ZeroesPooledBuffersOnGrowthAndDispose()
	{
		string secretToken = $"SECRET-{Guid.NewGuid():N}-" + new string( 'Z', 4096 );
		byte[] secretUtf8 = Encoding.UTF8.GetBytes( secretToken );
		JsonRpcRequest req = new()
		{
			Params = new() { Service = "common", Method = "login", Args = [ "db", "alice", secretToken ] },
		};

		using( HttpContent content = OdooTransport.SerializeRequest( req ) )
		{
			string serialized = await content.ReadAsStringAsync();
			Assert.Contains( secretToken, serialized );
			content.Dispose();
			await Assert.ThrowsAsync<ObjectDisposedException>( () => content.ReadAsStringAsync() );
		}

		int[] bucketSizes = [ 1024, 2048, 4096, 8192, 16384 ];
		List<byte[]> rented = [];
		try
		{
			foreach( int size in bucketSizes )
			{
				for( int attempt = 0; attempt < 4; attempt++ )
				{
					byte[] buf = ArrayPool<byte>.Shared.Rent( size );
					rented.Add( buf );
					Assert.True( buf.AsSpan().IndexOf( secretUtf8 ) < 0 );
				}
			}
		}
		finally
		{
			foreach( byte[] buf in rented )
				ArrayPool<byte>.Shared.Return( buf, clearArray: true );
		}
	}

	[Theory]
	[InlineData( "3000000000" )]
	[InlineData( "-3000000000" )]
	[InlineData( "99999999999999999999" )]
	[InlineData( "12.5" )]
	public void OdooRpc_ConvertInt_RejectsOutOfRangeAndNonIntegerNumbers( string rawJson )
	{
		using JsonDocument doc = JsonDocument.Parse( rawJson );
		Result<int> result = OdooRpc.Convert<int>( doc.RootElement );
		Assert.False( result.Ok );
		Assert.Contains( "Int32", result.Error );
	}

	[Fact]
	public void OdooRpc_ConvertInt_AcceptsValidInt32AndNonNumberDefaults()
	{
		using JsonDocument posDoc = JsonDocument.Parse( "42" );
		Result<int> pos = OdooRpc.Convert<int>( posDoc.RootElement );
		Assert.True( pos.Ok );
		Assert.Equal( 42, pos.Value );

		using JsonDocument negDoc = JsonDocument.Parse( "-7" );
		Result<int> neg = OdooRpc.Convert<int>( negDoc.RootElement );
		Assert.True( neg.Ok );
		Assert.Equal( -7, neg.Value );

		using JsonDocument falseDoc = JsonDocument.Parse( "false" );
		Result<int> falsy = OdooRpc.Convert<int>( falseDoc.RootElement );
		Assert.True( falsy.Ok );
		Assert.Equal( 0, falsy.Value );
	}

	[Fact]
	public async Task OdooRpc_LoginAsync_RejectsOverflowedUid_WithoutThrowing()
	{
		await using OdooTestHost host = OdooMock.Create()
			.On( "common", "login", 3_000_000_000L )
			.Host();
		OdooDefaults.Instance.OdooId = 55;

		Result<int> result = await OdooRpc.LoginAsync();
		Assert.False( result.Ok );
		Assert.Equal( 0, OdooDefaults.Instance.OdooId );
	}

	[Fact]
	public void OdooValues_ReadInt_BoundsChecksLongValues_WithoutWrapping()
	{
		Assert.Null( OdooValues.ReadInt( null ) );
		Assert.Null( OdooValues.ReadInt( false ) );
		Assert.Equal( 123, OdooValues.ReadInt( 123 ) );
		Assert.Equal( int.MaxValue, OdooValues.ReadInt( (long)int.MaxValue ) );
		Assert.Equal( int.MinValue, OdooValues.ReadInt( (long)int.MinValue ) );
		Assert.Null( OdooValues.ReadInt( (long)int.MaxValue + 1L ) );
		Assert.Null( OdooValues.ReadInt( (long)int.MinValue - 1L ) );
		Assert.Null( OdooValues.ReadInt( 3_000_000_000L ) );
		Assert.Equal( 0, OdooValues.ReadInt( "not-an-int" ) );
	}

	[Fact]
	public async Task OdooConnectionSettings_ConcurrentReadsAndWrites_RemainConsistentAndBumpEpoch()
	{
		ISettingsProvider provider = new InMemorySettingsProvider();
		OdooConnectionSettings conn = new( provider );
		long initialEpoch = conn.Epoch;

		List<KeyValuePair<string, object?>> batch = [];
		conn.ApplyBatch( "host-a.local", "8443", "db-a", true, "target-a", batch );
		provider.SetMany( batch );
		Assert.True( conn.Epoch > initialEpoch );
		Assert.Equal( "https://host-a.local:8443", conn.OdooUrl );

		conn.OdooUser = "alice";
		conn.OdooPass = "secret";
		long beforeTargetChange = conn.Epoch;
		conn.OdooCredentialTarget = "target-b";
		Assert.True( conn.Epoch > beforeTargetChange );

		using CancellationTokenSource stop = new();
		List<Task> workers = [];
		for( int w = 0; w < 4; w++ )
		{
			int workerIndex = w;
			workers.Add( Task.Run( () =>
			{
				for( int i = 0; i < 400; i++ )
				{
					bool useA = ( ( i + workerIndex ) & 1 ) == 0;
					List<KeyValuePair<string, object?>> localBatch = [];
					conn.ApplyBatch(
						useA ? "host-a.local" : "host-b.local",
						useA ? "8443" : "8080",
						useA ? "db-a" : "db-b",
						useA,
						useA ? "target-a" : "target-b",
						localBatch );
					conn.OdooUser = useA ? "alice" : "bob";
					conn.OdooPass = useA ? "pass-a" : "pass-b";
					conn.OdooUrl = useA ? "https://host-a.local:8443" : "http://host-b.local:8080";
				}
			} ) );
		}

		for( int r = 0; r < 4; r++ )
		{
			workers.Add( Task.Run( () =>
			{
				long prevEpoch = 0;
				for( int i = 0; i < 600; i++ )
				{
					long currentEpoch = conn.Epoch;
					Assert.True( currentEpoch >= prevEpoch );
					prevEpoch = currentEpoch;
					_ = conn.OdooAddress;
					_ = conn.OdooPort;
					_ = conn.OdooDb;
					_ = conn.OdooUseHttps;
					_ = conn.OdooUrl;
					_ = conn.OdooUser;
					_ = conn.OdooPass;
					_ = conn.OdooCredentialTarget;
				}
			} ) );
		}

		await Task.WhenAll( workers );
		Assert.True( conn.Epoch > beforeTargetChange );
	}

	[Fact]
	public async Task OdooDefaults_InitializeAsync_DoesNotOverwriteSession_WhenClearedOrChangedDuringLoad()
	{
		using RpcGate settingsGate = new();
		await using OdooTestHost host = OdooMock.Create()
			.WithLogin( 42 )
			.OnGated( HpSetting.ModelName, "search_read", settingsGate,
				new object[] { new { id = 1, name = "restrict_types", type = "bool", bool_value = true } } )
			.Default( Array.Empty<object>() )
			.Host();

		OdooDefaults.Instance.ClearCachedOdooAuth();
		long epochBefore = OdooDefaults.Instance.ConnectionEpoch;
		Task initTask = OdooDefaults.Instance.InitializeAsync();

		settingsGate.WaitStarted();
		Assert.Equal( 42, OdooDefaults.Instance.OdooId );

		OdooDefaults.Instance.ClearCachedOdooAuth();
		Assert.True( OdooDefaults.Instance.ConnectionEpoch > epochBefore );

		settingsGate.Release();
		await Assert.ThrowsAsync<OperationCanceledException>( () => initTask );
		Assert.Equal( 0, OdooDefaults.Instance.OdooId );
		Assert.Same( OdooLookupCache.Empty, OdooDefaults.Instance.Lookups );
	}

	[Fact]
	public async Task OdooDefaults_InitializeAsync_DoesNotClobberNewSession_WhenOldLoadFailsAfterEndpointChange()
	{
		using RpcGate settingsGate = new();
		await using OdooTestHost host = OdooMock.Create()
			.WithLogin( 42 )
			.OnGated( HpSetting.ModelName, "search_read", settingsGate,
				JsonRpc.Error( "UserError", "stale server failure" ) )
			.Default( Array.Empty<object>() )
			.Host();

		OdooDefaults.Instance.ClearCachedOdooAuth();
		Task initTask = OdooDefaults.Instance.InitializeAsync();
		settingsGate.WaitStarted();

		OdooLookupCache newLookups = new() { SwApi = "NEW-KEY" };
		List<KeyValuePair<string, object?>> batch = [];
		OdooDefaults.Instance.Connection.ApplyBatch( "new-host.local", "443", "newdb", true, null, batch );
		OdooDefaults.Instance.OdooId = 99;
		OdooDefaults.Instance.Lookups = newLookups;

		settingsGate.Release();
		await Assert.ThrowsAsync<OperationCanceledException>( () => initTask );
		Assert.Equal( 99, OdooDefaults.Instance.OdooId );
		Assert.Same( newLookups, OdooDefaults.Instance.Lookups );
	}

	[Fact]
	public async Task OdooDefaults_InitializeLoginAsync_DoesNotCommitStaleUid_WhenClearedDuringLogin()
	{
		using RpcGate loginGate = new();
		await using OdooTestHost host = OdooMock.Create()
			.On( "common", "login", _ => loginGate.Enter<int>( 77 ) )
			.Default( Array.Empty<object>() )
			.Host();

		OdooDefaults.Instance.ClearCachedOdooAuth();
		Task loginTask = OdooDefaults.Instance.InitializeLoginAsync().AsTask();
		loginGate.WaitStarted();

		OdooDefaults.Instance.ClearCachedOdooAuth();
		loginGate.Release();

		await Assert.ThrowsAsync<OperationCanceledException>( () => loginTask );
		Assert.Equal( 0, OdooDefaults.Instance.OdooId );
	}
}