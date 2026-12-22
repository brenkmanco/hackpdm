using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using HackPDM.Controls;
using HackPDM.Core.Configuration;
using HackPDM.Core.Ops;
using HackPDM.Core.Pdm;
using HackPDM.Core.Queries;
using HackPDM.Core.Services;
using HackPDM.Dialogs;
using HackPDM.Infrastructure;
using HackPDM.Storage;

using Microsoft.UI.Xaml.Data;

namespace HackPDM.FileManager;

/// <summary>View model for the Hack File Manager page: tree, entries, grouping, sorting, details, preview, and PDM commands.</summary>
[Bindable]
public sealed partial class HackFileManagerViewModel : OperationViewModel
{
	private const int SettingsSaveDebounceMs = 300;
	private const int EntryInitialSeedCount = 16;
	private const int EntrySliceSize = 24;
	private const int EntrySliceBudgetMs = 4;
	private const int FlatImmediateReplaceThreshold = 200;
	private static readonly Func<EntryRow, IComparable?> s_defaultGroupKey =
		EntryListRules.ResolveGroupKeySelector( nameof( EntryRow.Status ) )!;

	private readonly FileManagerState _state;
	private readonly IPdmWorkflowService _workflow;
	private readonly IEntryFileService _files;
	private readonly IQueryEntryDetails _details;
	private readonly IQueryTree _directoryTree;
	private readonly IQueryEntryList _entryList;
	private readonly ILocalFileWatcher _localFiles;
	private readonly IFilePickerService? _pickers;
	private readonly Lock _treeLock;
	private readonly MutationEpoch _entriesApplyEpoch = new();
	private readonly MutationEpoch _flatSyncEpoch = new();
	private readonly MutationEpoch _changesSyncEpoch = new();
	private readonly SuppressionCounter _liveBatchSuppression;
	private readonly CancellationTokenSource _pageCancellation = new();
	private readonly Timer _settingsSaveTimer;
	private readonly bool _restoring;
	private readonly string? _selectionFolder;

	private CancellationTokenSource? _treeLoadCancellation;
	private CancellationTokenSource? _sortCancellation;
	private CancellationTokenSource? _entriesApplyCts;
	private CancellationTokenSource? _flatSyncCancellation;
	private CancellationTokenSource? _changesSyncCts;
	private TaskCompletionSource _treeLoadedTcs = new( TaskCreationOptions.RunContinuationsAsynchronously );
	private TaskCompletionSource _listLoadedTcs = new( TaskCreationOptions.RunContinuationsAsynchronously );
	private IReadOnlyList<string> _selectionToRestore;
	private Func<EntryRow, IComparable?> _groupKey = s_defaultGroupKey;
	private int _entriesLoadGeneration;
	private int _entriesMutationEpoch;
	private long _resumableDownloadGeneration;
	private int _dispatchedStaleVersion = -1;
	private int _settingsSaveDirty;
	private List<EntryRow>? _pendingLocalChanges;
	private List<EntryRow>? _pendingRemoteChanges;
	private int _pendingChangesGeneration;
	private bool _changesListsPopulated;
	private bool _active;
	private bool _isTreeLoadRunning;
	private bool _isFullTreeLoaded;
	private bool _pendingTreeReload;
	private bool _pendingTreeReloadFromServer;

	public HackFileManagerViewModel(
		FileManagerState state,
		IPdmWorkflowService workflow,
		IEntryFileService files,
		IQueryEntryDetails details,
		IDialogService dialogs,
		IOperationReporter reporter,
		IQueryTree directoryTree,
		IQueryEntryList entryList,
		ILocalFileWatcher localFiles,
		IFilePickerService? pickers = null ) : base( dialogs, reporter, workflow.OperationLock )
	{
		_state = state;
		_workflow = workflow;
		_files = files;
		_details = details;
		_directoryTree = directoryTree;
		_entryList = entryList;
		_localFiles = localFiles;
		_pickers = pickers;
		this._treeLock = state.TreeLock;
		DetailStore = new EntryDetailStore( details );
		_liveBatchSuppression = new SuppressionCounter( applying => LiveBatchApplying?.Invoke( applying ) );

		_settingsSaveTimer = new Timer(
			static s => UiDispatcher.Post( ( ( HackFileManagerViewModel )s! ).FlushPendingSettingsSave ),
			this,
			Timeout.Infinite,
			Timeout.Infinite );
		InitializeWatcher();

		this._restoring = true;
		(bool initialGroupingEnabled, string initialGroupField) = EntryListRules.ResolveInitialGrouping(
			UIStorage.ColumnsInfo,
			state.GroupField is not null ? state.IsGroupingEnabled : null,
			state.GroupField );
		state.IsGroupingEnabled = initialGroupingEnabled;
		state.GroupField = initialGroupField;
		this.ShowInactive = state.ShowInactive;
		this.IsGroupingEnabled = initialGroupingEnabled;
		this.GroupField = initialGroupField;
		this._groupKey = EntryListRules.ResolveGroupKeySelector( initialGroupField ) ?? s_defaultGroupKey;
		this._selectionToRestore = state.SelectedEntryNames;
		this._selectionFolder = state.SelectedPath;
		this._restoring = false;

		IsOperationBusy = LockGate.IsLocked;
		ActiveOperationName = _workflow.OperationLock.ActiveOperation;
	}

	public event Action<FileManagerRefresh>? RefreshRequested;
	public event Action? GroupingChanged;
	public event Func<DirectoryNode, Task>? TreeLoaded;
	public event Func<IReadOnlyList<string>, string?, bool, Task>? LocateRequested;
	public event Action<string, LocalChangeKind>? FolderChanged;
	public event Action<bool>? LiveBatchApplying;

	/// <summary>
	/// "Show in Dependency Graph": the files are in <see cref="FileManagerState.PendingGraphRoots"/>;
	/// the view opens the graph page.
	/// </summary>
	public event Action? GraphRequested;
	public event Action<IReadOnlyDictionary<EntryRow, EntryRow?>>? RowsReplaced;

	public bool IsDisposed { get; private set; }

	protected override bool IsShuttingDown => IsDisposed;
	public bool HasKeptTree => this._state.Tree is not null && ( this._state.Stale & FileManagerRefresh.Tree ) == 0;
	public bool IsEntriesStale => ( this._state.Stale & FileManagerRefresh.Entries ) != 0;
	internal bool IsFullTreeLoaded => Volatile.Read( ref this._isFullTreeLoaded );

	[ObservableProperty] public partial bool IsTreeLoaded { get; set; }
	partial void OnIsTreeLoadedChanged( bool value ) => UpdateLoadedTcs( value, ref _treeLoadedTcs );

	[ObservableProperty] public partial bool IsListLoaded { get; set; }
	partial void OnIsListLoadedChanged( bool value ) => UpdateLoadedTcs( value, ref _listLoadedTcs );

	[ObservableProperty] public partial bool IsTreeLoading { get; set; }
	[ObservableProperty] public partial string TreeLoadingStatus { get; set; } = "Syncing server & local folders…";

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( ShowEmptyState ), nameof( IsEntriesProgressAnimating ) )]
	public partial bool IsEntriesLoading { get; set; }

	[ObservableProperty] public partial string EntriesLoadingStatus { get; set; } = "Loading folder contents…";

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( IsEntriesProgressAnimating ) )]
	public partial bool IsEntriesProgressIndeterminate { get; set; } = true;

	public bool IsEntriesProgressAnimating => IsEntriesLoading && IsEntriesProgressIndeterminate;

	[ObservableProperty] public partial double EntriesLoadingPercent { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( ShowEmptyState ) )]
	public partial bool IsEmptyDirectory { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( ShowEmptyState ) )]
	public partial bool HasLoadError { get; set; }

	[ObservableProperty] public partial string LoadErrorMessage { get; set; } = string.Empty;

	public bool ShowEmptyState => !IsEntriesLoading && !HasLoadError && IsEmptyDirectory;
	[ObservableProperty] public partial bool IsDetailsLoading { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( IsNotOperationBusy ) )]
	public partial bool IsOperationBusy { get; private set; }
	partial void OnIsOperationBusyChanged( bool value ) => NotifyBusyCommandsChanged();

	public bool IsNotOperationBusy => !IsOperationBusy;

	[ObservableProperty] public partial string? ActiveOperationName { get; private set; }

	[ObservableProperty] public partial bool HasResumableDownload { get; private set; }
	partial void OnHasResumableDownloadChanged( bool value ) => NotifyDownloadCommandsChanged();

	[ObservableProperty] public partial string ResumableDownloadSummary { get; private set; } = string.Empty;

	[ObservableProperty]
	[NotifyPropertyChangedFor(
		nameof( IsPreviewVisible ),
		nameof( IsNoPreviewVisible ),
		nameof( IsPreviewBusy ),
		nameof( PreviewStatusText ) )]
	public partial bool IsPreviewLoading { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor(
		nameof( IsPreviewVisible ),
		nameof( IsNoPreviewVisible ),
		nameof( IsPreviewBusy ),
		nameof( PreviewStatusText ) )]
	public partial bool IsPreviewDecoding { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( IsPreviewVisible ), nameof( IsNoPreviewVisible ) )]
	public partial EntryPreview? Preview { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( IsPreviewVisible ), nameof( IsNoPreviewVisible ) )]
	public partial bool HasPreviewImage { get; set; }

	partial void OnPreviewChanged( EntryPreview? value )
	{
		if( value is null ) {
			HasPreviewImage = false;
			IsPreviewDecoding = false;
		}
	}

	public bool IsPreviewVisible => !IsPreviewLoading && !IsPreviewDecoding && Preview is not null && HasPreviewImage;
	public bool IsNoPreviewVisible => !IsPreviewVisible;
	public bool IsPreviewBusy => IsPreviewLoading || IsPreviewDecoding;
	public string PreviewStatusText => IsPreviewBusy ? "Loading preview…" : "No preview";

	[ObservableProperty] public partial string EntriesLabel { get; set; } = "Entries: 0";
	[ObservableProperty] public partial string EntriesLabelLocal { get; set; } = "Local Only: 0";
	[ObservableProperty] public partial string EntriesLabelRemote { get; set; } = "Remote Only: 0";
	[ObservableProperty] public partial string EntriesLabelModified { get; set; } = "Modified / Checked Out: 0";
	[ObservableProperty] public partial string SelectionLabel { get; set; } = string.Empty;
	[ObservableProperty] public partial string ChangesTabHeader { get; set; } = "Changes";
	[ObservableProperty] public partial string LocalChangesHeader { get; set; } = "Local Changes (0)";
	[ObservableProperty] public partial string RemoteChangesHeader { get; set; } = "Server Updates (0)";
	[ObservableProperty] public partial bool IsFlatTableLoaded { get; set; }
	[ObservableProperty] public partial bool IsGroupedListLoaded { get; set; }
	[ObservableProperty] public partial bool IsChangesTabLoaded { get; set; }
	[ObservableProperty] public partial bool IsInspectorLoaded { get; set; }
	public bool IsChangesTabSelected { get; set; }
	public int LocalChangesCount
		=> _changesListsPopulated ? LocalChanges.Count : ( _pendingLocalChanges?.Count ?? LocalChanges.Count );
	public int RemoteChangesCount
		=> _changesListsPopulated ? RemoteChanges.Count : ( _pendingRemoteChanges?.Count ?? RemoteChanges.Count );

	[ObservableProperty] public partial bool ShowInactive { get; set; }
	partial void OnShowInactiveChanged( bool value )
	{
		if( _restoring )
			return;
		_state.ShowInactive = value;
		RefreshRequested?.Invoke( FileManagerRefresh.Entries );
	}

	[ObservableProperty] public partial bool IsGroupingEnabled { get; set; }
	partial void OnIsGroupingEnabledChanged( bool value )
	{
		if( this._restoring ) {
			return;
		}
		this._state.IsGroupingEnabled = value;
		UIStorage.ColumnsInfo.GroupingEnabled = value;
		UIStorage.SaveSafe();
		this.GroupingChanged?.Invoke();
	}

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( ActiveGroupFieldName ), nameof( GroupedByLabelText ) )]
	public partial string? GroupField { get; set; }

	partial void OnGroupFieldChanged( string? value )
	{
		if( this._restoring ) {
			return;
		}
		this._state.GroupField = value;
		if( !string.IsNullOrWhiteSpace( value ) ) {
			UIStorage.ColumnsInfo.GroupBy.FieldName = value;
			UIStorage.SaveSafe();
		}
	}

	public RangeObservableCollection<EntryRow> Entries { get; } = [];
	public RangeObservableCollection<EntryRow> FlatEntries { get; } = [];
	public RangeObservableCollection<EntryRow> LocalChanges { get; } = [];
	public RangeObservableCollection<EntryRow> RemoteChanges { get; } = [];
	public EntryDetailStore DetailStore { get; }
	public RangeObservableCollection<HistoryRow> OHistories => DetailStore.History;
	public RangeObservableCollection<ParentRow> OParents => DetailStore.Parents;
	public RangeObservableCollection<ChildrenRow> OChildren => DetailStore.Children;
	public RangeObservableCollection<PropertiesRow> OProperties => DetailStore.Properties;
	public RangeObservableCollection<VersionRow> OVersions => DetailStore.Versions;

	public Func<EntryRow, IComparable?>? ActiveGroupKey => IsGroupingEnabled ? _groupKey : null;
	public string ActiveGroupFieldName => GroupField ?? nameof( EntryRow.Status );
	public string GroupedByLabelText => $"Grouped by {EntryListRules.FormatGroupFieldLabel( this.ActiveGroupFieldName )}";
	public IReadOnlySet<string> ExpandedPaths => _state.ExpandedPaths;
	public (string Field, bool Descending)? EntrySort => _state.Sort;

	public HistoryRow? SelectedHistory {
		get;
		set {
			if( ReferenceEquals( field, value ) )
				return;
			field = value;
			NotifyHistoryCommandsChanged();
			UploadPreviewImageCommand.NotifyCanExecuteChanged();
		}
	}

	public DirectoryRef? SelectedDirectory {
		get => _state.SelectedDirectory;
		set {
			_state.SelectedDirectory = value;
			LastSelectedNodePath = value?.TreePath;
			NotifyDirectoryCommandsChanged();
			RefreshCopyPathCommandState();
		}
	}

	public string? LastSelectedNodePath {
		get => _state.SelectedPath;
		set => _state.SelectedPath = value;
	}

	public string? SelectedDetailTab {
		get => this._state.SelectedDetailTab;
		set {
			if( string.Equals( this._state.SelectedDetailTab, value, StringComparison.Ordinal ) ) {
				return;
			}
			this._state.SelectedDetailTab = value;
			this.UploadPreviewImageCommand.NotifyCanExecuteChanged();
		}
	}

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( CanCopySelectedPath ) )]
	public partial IReadOnlyList<EntryRow> SelectedEntries { get; set; } = [];

	partial void OnSelectedEntriesChanged( IReadOnlyList<EntryRow> value )
	{
		NotifySelectionCommandsChanged();
		if( IsListLoaded && !IsDisposed )
			_state.SelectedEntryNames = [ .. value.Select( static r => r.Name ).OfType<string>() ];
		SelectionLabel = EntryListRules.FormatSelectionLabel( value );
	}

	private string? SelectedLocalDirectory => _files.ResolveLocalDirectory( LastSelectedNodePath );

	public Task WaitForTreeLoadedAsync( CancellationToken token = default )
		=> IsTreeLoaded ? Task.CompletedTask : _treeLoadedTcs.Task.WaitAsync( token );

	public Task WaitForListLoadedAsync( CancellationToken token = default )
		=> IsListLoaded ? Task.CompletedTask : _listLoadedTcs.Task.WaitAsync( token );

	internal Task<(TreePlanNode? Plan, int ShownCount, int TotalCount)> BuildTreePlanAsync(
		DirectoryNode root, string query, CancellationToken token = default )
		=> Task.Run( () => {
			if( token.IsCancellationRequested )
				return (null, 0, 0);
			lock( this._treeLock ) {
				HashSet<string> expandedSnapshot = new( this._state.ExpandedPaths, StringComparer.OrdinalIgnoreCase );
				return TreeRules.TryFilterAndBuildPlan( root, query, expandedSnapshot, token );
			}
		}, token );

	internal T ReadTreeLocked<T>( Func<DirectoryNode?, HashSet<string>, T> reader )
	{
		ArgumentNullException.ThrowIfNull( reader );
		lock( this._treeLock ) {
			HashSet<string> expandedSnapshot = new( this._state.ExpandedPaths, StringComparer.OrdinalIgnoreCase );
			return reader( this._state.Tree, expandedSnapshot );
		}
	}

	internal DirectoryNode? FindDirectoryNode( string? treePath )
	{
		lock( this._treeLock )
			return FindNodeLocked( this._state.Tree, treePath );
	}

	internal async Task<DirectoryNode?> LoadDirectoryLayerAsync(
		string? treePath,
		bool forceRemote = false,
		CancellationToken token = default )
	{
		if( this.IsDisposed || token.IsCancellationRequested ) {
			return null;
		}

		DirectoryNode? node;
		string resolvedPath;
		lock( this._treeLock ) {
			DirectoryNode? root = this._state.Tree;
			if( root is null ) {
				return null;
			}
			string[] segments = ExtractSegmentsBelowRoot( treePath, root.Name );
			node = segments.Length == 0 ? root : root.FindBySegments( segments );
			if( node is null ) {
				return null;
			}
			if( !forceRemote && node.ChildrenLoaded ) {
				return node;
			}
			resolvedPath = BuildTreePath( root.Name, segments );
		}

		return await this.RunTreeQueryAsync(
			token,
			$"Loading folder layer '{resolvedPath}'",
			async linkedToken => await this._directoryTree.LoadChildrenLayerAsync(
				node, resolvedPath, forceRemote, this._treeLock, linkedToken ).ConfigureAwait( false )
				? node
				: null );
	}

	internal async Task<DirectoryNode?> EnsureDirectoryPathLoadedAsync(
		IReadOnlyList<string> segmentsBelowRoot,
		bool forceRemote = false,
		CancellationToken token = default )
	{
		ArgumentNullException.ThrowIfNull( segmentsBelowRoot );
		if( this.IsDisposed || token.IsCancellationRequested ) {
			return null;
		}

		string[] cleanedSegments = FilterNonEmptySegments( segmentsBelowRoot );
		DirectoryNode? root;
		lock( this._treeLock ) {
			root = this._state.Tree;
			if( root is null ) {
				return null;
			}
			if( cleanedSegments.Length == 0 ) {
				return root;
			}
			if( !forceRemote && root.FindBySegments( cleanedSegments ) is { } existing ) {
				return existing;
			}
		}

		return await this.RunTreeQueryAsync(
			token,
			"Ensuring folder path",
			linkedToken => this._directoryTree.EnsurePathLoadedAsync(
				root, cleanedSegments, forceRemote, this._treeLock, linkedToken ) );
	}

	internal async Task<DirectoryNode?> EnsureFullTreeForFilterAsync( CancellationToken token = default )
	{
		if( this.IsDisposed || token.IsCancellationRequested ) {
			return null;
		}

		lock( this._treeLock ) {
			if( this._isFullTreeLoaded && this._state.Tree is { } existing && this.HasKeptTree ) {
				return existing;
			}
		}

		DirectoryNode? fullRoot = await this.RunTreeQueryAsync<DirectoryNode>(
			token,
			"Loading full folder tree for filter",
			linkedToken => this._directoryTree.LoadAsync( progress: null, linkedToken ) );
		if( fullRoot is null ) {
			return null;
		}

		lock( this._treeLock ) {
			this._state.TreeRefreshed( fullRoot );
			Volatile.Write( ref this._isFullTreeLoaded, true );
		}
		return fullRoot;
	}

	private async Task<T?> RunTreeQueryAsync<T>(
		CancellationToken token,
		string errorContext,
		Func<CancellationToken, Task<T?>> work ) where T : class
	{
		CancellationTokenSource? linked = CtsHelper.TryLink( token, this._pageCancellation );
		if( linked is null ) {
			return null;
		}
		using CancellationTokenSource guard = linked;
		CancellationToken linkedToken = linked.Token;

		try {
			T? result = await Task.Run( () =>
				linkedToken.IsCancellationRequested ? Task.FromResult<T?>( null ) : work( linkedToken ),
				linkedToken );
			return linkedToken.IsCancellationRequested || this.IsDisposed ? null : result;
		} catch( OperationCanceledException ) {
			return null;
		} catch( ObjectDisposedException ) {
			return null;
		} catch( Exception ex ) {
			HackLogger.Warn( "FileManager", $"{errorContext} failed: {ex.Message}", ex );
			return null;
		}
	}

	public (IReadOnlyList<string> Segments, string? FileName, bool NotifyOnFailure)? Activate()
	{
		if( !_active && !IsDisposed ) {
			SetActiveSubscriptions( true );
			StartWatchingVault( PwaPaths.Vault );
		}
		RefreshResumableDownload();
		return _state.TakePendingLocateWithOptions();
	}

	public void RefreshResumableDownload()
	{
		if( this.IsDisposed )
			return;
		long generation = Interlocked.Increment( ref this._resumableDownloadGeneration );
		_ = RunGuardedAsync( async ct => {
			DownloadResumeState? state = await Task.Run( () => this._workflow.GetResumableDownload(), ct );
			if( this.IsDisposed
				|| ct.IsCancellationRequested
				|| generation != Interlocked.Read( ref this._resumableDownloadGeneration ) ) {
				return;
			}
			this.HasResumableDownload = state is { HasRemainingWork: true };
			this.ResumableDownloadSummary = this.HasResumableDownload ? state!.FormatSummary() : string.Empty;
		}, this._pageCancellation.Token, "Checking resumable download state" );
	}

	internal void ScheduleSettingsSave()
	{
		if( IsDisposed )
			return;
		Interlocked.Exchange( ref _settingsSaveDirty, 1 );
		try { _settingsSaveTimer.Change( SettingsSaveDebounceMs, Timeout.Infinite ); } catch( ObjectDisposedException ) { }
	}

	internal void FlushPendingSettingsSave()
	{
		try { _settingsSaveTimer.Change( Timeout.Infinite, Timeout.Infinite ); } catch( ObjectDisposedException ) { }
		if( Interlocked.Exchange( ref _settingsSaveDirty, 0 ) != 0 )
			UIStorage.SaveSafe();
	}

	public override void Dispose()
	{
		if( IsDisposed )
			return;
		FlushPendingSettingsSave();
		IsDisposed = true;
		if( _active )
			SetActiveSubscriptions( false );
		CtsHelper.CancelAndDispose( _pageCancellation );
		_settingsSaveTimer.Dispose();
		_treeLoadedTcs.TrySetCanceled();
		_listLoadedTcs.TrySetCanceled();
		CtsHelper.CancelAndDispose( ref _treeLoadCancellation );
		CtsHelper.CancelAndDispose( ref _sortCancellation );
		CtsHelper.CancelAndDispose( ref _entriesApplyCts );
		CtsHelper.CancelAndDispose( ref _flatSyncCancellation );
		CtsHelper.CancelAndDispose( ref _changesSyncCts );
		DisposeInspector();
		DisposeWatcher();
		base.Dispose();
	}

	public void RefreshFromServer()
	{
		this.ClearLoadError();
		Volatile.Write( ref this._isFullTreeLoaded, false );
		if( this.LastSelectedNodePath is { Length: > 0 } activePath ) {
			this._state.InvalidateEntries( activePath );
			this._state.InvalidateTreeLayer( activePath );
		}
		this.RequestRefresh( FileManagerRefresh.All );
	}

	[RelayCommand]
	private void RetryLoad() => RefreshFromServer();

	internal void RequestRefresh( FileManagerRefresh what )
	{
		_state.MarkStale( what );
		_dispatchedStaleVersion = _state.StaleVersion;
		RefreshRequested?.Invoke( what );
	}

	public void SetExpanded( string? treePath, bool expanded )
	{
		if( string.IsNullOrEmpty( treePath ) || IsDisposed )
			return;
		lock( _treeLock ) {
			if( expanded )
				_state.ExpandedPaths.Add( treePath );
			else
				_state.ExpandedPaths.Remove( treePath );
		}
	}

	public IReadOnlyList<EntryRow> TakeSelectionToRestore()
	{
		IReadOnlyList<string> names = _selectionToRestore;
		_selectionToRestore = [];
		return EntryListRules.MatchSelectionToRestore( names, _selectionFolder, LastSelectedNodePath, Entries );
	}

	internal Task NotifyLocateFailedAsync( string message )
		=> Dialogs.ShowMessageAsync( message, "Locate Entry", MessageBoxButtons.OK, MessageBoxIcon.Warning );

	public async Task LoadDirectoryTreeAsync( bool fromServer = false )
	{
		if( this.IsDisposed )
			return;
		if( this._isTreeLoadRunning ) {
			this._pendingTreeReload = true;
			this._pendingTreeReloadFromServer |= fromServer;
			CtsHelper.CancelAndDispose( ref this._treeLoadCancellation );
			return;
		}

		this._isTreeLoadRunning = true;
		try {
			bool nextFromServer = fromServer;
			while( !this.IsDisposed ) {
				this._pendingTreeReload = false;
				this._pendingTreeReloadFromServer = false;
				this.IsTreeLoaded = false;
				this.IsTreeLoading = true;
				this.ClearLoadError();
				bool reuseKeptTree = !nextFromServer && this.HasKeptTree;
				this.TreeLoadingStatus = reuseKeptTree
					? "Restoring folder tree…"
					: "Fetching folder structure from Odoo…";

				CancellationTokenSource iterCts = CtsHelper.Replace( ref this._treeLoadCancellation );
				await this.RunLinkedLoadAsync( iterCts.Token, async token => {
					using UiThreadProgress<string> progress = new( status => {
						if( !this.IsDisposed && this.IsTreeLoading )
							this.TreeLoadingStatus = status;
					} );

					DirectoryNode? root;
					if( reuseKeptTree ) {
						lock( this._treeLock )
							root = this._state.Tree;
					} else if( token.IsCancellationRequested ) {
						root = null;
					} else {
						(List<string> expandedSnapshot, string? selectedPath) = this.SnapshotExpansionTargets();
						root = await Task.Run<DirectoryNode?>( async () => {
							if( token.IsCancellationRequested )
								return null;
							DirectoryNode? loadedRoot = await this._directoryTree.LoadRootLayerAsync( progress, token )
								.ConfigureAwait( false );
							if( loadedRoot is null || token.IsCancellationRequested )
								return loadedRoot;
							await this.ReloadExpandedLayersAsync(
								loadedRoot, expandedSnapshot, selectedPath, forceRemote: nextFromServer, token )
								.ConfigureAwait( false );
							return loadedRoot;
						}, token );
					}

					if( token.IsCancellationRequested )
						return;
					if( root is not null ) {
						lock( this._treeLock ) {
							if( !ReferenceEquals( root, this._state.Tree ) ) {
								this._state.TreeRefreshed( root );
								Volatile.Write( ref this._isFullTreeLoaded, false );
							}
						}
					}
					if( root is not null && !this.IsDisposed && this.TreeLoaded is { } handler )
						await handler( root );
				}, ex => this.SetLoadError( "Loading directory tree", ex, "Failed to load folder tree" ) );

				if( !this._pendingTreeReload || this._pageCancellation.IsCancellationRequested )
					break;
				nextFromServer = this._pendingTreeReloadFromServer;
			}
		} finally {
			CtsHelper.CancelAndDispose( ref this._treeLoadCancellation );
			if( !this.IsDisposed ) {
				this.IsTreeLoading = false;
				this.IsTreeLoaded = true;
			}
			this._isTreeLoadRunning = false;
		}
	}

	public async Task LoadEntriesAsync( CancellationToken token = default )
	{
		if( this.IsDisposed ) {
			return;
		}
		this.IsListLoaded = false;
		this.InvalidateInFlightSort();
		this.CancelEntriesApplyAndFlat();
		this.CancelChangesSync();
		this._changesListsPopulated = false;
		int generation = Interlocked.Increment( ref this._entriesLoadGeneration );
		this._pendingChangesDuringLoad.Clear();
		this.ClearLoadError();

		if( this.SelectedDirectory is { } target
			&& !this._state.TryGetCachedEntries( target.TreePath, this.ShowInactive, out _, out _ ) ) {
			this.BeginEntriesLoadingBanner( $"Opening {target.Name}…", resetPercent: true );
		}

		bool wasCancelled = true;
		bool succeeded = false;
		try {
			wasCancelled = await this.RunLinkedLoadAsync(
				token,
				async linkedToken => succeeded = await this.LoadEntriesCoreAsync( generation, linkedToken ),
				ex => {
					if( generation == Volatile.Read( ref this._entriesLoadGeneration ) ) {
						this.SetLoadError( "Loading entries", ex, "Could not load folder entries" );
					}
				} );
		} finally {
			if( !this.IsDisposed ) {
				bool currentGen = generation == Volatile.Read( ref this._entriesLoadGeneration );
				if( currentGen ) {
					this.IsEntriesLoading = false;
				}
				if( currentGen && !wasCancelled && succeeded ) {
					this.IsListLoaded = true;
					this.ReplayPendingDuringLoadIfAny();
				} else if( currentGen ) {
					this._pendingChangesDuringLoad.Clear();
				}
			}
		}
	}

	private async Task<bool> LoadEntriesCoreAsync( int generation, CancellationToken linkedToken )
	{
		await this.WaitForTreeLoadedAsync( linkedToken );
		if( this.SelectedDirectory is not { } directory ) {
			this.ResetEmptySelectionState();
			return this.IsLoadCurrent( generation, linkedToken );
		}

		bool includeDeleted = this.ShowInactive;
		if( this._state.TryGetCachedEntries( directory.TreePath, includeDeleted, out EntryListResult? cached, out bool isStale ) ) {
			await this.ApplyLoadedEntriesAsync( cached, generation, preserveSelection: false, linkedToken );
			if( !this.IsLoadCurrent( generation, linkedToken ) ) {
				return false;
			}
			if( !isStale ) {
				return true;
			}

			// Stale-while-revalidate: cached rows are already visible without flicker; revalidate from Odoo in background.
			return await this.FetchAndApplyEntriesAsync(
				directory, includeDeleted, progress: null, preserveSelection: true, generation, linkedToken );
		}

		this.CancelEntriesApplyAndFlat();
		this.Entries.ClearIfNonEmpty();
#if !WINDOWS
		if( !this.IsGroupingEnabled ) {
			this.FlatEntries.ClearIfNonEmpty();
		}
#endif
		this.BeginEntriesLoadingBanner( $"Fetching {directory.Name}…", resetPercent: false );

		using UiThreadProgress<EntryLoadProgress> progress = new( p => {
			if( !this.IsLoadCurrent( generation ) ) {
				return;
			}
			this.EntriesLoadingStatus = p.Phase;
			this.IsEntriesProgressIndeterminate = p.Total <= 0;
			if( p.Total > 0 ) {
				this.EntriesLoadingPercent = Math.Clamp( p.Completed * 100.0 / p.Total, 0, 100 );
			}
		} );

		return await this.FetchAndApplyEntriesAsync(
			directory, includeDeleted, progress, preserveSelection: false, generation, linkedToken );
	}

	private void ResetEmptySelectionState()
	{
		this.CancelEntriesApplyAndFlat();
		this.Entries.ClearIfNonEmpty();
#if !WINDOWS
		if( !this.IsGroupingEnabled ) {
			this.FlatEntries.ClearIfNonEmpty();
		}
#endif
		this.SelectedEntries = [];
		this.ClearDetails();
		this.Preview = null;
		this.IsDetailsLoading = false;
		this.IsPreviewLoading = false;
		this.IsEmptyDirectory = false;
	}

	private async Task<bool> FetchAndApplyEntriesAsync(
		DirectoryRef directory,
		bool includeDeleted,
		IProgress<EntryLoadProgress>? progress,
		bool preserveSelection,
		int generation,
		CancellationToken linkedToken )
	{
		EntryListResult? fetched = await this.FetchEntriesAsync( directory, includeDeleted, progress, linkedToken );
		if( fetched is null || !this.IsLoadCurrent( generation, linkedToken ) ) {
			return false;
		}
		this._state.RememberEntries( directory.TreePath, includeDeleted, fetched );
		await this.ApplyLoadedEntriesAsync( fetched, generation, preserveSelection, linkedToken );
		return this.IsLoadCurrent( generation, linkedToken );
	}

	private Task<EntryListResult?> FetchEntriesAsync(
		DirectoryRef directory,
		bool includeDeleted,
		IProgress<EntryLoadProgress>? progress,
		CancellationToken linkedToken )
		=> Task.Run<EntryListResult?>( async () =>
			linkedToken.IsCancellationRequested
				? null
				: await this._entryList.LoadAsync(
					directory.DirectoryId, directory.TreePath, includeDeleted,
					filterUnknownTypes: true, progress, linkedToken ).ConfigureAwait( false ),
			linkedToken );

	private static Task<PreparedEntriesPresentation?> PreparePresentationAsync(
		EntryListResult result,
		(string Field, bool Descending)? sort,
		CancellationToken token )
	{
		if( token.IsCancellationRequested )
			return Task.FromResult<PreparedEntriesPresentation?>( null );
		if( result.Rows.Count <= FlatImmediateReplaceThreshold )
			return Task.FromResult<PreparedEntriesPresentation?>( EntryListRules.PreparePresentation( result, sort ) );
		return Task.Run( () =>
			token.IsCancellationRequested ? null : EntryListRules.PreparePresentation( result, sort ), token );
	}

	private async Task ApplyLoadedEntriesAsync(
		EntryListResult result,
		int generation,
		bool preserveSelection,
		CancellationToken linkedToken )
	{
		(string Field, bool Descending)? sort = this._state.Sort;
		PreparedEntriesPresentation? prepared = await PreparePresentationAsync( result, sort, linkedToken );
		if( prepared is null || !this.IsLoadCurrent( generation, linkedToken ) ) {
			return;
		}
		this.InvalidateInFlightSort();

		bool flatInSync =
#if WINDOWS
			true;
#else
			this.IsGroupingEnabled || this.FlatEntries.Count == this.Entries.Count;
#endif
		if( flatInSync && EntryListRules.AreRowsEquivalent( this.Entries, prepared.Rows ) ) {
			this.IsEmptyDirectory = this.Entries.Count == 0;
			if( !preserveSelection ) {
				this.ApplyEntryLabels( result, prepared.LocalPending, prepared.RemotePending, prepared.ModifiedCount, generation, immediate: false );
				if( this.IsChangesTabSelected )
					await this.PopulateChangesListsSlicedAsync( prepared.LocalPending, prepared.RemotePending, generation, linkedToken );
			}
			return;
		}

		Dictionary<EntryRow, EntryRow?>? replacements = preserveSelection && this.SelectedEntries.Count > 0
			? EntryListRules.BuildRowReplacementMap( this.SelectedEntries, prepared.Rows )
			: null;

		using IDisposable? suppression = preserveSelection ? this._liveBatchSuppression.Enter() : null;
		long applyEpoch = this._entriesApplyEpoch.Advance();
		CancellationTokenSource applyCts = CtsHelper.Replace( ref this._entriesApplyCts );
		long flatEpoch = this._flatSyncEpoch.Advance();
		CtsHelper.CancelAndDispose( ref this._flatSyncCancellation );
		using CancellationTokenSource? applyLinked = TryLinkTokens( applyCts.Token, linkedToken );
		if( applyLinked is null ) {
			return;
		}
		await this.ApplyEntriesSlicedAsync( prepared.Rows, generation, applyEpoch, flatEpoch, applyLinked.Token );
		if( !this.IsLoadCurrent( generation, linkedToken ) || !this._entriesApplyEpoch.IsCurrent( applyEpoch ) ) {
			return;
		}

		this.IsEmptyDirectory = this.Entries.Count == 0;
		this.ApplyEntryLabels( result, prepared.LocalPending, prepared.RemotePending, prepared.ModifiedCount, generation, immediate: false );
		if( replacements is not null )
			this.RowsReplaced?.Invoke( replacements );
		this.GroupingChanged?.Invoke();

		if( this.IsChangesTabSelected )
			await this.PopulateChangesListsSlicedAsync( prepared.LocalPending, prepared.RemotePending, generation, linkedToken );
	}

	private (List<string> ExpandedPaths, string? SelectedPath) SnapshotExpansionTargets()
	{
		lock( this._treeLock ) {
			List<string> expanded = this._state.ExpandedPaths.Count > 0 ? [ .. this._state.ExpandedPaths ] : [];
			return (expanded, this._state.SelectedPath);
		}
	}

	private async Task ReloadExpandedLayersAsync(
		DirectoryNode root,
		IReadOnlyList<string> expandedPaths,
		string? selectedPath,
		bool forceRemote,
		CancellationToken token )
	{
		if( token.IsCancellationRequested )
			return;

		// Ensure the ancestor chain to the previously selected folder is loaded so selection restores cleanly.
		if( !string.IsNullOrWhiteSpace( selectedPath ) ) {
			string[] selectedSegments = ExtractSegmentsBelowRoot( selectedPath, root.Name );
			if( selectedSegments.Length > 1 ) {
				string[] parentSegments = selectedSegments[ ..^1 ];
				_ = await this._directoryTree.EnsurePathLoadedAsync( root, parentSegments, forceRemote, this._treeLock, token )
					.ConfigureAwait( false );
			}
		}

		if( expandedPaths.Count == 0 || token.IsCancellationRequested )
			return;

		// Sort expanded paths shallowest-first so parent layers load before deeper expanded descendants.
		List<string[]> expandedSegments = new( expandedPaths.Count );
		HashSet<string> seen = new( StringComparer.OrdinalIgnoreCase );
		for( int i = 0; i < expandedPaths.Count; i++ ) {
			string[] segments = ExtractSegmentsBelowRoot( expandedPaths[ i ], root.Name );
			if( segments.Length == 0 )
				continue;
			string canonical = BuildTreePath( root.Name, segments );
			if( seen.Add( canonical ) )
				expandedSegments.Add( segments );
		}
		expandedSegments.Sort( static ( a, b ) => a.Length.CompareTo( b.Length ) );

		for( int i = 0; i < expandedSegments.Count; i++ ) {
			if( token.IsCancellationRequested )
				return;
			string[] segments = expandedSegments[ i ];
			DirectoryNode? parent = root.FindBySegments( segments );
			if( parent is null || parent.ChildrenLoaded )
				continue;
			string parentPath = BuildTreePath( root.Name, segments );
			_ = await this._directoryTree.LoadChildrenLayerAsync( parent, parentPath, forceRemote, this._treeLock, token )
				.ConfigureAwait( false );
		}
	}

	private static DirectoryNode? FindNodeLocked( DirectoryNode? root, string? treePath )
	{
		if( root is null )
			return null;
		if( string.IsNullOrWhiteSpace( treePath ) )
			return root;
		string[] segments = ExtractSegmentsBelowRoot( treePath, root.Name );
		return segments.Length == 0 ? root : root.FindBySegments( segments );
	}

	private static string[] ExtractSegmentsBelowRoot( string? treePath, string rootName )
	{
		if( string.IsNullOrWhiteSpace( treePath ) )
			return [];
		string[] segments = PwaPaths.Segments( treePath );
		if( segments.Length > 0 && string.Equals( segments[ 0 ], rootName, StringComparison.OrdinalIgnoreCase ) )
			return segments.Length == 1 ? [] : segments[ 1.. ];
		return segments;
	}

	private static string[] FilterNonEmptySegments( IReadOnlyList<string> segmentsBelowRoot )
	{
		if( segmentsBelowRoot.Count == 0 )
			return [];
		List<string> cleaned = new( segmentsBelowRoot.Count );
		for( int i = 0; i < segmentsBelowRoot.Count; i++ ) {
			string segment = segmentsBelowRoot[ i ];
			if( segment.Length > 0 )
				cleaned.Add( segment );
		}
		return cleaned.Count == 0 ? [] : [ .. cleaned ];
	}

	private static string BuildTreePath( string rootName, string[] segmentsBelowRoot )
		=> segmentsBelowRoot.Length == 0
			? rootName
			: string.Concat( rootName, "\\", string.Join( '\\', segmentsBelowRoot ) );

	public async Task EnsureChangesListsPopulatedAsync()
	{
		if( IsDisposed || _changesListsPopulated || !IsChangesTabSelected )
			return;
		if( _pendingLocalChanges is not { } local || _pendingRemoteChanges is not { } remote
			|| _pendingChangesGeneration != Volatile.Read( ref _entriesLoadGeneration ) )
			return;
		await RunGuardedAsync(
			ct => PopulateChangesListsSlicedAsync( local, remote, _pendingChangesGeneration, ct ),
			_pageCancellation.Token );
	}

	public void ClearFlatEntries()
	{
		this._flatSyncEpoch.Advance();
		CtsHelper.CancelAndDispose( ref this._flatSyncCancellation );
		this.FlatEntries.ClearIfNonEmpty();
	}

	public async Task<bool> SyncFlatEntriesSlicedAsync()
	{
		if( this.IsDisposed || this.IsGroupingEnabled )
			return false;
		long flatEpoch = this._flatSyncEpoch.Advance();
		CtsHelper.CancelAndDispose( ref this._flatSyncCancellation );
		if( this.Entries.Count <= FlatImmediateReplaceThreshold ) {
			this.FlatEntries.ReplaceAll( this.Entries );
			return !this.IsDisposed && !this.IsGroupingEnabled && this._flatSyncEpoch.IsCurrent( flatEpoch );
		}
		List<EntryRow> snapshot = [ .. this.Entries ];
		bool completed = false;
		await this.RunSlotLoadAsync( ref this._flatSyncCancellation, async token =>
			completed = await this.FlatEntries.ReplaceSlicedAsync(
				snapshot, EntryInitialSeedCount, EntrySliceSize, EntrySliceBudgetMs,
				shouldContinue: () => !this.IsDisposed && !this.IsGroupingEnabled && this._flatSyncEpoch.IsCurrent( flatEpoch ),
				token: token ) );
		return completed && !this.IsDisposed && !this.IsGroupingEnabled && this._flatSyncEpoch.IsCurrent( flatEpoch );
	}

	[RelayCommand( CanExecute = nameof( IsNotOperationBusy ) )]
	private void GroupBy( string? propertyName )
	{
		if( EntryListRules.ResolveGroupKeySelector( propertyName ) is not { } key ) {
			return;
		}
		if( this.IsGroupingEnabled && string.Equals( this.GroupField, propertyName, StringComparison.Ordinal ) ) {
			return;
		}
		this._groupKey = key;
		this.GroupField = propertyName;
		if( !this.IsGroupingEnabled ) {
			this.IsGroupingEnabled = true;
		} else {
			this.GroupingChanged?.Invoke();
		}
	}

	public Task SortEntriesAsync( string? fieldName, bool descending )
	{
		if( this.IsDisposed || EntryListRules.ResolveSortKeySelector( fieldName ) is not { } key ) {
			return Task.CompletedTask;
		}

		this._state.Sort = (fieldName!, descending);
		if( !this.IsListLoaded ) {
			return Task.CompletedTask;
		}

		int generation = Volatile.Read( ref this._entriesLoadGeneration );
		int mutationEpoch = Volatile.Read( ref this._entriesMutationEpoch );
		long snapshotApplyEpoch = this._entriesApplyEpoch.Current;
		List<EntryRow> snapshot = [ .. this.Entries ];

		return this.RunSlotLoadAsync( ref this._sortCancellation, async token => {
			List<EntryRow>? sorted = await Task.Run( () =>
				token.IsCancellationRequested ? null : EntryListRules.SortRows( snapshot, key!, descending ) );
			if( sorted is null
				|| !this.IsSortCurrent( generation, mutationEpoch, token )
				|| !this._entriesApplyEpoch.IsCurrent( snapshotApplyEpoch ) ) {
				return;
			}

			using IDisposable suppression = this._liveBatchSuppression.Enter();
			long applyEpoch = this._entriesApplyEpoch.Advance();
			CancellationTokenSource applyCts = CtsHelper.Replace( ref this._entriesApplyCts );
			long flatEpoch = this._flatSyncEpoch.Advance();
			CtsHelper.CancelAndDispose( ref this._flatSyncCancellation );
			using CancellationTokenSource? applyLinked = TryLinkTokens( applyCts.Token, token );
			if( applyLinked is null ) {
				return;
			}
			await this.ApplyEntriesSlicedAsync( sorted, generation, applyEpoch, flatEpoch, applyLinked.Token );
			if( !this.IsSortCurrent( generation, mutationEpoch, token )
				|| !this._entriesApplyEpoch.IsCurrent( applyEpoch ) ) {
				return;
			}
			if( this.SelectedEntries.Count > 0 ) {
				this.RowsReplaced?.Invoke( new Dictionary<EntryRow, EntryRow?>() );
			}
			if( this.IsGroupingEnabled ) {
				this.GroupingChanged?.Invoke();
			}
		}, $"Sorting entries by '{fieldName}'" );
	}

	private void InvalidateInFlightSort()
	{
		CtsHelper.CancelAndDispose( ref this._sortCancellation );
		Interlocked.Increment( ref this._entriesMutationEpoch );
	}

	private void CancelEntriesApplyAndFlat()
	{
		this._entriesApplyEpoch.Advance();
		CtsHelper.CancelAndDispose( ref this._entriesApplyCts );
		this._flatSyncEpoch.Advance();
		CtsHelper.CancelAndDispose( ref this._flatSyncCancellation );
	}

	private void CancelChangesSync()
	{
		this._changesSyncEpoch.Advance();
		CtsHelper.CancelAndDispose( ref this._changesSyncCts );
	}

	private static CancellationTokenSource? TryLinkTokens( CancellationToken first, CancellationToken second )
	{
		try {
			return CancellationTokenSource.CreateLinkedTokenSource( first, second );
		} catch( ObjectDisposedException ) {
			return null;
		}
	}

	private bool IsLoadCurrent( int generation, CancellationToken token = default )
		=> !this.IsDisposed
			&& !token.IsCancellationRequested
			&& generation == Volatile.Read( ref this._entriesLoadGeneration );

	private bool IsSortCurrent( int generation, int mutationEpoch, CancellationToken token )
		=> this.IsLoadCurrent( generation, token )
			&& mutationEpoch == Volatile.Read( ref this._entriesMutationEpoch );

	private void SetActiveSubscriptions( bool attach )
	{
		_active = attach;
		_state.LivePages += attach ? 1 : -1;
		if( attach ) {
			_state.LocateWithOptionsRequested += ForwardLocateAsync;
			_workflow.ResumableDownloadChanged += OnWorkflowResumableDownloadChanged;
			AppComposition.StatusLog.OperationCompleted += OnStatusOperationCompleted;
		} else {
			_state.LocateWithOptionsRequested -= ForwardLocateAsync;
			_workflow.ResumableDownloadChanged -= OnWorkflowResumableDownloadChanged;
			AppComposition.StatusLog.OperationCompleted -= OnStatusOperationCompleted;
		}
	}

	private static void UpdateLoadedTcs( bool value, ref TaskCompletionSource tcs )
	{
		if( value )
			tcs.TrySetResult();
		else if( tcs.Task.IsCompleted )
			tcs = new( TaskCreationOptions.RunContinuationsAsynchronously );
	}

	private Task ForwardLocateAsync( IReadOnlyList<string> segments, string? fileName, bool notifyOnFailure )
		=> LocateRequested?.Invoke( segments, fileName, notifyOnFailure ) ?? Task.CompletedTask;

	private void OnWorkflowResumableDownloadChanged()
	{
		if( !this.IsDisposed ) {
			Interlocked.Increment( ref this._resumableDownloadGeneration );
			UiDispatcher.RunOrPost( this.RefreshResumableDownload );
		}
	}

	private void OnStatusOperationCompleted()
	{
		if( !IsDisposed && _active )
			UiDispatcher.Post( DispatchPendingStaleRefresh );
	}

	protected override void OnOperationLockChanged() => SyncOperationLockState();

	private void SyncOperationLockState()
	{
		if( IsDisposed )
			return;
		bool wasBusy = IsOperationBusy;
		ActiveOperationName = _workflow.OperationLock.ActiveOperation;
		IsOperationBusy = _workflow.OperationLock.IsLocked;
		if( wasBusy && !IsOperationBusy )
			DispatchPendingStaleRefresh();
	}

	private void DispatchPendingStaleRefresh()
	{
		if( !IsDisposed && _active && _state.Stale != FileManagerRefresh.None && _state.StaleVersion != _dispatchedStaleVersion ) {
			_dispatchedStaleVersion = _state.StaleVersion;
			RefreshRequested?.Invoke( _state.Stale );
		}
	}

	private void BeginEntriesLoadingBanner( string status, bool resetPercent )
	{
		EntriesLoadingStatus = status;
		IsEntriesProgressIndeterminate = true;
		if( resetPercent )
			EntriesLoadingPercent = 0;
		IsEmptyDirectory = false;
		IsEntriesLoading = true;
	}

	private void ClearLoadError()
	{
		HasLoadError = false;
		LoadErrorMessage = string.Empty;
	}

	private void SetLoadError( string logPrefix, Exception ex, string userPrefix )
	{
		HackLogger.Error( "FileManager", $"{logPrefix} failed: {ex.Message}", ex );
		if( !IsDisposed ) {
			HasLoadError = true;
			LoadErrorMessage = $"{userPrefix}: {ex.Message}";
		}
	}

	private Task RunSlotLoadAsync( ref CancellationTokenSource? slot, Func<CancellationToken, Task> work, string? warnContext = null )
	{
		(CancellationTokenSource _, CancellationTokenSource? linked, CancellationToken token) = CtsHelper.BeginLinked( ref slot, this._pageCancellation );
		return RunOwnedLinkedAsync( linked, token, work, warnContext );
	}

	private static async Task RunOwnedLinkedAsync(
		CancellationTokenSource? linked,
		CancellationToken token,
		Func<CancellationToken, Task> work,
		string? warnContext )
	{
		using CancellationTokenSource? guard = linked;
		if( !token.IsCancellationRequested )
			await RunGuardedAsync( work, token, warnContext );
	}

	private static async Task RunGuardedAsync(
		Func<CancellationToken, Task> work,
		CancellationToken token,
		string? warnContext = null,
		Action<Exception>? onError = null )
	{
		try {
			await work( token );
		} catch( OperationCanceledException ) { } catch( ObjectDisposedException ) { } catch( Exception ex ) when( onError is not null || warnContext is not null ) {
			if( onError is not null )
				onError( ex );
			else
				HackLogger.Warn( "FileManager", $"{warnContext} failed: {ex.Message}", ex );
		}
	}

	private async Task<bool> RunLinkedLoadAsync( CancellationToken token, Func<CancellationToken, Task> work, Action<Exception> onError )
	{
		CancellationTokenSource? linked = CtsHelper.TryLink( token, _pageCancellation );
		if( linked is null )
			return true;
		using CancellationTokenSource guard = linked;
		await RunGuardedAsync( work, linked.Token, onError: onError );
		return linked.IsCancellationRequested;
	}

	private Task ApplyEntriesSlicedAsync(
		List<EntryRow> rows,
		int generation,
		long applyEpoch,
		long flatEpoch,
		CancellationToken token )
	{
		token.ThrowIfCancellationRequested();
		if( !this.IsLoadCurrent( generation ) || !this._entriesApplyEpoch.IsCurrent( applyEpoch ) ) {
			return Task.CompletedTask;
		}
#if WINDOWS
		// On WinUI 3, TableView virtualizes rows via ItemsStackPanel (~1.5 viewport buffer) and CollectionView
		// groups in a single O(N) pass on Reset, avoiding hundreds of per-item Add notifications and layout jumps.
		this.Entries.ReplaceAll( rows );
		return Task.CompletedTask;
#else
		this.Entries.ReplaceAll( rows );
		if( !this._flatSyncEpoch.IsCurrent( flatEpoch ) ) {
			return Task.CompletedTask;
		}
		if( this.IsGroupingEnabled ) {
			this.FlatEntries.ClearIfNonEmpty();
			return Task.CompletedTask;
		}
		if( rows.Count <= FlatImmediateReplaceThreshold ) {
			this.FlatEntries.ReplaceAll( rows );
			return Task.CompletedTask;
		}
		return this.FlatEntries.ReplaceSlicedAsync(
			rows, EntryInitialSeedCount, EntrySliceSize, EntrySliceBudgetMs,
			shouldContinue: () => !this.IsGroupingEnabled
				&& this.IsLoadCurrent( generation )
				&& this._flatSyncEpoch.IsCurrent( flatEpoch ),
			token: token );
#endif
	}

	private async Task PopulateChangesListsSlicedAsync(
		List<EntryRow> localPending,
		List<EntryRow> remotePending,
		int generation,
		CancellationToken token )
	{
		long changesEpoch = this._changesSyncEpoch.Advance();
		CancellationTokenSource changesCts = CtsHelper.Replace( ref this._changesSyncCts );
		using CancellationTokenSource? linked = TryLinkTokens( changesCts.Token, token );
		if( linked is null ) {
			return;
		}
		CancellationToken linkedToken = linked.Token;
		this._changesListsPopulated = false;

		if( ( localPending.Count > 0 || remotePending.Count > 0 ) && !await UiDispatcher.TryYieldSliceAsync( linkedToken ) ) {
			return;
		}
		Func<bool> isCurrent = () => this.IsLoadCurrent( generation ) && this._changesSyncEpoch.IsCurrent( changesEpoch );
		if( !await ReplaceChangesListAsync( this.LocalChanges, localPending, isCurrent, linkedToken )
			|| !await ReplaceChangesListAsync( this.RemoteChanges, remotePending, isCurrent, linkedToken ) ) {
			return;
		}
		if( this.IsLoadCurrent( generation, linkedToken ) && this._changesSyncEpoch.IsCurrent( changesEpoch ) ) {
			this._changesListsPopulated = true;
		}
	}

	private static async Task<bool> ReplaceChangesListAsync(
		RangeObservableCollection<EntryRow> target,
		List<EntryRow> items,
		Func<bool> isCurrent,
		CancellationToken token )
	{
		if( !isCurrent() || token.IsCancellationRequested ) {
			return false;
		}
		if( items.Count <= FlatImmediateReplaceThreshold ) {
			target.ReplaceAll( items );
			return true;
		}
		return await target.ReplaceSlicedAsync(
			items, EntrySliceSize, EntrySliceSize, EntrySliceBudgetMs, isCurrent, token: token );
	}

	private void ApplyEntryLabels(
		EntryListResult result,
		List<EntryRow> localPending,
		List<EntryRow> remotePending,
		int modifiedCount,
		int generation,
		bool immediate )
	{
		this.CancelChangesSync();
		EntryLabelsSnapshot labels = EntryListRules.FormatLabels( result, localPending.Count, remotePending.Count, modifiedCount );
		EntriesLabel = labels.EntriesLabel;
		EntriesLabelLocal = labels.EntriesLabelLocal;
		EntriesLabelRemote = labels.EntriesLabelRemote;
		EntriesLabelModified = labels.EntriesLabelModified;
		LocalChangesHeader = labels.LocalChangesHeader;
		RemoteChangesHeader = labels.RemoteChangesHeader;
		ChangesTabHeader = labels.ChangesTabHeader;

		_pendingLocalChanges = localPending;
		_pendingRemoteChanges = remotePending;
		_pendingChangesGeneration = generation;
		if( !IsChangesTabSelected ) {
			_changesListsPopulated = false;
			LocalChanges.ClearIfNonEmpty();
			RemoteChanges.ClearIfNonEmpty();
		} else if( immediate ) {
			LocalChanges.ReplaceAll( localPending );
			RemoteChanges.ReplaceAll( remotePending );
			_changesListsPopulated = true;
		}
	}
}