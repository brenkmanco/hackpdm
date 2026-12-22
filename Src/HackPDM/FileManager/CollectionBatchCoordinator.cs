using System;
using System.Threading;

namespace HackPDM.FileManager;

/// <summary>
/// Monotonic, thread-safe mutation epoch used to supersede in-flight sliced collection writes.
/// Pure BCL helper linked directly into <c>HackPDM.Tests</c>.
/// </summary>
internal sealed class MutationEpoch
{
	private long _current;

	public long Current => Volatile.Read( ref _current );

	public long Advance() => Interlocked.Increment( ref _current );

	public bool IsCurrent( long epoch ) => Volatile.Read( ref _current ) == epoch;
}

/// <summary>
/// Reference-counted suppression depth counter that replaces boolean flags across overlapping async batches.
/// Fires <c>onActiveChanged</c> strictly in causal transition order (<c>0 -&gt; 1</c> and <c>1 -&gt; 0</c>)
/// without holding its state lock during callback invocation.
/// </summary>
internal sealed class SuppressionCounter( Action<bool>? onActiveChanged = null )
{
	private readonly Lock _stateGate = new();
	private int _depth;
	private bool _notifiedActive;
	private bool _notifying;

	public bool IsSuppressed => Volatile.Read( ref _depth ) > 0;

	public int Depth => Volatile.Read( ref _depth );

	/// <summary>Increments suppression depth and returns an idempotent <see cref="IDisposable"/> scope.</summary>
	public IDisposable Enter()
	{
		Begin();
		return new Scope( this );
	}

	/// <summary>Increments suppression depth for event-callback bridges.</summary>
	public void Begin()
	{
		lock( _stateGate )
			Volatile.Write( ref _depth, _depth + 1 );
		NotifyIfNeeded();
	}

	/// <summary>Decrements suppression depth, clamped at zero so unbalanced calls never go negative.</summary>
	public void End()
	{
		bool changed = false;
		lock( _stateGate ) {
			if( _depth > 0 ) {
				Volatile.Write( ref _depth, _depth - 1 );
				changed = true;
			}
		}
		if( changed )
			NotifyIfNeeded();
	}

	private void NotifyIfNeeded()
	{
		if( onActiveChanged is null )
			return;
		lock( _stateGate ) {
			if( _notifying )
				return;
			_notifying = true;
		}
		try {
			while( true ) {
				bool target;
				lock( _stateGate ) {
					target = _depth > 0;
					if( target == _notifiedActive ) {
						_notifying = false;
						return;
					}
					_notifiedActive = target;
				}
				onActiveChanged( target );
			}
		} catch {
			lock( _stateGate )
				_notifying = false;
			throw;
		}
	}

	private sealed class Scope( SuppressionCounter owner ) : IDisposable
	{
		private SuppressionCounter? _owner = owner;

		public void Dispose()
		{
			Interlocked.Exchange( ref _owner, null )?.End();
		}
	}
}
