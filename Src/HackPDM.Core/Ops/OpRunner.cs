using HackPDM.Core.Configuration;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;

namespace HackPDM.Core.Ops;

/// <summary>Standard four-step lifecycle for state-changing core operations.</summary>
public interface IOp<in TReq, TPlan, TOutcome, TRes>
{
	ValueTask<TPlan> PrepAsync( TReq request, OpContext context );
	Task<TOutcome> ExecuteAsync( TPlan plan, OpContext context );
	ValueTask<TRes> FinishAsync( TOutcome outcome, OpContext context );
	Task RollbackAsync( TPlan plan, OpContext context ) => Task.CompletedTask;
}

public readonly record struct OpRunResult<TRes>( bool Completed, TRes? Value );

public sealed record OpRunOptions(
	string? OperationName = null,
	string Caption = "Status",
	bool CanPause = false,
	bool SuspendWatcher = false,
	Action<OperationPauseState>? OnPauseChanged = null,
	Func<CancellationToken, Task>? OnCancelledAsync = null,
	Action<OpContext>? BeforeRun = null,
	Action? FinallyAction = null );

/// <summary>Shared execution context passed through an operation's Prep, Execute, Finish, and Rollback phases.</summary>
public sealed class OpContext(
	IOperationReporter reporter,
	Action<StatusMessage, string>? log = null,
	ILocalFileWatcher? localFiles = null,
	IPdmOperationLock? operationLock = null,
	OperationPauseController? pause = null,
	CancellationToken token = default )
{
	public IOperationReporter Reporter { get; } = reporter;
	public ILocalFileWatcher? LocalFiles { get; } = localFiles;
	public IPdmOperationLock OperationLock { get; } = operationLock ?? PdmOperationLock.NoOp;
	public OperationPauseController? Pause { get; internal set; } = pause;
	public CancellationToken Token { get; internal set; } = token;

	public void Log( StatusMessage status, string message )
		=> ( log ?? Reporter.Log ).Invoke( status, message );

	public ValueTask WaitIfPausedAsync()
		=> OperationPauseController.WaitIfPausedAsync( Pause, Token );

	public OperationPauseController.WorkScope EnterWorkScope()
		=> OperationPauseController.EnterScope( Pause );
}

/// <summary>Centralizes operation locking, pause/resume wiring, cancellation linking, watcher suspension, and rollback.</summary>
public static class OpRunner
{
	public static async Task<OpRunResult<TRes>> RunAsync<TReq, TPlan, TOutcome, TRes>(
		IOp<TReq, TPlan, TOutcome, TRes> op,
		TReq request,
		OpContext context,
		OpRunOptions? options = null,
		CancellationToken externalToken = default )
	{
		ArgumentNullException.ThrowIfNull( op );
		ArgumentNullException.ThrowIfNull( context );
		options ??= new OpRunOptions();
		externalToken.ThrowIfCancellationRequested();

		using IDisposable? operationLease = options.OperationName is { Length: > 0 } opName
			? context.OperationLock.AcquireOrThrow( opName )
			: null;

		CancellationTokenSource cancellation = context.Reporter.BeginOperation( options.CanPause );
		using CancellationTokenRegistration extReg = externalToken.CanBeCanceled
			? externalToken.Register( static s => ( (CancellationTokenSource)s! ).Cancel(), cancellation )
			: default;
		OperationPauseController? pause = options.CanPause ? context.Reporter.PauseController : context.Pause;
		context.Pause = pause;
		context.Token = cancellation.Token;

		using IDisposable? watcherPause = options.SuspendWatcher ? context.LocalFiles?.Suspend() : null;
		if( pause is not null && options.OnPauseChanged is not null )
			pause.StateChanged += options.OnPauseChanged;

		TPlan? plan = default;
		bool hasPlan = false;
		bool rollbackHandled = false;
		try
		{
			options.BeforeRun?.Invoke( context );
			TRes result = default!;
			bool completed = await AsyncHelper.AsyncRunner( async () =>
			{
				plan = await op.PrepAsync( request, context ).ConfigureAwait( false );
				hasPlan = true;
				TOutcome outcome = await op.ExecuteAsync( plan, context ).ConfigureAwait( false );
				result = await op.FinishAsync( outcome, context ).ConfigureAwait( false );
			}, options.Caption, cancellation ).ConfigureAwait( false );

			if( !completed )
			{
				await HandleCancellationAsync().ConfigureAwait( false );
				externalToken.ThrowIfCancellationRequested();
				return new OpRunResult<TRes>( false, default );
			}
			return new OpRunResult<TRes>( true, result );
		}
		catch( OperationCanceledException )
		{
			await HandleCancellationAsync().ConfigureAwait( false );
			externalToken.ThrowIfCancellationRequested();
			return new OpRunResult<TRes>( false, default );
		}
		catch
		{
			if( hasPlan && !rollbackHandled )
			{
				rollbackHandled = true;
				await SafeRollbackAsync( op, plan!, context ).ConfigureAwait( false );
			}
			throw;
		}
		finally
		{
			if( pause is not null && options.OnPauseChanged is not null )
				pause.StateChanged -= options.OnPauseChanged;
			options.FinallyAction?.Invoke();
			context.Reporter.Complete();
		}

		async Task HandleCancellationAsync()
		{
			if( rollbackHandled )
				return;
			rollbackHandled = true;
			if( hasPlan )
				await SafeRollbackAsync( op, plan!, context ).ConfigureAwait( false );
			if( options.OnCancelledAsync is not null )
				await options.OnCancelledAsync( externalToken ).ConfigureAwait( false );
		}
	}

	internal static async Task<bool> RunActionAsync(
		Func<OpContext, Task> body,
		OpContext context,
		OpRunOptions? options = null,
		CancellationToken externalToken = default )
		=> ( await RunAsync( ActionOp.Instance, body, context, options, externalToken ).ConfigureAwait( false ) ).Completed;

	internal static async Task<TRes> RunDirectAsync<TReq, TPlan, TOutcome, TRes>(
		IOp<TReq, TPlan, TOutcome, TRes> op,
		TReq request,
		Action<StatusMessage, string>? log = null,
		CancellationToken token = default )
	{
		OpContext context = new( NullOperationReporter.Instance, log, token: token );
		TPlan plan = await op.PrepAsync( request, context ).ConfigureAwait( false );
		TOutcome outcome = await op.ExecuteAsync( plan, context ).ConfigureAwait( false );
		return await op.FinishAsync( outcome, context ).ConfigureAwait( false );
	}

	private static async Task SafeRollbackAsync<TReq, TPlan, TOutcome, TRes>(
		IOp<TReq, TPlan, TOutcome, TRes> op,
		TPlan plan,
		OpContext context )
	{
		try
		{
			await op.RollbackAsync( plan, context ).ConfigureAwait( false );
		}
		catch( Exception ex )
		{
			HackLogger.Warn( nameof( OpRunner ), $"Rollback failed: {ex.Message}", ex );
		}
	}

	private sealed class ActionOp : IOp<Func<OpContext, Task>, Func<OpContext, Task>, bool, bool>
	{
		public static readonly ActionOp Instance = new();
		public ValueTask<Func<OpContext, Task>> PrepAsync( Func<OpContext, Task> request, OpContext context ) => ValueTask.FromResult( request );
		public async Task<bool> ExecuteAsync( Func<OpContext, Task> plan, OpContext context )
		{
			await plan( context ).ConfigureAwait( false );
			return true;
		}
		public ValueTask<bool> FinishAsync( bool outcome, OpContext context ) => ValueTask.FromResult( outcome );
	}
}

internal sealed class NullOperationReporter : IOperationReporter
{
	public static readonly NullOperationReporter Instance = new();
	public void Log( StatusMessage status, string message ) { }
	public void ShowWindow() { }
	public CancellationTokenSource BeginOperation() => new();
	public void Cancel() { }
	public void SetTotal( int total ) { }
	public void Advance( int processed, int skipped = 0 ) { }
	public void SetProcessed( int processed ) { }
	public void AddDownloadedBytes( long bytes ) { }
	public void AddUploadedBytes( long bytes ) { }
	public void Complete() { }
	public Task NotifyAsync( string message, string caption = "Status" ) => Task.CompletedTask;
}
