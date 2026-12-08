using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace HackPDM.Tests.Operations;

/// <summary>Verifies SocketsHttpHandler opens fresh connections when an HTTP/1.0 server closes after each response.</summary>
public class RpcConnectionReuseTests
{
	private sealed class Http10Server : IAsyncDisposable
	{
		private readonly TcpListener _listener = new( IPAddress.Loopback, 0 );
		private readonly CancellationTokenSource _stop = new();
		private readonly Task _loop;
		public int Connections;

		public Http10Server()
		{
			_listener.Start();
			_loop = AcceptLoop();
		}

		public string Url => $"http://127.0.0.1:{( (IPEndPoint)_listener.LocalEndpoint ).Port}/jsonrpc";

		private async Task AcceptLoop()
		{
			try
			{
				while( true )
				{
					TcpClient client = await _listener.AcceptTcpClientAsync( _stop.Token );
					Interlocked.Increment( ref Connections );
					_ = Serve( client );
				}
			}
			catch( OperationCanceledException ) { }
			catch( SocketException ) { }
		}

		private static async Task Serve( TcpClient client )
		{
			using TcpClient owned = client;
			NetworkStream stream = client.GetStream();
			byte[] buffer = new byte[ 8192 ];
			StringBuilder request = new();
			int contentLength = -1, headerEnd = -1;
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

			byte[] body = """{"jsonrpc":"2.0","id":null,"result":42}"""u8.ToArray();
			byte[] head = Encoding.ASCII.GetBytes(
				$"HTTP/1.0 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\n\r\n" );
			await stream.WriteAsync( head );
			await stream.WriteAsync( body );
			await stream.FlushAsync();
			await Task.Delay( 150 );
		}

		public async ValueTask DisposeAsync()
		{
			_stop.Cancel();
			_listener.Stop();
			await _loop;
		}
	}

	[Fact]
	public async Task SequentialCalls_ToAnHttp10Server_AllSucceed_OnFreshConnections()
	{
		await using Http10Server server = new();
		const int calls = 6;

		for( int i = 0; i < calls; i++ )
		{
			JsonRpcRequest request = new() { Params = new() { Service = "common", Method = "version", Args = [] } };
			JsonRpcResponse? response = await request.SendJsonAsync( server.Url, timeout: 5_000 );
			Assert.NotNull( response );
			Assert.Equal( 42, response!.Result?.GetInt32() );
		}

		Assert.True( OdooTransport.ServerClosesConnections( server.Url ) );
		Assert.Equal( calls, server.Connections );
	}
}
