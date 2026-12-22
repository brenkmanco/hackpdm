using HackPDM.Core.Configuration;

namespace HackPDM.Core.Services;

public sealed record OperationLockInfo(
	string OperationId,
	string OperationName,
	DateTimeOffset StartedAtUtc,
	string? CallerId );

/// <summary>Thrown when a state-changing or file-opening PDM action is attempted while another PDM workflow is active.</summary>
public sealed class PdmOperationInProgressException : InvalidOperationException
{
	public PdmOperationInProgressException( string? activeOperation, string? attemptedOperation = null )
		: base( FormatBusy( activeOperation, attemptedOperation ) )
	{
		this.ActiveOperation = activeOperation;
		this.AttemptedOperation = attemptedOperation;
	}

	private PdmOperationInProgressException( string message, string? activeOperation, string? attemptedOperation )
		: base( message )
	{
		this.ActiveOperation = activeOperation;
		this.AttemptedOperation = attemptedOperation;
	}

	public string? ActiveOperation { get; }
	public string? AttemptedOperation { get; }

	public static PdmOperationInProgressException FromMessage(
		string? message,
		string? activeOperation = null,
		string? attemptedOperation = null )
	{
		string resolved = string.IsNullOrWhiteSpace( message )
			? FormatBusy( activeOperation, attemptedOperation )
			: message;
		return new PdmOperationInProgressException( resolved, activeOperation, attemptedOperation );
	}

	public static string FormatBusy( string? activeOperation, string? attemptedOperation = null )
	{
		return PdmOperationLock.FormatMessage( activeOperation, attemptedOperation );
	}
}

/// <summary>Exclusive, async-flow-reentrant lock guarding state-changing PDM operations.</summary>
public interface IPdmOperationLock
{
	event Action? StateChanged;
	OperationLockInfo? Current => null;
	bool IsLocked { get; }
	string? ActiveOperation { get; }
	bool IsHeldByCurrentFlow { get; }
	IDisposable? TryAcquire( string operationName );
	IDisposable? TryAcquire( string operationName, string? callerId ) => this.TryAcquire( operationName );
	IDisposable AcquireOrThrow( string operationName );
	void ThrowIfLockedByOther( string? attemptedOperation = null );
	string FormatBusyMessage( string? attemptedOperation = null );
}

public sealed class PdmOperationLock : IPdmOperationLock
{
	public static IPdmOperationLock NoOp { get; } = new NoOpOperationLock();

	private sealed class OwnerToken( string operationId, string operation, string? callerId )
	{
		public string OperationId { get; } = operationId;
		public string Operation { get; } = operation;
		public DateTimeOffset StartedAtUtc { get; } = DateTimeOffset.UtcNow;
		public string? CallerId { get; } = callerId;
	}

	private readonly Lock _gate = new();
	private readonly AsyncLocal<OwnerToken?> _currentOwner = new();
	private OwnerToken? _activeOwner;
	private int _depth;

	public event Action? StateChanged;

	public OperationLockInfo? Current
	{
		get
		{
			lock( this._gate ) {
				return this._activeOwner is { } active
					? new OperationLockInfo( active.OperationId, active.Operation, active.StartedAtUtc, active.CallerId )
					: null;
			}
		}
	}

	public bool IsLocked
	{
		get
		{
			lock( this._gate )
				return this._activeOwner is not null;
		}
	}

	public string? ActiveOperation
	{
		get
		{
			lock( this._gate )
				return this._activeOwner?.Operation;
		}
	}

	public bool IsHeldByCurrentFlow
	{
		get
		{
			OwnerToken? local = this._currentOwner.Value;
			if( local is null )
				return false;
			lock( this._gate )
				return ReferenceEquals( this._activeOwner, local );
		}
	}

	public IDisposable? TryAcquire( string operationName )
	{
		return this.TryAcquireCore( operationName, callerId: null, out _ );
	}

	public IDisposable? TryAcquire( string operationName, string? callerId )
	{
		return this.TryAcquireCore( operationName, callerId, out _ );
	}

	public IDisposable AcquireOrThrow( string operationName )
	{
		return this.TryAcquireCore( operationName, callerId: null, out string? active )
			?? throw new PdmOperationInProgressException( active, operationName );
	}

	public void ThrowIfLockedByOther( string? attemptedOperation = null )
	{
		OwnerToken? local = this._currentOwner.Value;
		string? active;
		lock( this._gate ) {
			if( this._activeOwner is null || ReferenceEquals( this._activeOwner, local ) )
				return;
			active = this._activeOwner.Operation;
		}
		throw new PdmOperationInProgressException( active, attemptedOperation );
	}

	public string FormatBusyMessage( string? attemptedOperation = null )
	{
		return FormatMessage( this.ActiveOperation, attemptedOperation );
	}

	public static string FormatMessage( string? activeOperation, string? attemptedOperation = null )
	{
		string active = string.IsNullOrWhiteSpace( activeOperation ) ? "Another PDM operation" : activeOperation.Trim();
		return string.IsNullOrWhiteSpace( attemptedOperation )
			? $"{active} is already in progress. Wait for it to finish or cancel it in the Status window."
			: $"Cannot start {attemptedOperation.Trim()} while {active} is in progress. Wait for it to finish or cancel it in the Status window.";
	}

	private IDisposable? TryAcquireCore( string operationName, string? callerId, out string? activeOperation )
	{
		string normalized = string.IsNullOrWhiteSpace( operationName ) ? "A PDM operation" : operationName.Trim();
		OwnerToken? local = this._currentOwner.Value;
		OwnerToken token;
		OwnerToken? restoreOwner;
		bool acquiredNew;

		lock( this._gate ) {
			if( this._activeOwner is null ) {
				token = this._activeOwner = new OwnerToken( Guid.NewGuid().ToString( "N" ), normalized, callerId );
				this._depth = 1;
				restoreOwner = null;
				acquiredNew = true;
			} else if( ReferenceEquals( this._activeOwner, local ) ) {
				token = restoreOwner = this._activeOwner;
				this._depth++;
				acquiredNew = false;
			} else {
				activeOperation = this._activeOwner.Operation;
				return null;
			}
			activeOperation = token.Operation;
		}

		if( acquiredNew )
			this.RaiseStateChanged();

		// Assign AsyncLocal after firing StateChanged so event subscribers cannot inherit lock ownership.
		this._currentOwner.Value = token;
		return new DisposeAction( () => this.Release( token, restoreOwner ) );
	}

	private void Release( OwnerToken token, OwnerToken? restoreOwner )
	{
		if( ReferenceEquals( this._currentOwner.Value, token ) )
			this._currentOwner.Value = restoreOwner;

		bool released = false;
		lock( this._gate ) {
			if( ReferenceEquals( this._activeOwner, token ) && --this._depth <= 0 ) {
				this._depth = 0;
				this._activeOwner = null;
				released = true;
			}
		}

		if( released )
			this.RaiseStateChanged();
	}

	private void RaiseStateChanged()
	{
		if( this.StateChanged is not { } handlers )
			return;
		foreach( Delegate d in handlers.GetInvocationList() ) {
			try {
				( (Action)d )();
			} catch( Exception ex ) {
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
