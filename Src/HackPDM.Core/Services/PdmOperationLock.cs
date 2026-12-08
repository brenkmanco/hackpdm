using HackPDM.Core.Configuration;

namespace HackPDM.Core.Services;

/// <summary>Thrown when a state-changing or file-opening PDM action is attempted while another PDM workflow is active.</summary>
public sealed class PdmOperationInProgressException( string? activeOperation, string? attemptedOperation = null )
	: InvalidOperationException( PdmOperationLock.FormatMessage( activeOperation, attemptedOperation ) )
{
	public string? ActiveOperation { get; } = activeOperation;
	public string? AttemptedOperation { get; } = attemptedOperation;
}

/// <summary>Exclusive, async-flow-reentrant lock guarding state-changing PDM operations.</summary>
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

	public IDisposable? TryAcquire( string operationName ) => TryAcquireCore( operationName, out _ );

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
		return string.IsNullOrWhiteSpace( attemptedOperation )
			? $"{active} is already in progress. Wait for it to finish or cancel it in the Status window."
			: $"Cannot start {attemptedOperation.Trim()} while {active} is in progress. Wait for it to finish or cancel it in the Status window.";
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
				token = _activeOwner = new OwnerToken( normalized );
				_depth = 1;
				restoreOwner = null;
				acquiredNew = true;
			}
			else if( ReferenceEquals( _activeOwner, local ) )
			{
				token = restoreOwner = _activeOwner;
				_depth++;
				acquiredNew = false;
			}
			else
			{
				activeOperation = _activeOwner.Operation;
				return null;
			}
			activeOperation = token.Operation;
		}

		if( acquiredNew )
			RaiseStateChanged();

		// Assign AsyncLocal after firing StateChanged so event subscribers cannot inherit lock ownership.
		_currentOwner.Value = token;
		return new DisposeAction( () => Release( token, restoreOwner ) );
	}

	private void Release( OwnerToken token, OwnerToken? restoreOwner )
	{
		if( ReferenceEquals( _currentOwner.Value, token ) )
			_currentOwner.Value = restoreOwner;

		bool released = false;
		lock( _gate )
		{
			if( ReferenceEquals( _activeOwner, token ) && --_depth <= 0 )
			{
				_depth = 0;
				_activeOwner = null;
				released = true;
			}
		}

		if( released )
			RaiseStateChanged();
	}

	private void RaiseStateChanged()
	{
		if( StateChanged is not { } handlers )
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

	private sealed class NoOpOperationLock : IPdmOperationLock
	{
		public event Action? StateChanged { add { } remove { } }
		public bool IsLocked => false;
		public string? ActiveOperation => null;
		public bool IsHeldByCurrentFlow => false;
		public IDisposable? TryAcquire( string operationName ) => DisposeAction.NoOp;
		public IDisposable AcquireOrThrow( string operationName ) => DisposeAction.NoOp;
		public void ThrowIfLockedByOther( string? attemptedOperation = null ) { }
		public string FormatBusyMessage( string? attemptedOperation = null ) => FormatMessage( null, attemptedOperation );
	}
}
