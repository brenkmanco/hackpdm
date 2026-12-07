using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using HackPDM.Common;
using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;

using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Data;

namespace HackPDM.FileManager;

/// <summary>View model for the Hack File Manager page: tree, entries, grouping, sorting, details, preview, and PDM commands.</summary>
[Bindable]
public sealed partial class HackFileManagerViewModel : OperationViewModel, IDisposable
{
	private const int SettingsSaveDebounceMs = 300;
	private const int EntryInitialSeedCount = 3;
	private const int EntrySliceSize = 2;
	private const long EntrySliceBudgetMs = 3;
	private static readonly Func<EntryRow, IComparable?> GroupByStatus = static row => row.Status;

	private readonly FileManagerState _state;
	private readonly IPdmWorkflowService _workflow;
	private readonly IEntryFileService _files;
	private readonly IEntryDetailsService _details;
	private readonly IDirectoryTreeService _directoryTree;
	private readonly IEntryListService _entryList;
	private readonly ILocalFileWatcher _localFiles;
	private readonly IFilePickerService? _pickers;
	private readonly Lock _treeLock = new();
	private readonly CancellationTokenSource _pageCancellation = new();
	private readonly Timer _settingsSaveTimer;
	private readonly bool _restoring;
	private readonly string? _selectionFolder;

	private readonly FileWatcherCoordinator _watcherCoordinator;
	private readonly EntryDetailTabController _detailController;
	private readonly EntryPreviewController _previewController;
	private readonly FileManagerPdmCommandHandler _commandHandler;

	private CancellationTokenSource? _treeLoadCancellation;
	private CancellationTokenSource? _sortCancellation;
	private CancellationTokenSource? _flatSyncCancellation;
	private TaskCompletionSource _treeLoadedTcs = new( TaskCreationOptions.RunContinuationsAsynchronously );
	private TaskCompletionSource _listLoadedTcs = new( TaskCreationOptions.RunContinuationsAsynchronously );
	private IReadOnlyList<string> _selectionToRestore;
	private Func<EntryRow, IComparable?> _groupKey = GroupByStatus;
	private int _entriesLoadGeneration;
	private int _dispatchedStaleVersion = -1;
	private int _settingsSaveDirty;
	private EntryRow? _currentDetailEntry;
	private List<EntryRow>? _pendingLocalChanges;
	private List<EntryRow>? _pendingRemoteChanges;
	private int _pendingChangesGeneration;
	private bool _changesListsPopulated;
	private bool _active;
	private bool _isTreeLoadRunning;
	private bool _pendingTreeReload;
	private bool _pendingTreeReloadFromServer;

	public HackFileManagerViewModel(
		FileManagerState state,
		IPdmWorkflowService workflow,
		IEntryFileService files,
		IEntryDetailsService details,
		IDialogService dialogs,
		IOperationReporter reporter,
		IDirectoryTreeService directoryTree,
		IEntryListService entryList,
		ILocalFileWatcher localFiles,
		IFilePickerService? pickers = null ) : base( dialogs, reporter )
	{
		_state = state;
		_workflow = workflow;
		_files = files;
		_details = details;
		_directoryTree = directoryTree;
		_entryList = entryList;
		_localFiles = localFiles;
		_pickers = pickers;

		_settingsSaveTimer = new Timer(
			static s => UiDispatcher.Post( ( (HackFileManagerViewModel)s! ).FlushPendingSettingsSave ),
			this,
			Timeout.Infinite,
			Timeout.Infinite );

		_detailController = new EntryDetailTabController(
			details,
			_pageCancellation,
			OHistories,
			OParents,
			OChildren,
			OProperties,
			OVersions,
			isDisposed: () => IsDisposed,
			getSelectedTab: () => SelectedDetailTab,
			setIsDetailsLoading: v => IsDetailsLoading = v,
			clearSelectedHistory: () => SelectedHistory = null );

		_previewController = new EntryPreviewController(
			details,
			dialogs,
			reporter,
			pickers,
			workflow.OperationLock,
			_pageCancellation,
			isDisposed: () => IsDisposed,
			setPreview: v => Preview = v,
			setIsPreviewLoading: v => IsPreviewLoading = v );

		_watcherCoordinator = new FileWatcherCoordinator(
			state,
			entryList,
			localFiles,
			_pageCancellation,
			_treeLock,
			isDisposed: () => IsDisposed,
			isListLoaded: () => IsListLoaded,
			getLastSelectedNodePath: () => LastSelectedNodePath,
			setLastSelectedNodePath: v => LastSelectedNodePath = v,
			getSelectedDirectory: () => SelectedDirectory,
			getShowInactive: () => ShowInactive,
			getEntriesLoadGeneration: () => Volatile.Read( ref _entriesLoadGeneration ),
			getEntriesSnapshot: () => [ .. Entries ],
			replaceEntries: rows =>
			{
				Entries.ReplaceAll( rows );
				if( !IsGroupingEnabled )
					FlatEntries.ReplaceAll( rows );
			},
			applyEntryLabels: ApplyEntryLabelsImmediate,
			setIsEmptyDirectory: v => IsEmptyDirectory = v,
			requestRefresh: Refresh,
			onTreeChanged: root => TreeLoaded?.Invoke( root ) ?? Task.CompletedTask,
			onFolderChanged: ( folder, kind ) => FolderChanged?.Invoke( folder, kind ),
			onLiveBatchApplying: applying => LiveBatchApplying?.Invoke( applying ),
			onRowsReplaced: replacements => RowsReplaced?.Invoke( replacements ),
			onGroupingChanged: () => GroupingChanged?.Invoke() );

		_commandHandler = new FileManagerPdmCommandHandler(
			state,
			workflow,
			files,
			localFiles,
			dialogs,
			reporter,
			_pageCancellation,
			isDisposed: () => IsDisposed,
			guardAsync: GuardAsync,
			runSerializedOperationAsync: RunSerializedOperationAsync,
			refresh: Refresh,
			applyLocalChangesAsync: _watcherCoordinator.ApplyLocalChangesAsync,
			refreshResumableDownload: RefreshResumableDownload,
			requestGraph: () => GraphRequested?.Invoke() );

		_restoring = true;
		if( state.GroupField is null )
		{
			state.IsGroupingEnabled = UIStorage.ColumnsInfo.GroupingEnabled;
			string? configuredGroup = UIStorage.ColumnsInfo.GroupBy?.FieldName;
			state.GroupField = !string.IsNullOrWhiteSpace( configuredGroup ) && EntryRowKeys.TryGetGroupKey( configuredGroup, out _ )
				? configuredGroup
				: nameof( EntryRow.Status );
		}
		ShowInactive = state.ShowInactive;
		IsGroupingEnabled = state.IsGroupingEnabled;
		GroupField = state.GroupField;
		if( EntryRowKeys.TryGetGroupKey( state.GroupField, out var groupKey ) )
			_groupKey = groupKey;
		_selectionToRestore = state.SelectedEntryNames;
		_selectionFolder = state.SelectedPath;
		_restoring = false;

		IsOperationBusy = _workflow.OperationLock.IsLocked;
		ActiveOperationName = _workflow.OperationLock.ActiveOperation;
		_workflow.OperationLock.StateChanged += OnOperationLockStateChanged;
	}

	public event Action<FileManagerRefresh>? RefreshRequested;
	public event Action? GroupingChanged;
	public event Func<DirectoryNode, Task>? TreeLoaded;
	public event Func<IReadOnlyList<string>, string?, bool, Task>? LocateRequested;
	public event Action<string, LocalChangeKind>? FolderChanged;
	public event Action<bool>? LiveBatchApplying;

	/// <summary>"Show in Dependency Graph": the files are in <see cref="FileManagerState.PendingGraphRoots"/>; the view opens the graph page.</summary>
	public event Action? GraphRequested;
	public event Action<IReadOnlyDictionary<EntryRow, EntryRow?>>? RowsReplaced;

	public bool IsDisposed { get; private set; }
	internal bool IsClearingDetails => _detailController.IsClearingDetails;

	protected override bool IsShuttingDown => IsDisposed;
	public bool HasKeptTree => _state.Tree is not null && ( _state.Stale & FileManagerRefresh.Tree ) == 0;
	public bool IsEntriesStale => ( _state.Stale & FileManagerRefresh.Entries ) != 0;

	[ObservableProperty] public partial bool IsTreeLoaded { get; set; }
	partial void OnIsTreeLoadedChanged( bool value )
	{
		if( value )
			_treeLoadedTcs.TrySetResult();
		else if( _treeLoadedTcs.Task.IsCompleted )
			_treeLoadedTcs = new( TaskCreationOptions.RunContinuationsAsynchronously );
	}

	[ObservableProperty] public partial bool IsListLoaded { get; set; }
	partial void OnIsListLoadedChanged( bool value )
	{
		if( value )
			_listLoadedTcs.TrySetResult();
		else if( _listLoadedTcs.Task.IsCompleted )
			_listLoadedTcs = new( TaskCreationOptions.RunContinuationsAsynchronously );
	}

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

	// S3-18: user-visible error banner & retry state
	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( ShowEmptyState ) )]
	public partial bool HasLoadError { get; set; }

	[ObservableProperty] public partial string LoadErrorMessage { get; set; } = string.Empty;

	public bool ShowEmptyState => !IsEntriesLoading && !HasLoadError && IsEmptyDirectory;
	[ObservableProperty] public partial bool IsDetailsLoading { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( IsNotOperationBusy ) )]
	[NotifyCanExecuteChangedFor( nameof( GetLatestDirectoryCommand ) )]
	[NotifyCanExecuteChangedFor( nameof( GetLatestDirectoryTopCommand ) )]
	[NotifyCanExecuteChangedFor( nameof( CheckoutDirectoryCommand ) )]
	[NotifyCanExecuteChangedFor( nameof( UndoCheckoutDirectoryCommand ) )]
	[NotifyCanExecuteChangedFor( nameof( LogicalDeleteDirectoryCommand ) )]
	[NotifyCanExecuteChangedFor( nameof( RestoreDirectoryCommand ) )]
	[NotifyCanExecuteChangedFor( nameof( RestoreDirectoryRecursiveCommand ) )]
	[NotifyCanExecuteChangedFor( nameof( CommitDirectoryCommand ) )]
	[NotifyCanExecuteChangedFor( nameof( OpenDirectoryCommand ) )]
	[NotifyCanExecuteChangedFor( nameof( LocalDeleteDirectoryCommand ) )]
	[NotifyCanExecuteChangedFor( nameof( GetLatestSelectedCommand ) )]
	[NotifyCanExecuteChangedFor( nameof( CheckoutSelectedCommand ) )]
	[NotifyCanExecuteChangedFor( nameof( UndoCheckoutSelectedCommand ) )]
	[NotifyCanExecuteChangedFor( nameof( LogicalDeleteSelectedCommand ) )]
	[NotifyCanExecuteChangedFor( nameof( CommitSelectedCommand ) )]
	[NotifyCanExecuteChangedFor( nameof( OpenSelectedCommand ) )]
	[NotifyCanExecuteChangedFor( nameof( OpenSelectedLatestRemoteCommand ) )]
	[NotifyCanExecuteChangedFor( nameof( OpenSelectedLatestLocalCommand ) )]
	[NotifyCanExecuteChangedFor( nameof( OpenSelectedFoldersCommand ) )]
	[NotifyCanExecuteChangedFor( nameof( LocalDeleteSelectedCommand ) )]
	[NotifyCanExecuteChangedFor( nameof( PermanentDeleteSelectedCommand ) )]
	[NotifyCanExecuteChangedFor( nameof( UploadPreviewImageCommand ) )]
	[NotifyCanExecuteChangedFor( nameof( ResumeSavedDownloadCommand ) )]
	[NotifyCanExecuteChangedFor( nameof( ClearSavedDownloadCommand ) )]
	[NotifyCanExecuteChangedFor( nameof( DownloadHistoryCommand ) )]
	[NotifyCanExecuteChangedFor( nameof( DownloadHistoryToTempCommand ) )]
	[NotifyCanExecuteChangedFor( nameof( DownloadHistoryOverwriteCommand ) )]
	[NotifyCanExecuteChangedFor( nameof( OpenHistoryFromTempCommand ) )]
	[NotifyCanExecuteChangedFor( nameof( OpenHistoryOverwriteCommand ) )]
	[NotifyCanExecuteChangedFor( nameof( MoveHistoryToTempCommand ) )]
	[NotifyCanExecuteChangedFor( nameof( MoveHistoryToWorkingCommand ) )]
	[NotifyCanExecuteChangedFor( nameof( DownloadHistoryWithDependenciesCommand ) )]
	public partial bool IsOperationBusy { get; private set; }

	public bool IsNotOperationBusy => !IsOperationBusy;

	[ObservableProperty] public partial string? ActiveOperationName { get; private set; }

	[ObservableProperty]
	[NotifyCanExecuteChangedFor( nameof( ResumeSavedDownloadCommand ) )]
	[NotifyCanExecuteChangedFor( nameof( ClearSavedDownloadCommand ) )]
	public partial bool HasResumableDownload { get; private set; }

	[ObservableProperty] public partial string ResumableDownloadSummary { get; private set; } = string.Empty;

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( IsPreviewVisible ) )]
	[NotifyPropertyChangedFor( nameof( IsNoPreviewVisible ) )]
	[NotifyPropertyChangedFor( nameof( IsPreviewBusy ) )]
	[NotifyPropertyChangedFor( nameof( PreviewStatusText ) )]
	public partial bool IsPreviewLoading { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( IsPreviewVisible ) )]
	[NotifyPropertyChangedFor( nameof( IsNoPreviewVisible ) )]
	[NotifyPropertyChangedFor( nameof( IsPreviewBusy ) )]
	[NotifyPropertyChangedFor( nameof( PreviewStatusText ) )]
	public partial bool IsPreviewDecoding { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( IsPreviewVisible ) )]
	[NotifyPropertyChangedFor( nameof( IsNoPreviewVisible ) )]
	public partial EntryPreview? Preview { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( IsPreviewVisible ) )]
	[NotifyPropertyChangedFor( nameof( IsNoPreviewVisible ) )]
	public partial bool HasPreviewImage { get; set; }

	partial void OnPreviewChanged( EntryPreview? value )
	{
		if( value is null )
		{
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
	[ObservableProperty] public partial bool IsHistoryTabLoaded { get; set; }
	[ObservableProperty] public partial bool IsChangesTabLoaded { get; set; }
	[ObservableProperty] public partial bool IsParentTabLoaded { get; set; }
	[ObservableProperty] public partial bool IsChildTabLoaded { get; set; }
	[ObservableProperty] public partial bool IsPropertiesTabLoaded { get; set; }
	[ObservableProperty] public partial bool IsInfoTabLoaded { get; set; }
	[ObservableProperty] public partial bool IsInspectorLoaded { get; set; }
	public bool IsChangesTabSelected { get; set; }
	public int LocalChangesCount => _changesListsPopulated ? LocalChanges.Count : ( _pendingLocalChanges?.Count ?? LocalChanges.Count );
	public int RemoteChangesCount => _changesListsPopulated ? RemoteChanges.Count : ( _pendingRemoteChanges?.Count ?? RemoteChanges.Count );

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
		if( _restoring )
			return;
		_state.IsGroupingEnabled = value;
		UIStorage.ColumnsInfo.GroupingEnabled = value;
		ScheduleSettingsSave();
		GroupingChanged?.Invoke();
	}

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( ActiveGroupFieldName ) )]
	[NotifyPropertyChangedFor( nameof( GroupedByLabelText ) )]
	public partial string? GroupField { get; set; }

	partial void OnGroupFieldChanged( string? value )
	{
		if( _restoring )
			return;
		_state.GroupField = value;
		if( !string.IsNullOrWhiteSpace( value ) )
		{
			UIStorage.ColumnsInfo.GroupBy.FieldName = value;
			ScheduleSettingsSave();
		}
	}

	public RangeObservableCollection<EntryRow> Entries { get; } = [];
	public RangeObservableCollection<EntryRow> FlatEntries { get; } = [];
	public RangeObservableCollection<EntryRow> LocalChanges { get; } = [];
	public RangeObservableCollection<EntryRow> RemoteChanges { get; } = [];
	public RangeObservableCollection<HistoryRow> OHistories { get; } = [];
	public RangeObservableCollection<ParentRow> OParents { get; } = [];
	public RangeObservableCollection<ChildrenRow> OChildren { get; } = [];
	public RangeObservableCollection<PropertiesRow> OProperties { get; } = [];
	public RangeObservableCollection<VersionRow> OVersions { get; } = [];

	public Func<EntryRow, IComparable?>? ActiveGroupKey => IsGroupingEnabled ? _groupKey : null;
	public string ActiveGroupFieldName => GroupField ?? nameof( EntryRow.Status );
	public string GroupedByLabelText => $"Grouped by {ActiveGroupFieldName}";
	public IReadOnlySet<string> ExpandedPaths => _state.ExpandedPaths;
	public (string Field, bool Descending)? EntrySort => _state.Sort;

	public HistoryRow? SelectedHistory
	{
		get;
		set
		{
			field = value;
			UploadPreviewImageCommand.NotifyCanExecuteChanged();
		}
	}

	public DirectoryRef? SelectedDirectory
	{
		get => _state.SelectedDirectory;
		set
		{
			_state.SelectedDirectory = value;
			LastSelectedNodePath = value?.TreePath;
			NotifyDirectoryCommandsChanged();
		}
	}

	public string? LastSelectedNodePath
	{
		get => _state.SelectedPath;
		set => _state.SelectedPath = value;
	}

	public string? SelectedDetailTab
	{
		get => _state.SelectedDetailTab;
		set => _state.SelectedDetailTab = value;
	}

	[ObservableProperty]
	public partial IReadOnlyList<EntryRow> SelectedEntries { get; set; } = [];

	partial void OnSelectedEntriesChanged( IReadOnlyList<EntryRow> value )
	{
		if( IsListLoaded && !IsDisposed )
		{
			List<string> names = new( value.Count );
			for( int i = 0; i < value.Count; i++ )
			{
				if( value[ i ].Name is { } name )
					names.Add( name );
			}
			_state.SelectedEntryNames = names;
		}
		SelectionLabel = EntryListPresentationLogic.FormatSelectionLabel( value );
		NotifySelectionCommandsChanged();
	}

	private string? SelectedLocalDirectory => _files.ResolveLocalDirectory( LastSelectedNodePath );

	public Task WaitForTreeLoadedAsync( CancellationToken token = default )
		=> IsTreeLoaded ? Task.CompletedTask : _treeLoadedTcs.Task.WaitAsync( token );

	public Task WaitForListLoadedAsync( CancellationToken token = default )
		=> IsListLoaded ? Task.CompletedTask : _listLoadedTcs.Task.WaitAsync( token );

	internal Task<int> CountTreeAsync( DirectoryNode root, CancellationToken token = default )
		=> Task.Run( () =>
		{
			lock( _treeLock )
				return root.CountRecursive();
		}, token );

	internal Task<(DirectoryNode? Filtered, int Count)> FilterTreeAsync( DirectoryNode root, string query, CancellationToken token = default )
		=> Task.Run( () =>
		{
			token.ThrowIfCancellationRequested();
			lock( _treeLock )
			{
				DirectoryNode? filtered = string.IsNullOrEmpty( query ) ? root : root.Filter( query );
				int count = filtered?.CountRecursive() ?? 0;
				return (filtered, count);
			}
		}, token );

	internal Task<(DirectoryTreePlanNode? Plan, int ShownCount, int TotalCount)> BuildTreePlanAsync(
		DirectoryNode root,
		string query,
		CancellationToken token = default )
		=> Task.Run( () =>
		{
			token.ThrowIfCancellationRequested();
			IReadOnlySet<string> expandedSnapshot;
			lock( _treeLock )
			{
				expandedSnapshot = _state.ExpandedPaths.Count > 0
					? new HashSet<string>( _state.ExpandedPaths, StringComparer.OrdinalIgnoreCase )
					: new HashSet<string>( StringComparer.OrdinalIgnoreCase );
				return DirectoryTreePlan.FilterAndBuildPlan( root, query, expandedSnapshot, token );
			}
		}, token );

	public (IReadOnlyList<string> Segments, string? FileName, bool NotifyOnFailure)? Activate()
	{
		if( !_active && !IsDisposed )
		{
			_active = true;
			_state.LivePages++;
			_state.LocateWithOptionsRequested += ForwardLocateAsync;
			_workflow.ResumableDownloadChanged += OnWorkflowResumableDownloadChanged;
			AppComposition.StatusLog.OperationCompleted += OnStatusOperationCompleted;
			_watcherCoordinator.StartWatchingAsync( PwaPaths.Vault );
		}
		RefreshResumableDownload();
		return _state.TakePendingLocateWithOptions();
	}

	private Task ForwardLocateAsync( IReadOnlyList<string> segments, string? fileName, bool notifyOnFailure )
		=> LocateRequested?.Invoke( segments, fileName, notifyOnFailure ) ?? Task.CompletedTask;

	private void OnWorkflowResumableDownloadChanged()
	{
		if( !IsDisposed )
			UiDispatcher.RunOrPost( RefreshResumableDownload );
	}

	// S3-15: refresh visible FileManager when an operation (such as StatusDialog ResumeDownload) marks state stale
	private void OnStatusOperationCompleted()
	{
		if( IsDisposed || !_active )
			return;
		UiDispatcher.Post( () =>
		{
			if( !IsDisposed && _active && _state.Stale != FileManagerRefresh.None && _state.StaleVersion != _dispatchedStaleVersion )
			{
				_dispatchedStaleVersion = _state.StaleVersion;
				RefreshRequested?.Invoke( _state.Stale );
			}
		} );
	}

	public void RefreshResumableDownload()
	{
		if( !IsDisposed )
			_ = RefreshResumableDownloadAsync();
	}

	private async Task RefreshResumableDownloadAsync()
	{
		try
		{
			CancellationToken ct = _pageCancellation.Token;
			DownloadResumeState? state = await Task.Run( () => _workflow.GetResumableDownload(), ct );
			if( IsDisposed || ct.IsCancellationRequested )
				return;
			HasResumableDownload = state is { HasRemainingWork: true };
			ResumableDownloadSummary = state is { HasRemainingWork: true } ? state.FormatSummary() : string.Empty;
		}
		catch( OperationCanceledException ) { }
		catch( Exception ex )
		{
			HackLogger.Warn( "FileManager", $"Could not check resumable download state: {ex.Message}", ex );
		}
	}

	internal void ScheduleSettingsSave()
	{
		if( IsDisposed )
			return;
		Interlocked.Exchange( ref _settingsSaveDirty, 1 );
		try { _settingsSaveTimer.Change( SettingsSaveDebounceMs, Timeout.Infinite ); }
		catch( ObjectDisposedException ) { }
	}

	internal void FlushPendingSettingsSave()
	{
		try { _settingsSaveTimer.Change( Timeout.Infinite, Timeout.Infinite ); }
		catch( ObjectDisposedException ) { }
		if( Interlocked.Exchange( ref _settingsSaveDirty, 0 ) != 0 )
			UIStorage.SaveSafe();
	}

	public void Dispose()
	{
		if( IsDisposed )
			return;
		FlushPendingSettingsSave();
		IsDisposed = true;
		_workflow.OperationLock.StateChanged -= OnOperationLockStateChanged;
		if( _active )
		{
			_active = false;
			_state.LivePages--;
			_state.LocateWithOptionsRequested -= ForwardLocateAsync;
			_workflow.ResumableDownloadChanged -= OnWorkflowResumableDownloadChanged;
			AppComposition.StatusLog.OperationCompleted -= OnStatusOperationCompleted;
		}
		try { _pageCancellation.Cancel(); }
		finally { _pageCancellation.Dispose(); }
		_settingsSaveTimer.Dispose();
		_treeLoadedTcs.TrySetCanceled();
		_listLoadedTcs.TrySetCanceled();
		CtsHelper.CancelAndDispose( ref _treeLoadCancellation );
		CtsHelper.CancelAndDispose( ref _sortCancellation );
		CtsHelper.CancelAndDispose( ref _flatSyncCancellation );
		_detailController.Dispose();
		_previewController.Dispose();
		_watcherCoordinator.Dispose();
		GC.SuppressFinalize( this );
	}

	public void RefreshFromServer()
	{
		HasLoadError = false;
		LoadErrorMessage = string.Empty;
		_state.MarkStale( FileManagerRefresh.All );
		_dispatchedStaleVersion = _state.StaleVersion;
		RefreshRequested?.Invoke( FileManagerRefresh.All );
	}

	[RelayCommand]
	private void RetryLoad() => RefreshFromServer();

	private void Refresh( FileManagerRefresh what )
	{
		_state.MarkStale( what );
		_dispatchedStaleVersion = _state.StaleVersion;
		RefreshRequested?.Invoke( what );
	}

	public void SetExpanded( string? treePath, bool expanded )
	{
		if( string.IsNullOrEmpty( treePath ) || IsDisposed )
			return;
		lock( _treeLock )
		{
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
		return EntryListPresentationLogic.MatchSelectionToRestore( names, _selectionFolder, LastSelectedNodePath, Entries );
	}

	internal Task NotifyLocateFailedAsync( string message )
		=> Dialogs.ShowMessageAsync( message, "Locate Entry", MessageBoxButtons.OK, MessageBoxIcon.Warning );

	public async Task LoadDirectoryTreeAsync( bool fromServer = false )
	{
		if( IsDisposed )
			return;
		if( _isTreeLoadRunning )
		{
			_pendingTreeReload = true;
			_pendingTreeReloadFromServer |= fromServer;
			CtsHelper.CancelAndDispose( ref _treeLoadCancellation );
			return;
		}
		_isTreeLoadRunning = true;
		try
		{
			bool nextFromServer = fromServer;
			while( !IsDisposed )
			{
				_pendingTreeReload = false;
				_pendingTreeReloadFromServer = false;
				IsTreeLoaded = false;
				IsTreeLoading = true;
				HasLoadError = false;
				LoadErrorMessage = string.Empty;
				TreeLoadingStatus = !nextFromServer && HasKeptTree ? "Restoring folder tree…" : "Fetching folder structure from Odoo…";
				CancellationTokenSource iterCts = CtsHelper.Replace( ref _treeLoadCancellation );
				CancellationTokenSource? linked = null;
				try
				{
					linked = CancellationTokenSource.CreateLinkedTokenSource( iterCts.Token, _pageCancellation.Token );
					CancellationToken token = linked.Token;
					IProgress<string> progress = new UiThreadProgress<string>( status =>
					{
						if( !IsDisposed && IsTreeLoading )
							TreeLoadingStatus = status;
					} );
					DirectoryNode? root = !nextFromServer && HasKeptTree
						? _state.Tree
						: await Task.Run( () => _directoryTree.LoadAsync( progress, token ), token );
					token.ThrowIfCancellationRequested();
					if( root is not null && !ReferenceEquals( root, _state.Tree ) )
						_state.TreeRefreshed( root );
					if( root is not null && !IsDisposed && TreeLoaded is { } handler )
						await handler( root );
				}
				catch( OperationCanceledException ) when( _pendingTreeReload && !IsDisposed && !_pageCancellation.IsCancellationRequested )
				{
					nextFromServer = _pendingTreeReloadFromServer;
					continue;
				}
				catch( OperationCanceledException ) { break; }
				catch( ObjectDisposedException ) { break; }
				catch( Exception ex )
				{
					HackLogger.Error( "FileManager", $"Loading directory tree failed: {ex.Message}", ex );
					if( !IsDisposed )
					{
						HasLoadError = true;
						LoadErrorMessage = $"Failed to load folder tree: {ex.Message}";
					}
					break;
				}
				finally
				{
					linked?.Dispose();
				}

				if( !_pendingTreeReload )
					break;
				nextFromServer = _pendingTreeReloadFromServer;
			}
		}
		finally
		{
			CtsHelper.CancelAndDispose( ref _treeLoadCancellation );
			if( !IsDisposed )
			{
				IsTreeLoading = false;
				IsTreeLoaded = true;
			}
			_isTreeLoadRunning = false;
		}
	}

	public async Task LoadEntriesAsync( CancellationToken token = default )
	{
		if( IsDisposed )
			return;
		IsListLoaded = false;
		CtsHelper.CancelAndDispose( ref _sortCancellation );
		int generation = Interlocked.Increment( ref _entriesLoadGeneration );
		_watcherCoordinator.ClearPendingDuringLoad();
		CancellationTokenSource? linked = CtsHelper.TryLink( token, _pageCancellation );
		if( linked is null )
			return;
		using CancellationTokenSource linkedGuard = linked;
		token = linked.Token;

		HasLoadError = false;
		LoadErrorMessage = string.Empty;

		if( SelectedDirectory is { } target && !_state.TryGetEntries( target.TreePath, ShowInactive, out _ ) )
		{
			EntriesLoadingStatus = $"Opening {target.Name}…";
			IsEntriesProgressIndeterminate = true;
			EntriesLoadingPercent = 0;
			IsEmptyDirectory = false;
			IsEntriesLoading = true;
		}

		try
		{
			await WaitForTreeLoadedAsync( token );
			if( SelectedDirectory is not { } directory )
			{
				Entries.ClearIfNonEmpty();
				SelectedEntries = [];
				ClearDetails();
				Preview = null;
				IsDetailsLoading = false;
				IsPreviewLoading = false;
				IsEmptyDirectory = false;
				return;
			}

			bool includeDeleted = ShowInactive;
			if( !_state.TryGetEntries( directory.TreePath, includeDeleted, out EntryListResult? result ) )
			{
				Entries.ClearIfNonEmpty();
				EntriesLoadingStatus = $"Fetching {directory.Name}…";
				IsEntriesProgressIndeterminate = true;
				IsEmptyDirectory = false;
				IsEntriesLoading = true;

				IProgress<EntryLoadProgress> progress = new UiThreadProgress<EntryLoadProgress>( p =>
				{
					if( IsDisposed || generation != Volatile.Read( ref _entriesLoadGeneration ) )
						return;
					EntriesLoadingStatus = p.Phase;
					IsEntriesProgressIndeterminate = p.Total <= 0;
					if( p.Total > 0 )
						EntriesLoadingPercent = Math.Clamp( p.Completed * 100.0 / p.Total, 0, 100 );
				} );

				result = await Task.Run(
					() => _entryList.LoadAsync( directory.DirectoryId, directory.TreePath, includeDeleted, filterUnknownTypes: true, progress, token ),
					token );
				token.ThrowIfCancellationRequested();
				_state.RememberEntries( directory.TreePath, includeDeleted, result );
			}

			var sort = _state.Sort;
			PreparedEntriesPresentation prepared = await Task.Run(
				() => EntryListPresentationLogic.PreparePresentation( result, sort ),
				token );
			token.ThrowIfCancellationRequested();
			if( IsDisposed || generation != Volatile.Read( ref _entriesLoadGeneration ) )
				return;

			// F9: seed viewport first, then append remaining entries in yielded 25-row slices
			await ApplyEntriesSlicedAsync( prepared.Rows, generation, token );
			if( IsDisposed || token.IsCancellationRequested || generation != Volatile.Read( ref _entriesLoadGeneration ) )
				return;

			IsEmptyDirectory = Entries.Count == 0;
			ApplyEntryHeaderLabelsOnly( result, prepared.LocalPending.Count, prepared.RemotePending.Count, prepared.ModifiedCount );
			GroupingChanged?.Invoke();

			_pendingLocalChanges = prepared.LocalPending;
			_pendingRemoteChanges = prepared.RemotePending;
			_pendingChangesGeneration = generation;
			if( IsChangesTabSelected )
			{
				await ApplyChangesListsSlicedAsync( prepared.LocalPending, prepared.RemotePending, generation, token );
				if( !IsDisposed && !token.IsCancellationRequested && generation == Volatile.Read( ref _entriesLoadGeneration ) )
					_changesListsPopulated = true;
			}
			else
			{
				_changesListsPopulated = false;
				LocalChanges.ClearIfNonEmpty();
				RemoteChanges.ClearIfNonEmpty();
			}
		}
		catch( OperationCanceledException ) { }
		catch( ObjectDisposedException ) { }
		catch( Exception e )
		{
			HackLogger.Error( "FileManager", $"Loading entries failed: {e.Message}", e );
			if( !IsDisposed && generation == Volatile.Read( ref _entriesLoadGeneration ) )
			{
				HasLoadError = true;
				LoadErrorMessage = $"Could not load folder entries: {e.Message}";
			}
		}
		finally
		{
			if( !IsDisposed )
			{
				bool currentGeneration = generation == Volatile.Read( ref _entriesLoadGeneration );
				if( currentGeneration )
					IsEntriesLoading = false;
				if( !linked.IsCancellationRequested )
				{
					IsListLoaded = true;
					_watcherCoordinator.ReplayPendingDuringLoadIfAny();
				}
				else if( currentGeneration )
				{
					_watcherCoordinator.ClearPendingDuringLoad();
				}
			}
		}
	}

	public async Task EnsureChangesListsPopulatedAsync()
	{
		if( IsDisposed || _changesListsPopulated || !IsChangesTabSelected )
			return;
		List<EntryRow>? local = _pendingLocalChanges;
		List<EntryRow>? remote = _pendingRemoteChanges;
		int generation = _pendingChangesGeneration;
		if( local is null || remote is null || generation != Volatile.Read( ref _entriesLoadGeneration ) )
			return;
		try
		{
			await ApplyChangesListsSlicedAsync( local, remote, generation, _pageCancellation.Token );
			if( !IsDisposed && generation == Volatile.Read( ref _entriesLoadGeneration ) )
				_changesListsPopulated = true;
		}
		catch( OperationCanceledException ) { }
		catch( ObjectDisposedException ) { }
	}

	private async Task ApplyEntriesSlicedAsync( List<EntryRow> rows, int generation, CancellationToken token )
	{
		CtsHelper.CancelAndDispose( ref _flatSyncCancellation );
		bool syncFlat = !IsGroupingEnabled;
		if( !syncFlat )
			FlatEntries.ClearIfNonEmpty();

		if( rows.Count <= EntryInitialSeedCount )
		{
			Entries.ReplaceAll( rows );
			if( syncFlat )
				FlatEntries.ReplaceAll( rows );
			return;
		}

		List<EntryRow> seed = rows.GetRange( 0, EntryInitialSeedCount );
		Entries.ReplaceAll( seed );
		if( syncFlat )
			FlatEntries.ReplaceAll( seed );
		await UiDispatcher.YieldSliceAsync( token );
		for( int offset = EntryInitialSeedCount; offset < rows.Count; )
		{
			token.ThrowIfCancellationRequested();
			if( IsDisposed || generation != Volatile.Read( ref _entriesLoadGeneration ) )
				return;
			syncFlat = !IsGroupingEnabled;
			if( !syncFlat )
				FlatEntries.ClearIfNonEmpty();
			Stopwatch sw = Stopwatch.StartNew();
			int added = 0;
			while( offset < rows.Count && added < EntrySliceSize )
			{
				EntryRow row = rows[ offset++ ];
				Entries.Add( row );
				if( syncFlat )
					FlatEntries.Add( row );
				added++;
				if( sw.ElapsedMilliseconds >= EntrySliceBudgetMs )
					break;
			}
			if( offset < rows.Count )
				await UiDispatcher.YieldSliceAsync( token );
		}
	}

	public void ClearFlatEntries()
	{
		CtsHelper.CancelAndDispose( ref _flatSyncCancellation );
		FlatEntries.ClearIfNonEmpty();
	}

	public async Task SyncFlatEntriesSlicedAsync()
	{
		if( IsDisposed || IsGroupingEnabled )
			return;
		CancellationTokenSource opCts = CtsHelper.Replace( ref _flatSyncCancellation );
		CancellationTokenSource? linked = CtsHelper.TryLink( opCts.Token, _pageCancellation );
		if( linked is null )
			return;
		using CancellationTokenSource linkedGuard = linked;
		CancellationToken token = linked.Token;

		List<EntryRow> snapshot = [ .. Entries ];
		try
		{
			if( snapshot.Count <= EntryInitialSeedCount )
			{
				FlatEntries.ReplaceAll( snapshot );
				return;
			}

			FlatEntries.ReplaceAll( snapshot.GetRange( 0, EntryInitialSeedCount ) );
			await UiDispatcher.YieldSliceAsync( token );
			for( int offset = EntryInitialSeedCount; offset < snapshot.Count; )
			{
				token.ThrowIfCancellationRequested();
				if( IsDisposed || IsGroupingEnabled )
					return;
				Stopwatch sw = Stopwatch.StartNew();
				int added = 0;
				while( offset < snapshot.Count && added < EntrySliceSize )
				{
					FlatEntries.Add( snapshot[ offset++ ] );
					added++;
					if( sw.ElapsedMilliseconds >= EntrySliceBudgetMs )
						break;
				}
				if( offset < snapshot.Count )
					await UiDispatcher.YieldSliceAsync( token );
			}
		}
		catch( OperationCanceledException ) { }
		catch( ObjectDisposedException ) { }
	}

	private async Task ApplyChangesListsSlicedAsync(
		List<EntryRow> localPending,
		List<EntryRow> remotePending,
		int generation,
		CancellationToken token )
	{
		if( localPending.Count > 0 || remotePending.Count > 0 )
			await UiDispatcher.YieldSliceAsync( token );
		await ApplySingleCollectionSlicedAsync( LocalChanges, localPending, generation, token );
		if( IsDisposed || token.IsCancellationRequested || generation != Volatile.Read( ref _entriesLoadGeneration ) )
			return;
		await ApplySingleCollectionSlicedAsync( RemoteChanges, remotePending, generation, token );
	}

	private async Task ApplySingleCollectionSlicedAsync(
		RangeObservableCollection<EntryRow> target,
		List<EntryRow> source,
		int generation,
		CancellationToken token )
	{
		if( source.Count <= EntrySliceSize )
		{
			target.ReplaceAll( source );
			return;
		}

		target.ReplaceAll( source.GetRange( 0, EntrySliceSize ) );
		await UiDispatcher.YieldSliceAsync( token );
		for( int offset = EntrySliceSize; offset < source.Count; )
		{
			token.ThrowIfCancellationRequested();
			if( IsDisposed || generation != Volatile.Read( ref _entriesLoadGeneration ) )
				return;
			Stopwatch sw = Stopwatch.StartNew();
			int added = 0;
			while( offset < source.Count && added < EntrySliceSize )
			{
				target.Add( source[ offset++ ] );
				added++;
				if( sw.ElapsedMilliseconds >= EntrySliceBudgetMs )
					break;
			}
			if( offset < source.Count )
				await UiDispatcher.YieldSliceAsync( token );
		}
	}

	private void ApplyEntryHeaderLabelsOnly(
		EntryListResult result,
		int localPendingCount,
		int remotePendingCount,
		int modifiedCount )
	{
		EntryLabelsSnapshot labels = EntryListPresentationLogic.FormatLabels( result, localPendingCount, remotePendingCount, modifiedCount );
		EntriesLabel = labels.EntriesLabel;
		EntriesLabelLocal = labels.EntriesLabelLocal;
		EntriesLabelRemote = labels.EntriesLabelRemote;
		EntriesLabelModified = labels.EntriesLabelModified;
		LocalChangesHeader = labels.LocalChangesHeader;
		RemoteChangesHeader = labels.RemoteChangesHeader;
		ChangesTabHeader = labels.ChangesTabHeader;
	}

	private void ApplyEntryLabelsImmediate(
		EntryListResult result,
		List<EntryRow> localPending,
		List<EntryRow> remotePending,
		int modifiedCount )
	{
		ApplyEntryHeaderLabelsOnly( result, localPending.Count, remotePending.Count, modifiedCount );
		_pendingLocalChanges = localPending;
		_pendingRemoteChanges = remotePending;
		_pendingChangesGeneration = Volatile.Read( ref _entriesLoadGeneration );
		if( IsChangesTabSelected )
		{
			LocalChanges.ReplaceAll( localPending );
			RemoteChanges.ReplaceAll( remotePending );
			_changesListsPopulated = true;
		}
		else
		{
			_changesListsPopulated = false;
			LocalChanges.ClearIfNonEmpty();
			RemoteChanges.ClearIfNonEmpty();
		}
	}

	public Task ApplyLocalChangesAsync( IReadOnlyList<LocalFileChange> batch )
		=> _watcherCoordinator.ApplyLocalChangesAsync( batch );

	public void ClearDetails()
	{
		_currentDetailEntry = null;
		_detailController.ClearDetails();
	}

	public async Task ShowEntryDetailsAsync( EntryRow? entry )
	{
		if( IsDisposed )
			return;
		if( entry is null && _currentDetailEntry is null )
			return;
		_currentDetailEntry = entry;

		// S3-03: ClearDetails BEFORE creating preview/detail CTS tokens so collection Reset cannot cancel them.
		_detailController.ClearDetails();
		await Task.WhenAll(
			_detailController.LoadForSelectionAsync( entry ),
			_previewController.LoadEntryPreviewAsync( entry ) );
	}

	public Task LoadSelectedDetailTabAsync( EntryRow? entry )
		=> _detailController.LoadSelectedDetailTabAsync( entry );

	public Task PreviewVersionAsync( int? versionId, string? localPath = null )
		=> _previewController.PreviewVersionAsync( versionId, localPath );

	[RelayCommand]
	private void GroupBy( string? propertyName )
	{
		if( !EntryRowKeys.TryGetGroupKey( propertyName, out var key ) )
			return;
		// F9: short-circuit when GroupField & IsGroupingEnabled are already active
		if( IsGroupingEnabled && string.Equals( GroupField, propertyName, StringComparison.Ordinal ) )
			return;
		_groupKey = key;
		GroupField = propertyName;
		if( !IsGroupingEnabled )
			IsGroupingEnabled = true;
		else
			GroupingChanged?.Invoke();
	}

	public async Task SortEntriesAsync( string? fieldName, bool descending )
	{
		if( IsDisposed || !EntryRowKeys.TryGetSortKey( fieldName, out var key ) )
			return;

		_state.Sort = (fieldName!, descending);
		CancellationTokenSource nextSort = CtsHelper.Replace( ref _sortCancellation );
		CancellationTokenSource? linked = CtsHelper.TryLink( nextSort.Token, _pageCancellation );
		if( linked is null )
			return;
		using CancellationTokenSource linkedGuard = linked;
		CancellationToken token = linked.Token;

		int generation = Volatile.Read( ref _entriesLoadGeneration );
		List<EntryRow> snapshot = [ .. Entries ];
		try
		{
			List<EntryRow> sorted = await Task.Run( () => EntryListPresentationLogic.SortRows( snapshot, key, descending ), token );
			if( IsDisposed || token.IsCancellationRequested || generation != Volatile.Read( ref _entriesLoadGeneration ) )
				return;

			LiveBatchApplying?.Invoke( true );
			try
			{
				await ApplyEntriesSlicedAsync( sorted, generation, token );
				if( IsDisposed || token.IsCancellationRequested || generation != Volatile.Read( ref _entriesLoadGeneration ) )
					return;
				if( SelectedEntries.Count > 0 )
					RowsReplaced?.Invoke( new Dictionary<EntryRow, EntryRow?>() );
				// F9: avoid redundant SetSelectionBatch + RestoreSortArrow cascade when flat mode is active
				if( IsGroupingEnabled )
					GroupingChanged?.Invoke();
			}
			finally
			{
				LiveBatchApplying?.Invoke( false );
			}
		}
		catch( OperationCanceledException ) { }
		catch( ObjectDisposedException ) { }
		catch( Exception ex )
		{
			HackLogger.Warn( "FileManager", $"Sorting entries by '{fieldName}' failed: {ex.Message}", ex );
		}
	}

	private void OnOperationLockStateChanged()
	{
		if( !IsDisposed )
			UiDispatcher.RunOrPost( SyncOperationLockState );
	}

	private void SyncOperationLockState()
	{
		if( IsDisposed )
			return;
		bool wasBusy = IsOperationBusy;
		ActiveOperationName = _workflow.OperationLock.ActiveOperation;
		IsOperationBusy = _workflow.OperationLock.IsLocked;
		if( wasBusy && !IsOperationBusy && _active && _state.Stale != FileManagerRefresh.None && _state.StaleVersion != _dispatchedStaleVersion )
		{
			_dispatchedStaleVersion = _state.StaleVersion;
			RefreshRequested?.Invoke( _state.Stale );
		}
	}

	private async Task<bool> RunSerializedOperationAsync( string operationName, Func<Task> work )
	{
		if( IsDisposed )
			return false;
		using IDisposable? lease = _workflow.OperationLock.TryAcquire( operationName );
		if( lease is null )
		{
			await Dialogs.ShowMessageAsync(
				_workflow.OperationLock.FormatBusyMessage( operationName ),
				"Operation In Progress",
				MessageBoxButtons.OK,
				MessageBoxIcon.Information );
			return false;
		}
		SyncOperationLockState();
		await work();
		return true;
	}

	private void NotifyDirectoryCommandsChanged()
	{
		GetLatestDirectoryCommand.NotifyCanExecuteChanged();
		GetLatestDirectoryTopCommand.NotifyCanExecuteChanged();
		CheckoutDirectoryCommand.NotifyCanExecuteChanged();
		UndoCheckoutDirectoryCommand.NotifyCanExecuteChanged();
		LogicalDeleteDirectoryCommand.NotifyCanExecuteChanged();
		RestoreDirectoryCommand.NotifyCanExecuteChanged();
		RestoreDirectoryRecursiveCommand.NotifyCanExecuteChanged();
		CommitDirectoryCommand.NotifyCanExecuteChanged();
		OpenDirectoryCommand.NotifyCanExecuteChanged();
		LocalDeleteDirectoryCommand.NotifyCanExecuteChanged();
	}

	private void NotifySelectionCommandsChanged()
	{
		GetLatestSelectedCommand.NotifyCanExecuteChanged();
		CheckoutSelectedCommand.NotifyCanExecuteChanged();
		UndoCheckoutSelectedCommand.NotifyCanExecuteChanged();
		LogicalDeleteSelectedCommand.NotifyCanExecuteChanged();
		CommitSelectedCommand.NotifyCanExecuteChanged();
		OpenSelectedCommand.NotifyCanExecuteChanged();
		OpenSelectedLatestRemoteCommand.NotifyCanExecuteChanged();
		OpenSelectedLatestLocalCommand.NotifyCanExecuteChanged();
		ShowSelectedInGraphCommand.NotifyCanExecuteChanged();
		OpenSelectedFoldersCommand.NotifyCanExecuteChanged();
		LocalDeleteSelectedCommand.NotifyCanExecuteChanged();
		PermanentDeleteSelectedCommand.NotifyCanExecuteChanged();
		UploadPreviewImageCommand.NotifyCanExecuteChanged();
	}

	private bool CanRunRemoteDirectoryOp() => FileManagerActionPolicy.CanRunRemoteDirectoryOp( SelectedDirectory, IsOperationBusy );
	private bool CanCommitDirectory() => FileManagerActionPolicy.CanCommitDirectory( SelectedDirectory, IsOperationBusy );
	private bool CanOpenDirectory() => FileManagerActionPolicy.CanOpenDirectory( SelectedDirectory, IsOperationBusy );
	private bool CanLocalDeleteDirectory() => FileManagerActionPolicy.CanLocalDeleteDirectory( SelectedDirectory, IsOperationBusy );

	private bool CanGetLatestSelected() => FileManagerActionPolicy.CanGetLatestSelected( SelectedEntries, IsOperationBusy );
	private bool CanCheckoutSelected() => FileManagerActionPolicy.CanCheckoutSelected( SelectedEntries, IsOperationBusy );
	private bool CanUndoCheckoutSelected() => FileManagerActionPolicy.CanUndoCheckoutSelected( SelectedEntries, OdooDefaults.Instance.OdooId, IsOperationBusy );
	private bool CanCommitSelected() => FileManagerActionPolicy.CanCommitSelected( SelectedEntries, IsOperationBusy );
	private bool CanLogicalDeleteSelected() => FileManagerActionPolicy.CanLogicalDeleteSelected( SelectedEntries, IsOperationBusy );
	private bool CanOpenSelected() => FileManagerActionPolicy.CanOpenSelected( SelectedEntries, IsOperationBusy );
	private bool CanOpenSelectedLatestRemote() => FileManagerActionPolicy.CanOpenSelectedLatestRemote( SelectedEntries, IsOperationBusy );
	private bool CanOpenSelectedLatestLocal() => FileManagerActionPolicy.CanOpenSelectedLatestLocal( SelectedEntries, IsOperationBusy );
	private bool CanShowInGraph() => FileManagerActionPolicy.CanShowInGraph( SelectedEntries );
	private bool CanOpenSelectedFolders() => FileManagerActionPolicy.CanOpenSelectedFolders( SelectedEntries, IsOperationBusy );
	private bool CanLocalDeleteSelected() => FileManagerActionPolicy.CanLocalDeleteSelected( SelectedEntries, IsOperationBusy );
	private bool CanPermanentDeleteSelected() => FileManagerActionPolicy.CanPermanentDeleteSelected( SelectedEntries, IsOperationBusy );
	private bool CanUploadPreview() => FileManagerActionPolicy.CanUploadPreview( SelectedEntries, SelectedHistory?.Version, IsOperationBusy );
	private bool CanResumeSavedDownload() => FileManagerActionPolicy.CanResumeSavedDownload( HasResumableDownload, IsOperationBusy );
	private bool CanClearSavedDownload() => FileManagerActionPolicy.CanClearSavedDownload( HasResumableDownload, IsOperationBusy );
	private bool CanRunHistoryAction() => FileManagerActionPolicy.CanRunHistoryAction( IsOperationBusy );

	[RelayCommand( CanExecute = nameof( CanRunRemoteDirectoryOp ) )]
	private Task GetLatestDirectoryAsync() => _commandHandler.RunOnDirectoryAsync( SelectedDirectory, "Getting the latest of", true, _workflow.GetLatestAsync );

	[RelayCommand( CanExecute = nameof( CanRunRemoteDirectoryOp ) )]
	private Task GetLatestDirectoryTopAsync() => _commandHandler.RunOnDirectoryAsync( SelectedDirectory, "Getting the latest of", false, _workflow.GetLatestAsync );

	[RelayCommand( CanExecute = nameof( CanRunRemoteDirectoryOp ) )]
	private Task CheckoutDirectoryAsync() => _commandHandler.CheckoutDirectoryAsync( SelectedDirectory );

	[RelayCommand( CanExecute = nameof( CanRunRemoteDirectoryOp ) )]
	private Task UndoCheckoutDirectoryAsync() => _commandHandler.UndoCheckoutDirectoryAsync( SelectedDirectory );

	[RelayCommand( CanExecute = nameof( CanRunRemoteDirectoryOp ) )]
	private Task LogicalDeleteDirectoryAsync() => _commandHandler.LogicalDeleteDirectoryAsync( SelectedDirectory );

	[RelayCommand( CanExecute = nameof( CanRunRemoteDirectoryOp ) )]
	private Task RestoreDirectoryAsync() => _commandHandler.RestoreDirectoryAsync( SelectedDirectory, withSubdirectories: false );

	[RelayCommand( CanExecute = nameof( CanRunRemoteDirectoryOp ) )]
	private Task RestoreDirectoryRecursiveAsync() => _commandHandler.RestoreDirectoryAsync( SelectedDirectory, withSubdirectories: true );

	[RelayCommand( CanExecute = nameof( CanCommitDirectory ) )]
	private Task CommitDirectoryAsync() => _commandHandler.CommitDirectoryAsync( SelectedDirectory, SelectedLocalDirectory );

	[RelayCommand( CanExecute = nameof( CanOpenDirectory ) )]
	private Task OpenDirectoryAsync() => _commandHandler.OpenDirectoryAsync( SelectedLocalDirectory );

	[RelayCommand( CanExecute = nameof( CanLocalDeleteDirectory ) )]
	private Task LocalDeleteDirectoryAsync() => _commandHandler.LocalDeleteDirectoryAsync( SelectedDirectory, SelectedLocalDirectory );

	[RelayCommand( CanExecute = nameof( CanGetLatestSelected ) )]
	private Task GetLatestSelectedAsync() => _commandHandler.GetLatestSelectedAsync( SelectedEntries );

	[RelayCommand( CanExecute = nameof( CanCheckoutSelected ) )]
	private Task CheckoutSelectedAsync() => _commandHandler.CheckoutSelectedAsync( SelectedEntries );

	[RelayCommand( CanExecute = nameof( CanUndoCheckoutSelected ) )]
	private Task UndoCheckoutSelectedAsync() => _commandHandler.UndoCheckoutSelectedAsync( SelectedEntries );

	[RelayCommand( CanExecute = nameof( CanLogicalDeleteSelected ) )]
	private Task LogicalDeleteSelectedAsync() => _commandHandler.LogicalDeleteSelectedAsync( SelectedEntries );

	[RelayCommand( CanExecute = nameof( CanCommitSelected ) )]
	private Task CommitSelectedAsync() => _commandHandler.CommitSelectedAsync( SelectedEntries );

	[RelayCommand( CanExecute = nameof( CanResumeSavedDownload ) )]
	private Task ResumeSavedDownloadAsync() => _commandHandler.ResumeSavedDownloadAsync();

	[RelayCommand( CanExecute = nameof( CanClearSavedDownload ) )]
	private Task ClearSavedDownloadAsync() => _commandHandler.ClearSavedDownloadAsync();

	[RelayCommand( CanExecute = nameof( CanOpenSelected ) )]
	private Task OpenSelectedAsync() => _commandHandler.OpenSelectedAsync( SelectedEntries, EntryOpenMode.Open );

	[RelayCommand( CanExecute = nameof( CanOpenSelectedLatestRemote ) )]
	private Task OpenSelectedLatestRemoteAsync() => _commandHandler.OpenSelectedAsync( SelectedEntries, EntryOpenMode.LatestRemote );

	[RelayCommand( CanExecute = nameof( CanOpenSelectedLatestLocal ) )]
	private Task OpenSelectedLatestLocalAsync() => _commandHandler.OpenSelectedAsync( SelectedEntries, EntryOpenMode.LatestLocal );

	[RelayCommand( CanExecute = nameof( CanShowInGraph ) )]
	private Task ShowSelectedInGraphAsync() => _commandHandler.ShowSelectedInGraphAsync( SelectedEntries );

	[RelayCommand( CanExecute = nameof( CanOpenSelectedFolders ) )]
	private Task OpenSelectedFoldersAsync() => _commandHandler.OpenSelectedFoldersAsync( SelectedEntries );

	[RelayCommand( CanExecute = nameof( CanLocalDeleteSelected ) )]
	private Task LocalDeleteSelectedAsync() => _commandHandler.LocalDeleteSelectedAsync( SelectedLocalDirectory, SelectedEntries );

	[RelayCommand( CanExecute = nameof( CanPermanentDeleteSelected ) )]
	private Task PermanentDeleteSelectedAsync() => _commandHandler.PermanentDeleteSelectedAsync( SelectedEntries );

	[RelayCommand( CanExecute = nameof( CanUploadPreview ) )]
	private Task UploadPreviewImageAsync() => GuardAsync( "Upload preview image", () =>
	{
		EntryRow? entry = SelectedEntries is [ { } single ] ? single : null;
		return _previewController.UploadPreviewImageAsync( entry, SelectedHistory );
	} );

	[RelayCommand( CanExecute = nameof( CanRunHistoryAction ) )]
	private Task DownloadHistoryAsync() => _commandHandler.WithHistoryVersionAsync( SelectedHistory, _commandHandler.DownloadHistoryAsync );

	[RelayCommand( CanExecute = nameof( CanRunHistoryAction ) )]
	private Task DownloadHistoryToTempAsync() => _commandHandler.WithHistoryVersionAsync( SelectedHistory, _commandHandler.DownloadHistoryToTempAsync );

	[RelayCommand( CanExecute = nameof( CanRunHistoryAction ) )]
	private Task DownloadHistoryOverwriteAsync() => _commandHandler.WithHistoryVersionAsync( SelectedHistory, _commandHandler.DownloadHistoryOverwriteAsync );

	[RelayCommand( CanExecute = nameof( CanRunHistoryAction ) )]
	private Task OpenHistoryFromTempAsync() => _commandHandler.WithHistoryVersionAsync( SelectedHistory, _commandHandler.OpenHistoryFromTempAsync );

	[RelayCommand( CanExecute = nameof( CanRunHistoryAction ) )]
	private Task OpenHistoryOverwriteAsync() => _commandHandler.WithHistoryVersionAsync( SelectedHistory, _commandHandler.OpenHistoryOverwriteAsync );

	[RelayCommand( CanExecute = nameof( CanRunHistoryAction ) )]
	private Task MoveHistoryToTempAsync() => _commandHandler.WithHistoryVersionAsync( SelectedHistory, v => _commandHandler.MoveHistoryAsync( v, toTemp: true ) );

	[RelayCommand( CanExecute = nameof( CanRunHistoryAction ) )]
	private Task MoveHistoryToWorkingAsync() => _commandHandler.WithHistoryVersionAsync( SelectedHistory, v => _commandHandler.MoveHistoryAsync( v, toTemp: false ) );

	[RelayCommand( CanExecute = nameof( CanRunHistoryAction ) )]
	private Task DownloadHistoryWithDependenciesAsync() => _commandHandler.DownloadHistoryWithDependenciesAsync( SelectedHistory );
}
