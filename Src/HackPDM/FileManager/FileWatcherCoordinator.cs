using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Common;
using HackPDM.Core.Configuration;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;

namespace HackPDM.FileManager;

/// <summary>
/// Coordinates local file watcher queuing, cooldown coalescing, directory/entry classification,
/// and incremental live-row batch updates for <see cref="HackFileManagerViewModel"/>.
/// </summary>
internal sealed class FileWatcherCoordinator : IDisposable
{
	private const int MaxSingleRowUpdates = 25;
	private const int BulkReloadChangeThreshold = 200;
	private const int TreeUpdateCooldownMs = 50;
	private const int OverflowRefreshCooldownMs = 500;

	private readonly FileManagerState _state;
	private readonly IEntryListService _entryList;
	private readonly ILocalFileWatcher _localFiles;
	private readonly CancellationTokenSource _pageCancellation;
	private readonly Lock _treeLock;
	private readonly SemaphoreSlim _localChangesGate = new( 1, 1 );
	private readonly Lock _watcherQueueGate = new();
	private readonly Dictionary<string, LocalFileChange> _queuedWatcherChanges = new( PwaPaths.PathComparer );
	private readonly Timer _watcherCooldownTimer;
	private readonly List<LocalFileChange> _pendingChangesDuringLoad = [];

	private readonly Func<bool> _isDisposed;
	private readonly Func<bool> _isListLoaded;
	private readonly Func<string?> _getLastSelectedNodePath;
	private readonly Action<string?> _setLastSelectedNodePath;
	private readonly Func<DirectoryRef?> _getSelectedDirectory;
	private readonly Func<bool> _getShowInactive;
	private readonly Func<int> _getEntriesLoadGeneration;
	private readonly Func<IReadOnlyList<EntryRow>> _getEntriesSnapshot;
	private readonly Action<IReadOnlyList<EntryRow>> _replaceEntries;
	private readonly Action<EntryListResult, List<EntryRow>, List<EntryRow>, int> _applyEntryLabels;
	private readonly Action<bool> _setIsEmptyDirectory;
	private readonly Action<FileManagerRefresh> _requestRefresh;
	private readonly Func<DirectoryNode, Task>? _onTreeChanged;
	private readonly Action<string, LocalChangeKind>? _onFolderChanged;
	private readonly Action<bool>? _onLiveBatchApplying;
	private readonly Action<IReadOnlyDictionary<EntryRow, EntryRow?>>? _onRowsReplaced;
	private readonly Action? _onGroupingChanged;

	private bool _subscribed;
	private bool _queuedWatcherOverflow;
	private bool _watcherDrainScheduled;
	private bool _watcherScheduledForOverflow;
	private bool _watcherDrainRunning;
	private long _lastTreePushTick = long.MinValue / 2;

	public FileWatcherCoordinator(
		FileManagerState state,
		IEntryListService entryList,
		ILocalFileWatcher localFiles,
		CancellationTokenSource pageCancellation,
		Lock treeLock,
		Func<bool> isDisposed,
		Func<bool> isListLoaded,
		Func<string?> getLastSelectedNodePath,
		Action<string?> setLastSelectedNodePath,
		Func<DirectoryRef?> getSelectedDirectory,
		Func<bool> getShowInactive,
		Func<int> getEntriesLoadGeneration,
		Func<IReadOnlyList<EntryRow>> getEntriesSnapshot,
		Action<IReadOnlyList<EntryRow>> replaceEntries,
		Action<EntryListResult, List<EntryRow>, List<EntryRow>, int> applyEntryLabels,
		Action<bool> setIsEmptyDirectory,
		Action<FileManagerRefresh> requestRefresh,
		Func<DirectoryNode, Task>? onTreeChanged,
		Action<string, LocalChangeKind>? onFolderChanged,
		Action<bool>? onLiveBatchApplying,
		Action<IReadOnlyDictionary<EntryRow, EntryRow?>>? onRowsReplaced,
		Action? onGroupingChanged )
	{
		_state = state;
		_entryList = entryList;
		_localFiles = localFiles;
		_pageCancellation = pageCancellation;
		_treeLock = treeLock;
		_isDisposed = isDisposed;
		_isListLoaded = isListLoaded;
		_getLastSelectedNodePath = getLastSelectedNodePath;
		_setLastSelectedNodePath = setLastSelectedNodePath;
		_getSelectedDirectory = getSelectedDirectory;
		_getShowInactive = getShowInactive;
		_getEntriesLoadGeneration = getEntriesLoadGeneration;
		_getEntriesSnapshot = getEntriesSnapshot;
		_replaceEntries = replaceEntries;
		_applyEntryLabels = applyEntryLabels;
		_setIsEmptyDirectory = setIsEmptyDirectory;
		_requestRefresh = requestRefresh;
		_onTreeChanged = onTreeChanged;
		_onFolderChanged = onFolderChanged;
		_onLiveBatchApplying = onLiveBatchApplying;
		_onRowsReplaced = onRowsReplaced;
		_onGroupingChanged = onGroupingChanged;

		_watcherCooldownTimer = new Timer( _ => UiDispatcher.Post( () => _ = DrainWatcherQueueAsync() ), null, Timeout.Infinite, Timeout.Infinite );
	}

	public void StartWatchingAsync( string vaultPath )
	{
		if( !_subscribed && !_isDisposed() )
		{
			_subscribed = true;
			_localFiles.Changed += OnLocalFilesChanged;
			_localFiles.Overflowed += OnLocalChangesLost;
		}
		CancellationToken token = _pageCancellation.Token;
		_ = Task.Run( () =>
		{
			if( !token.IsCancellationRequested && !_isDisposed() )
				_localFiles.Watch( vaultPath );
		}, token );
	}

	public void ClearPendingDuringLoad() => _pendingChangesDuringLoad.Clear();

	public void ReplayPendingDuringLoadIfAny()
	{
		if( _pendingChangesDuringLoad.Count == 0 )
			return;
		List<LocalFileChange> replay = [ .. _pendingChangesDuringLoad ];
		_pendingChangesDuringLoad.Clear();
		_ = ApplyLocalChangesAsync( replay );
	}

	private void OnLocalFilesChanged( IReadOnlyList<LocalFileChange> batch )
	{
		if( _isDisposed() || batch.Count == 0 )
			return;
		lock( _watcherQueueGate )
		{
			if( _isDisposed() )
				return;
			if( !_queuedWatcherOverflow )
			{
				if( batch.Count > BulkReloadChangeThreshold || _queuedWatcherChanges.Count + batch.Count > BulkReloadChangeThreshold )
				{
					_queuedWatcherChanges.Clear();
					_queuedWatcherOverflow = true;
				}
				else
				{
					for( int i = 0; i < batch.Count; i++ )
						WatcherBatchPolicy.MergeQueuedChange( _queuedWatcherChanges, batch[ i ] );
				}
			}
			ScheduleWatcherDrainLocked();
		}
	}

	private void OnLocalChangesLost()
	{
		if( _isDisposed() )
			return;
		lock( _watcherQueueGate )
		{
			if( _isDisposed() )
				return;
			_queuedWatcherChanges.Clear();
			_queuedWatcherOverflow = true;
			ScheduleWatcherDrainLocked();
		}
	}

	private void ScheduleWatcherDrainLocked()
	{
		if( _watcherDrainRunning || ( !_queuedWatcherOverflow && _queuedWatcherChanges.Count == 0 ) )
			return;

		if( _watcherDrainScheduled )
		{
			if( _queuedWatcherOverflow && !_watcherScheduledForOverflow )
			{
				_watcherScheduledForOverflow = true;
				if( UiDispatcher.Current is not InlineUiDispatcher )
				{
					long remainingMs = OverflowRefreshCooldownMs - ( Environment.TickCount64 - _lastTreePushTick );
					if( remainingMs > 0 )
						_watcherCooldownTimer.Change( (int)remainingMs, Timeout.Infinite );
				}
			}
			return;
		}

		_watcherDrainScheduled = true;
		_watcherScheduledForOverflow = _queuedWatcherOverflow;
		if( UiDispatcher.Current is InlineUiDispatcher )
		{
			UiDispatcher.Post( () => _ = DrainWatcherQueueAsync() );
			return;
		}

		int cooldownMs = _queuedWatcherOverflow ? OverflowRefreshCooldownMs : TreeUpdateCooldownMs;
		long elapsed = Environment.TickCount64 - _lastTreePushTick;
		if( elapsed >= cooldownMs )
			UiDispatcher.Post( () => _ = DrainWatcherQueueAsync() );
		else
			_watcherCooldownTimer.Change( (int)( cooldownMs - elapsed ), Timeout.Infinite );
	}

	private async Task DrainWatcherQueueAsync()
	{
		if( _isDisposed() )
			return;

		bool overflow;
		List<LocalFileChange>? batch = null;
		lock( _watcherQueueGate )
		{
			if( _isDisposed() || _watcherDrainRunning )
			{
				_watcherDrainScheduled = false;
				_watcherScheduledForOverflow = false;
				return;
			}
			overflow = _queuedWatcherOverflow;
			if( overflow && UiDispatcher.Current is not InlineUiDispatcher )
			{
				long remainingMs = OverflowRefreshCooldownMs - ( Environment.TickCount64 - _lastTreePushTick );
				if( remainingMs > 0 )
				{
					_watcherDrainScheduled = true;
					_watcherScheduledForOverflow = true;
					_watcherCooldownTimer.Change( (int)remainingMs, Timeout.Infinite );
					return;
				}
			}
			_watcherDrainScheduled = false;
			_watcherScheduledForOverflow = false;
			_queuedWatcherOverflow = false;
			if( !overflow && _queuedWatcherChanges.Count > 0 )
			{
				batch = [ .. _queuedWatcherChanges.Values ];
				_queuedWatcherChanges.Clear();
			}
			if( !overflow && batch is null )
				return;
			_watcherDrainRunning = true;
		}

		try
		{
			if( overflow )
				_requestRefresh( FileManagerRefresh.All );
			else if( batch is not null )
				await ApplyLocalChangesAsync( batch );
		}
		catch( Exception ex )
		{
			HackLogger.Error( "FileManager", $"Draining local file changes failed: {ex.Message}", ex );
		}
		finally
		{
			lock( _watcherQueueGate )
			{
				_lastTreePushTick = Environment.TickCount64;
				_watcherDrainRunning = false;
				if( !_isDisposed() && ( _queuedWatcherOverflow || _queuedWatcherChanges.Count > 0 ) )
					ScheduleWatcherDrainLocked();
			}
		}
	}

	public async Task ApplyLocalChangesAsync( IReadOnlyList<LocalFileChange> batch )
	{
		if( _isDisposed() || batch.Count == 0 )
			return;
		if( batch.Count > BulkReloadChangeThreshold )
		{
			_requestRefresh( FileManagerRefresh.All );
			return;
		}
		bool entered = false;
		try
		{
			await _localChangesGate.WaitAsync( _pageCancellation.Token );
			entered = true;
			if( _isDisposed() )
				return;

			bool listLoaded = _isListLoaded();
			string? activeFolder = _getLastSelectedNodePath();
			string? listed = listLoaded ? activeFolder : null;
			bool entriesLoading = !listLoaded && activeFolder is not null;
			DirectoryNode? treeSnapshot = _state.Tree;

			ClassifiedWatcherBatch classified = await Task.Run(
				() => WatcherBatchPolicy.ClassifyChanges( batch, listed, activeFolder, treeSnapshot, _treeLock, entriesLoading ),
				_pageCancellation.Token );

			if( _isDisposed() )
				return;

			if( classified.Pending.Count > 0 )
			{
				if( _isListLoaded() && PwaPaths.SameTreePath( _getLastSelectedNodePath(), activeFolder ) )
				{
					listed ??= _getLastSelectedNodePath();
					classified.Here.AddRange( classified.Pending );
				}
				else if( !_isListLoaded() )
				{
					_pendingChangesDuringLoad.AddRange( classified.Pending );
				}
			}

			if( classified.FallbackSelectedPath is not null )
				_setLastSelectedNodePath( classified.FallbackSelectedPath );

			if( classified.TreeChanged && treeSnapshot is not null && !_isDisposed() && _onTreeChanged is { } treeHandler )
				await treeHandler( treeSnapshot );

			foreach( var (folder, kind) in classified.Elsewhere )
				_onFolderChanged?.Invoke( folder, kind );

			if( classified.ReloadCurrentEntries || classified.Here.Count > MaxSingleRowUpdates )
			{
				_requestRefresh( FileManagerRefresh.Entries );
				return;
			}
			if( classified.Here.Count == 0 || listed is null )
				return;

			Dictionary<string, string> uniquePathsByName = new( PwaPaths.PathComparer );
			foreach( LocalFileChange change in classified.Here )
				uniquePathsByName[ Path.GetFileName( change.FullPath ) ] = change.FullPath;

			int generation = _getEntriesLoadGeneration();
			List<EntryRow> currentEntries = [ .. _getEntriesSnapshot() ];
			var sort = _state.Sort;

			var batchUpdate = await Task.Run(
				() => BuildLiveBatchAsync( currentEntries, uniquePathsByName, sort, _pageCancellation.Token ),
				_pageCancellation.Token );

			if( _isDisposed() || !_isListLoaded() || !PwaPaths.SameTreePath( _getLastSelectedNodePath(), listed ) || generation != _getEntriesLoadGeneration() )
				return;
			if( !batchUpdate.Changed || batchUpdate.Result is null )
				return;

			_onLiveBatchApplying?.Invoke( true );
			try
			{
				_replaceEntries( batchUpdate.Result.Rows );
				_state.RememberEntries( _getLastSelectedNodePath(), _getShowInactive(), batchUpdate.Result );
				_applyEntryLabels( batchUpdate.Result, batchUpdate.LocalPending!, batchUpdate.RemotePending!, batchUpdate.ModifiedCount );
				_setIsEmptyDirectory( _isListLoaded() && _getSelectedDirectory() is not null && batchUpdate.Result.Rows.Count == 0 );
				_onRowsReplaced?.Invoke( batchUpdate.Replacements! );
				_onGroupingChanged?.Invoke();
			}
			finally
			{
				_onLiveBatchApplying?.Invoke( false );
			}
		}
		catch( OperationCanceledException ) { }
		catch( ObjectDisposedException ) { }
		catch( Exception e )
		{
			HackLogger.Error( "FileManager", $"Live file update failed: {e.Message}", e );
		}
		finally
		{
			if( entered )
			{
				try { _localChangesGate.Release(); }
				catch( ObjectDisposedException ) { }
			}
		}
	}

	private async Task<(
		bool Changed,
		EntryListResult? Result,
		List<EntryRow>? LocalPending,
		List<EntryRow>? RemotePending,
		int ModifiedCount,
		Dictionary<EntryRow, EntryRow?>? Replacements)> BuildLiveBatchAsync(
		List<EntryRow> currentEntries,
		Dictionary<string, string> uniquePathsByName,
		(string Field, bool Descending)? sort,
		CancellationToken token )
	{
		// S3-17: case-sensitive on Linux, case-insensitive on Windows
		Dictionary<string, int> indexByName = WatcherBatchPolicy.BuildNameIndex( currentEntries );

		List<(int ExistingIndex, EntryRow? OldRow, string LocalPath)> workItems = new( uniquePathsByName.Count );
		foreach( var (fileName, localPath) in uniquePathsByName )
		{
			int idx = indexByName.TryGetValue( fileName, out int foundIdx ) ? foundIdx : -1;
			EntryRow? old = idx >= 0 ? currentEntries[ idx ] : null;
			workItems.Add( (idx, old, localPath) );
		}

		EntryRow?[] refreshedRows = new EntryRow?[ workItems.Count ];
		await Parallel.ForEachAsync(
			Enumerable.Range( 0, workItems.Count ),
			new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp( workItems.Count, 1, 8 ), CancellationToken = token },
			async ( i, ct ) =>
			{
				refreshedRows[ i ] = await _entryList.RefreshRowAsync( workItems[ i ].OldRow, workItems[ i ].LocalPath, filterUnknownTypes: true, ct ).ConfigureAwait( false );
			} );

		token.ThrowIfCancellationRequested();

		Dictionary<EntryRow, EntryRow?> replacements = [];
		HashSet<int> removedIndices = [];
		List<EntryRow> addedRows = [];
		bool changed = false;

		for( int i = 0; i < workItems.Count; i++ )
		{
			var (idx, oldRow, _) = workItems[ i ];
			EntryRow? nextRow = refreshedRows[ i ];
			if( nextRow is null )
			{
				if( idx < 0 )
					continue;
				removedIndices.Add( idx );
				replacements[ oldRow! ] = null;
				changed = true;
			}
			else if( idx >= 0 )
			{
				currentEntries[ idx ] = nextRow;
				replacements[ oldRow! ] = nextRow;
				changed = true;
			}
			else
			{
				addedRows.Add( nextRow );
				changed = true;
			}
		}

		if( !changed )
			return default;

		List<EntryRow> updatedRows = new( currentEntries.Count - removedIndices.Count + addedRows.Count );
		for( int i = 0; i < currentEntries.Count; i++ )
		{
			if( !removedIndices.Contains( i ) )
				updatedRows.Add( currentEntries[ i ] );
		}
		updatedRows.AddRange( addedRows );

		if( sort is var (field, descending) && EntryRowKeys.TryGetSortKey( field, out var sortKey ) )
			updatedRows = EntryListPresentationLogic.SortRows( updatedRows, sortKey, descending );

		int remoteCount = 0;
		int localOnlyCount = 0;
		int localAndRemoteCount = 0;
		for( int i = 0; i < updatedRows.Count; i++ )
		{
			EntryRow r = updatedRows[ i ];
			if( r.Id is > 0 )
				remoteCount++;
			if( r.ReprType == EntryReprType.Local )
				localOnlyCount++;
			else if( r.ReprType == EntryReprType.Both )
				localAndRemoteCount++;
		}

		EntryListResult result = new( updatedRows, remoteCount, localOnlyCount, localAndRemoteCount );
		var (localPending, remotePending, modifiedCount) = EntryListPresentationLogic.CollectChangeBuckets( updatedRows );
		return (true, result, localPending, remotePending, modifiedCount, replacements);
	}

	public void Dispose()
	{
		if( _subscribed )
		{
			_subscribed = false;
			_localFiles.Changed -= OnLocalFilesChanged;
			_localFiles.Overflowed -= OnLocalChangesLost;
		}
		lock( _watcherQueueGate )
		{
			_queuedWatcherChanges.Clear();
			_queuedWatcherOverflow = false;
			_watcherDrainScheduled = false;
			_watcherScheduledForOverflow = false;
			_watcherCooldownTimer.Dispose();
		}
		_localChangesGate.Dispose();
	}
}
