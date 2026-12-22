using System.Threading;
using System.Threading.Tasks;

namespace HackPDM.Core.Services;

/// <summary>
/// Cancellation-aware delay that resolves to <see langword="false"/> instead of throwing
/// <see cref="TaskCanceledException"/> when canceled. Use for routine debounces, cooldowns,
/// and UI frame yields where superseding or navigating away is expected control flow.
/// </summary>
public static class AsyncDelay
{
	public static Task<bool> WaitAsync( int milliseconds, CancellationToken token )
	{
		if( token.IsCancellationRequested )
			return Task.FromResult( false );
		if( milliseconds <= 0 )
			return Task.FromResult( true );
		if( !token.CanBeCanceled )
			return WaitUnboundAsync( milliseconds );

		return new WaitState( milliseconds, token ).Task;
	}

	private static async Task<bool> WaitUnboundAsync( int milliseconds )
	{
		await Task.Delay( milliseconds ).ConfigureAwait( false );
		return true;
	}

	private sealed class WaitState
	{
		private readonly Lock _gate = new();
		private readonly TaskCompletionSource<bool> _tcs = new( TaskCreationOptions.RunContinuationsAsynchronously );
		private readonly Timer _timer;
		private readonly CancellationTokenRegistration _registration;
		private bool _done;

		public WaitState( int milliseconds, CancellationToken token )
		{
			_timer = new Timer( static s => ( (WaitState)s! ).Complete( elapsed: true ), this, Timeout.Infinite, Timeout.Infinite );
			_registration = token.UnsafeRegister( static s => ( (WaitState)s! ).Complete( elapsed: false ), this );

			lock( _gate )
			{
				if( !_done )
					_timer.Change( milliseconds, Timeout.Infinite );
			}
		}

		public Task<bool> Task => _tcs.Task;

		private void Complete( bool elapsed )
		{
			bool won;
			lock( _gate )
			{
				won = !_done;
				if( won )
				{
					_done = true;
					_timer.Dispose();
				}
			}
			if( !won )
				return;

			_registration.Unregister();
			_tcs.TrySetResult( elapsed );
		}
	}
}
