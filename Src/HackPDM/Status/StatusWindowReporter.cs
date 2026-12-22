using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.Dialogs;
using HackPDM.Infrastructure;

namespace HackPDM.Status;

/// <summary>Reports PDM operation logs, progress, and cancellation to <see cref="StatusDialogViewModel"/>.</summary>
public sealed class StatusWindowReporter( IDialogService dialogs, Func<StatusDialogViewModel?> status ) : IOperationReporter
{
	private readonly Lock _gate = new();
	private readonly List<OperationState> _activeOps = [];
	private readonly AsyncLocal<OperationState?> _currentOp = new();
	private readonly AsyncLocal<OperationScope?> _currentScope = new();
	private long _nextToken;

	/// <summary>Tracks per-operation cancellation and error state across nested or multi-stage PDM workflows.</summary>
	public sealed class OperationScope : IDisposable
	{
		private const int FlagError = 1;
		private const int FlagCancelled = 2;
		private const int FlagCompletionDialog = 4;
		private const int FlagCancelDialog = 8;
		private const int FlagDisposed = 16;

		private readonly AsyncLocal<OperationScope?> _slot;
		private readonly OperationScope? _previous;
		private readonly Func<StatusDialogViewModel?> _status;
		private int _flags;

		internal OperationScope( AsyncLocal<OperationScope?> slot, Func<StatusDialogViewModel?> status )
		{
			_slot = slot;
			_status = status;
			_previous = slot.Value;
			slot.Value = this;
			status()?.BeginOuterScope();
		}

		public bool HasErrors => ( Volatile.Read( ref _flags ) & FlagError ) != 0;
		public bool WasCancelled => ( Volatile.Read( ref _flags ) & FlagCancelled ) != 0;
		public bool CompletedWithoutErrors => !WasCancelled && !HasErrors;

		internal void RecordError() => Interlocked.Or( ref _flags, FlagError );
		internal void RecordCancelled() => Interlocked.Or( ref _flags, FlagCancelled );
		internal bool TryClaimCompletionDialog() => TrySetFlag( FlagCompletionDialog );
		internal bool TryClaimCancelDialog() => TrySetFlag( FlagCancelDialog );

		public void Dispose()
		{
			if( !TrySetFlag( FlagDisposed ) )
				return;
			_slot.Value = _previous;
			_status()?.EndOuterScope( WasCancelled, HasErrors );
		}

		private bool TrySetFlag( int bit ) => ( Interlocked.Or( ref _flags, bit ) & bit ) == 0;
	}

	private sealed class OperationState( long token, OperationScope? scope, OperationPauseController? pause )
	{
		public readonly long Token = token;
		public readonly OperationScope? Scope = scope;
		public readonly OperationPauseController? Pause = pause;
		public readonly Lock PauseSyncGate = new();
		public readonly CancellationTokenSource Cts = new();
		public Action<OperationPauseState>? PauseHandler;
		public CancellationTokenRegistration CancelRegistration;
		public bool HasCompleted;
		public bool WasCancelled;
		public bool IsActive => !this.HasCompleted && !this.WasCancelled;
	}

	public event Action<StatusMessage, string>? Logged;
	public OperationScope BeginTrackingScope() => new( _currentScope, status );
	public OperationPauseController? PauseController => _currentOp.Value?.Pause;

	private long? CurrentOpToken => _currentOp.Value?.Token;

	public void Log( StatusMessage statusMessage, string message )
	{
		try {
			Logged?.Invoke( statusMessage, message );
		} catch { }
		if( statusMessage == StatusMessage.ERROR )
			( _currentOp.Value?.Scope ?? _currentScope.Value )?.RecordError();
		status()?.AddLog( new BasicStatusMessage { Status = statusMessage, Message = message } );
	}

	public void ShowWindow() => dialogs.ShowStatusWindow();
	public CancellationTokenSource BeginOperation() => BeginOperation( canPause: false );

	public CancellationTokenSource BeginOperation( bool canPause )
	{
		OperationPauseController? pause = canPause ? new OperationPauseController() : null;
		OperationState op;
		lock( _gate ) {
			long token = ++_nextToken;
			op = new OperationState( token, _currentScope.Value, pause );
			if( pause is not null ) {
				op.PauseHandler = _ => this.SyncPauseState( status(), op );
				pause.StateChanged += op.PauseHandler;
			}
			op.CancelRegistration = op.Cts.Token.Register( static s => {
				var (reporter, operation) = ( (StatusWindowReporter, OperationState) )s!;
				reporter.OnOperationCancelled( operation );
			}, (this, op) );
			_activeOps.Add( op );
		}
		_currentOp.Value = op;
		StatusDialogViewModel? vm = status();
		vm?.SetInProcess( true, op.Token );
		this.SyncPauseState( vm, op );
		this.ShowWindow();
		return op.Cts;
	}

	public void TogglePause()
	{
		foreach( OperationState op in SnapshotOps( static o => o.IsActive && o.Pause is not null ) )
			op.Pause!.TogglePause();
	}

	public void Cancel() => CancelCore();
	internal void CancelSilent() => CancelCore();

	public void SetTotal( int total ) => status()?.ResetProgress( total, CurrentOpToken );
	public void Advance( int processed, int skipped = 0 ) => status()?.Advance( processed, skipped, CurrentOpToken );
	public void SetProcessed( int processed ) => status()?.SetProcessed( processed, CurrentOpToken );
	public void RestoreProgress( int total, int processed, int skipped, long downloadedBytes )
		=> status()?.RestoreProgress( total, processed, skipped, downloadedBytes, CurrentOpToken );
	public void AddDownloadedBytes( long bytes ) => status()?.AddDownloadedBytes( bytes, CurrentOpToken );
	public void AddUploadedBytes( long bytes ) => status()?.AddUploadedBytes( bytes, CurrentOpToken );
	public void BeginDownloadTransfer() => status()?.BeginDownloadTransfer( CurrentOpToken );
	public void EndDownloadTransfer() => status()?.EndDownloadTransfer( CurrentOpToken );
	public void BeginUploadTransfer() => status()?.BeginUploadTransfer( CurrentOpToken );
	public void EndUploadTransfer() => status()?.EndUploadTransfer( CurrentOpToken );

	public void Complete()
	{
		OperationState? op = _currentOp.Value;
		OperationState? nextActiveOp;
		bool wasCancelled;
		bool hasErrors;
		CancellationTokenRegistration registration;
		lock( _gate ) {
			op ??= _activeOps.Count > 0 ? _activeOps[ ^1 ] : null;
			if( op is null || op.HasCompleted )
				return;

			op.HasCompleted = true;
			if( op.Cts.IsCancellationRequested && !op.WasCancelled )
				MarkCancelledLocked( op );
			wasCancelled = op.WasCancelled || ( op.Scope?.WasCancelled ?? false );
			hasErrors = op.Scope?.HasErrors ?? false;
			registration = op.CancelRegistration;
			op.CancelRegistration = default;
			_activeOps.Remove( op );
			nextActiveOp = FindLatestActiveOpLocked();
		}

		if( ReferenceEquals( this._currentOp.Value, op ) )
			this._currentOp.Value = null;
		this.CleanupPause( op );
		registration.Dispose();
		op.Cts.Dispose();

		StatusDialogViewModel? vm = status();
		vm?.CompleteProgress( op.Token, wasCancelled, hasErrors );
		if( nextActiveOp is not null )
			this.SyncPauseState( vm, nextActiveOp );
	}

	public Task NotifyAsync( string message, string caption = "Status" )
	{
		OperationState? op = _currentOp.Value;
		OperationScope? scope = op?.Scope ?? _currentScope.Value;
		if( message.StartsWith( "Cancelled", StringComparison.OrdinalIgnoreCase ) ) {
			if( op is not null )
				op.WasCancelled = true;
			scope?.RecordCancelled();
			status()?.RecordCancelled( op?.Token );
			if( scope is not null && !scope.TryClaimCancelDialog() )
				return Task.CompletedTask;
		} else if( message.StartsWith( "Download failed", StringComparison.OrdinalIgnoreCase )
			  || message.StartsWith( "Commit failed", StringComparison.OrdinalIgnoreCase ) ) {
			scope?.RecordError();
		} else if( message.StartsWith( "Completed!", StringComparison.OrdinalIgnoreCase )
			  && scope is not null
			  && !scope.TryClaimCompletionDialog() ) {
			return Task.CompletedTask;
		}
		return dialogs.ShowMessageAsync( message, caption, MessageBoxButtons.OK );
	}

	private void CancelCore()
	{
		foreach( OperationState op in this.SnapshotOps( static o => !o.HasCompleted && !o.Cts.IsCancellationRequested ) ) {
			this.CleanupPause( op );
			try {
				op.Cts.Cancel();
			} catch( ObjectDisposedException ) { }
		}
	}

	private List<OperationState> SnapshotOps( Func<OperationState, bool> predicate )
	{
		List<OperationState> matches = [];
		lock( _gate ) {
			foreach( OperationState op in _activeOps ) {
				if( predicate( op ) )
					matches.Add( op );
			}
		}
		return matches;
	}

	private void OnOperationCancelled( OperationState op )
	{
		OperationState? nextActiveOp;
		lock( _gate ) {
			if( !op.IsActive )
				return;
			MarkCancelledLocked( op );
			nextActiveOp = FindLatestActiveOpLocked();
		}

		Log( StatusMessage.WARNING, "Operation cancelled" );
		status()?.RecordCancelled( op.Token );
		UiDispatcher.RunOrPost( () => {
			if( status() is not { } vm )
				return;
			vm.TryClearInProcess( op.Token );
			if( nextActiveOp is not null )
				this.SyncPauseState( vm, nextActiveOp );
		} );
	}

	private static void MarkCancelledLocked( OperationState op )
	{
		op.WasCancelled = true;
		op.Scope?.RecordCancelled();
	}

	private OperationState? FindLatestActiveOpLocked()
	{
		for( int i = _activeOps.Count - 1; i >= 0; i-- ) {
			if( _activeOps[ i ].IsActive )
				return _activeOps[ i ];
		}
		return null;
	}

	private void CleanupPause( OperationState op )
	{
		if( op.Pause is not { } pause )
			return;
		Action<OperationPauseState>? handler;
		lock( this._gate ) {
			handler = op.PauseHandler;
			op.PauseHandler = null;
		}
		if( handler is not null )
			pause.StateChanged -= handler;
		pause.ResetForCompletion();
	}

	private void SyncPauseState( StatusDialogViewModel? vm, OperationState op )
	{
		if( vm is null )
			return;
		lock( op.PauseSyncGate ) {
			bool isActive;
			bool hasHandler;
			lock( this._gate ) {
				isActive = op.IsActive;
				hasHandler = op.PauseHandler is not null;
			}
			if( !isActive )
				return;
			if( op.Pause is { } pause ) {
				if( !hasHandler )
					return;
				OperationPauseState currentState = pause.State;
				if( currentState == OperationPauseState.None )
					return;
				vm.SetPauseState( canPause: true, currentState, op.Token );
			} else {
				vm.SetPauseState( canPause: false, OperationPauseState.None, op.Token );
			}
		}
	}
}