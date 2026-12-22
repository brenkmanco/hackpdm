using System;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;
using HackPDM.Core.Services;

using Microsoft.UI.Dispatching;

namespace HackPDM.Infrastructure;

public interface IUiDispatcher
{
	bool HasThreadAccess { get; }
	bool Post( Action action );
	Task RunAsync( Action action, CancellationToken token = default );
}

public static class UiDispatcher
{
	public static IUiDispatcher Current { get; set; } = InlineUiDispatcher.Instance;
	public static bool Post( Action action ) => Current.Post( action );

	public static void RunOrPost( Action action )
	{
		if( Current.HasThreadAccess )
			RunSafe( action );
		else
			Current.Post( action );
	}

	internal static async Task RunAsync( Func<Task> asyncAction, CancellationToken token = default )
	{
		if( Current.HasThreadAccess )
		{
			await asyncAction();
			return;
		}
		Task inner = Task.CompletedTask;
		await Current.RunAsync( () => inner = asyncAction(), token ).ConfigureAwait( false );
		await inner.ConfigureAwait( false );
	}

	internal static void RunSafe( Action action )
	{
		try
		{
			action();
		}
		catch( Exception e )
		{
			HackLogger.Error( nameof( UiDispatcher ), $"UI work item failed: {e.Message}", e );
		}
	}

	internal static bool RestartOneShotTimer(
		ref DispatcherQueueTimer? timer,
		DispatcherQueue? queue,
		int delayMs,
		Action onTick )
	{
		if( queue is null )
			return false;
		if( timer is null )
		{
			timer = queue.CreateTimer();
			timer.Interval = TimeSpan.FromMilliseconds( delayMs );
			timer.IsRepeating = false;
			timer.Tick += ( _, _ ) => onTick();
		}
		timer.Stop();
		timer.Start();
		return true;
	}

	public static Task YieldAsync(
		DispatcherQueuePriority priority = DispatcherQueuePriority.Low,
		CancellationToken token = default )
	{
		if( token.IsCancellationRequested )
			return Task.FromCanceled( token );
		return DispatcherQueue.GetForCurrentThread() is { } queue
			? EnqueueAsync( queue, priority, action: null, token, throwOnReject: false )
			: YieldFallbackAsync( token );
	}

	public static async Task YieldSliceAsync( CancellationToken token = default )
	{
		await YieldAsync( DispatcherQueuePriority.Low, token );
#if !WINDOWS
		await Task.Delay( 1, token );
#endif
	}

	/// <summary>
	/// Yields to the UI dispatcher queue without throwing on cancellation, returning
	/// <see langword="false"/> if <paramref name="token"/> was canceled.
	/// </summary>
	public static Task<bool> TryYieldAsync(
		DispatcherQueuePriority priority = DispatcherQueuePriority.Low,
		CancellationToken token = default )
	{
		if( token.IsCancellationRequested )
			return Task.FromResult( false );
		return DispatcherQueue.GetForCurrentThread() is { } queue
			? TryEnqueueYieldAsync( queue, priority, token )
			: TryYieldFallbackAsync( token );
	}

	/// <summary>
	/// Yields one UI frame/slice without throwing on cancellation, returning
	/// <see langword="false"/> if <paramref name="token"/> was canceled.
	/// </summary>
	public static async Task<bool> TryYieldSliceAsync( CancellationToken token = default )
	{
		if( !await TryYieldAsync( DispatcherQueuePriority.Low, token ) )
			return false;
#if !WINDOWS
		if( !await AsyncDelay.WaitAsync( 1, token ) )
			return false;
#endif
		return !token.IsCancellationRequested;
	}

	internal static Task EnqueueAsync(
		DispatcherQueue queue,
		DispatcherQueuePriority priority,
		Action? action,
		CancellationToken token,
		bool throwOnReject )
	{
		TaskCompletionSource tcs = new( TaskCreationOptions.RunContinuationsAsynchronously );
		CancellationTokenRegistration reg = token.CanBeCanceled
			? token.Register( static s =>
			{
				var (t, ct) = ( (TaskCompletionSource, CancellationToken) )s!;
				t.TrySetCanceled( ct );
			}, ( tcs, token ) )
			: default;

		if( !queue.TryEnqueue( priority, () =>
		{
			reg.Dispose();
			if( token.IsCancellationRequested )
			{
				tcs.TrySetCanceled( token );
				return;
			}
			try
			{
				action?.Invoke();
				tcs.TrySetResult();
			}
			catch( Exception e )
			{
				tcs.TrySetException( e );
			}
		} ) )
		{
			reg.Dispose();
			if( throwOnReject )
				tcs.TrySetException( new InvalidOperationException( "UI dispatcher rejected the work item" ) );
			else
				return token.IsCancellationRequested ? Task.FromCanceled( token ) : Task.CompletedTask;
		}
		return tcs.Task;
	}

	private static Task<bool> TryEnqueueYieldAsync(
		DispatcherQueue queue,
		DispatcherQueuePriority priority,
		CancellationToken token )
	{
		TaskCompletionSource<bool> tcs = new( TaskCreationOptions.RunContinuationsAsynchronously );
		CancellationTokenRegistration reg = token.CanBeCanceled
			? token.UnsafeRegister( static s => ( (TaskCompletionSource<bool>)s! ).TrySetResult( false ), tcs )
			: default;

		if( token.IsCancellationRequested )
		{
			reg.Unregister();
			tcs.TrySetResult( false );
			return tcs.Task;
		}

		if( !queue.TryEnqueue( priority, () =>
		{
			reg.Unregister();
			tcs.TrySetResult( !token.IsCancellationRequested );
		} ) )
		{
			reg.Unregister();
			tcs.TrySetResult( !token.IsCancellationRequested );
		}
		return tcs.Task;
	}

	private static async Task YieldFallbackAsync( CancellationToken token )
	{
		await Task.Yield();
		token.ThrowIfCancellationRequested();
	}

	private static async Task<bool> TryYieldFallbackAsync( CancellationToken token )
	{
		await Task.Yield();
		return !token.IsCancellationRequested;
	}
}

/// <summary>Coalesces bursty UI updates to at most once per <paramref name="intervalMs"/> on the UI dispatcher.</summary>
internal sealed class UiFlushScheduler : IDisposable
{
	private readonly int _intervalMs;
	private readonly Action _onFlush;
	private readonly Func<bool>? _hasMoreWork;
	private readonly Timer _timer;
	private long _lastFlushTick;
	private int _scheduled;
	private int _disposed;

	public UiFlushScheduler( int intervalMs, Action onFlush, Func<bool>? hasMoreWork = null )
	{
		_intervalMs = intervalMs;
		_onFlush = onFlush;
		_hasMoreWork = hasMoreWork;
		_timer = new Timer( OnTimerTick, this, Timeout.Infinite, Timeout.Infinite );
	}

	public bool IsDisposed => Volatile.Read( ref _disposed ) != 0;

	public void Schedule()
	{
		if( IsDisposed || Interlocked.CompareExchange( ref _scheduled, 1, 0 ) != 0 )
			return;
		long elapsed = Environment.TickCount64 - Volatile.Read( ref _lastFlushTick );
		if( UiDispatcher.Current is InlineUiDispatcher || elapsed >= _intervalMs )
			UiDispatcher.Post( FlushOnUiThread );
		else
			ArmTimer( (int)( _intervalMs - elapsed ) );
	}

	public void Cancel()
	{
		StopTimer();
		Volatile.Write( ref _scheduled, 0 );
	}

	public void StopTimer() => ArmTimer( Timeout.Infinite );

	public void Dispose()
	{
		if( Interlocked.Exchange( ref _disposed, 1 ) != 0 )
			return;
		Volatile.Write( ref _scheduled, 0 );
		_timer.Dispose();
	}

	private static void OnTimerTick( object? state )
	{
		UiFlushScheduler self = (UiFlushScheduler)state!;
		if( !self.IsDisposed )
			UiDispatcher.Post( self.FlushOnUiThread );
	}

	private void ArmTimer( int dueTimeMs )
	{
		if( IsDisposed )
			return;
		try
		{
			_timer.Change( dueTimeMs, Timeout.Infinite );
		}
		catch( ObjectDisposedException ) { }
	}

	private void FlushOnUiThread()
	{
		if( IsDisposed )
			return;
		try
		{
			_onFlush();
		}
		finally
		{
			Volatile.Write( ref _lastFlushTick, Environment.TickCount64 );
			Volatile.Write( ref _scheduled, 0 );
		}

		if( !IsDisposed
			&& ( _hasMoreWork?.Invoke() ?? false )
			&& Interlocked.CompareExchange( ref _scheduled, 1, 0 ) == 0 )
		{
			if( UiDispatcher.Current is InlineUiDispatcher )
				UiDispatcher.Post( FlushOnUiThread );
			else
				ArmTimer( _intervalMs );
		}
	}
}

/// <summary>Forwards progress reports to the UI dispatcher thread, coalescing bursts to ~75ms.</summary>
public sealed class UiThreadProgress<T> : IProgress<T>, IDisposable
{
	private const int CoalesceIntervalMs = 75;

	private readonly Action<T> _handler;
	private readonly Lock _gate = new();
	private readonly UiFlushScheduler _scheduler;
	private T? _latestValue;
	private bool _hasValue;

	public UiThreadProgress( Action<T> handler )
	{
		_handler = handler;
		_scheduler = new UiFlushScheduler( CoalesceIntervalMs, Flush, HasPendingValue );
	}

	private bool HasPendingValue()
	{
		lock( _gate )
			return _hasValue;
	}

	public void Report( T value )
	{
		if( _scheduler.IsDisposed )
			return;
		if( UiDispatcher.Current is InlineUiDispatcher )
		{
			UiDispatcher.Post( () => _handler( value ) );
			return;
		}
		lock( _gate )
		{
			if( _scheduler.IsDisposed )
				return;
			_latestValue = value;
			_hasValue = true;
		}
		_scheduler.Schedule();
	}

	public void Dispose()
	{
		_scheduler.Dispose();
		lock( _gate )
		{
			_hasValue = false;
			_latestValue = default;
		}
	}

	private void Flush()
	{
		T value;
		bool hasValue;
		lock( _gate )
		{
			hasValue = _hasValue;
			value = _latestValue!;
			_latestValue = default;
			_hasValue = false;
		}
		if( hasValue )
			_handler( value );
	}
}

public sealed class InlineUiDispatcher : IUiDispatcher
{
	public static readonly InlineUiDispatcher Instance = new();
	public bool HasThreadAccess => true;

	public bool Post( Action action )
	{
		UiDispatcher.RunSafe( action );
		return true;
	}

	public Task RunAsync( Action action, CancellationToken token = default )
	{
		if( token.IsCancellationRequested )
			return Task.FromCanceled( token );
		try
		{
			action();
			return Task.CompletedTask;
		}
		catch( Exception e )
		{
			return Task.FromException( e );
		}
	}
}

public sealed class DispatcherQueueUiDispatcher( DispatcherQueue queue ) : IUiDispatcher
{
	public bool HasThreadAccess => queue.HasThreadAccess;

	public bool Post( Action action )
	{
		if( queue.TryEnqueue( () => UiDispatcher.RunSafe( action ) ) )
			return true;
		HackLogger.Warn( nameof( UiDispatcher ), "UI dispatcher rejected the work item; it was not run" );
		return false;
	}

	public Task RunAsync( Action action, CancellationToken token = default )
	{
		if( token.IsCancellationRequested )
			return Task.FromCanceled( token );
		return queue.HasThreadAccess
			? InlineUiDispatcher.Instance.RunAsync( action, token )
			: UiDispatcher.EnqueueAsync( queue, DispatcherQueuePriority.Normal, action, token, throwOnReject: true );
	}
}
