using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using HackPDM.Controls;
using HackPDM.Core.Configuration;
using HackPDM.Core.Graph;
using HackPDM.Core.Odoo;
using HackPDM.Core.Odoo.Models;
using HackPDM.Core.Pdm;
using HackPDM.Core.Queries;
using HackPDM.Core.Services;
using HackPDM.Infrastructure;
using HackPDM.Storage;

using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;

using Windows.UI;

using DetailRow = HackPDM.Core.Services.EntryRow;
using GraphIndex = (
	System.Collections.Generic.Dictionary<int, HackPDM.Core.Graph.GraphNode> NodesById,
	System.Collections.Generic.Dictionary<int, System.Collections.Generic.List<int>> ChildrenByParent,
	System.Collections.Generic.Dictionary<int, System.Collections.Generic.List<int>> ParentsByChild);

namespace HackPDM.Graph;

/// <summary>A file in the dependency page's list.</summary>
[Bindable]
public sealed class GraphEntryItem( int id, string name )
{
	public int Id { get; } = id;
	public string Name { get; } = name;

	public override string ToString() => Name;
}

public enum GraphDetailTab
{
	History,
	WhereUsed,
	Dependents,
	Properties,
	Info,
}

/// <summary>View model for <see cref="DependencyGraphView"/>: folder tree, entries, graph layout, and file details.</summary>
[Bindable]
public sealed partial class DependencyGraphViewModel : OperationLockedViewModelBase
{
	private enum OpSlot { Tree, Entries, Graph, Detail, Preview, ThemeLayout, FilterLayout }

	private const string LogCategory = nameof( NavigatePageMenu.DependencyGraph );
	private const int EntriesDebounceMs = 75;
	private const int GraphDebounceMs = 150;
	private const int LimitsDebounceMs = 120;
	private static readonly char[] PathSeparators = [ '\\', '/' ];

	private readonly IQueryEntryDetails _details;
	private readonly IPreviewImageLoader _previews;
	private readonly FileManagerState? _state;
	private readonly QueryTree _queryTree = new();
	private readonly CancellationTokenSource _lifetimeCts = new();
	private readonly CancellationTokenSource?[] _opSlots = new CancellationTokenSource?[ 7 ];

	private Dictionary<int, GraphNode> _nodesById = [];
	private Dictionary<int, List<int>> _childrenByParent = [];
	private Dictionary<int, List<int>> _parentsByChild = [];
	private long _previewGeneration;
	private long _themeGeneration;

	private DependencyGraph _graph = DependencyGraph.Empty;
	private DependencyGraph _shown = DependencyGraph.Empty;
	private int _hiddenNodes;
	private IReadOnlyList<int> _pathTargets = [];
	private IReadOnlyList<int> _roots = [];
	private GraphNode? _detailNode;
	private GraphTheme _currentTheme = GraphTheme.Default;
	private GraphDetailTab _selectedDetailTab = GraphDetailTab.History;
	private bool _suppressDirectionReload;
	private bool _suppressLimitReload;

	public DependencyGraphViewModel(
		IQueryEntryDetails details,
		IPreviewImageLoader previews,
		FileManagerState? state = null,
		IPdmOperationLock? operationLock = null )
		: base( operationLock, attachImmediately: true )
	{
		_details = details;
		_previews = previews;
		_state = state;
		DetailStore = new EntryDetailStore( details );
		RestoreFromState();
	}

	public event Action<GraphLayoutResult, GraphTheme>? GraphArranged;
	public event Action<GraphEntryItem>? SelectEntryInListRequested;
	public event Action? ClearEntryListSelectionRequested;
	public event Action<double>? ZoomRequested;
	public event Action? FitRequested;

	public RangeObservableCollection<TreeData> BreadcrumbPath { get; } = [];
	public RangeObservableCollection<GraphEntryItem> Entries { get; } = [];
	public EntryDetailStore DetailStore { get; }
	public RangeObservableCollection<HistoryRow> HistoryRows => DetailStore.History;
	public RangeObservableCollection<ParentRow> ParentRows => DetailStore.Parents;
	public RangeObservableCollection<ChildrenRow> ChildRows => DetailStore.Children;
	public RangeObservableCollection<PropertiesRow> PropertyRows => DetailStore.Properties;
	public RangeObservableCollection<VersionRow> VersionRows => DetailStore.Versions;

	public SolidColorBrush InfoHeaderBrush { get; } = new();

	public bool IsDisposed { get; private set; }
	public Task? PendingLoad { get; set; }
	public Task? DetailsLoad { get; private set; }
	public string? SavedFolderPath { get; private set; }
	public IReadOnlyList<int> Roots => _graph.Roots;
	public IReadOnlyList<int> SelectedRootIds => _graph.Roots.Count > 0 ? _graph.Roots : _roots;
	public IReadOnlyList<int> PathTargets => _pathTargets;
	public DependencyGraph ShownGraph => _shown;
	public GraphNode? DetailNode => _detailNode;
	public long CurrentThemeGeneration => Volatile.Read( ref _themeGeneration );

	[ObservableProperty] public partial bool IsTreeLoading { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( IsBusy ) )]
	public partial bool IsEntriesLoading { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( IsBusy ) )]
	public partial bool IsGraphLoading { get; set; }

	[ObservableProperty] public partial bool IsGraphBusyOverlayVisible { get; set; }
	[ObservableProperty] public partial bool ShowHint { get; set; } = true;

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( HasGraphError ) )]
	public partial string? GraphErrorText { get; set; }
	[ObservableProperty] public partial string EntryCountText { get; set; } = string.Empty;
	[ObservableProperty] public partial string StatusText { get; set; } = string.Empty;
	[ObservableProperty] public partial string ZoomText { get; set; } = "100%";

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( LimitsSummary ) )]
	public partial double MaxDepth { get; set; } = UIStorage.WorkspaceLayout.GraphMaxDepth;

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( LimitsSummary ) )]
	public partial double MaxBreadth { get; set; } = UIStorage.WorkspaceLayout.GraphMaxBreadth;

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( LimitsSummary ) )]
	public partial double MaxBranchDepth { get; set; } = UIStorage.WorkspaceLayout.GraphMaxBranchDepth;

	[ObservableProperty]
	[NotifyCanExecuteChangedFor( nameof( ShowFullGraphCommand ) )]
	public partial bool IsPathFocused { get; set; }
	[ObservableProperty] public partial string PathFocusText { get; set; } = string.Empty;

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( IsChildrenDirection ), nameof( IsParentsDirection ), nameof( IsBothDirection ) )]
	public partial GraphDirection Direction { get; set; } = GraphDirection.Children;

	[ObservableProperty] public partial bool IsDetailsOpen { get; set; }
	[ObservableProperty] public partial string InfoName { get; set; } = string.Empty;
	[ObservableProperty] public partial string InfoType { get; set; } = string.Empty;
	[ObservableProperty] public partial string InfoSize { get; set; } = string.Empty;
	[ObservableProperty] public partial string InfoVersions { get; set; } = string.Empty;
	[ObservableProperty] public partial string InfoState { get; set; } = string.Empty;
	[ObservableProperty] public partial string InfoFolder { get; set; } = string.Empty;
	[ObservableProperty] public partial string InfoPathToolTip { get; set; } = string.Empty;
	[ObservableProperty] public partial string InfoModified { get; set; } = string.Empty;
	[ObservableProperty] public partial string InfoUses { get; set; } = string.Empty;
	[ObservableProperty] public partial string InfoUsedBy { get; set; } = string.Empty;
	[ObservableProperty]
	[NotifyCanExecuteChangedFor( nameof( LocateDetailCommand ) )]
	public partial bool CanLocateDetail { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( IsNoPreviewVisible ) )]
	public partial ImageSource? PreviewImage { get; set; }
	[ObservableProperty] public partial string PreviewStatusText { get; set; } = "no preview";

	public bool HasGraphError => !string.IsNullOrEmpty( GraphErrorText );
	public bool IsBusy => IsEntriesLoading || IsGraphLoading;
	public bool IsNoPreviewVisible => PreviewImage is null;

	public GraphLimits Limits => new() {
		MaxDepth = GraphViewRules.ToLimit( MaxDepth ),
		MaxBreadth = GraphViewRules.ToLimit( MaxBreadth ),
		MaxBranchDepth = GraphViewRules.ToLimit( MaxBranchDepth ),
	};

	public string LimitsSummary => GraphViewRules.FormatLimitsSummary( Limits );

	public bool IsChildrenDirection {
		get => Direction == GraphDirection.Children;
		set => SetDirectionIf( value, GraphDirection.Children );
	}

	public bool IsParentsDirection {
		get => Direction == GraphDirection.Parents;
		set => SetDirectionIf( value, GraphDirection.Parents );
	}

	public bool IsBothDirection {
		get => Direction == GraphDirection.Both;
		set => SetDirectionIf( value, GraphDirection.Both );
	}

	public string DetailsText => string.Join( " | ",
		PreviewStatusText, InfoName, InfoType, InfoSize, InfoVersions,
		InfoState, InfoFolder, InfoModified, InfoUses, InfoUsedBy );

	partial void OnMaxDepthChanged( double value ) => HandleLimitChanged( value, () => MaxDepth = 0 );
	partial void OnMaxBreadthChanged( double value ) => HandleLimitChanged( value, () => MaxBreadth = 0 );
	partial void OnMaxBranchDepthChanged( double value ) => HandleLimitChanged( value, () => MaxBranchDepth = 0 );

	partial void OnDirectionChanged( GraphDirection value )
	{
		if( this._suppressDirectionReload || this.IsDisposed ) {
			return;
		}
		this.CancelOp( OpSlot.FilterLayout );
		this.ClearGraphModelState();
		this.PersistSavedGraph();
		this.PendingLoad = this.LoadGraphAsync();
	}

	[RelayCommand( CanExecute = nameof( CanClearLimits ) )]
	private void ClearLimits()
	{
		if( MaxDepth == 0 && MaxBreadth == 0 && MaxBranchDepth == 0 )
			return;
		UiGuards.RunSuppressed( ref _suppressLimitReload, () => {
			MaxDepth = 0;
			MaxBreadth = 0;
			MaxBranchDepth = 0;
		} );
		ApplyLimitsChanged( debounce: false );
	}

	[RelayCommand( CanExecute = nameof( CanShowFullGraph ) )]
	private void ShowFullGraph() => _ = ShowPathsTo( [] );

	[RelayCommand]
	public void CloseDetails()
	{
		CancelOp( OpSlot.Detail );
		CancelOp( OpSlot.Preview );
		Interlocked.Increment( ref _previewGeneration );
		_detailNode = null;
		IsDetailsOpen = false;
		FocusDetailNodeCommand.NotifyCanExecuteChanged();
	}

	[RelayCommand( CanExecute = nameof( CanFocusDetailNode ) )]
	private void FocusDetailNode()
	{
		if( _detailNode is { } node )
			FocusNode( node );
	}

	[RelayCommand( CanExecute = nameof( CanRunLocateDetail ) )]
	private Task LocateDetailAsync()
		=> LocateNodeAsync( _detailNode );

	public async Task LocateNodeAsync( GraphNode? node )
	{
		if( IsDisposed || IsOperationLocked || node is not { Deleted: false } )
			return;
		try {
			string[] parts = node.Path.Split( PathSeparators, StringSplitOptions.RemoveEmptyEntries );
			if( parts.Length >= 2 )
				await AppComposition.LocateInFileManagerAsync( parts[ 1..^1 ], node.Name );
		} catch( Exception ex ) {
			HackLogger.Warn( LogCategory, $"Locating '{node.Name}' in file manager failed: {ex.Message}", ex );
		}
	}

	[RelayCommand( CanExecute = nameof( IsNotOperationLocked ) )]
	private void ZoomIn() => ZoomRequested?.Invoke( 1.25 );

	[RelayCommand( CanExecute = nameof( IsNotOperationLocked ) )]
	private void ZoomOut() => ZoomRequested?.Invoke( 0.8 );

	[RelayCommand( CanExecute = nameof( IsNotOperationLocked ) )]
	private void Fit() => FitRequested?.Invoke();

	private bool CanClearLimits()
		=> !IsOperationLocked && ( MaxDepth > 0 || MaxBreadth > 0 || MaxBranchDepth > 0 );

	private bool CanShowFullGraph()
		=> GraphViewRules.CanShowFullGraph( IsPathFocused, IsOperationLocked );

	private bool CanFocusDetailNode()
		=> GraphViewRules.CanFocusNode( _detailNode, _roots, IsOperationLocked );

	private bool CanRunLocateDetail()
		=> CanLocateDetail && !IsOperationLocked;

	protected override void OnOperationLockChanged()
	{
		if( IsDisposed )
			return;
		LocateDetailCommand.NotifyCanExecuteChanged();
		FocusDetailNodeCommand.NotifyCanExecuteChanged();
		ShowFullGraphCommand.NotifyCanExecuteChanged();
		ClearLimitsCommand.NotifyCanExecuteChanged();
		ZoomInCommand.NotifyCanExecuteChanged();
		ZoomOutCommand.NotifyCanExecuteChanged();
		FitCommand.NotifyCanExecuteChanged();
	}

	// ------------------------------------------------------------------ state & configuration

	public void SetCurrentTheme( GraphTheme theme ) => _currentTheme = theme;
	public void SetCurrentForm( GraphForm form ) => _currentTheme = _currentTheme with { Form = form };

	public long BeginThemeUpdate( GraphTheme next )
	{
		CancelOp( OpSlot.ThemeLayout );
		_currentTheme = next;
		return Interlocked.Increment( ref _themeGeneration );
	}

	public void SetSelectedDetailTab( GraphDetailTab tab, bool reloadIfOpen = true )
	{
		bool changed = _selectedDetailTab != tab;
		_selectedDetailTab = tab;
		if( reloadIfOpen && _detailNode is not null && ( changed || DetailsLoad is null ) )
			_ = LoadDetailTabAsync();
	}

	public void UpdateZoom( double zoom ) => ZoomText = $"{zoom * 100:0}%";

	public void UpdateStatus( GraphNode? selectedNode )
		=> StatusText = GraphViewRules.FormatStatusText( _graph, Direction, _hiddenNodes, selectedNode );

	public void SetRoots( IReadOnlyList<int> ids, bool debounce = false )
	{
		ArgumentNullException.ThrowIfNull( ids );
		this.CancelOp( OpSlot.FilterLayout );
		this.ClearGraphModelState();
		this._roots = ids;
		this._pathTargets = [];
		this.FocusDetailNodeCommand.NotifyCanExecuteChanged();
		this.UpdatePathFocusText();
		this.PersistSavedGraph();
		this.PendingLoad = this.LoadGraphAsync( debounce );
	}

	public Task ShowPathsTo( IReadOnlyCollection<int> targets )
	{
		if( IsDisposed || IsOperationLocked )
			return Task.CompletedTask;
		_pathTargets = [ .. targets.Distinct() ];
		UpdatePathFocusText();
		PersistSavedGraph();
		return PendingLoad = RefilterAsync();
	}

	public void SaveNavigationState( string? selectedFolderPath )
	{
		if( !IsDisposed )
			PersistSavedGraph( selectedFolderPath );
	}

	public Task RestoreGraphViewAsync()
	{
		if( IsDisposed )
			return Task.CompletedTask;
		if( _graph.Nodes.Count > 0 )
			return PendingLoad = RefilterAsync();
		if( _roots.Count > 0 )
			return PendingLoad = LoadGraphAsync();
		return Task.CompletedTask;
	}

	public void FocusNode( GraphNode node )
	{
		if( IsDisposed || IsOperationLocked )
			return;
		int[] entryIds = [ .. Entries.Select( static e => e.Id ) ];
		FocusNodePlan plan = GraphViewRules.ComputeFocusPlan( entryIds, _roots, node.Id );
		if( plan.SelectEntryIndex is int idx )
			SelectEntryInListRequested?.Invoke( Entries[ idx ] );
		else if( plan.ClearListSelection )
			ClearEntryListSelectionRequested?.Invoke();

		if( plan.ShouldReloadRoots )
			SetRoots( [ node.Id ] );
	}

	// ------------------------------------------------------------------ loading & filtering

	private FileManagerState ActiveFileManagerState => this._state ?? AppComposition.FileManagerState;
	private Lock SharedTreeLock => this.ActiveFileManagerState.TreeLock;

	public Task<DirectoryNode?> LoadDirectoryTreeAsync()
		=> this.RunOpAsync<DirectoryNode?>(
			OpSlot.Tree,
			async ( token, _ ) => {
				this.IsTreeLoading = true;
				FileManagerState state = this.ActiveFileManagerState;
				DirectoryNode? root;
				lock( state.TreeLock ) {
					root = state.Tree;
				}
				root ??= await Task.Run( () => this._queryTree.LoadRootLayerAsync( progress: null, token ), token );
				if( !this.IsActive( token ) ) {
					return null;
				}
				if( root is null ) {
					this.StatusText = "The folder tree could not be read from the server.";
					return null;
				}
				lock( state.TreeLock ) {
					state.Tree ??= root;
					root = state.Tree;
				}
				return root;
			},
			"Loading folder tree failed",
			onError: msg => this.StatusText = $"The folder tree could not be read: {msg}",
			onFinally: () => this.IsTreeLoading = false );

	internal T ReadTreeLocked<T>( Func<DirectoryNode?, T> reader )
	{
		ArgumentNullException.ThrowIfNull( reader );
		FileManagerState state = this.ActiveFileManagerState;
		lock( state.TreeLock ) {
			return reader( state.Tree );
		}
	}

	internal DirectoryNode? FindDirectoryNode( string? treePath )
	{
		if( string.IsNullOrEmpty( treePath ) ) {
			return null;
		}
		FileManagerState state = this.ActiveFileManagerState;
		lock( state.TreeLock ) {
			DirectoryNode? root = state.Tree;
			if( root is null ) {
				return null;
			}
			if( string.Equals( treePath, root.Name, StringComparison.OrdinalIgnoreCase ) ) {
				return root;
			}
			string[] segments = PwaPaths.Segments( treePath );
			if( segments.Length == 0 ) {
				return root;
			}
			DirectoryNode? found = root.FindBySegments( segments );
			if( found is null && string.Equals( segments[ 0 ], root.Name, StringComparison.OrdinalIgnoreCase ) ) {
				found = segments.Length == 1 ? root : root.FindBySegments( segments.AsSpan( 1 ) );
			}
			return found;
		}
	}

	internal async Task<DirectoryNode?> LoadDirectoryLayerAsync( string? treePath, CancellationToken token = default )
	{
		if( this.IsDisposed || string.IsNullOrEmpty( treePath ) ) {
			return null;
		}
		Lock treeLock = this.SharedTreeLock;
		DirectoryNode? node = this.FindDirectoryNode( treePath );
		if( node is null ) {
			return null;
		}
		lock( treeLock ) {
			if( node.ChildrenLoaded ) {
				return node;
			}
		}
		using CancellationTokenSource? linked = CtsHelper.TryLink( token, this._lifetimeCts );
		if( linked is null ) {
			return null;
		}
		CancellationToken ct = linked.Token;
		bool loaded = await Task.Run( async () =>
		{
			if( ct.IsCancellationRequested ) {
				return false;
			}
			return await this._queryTree.LoadChildrenLayerAsync(
				node, treePath, forceRemote: false, treeLock: treeLock, token: ct ).ConfigureAwait( false );
		}, ct );
		return loaded && !this.IsDisposed && !ct.IsCancellationRequested ? node : null;
	}

	internal async Task<DirectoryNode?> EnsureDirectoryPathLoadedAsync( IReadOnlyList<string> segmentsBelowRoot, CancellationToken token = default )
	{
		if( this.IsDisposed ) {
			return null;
		}
		Lock treeLock = this.SharedTreeLock;
		DirectoryNode? root = this.ReadTreeLocked( static r => r );
		if( root is null ) {
			return null;
		}
		if( segmentsBelowRoot.Count == 0 ) {
			return root;
		}
		using CancellationTokenSource? linked = CtsHelper.TryLink( token, this._lifetimeCts );
		if( linked is null ) {
			return null;
		}
		CancellationToken ct = linked.Token;
		return await Task.Run( async () => {
			if( ct.IsCancellationRequested ) {
				return null;
			}
			return await this._queryTree.EnsurePathLoadedAsync(
				root, segmentsBelowRoot, forceRemote: false, treeLock: treeLock, token: ct ).ConfigureAwait( false );
		}, ct );
	}

	public Task LoadEntriesAsync( int? directoryId, bool debounce = false )
	{
		if( IsDisposed )
			return Task.CompletedTask;

		Entries.ClearIfNonEmpty();
		EntryCountText = string.Empty;
		if( directoryId is not int id || id == 0 ) {
			CancelOp( OpSlot.Entries );
			IsEntriesLoading = false;
			EntryCountText = "This folder is not on the server.";
			return Task.CompletedTask;
		}

		return RunOpAsync(
			OpSlot.Entries,
			async ( token, _ ) => {
				IsEntriesLoading = true;
				if( debounce && !await CtsHelper.DelayAsync( EntriesDebounceMs, token ) )
					return;
				if( !IsActive( token ) )
					return;

				Result<IReadOnlyList<RemoteEntryDto>>? rowsResult = await Task.Run<Result<IReadOnlyList<RemoteEntryDto>>?>( async () =>
					token.IsCancellationRequested
						? null
						: await HpDirectory.GetEntriesAsync( id, token: token ).ConfigureAwait( false ) );
				if( rowsResult is not { } rows || !IsActive( token ) )
					return;
				if( !rows.Ok ) {
					EntryCountText = $"The files could not be read: {rows.Error}";
					return;
				}

				List<GraphEntryItem> items =
				[
					.. rows.Value!
						.Where( static r => !r.Deleted )
						.OrderBy( static r => r.Name, StringComparer.OrdinalIgnoreCase )
						.Select( static r => new GraphEntryItem( r.Id, r.Name ) )
				];
#if WINDOWS
				Entries.ReplaceAll( items );
				bool applied = true;
#else
				bool applied = await Entries.ReplaceSlicedAsync(
					items, initialSeedCount: 16, sliceSize: 32, sliceBudgetMs: 6,
					shouldContinue: () => IsActive( token ), token: token );
#endif
				if( applied )
					EntryCountText = Entries.Count == 1 ? "1 file" : $"{Entries.Count} files";
			},
			"Loading folder entries failed",
			onError: msg => EntryCountText = $"The files could not be read: {msg}",
			onFinally: () => IsEntriesLoading = false );
	}

	public Task LoadGraphAsync( bool debounce = false )
	{
		if( this.IsDisposed ) {
			return Task.CompletedTask;
		}
		IReadOnlyList<int> roots = this._roots;
		if( roots.Count == 0 ) {
			this.CancelOp( OpSlot.Graph );
			this.CancelOp( OpSlot.FilterLayout );
			this.GraphErrorText = null;
			this.IsGraphLoading = false;
			this.IsGraphBusyOverlayVisible = false;
			this.ClearDisplayedGraph( showHint: true );
			this.PersistSavedGraph();
			this.UpdateStatus( null );
			return Task.CompletedTask;
		}

		GraphDirection direction = this.Direction;
		return this.RunOpAsync(
			OpSlot.Graph,
			async ( token, _ ) => {
				if( debounce && !await CtsHelper.DelayAsync( GraphDebounceMs, token ) ) {
					return;
				}
				if( !this.IsActive( token ) ) {
					return;
				}

				this.CancelOp( OpSlot.FilterLayout );
				this.GraphErrorText = null;
				this.IsGraphLoading = true;
				this.IsGraphBusyOverlayVisible = true;

				Result<DependencyGraph> graphResult = await DependencyGraphLoader.LoadAsync( roots, direction, token );
				if( !this.IsActive( token ) ) {
					return;
				}
				if( !graphResult.Ok ) {
					this.ShowGraphError( $"The dependencies could not be read: {graphResult.Error}" );
					return;
				}

				DependencyGraph loaded = graphResult.Value!;
				this.CancelOp( OpSlot.FilterLayout );
				GraphLimits activeLimits = this.Limits;
				IReadOnlyList<int> activeTargets = this._pathTargets;
				GraphIndex? indexed = null;
				(FilteredGraph Filtered, GraphLayoutResult Arranged, GraphTheme Theme, GraphIndex? Indexed)? committed = null;
				while( this.IsActive( token ) ) {
					(FilteredGraph Filtered, GraphLayoutResult Arranged, GraphTheme Theme, GraphIndex? Indexed)? arranged =
						await this.FilterAndArrangeAsync(
							loaded, direction, activeLimits, activeTargets, indexed is null, () => this.IsActive( token ), token );
					if( arranged is not { } result || !this.IsActive( token ) ) {
						return;
					}
					indexed ??= result.Indexed;
					committed = result;
					GraphLimits currentLimits = this.Limits;
					IReadOnlyList<int> currentTargets = this._pathTargets;
					if( currentLimits == activeLimits && ReferenceEquals( currentTargets, activeTargets ) ) {
						break;
					}
					activeLimits = currentLimits;
					activeTargets = currentTargets;
				}
				if( committed is not { } finalResult || !this.IsActive( token ) || !this._roots.SequenceEqual( roots ) || this.Direction != direction ) {
					return;
				}

				this.GraphErrorText = null;
				this._graph = loaded;
				this.CommitFilteredGraph( finalResult.Filtered, indexed, finalResult.Arranged, finalResult.Theme, persistAndUpdateHint: true );
			},
			"Loading dependency graph failed",
			onError: msg => this.ShowGraphError( $"The dependencies could not be read: {msg}" ),
			onFinally: () => {
				this.IsGraphBusyOverlayVisible = false;
				this.IsGraphLoading = false;
			} );
	}

	public Task<GraphLayoutResult?> ArrangeForThemeAsync(
		GraphTheme prev,
		GraphTheme next,
		GraphLayoutResult currentLayout )
	{
		if( IsDisposed )
			return Task.FromResult<GraphLayoutResult?>( null );
		if( _currentTheme != next )
			BeginThemeUpdate( next );
		long gen = Volatile.Read( ref _themeGeneration );
		if( _graph.Nodes.Count == 0 )
			return Task.FromResult<GraphLayoutResult?>( null );
		if( next.Form.Layout == prev.Form.Layout && currentLayout.Nodes.Count > 0 )
			return Task.FromResult<GraphLayoutResult?>( currentLayout );

		DependencyGraph snapshot = _graph;
		DependencyGraph shown = _shown;
		GraphDirection dir = Direction;
		return RunOpAsync<GraphLayoutResult?>(
			OpSlot.ThemeLayout,
			async ( token, _ ) => {
				GraphLayoutResult? arranged = await Task.Run( () =>
					token.IsCancellationRequested ? null : GraphLayout.Arrange( shown, dir, next.Form.Layout ) );
				return arranged is not null
					&& IsActive( token )
					&& gen == Volatile.Read( ref _themeGeneration )
					&& ReferenceEquals( _graph, snapshot )
					&& ReferenceEquals( _shown, shown )
					? arranged
					: null;
			},
			"Rearranging dependency graph for theme failed" );
	}

	private Task RefilterAsync( bool debounce = false )
	{
		if( IsDisposed || _graph.Nodes.Count == 0 )
			return Task.CompletedTask;

		DependencyGraph snapshot = _graph;
		bool needsIndex = _nodesById.Count == 0 && snapshot.Nodes.Count > 0;
		return RunOpAsync(
			OpSlot.FilterLayout,
			async ( token, _ ) => {
				if( debounce && !await CtsHelper.DelayAsync( LimitsDebounceMs, token ) )
					return;
				if( !IsActive( token ) || !ReferenceEquals( _graph, snapshot ) )
					return;
				var arranged = await FilterAndArrangeAsync(
					snapshot, Direction, Limits, _pathTargets, needsIndex,
					() => IsActive( token ) && ReferenceEquals( _graph, snapshot ), token );
				if( arranged is { } result && IsActive( token ) && ReferenceEquals( _graph, snapshot ) )
					CommitFilteredGraph( result.Filtered, result.Indexed, result.Arranged, result.Theme, persistAndUpdateHint: false );
			},
			"Filtering dependency graph failed" );
	}

	private async Task<(FilteredGraph Filtered, GraphLayoutResult Arranged, GraphTheme Theme, GraphIndex? Indexed)?>
		FilterAndArrangeAsync(
			DependencyGraph source,
			GraphDirection dir,
			GraphLimits limits,
			IReadOnlyList<int> targets,
			bool reindex,
			Func<bool> canContinue,
			CancellationToken token )
	{
		GraphTheme arrangeTheme = _currentTheme;
		var initial = await Task.Run( () =>
		{
			if( token.IsCancellationRequested )
				return ((FilteredGraph Filtered, GraphLayoutResult Arranged, GraphIndex? Indexed)?)null;
			FilteredGraph f = GraphFilter.Apply( source, dir, limits, targets );
			GraphLayoutResult a = GraphLayout.Arrange( f.Graph, dir, arrangeTheme.Form.Layout );
			GraphIndex? idx = reindex ? GraphViewRules.IndexGraph( source ) : null;
			return (f, a, idx);
		} );
		if( initial is not var (filtered, arranged, indexed) || token.IsCancellationRequested )
			return null;

		GraphTheme finalTheme = _currentTheme;
		while( canContinue() && GraphViewRules.NeedsLayoutRearrange( arrangeTheme.Form.Layout, finalTheme.Form.Layout ) ) {
			arrangeTheme = finalTheme;
			GraphLayoutResult? rearranged = await Task.Run( () =>
				token.IsCancellationRequested ? null : GraphLayout.Arrange( filtered.Graph, dir, arrangeTheme.Form.Layout ) );
			if( rearranged is null || token.IsCancellationRequested )
				return null;
			arranged = rearranged;
			finalTheme = _currentTheme;
		}
		if( !canContinue() || token.IsCancellationRequested ) {
			return null;
		}
		return (filtered, arranged, GraphViewRules.ResolveFinalRenderTheme( arrangeTheme, _currentTheme ), indexed);
	}

	private void CommitFilteredGraph(
		FilteredGraph filtered,
		GraphIndex? indexed,
		GraphLayoutResult arranged,
		GraphTheme finalTheme,
		bool persistAndUpdateHint )
	{
		_shown = filtered.Graph;
		_hiddenNodes = filtered.HiddenNodes;
		if( indexed is var (nodesById, childrenByParent, parentsByChild) ) {
			_nodesById = nodesById;
			_childrenByParent = childrenByParent;
			_parentsByChild = parentsByChild;
			if( !persistAndUpdateHint )
				UpdatePathFocusText();
		}
		if( persistAndUpdateHint ) {
			PersistSavedGraph();
			ShowHint = _graph.Nodes.Count == 0;
			UpdatePathFocusText();
		}
		GraphArranged?.Invoke( arranged, finalTheme );
	}

	// ------------------------------------------------------------------ details & preview

	public Task ShowDetailsAsync( GraphNode? node, Color headerColor )
	{
		if( IsDisposed )
			return Task.CompletedTask;
		if( node is null ) {
			CloseDetails();
			return Task.CompletedTask;
		}

		bool same = _detailNode?.Id == node.Id && IsDetailsOpen;
		_detailNode = node;
		FillInfoCard( node, headerColor, keepPreview: same );
		FocusDetailNodeCommand.NotifyCanExecuteChanged();
		IsDetailsOpen = true;
		if( same )
			return DetailsLoad ?? Task.CompletedTask;

		DetailStore.Clear();
		long previewGen = Interlocked.Increment( ref _previewGeneration );
		return DetailsLoad = Task.WhenAll( LoadDetailTabForNodeAsync( node ), LoadPreviewAsync( node, previewGen ) );
	}

	public Task LoadDetailTabAsync()
	{
		if( IsDisposed )
			return Task.CompletedTask;
		DetailStore.Clear();
		if( _detailNode is not { } node ) {
			CancelOp( OpSlot.Detail );
			return Task.CompletedTask;
		}
		return DetailsLoad = LoadDetailTabForNodeAsync( node );
	}

	private Task LoadDetailTabForNodeAsync( GraphNode node )
	{
		GraphDetailTab tab = _selectedDetailTab;
		string tabName = EntryDetailStore.TabNames[ (int)tab ];
		DetailRow row = new() { Id = node.Id, LatestId = node.VersionId > 0 ? node.VersionId : null };
		return RunOpAsync(
			OpSlot.Detail,
			( token, opCts ) => DetailStore.LoadTabAsync(
				tabName, row, token, () => IsActive( token ) && IsCurrent( OpSlot.Detail, opCts ) && _detailNode?.Id == node.Id ),
			$"{tab} of '{node.Name}' failed" );
	}

	private Task LoadPreviewAsync( GraphNode node, long previewGen )
		=> RunOpAsync(
			OpSlot.Preview,
			async ( token, _ ) => {
				byte[]? bytes = node.VersionId > 0 ? await _details.GetPreviewImageAsync( node.VersionId, token ) : null;
				if( !IsCurrentPreview( token, previewGen, node.Id ) )
					return;
				ImageSource? image = await this._previews.FromBytesAsync( bytes, token );
				if( !IsCurrentPreview( token, previewGen, node.Id ) )
					return;
				PreviewImage = image;
				PreviewStatusText = "no preview";
			},
			$"Preview of '{node.Name}' failed",
			onError: _ => {
				if( _detailNode?.Id == node.Id )
					PreviewStatusText = "no preview";
			} );

	private void FillInfoCard( GraphNode node, Color headerColor, bool keepPreview )
	{
		InfoHeaderBrush.Color = headerColor;
		InfoName = node.Name;
		string type = node.TypeName.Length > 0 ? node.TypeName : node.Ext.ToUpperInvariant() + " file";
		InfoType = node.Category.Length > 0 ? $"{type} · {node.Category}" : type;
		InfoSize = ByteSize.Format( node.Size, " " );
		InfoVersions = node.Versions switch {
			0 => "no versions",
			1 => $"1 version (id {node.VersionId})",
			_ => $"{node.Versions} versions, latest id {node.VersionId}",
		};
		InfoState = node.Deleted ? "Deleted"
			: node.CheckedOut ? $"Checked out by {( node.CheckoutUser.Length > 0 ? node.CheckoutUser : "someone" )}"
			: "Not checked out";

		int cut = node.Path.LastIndexOfAny( PathSeparators );
		InfoFolder = cut > 0 ? node.Path[ ..cut ] : node.Path;
		InfoPathToolTip = node.Path;
		InfoModified = DateTime.TryParse(
			node.Modified, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTime changed )
			? changed.ToLocalTime().ToString( "g" )
			: "unknown";

		InfoUses = Related( _childrenByParent.GetValueOrDefault( node.Id ), GraphDirection.Parents );
		InfoUsedBy = Related( _parentsByChild.GetValueOrDefault( node.Id ), GraphDirection.Children );
		CanLocateDetail = !node.Deleted
			&& node.Path.Split( PathSeparators, StringSplitOptions.RemoveEmptyEntries ).Length >= 2;

		if( keepPreview )
			return;
		PreviewImage = null;
		PreviewStatusText = "loading…";
	}

	// ------------------------------------------------------------------ private helpers

	private void SetDirectionIf( bool isSelected, GraphDirection direction )
	{
		if( isSelected )
			Direction = direction;
	}

	private void HandleLimitChanged( double value, Action resetToZero )
	{
		if( double.IsNaN( value ) ) {
			resetToZero();
			return;
		}
		if( _suppressLimitReload || IsDisposed )
			return;
		ApplyLimitsChanged( debounce: true );
	}

	private void ApplyLimitsChanged( bool debounce )
	{
		ClearLimitsCommand.NotifyCanExecuteChanged();
		GraphLimits limits = Limits;
		var layout = UIStorage.WorkspaceLayout;
		layout.GraphMaxDepth = limits.MaxDepth;
		layout.GraphMaxBreadth = limits.MaxBreadth;
		layout.GraphMaxBranchDepth = limits.MaxBranchDepth;
		UIStorage.SaveSafe();
		PendingLoad = RefilterAsync( debounce );
	}

	private void UpdatePathFocusText()
	{
		IsPathFocused = _pathTargets.Count > 0;
		PathFocusText = GraphViewRules.FormatPathFocusText( _pathTargets, ResolveNodeName );
	}

	private string? ResolveNodeName( int id ) => _nodesById.TryGetValue( id, out GraphNode? found ) ? found.Name : null;

	private string Related( IReadOnlyList<int>? ids, GraphDirection hiddenIn )
		=> GraphViewRules.FormatRelatedSummary( ids, Direction, hiddenIn, ResolveNodeName );

	private void RestoreFromState()
	{
		if( _state is not { PendingGraphRoots: null, SavedGraph: { Roots.Count: > 0 } saved } )
			return;
		UiGuards.RunSuppressed( ref _suppressDirectionReload, () => Direction = saved.Direction );

		_roots = [ .. saved.Roots ];
		_pathTargets = [ .. saved.PathTargets ];
		SavedFolderPath = saved.SelectedFolderPath;
		if( saved.Graph is { Nodes.Count: > 0 } cached && cached.Roots.SequenceEqual( saved.Roots ) ) {
			this._graph = cached;
			this._shown = DependencyGraph.Empty;
			this._hiddenNodes = 0;
			this.ShowHint = this._graph.Nodes.Count == 0;
		}
		UpdatePathFocusText();
	}

	private void PersistSavedGraph( string? selectedFolderPath = null )
	{
		if( _state is null )
			return;
		if( _roots.Count == 0 ) {
			_state.SavedGraph = null;
			return;
		}
		string? folder = selectedFolderPath ?? SavedFolderPath ?? _state.SavedGraph?.SelectedFolderPath;
		SavedFolderPath = folder;
		_state.SavedGraph = new GraphViewSnapshot(
			Direction, [ .. _roots ], [ .. _pathTargets ], folder, _graph.Nodes.Count > 0 ? _graph : null );
	}

	private void ShowGraphError( string err )
	{
		ClearDisplayedGraph( showHint: false );
		StatusText = err;
		GraphErrorText = err;
	}

	private void ClearGraphModelState()
	{
		this._graph = DependencyGraph.Empty;
		this._shown = DependencyGraph.Empty;
		this._hiddenNodes = 0;
		this._nodesById.Clear();
		this._childrenByParent.Clear();
		this._parentsByChild.Clear();
	}

	private void ClearDisplayedGraph( bool showHint )
	{
		this.ClearGraphModelState();
		this.ShowHint = showHint;
		this.CloseDetails();
		this.GraphArranged?.Invoke( GraphLayoutResult.Empty, this._currentTheme );
	}

	private async Task<T?> RunOpAsync<T>(
		OpSlot slot,
		Func<CancellationToken, CancellationTokenSource, Task<T?>> work,
		string errorLogPrefix,
		Action<string>? onError = null,
		Action? onFinally = null )
	{
		if( IsDisposed )
			return default;
		(CancellationTokenSource opCts, CancellationTokenSource? linkedCts, CancellationToken token) =
			CtsHelper.BeginLinked( ref _opSlots[ ( int )slot ], _lifetimeCts );
		using CancellationTokenSource? guard = linkedCts;
		if( token.IsCancellationRequested )
			return default;

		try {
			return await work( token, opCts );
		} catch( Exception ex ) when( ex is OperationCanceledException or ObjectDisposedException ) {
			return default;
		} catch( Exception ex ) {
			HackLogger.Warn( LogCategory, $"{errorLogPrefix}: {ex.Message}", ex );
			if( IsCurrent( slot, opCts ) )
				onError?.Invoke( ex.Message );
			return default;
		} finally {
			if( IsCurrent( slot, opCts ) )
				onFinally?.Invoke();
		}
	}

	private Task RunOpAsync(
		OpSlot slot,
		Func<CancellationToken, CancellationTokenSource, Task> work,
		string errorLogPrefix,
		Action<string>? onError = null,
		Action? onFinally = null )
		=> RunOpAsync<bool>(
			slot,
			async ( token, opCts ) => {
				await work( token, opCts );
				return true;
			},
			errorLogPrefix,
			onError,
			onFinally );

	private void CancelOp( OpSlot slot ) => CtsHelper.CancelAndDispose( ref _opSlots[ ( int )slot ] );
	private bool IsActive( CancellationToken token ) => !IsDisposed && !token.IsCancellationRequested;
	private bool IsCurrent( OpSlot slot, CancellationTokenSource opCts )
		=> !IsDisposed && ReferenceEquals( Volatile.Read( ref _opSlots[ ( int )slot ] ), opCts );
	private bool IsCurrentPreview( CancellationToken token, long previewGen, int nodeId )
		=> IsActive( token ) && previewGen == Volatile.Read( ref _previewGeneration ) && _detailNode?.Id == nodeId;

	public override void Dispose()
	{
		if( IsDisposed )
			return;
		IsDisposed = true;
		CtsHelper.CancelAndDispose( _lifetimeCts );
		for( int i = 0; i < _opSlots.Length; i++ )
			CtsHelper.CancelAndDispose( ref _opSlots[ i ] );
		base.Dispose();
	}
}