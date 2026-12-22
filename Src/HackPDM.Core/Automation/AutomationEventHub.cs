using System.Text.Json.Nodes;

using HackPDM.Core.Services;

namespace HackPDM.Core.Automation;

/// <summary>One event raised inside the client (a log line, a navigation, a dialog opening, an operation finishing …).</summary>
/// <param name="Sequence">Monotonic number; pass the last one seen to <see cref="AutomationEventHub.Since"/> to poll.</param>
/// <param name="Kind">Dotted event kind, e.g. <c>status.log</c>, <c>ui.navigated</c>, <c>dialog.opened</c>.</param>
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

/// <summary>
/// Fan-out of client events to automation subscribers, plus a bounded backlog so a caller can poll
/// (<c>events.poll</c>) instead of holding a subscription.
/// </summary>
/// <remarks>Thread-safe. Subscribers run synchronously on the publishing thread and must not block; exceptions are swallowed.</remarks>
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

	/// <summary>Subscribes; dispose the result to unsubscribe.</summary>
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

	/// <summary>Events with a sequence greater than <paramref name="afterSequence"/>, optionally filtered by kind prefix.</summary>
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

	/// <summary>Waits for the first event after <paramref name="afterSequence"/> matching <paramref name="predicate"/>.</summary>
	public async Task<AutomationEvent?> WaitForAsync(
		long afterSequence, Func<AutomationEvent, bool> predicate, TimeSpan timeout, CancellationToken token = default )
	{
		ArgumentNullException.ThrowIfNull( predicate );
		if( timeout < TimeSpan.Zero ) {
			throw new ArgumentOutOfRangeException( nameof( timeout ), timeout, "Timeout must be non-negative." );
		}
		token.ThrowIfCancellationRequested();

		TaskCompletionSource<AutomationEvent> tcs = new( TaskCreationOptions.RunContinuationsAsynchronously );
		using IDisposable sub = this.Subscribe( e =>
		{
			if( e.Sequence > afterSequence && predicate( e ) ) {
				tcs.TrySetResult( e );
			}
		} );
		if( this.Since( afterSequence, int.MaxValue ).FirstOrDefault( predicate ) is { } existing ) {
			return existing;
		}
		if( timeout == TimeSpan.Zero ) {
			return null;
		}
		using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource( token );
		cts.CancelAfter( timeout );
		try {
			return await tcs.Task.WaitAsync( cts.Token ).ConfigureAwait( false );
		} catch( OperationCanceledException ) when( !token.IsCancellationRequested ) {
			return null;
		}
	}
}