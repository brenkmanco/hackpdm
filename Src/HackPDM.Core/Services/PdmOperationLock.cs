using HackPDM.Core.Configuration;

namespace HackPDM.Core.Services;

/// <summary>
/// Thrown when a state-changing or file-opening PDM action is attempted while another PDM workflow
/// (Get Latest, Commit, Checkout, Undo Checkout, Delete, etc.) is actively in progress.
/// </summary>
public sealed class PdmOperationInProgressException : InvalidOperationException
{
	public string? ActiveOperation { get; }
	public string? AttemptedOperation { get; }

	public PdmOperationInProgressException( string? activeOperation, string? attemptedOperation = null )
		: base( PdmOperationLock.FormatMessage( activeOperation, attemptedOperation ) )
	{
		ActiveOperation = activeOperation;
		AttemptedOperation = attemptedOperation;
	}
}

/// <summary>
/// Exclusive, async-flow-reentrant lock guarding state-changing PDM operations so concurrent
/// mutations, file opens, and remote previews cannot race against an in-progress workflow.
/// </summary>
public interface IPdmOperationLock
{
	event Action? StateChanged;
	bool IsLocked { get; }
	string? ActiveOperation { get; }
	bool IsHeldByCurrentFlow { get; }
	IDisposable? TryAcquire( string operationName );
	IDisposable AcquireOrThrow( string operationName );
	void ThrowIfLockedByOther( string? attemptedOperation = null );
	string FormatBusyMessage( string? attemptedOperation = null );
}

public sealed class PdmOperationLock : IPdmOperationLock
{
	public static IPdmOperationLock NoOp { get; } = new NoOpOperationLock();

	private sealed class OwnerToken( string operation )
	{
		public string Operation { get; } = operation;
	}

	private readonly Lock _gate = new();
	private readonly AsyncLocal<OwnerToken?> _currentOwner = new();
	private OwnerToken? _activeOwner;
	private int _depth;

	public event Action? StateChanged;

	public bool IsLocked
	{
		get
		{
			lock( _gate )
				return _activeOwner is not null;
		}
	}

	public string? ActiveOperation
	{
		get
		{
			lock( _gate )
				return _activeOwner?.Operation;
		}
	}

	public bool IsHeldByCurrentFlow
	{
		get
		{
			OwnerToken? local = _currentOwner.Value;
			if( local is null )
				return false;
			lock( _gate )
				return ReferenceEquals( _activeOwner, local );
		}
	}

	public IDisposable? TryAcquire( string operationName )
		=> TryAcquireCore( operationName, out _ );

	public IDisposable AcquireOrThrow( string operationName )
		=> TryAcquireCore( operationName, out string? active )
			?? throw new PdmOperationInProgressException( active, operationName );

	public void ThrowIfLockedByOther( string? attemptedOperation = null )
	{
		OwnerToken? local = _currentOwner.Value;
		string? active;
		lock( _gate )
		{
			if( _activeOwner is null || ReferenceEquals( _activeOwner, local ) )
				return;
			active = _activeOwner.Operation;
		}
		throw new PdmOperationInProgressException( active, attemptedOperation );
	}

	public string FormatBusyMessage( string? attemptedOperation = null )
		=> FormatMessage( ActiveOperation, attemptedOperation );

	public static string FormatMessage( string? activeOperation, string? attemptedOperation = null )
	{
		string active = string.IsNullOrWhiteSpace( activeOperation ) ? "Another PDM operation" : activeOperation.Trim();
		if( string.IsNullOrWhiteSpace( attemptedOperation ) )
			return $"{active} is already in progress. Wait for it to finish or cancel it in the Status window.";
		return $"Cannot start {attemptedOperation.Trim()} while {active} is in progress. Wait for it to finish or cancel it in the Status window.";
	}

	private IDisposable? TryAcquireCore( string operationName, out string? activeOperation )
	{
		string normalized = string.IsNullOrWhiteSpace( operationName ) ? "A PDM operation" : operationName.Trim();
		OwnerToken? local = _currentOwner.Value;
		OwnerToken token;
		OwnerToken? restoreOwner;
		bool acquiredNew;

		lock( _gate )
		{
			if( _activeOwner is null )
			{
				token = new OwnerToken( normalized );
				_activeOwner = token;
				_depth = 1;
				restoreOwner = null;
				acquiredNew = true;
				activeOperation = normalized;
			}
			else if( ReferenceEquals( _activeOwner, local ) )
			{
				token = _activeOwner;
				_depth++;
				restoreOwner = token;
				acquiredNew = false;
				activeOperation = token.Operation;
			}
			else
			{
				activeOperation = _activeOwner.Operation;
				return null;
			}
		}

		if( acquiredNew )
			RaiseStateChanged();

		// Assign AsyncLocal after firing StateChanged so event subscribers cannot inherit lock ownership.
		_currentOwner.Value = token;
		return new Lease( this, token, restoreOwner );
	}

	private void Release( OwnerToken token, OwnerToken? restoreOwner )
	{
		if( ReferenceEquals( _currentOwner.Value, token ) )
			_currentOwner.Value = restoreOwner;

		bool released = false;
		lock( _gate )
		{
			if( ReferenceEquals( _activeOwner, token ) )
			{
				_depth--;
				if( _depth <= 0 )
				{
					_depth = 0;
					_activeOwner = null;
					released = true;
				}
			}
		}

		if( released )
			RaiseStateChanged();
	}

	private void RaiseStateChanged()
	{
		Action? handlers = StateChanged;
		if( handlers is null )
			return;
		foreach( Delegate d in handlers.GetInvocationList() )
		{
			try
			{
				( (Action)d )();
			}
			catch( Exception ex )
			{
				HackLogger.Warn( nameof( PdmOperationLock ), $"Operation lock state subscriber threw: {ex.Message}", ex );
			}
		}
	}

	private sealed class Lease( PdmOperationLock owner, OwnerToken token, OwnerToken? restoreOwner ) : IDisposable
	{
		private int _disposed;

		public void Dispose()
		{
			if( Interlocked.Exchange( ref _disposed, 1 ) != 0 )
				return;
			owner.Release( token, restoreOwner );
		}
	}

	private sealed class NoOpOperationLock : IPdmOperationLock
	{
		public event Action? StateChanged { add { } remove { } }
		public bool IsLocked => false;
		public string? ActiveOperation => null;
		public bool IsHeldByCurrentFlow => false;
		public IDisposable? TryAcquire( string operationName ) => NoOpDisposable.Instance;
		public IDisposable AcquireOrThrow( string operationName ) => NoOpDisposable.Instance;
		public void ThrowIfLockedByOther( string? attemptedOperation = null ) { }
		public string FormatBusyMessage( string? attemptedOperation = null ) => FormatMessage( null, attemptedOperation );
	}
}
