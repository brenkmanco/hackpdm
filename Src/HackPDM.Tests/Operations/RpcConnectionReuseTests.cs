using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace HackPDM.Tests.Operations;

/// <summary>Verifies SocketsHttpHandler opens fresh connections when an HTTP/1.0 server closes after each response, and rejects redirects.</summary>
[Collection( SharedStateCollection.Name )]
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

	private sealed class RedirectServer : IAsyncDisposable
	{
		private readonly TcpListener _listener = new( IPAddress.Loopback, 0 );
		private readonly CancellationTokenSource _stop = new();
		private readonly Task _loop;
		private readonly int _statusCode;
		private readonly string? _location;
		private readonly string _body;
		public int Requests;

		public RedirectServer( int statusCode, string? location = null, string? jsonBody = null )
		{
			_statusCode = statusCode;
			_location = location;
			_body = jsonBody ?? """{"jsonrpc":"2.0","id":null,"result":42}""";
			_listener.Start();
			_loop = AcceptLoop();
		}

		public string BaseUrl => $"http://127.0.0.1:{( (IPEndPoint)_listener.LocalEndpoint ).Port}";
		public string Url => $"{BaseUrl}/jsonrpc";

		private async Task AcceptLoop()
		{
			try
			{
				while( true )
				{
					TcpClient client = await _listener.AcceptTcpClientAsync( _stop.Token );
					Interlocked.Increment( ref Requests );
					_ = Serve( client );
				}
			}
			catch( OperationCanceledException ) { }
			catch( SocketException ) { }
		}

		private async Task Serve( TcpClient client )
		{
			using TcpClient _ = client;
			NetworkStream stream = client.GetStream();
			byte[] buffer = new byte[ 8192 ];
			StringBuilder request = new();
			int contentLength = -1;
			int headerEnd = -1;
			while( headerEnd < 0 || request.Length < headerEnd + contentLength )
			{
				int n = await stream.ReadAsync( buffer );
				if( n == 0 )
					return;
				request.Append( Encoding.ASCII.GetString( buffer, 0, n ) );
				string text = request.ToString();
				if( headerEnd < 0 && text.IndexOf( "\r\n\r\n", StringComparison.Ordinal ) is int end and >= 0 )
				{
					headerEnd = end + 4;
					Match match = Regex.Match( text[ ..end ], @"(?im)^content-length:\s*(\d+)" );
					contentLength = match.Success ? int.Parse( match.Groups[ 1 ].Value ) : 0;
				}
			}

			byte[] body = Encoding.UTF8.GetBytes( _body );
			string locationHeader = _location is not null ? $"Location: {_location}\r\n" : "";
			byte[] head = Encoding.ASCII.GetBytes(
				$"HTTP/1.1 {_statusCode} {(HttpStatusCode)_statusCode}\r\n{locationHeader}Content-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n" );
			await stream.WriteAsync( head );
			await stream.WriteAsync( body );
			await stream.FlushAsync();
		}

		public async ValueTask DisposeAsync()
		{
			_stop.Cancel();
			_listener.Stop();
			await _loop;
		}
	}

	[Theory]
	[InlineData( 301 )]
	[InlineData( 302 )]
	[InlineData( 307 )]
	[InlineData( 308 )]
	public async Task SendJsonAsync_RejectsRedirects_WithoutHittingTrap_AndRedactsLocation( int statusCode )
	{
		await using RedirectServer trap = new( 200 );
		string trapLocation = $"http://user:pw@127.0.0.1:{new Uri( trap.Url ).Port}/secret?token=leaked";
		await using RedirectServer redirector = new( statusCode, trapLocation );

		JsonRpcRequest request = new() { Params = new() { Service = "common", Method = "login", Args = [ "db", "alice", "super-secret" ] } };
		HttpRequestException ex = await Assert.ThrowsAsync<HttpRequestException>(
			() => request.SendJsonAsync( redirector.Url, timeout: 5_000 ) );

		Assert.Equal( (HttpStatusCode)statusCode, ex.StatusCode );
		Assert.Contains( trap.BaseUrl, ex.Message );
		Assert.DoesNotContain( "user:pw", ex.Message );
		Assert.DoesNotContain( "/secret", ex.Message );
		Assert.DoesNotContain( "token=leaked", ex.Message );
		Assert.Equal( 1, redirector.Requests );
		Assert.Equal( 0, trap.Requests );
	}

	[Fact]
	public async Task SendJsonAsync_RelativeOrMissingRedirectLocation_RedactsProperly()
	{
		await using RedirectServer relativeRedirector = new( 302, "/other?token=secret" );
		JsonRpcRequest req = new() { Params = new() { Service = "common", Method = "version", Args = [] } };
		HttpRequestException relEx = await Assert.ThrowsAsync<HttpRequestException>(
			() => req.SendJsonAsync( relativeRedirector.Url, timeout: 5_000 ) );
		Assert.Contains( "a relative location", relEx.Message );
		Assert.DoesNotContain( "token=secret", relEx.Message );

		await using RedirectServer missingRedirector = new( 303 );
		HttpRequestException missingEx = await Assert.ThrowsAsync<HttpRequestException>(
			() => req.SendJsonAsync( missingRedirector.Url, timeout: 5_000 ) );
		Assert.Contains( "an unknown location", missingEx.Message );
	}

	[Fact]
	public async Task LoginAsync_On307Redirect_FailsInOneAttempt_WithoutHittingTrap()
	{
		await using RedirectServer trap = new( 200, jsonBody: """{"jsonrpc":"2.0","id":null,"result":7}""" );
		await using RedirectServer redirector = new( 307, trap.Url );
		using HackPDM.Tests.Operations.ScopedOdooEnvironment env = new( redirector.BaseUrl );

		Result<int> result = await OdooRpc.LoginAsync( timeoutMs: 5_000 );

		Assert.False( result.Ok );
		Assert.Contains( "307", result.Error );
		Assert.Contains( "redirects are disabled", result.Error );
		Assert.Equal( 0, OdooDefaults.Instance.OdooId );
		Assert.Equal( 1, redirector.Requests );
		Assert.Equal( 0, trap.Requests );
	}
}
