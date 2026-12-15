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

			string? activeFolder = this.LastSelectedNodePath;
			string? listed = this.IsListLoaded ? activeFolder : null;
			bool entriesLoading = !this.IsListLoaded && activeFolder is not null;
			DirectoryNode? treeSnapshot = this._state.Tree;

			LocalizedWatcherWork work = await Task.Run(
				() => ClassifyAndTrackLocalizedPaths( batch, listed, activeFolder, treeSnapshot, this._treeLock, entriesLoading ),
				this._pageCancellation.Token );
			if( this.IsDisposed ) {
				return;
			}

			ClassifiedWatcherBatch classified = work.Classified;
			this.InvalidateLocalizedCaches( work );

			if( classified.Pending.Count > 0 ) {
				if( this.IsListLoaded && PwaPaths.SameTreePath( this.LastSelectedNodePath, activeFolder ) ) {
					listed ??= this.LastSelectedNodePath;
					classified.Here.AddRange( classified.Pending );
				} else if( !this.IsListLoaded ) {
					this._pendingChangesDuringLoad.AddRange( classified.Pending );
				}
			}

			if( classified.FallbackSelectedPath is not null ) {
				this.LastSelectedNodePath = classified.FallbackSelectedPath;
			}
			if( classified.TreeChanged && treeSnapshot is not null && !this.IsDisposed && this.TreeLoaded is { } onTreeLoaded ) {
				await onTreeLoaded( treeSnapshot );
			}
			foreach( KeyValuePair<string, LocalChangeKind> pair in classified.Elsewhere ) {
				this.FolderChanged?.Invoke( pair.Key, pair.Value );
			}

			if( classified.ReloadCurrentEntries || classified.Here.Count > MaxSingleRowUpdates ) {
				this._state.InvalidateEntries( activeFolder );
				if( listed is not null && !PwaPaths.SameTreePath( listed, activeFolder ) ) {
					this._state.InvalidateEntries( listed );
				}
				this.RefreshRequested?.Invoke( FileManagerRefresh.Entries );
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
#if !WINDOWS
			if( !IsGroupingEnabled )
				FlatEntries.ReplaceAll( result.Rows );
#endif
			_state.RememberEntries( LastSelectedNodePath, ShowInactive, result );
			ApplyEntryLabels( result, localPending, remotePending, modifiedCount, generation, immediate: true );
			IsEmptyDirectory = IsListLoaded && SelectedDirectory is not null && result.Rows.Count == 0;
			RowsReplaced?.Invoke( replacements );
			if( IsGroupingEnabled )
				GroupingChanged?.Invoke();
		}
		finally
		{
			LiveBatchApplying?.Invoke( false );
		}
	}

	private readonly record struct LocalizedWatcherWork(
		ClassifiedWatcherBatch Classified,
		HashSet<string> AffectedDirectoryParents,
		HashSet<string> DeletedDirectories );

	private static LocalizedWatcherWork ClassifyAndTrackLocalizedPaths(
		IReadOnlyList<LocalFileChange> batch,
		string? listed,
		string? activeFolder,
		DirectoryNode? treeSnapshot,
		Lock treeLock,
		bool entriesLoading )
	{
		HashSet<string> affectedDirectoryParents = new( PwaPaths.PathComparer );
		HashSet<string> deletedDirectories = new( PwaPaths.PathComparer );

		for( int i = 0; i < batch.Count; i++ ) {
			LocalFileChange change = batch[ i ];
			string? itemServerPath = PwaPaths.ToServerName( change.FullPath );
			string? parentFolder = PwaPaths.ToServerName( Path.GetDirectoryName( change.FullPath ) );
			if( itemServerPath is null && parentFolder is null ) {
				continue;
			}

			bool isDirectory = change.IsDirectory
				|| ( change.Kind != LocalChangeKind.Deleted && Directory.Exists( change.FullPath ) );
			if( !isDirectory && change.Kind == LocalChangeKind.Deleted && treeSnapshot is not null && itemServerPath is not null ) {
				string[] segments = PwaPaths.Segments( itemServerPath );
				if( segments.Length > 0 ) {
					lock( treeLock ) {
						isDirectory = treeSnapshot.FindBySegments( segments ) is not null;
					}
				}
			}

			if( isDirectory ) {
				if( parentFolder is not null ) {
					affectedDirectoryParents.Add( parentFolder );
				}
				if( change.Kind == LocalChangeKind.Deleted && itemServerPath is not null ) {
					deletedDirectories.Add( itemServerPath );
				}
			}
		}

		ClassifiedWatcherBatch classified = WatcherRules.ClassifyChanges(
			batch, listed, activeFolder, treeSnapshot, treeLock, entriesLoading );
		return new LocalizedWatcherWork( classified, affectedDirectoryParents, deletedDirectories );
	}

	private void InvalidateLocalizedCaches( LocalizedWatcherWork work )
	{
		foreach( string parentTreePath in work.AffectedDirectoryParents ) {
			this._state.InvalidateTreeLayer( parentTreePath );
			this._state.InvalidateEntries( parentTreePath );
		}
		foreach( string deletedDirPath in work.DeletedDirectories ) {
			this._state.InvalidateTreeLayer( deletedDirPath );
			this._state.InvalidateEntries( deletedDirPath, includeDescendants: true );
		}
		foreach( string folder in work.Classified.Elsewhere.Keys ) {
			this._state.InvalidateEntries( folder );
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