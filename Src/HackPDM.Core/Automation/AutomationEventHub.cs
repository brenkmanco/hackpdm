using System.Text.Json.Nodes;

using HackPDM.Core.Services;

namespace HackPDM.Core.Automation;

/// <summary>One event raised inside the client (a log line, navigation, dialog, or operation event).</summary>
public sealed record AutomationEvent( long Sequence, DateTimeOffset Timestamp, string Kind, JsonNode? Payload, string? CallId )
{
	public JsonObject ToJson() => new()
	{
		[ "seq" ] = Sequence,
		[ "time" ] = Timestamp.ToString( "O" ),
		[ "kind" ] = Kind,
		[ "callId" ] = CallId,
		[ "payload" ] = Payload?.DeepClone(),
	};
}

/// <summary>Thread-safe fan-out and bounded backlog for client automation events.</summary>
public sealed class AutomationEventHub( int capacity = 2000 )
{
	private readonly Lock _gate = new();
	private readonly Queue<AutomationEvent> _backlog = new();
	private readonly List<Action<AutomationEvent>> _subscribers = [];
	private long _sequence;

	public long LastSequence => Interlocked.Read( ref _sequence );

	public AutomationEvent Publish( string kind, object? payload = null, string? callId = null )
	{
		JsonNode? node = payload is null ? null : AutomationJson.ToNode( payload, AutomationJson.SnapshotLimits.Shallow );
		AutomationEvent evt;
		Action<AutomationEvent>[] subscribers;
		lock( _gate )
		{
			evt = new( ++_sequence, DateTimeOffset.Now, kind, node, callId );
			_backlog.Enqueue( evt );
			while( _backlog.Count > capacity )
				_backlog.Dequeue();
			subscribers = [ .. _subscribers ];
		}
		foreach( Action<AutomationEvent> subscriber in subscribers )
			AutomationSafe.RunQuiet( () => subscriber( evt ) );
		return evt;
	}

	public IDisposable Subscribe( Action<AutomationEvent> handler )
	{
		lock( _gate )
			_subscribers.Add( handler );
		return new DisposeAction( () =>
		{
			lock( _gate )
				_subscribers.Remove( handler );
		} );
	}

	public IReadOnlyList<AutomationEvent> Since( long afterSequence, int max = 200, string? kindPrefix = null )
	{
		lock( _gate )
		{
			return _backlog
				.Where( e => e.Sequence > afterSequence
					&& ( kindPrefix is null || e.Kind.StartsWith( kindPrefix, StringComparison.OrdinalIgnoreCase ) ) )
				.Take( Math.Max( 1, max ) )
				.ToList();
		}
	}

	internal List<JsonNode?> PayloadsSince( long afterSequence, int max, string kindPrefix )
		=> Since( afterSequence, max, kindPrefix ).Select( static e => e.Payload ).ToList();

	public async Task<AutomationEvent?> WaitForAsync(
		long afterSequence, Func<AutomationEvent, bool> predicate, TimeSpan timeout, CancellationToken token = default )
	{
		TaskCompletionSource<AutomationEvent> tcs = new( TaskCreationOptions.RunContinuationsAsynchronously );
		using IDisposable sub = Subscribe( e =>
		{
			if( e.Sequence > afterSequence && predicate( e ) )
				tcs.TrySetResult( e );
		} );
		if( Since( afterSequence, int.MaxValue ).FirstOrDefault( predicate ) is { } existing )
			return existing;
		using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource( token );
		cts.CancelAfter( timeout );
		try
		{
			return await tcs.Task.WaitAsync( cts.Token ).ConfigureAwait( false );
		}
		catch( OperationCanceledException ) when( !token.IsCancellationRequested )
		{
			return null;
		}
	}
}
