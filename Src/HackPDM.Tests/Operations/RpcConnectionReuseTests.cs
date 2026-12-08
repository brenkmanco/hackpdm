namespace HackPDM.Tests.Operations;

/// <summary>Verifies SocketsHttpHandler opens fresh connections when an HTTP/1.0 server closes after each response.</summary>
public class RpcConnectionReuseTests
{
	[Fact]
	public async Task SequentialCalls_ToAnHttp10Server_AllSucceed_OnFreshConnections()
	{
		await using MockOdooServer server = new( _ => new MockHttpResponse(
			200, "OK", JsonRpc.SerializeJsonRpcResult( 42 ), CloseConnection: true, HttpVersion: "HTTP/1.0", DelayMs: 150 ) );
		const int calls = 6;

		for( int i = 0; i < calls; i++ )
		{
			JsonRpcRequest request = new() { Params = new() { Service = "common", Method = "version", Args = [] } };
			JsonRpcResponse? response = await request.SendJsonAsync( server.JsonRpcUrl, timeout: 5_000 );
			Assert.NotNull( response );
			Assert.Equal( 42, response!.Result?.GetInt32() );
		}

		Assert.True( OdooTransport.ServerClosesConnections( server.JsonRpcUrl ) );
		Assert.Equal( calls, server.Connections );
	}
}
