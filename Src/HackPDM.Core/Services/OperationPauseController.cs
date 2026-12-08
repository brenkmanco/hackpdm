namespace HackPDM.Core.Services;

/// <summary>Execution state of a cooperatively pausable workflow operation.</summary>
public enum OperationPauseState
{
	None = 0,
	Running = 1,
	Pausing = 2,
	Paused = 3,
}

/// <summary>Lock-free hot-path pause gate letting workers finish atomic steps before pausing.</summary>
public sealed class OperationPauseController
{
	private readonly Lock _gate = new();
	private int _pauseFlag;
	private int _activeWorkUnits;
	private OperationPauseState _state = OperationPauseState.Running;
	private TaskCompletionSource? _resumeTcs;

	public event Action<OperationPauseState>? StateChanged;

	public OperationPauseState State
	{
		get
		{
			lock( _gate )
				return _state;
		}
	}

	public static WorkScope EnterScope( OperationPauseController? controller )
	{
		if( controller is null )
			return default;
		lock( controller._gate )
			controller._activeWorkUnits++;
		return new WorkScope( controller );
	}

	/// <summary>Waits while <paramref name="controller"/> is paused; a null controller completes at once without checking <paramref name="token"/>.</summary>
	public static ValueTask WaitIfPausedAsync( OperationPauseController? controller, CancellationToken token )
		=> controller?.WaitIfPausedAsync( token ) ?? ValueTask.CompletedTask;

	internal static async Task<T> RunScopedAsync<T>(
		OperationPauseController? controller, Func<Task<T>> work, CancellationToken token )
	{
		await WaitIfPausedAsync( controller, token ).ConfigureAwait( false );
		token.ThrowIfCancellationRequested();
		using WorkScope _ = EnterScope( controller );
		return await work().ConfigureAwait( false );
	}

	internal static async Task RunScopedAsync(
		OperationPauseController? controller, Func<Task> work, CancellationToken token )
	{
		await WaitIfPausedAsync( controller, token ).ConfigureAwait( false );
		token.ThrowIfCancellationRequested();
		using WorkScope _ = EnterScope( controller );
		await work().ConfigureAwait( false );
	}

	public ValueTask WaitIfPausedAsync( CancellationToken token = default )
	{
		if( Volatile.Read( ref _pauseFlag ) == 0 )
		{
			token.ThrowIfCancellationRequested();
			return ValueTask.CompletedTask;
		}
		return WaitSlowAsync( token );
	}

	public void RequestPause()
	{
		Action<OperationPauseState>? handler;
		OperationPauseState next;
		lock( _gate )
		{
			if( _pauseFlag != 0 || _state == OperationPauseState.None )
				return;
			Volatile.Write( ref _pauseFlag, 1 );
			_resumeTcs ??= new TaskCompletionSource( TaskCreationOptions.RunContinuationsAsynchronously );
			_state = next = _activeWorkUnits > 0 ? OperationPauseState.Pausing : OperationPauseState.Paused;
			handler = StateChanged;
		}
		handler?.Invoke( next );
	}

	public void Resume() => ReleasePause( OperationPauseState.Running, requirePaused: true );

	public void ResetForCompletion() => ReleasePause( OperationPauseState.None, requirePaused: false );

	public void TogglePause()
	{
		bool shouldPause;
		lock( _gate )
		{
			if( _state == OperationPauseState.None )
				return;
			shouldPause = _pauseFlag == 0;
		}
		if( shouldPause )
			RequestPause();
		else
			Resume();
	}

	private void ReleasePause( OperationPauseState targetState, bool requirePaused )
	{
		Action<OperationPauseState>? handler = null;
		TaskCompletionSource? tcs;
		lock( _gate )
		{
			if( requirePaused && ( _pauseFlag == 0 || _state == OperationPauseState.None ) )
				return;
			Volatile.Write( ref _pauseFlag, 0 );
			if( _state != targetState )
			{
				_state = targetState;
				handler = StateChanged;
			}
			tcs = _resumeTcs;
			_resumeTcs = null;
		}
		tcs?.TrySetResult();
		handler?.Invoke( targetState );
	}

	private async ValueTask WaitSlowAsync( CancellationToken token )
	{
		while( true )
		{
			token.ThrowIfCancellationRequested();
			Task waitTask;
			lock( _gate )
			{
				if( Volatile.Read( ref _pauseFlag ) == 0 || _state == OperationPauseState.None )
					return;
				_resumeTcs ??= new TaskCompletionSource( TaskCreationOptions.RunContinuationsAsynchronously );
				waitTask = _resumeTcs.Task;
			}
			await waitTask.WaitAsync( token ).ConfigureAwait( false );
		}
	}

	private void DecrementWorkUnits()
	{
		Action<OperationPauseState>? handler = null;
		lock( _gate )
		{
			if( _activeWorkUnits > 0 )
				_activeWorkUnits--;
			if( _activeWorkUnits == 0 && _pauseFlag != 0 && _state == OperationPauseState.Pausing )
			{
				_state = OperationPauseState.Paused;
				handler = StateChanged;
			}
		}
		handler?.Invoke( OperationPauseState.Paused );
	}

	public struct WorkScope : IDisposable
	{
		private OperationPauseController? _owner;
		internal WorkScope( OperationPauseController owner ) => _owner = owner;
		public void Dispose() => Interlocked.Exchange( ref _owner, null )?.DecrementWorkUnits();
	}
}
