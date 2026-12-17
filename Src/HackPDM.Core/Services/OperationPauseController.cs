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
	private readonly Queue<OperationPauseState> _pendingNotifications = new();
	private int _pauseFlag;
	private int _activeWorkUnits;
	private bool _isNotifying;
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

	/// <summary>Atomically waits while paused and enters a work scope under the pause gate so work cannot start after <see cref="OperationPauseState.Paused"/>.</summary>
	public static ValueTask<WorkScope> EnterScopeAsync( OperationPauseController? controller, CancellationToken token = default )
	{
		if( controller is null ) {
			token.ThrowIfCancellationRequested();
			return ValueTask.FromResult( default( WorkScope ) );
		}
		return controller.EnterScopeAsync( token );
	}

	/// <summary>Waits while <paramref name="controller"/> is paused; a null controller completes at once without checking <paramref name="token"/>.</summary>
	public static ValueTask WaitIfPausedAsync( OperationPauseController? controller, CancellationToken token )
		=> controller?.WaitIfPausedAsync( token ) ?? ValueTask.CompletedTask;

	internal static async Task<T> RunScopedAsync<T>(
		OperationPauseController? controller, Func<Task<T>> work, CancellationToken token )
	{
		using WorkScope _ = await EnterScopeAsync( controller, token ).ConfigureAwait( false );
		return await work().ConfigureAwait( false );
	}

	internal static async Task RunScopedAsync(
		OperationPauseController? controller, Func<Task> work, CancellationToken token )
	{
		using WorkScope _ = await EnterScopeAsync( controller, token ).ConfigureAwait( false );
		await work().ConfigureAwait( false );
	}

	/// <summary>Atomically acquires a work scope only when not paused, looping on resume if paused.</summary>
	public ValueTask<WorkScope> EnterScopeAsync( CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		lock( this._gate ) {
			if( Volatile.Read( ref this._pauseFlag ) == 0 || this._state == OperationPauseState.None ) {
				this._activeWorkUnits++;
				return ValueTask.FromResult( new WorkScope( this ) );
			}
		}
		return this.EnterScopeSlowAsync( token );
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
		bool shouldDrain;
		lock( this._gate ) {
			if( this._pauseFlag != 0 || this._state == OperationPauseState.None )
				return;
			Volatile.Write( ref this._pauseFlag, 1 );
			this._resumeTcs ??= new TaskCompletionSource( TaskCreationOptions.RunContinuationsAsynchronously );
			OperationPauseState next = this._activeWorkUnits > 0 ? OperationPauseState.Pausing : OperationPauseState.Paused;
			shouldDrain = this.SetStateAndEnqueueLocked( next );
		}
		if( shouldDrain )
			this.DrainNotifications();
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
		bool shouldDrain = false;
		TaskCompletionSource? tcs;
		lock( this._gate ) {
			if( requirePaused && ( this._pauseFlag == 0 || this._state == OperationPauseState.None ) )
				return;
			Volatile.Write( ref this._pauseFlag, 0 );
			if( this._state != targetState )
				shouldDrain = this.SetStateAndEnqueueLocked( targetState );
			tcs = this._resumeTcs;
			this._resumeTcs = null;
		}
		tcs?.TrySetResult();
		if( shouldDrain )
			this.DrainNotifications();
	}

	private async ValueTask<WorkScope> EnterScopeSlowAsync( CancellationToken token )
	{
		while( true ) {
			token.ThrowIfCancellationRequested();
			Task waitTask;
			lock( this._gate ) {
				if( Volatile.Read( ref this._pauseFlag ) == 0 || this._state == OperationPauseState.None ) {
					this._activeWorkUnits++;
					return new WorkScope( this );
				}
				this._resumeTcs ??= new TaskCompletionSource( TaskCreationOptions.RunContinuationsAsynchronously );
				waitTask = this._resumeTcs.Task;
			}
			await waitTask.WaitAsync( token ).ConfigureAwait( false );
		}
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
		bool shouldDrain = false;
		lock( this._gate ) {
			if( this._activeWorkUnits > 0 )
				this._activeWorkUnits--;
			if( this._activeWorkUnits == 0 && this._pauseFlag != 0 && this._state == OperationPauseState.Pausing )
				shouldDrain = this.SetStateAndEnqueueLocked( OperationPauseState.Paused );
		}
		if( shouldDrain )
			this.DrainNotifications();
	}

	private bool SetStateAndEnqueueLocked( OperationPauseState next )
	{
		this._state = next;
		if( this.StateChanged is null && !this._isNotifying )
			return false;
		this._pendingNotifications.Enqueue( next );
		if( this._isNotifying )
			return false;
		this._isNotifying = true;
		return true;
	}

	private void DrainNotifications()
	{
		bool completed = false;
		try {
			while( true ) {
				OperationPauseState next;
				Action<OperationPauseState>? handler;
				lock( this._gate ) {
					if( this._pendingNotifications.Count == 0 ) {
						this._isNotifying = false;
						completed = true;
						return;
					}
					next = this._pendingNotifications.Dequeue();
					handler = this.StateChanged;
				}
				handler?.Invoke( next );
			}
		} finally {
			if( !completed ) {
				lock( this._gate ) {
					this._pendingNotifications.Clear();
					this._isNotifying = false;
				}
			}
		}
	}

	public struct WorkScope : IDisposable
	{
		private OperationPauseController? _owner;
		internal WorkScope( OperationPauseController owner ) => _owner = owner;
		public void Dispose() => Interlocked.Exchange( ref _owner, null )?.DecrementWorkUnits();
	}
}