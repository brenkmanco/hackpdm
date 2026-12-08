using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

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

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;

using Windows.UI;

using DetailRow = HackPDM.Core.Services.EntryRow;

namespace HackPDM.Graph;

/// <summary>Converts any non-null boxed property value to its display string without reflection.</summary>
public sealed partial class ValueTextConverter : IValueConverter
{
	public object Convert( object? value, Type targetType, object? parameter, string language )
		=> value?.ToString() ?? string.Empty;

	public object ConvertBack( object? value, Type targetType, object? parameter, string language )
		=> throw new NotSupportedException();
}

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

/// <summary>View model for <see cref="DependencyGraphView"/>: folder tree state, entries, dependency graph layout, and file details.</summary>
[Bindable]
public sealed partial class DependencyGraphViewModel : ObservableObject, IDisposable
{
	private static readonly char[] PathSeparators = [ '\\', '/' ];

	private readonly IQueryEntryDetails _details;
	private readonly IPreviewImageLoader _previews;
	private readonly FileManagerState? _state;
	private readonly CancellationTokenSource _lifetimeCts = new();
	private readonly Dictionary<int, GraphNode> _nodesById = [];
	private readonly Dictionary<int, List<int>> _childrenByParent = [];
	private readonly Dictionary<int, List<int>> _parentsByChild = [];

	private CancellationTokenSource? _treeLoadCts;
	private CancellationTokenSource? _entriesLoadCts;
	private CancellationTokenSource? _graphLoadCts;
	private CancellationTokenSource? _detailLoadCts;
	private CancellationTokenSource? _previewLoadCts;
	private CancellationTokenSource? _themeLayoutCts;
	private long _previewGeneration;

	private DependencyGraph _graph = DependencyGraph.Empty;
	private DependencyGraph _shown = DependencyGraph.Empty;
	private int _hiddenNodes;
	private IReadOnlyList<int> _pathTargets = [];
	private CancellationTokenSource? _filterLayoutCts;
	private IReadOnlyList<int> _roots = [];
	private GraphNode? _detailNode;
	private GraphTheme _currentTheme = GraphTheme.Default;
	private long _themeGeneration;
	private GraphDetailTab _selectedDetailTab = GraphDetailTab.History;
	private bool _suppressDirectionReload;

	public DependencyGraphViewModel( IQueryEntryDetails details, IPreviewImageLoader previews, FileManagerState? state = null )
	{
		_details = details;
		_previews = previews;
		_state = state;
		RestoreFromState();
	}

	public event Action<GraphLayoutResult, GraphTheme>? GraphArranged;
	public event Action<GraphEntryItem>? SelectEntryInListRequested;
	public event Action? ClearEntryListSelectionRequested;
	public event Action<double>? ZoomRequested;
	public event Action? FitRequested;

	public RangeObservableCollection<TreeData> BreadcrumbPath { get; } = [];
	public RangeObservableCollection<GraphEntryItem> Entries { get; } = [];
	public RangeObservableCollection<HistoryRow> HistoryRows { get; } = [];
	public RangeObservableCollection<ParentRow> ParentRows { get; } = [];
	public RangeObservableCollection<ChildrenRow> ChildRows { get; } = [];
	public RangeObservableCollection<PropertiesRow> PropertyRows { get; } = [];
	public RangeObservableCollection<VersionRow> VersionRows { get; } = [];

	public SolidColorBrush InfoHeaderBrush { get; } = new();

	public bool IsDisposed { get; private set; }
	public Task? PendingLoad { get; set; }
	public Task? DetailsLoad { get; private set; }
	public string? SavedFolderPath { get; private set; }
	public IReadOnlyList<int> Roots => _graph.Roots;
	public IReadOnlyList<int> SelectedRootIds => _graph.Roots.Count > 0 ? _graph.Roots : _roots;
	/// <summary>The graph as drawn, after the cutoffs and the path focus.</summary>
	public DependencyGraph ShownGraph => _shown;
	public GraphNode? DetailNode => _detailNode;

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

	public bool HasGraphError => !string.IsNullOrEmpty( GraphErrorText );

	[ObservableProperty] public partial string EntryCountText { get; set; } = string.Empty;
	[ObservableProperty] public partial string StatusText { get; set; } = string.Empty;
	[ObservableProperty] public partial string ZoomText { get; set; } = "100%";

	/// <summary>Steps from the selected files (0 = no limit).</summary>
	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( LimitsSummary ) )]
	public partial double MaxDepth { get; set; } = UIStorage.WorkspaceLayout.GraphMaxDepth;

	/// <summary>Files shown under each file (0 = no limit).</summary>
	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( LimitsSummary ) )]
	public partial double MaxBreadth { get; set; } = UIStorage.WorkspaceLayout.GraphMaxBreadth;

	/// <summary>How far side branches grow off the main trunk (0 = no limit, 1 = nubs only).</summary>
	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( LimitsSummary ) )]
	public partial double MaxBranchDepth { get; set; } = UIStorage.WorkspaceLayout.GraphMaxBranchDepth;

	/// <summary>Whether only the paths to some files are shown.</summary>
	[ObservableProperty] public partial bool IsPathFocused { get; set; }
	[ObservableProperty] public partial string PathFocusText { get; set; } = string.Empty;

	public GraphLimits Limits => new()
	{
		MaxDepth = ToLimit( MaxDepth ),
		MaxBreadth = ToLimit( MaxBreadth ),
		MaxBranchDepth = ToLimit( MaxBranchDepth ),
	};

	/// <summary>The toolbar button's label: "Limits" or the cutoffs in effect.</summary>
	public string LimitsSummary => GraphViewRules.FormatLimitsSummary( Limits );

	private static int ToLimit( double value ) => GraphViewRules.ToLimit( value );

	partial void OnMaxDepthChanged( double value )
	{
		if( double.IsNaN( value ) )
		{
			MaxDepth = 0;
			return;
		}
		OnLimitChanged();
	}

	partial void OnMaxBreadthChanged( double value )
	{
		if( double.IsNaN( value ) )
		{
			MaxBreadth = 0;
			return;
		}
		OnLimitChanged();
	}

	partial void OnMaxBranchDepthChanged( double value )
	{
		if( double.IsNaN( value ) )
		{
			MaxBranchDepth = 0;
			return;
		}
		OnLimitChanged();
	}

	private void OnLimitChanged()
	{
		if( IsDisposed )
			return;
		GraphLimits l = Limits;
		var layout = UIStorage.WorkspaceLayout;
		layout.GraphMaxDepth = l.MaxDepth;
		layout.GraphMaxBreadth = l.MaxBreadth;
		layout.GraphMaxBranchDepth = l.MaxBranchDepth;
		UIStorage.SaveSafe();
		PendingLoad = RefilterAsync();
	}

	[RelayCommand]
	private void ClearLimits()
	{
		MaxDepth = 0;
		MaxBreadth = 0;
		MaxBranchDepth = 0;
	}

	/// <summary>Shows only the paths from the selected files to <paramref name="targets"/>; empty shows the whole graph again.</summary>
	public Task ShowPathsTo( IReadOnlyCollection<int> targets )
	{
		_pathTargets = [ .. targets.Distinct() ];
		UpdatePathFocusText();
		PersistSavedGraph();
		return PendingLoad = RefilterAsync();
	}

	[RelayCommand]
	private void ShowFullGraph() => _ = ShowPathsTo( [] );

	private void UpdatePathFocusText()
	{
		IsPathFocused = _pathTargets.Count > 0;
		PathFocusText = GraphViewRules.FormatPathFocusText(
			_pathTargets,
			id => _nodesById.TryGetValue( id, out GraphNode? one ) ? one.Name : null );
	}

	/// <summary>Cuts the loaded graph down again and redraws it, no server call.</summary>
	private async Task RefilterAsync()
	{
		if( IsDisposed || _graph.Nodes.Count == 0 )
			return;
		(_, CancellationTokenSource? linkedCts, CancellationToken token) = CtsHelper.BeginLinked( ref _filterLayoutCts, _lifetimeCts );
		using CancellationTokenSource? linkedGuard = linkedCts;
		DependencyGraph snapshot = _graph;
		GraphDirection dir = Direction;
		GraphLimits limits = Limits;
		IReadOnlyList<int> targets = _pathTargets;
		try
		{
			GraphTheme arrangeTheme = _currentTheme;
			bool needsIndex = _nodesById.Count == 0 && snapshot.Nodes.Count > 0;
			var (filtered, arrangedInitial, indexed) = await Task.Run( () =>
			{
				FilteredGraph f = GraphFilter.Apply( snapshot, dir, limits, targets );
				GraphLayoutResult a = GraphLayout.Arrange( f.Graph, dir, arrangeTheme.Form.Layout );
				(Dictionary<int, GraphNode> NodesById, Dictionary<int, List<int>> ChildrenByParent, Dictionary<int, List<int>> ParentsByChild)? idx =
					needsIndex ? GraphViewRules.IndexGraph( snapshot ) : null;
				return (f, a, idx);
			}, token );
			(GraphLayoutResult arranged, GraphTheme finalTheme) = await RearrangeIfLayoutChangedAsync(
				filtered.Graph,
				dir,
				arrangeTheme,
				arrangedInitial,
				() => !IsDisposed && !token.IsCancellationRequested && ReferenceEquals( _graph, snapshot ),
				token );
			if( IsDisposed || token.IsCancellationRequested || !ReferenceEquals( _graph, snapshot ) )
				return;
			_shown = filtered.Graph;
			_hiddenNodes = filtered.HiddenNodes;
			if( indexed is var (nodesById, childrenByParent, parentsByChild) )
			{
				ReplaceIndices( nodesById, childrenByParent, parentsByChild );
				UpdatePathFocusText();
			}
			GraphArranged?.Invoke( arranged, finalTheme );
		}
		catch( OperationCanceledException ) { }
		catch( ObjectDisposedException ) { }
		catch( Exception ex )
		{
			HackLogger.Warn( nameof( NavigatePageMenu.DependencyGraph ), $"Filtering dependency graph failed: {ex.Message}", ex );
		}
	}

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( IsChildrenDirection ) )]
	[NotifyPropertyChangedFor( nameof( IsParentsDirection ) )]
	[NotifyPropertyChangedFor( nameof( IsBothDirection ) )]
	public partial GraphDirection Direction { get; set; } = GraphDirection.Children;

	public bool IsChildrenDirection
	{
		get => Direction == GraphDirection.Children;
		set { if( value ) Direction = GraphDirection.Children; }
	}

	public bool IsParentsDirection
	{
		get => Direction == GraphDirection.Parents;
		set { if( value ) Direction = GraphDirection.Parents; }
	}

	public bool IsBothDirection
	{
		get => Direction == GraphDirection.Both;
		set { if( value ) Direction = GraphDirection.Both; }
	}

	partial void OnDirectionChanged( GraphDirection value )
	{
		if( _suppressDirectionReload || IsDisposed )
			return;
		PersistSavedGraph();
		PendingLoad = LoadGraphAsync();
	}

	public bool IsBusy => IsEntriesLoading || IsGraphLoading;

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

	public bool IsNoPreviewVisible => PreviewImage is null;

	public string DetailsText => string.Join( " | ",
		PreviewStatusText, InfoName, InfoType, InfoSize, InfoVersions, InfoState, InfoFolder, InfoModified, InfoUses, InfoUsedBy );

	public long CurrentThemeGeneration => Volatile.Read( ref _themeGeneration );

	public void SetCurrentTheme( GraphTheme theme ) => _currentTheme = theme;

	public void SetCurrentForm( GraphForm form ) => _currentTheme = _currentTheme with { Form = form };

	public long BeginThemeUpdate( GraphTheme next )
	{
		CtsHelper.CancelAndDispose( ref _themeLayoutCts );
		_currentTheme = next;
		return Interlocked.Increment( ref _themeGeneration );
	}

	public void SetSelectedDetailTab( GraphDetailTab tab, bool reloadIfOpen = true )
	{
		_selectedDetailTab = tab;
		if( reloadIfOpen && _detailNode is not null )
			_ = LoadDetailTabAsync();
	}

	public void UpdateZoom( double zoom ) => ZoomText = $"{zoom * 100:0}%";

	public void SetRoots( IReadOnlyList<int> ids, bool debounce = false )
	{
		_roots = ids;
		_pathTargets = [];
		UpdatePathFocusText();
		PersistSavedGraph();
		PendingLoad = LoadGraphAsync( debounce );
	}

	public void SaveNavigationState( string? selectedFolderPath )
	{
		if( IsDisposed )
			return;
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

	private void RestoreFromState()
	{
		if( _state is not { PendingGraphRoots: null, SavedGraph: { Roots.Count: > 0 } saved } )
			return;
		_suppressDirectionReload = true;
		try
		{
			Direction = saved.Direction;
		}
		finally
		{
			_suppressDirectionReload = false;
		}
		_roots = [ .. saved.Roots ];
		_pathTargets = [ .. saved.PathTargets ];
		SavedFolderPath = saved.SelectedFolderPath;
		if( saved.Graph is { Nodes.Count: > 0 } cached )
		{
			_graph = cached;
			_shown = DependencyGraph.Empty;
			_hiddenNodes = 0;
			ShowHint = _graph.Nodes.Count == 0;
		}
		UpdatePathFocusText();
	}

	private void PersistSavedGraph( string? selectedFolderPath = null )
	{
		if( _state is null )
			return;
		if( _roots.Count == 0 )
		{
			_state.SavedGraph = null;
			return;
		}
		string? folder = selectedFolderPath ?? SavedFolderPath ?? _state.SavedGraph?.SelectedFolderPath;
		SavedFolderPath = folder;
		_state.SavedGraph = new GraphViewSnapshot(
			Direction,
			[ .. _roots ],
			[ .. _pathTargets ],
			folder,
			_graph.Nodes.Count > 0 ? _graph : null );
	}

	public async Task<DirectoryNode?> LoadDirectoryTreeAsync()
	{
		if( IsDisposed )
			return null;
		(CancellationTokenSource opCts, CancellationTokenSource? linkedCts, CancellationToken token) = CtsHelper.BeginLinked( ref _treeLoadCts, _lifetimeCts );
		using CancellationTokenSource? linkedGuard = linkedCts;
		if( token.IsCancellationRequested )
			return null;

		IsTreeLoading = true;
		try
		{
			DirectoryNode? existing = AppComposition.FileManagerState.Tree;
			DirectoryNode? root = existing ?? await Task.Run( () => new QueryTree().LoadAsync( progress: null, token ), token );
			if( IsDisposed || token.IsCancellationRequested )
				return null;
			if( root is null )
			{
				StatusText = "The folder tree could not be read from the server.";
				return null;
			}
			AppComposition.FileManagerState.Tree ??= root;
			return root;
		}
		catch( OperationCanceledException )
		{
			return null;
		}
		catch( ObjectDisposedException )
		{
			return null;
		}
		catch( Exception ex )
		{
			HackLogger.Warn( nameof( NavigatePageMenu.DependencyGraph ), $"Loading folder tree failed: {ex.Message}", ex );
			if( !IsDisposed && ReferenceEquals( Volatile.Read( ref _treeLoadCts ), opCts ) )
				StatusText = $"The folder tree could not be read: {ex.Message}";
			return null;
		}
		finally
		{
			if( !IsDisposed && ReferenceEquals( Volatile.Read( ref _treeLoadCts ), opCts ) )
				IsTreeLoading = false;
		}
	}

	public async Task LoadEntriesAsync( int? directoryId, bool debounce = false )
	{
		if( IsDisposed )
			return;
		(CancellationTokenSource opCts, CancellationTokenSource? linkedCts, CancellationToken token) = CtsHelper.BeginLinked( ref _entriesLoadCts, _lifetimeCts );
		using CancellationTokenSource? linkedGuard = linkedCts;

		Entries.ClearIfNonEmpty();
		EntryCountText = string.Empty;
		if( directoryId is not int id || id == 0 )
		{
			IsEntriesLoading = false;
			EntryCountText = "This folder is not on the server.";
			return;
		}

		IsEntriesLoading = true;
		try
		{
			if( debounce )
				await Task.Delay( 75, token );
			if( IsDisposed || token.IsCancellationRequested )
				return;

			(bool ok, string? error, List<GraphEntryItem>? items) = await Task.Run( async () =>
			{
				Result<IReadOnlyList<RemoteEntryDto>> rows = await HpDirectory.GetEntriesAsync( id, token: token ).ConfigureAwait( false );
				token.ThrowIfCancellationRequested();
				if( !rows.Ok )
					return ( false, rows.Error, (List<GraphEntryItem>?)null );
				List<GraphEntryItem> list =
				[
					.. rows.Value!
						.Where( static r => !r.Deleted )
						.OrderBy( static r => r.Name, StringComparer.OrdinalIgnoreCase )
						.Select( static r => new GraphEntryItem( r.Id, r.Name ) )
				];
				return ( true, (string?)null, list );
			}, token );

			if( IsDisposed || token.IsCancellationRequested )
				return;
			if( !ok )
			{
				EntryCountText = $"The files could not be read: {error}";
				return;
			}
			bool applied = await Entries.ReplaceSlicedAsync(
				items!,
				initialSeedCount: 10,
				sliceSize: 12,
				sliceBudgetMs: 8,
				shouldContinue: () => !IsDisposed && !token.IsCancellationRequested,
				token: token );
			if( !applied )
				return;
			EntryCountText = Entries.Count == 1 ? "1 file" : $"{Entries.Count} files";
		}
		catch( OperationCanceledException ) { }
		catch( ObjectDisposedException ) { }
		catch( Exception ex )
		{
			HackLogger.Warn( nameof( NavigatePageMenu.DependencyGraph ), $"Loading folder entries failed: {ex.Message}", ex );
			if( !IsDisposed && ReferenceEquals( Volatile.Read( ref _entriesLoadCts ), opCts ) )
				EntryCountText = $"The files could not be read: {ex.Message}";
		}
		finally
		{
			if( !IsDisposed && ReferenceEquals( Volatile.Read( ref _entriesLoadCts ), opCts ) )
				IsEntriesLoading = false;
		}
	}

	public void FocusNode( GraphNode node )
	{
		int[] entryIds = new int[ Entries.Count ];
		for( int i = 0; i < Entries.Count; i++ )
			entryIds[ i ] = Entries[ i ].Id;
		FocusNodePlan plan = GraphViewRules.ComputeFocusPlan( entryIds, _roots, node.Id );
		if( plan.SelectEntryIndex is int idx )
			SelectEntryInListRequested?.Invoke( Entries[ idx ] );
		else if( plan.ClearListSelection )
			ClearEntryListSelectionRequested?.Invoke();

		if( plan.ShouldReloadRoots )
			SetRoots( [ node.Id ] );
	}

	public async Task LoadGraphAsync( bool debounce = false )
	{
		if( IsDisposed )
			return;
		IReadOnlyList<int> roots = _roots;
		if( roots.Count == 0 )
		{
			CtsHelper.CancelAndDispose( ref _graphLoadCts );
			GraphErrorText = null;
			ClearGraphState();
			PersistSavedGraph();
			IsGraphLoading = false;
			IsGraphBusyOverlayVisible = false;
			ShowHint = true;
			CloseDetails();
			GraphArranged?.Invoke( GraphLayoutResult.Empty, _currentTheme );
			UpdateStatus( null );
			return;
		}

		(CancellationTokenSource opCts, CancellationTokenSource? linkedCts, CancellationToken token) = CtsHelper.BeginLinked( ref _graphLoadCts, _lifetimeCts );
		using CancellationTokenSource? linkedGuard = linkedCts;
		if( token.IsCancellationRequested )
			return;

		GraphDirection direction = Direction;
		GraphLimits limits = Limits;
		IReadOnlyList<int> targets = _pathTargets;
		try
		{
			if( debounce )
				await Task.Delay( 150, token );
			if( IsDisposed || token.IsCancellationRequested )
				return;

			GraphErrorText = null;
			IsGraphLoading = true;
			IsGraphBusyOverlayVisible = true;

			Result<DependencyGraph> graphResult = await DependencyGraphLoader.LoadAsync( roots, direction, token );
			if( IsDisposed || token.IsCancellationRequested )
				return;
			if( !graphResult.Ok )
			{
				ShowGraphError( $"The dependencies could not be read: {graphResult.Error}" );
				return;
			}

			DependencyGraph loaded = graphResult.Value!;
			GraphTheme arrangeTheme = _currentTheme;
			var prepared = await Task.Run( () =>
			{
				FilteredGraph filtered = GraphFilter.Apply( loaded, direction, limits, targets );
				GraphLayoutResult arranged = GraphLayout.Arrange( filtered.Graph, direction, arrangeTheme.Form.Layout );
				var (nodesById, childrenByParent, parentsByChild) = GraphViewRules.IndexGraph( loaded );
				return (arranged, filtered, nodesById, childrenByParent, parentsByChild);
			}, token );
			(GraphLayoutResult finalArranged, GraphTheme finalTheme) = await RearrangeIfLayoutChangedAsync(
				prepared.filtered.Graph,
				direction,
				arrangeTheme,
				prepared.arranged,
				() => !IsDisposed && !token.IsCancellationRequested,
				token );

			if( IsDisposed || token.IsCancellationRequested )
				return;

			GraphErrorText = null;
			_graph = loaded;
			_shown = prepared.filtered.Graph;
			_hiddenNodes = prepared.filtered.HiddenNodes;
			ReplaceIndices( prepared.nodesById, prepared.childrenByParent, prepared.parentsByChild );
			PersistSavedGraph();
			ShowHint = _graph.Nodes.Count == 0;
			UpdatePathFocusText();
			GraphArranged?.Invoke( finalArranged, finalTheme );
		}
		catch( OperationCanceledException ) { }
		catch( ObjectDisposedException ) { }
		catch( Exception ex )
		{
			HackLogger.Warn( nameof( NavigatePageMenu.DependencyGraph ), $"Loading dependency graph failed: {ex.Message}", ex );
			if( !IsDisposed && ReferenceEquals( Volatile.Read( ref _graphLoadCts ), opCts ) )
				ShowGraphError( $"The dependencies could not be read: {ex.Message}" );
		}
		finally
		{
			if( !IsDisposed && ReferenceEquals( Volatile.Read( ref _graphLoadCts ), opCts ) )
			{
				IsGraphBusyOverlayVisible = false;
				IsGraphLoading = false;
			}
		}
	}

	private async Task<(GraphLayoutResult Arranged, GraphTheme FinalTheme)> RearrangeIfLayoutChangedAsync(
		DependencyGraph graph,
		GraphDirection dir,
		GraphTheme arrangeTheme,
		GraphLayoutResult arranged,
		Func<bool> canContinue,
		CancellationToken token )
	{
		GraphTheme finalTheme = _currentTheme;
		while( canContinue() && GraphViewRules.NeedsLayoutRearrange( arrangeTheme.Form.Layout, finalTheme.Form.Layout ) )
		{
			arrangeTheme = finalTheme;
			arranged = await Task.Run( () => GraphLayout.Arrange( graph, dir, arrangeTheme.Form.Layout ), token );
			finalTheme = _currentTheme;
		}
		return (arranged, GraphViewRules.ResolveFinalRenderTheme( arrangeTheme, _currentTheme ));
	}

	private void ShowGraphError( string err )
	{
		ClearGraphState();
		CloseDetails();
		ShowHint = false;
		GraphArranged?.Invoke( GraphLayoutResult.Empty, _currentTheme );
		StatusText = err;
		GraphErrorText = err;
	}

	public async Task<GraphLayoutResult?> ArrangeForThemeAsync( GraphTheme prev, GraphTheme next, GraphLayoutResult currentLayout )
	{
		if( IsDisposed )
			return null;
		if( _currentTheme != next )
			BeginThemeUpdate( next );
		long gen = Volatile.Read( ref _themeGeneration );
		if( _graph.Nodes.Count == 0 )
			return null;
		if( next.Form.Layout == prev.Form.Layout && currentLayout.Nodes.Count > 0 )
			return currentLayout;

		(_, CancellationTokenSource? linkedCts, CancellationToken token) = CtsHelper.BeginLinked( ref _themeLayoutCts, _lifetimeCts );
		using CancellationTokenSource? linkedGuard = linkedCts;
		if( token.IsCancellationRequested )
			return null;

		DependencyGraph snapshot = _graph;
		DependencyGraph shown = _shown;
		GraphDirection dir = Direction;
		try
		{
			GraphLayoutResult arranged = await Task.Run( () => GraphLayout.Arrange( shown, dir, next.Form.Layout ), token );
			if( IsDisposed || token.IsCancellationRequested || gen != Volatile.Read( ref _themeGeneration )
				|| !ReferenceEquals( _graph, snapshot ) || !ReferenceEquals( _shown, shown ) )
				return null;
			return arranged;
		}
		catch( OperationCanceledException )
		{
			return null;
		}
		catch( ObjectDisposedException )
		{
			return null;
		}
	}

	public void UpdateStatus( GraphNode? selectedNode )
		=> StatusText = GraphViewRules.FormatStatusText( _graph, Direction, _hiddenNodes, selectedNode );

	public Task ShowDetailsAsync( GraphNode? node, Color headerColor )
	{
		if( IsDisposed )
			return Task.CompletedTask;
		if( node is null )
		{
			CloseDetails();
			return Task.CompletedTask;
		}

		bool same = _detailNode?.Id == node.Id && IsDetailsOpen;
		_detailNode = node;
		FillInfoCard( node, headerColor, keepPreview: same );
		IsDetailsOpen = true;
		if( same )
			return DetailsLoad ?? Task.CompletedTask;
		return DetailsLoad = LoadDetailsAsync( node );
	}

	[RelayCommand]
	public void CloseDetails()
	{
		CtsHelper.CancelAndDispose( ref _detailLoadCts );
		CtsHelper.CancelAndDispose( ref _previewLoadCts );
		Interlocked.Increment( ref _previewGeneration );
		_detailNode = null;
		IsDetailsOpen = false;
	}

	[RelayCommand]
	private void FocusDetailNode()
	{
		if( _detailNode is { } node )
			FocusNode( node );
	}

	[RelayCommand( CanExecute = nameof( CanLocateDetail ) )]
	private async Task LocateDetailAsync()
	{
		if( IsDisposed || _detailNode is not { } node )
			return;
		try
		{
			string[] parts = node.Path.Split( PathSeparators, StringSplitOptions.RemoveEmptyEntries );
			if( parts.Length >= 2 )
				await AppComposition.LocateInFileManagerAsync( parts[ 1..^1 ], node.Name );
		}
		catch( Exception ex )
		{
			HackLogger.Warn( nameof( NavigatePageMenu.DependencyGraph ), $"Locating '{node.Name}' in file manager failed: {ex.Message}", ex );
		}
	}

	[RelayCommand] private void ZoomIn() => ZoomRequested?.Invoke( 1.25 );
	[RelayCommand] private void ZoomOut() => ZoomRequested?.Invoke( 0.8 );
	[RelayCommand] private void Fit() => FitRequested?.Invoke();

	public Task LoadDetailTabAsync()
	{
		if( IsDisposed )
			return Task.CompletedTask;
		(CancellationTokenSource opCts, CancellationTokenSource? linkedCts, CancellationToken token) = CtsHelper.BeginLinked( ref _detailLoadCts, _lifetimeCts );
		ClearDetailTables();
		if( _detailNode is not { } node || token.IsCancellationRequested )
		{
			linkedCts?.Dispose();
			return Task.CompletedTask;
		}
		return DetailsLoad = FillDetailTabCoreAsync( node, _selectedDetailTab, opCts, linkedCts, token );
	}

	private async Task LoadDetailsAsync( GraphNode node )
	{
		// Replace both CTSs upfront before any await so rapid node switches cannot cancel a newer preview.
		(CancellationTokenSource detailOp, CancellationTokenSource? detailLinked, CancellationToken detailToken) = CtsHelper.BeginLinked( ref _detailLoadCts, _lifetimeCts );
		(CancellationTokenSource previewOp, CancellationTokenSource? previewLinked, CancellationToken previewToken) = CtsHelper.BeginLinked( ref _previewLoadCts, _lifetimeCts );
		long previewGen = Interlocked.Increment( ref _previewGeneration );

		ClearDetailTables();
		if( detailToken.IsCancellationRequested || previewToken.IsCancellationRequested )
		{
			detailLinked?.Dispose();
			previewLinked?.Dispose();
			return;
		}

		await Task.WhenAll(
			FillDetailTabCoreAsync( node, _selectedDetailTab, detailOp, detailLinked, detailToken ),
			LoadPreviewAsync( node, previewGen, previewOp, previewLinked, previewToken ) );
	}

	private async Task FillDetailTabCoreAsync(
		GraphNode node,
		GraphDetailTab tab,
		CancellationTokenSource opCts,
		CancellationTokenSource? linkedCts,
		CancellationToken token )
	{
		using CancellationTokenSource? linkedGuard = linkedCts;
		DetailRow row = new() { Id = node.Id, LatestId = node.VersionId > 0 ? node.VersionId : null };
		try
		{
			await ( tab switch
			{
				GraphDetailTab.History => ApplyAsync( HistoryRows, _details.GetHistoryAsync( row, token ) ),
				GraphDetailTab.WhereUsed => ApplyAsync( ParentRows, _details.GetParentsAsync( row, token ) ),
				GraphDetailTab.Dependents => ApplyAsync( ChildRows, _details.GetChildrenAsync( row, token ) ),
				GraphDetailTab.Properties => ApplyAsync( PropertyRows, _details.GetPropertiesAsync( row, token ) ),
				GraphDetailTab.Info => ApplyAsync( VersionRows, _details.GetVersionInfoAsync( row, token ) ),
				_ => Task.CompletedTask,
			} );
		}
		catch( OperationCanceledException ) { }
		catch( ObjectDisposedException ) { }
		catch( Exception ex )
		{
			HackLogger.Warn( nameof( NavigatePageMenu.DependencyGraph ), $"{tab} of '{node.Name}' failed: {ex.Message}", ex );
		}

		async Task ApplyAsync<T>( RangeObservableCollection<T> target, Task<List<T>> fetch )
		{
			List<T> rows = await fetch;
			if( !IsDisposed && !token.IsCancellationRequested && ReferenceEquals( Volatile.Read( ref _detailLoadCts ), opCts ) && _detailNode?.Id == node.Id )
				target.ReplaceAll( rows );
		}
	}

	private async Task LoadPreviewAsync(
		GraphNode node,
		long previewGen,
		CancellationTokenSource opCts,
		CancellationTokenSource? linkedCts,
		CancellationToken token )
	{
		using CancellationTokenSource? linkedGuard = linkedCts;
		try
		{
			byte[]? bytes = node.VersionId > 0
				? await _details.GetPreviewImageAsync( node.VersionId, token )
				: null;
			if( IsDisposed || token.IsCancellationRequested || previewGen != Volatile.Read( ref _previewGeneration ) || _detailNode?.Id != node.Id )
				return;

			ImageSource? image = await _previews.FromBytesAsync( bytes );
			if( IsDisposed || token.IsCancellationRequested || previewGen != Volatile.Read( ref _previewGeneration ) || _detailNode?.Id != node.Id )
				return;

			PreviewImage = image;
			PreviewStatusText = "no preview";
		}
		catch( OperationCanceledException ) { }
		catch( ObjectDisposedException ) { }
		catch( Exception ex )
		{
			HackLogger.Warn( nameof( NavigatePageMenu.DependencyGraph ), $"Preview of '{node.Name}' failed: {ex.Message}", ex );
			if( !IsDisposed && !token.IsCancellationRequested && ReferenceEquals( Volatile.Read( ref _previewLoadCts ), opCts ) && _detailNode?.Id == node.Id )
				PreviewStatusText = "no preview";
		}
	}

	private void FillInfoCard( GraphNode node, Color headerColor, bool keepPreview )
	{
		InfoHeaderBrush.Color = headerColor;
		InfoName = node.Name;
		string type = node.TypeName.Length > 0 ? node.TypeName : node.Ext.ToUpperInvariant() + " file";
		InfoType = node.Category.Length > 0 ? $"{type} · {node.Category}" : type;
		InfoSize = ByteSize.Format( node.Size, " " );
		InfoVersions = node.Versions switch
		{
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
		InfoModified = DateTime.TryParse( node.Modified, CultureInfo.InvariantCulture,
			DateTimeStyles.AssumeUniversal, out DateTime changed ) ? changed.ToLocalTime().ToString( "g" ) : "unknown";

		InfoUses = Related( _childrenByParent.GetValueOrDefault( node.Id ), GraphDirection.Parents );
		InfoUsedBy = Related( _parentsByChild.GetValueOrDefault( node.Id ), GraphDirection.Children );
		string[] pathParts = node.Path.Split( PathSeparators, StringSplitOptions.RemoveEmptyEntries );
		CanLocateDetail = !node.Deleted && pathParts.Length >= 2;

		if( keepPreview )
			return;
		PreviewImage = null;
		PreviewStatusText = "loading…";
	}

	private string Related( IReadOnlyList<int>? ids, GraphDirection hiddenIn )
		=> GraphViewRules.FormatRelatedSummary(
			ids,
			Direction,
			hiddenIn,
			id => _nodesById.TryGetValue( id, out GraphNode? found ) ? found.Name : null );

	private void ClearDetailTables()
	{
		HistoryRows.ClearIfNonEmpty();
		ParentRows.ClearIfNonEmpty();
		ChildRows.ClearIfNonEmpty();
		PropertyRows.ClearIfNonEmpty();
		VersionRows.ClearIfNonEmpty();
	}

	private void ClearGraphState()
	{
		_graph = DependencyGraph.Empty;
		_shown = DependencyGraph.Empty;
		_hiddenNodes = 0;
		_nodesById.Clear();
		_childrenByParent.Clear();
		_parentsByChild.Clear();
	}

	private void ReplaceIndices(
		Dictionary<int, GraphNode> nodesById,
		Dictionary<int, List<int>> childrenByParent,
		Dictionary<int, List<int>> parentsByChild )
	{
		CopyDict( _nodesById, nodesById );
		CopyDict( _childrenByParent, childrenByParent );
		CopyDict( _parentsByChild, parentsByChild );

		static void CopyDict<TValue>( Dictionary<int, TValue> dest, Dictionary<int, TValue> src )
		{
			dest.Clear();
			foreach( KeyValuePair<int, TValue> kv in src )
				dest[ kv.Key ] = kv.Value;
		}
	}

	public void Dispose()
	{
		if( IsDisposed )
			return;
		IsDisposed = true;
		try { _lifetimeCts.Cancel(); }
		finally { _lifetimeCts.Dispose(); }
		CtsHelper.CancelAndDispose( ref _treeLoadCts );
		CtsHelper.CancelAndDispose( ref _entriesLoadCts );
		CtsHelper.CancelAndDispose( ref _graphLoadCts );
		CtsHelper.CancelAndDispose( ref _detailLoadCts );
		CtsHelper.CancelAndDispose( ref _previewLoadCts );
		CtsHelper.CancelAndDispose( ref _themeLayoutCts );
		CtsHelper.CancelAndDispose( ref _filterLayoutCts );
		GC.SuppressFinalize( this );
	}
}
