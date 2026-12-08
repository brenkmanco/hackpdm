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

	public int PendingCount => _pending.Count;

	public void Clear()
	{
		_pending.Clear();
		_dueKeys.Clear();
	}

	public void Add( string path, LocalChangeKind kind, DateTime now, bool isDirectory = false )
	{
		(LocalChangeKind? merged, bool knownDir) = _pending.TryGetValue( path, out var earlier )
			? ( Merge( earlier.Kind, kind ), earlier.IsDirectory || isDirectory )
			: ( (LocalChangeKind?)kind, isDirectory );
		_pending[ path ] = ( merged, now + quiet, knownDir );
	}

	public static LocalChangeKind? Merge( LocalChangeKind? earlier, LocalChangeKind later ) => ( earlier, later ) switch
	{
		( null, _ ) => later,
		( LocalChangeKind.Created, LocalChangeKind.Deleted ) => null,
		( LocalChangeKind.Created, _ ) => LocalChangeKind.Created,
		( LocalChangeKind.Updated, LocalChangeKind.Created ) => LocalChangeKind.Created,
		( LocalChangeKind.Deleted, LocalChangeKind.Created ) => LocalChangeKind.Updated,
		( _, LocalChangeKind.Deleted ) => LocalChangeKind.Deleted,
		_ => LocalChangeKind.Updated,
	};

	public List<LocalFileChange> TakeDue( DateTime now )
	{
		if( _pending.Count == 0 )
			return [];
		_dueKeys.Clear();
		List<LocalFileChange>? due = null;
		foreach( var (path, (kind, dueAt, isDir)) in _pending )
		{
			if( dueAt > now )
				continue;
			_dueKeys.Add( path );
			if( kind is { } k )
				( due ??= [] ).Add( new( path, k, isDir ) );
		}
		foreach( string key in _dueKeys )
			_pending.Remove( key );
		_dueKeys.Clear();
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
public sealed class LocalFileWatcher : ILocalFileWatcher, IDisposable
{
	private const int MaxScannedInNewFolder = 1000;
	internal const int MaxPendingChanges = 200;
	private const int OverflowCooldownMs = 1500;
	private const int BurstSettleMs = 800;
	private const int MaxRecoveryAttempts = 5;
	private static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds( 400 );

	private readonly object _gate = new();
	private readonly object _flushDispatchLock = new();
	private readonly LocalChangeBatcher _batcher = new( Quiet );
	private readonly Timer _flush;
	private readonly Timer _burstSettle;
	private FileSystemWatcher? _watcher;
	private string? _folder;
	private long _watchGeneration;
	private bool _flushArmed;
	private bool _burstActive;
	private bool _trailingOverflowNeeded;
	private bool _disposed;
	private long _lastOverflowEmitTick = long.MinValue / 2;
	private int _consecutiveOverflows;
	private int _recoveryScheduled;
	private int _suspendCount;

	public event Action<IReadOnlyList<LocalFileChange>>? Changed;
	public event Action? Overflowed;

	public LocalFileWatcher()
	{
		_flush = new Timer( _ => Flush(), null, Timeout.Infinite, Timeout.Infinite );
		_burstSettle = new Timer( _ => EndBurst(), null, Timeout.Infinite, Timeout.Infinite );
	}

	private bool IsSuspended => Volatile.Read( ref _suspendCount ) > 0;

	public IDisposable Suspend()
	{
		lock( _gate )
		{
			if( Interlocked.Increment( ref _suspendCount ) == 1 )
			{
				if( _watcher is not null )
				{
					try
					{
						_watcher.EnableRaisingEvents = false;
					}
					catch( ObjectDisposedException )
					{
					}
				}
				ResetBatchAndTimersLocked();
			}
		}
		return new DisposeAction( ResumeFromSuspend );
	}

	public void Watch( string? folder )
	{
		string? normalized = null;
		if( !string.IsNullOrWhiteSpace( folder ) )
		{
			try
			{
				normalized = Path.GetFullPath( folder.Trim() );
			}
			catch( Exception e )
			{
				HackLogger.Warn( "FileWatcher", $"Invalid watch folder '{folder}': {e.Message}", e );
				return;
			}
		}

		lock( _gate )
		{
			if( _disposed || ( string.Equals( normalized, _folder, PwaPaths.PathComparison ) && _watcher is not null ) )
				return;
			StopWatchingLocked();
			if( !string.IsNullOrEmpty( normalized ) )
				StartWatchingLocked( normalized, createIfMissing: true );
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
		lock( _gate )
		{
			if( _disposed )
				return;
			_disposed = true;
			StopWatchingLocked();
			ResetBatchAndTimersLocked();
			_flush.Dispose();
			_burstSettle.Dispose();
		}
	}

	internal void SimulateChangeForTest( string path, LocalChangeKind kind, bool isDirectory = false )
		=> Add( path, kind, isDirectory );

	private void ResumeFromSuspend()
	{
		lock( _gate )
		{
			if( Interlocked.Decrement( ref _suspendCount ) != 0 || _disposed )
				return;
			if( _watcher is not null )
			{
				try
				{
					_watcher.EnableRaisingEvents = true;
					return;
				}
				catch( Exception e )
				{
					HackLogger.Warn( "FileWatcher", $"Could not resume watcher for '{_folder}': {e.Message}", e );
					DisposeWatcherLocked();
				}
			}
			if( !string.IsNullOrEmpty( _folder ) )
				StartWatchingLocked( _folder, createIfMissing: false );
		}
	}

	private void StartWatchingLocked( string folder, bool createIfMissing )
	{
		FileSystemWatcher? watcher = null;
		try
		{
			if( createIfMissing )
				Directory.CreateDirectory( folder );
			else if( !Directory.Exists( folder ) )
				return;

			long gen = Interlocked.Increment( ref _watchGeneration );
			watcher = new( folder )
			{
				IncludeSubdirectories = true,
				NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite
					| NotifyFilters.Size | NotifyFilters.Attributes | NotifyFilters.CreationTime,
				InternalBufferSize = 64 * 1024,
			};
			watcher.Created += ( _, e ) => HandlePathEvent( e.FullPath, LocalChangeKind.Created, gen );
			watcher.Changed += ( _, e ) => HandlePathEvent( e.FullPath, LocalChangeKind.Updated, gen );
			watcher.Deleted += ( _, e ) => HandlePathEvent( e.FullPath, LocalChangeKind.Deleted, gen );
			watcher.Renamed += ( _, e ) => HandleRenamedEvent( e.OldFullPath, e.FullPath, gen );
			watcher.Error += ( _, e ) => OnWatcherError( folder, watcher, e.GetException() );
			watcher.EnableRaisingEvents = !IsSuspended;
			_watcher = watcher;
			_folder = folder;
		}
		catch( Exception e )
		{
			watcher?.Dispose();
			HackLogger.Warn( "FileWatcher", $"File watcher could not watch '{folder}': {e.Message}", e );
		}
	}

	private void HandleRenamedEvent( string oldPath, string newPath, long gen )
	{
		if( ShouldIgnoreEvent( gen ) )
			return;
		bool isDir = Directory.Exists( newPath );
		Add( oldPath, LocalChangeKind.Deleted, isDir, gen );
		Add( newPath, LocalChangeKind.Created, isDir, gen );
		if( isDir )
			_ = Task.Run( () => AddContentsOfNewFolder( newPath, gen ) );
	}

	private void HandlePathEvent( string path, LocalChangeKind kind, long gen )
	{
		if( ShouldIgnoreEvent( gen ) )
			return;
		bool isDir = kind != LocalChangeKind.Deleted && Directory.Exists( path );
		if( kind == LocalChangeKind.Updated && isDir )
			return;
		Add( path, kind, isDir, gen );
		if( kind == LocalChangeKind.Created && isDir )
			_ = Task.Run( () => AddContentsOfNewFolder( path, gen ) );
	}

	private void OnWatcherError( string folder, FileSystemWatcher failedWatcher, Exception ex )
	{
		bool suspended;
		bool shouldRecover = false;
		bool emitOverflowNow = false;
		int recoveryDelayMs = 1000;
		lock( _gate )
		{
			suspended = IsSuspended;
			if( !_disposed && ReferenceEquals( _watcher, failedWatcher ) )
			{
				DisposeWatcherLocked();
				shouldRecover = !suspended;
			}
			if( !suspended && !_disposed )
			{
				_consecutiveOverflows = Math.Min( _consecutiveOverflows + 1, 4 );
				recoveryDelayMs = Math.Min( 3000, 1000 * ( 1 << Math.Min( _consecutiveOverflows - 1, 2 ) ) );
				EnterBurstLocked( Math.Max( BurstSettleMs, recoveryDelayMs + 250 ), out emitOverflowNow );
			}
		}

		if( suspended )
			return;
		if( emitOverflowNow )
		{
			HackLogger.Warn( "FileWatcher",
				$"File watcher error for '{folder}': {ex.Message}; triggering resync and restarting watch", ex );
			Overflowed?.Invoke();
		}
		if( shouldRecover && Interlocked.Exchange( ref _recoveryScheduled, 1 ) == 0 )
			_ = Task.Run( () => RecoverWatcherAsync( folder, recoveryDelayMs ) );
	}

	private async Task RecoverWatcherAsync( string folder, int delayMs )
	{
		try
		{
			for( int attempt = 0; attempt < MaxRecoveryAttempts; attempt++ )
			{
				await Task.Delay( delayMs ).ConfigureAwait( false );
				lock( _gate )
				{
					if( _disposed || !string.Equals( _folder, folder, PwaPaths.PathComparison ) || _watcher is not null )
						return;
					if( !IsSuspended )
					{
						StartWatchingLocked( folder, createIfMissing: false );
						if( _watcher is not null )
							return;
					}
				}
				delayMs = Math.Min( 3000, delayMs * 2 );
			}
		}
		finally
		{
			Interlocked.Exchange( ref _recoveryScheduled, 0 );
		}
	}

	private bool ShouldIgnoreEvent( long generation )
		=> IsSuspended || Volatile.Read( ref _watchGeneration ) != generation;

	private void DisarmFlushLocked()
	{
		if( !_flushArmed )
			return;
		_flushArmed = false;
		if( !_disposed )
			_flush.Change( Timeout.Infinite, Timeout.Infinite );
	}

	private void ResetBatchAndTimersLocked()
	{
		_batcher.Clear();
		_burstActive = false;
		_trailingOverflowNeeded = false;
		DisarmFlushLocked();
		if( !_disposed )
			_burstSettle.Change( Timeout.Infinite, Timeout.Infinite );
	}

	private void AddContentsOfNewFolder( string path, long generation )
	{
		if( ShouldIgnoreEvent( generation ) )
			return;
		try
		{
			DirectoryInfo dir = new( path );
			if( !dir.Exists )
				return;
			int scanned = 0;
			foreach( FileSystemInfo entry in dir.EnumerateFileSystemInfos( "*", FileOps.RecursiveEnumOptions ) )
			{
				if( ShouldIgnoreEvent( generation ) || scanned++ >= MaxScannedInNewFolder )
					break;
				bool isDir = ( entry.Attributes & FileAttributes.Directory ) != 0;
				Add( entry.FullName, LocalChangeKind.Created, isDir, generation );
			}
		}
		catch( Exception e ) when( e is IOException or UnauthorizedAccessException )
		{
		}
	}

	private void Add( string path, LocalChangeKind kind, bool isDirectory, long? expectedGeneration = null )
	{
		if( IsSuspended || IsNoise( path ) )
			return;
		bool emitOverflowNow = false;
		lock( _gate )
		{
			if( _disposed || IsSuspended
				|| ( expectedGeneration is long gen && Volatile.Read( ref _watchGeneration ) != gen ) )
				return;
			if( _burstActive )
			{
				_trailingOverflowNeeded = true;
				_burstSettle.Change( BurstSettleMs, Timeout.Infinite );
				return;
			}
			_batcher.Add( path, kind, DateTime.UtcNow, isDirectory );
			if( _batcher.PendingCount >= MaxPendingChanges )
				EnterBurstLocked( BurstSettleMs, out emitOverflowNow );
			else if( !_flushArmed )
			{
				_flushArmed = true;
				_flush.Change( Quiet / 2, Quiet / 2 );
			}
		}
		if( emitOverflowNow )
			Overflowed?.Invoke();
	}

	private void EnterBurstLocked( int settleMs, out bool emitOverflowNow )
	{
		_batcher.Clear();
		DisarmFlushLocked();
		_burstActive = true;
		long now = Environment.TickCount64;
		emitOverflowNow = now - _lastOverflowEmitTick >= OverflowCooldownMs;
		if( emitOverflowNow )
			_lastOverflowEmitTick = now;
		_trailingOverflowNeeded = !emitOverflowNow;
		_burstSettle.Change( settleMs, Timeout.Infinite );
	}

	private void EndBurst()
	{
		bool emitOverflow = false;
		lock( _gate )
		{
			if( _disposed || IsSuspended )
				return;
			_burstActive = false;
			_consecutiveOverflows = 0;
			if( _trailingOverflowNeeded )
			{
				_trailingOverflowNeeded = false;
				_lastOverflowEmitTick = Environment.TickCount64;
				emitOverflow = true;
			}
		}
		if( emitOverflow )
			Overflowed?.Invoke();
	}

	private void Flush()
	{
		lock( _flushDispatchLock )
		{
			List<LocalFileChange> due;
			lock( _gate )
			{
				if( _disposed || IsSuspended || _burstActive )
					return;
				due = _batcher.TakeDue( DateTime.UtcNow );
				if( _batcher.PendingCount == 0 )
					DisarmFlushLocked();
				_consecutiveOverflows = 0;
			}
			if( due.Count > 0 )
				Changed?.Invoke( due );
		}
	}

	private void StopWatchingLocked()
	{
		Interlocked.Increment( ref _watchGeneration );
		_batcher.Clear();
		DisposeWatcherLocked();
		_folder = null;
	}

	private void DisposeWatcherLocked()
	{
		try
		{
			_watcher?.Dispose();
		}
		catch
		{
		}
		_watcher = null;
	}
}
