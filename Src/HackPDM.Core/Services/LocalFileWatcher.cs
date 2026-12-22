using System.ComponentModel;
using System.Threading.Channels;

using HackPDM.Core.Configuration;
using HackPDM.Core.Pdm;

namespace HackPDM.Core.Services;

public enum LocalChangeKind
{
	Created,
	Updated,
	Deleted,
}

public sealed record LocalFileChange( string FullPath, LocalChangeKind Kind, bool IsDirectory = false );

/// <summary>Debounces and merges rapid OS file events per path before dispatching.</summary>
public sealed class LocalChangeBatcher( TimeSpan quiet )
{
	private readonly Dictionary<string, (LocalChangeKind? Kind, DateTime Due, bool IsDirectory)> _pending =
		new( PwaPaths.PathComparer );
	private readonly List<string> _dueKeys = [];

	public int PendingCount => this._pending.Count;

	public void Clear()
	{
		this._pending.Clear();
		this._dueKeys.Clear();
	}

	public void Add( string path, LocalChangeKind kind, DateTime now, bool isDirectory = false )
	{
		(LocalChangeKind? merged, bool knownDir) = this._pending.TryGetValue(
			path,
			out (LocalChangeKind? Kind, DateTime Due, bool IsDirectory) earlier )
			? (Merge( earlier.Kind, kind ), earlier.IsDirectory || isDirectory)
			: (( LocalChangeKind? )kind, isDirectory);
		this._pending[ path ] = (merged, now + quiet, knownDir);
	}

	public static LocalChangeKind? Merge( LocalChangeKind? earlier, LocalChangeKind later )
	{
		return (earlier, later) switch {
			(null, _ ) => later,
			(LocalChangeKind.Created, LocalChangeKind.Deleted ) => null,
			(LocalChangeKind.Created, _ ) => LocalChangeKind.Created,
			(LocalChangeKind.Updated, LocalChangeKind.Created ) => LocalChangeKind.Created,
			(LocalChangeKind.Deleted, LocalChangeKind.Created ) => LocalChangeKind.Updated,
			(_, LocalChangeKind.Deleted ) => LocalChangeKind.Deleted,
			_ => LocalChangeKind.Updated,
		};
	}

	public List<LocalFileChange> TakeDue( DateTime now )
	{
		if( this._pending.Count == 0 ) {
			return [];
		}
		this._dueKeys.Clear();
		List<LocalFileChange>? due = null;
		foreach( KeyValuePair<string, (LocalChangeKind? Kind, DateTime Due, bool IsDirectory)> entry in this._pending ) {
			if( entry.Value.Due > now ) {
				continue;
			}
			this._dueKeys.Add( entry.Key );
			if( entry.Value.Kind is { } kind ) {
				( due ??= [] ).Add( new LocalFileChange( entry.Key, kind, entry.Value.IsDirectory ) );
			}
		}
		foreach( string key in this._dueKeys ) {
			this._pending.Remove( key );
		}
		this._dueKeys.Clear();
		return due ?? [];
	}
}

public interface ILocalFileWatcher
{
	event Action<IReadOnlyList<LocalFileChange>>? Changed;
	event Action? Overflowed;
	void Watch( string? folder );
	IDisposable Suspend() => DisposeAction.NoOp;
}

/// <summary>Watches the local workspace folder and emits debounced change batches.</summary>
public sealed class LocalFileWatcher : ILocalFileWatcher, IDisposable, IAsyncDisposable
{
	private const int MaxScannedInNewFolder = 1000;
	private const int MaxPendingFolderScans = 64;
	internal const int MaxPendingChanges = 200;
	private const int OverflowCooldownMs = 1500;
	private const int BurstSettleMs = 800;
	private const int MaxRecoveryAttempts = 5;
	private static readonly TimeSpan s_quiet = TimeSpan.FromMilliseconds( 400 );

	private readonly Lock _gate = new();
	private readonly Lock _flushDispatchLock = new();
	private readonly LocalChangeBatcher _batcher = new( s_quiet );
	private readonly Timer _flush;
	private readonly Timer _burstSettle;
	private readonly Timer _recoveryTimer;
	private readonly CancellationTokenSource _disposeCts = new();
	private readonly ManualResetEventSlim _scanIdle = new( initialState: true );
	private readonly Channel<(string Path, long Generation)> _scanChannel =
		Channel.CreateBounded<(string Path, long Generation)>(
			new BoundedChannelOptions( MaxPendingFolderScans )
			{
				SingleReader = true,
				SingleWriter = false,
				AllowSynchronousContinuations = false,
				FullMode = BoundedChannelFullMode.DropWrite,
			} );
	private FileSystemWatcher? _watcher;
	private string? _folder;
	private string? _recoveryFolder;
	private Task? _scanWorkerTask;
	private long _watchGeneration;
	private bool _flushArmed;
	private bool _burstActive;
	private bool _trailingOverflowNeeded;
	private bool _disposed;
	private long _lastOverflowEmitTick = long.MinValue / 2;
	private int _consecutiveOverflows;
	private int _recoveryAttemptsRemaining;
	private int _recoveryDelayMs;
	private int _suspendCount;
	private int _scanThreadId;
	private int _workerResourceReleases;

	public event Action<IReadOnlyList<LocalFileChange>>? Changed;
	public event Action? Overflowed;

	public LocalFileWatcher()
	{
		this._flush = new Timer( _ => this.Flush(), null, Timeout.Infinite, Timeout.Infinite );
		this._burstSettle = new Timer( _ => this.EndBurst(), null, Timeout.Infinite, Timeout.Infinite );
		this._recoveryTimer = new Timer( _ => this.TryRecoverWatcher(), null, Timeout.Infinite, Timeout.Infinite );
	}

	private bool IsSuspended => Volatile.Read( ref this._suspendCount ) > 0;

	internal FileSystemWatcher? ActiveWatcher {
		get {
			lock( this._gate ) {
				return this._watcher;
			}
		}
	}

	internal bool IsBurstActive {
		get {
			lock( this._gate ) {
				return this._burstActive;
			}
		}
	}

	internal int ConsecutiveOverflows {
		get {
			lock( this._gate ) {
				return this._consecutiveOverflows;
			}
		}
	}

	public IDisposable Suspend()
	{
		lock( this._gate ) {
			if( Interlocked.Increment( ref this._suspendCount ) == 1 ) {
				if( this._watcher is not null ) {
					try {
						this._watcher.EnableRaisingEvents = false;
					} catch( ObjectDisposedException ex ) {
						HackLogger.Debug( "FileWatcher", $"Watcher was already disposed during suspend: {ex.Message}" );
					}
				}
				this.ResetBatchAndTimersLocked();
			}
		}
		return new DisposeAction( this.ResumeFromSuspend );
	}

	public void Watch( string? folder )
	{
		string? normalized = null;
		if( !string.IsNullOrWhiteSpace( folder ) ) {
			try {
				normalized = Path.GetFullPath( folder.Trim() );
			} catch( Exception e ) {
				HackLogger.Warn( "FileWatcher", $"Invalid watch folder '{folder}': {e.Message}", e );
				return;
			}
		}

		lock( this._gate ) {
			if( this._disposed || ( string.Equals( normalized, this._folder, PwaPaths.PathComparison ) && this._watcher is not null ) ) {
				return;
			}
			this.StopWatchingLocked();
			if( !string.IsNullOrEmpty( normalized ) ) {
				this.StartWatchingLocked( normalized, createIfMissing: true );
			}
		}
	}

	public static bool IsNoise( string path )
	{
		ReadOnlySpan<char> name = Path.GetFileName( path.AsSpan() );
		return name.IsEmpty
			|| name.StartsWith( "~$", StringComparison.Ordinal )
			|| name.StartsWith( ".~lock", StringComparison.Ordinal )
			|| name[ ^1 ] == '~'
			|| name.EndsWith( ".tmp", StringComparison.OrdinalIgnoreCase )
			|| name.EndsWith( ".swp", StringComparison.OrdinalIgnoreCase );
	}

	public void Dispose()
	{
		if( !this.BeginDispose( out Task? worker ) ) {
			return;
		}

		this.CancelWorkerToken();
		if( worker is null ) {
			this.DisposeWorkerResources();
			return;
		}

		if( Environment.CurrentManagedThreadId != Volatile.Read( ref this._scanThreadId ) ) {
			this._scanIdle.Wait();
		}
		this.ReleaseWorkerResources();
	}

	public async ValueTask DisposeAsync()
	{
		bool firstDispose = this.BeginDispose( out Task? worker );
		if( firstDispose ) {
			this.CancelWorkerToken();
		}

		if( worker is not null ) {
			await worker.ConfigureAwait( false );
		}

		if( firstDispose ) {
			if( worker is null ) {
				this.DisposeWorkerResources();
			} else {
				this.ReleaseWorkerResources();
			}
		}
	}

	private bool BeginDispose( out Task? worker )
	{
		lock( this._flushDispatchLock ) {
			lock( this._gate ) {
				worker = this._scanWorkerTask;
				if( this._disposed ) {
					return false;
				}
				this._disposed = true;
				this.StopWatchingLocked();
				this.ResetBatchAndTimersLocked();
				this._flush.Dispose();
				this._burstSettle.Dispose();
				this._recoveryTimer.Dispose();
				this._scanChannel.Writer.TryComplete();
				return true;
			}
		}
	}

	private void CancelWorkerToken()
	{
		try {
			this._disposeCts.Cancel();
		} catch( ObjectDisposedException ex ) {
			HackLogger.Debug( "FileWatcher", $"Worker cancellation token already disposed: {ex.Message}" );
		}
	}

	private void ReleaseWorkerResources()
	{
		if( Interlocked.Increment( ref this._workerResourceReleases ) == 2 ) {
			this.DisposeWorkerResources();
		}
	}

	private void DisposeWorkerResources()
	{
		this._disposeCts.Dispose();
		this._scanIdle.Dispose();
	}

	private void ResumeFromSuspend()
	{
		lock( this._gate ) {
			if( Interlocked.Decrement( ref this._suspendCount ) != 0 || this._disposed ) {
				return;
			}
			if( this._watcher is not null ) {
				try {
					this._watcher.EnableRaisingEvents = true;
					return;
				} catch( Exception e ) {
					HackLogger.Warn( "FileWatcher", $"Could not resume watcher for '{this._folder}': {e.Message}", e );
					this.DisposeWatcherLocked();
				}
			}
			if( !string.IsNullOrEmpty( this._folder ) ) {
				this.StartWatchingLocked( this._folder, createIfMissing: false );
			}
		}
	}

	private void StartWatchingLocked( string folder, bool createIfMissing )
	{
		FileSystemWatcher? watcher = null;
		try {
			if( createIfMissing ) {
				Directory.CreateDirectory( folder );
			} else if( !Directory.Exists( folder ) ) {
				return;
			}

			long gen = Interlocked.Increment( ref this._watchGeneration );
			watcher = new FileSystemWatcher( folder ) {
				IncludeSubdirectories = true,
				NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite
					| NotifyFilters.Size | NotifyFilters.Attributes | NotifyFilters.CreationTime,
				InternalBufferSize = 64 * 1024,
			};
			watcher.Created += ( _, e ) => this.HandlePathEvent( e.FullPath, LocalChangeKind.Created, gen );
			watcher.Changed += ( _, e ) => this.HandlePathEvent( e.FullPath, LocalChangeKind.Updated, gen );
			watcher.Deleted += ( _, e ) => this.HandlePathEvent( e.FullPath, LocalChangeKind.Deleted, gen );
			watcher.Renamed += ( _, e ) => this.HandleRenamedEvent( e.OldFullPath, e.FullPath, gen );
			watcher.Error += ( _, e ) => this.OnWatcherError( folder, watcher, e.GetException() );
			watcher.EnableRaisingEvents = !this.IsSuspended;
			this._watcher = watcher;
			this._folder = folder;
		} catch( Exception e ) {
			watcher?.Dispose();
			HackLogger.Warn( "FileWatcher", $"File watcher could not watch '{folder}': {e.Message}", e );
		}
	}

	private void HandleRenamedEvent( string oldPath, string newPath, long gen )
	{
		if( this.ShouldIgnoreEvent( gen ) ) {
			return;
		}
		bool isDir = Directory.Exists( newPath );
		this.Add( oldPath, LocalChangeKind.Deleted, isDir, gen );
		this.Add( newPath, LocalChangeKind.Created, isDir, gen );
		if( isDir ) {
			this.EnqueueFolderScan( newPath, gen );
		}
	}

	private void HandlePathEvent( string path, LocalChangeKind kind, long gen )
	{
		if( this.ShouldIgnoreEvent( gen ) ) {
			return;
		}
		bool isDir = kind != LocalChangeKind.Deleted && Directory.Exists( path );
		if( kind == LocalChangeKind.Updated && isDir ) {
			return;
		}
		this.Add( path, kind, isDir, gen );
		if( kind == LocalChangeKind.Created && isDir ) {
			this.EnqueueFolderScan( path, gen );
		}
	}

	private void EnqueueFolderScan( string path, long generation )
	{
		bool emitOverflowNow = false;
		lock( this._gate ) {
			if( this._disposed || this.IsSuspended || Volatile.Read( ref this._watchGeneration ) != generation ) {
				return;
			}

			this._scanWorkerTask ??= this.RunScanLoopAsync( this._disposeCts.Token );
			if( !this._scanChannel.Writer.TryWrite( (path, generation) ) ) {
				this.EnterBurstLocked( BurstSettleMs, out emitOverflowNow );
			}
		}

		if( emitOverflowNow ) {
			this.DispatchOverflowed();
		}
	}

	private async Task RunScanLoopAsync( CancellationToken cancellationToken )
	{
		try {
			while( await this._scanChannel.Reader.WaitToReadAsync( cancellationToken ).ConfigureAwait( false ) ) {
				while( this._scanChannel.Reader.TryRead( out (string Path, long Generation) item ) ) {
					if( cancellationToken.IsCancellationRequested ) {
						return;
					}

					this._scanIdle.Reset();
					Volatile.Write( ref this._scanThreadId, Environment.CurrentManagedThreadId );
					try {
						this.AddContentsOfNewFolder( item.Path, item.Generation, cancellationToken );
					} finally {
						Volatile.Write( ref this._scanThreadId, 0 );
						this._scanIdle.Set();
					}
				}
			}
		} catch( OperationCanceledException ) when( cancellationToken.IsCancellationRequested ) {
			// Expected shutdown cancellation during Dispose/DisposeAsync.
		} catch( Exception ex ) {
			HackLogger.Warn( "FileWatcher", $"File watcher folder scan loop failed: {ex.Message}", ex );
		} finally {
			this.ReleaseWorkerResources();
		}
	}

	internal void OnWatcherError( string folder, FileSystemWatcher failedWatcher, Exception ex )
	{
		bool suspended;
		bool emitOverflowNow = false;
		int recoveryDelayMs = 1000;
		lock( this._gate ) {
			if( this._disposed || !ReferenceEquals( this._watcher, failedWatcher ) ) {
				return;
			}
			suspended = this.IsSuspended;
			this.DisposeWatcherLocked();
			if( !suspended ) {
				this._consecutiveOverflows = Math.Min( this._consecutiveOverflows + 1, 4 );
				recoveryDelayMs = Math.Min( 3000, 1000 * ( 1 << Math.Min( this._consecutiveOverflows - 1, 2 ) ) );
				this.EnterBurstLocked( Math.Max( BurstSettleMs, recoveryDelayMs + 250 ), out emitOverflowNow );
				if( this._recoveryAttemptsRemaining == 0 ) {
					this._recoveryFolder = folder;
					this._recoveryAttemptsRemaining = MaxRecoveryAttempts;
					this._recoveryDelayMs = recoveryDelayMs;
					this._recoveryTimer.Change( recoveryDelayMs, Timeout.Infinite );
				}
			}
		}

		if( suspended ) {
			return;
		}
		if( emitOverflowNow ) {
			HackLogger.Warn( "FileWatcher",
				$"File watcher error for '{folder}': {ex.Message}; triggering resync and restarting watch", ex );
			this.DispatchOverflowed();
		}
	}

	private void TryRecoverWatcher()
	{
		try {
			lock( this._gate ) {
				if( this._disposed || this._recoveryAttemptsRemaining <= 0 ) {
					return;
				}
				string? folder = this._recoveryFolder;
				if( string.IsNullOrEmpty( folder )
					|| !string.Equals( this._folder, folder, PwaPaths.PathComparison )
					|| this._watcher is not null ) {
					this.CancelRecoveryLocked();
					return;
				}

				this._recoveryAttemptsRemaining--;
				if( !this.IsSuspended ) {
					this.StartWatchingLocked( folder, createIfMissing: false );
					if( this._watcher is not null ) {
						this.CancelRecoveryLocked();
						return;
					}
				}

				if( this._recoveryAttemptsRemaining > 0 ) {
					this._recoveryDelayMs = Math.Min( 3000, this._recoveryDelayMs * 2 );
					this._recoveryTimer.Change( this._recoveryDelayMs, Timeout.Infinite );
				} else {
					this.CancelRecoveryLocked();
				}
			}
		} catch( Exception ex ) {
			HackLogger.Warn( "FileWatcher", $"File watcher recovery attempt failed: {ex.Message}", ex );
		}
	}

	private bool ShouldIgnoreEvent( long generation )
	{
		return this.IsSuspended || Volatile.Read( ref this._watchGeneration ) != generation;
	}

	private void DisarmFlushLocked()
	{
		if( !this._flushArmed ) {
			return;
		}
		this._flushArmed = false;
		if( !this._disposed ) {
			this._flush.Change( Timeout.Infinite, Timeout.Infinite );
		}
	}

	private void CancelRecoveryLocked()
	{
		this._recoveryFolder = null;
		this._recoveryAttemptsRemaining = 0;
		this._recoveryDelayMs = 0;
		if( !this._disposed ) {
			this._recoveryTimer.Change( Timeout.Infinite, Timeout.Infinite );
		}
	}

	private void ResetBatchAndTimersLocked()
	{
		this._batcher.Clear();
		this._burstActive = false;
		this._trailingOverflowNeeded = false;
		this.DisarmFlushLocked();
		if( !this._disposed ) {
			this._burstSettle.Change( Timeout.Infinite, Timeout.Infinite );
		}
	}

	private void AddContentsOfNewFolder( string path, long generation, CancellationToken cancellationToken )
	{
		if( cancellationToken.IsCancellationRequested || this.ShouldIgnoreEvent( generation ) ) {
			return;
		}
		try {
			DirectoryInfo dir = new( path );
			if( !dir.Exists ) {
				return;
			}
			int scanned = 0;
			foreach( FileSystemInfo entry in dir.EnumerateFileSystemInfos( "*", FileOps.RecursiveEnumOptions ) ) {
				if( cancellationToken.IsCancellationRequested
					|| this.ShouldIgnoreEvent( generation )
					|| scanned++ >= MaxScannedInNewFolder ) {
					break;
				}
				bool isDir = ( entry.Attributes & FileAttributes.Directory ) != 0;
				this.Add( entry.FullName, LocalChangeKind.Created, isDir, generation );
			}
		} catch( Exception e ) when( e is IOException or UnauthorizedAccessException ) {
			HackLogger.Debug( "FileWatcher", $"Could not scan new folder '{path}': {e.Message}" );
		}
	}

	private void Add( string path, LocalChangeKind kind, bool isDirectory, long? expectedGeneration = null )
	{
		if( this.IsSuspended || IsNoise( path ) ) {
			return;
		}
		bool emitOverflowNow = false;
		lock( this._gate ) {
			if( this._disposed || this.IsSuspended
				|| ( expectedGeneration is long gen && Volatile.Read( ref this._watchGeneration ) != gen ) ) {
				return;
			}
			if( this._burstActive ) {
				this._trailingOverflowNeeded = true;
				this._burstSettle.Change( BurstSettleMs, Timeout.Infinite );
				return;
			}
			this._batcher.Add( path, kind, DateTime.UtcNow, isDirectory );
			if( this._batcher.PendingCount >= MaxPendingChanges ) {
				this.EnterBurstLocked( BurstSettleMs, out emitOverflowNow );
			} else if( !this._flushArmed ) {
				this._flushArmed = true;
				this._flush.Change( s_quiet / 2, s_quiet / 2 );
			}
		}
		if( emitOverflowNow ) {
			this.DispatchOverflowed();
		}
	}

	private void EnterBurstLocked( int settleMs, out bool emitOverflowNow )
	{
		this._batcher.Clear();
		this.DisarmFlushLocked();
		this._burstActive = true;
		long now = Environment.TickCount64;
		emitOverflowNow = now - this._lastOverflowEmitTick >= OverflowCooldownMs;
		if( emitOverflowNow ) {
			this._lastOverflowEmitTick = now;
		}
		this._trailingOverflowNeeded = !emitOverflowNow;
		this._burstSettle.Change( settleMs, Timeout.Infinite );
	}

	private void EndBurst()
	{
		lock( this._flushDispatchLock ) {
			bool emitOverflow = false;
			lock( this._gate ) {
				if( this._disposed || this.IsSuspended ) {
					return;
				}
				this._burstActive = false;
				this._consecutiveOverflows = 0;
				if( this._trailingOverflowNeeded ) {
					this._trailingOverflowNeeded = false;
					this._lastOverflowEmitTick = Environment.TickCount64;
					emitOverflow = true;
				}
			}
			if( emitOverflow ) {
				this.InvokeOverflowedUnderDispatchLock();
			}
		}
	}

	private void Flush()
	{
		lock( this._flushDispatchLock ) {
			List<LocalFileChange> due;
			lock( this._gate ) {
				if( this._disposed || this.IsSuspended || this._burstActive ) {
					return;
				}
				due = this._batcher.TakeDue( DateTime.UtcNow );
				if( this._batcher.PendingCount == 0 ) {
					this.DisarmFlushLocked();
				}
				this._consecutiveOverflows = 0;
			}
			if( due.Count > 0 ) {
				this.InvokeChangedUnderDispatchLock( due );
			}
		}
	}

	private void DispatchOverflowed()
	{
		lock( this._flushDispatchLock ) {
			lock( this._gate ) {
				if( this._disposed || this.IsSuspended ) {
					return;
				}
			}
			this.InvokeOverflowedUnderDispatchLock();
		}
	}

	private void InvokeChangedUnderDispatchLock( IReadOnlyList<LocalFileChange> due )
	{
		Action<IReadOnlyList<LocalFileChange>>? handler = this.Changed;
		if( handler is null ) {
			return;
		}

		foreach( Delegate subscriber in handler.GetInvocationList() ) {
			try {
				( ( Action<IReadOnlyList<LocalFileChange>> )subscriber )( due );
			} catch( Exception ex ) {
				HackLogger.Warn( "FileWatcher", $"File watcher Changed subscriber failed: {ex.Message}", ex );
			}
		}
	}

	private void InvokeOverflowedUnderDispatchLock()
	{
		Action? handler = this.Overflowed;
		if( handler is null ) {
			return;
		}

		foreach( Delegate subscriber in handler.GetInvocationList() ) {
			try {
				( ( Action )subscriber )();
			} catch( Exception ex ) {
				HackLogger.Warn( "FileWatcher", $"File watcher Overflowed subscriber failed: {ex.Message}", ex );
			}
		}
	}

	private void StopWatchingLocked()
	{
		Interlocked.Increment( ref this._watchGeneration );
		this.CancelRecoveryLocked();
		this.ResetBatchAndTimersLocked();
		this._consecutiveOverflows = 0;
		this.DisposeWatcherLocked();
		this._folder = null;
	}

	private void DisposeWatcherLocked()
	{
		FileSystemWatcher? watcher = this._watcher;
		this._watcher = null;
		if( watcher is null ) {
			return;
		}

		try {
			watcher.EnableRaisingEvents = false;
			watcher.Dispose();
		} catch( ObjectDisposedException ex ) {
			HackLogger.Debug( "FileWatcher", $"File watcher was already disposed: {ex.Message}" );
		} catch( Exception ex ) when( ex is IOException or InvalidOperationException or Win32Exception ) {
			HackLogger.Warn( "FileWatcher", $"Error disposing file watcher: {ex.Message}", ex );
		}
	}
}