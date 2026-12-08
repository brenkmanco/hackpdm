using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.Infrastructure;

namespace HackPDM.FileManager;

public sealed partial class HackFileManagerViewModel
{
	private const int MaxSingleRowUpdates = 25;
	private const int BulkReloadChangeThreshold = 200;
	private const int TreeUpdateCooldownMs = 50;
	private const int OverflowRefreshCooldownMs = 500;

	private readonly SemaphoreSlim _localChangesGate = new( 1, 1 );
	private readonly Lock _watcherQueueGate = new();
	private readonly Dictionary<string, LocalFileChange> _queuedWatcherChanges = new( PwaPaths.PathComparer );
	private readonly List<LocalFileChange> _pendingChangesDuringLoad = [];
	private Timer _watcherCooldownTimer = null!;

	private bool _watcherSubscribed;
	private bool _queuedWatcherOverflow;
	private bool _watcherDrainScheduled;
	private bool _watcherScheduledForOverflow;
	private bool _watcherDrainRunning;
	private long _lastTreePushTick = long.MinValue / 2;

	private void InitializeWatcher()
		=> _watcherCooldownTimer = new Timer(
			static s => UiDispatcher.Post( () => _ = ( (HackFileManagerViewModel)s! ).DrainWatcherQueueAsync() ),
			this,
			Timeout.Infinite,
			Timeout.Infinite );

	private void StartWatchingVault( string vaultPath )
	{
		if( !_watcherSubscribed && !IsDisposed )
		{
			_watcherSubscribed = true;
			_localFiles.Changed += OnLocalFilesChanged;
			_localFiles.Overflowed += OnLocalChangesLost;
		}
		CancellationToken token = _pageCancellation.Token;
		_ = Task.Run( () =>
		{
			if( !token.IsCancellationRequested && !IsDisposed )
				_localFiles.Watch( vaultPath );
		}, token );
	}

	private void DisposeWatcher()
	{
		if( _watcherSubscribed )
		{
			_watcherSubscribed = false;
			_localFiles.Changed -= OnLocalFilesChanged;
			_localFiles.Overflowed -= OnLocalChangesLost;
		}
		lock( _watcherQueueGate )
		{
			_queuedWatcherChanges.Clear();
			_queuedWatcherOverflow = _watcherDrainScheduled = _watcherScheduledForOverflow = false;
			_watcherCooldownTimer.Dispose();
		}
		_localChangesGate.Dispose();
	}

	private void ReplayPendingDuringLoadIfAny()
	{
		if( _pendingChangesDuringLoad.Count == 0 )
			return;
		List<LocalFileChange> replay = [ .. _pendingChangesDuringLoad ];
		_pendingChangesDuringLoad.Clear();
		_ = ApplyLocalChangesAsync( replay );
	}

	private void OnLocalFilesChanged( IReadOnlyList<LocalFileChange> batch )
	{
		if( IsDisposed || batch.Count == 0 )
			return;
		lock( _watcherQueueGate )
		{
			if( IsDisposed )
				return;
			if( !_queuedWatcherOverflow )
			{
				if( batch.Count > BulkReloadChangeThreshold || _queuedWatcherChanges.Count + batch.Count > BulkReloadChangeThreshold )
				{
					MarkOverflowLocked();
				}
				else
				{
					for( int i = 0; i < batch.Count; i++ )
						WatcherRules.MergeQueuedChange( _queuedWatcherChanges, batch[ i ] );
				}
			}
			ScheduleWatcherDrainLocked();
		}
	}

	private void OnLocalChangesLost()
	{
		if( IsDisposed )
			return;
		lock( _watcherQueueGate )
		{
			if( IsDisposed )
				return;
			MarkOverflowLocked();
			ScheduleWatcherDrainLocked();
		}
	}

	private void MarkOverflowLocked()
	{
		_queuedWatcherChanges.Clear();
		_queuedWatcherOverflow = true;
	}

	private bool TryArmCooldownLocked( bool overflow )
	{
		if( UiDispatcher.Current is InlineUiDispatcher )
			return false;
		long remainingMs = ( overflow ? OverflowRefreshCooldownMs : TreeUpdateCooldownMs ) - ( Environment.TickCount64 - _lastTreePushTick );
		if( remainingMs <= 0 )
			return false;
		_watcherDrainScheduled = true;
		_watcherScheduledForOverflow = overflow;
		_watcherCooldownTimer.Change( (int)remainingMs, Timeout.Infinite );
		return true;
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
				_ = TryArmCooldownLocked( overflow: true );
			}
			return;
		}
		if( TryArmCooldownLocked( _queuedWatcherOverflow ) )
			return;

		_watcherDrainScheduled = true;
		_watcherScheduledForOverflow = _queuedWatcherOverflow;
		UiDispatcher.Post( () => _ = DrainWatcherQueueAsync() );
	}

	private async Task DrainWatcherQueueAsync()
	{
		if( IsDisposed )
			return;

		bool overflow;
		List<LocalFileChange>? batch = null;
		lock( _watcherQueueGate )
		{
			if( IsDisposed || _watcherDrainRunning )
			{
				_watcherDrainScheduled = _watcherScheduledForOverflow = false;
				return;
			}
			overflow = _queuedWatcherOverflow;
			if( overflow && TryArmCooldownLocked( overflow: true ) )
				return;

			_watcherDrainScheduled = _watcherScheduledForOverflow = _queuedWatcherOverflow = false;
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
				RequestRefresh( FileManagerRefresh.All );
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
				if( !IsDisposed && ( _queuedWatcherOverflow || _queuedWatcherChanges.Count > 0 ) )
					ScheduleWatcherDrainLocked();
			}
		}
	}

	public async Task ApplyLocalChangesAsync( IReadOnlyList<LocalFileChange> batch )
	{
		if( IsDisposed || batch.Count == 0 )
			return;
		if( batch.Count > BulkReloadChangeThreshold )
		{
			RequestRefresh( FileManagerRefresh.All );
			return;
		}

		bool entered = false;
		try
		{
			await _localChangesGate.WaitAsync( _pageCancellation.Token );
			entered = true;
			if( IsDisposed )
				return;

			string? activeFolder = LastSelectedNodePath;
			string? listed = IsListLoaded ? activeFolder : null;
			bool entriesLoading = !IsListLoaded && activeFolder is not null;
			DirectoryNode? treeSnapshot = _state.Tree;

			ClassifiedWatcherBatch classified = await Task.Run(
				() => WatcherRules.ClassifyChanges( batch, listed, activeFolder, treeSnapshot, _treeLock, entriesLoading ),
				_pageCancellation.Token );
			if( IsDisposed )
				return;

			if( classified.Pending.Count > 0 )
			{
				if( IsListLoaded && PwaPaths.SameTreePath( LastSelectedNodePath, activeFolder ) )
				{
					listed ??= LastSelectedNodePath;
					classified.Here.AddRange( classified.Pending );
				}
				else if( !IsListLoaded )
				{
					_pendingChangesDuringLoad.AddRange( classified.Pending );
				}
			}

			if( classified.FallbackSelectedPath is not null )
				LastSelectedNodePath = classified.FallbackSelectedPath;
			if( classified.TreeChanged && treeSnapshot is not null && !IsDisposed && TreeLoaded is { } onTreeLoaded )
				await onTreeLoaded( treeSnapshot );
			foreach( var (folder, kind) in classified.Elsewhere )
				FolderChanged?.Invoke( folder, kind );

			if( classified.ReloadCurrentEntries || classified.Here.Count > MaxSingleRowUpdates )
			{
				RequestRefresh( FileManagerRefresh.Entries );
				return;
			}
			if( classified.Here.Count == 0 || listed is null )
				return;

			Dictionary<string, string> uniquePathsByName = new( PwaPaths.PathComparer );
			foreach( LocalFileChange change in classified.Here )
				uniquePathsByName[ Path.GetFileName( change.FullPath ) ] = change.FullPath;

			int generation = Volatile.Read( ref _entriesLoadGeneration );
			List<EntryRow> currentEntries = [ .. Entries ];
			(string Field, bool Descending)? sort = _state.Sort;

			var update = await Task.Run(
				() => BuildLiveBatchAsync( currentEntries, uniquePathsByName, sort, _pageCancellation.Token ),
				_pageCancellation.Token );

			if( update is { } live && !IsDisposed && IsListLoaded
				&& PwaPaths.SameTreePath( LastSelectedNodePath, listed )
				&& generation == Volatile.Read( ref _entriesLoadGeneration ) )
			{
				ApplyLiveBatchResult( live.Result, live.LocalPending, live.RemotePending, live.ModifiedCount, live.Replacements, generation );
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
				try
				{
					_localChangesGate.Release();
				}
				catch( ObjectDisposedException ) { }
			}
		}
	}

	private void ApplyLiveBatchResult(
		EntryListResult result,
		List<EntryRow> localPending,
		List<EntryRow> remotePending,
		int modifiedCount,
		IReadOnlyDictionary<EntryRow, EntryRow?> replacements,
		int generation )
	{
		LiveBatchApplying?.Invoke( true );
		try
		{
			Entries.ReplaceAll( result.Rows );
			if( !IsGroupingEnabled )
				FlatEntries.ReplaceAll( result.Rows );
			_state.RememberEntries( LastSelectedNodePath, ShowInactive, result );
			ApplyEntryLabels( result, localPending, remotePending, modifiedCount, generation, immediate: true );
			IsEmptyDirectory = IsListLoaded && SelectedDirectory is not null && result.Rows.Count == 0;
			RowsReplaced?.Invoke( replacements );
			GroupingChanged?.Invoke();
		}
		finally
		{
			LiveBatchApplying?.Invoke( false );
		}
	}

	private readonly record struct LiveBatchUpdate(
		EntryListResult Result,
		List<EntryRow> LocalPending,
		List<EntryRow> RemotePending,
		int ModifiedCount,
		Dictionary<EntryRow, EntryRow?> Replacements );

	private async Task<LiveBatchUpdate?> BuildLiveBatchAsync(
		List<EntryRow> currentEntries,
		Dictionary<string, string> uniquePathsByName,
		(string Field, bool Descending)? sort,
		CancellationToken token )
	{
		Dictionary<string, int> indexByName = WatcherRules.BuildNameIndex( currentEntries );
		(int ExistingIndex, EntryRow? OldRow, string LocalPath)[] workItems =
		[
			.. uniquePathsByName.Select( kv =>
			{
				int idx = indexByName.TryGetValue( kv.Key, out int foundIdx ) ? foundIdx : -1;
				return (idx, idx >= 0 ? currentEntries[ idx ] : null, kv.Value);
			} )
		];

		EntryRow?[] refreshedRows = new EntryRow?[ workItems.Length ];
		await Parallel.ForEachAsync(
			Enumerable.Range( 0, workItems.Length ),
			new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp( workItems.Length, 1, 8 ), CancellationToken = token },
			async ( i, ct ) =>
			{
				refreshedRows[ i ] = await _entryList.RefreshRowAsync(
					workItems[ i ].OldRow, workItems[ i ].LocalPath, filterUnknownTypes: true, ct ).ConfigureAwait( false );
			} );
		token.ThrowIfCancellationRequested();

		Dictionary<EntryRow, EntryRow?> replacements = [];
		HashSet<int> removedIndices = [];
		List<EntryRow> addedRows = [];
		bool changed = false;

		for( int i = 0; i < workItems.Length; i++ )
		{
			var (idx, oldRow, _) = workItems[ i ];
			EntryRow? nextRow = refreshedRows[ i ];
			if( nextRow is null )
			{
				if( idx < 0 )
					continue;
				removedIndices.Add( idx );
				replacements[ oldRow! ] = null;
			}
			else if( idx >= 0 )
			{
				currentEntries[ idx ] = nextRow;
				replacements[ oldRow! ] = nextRow;
			}
			else
			{
				addedRows.Add( nextRow );
			}
			changed = true;
		}
		if( !changed )
			return null;

		List<EntryRow> updatedRows = [ .. currentEntries.Where( ( _, i ) => !removedIndices.Contains( i ) ), .. addedRows ];
		if( sort is var (field, descending) && EntryRowKeys.TryGetSortKey( field, out Func<EntryRow, IComparable?>? sortKey ) )
			updatedRows = EntryListRules.SortRows( updatedRows, sortKey!, descending );

		int remoteCount = 0;
		int localOnlyCount = 0;
		int localAndRemoteCount = 0;
		foreach( EntryRow r in updatedRows )
		{
			if( r.Id is > 0 )
				remoteCount++;
			if( r.ReprType == EntryReprType.Local )
				localOnlyCount++;
			else if( r.ReprType == EntryReprType.Both )
				localAndRemoteCount++;
		}

		EntryListResult result = new( updatedRows, remoteCount, localOnlyCount, localAndRemoteCount );
		var (localPending, remotePending, modifiedCount) = EntryListRules.CollectChangeBuckets( updatedRows );
		return new LiveBatchUpdate( result, localPending, remotePending, modifiedCount, replacements );
	}
}
