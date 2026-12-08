using System.Collections.Concurrent;

namespace HackPDM.Tests.Mocks;

/// <summary>An ISettingsProvider kept in memory; like the real provider, setting null removes the key.</summary>
internal sealed class InMemorySettingsProvider : ISettingsProvider
{
	private readonly ConcurrentDictionary<string, object?> _values = new();

	public T? Get<T>( string key, T? defaultValue = default )
		=> _values.TryGetValue( key, out object? v ) && v is T t ? t : defaultValue;

	public void Set<T>( string key, T value )
	{
		if( value is null )
			_values.TryRemove( key, out _ );
		else
			_values[ key ] = value;
	}

	public bool Contains( string key ) => _values.ContainsKey( key );
	public void Remove( string key ) => _values.TryRemove( key, out _ );
}

/// <summary>Collects everything a workflow or OpRunner reports instead of showing a status window.</summary>
internal sealed class RecordingReporter( bool pausable = false ) : IOperationReporter
{
	public ConcurrentQueue<(StatusMessage Status, string Message)> Logs { get; } = new();
	public ConcurrentQueue<(string Caption, string Message)> Notices { get; } = new();
	public IEnumerable<string> Lines => Logs.Select( l => $"{l.Status}: {l.Message}" );
	public IEnumerable<string> Errors => Logs.Where( l => l.Status == StatusMessage.ERROR ).Select( l => $"{l.Status}: {l.Message}" );
	public OperationPauseController? PauseController { get; private set; }
	public CancellationTokenSource? CurrentCancellation { get; private set; }
	public int BeginCount { get; private set; }
	public int CompletedCount { get; private set; }
	public bool? LastCanPause { get; private set; }
	public int Total { get; private set; }
	public int Processed { get; private set; }
	public int Skipped { get; private set; }
	public long DownloadedBytes { get; private set; }
	public long UploadedBytes { get; private set; }

	public void Log( StatusMessage status, string message ) => Logs.Enqueue( ( status, message ) );
	public void ShowWindow() { }
	public CancellationTokenSource BeginOperation() => BeginOperation( canPause: false );

	public CancellationTokenSource BeginOperation( bool canPause )
	{
		BeginCount++;
		LastCanPause = canPause;
		CurrentCancellation?.Dispose();
		CurrentCancellation = new CancellationTokenSource();
		PauseController = pausable && canPause ? new OperationPauseController() : null;
		return CurrentCancellation;
	}

	public void Cancel() => CurrentCancellation?.Cancel();
	public void SetTotal( int total ) => Total = total;
	public void SetProcessed( int processed ) => Processed = processed;
	public void AddDownloadedBytes( long bytes ) => DownloadedBytes += bytes;
	public void AddUploadedBytes( long bytes ) => UploadedBytes += bytes;

	public void Advance( int processed, int skipped = 0 )
	{
		Processed += processed + skipped;
		Skipped += skipped;
	}

	public void RestoreProgress( int total, int processed, int skipped, long downloadedBytes )
	{
		Total = total;
		Processed = processed;
		Skipped = skipped;
		DownloadedBytes += downloadedBytes;
	}

	public void Complete()
	{
		PauseController?.ResetForCompletion();
		CompletedCount++;
	}

	public Task NotifyAsync( string message, string caption = "Status" )
	{
		Notices.Enqueue( ( caption, message ) );
		return Task.CompletedTask;
	}

	public void Clear()
	{
		Logs.Clear();
		Notices.Clear();
	}

	public string Dump() => string.Join( "\n", Lines )
		+ "\n-- notices --\n"
		+ string.Join( "\n", Notices.Select( n => $"{n.Caption}: {n.Message}" ) );
}

/// <summary>Configurable fake IPdmWorkflowService supporting both instant stub mode and gated cancellation testing.</summary>
internal sealed class FakeWorkflowService( bool waitOnGate = false ) : IPdmWorkflowService
{
	public event Action? ResumableDownloadChanged { add { } remove { } }
	public bool HasActiveCommit => false;
	public bool ThrowInternalCancel { get; set; }
	public TaskCompletionSource Entered { get; } = TestKit.Tcs();
	public TaskCompletionSource Gate { get; } = TestKit.Tcs();

	private async Task RunAsync( CancellationToken token = default )
	{
		if( !waitOnGate )
			return;
		token.ThrowIfCancellationRequested();
		Entered.TrySetResult();
		if( ThrowInternalCancel )
			throw new OperationCanceledException( "user clicked cancel" );
		await Gate.Task.WaitAsync( token );
	}

	private async Task<T> RunAsync<T>( T value, CancellationToken token = default )
	{
		await RunAsync( token );
		return value;
	}

	public Task<IReadOnlyList<int>> GetDirectoryEntryIdsAsync( int dirId, bool withSubs, bool withDel = false )
		=> GetDirectoryEntryIdsAsync( dirId, withSubs, withDel, CancellationToken.None );
	public Task<IReadOnlyList<int>> GetDirectoryEntryIdsAsync( int dirId, bool withSubs, bool withDel, CancellationToken ct )
		=> RunAsync<IReadOnlyList<int>>( waitOnGate ? [ 1, 2 ] : [], ct );

	public Task GetLatestAsync( IReadOnlyList<int> entryIds ) => RunAsync();
	public Task GetLatestAsync( IReadOnlyList<int> entryIds, CancellationToken ct ) => RunAsync( ct );
	public Task CheckoutAsync( IReadOnlyList<int> entryIds ) => RunAsync();
	public Task CheckoutAsync( IReadOnlyList<int> entryIds, CancellationToken ct ) => RunAsync( ct );
	public Task CheckoutAsync( IReadOnlyList<int> entryIds, bool deps, CancellationToken ct = default ) => RunAsync( ct );
	public Task CheckoutLatestAsync( IReadOnlyList<int> entryIds ) => RunAsync();
	public Task CheckoutLatestAsync( IReadOnlyList<int> entryIds, CancellationToken ct ) => RunAsync( ct );
	public Task CheckoutLatestAsync( IReadOnlyList<int> entryIds, bool deps, CancellationToken ct = default ) => RunAsync( ct );
	public Task UnCheckoutAsync( IReadOnlyList<int> entryIds ) => RunAsync();
	public Task UnCheckoutAsync( IReadOnlyList<int> entryIds, CancellationToken ct ) => RunAsync( ct );
	public Task UnCheckoutAsync( IReadOnlyList<int> entryIds, bool deps, bool revert = false, CancellationToken ct = default )
		=> RunAsync( ct );
	public Task<CheckoutPlan> PlanCheckoutAsync( IReadOnlyList<int> entryIds, bool co, bool deps = false, CancellationToken ct = default )
		=> RunAsync( new CheckoutPlan( entryIds, [], [] ), ct );

	public Task CommitAsync( IEnumerable<HackFile> hackFiles ) => RunAsync();
	public Task CommitAsync( IEnumerable<HackFile> hackFiles, CancellationToken ct ) => RunAsync( ct );
	private static HackFile StubSwFile( string dir )
		=> new() { FullPath = Path.Combine( dir, "part.sldprt" ), Name = "part.sldprt" };

	public Task<HashSet<HackFile>> CollectCommitFilesAsync( IEnumerable<EntryRow> entries, CancellationToken ct = default )
	{
		ct.ThrowIfCancellationRequested();
		return Task.FromResult<HashSet<HackFile>>( waitOnGate ? [ StubSwFile( @"C:\fake" ) ] : [] );
	}
	public Task<List<HackFile>> CollectFolderCommitFilesAsync( string folderPath, CancellationToken ct = default )
	{
		ct.ThrowIfCancellationRequested();
		return Task.FromResult<List<HackFile>>( waitOnGate ? [ StubSwFile( folderPath ) ] : [] );
	}

	public Task LogicalDeleteAsync( IReadOnlyList<int> entryIds ) => RunAsync();
	public Task LogicalDeleteAsync( IReadOnlyList<int> entryIds, CancellationToken ct ) => RunAsync( ct );
	public Task RestoreDeletedInDirectoryAsync( int dirId, bool withSubs = false ) => RunAsync();
	public Task RestoreDeletedInDirectoryAsync( int dirId, bool withSubs, CancellationToken ct ) => RunAsync( ct );
	public Task<bool> IsCurrentUserPdmAdminAsync() => RunAsync( waitOnGate );
	public Task<bool> IsCurrentUserPdmAdminAsync( CancellationToken ct ) => RunAsync( waitOnGate, ct );
	public Task<bool> PermanentDeleteAsync( IReadOnlyList<int> entryIds ) => RunAsync( waitOnGate );
	public Task<bool> PermanentDeleteAsync( IReadOnlyList<int> entryIds, CancellationToken ct ) => RunAsync( waitOnGate, ct );
	public Task<VersionDownloadPlan?> PlanVersionDownloadAsync( int versionId ) => RunAsync<VersionDownloadPlan?>( null );
	public Task<VersionDownloadPlan?> PlanVersionDownloadAsync( int versionId, CancellationToken ct )
		=> RunAsync<VersionDownloadPlan?>( null, ct );
	public Task<IReadOnlyList<int>> DownloadVersionsAsync( IReadOnlyList<int> ids )
		=> RunAsync<IReadOnlyList<int>>( waitOnGate ? ids : [] );
	public Task<IReadOnlyList<int>> DownloadVersionsAsync( IReadOnlyList<int> ids, CancellationToken ct )
		=> RunAsync<IReadOnlyList<int>>( waitOnGate ? ids : [], ct );
	public DownloadResumeState? GetResumableDownload() => null;
	public Task<bool> ResumeDownloadAsync() => RunAsync( waitOnGate );
	public Task<bool> ResumeDownloadAsync( CancellationToken ct ) => RunAsync( waitOnGate, ct );
	public void ClearResumableDownload() { }
	public bool PrepareForShutdown() => true;
	public Task WaitActiveCommitCleanupAsync( TimeSpan timeout ) => Task.CompletedTask;
}

/// <summary>Thread-safe mock logger recording <see cref="StatusMessage"/> notifications from PDM operations.</summary>
public class MockStatusLogger
{
	private readonly ConcurrentQueue<(StatusMessage Status, string Message)> _records = new();
	public int Count => _records.Count;
	public void Log( StatusMessage status, string message ) => _records.Enqueue( ( status, message ) );
	public bool HasMessageContaining( string text, StringComparison comparison = StringComparison.OrdinalIgnoreCase )
		=> _records.Any( r => r.Message.Contains( text, comparison ) );
	public static implicit operator Action<StatusMessage, string>( MockStatusLogger logger ) => logger.Log;
}
