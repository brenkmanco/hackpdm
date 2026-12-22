using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Odoo.Models;
using HackPDM.Core.Pdm;
using HackPDM.Core.Queries;
using HackPDM.Core.Services;
using HackPDM.Dialogs;
using HackPDM.Infrastructure;

using Microsoft.UI.Xaml.Data;

namespace HackPDM.Search;

[Bindable]
public sealed partial class SearchOdooViewModel : OperationViewModel
{
	private const string DefaultMaxResults = "100";
	private const string LogCategory = "Search";

	private readonly record struct ActionAlert( string? Message, string? Title = "Error", MessageBoxIcon Icon = MessageBoxIcon.Error );

	private static readonly OperatorsRow[] SharedOperators =
		[ .. Enum.GetValues<Operators>().Select( static op => new OperatorsRow { Operator = op } ) ];

	private readonly IQuerySearch _search;
	private readonly IPdmWorkflowService _workflow;
	private readonly IEntryFileService _files;
	private readonly Func<IReadOnlyList<string>, string?, Task> _locate;
	private readonly Func<Func<Task>, Task<bool>>? _runTracked;

	private bool _disposed;
	private bool _resultsAreLocalOnly;
	private bool _resultsAreDeletedRemotely;
	private bool _resultsAreCheckedOutMe;
	private OdooLookupCache? _loadedLookups;
	private string? _loadedAccountKey;
	private CancellationTokenSource? _searchCts;
	private CancellationTokenSource? _actionCts;

	public SearchOdooViewModel(
		IQuerySearch search,
		IPdmWorkflowService workflow,
		IEntryFileService files,
		IDialogService dialogs,
		IOperationReporter reporter,
		Func<IReadOnlyList<string>, string?, Task> locate,
		Func<Func<Task>, Task<bool>>? runTracked = null )
		: base( dialogs, reporter, workflow.OperationLock )
	{
		_search = search;
		_workflow = workflow;
		_files = files;
		_locate = locate;
		_runTracked = runTracked;
	}

	public event Action<int>? SearchCompleted;

	public RangeObservableCollection<SearchRow> SearchResultsList { get; } = [];
	public RangeObservableCollection<SearchPropertiesRow> PropertiesActive { get; } = [];
	public RangeObservableCollection<SearchPropertiesRow> PropertiesSearchable { get; } = [];
	public IReadOnlyList<OperatorsRow> OperatorList => SharedOperators;

	public IReadOnlyList<SearchRow> SelectedResults {
		get;
		set {
			field = NormalizeSelectedRows( value );
			this.NotifySelectionCommandsChanged();
		}
	} = [];
	public IReadOnlyList<SearchPropertiesRow> SelectedActiveProperties {
		get;
		set => field = value ?? [];
	} = [];

	[ObservableProperty] public partial string FileName { get; set; } = string.Empty;
	[ObservableProperty] public partial string MaxResults { get; set; } = DefaultMaxResults;
	[ObservableProperty] public partial OperatorsRow? SelectedComparer { get; set; }
	[ObservableProperty] public partial bool IsSearching { get; set; }
	[ObservableProperty] public partial string SearchStatusText { get; set; } = string.Empty;
	[ObservableProperty] public partial SearchPropertiesRow? SelectedProperty { get; set; }
	[ObservableProperty] public partial OperatorsRow? SelectedPropertyOperator { get; set; }
	[ObservableProperty] public partial string PropertyValue { get; set; } = string.Empty;

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( IsLocalOnlyEnabled ) )]
	public partial bool CheckedOutMe { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( IsLocalOnlyEnabled ) )]
	public partial bool DeletedRemotely { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( AreRemoteFiltersEnabled ) )]
	public partial bool LocalOnly { get; set; }

	public bool AreRemoteFiltersEnabled => !LocalOnly;
	public bool IsLocalOnlyEnabled => !CheckedOutMe && !DeletedRemotely;
	public string QuickResultsPlaceholder => SearchResultsList.Count == 0
		? "Jump to result…"
		: $"Jump to result ({SearchResultsList.Count})…";

	partial void OnLocalOnlyChanged( bool value )
	{
		if( !value )
			return;
		CheckedOutMe = false;
		DeletedRemotely = false;
	}

	protected override void OnOperationLockChanged()
	{
		if( _disposed )
			return;
		NotifySelectionCommandsChanged();
	}

	internal void RefreshContextMenuState() => NotifySelectionCommandsChanged();

	private void NotifySelectionCommandsChanged()
	{
		CheckoutCommand.NotifyCanExecuteChanged();
		UndoCheckoutCommand.NotifyCanExecuteChanged();
		CheckoutAndOpenCommand.NotifyCanExecuteChanged();
		OpenCommand.NotifyCanExecuteChanged();
		OnPropertyChanged( nameof( CanLocateSelected ) );
		OnPropertyChanged( nameof( CanCheckoutSubmenu ) );
	}

	public void LoadLookups()
	{
		OdooLookupCache currentLookups = OdooDefaults.Instance.Lookups;
		string accountKey = CurrentAccountKey();
		bool accountChanged = _loadedAccountKey is not null
			&& !string.Equals( _loadedAccountKey, accountKey, StringComparison.OrdinalIgnoreCase );

		bool lookupsChanged = SearchRules.HasSessionOrLookupsChanged( _loadedAccountKey, accountKey, _loadedLookups, currentLookups );
		if( lookupsChanged ) {
			_loadedLookups = currentLookups;
			_loadedAccountKey = accountKey;
		}
		UiDispatcher.RunOrPost( () => {
			if( lookupsChanged ) {
				this.ClearActivePropertyFilters();
				this.PropertiesSearchable.ReplaceAll( this._search.GetSearchableProperties() );
				if( accountChanged || ReferenceEquals( currentLookups, OdooLookupCache.Empty ) ) {
					this.ClearSearchResults();
				}
			}
			this.EnsureDefaultOperators( overwrite: false );
		} );
	}

	public void ResetForSessionChange()
	{
		CancelPendingOperations();
		_loadedLookups = null;
		_loadedAccountKey = null;
		UiDispatcher.RunOrPost( () => {
			ClearSearchResults();
			ClearActivePropertyFilters();
			PropertiesSearchable.ClearIfNonEmpty();
		} );
	}

	public void CancelPendingOperations()
	{
		CtsHelper.CancelAndDispose( ref _searchCts );
		CtsHelper.CancelAndDispose( ref _actionCts );
	}

	public override void Dispose()
	{
		if( _disposed )
			return;
		_disposed = true;
		CancelPendingOperations();
		base.Dispose();
	}

	// ------------------------------------------------------------------ search & property filters

	[RelayCommand( AllowConcurrentExecutions = true )]
	private async Task SearchAsync()
	{
		if( !SearchRules.TryParseMaxResults( MaxResults, out int maxResults ) ) {
			await Dialogs.ShowMessageAsync(
				"Max Results must be a positive whole number.", "Invalid Limit", MessageBoxButtons.OK, MessageBoxIcon.Warning );
			return;
		}

		CancellationTokenSource localCts = CtsHelper.Replace( ref _searchCts );
		CancellationToken token = localCts.Token;
		IsSearching = true;
		SearchStatusText = "Searching…";
		try {
			EntrySearchQuery query = SearchRules.BuildQuery(
				FileName, SelectedComparer?.OpRepr, CheckedOutMe, DeletedRemotely, LocalOnly, maxResults, PropertiesActive );
			Result<List<SearchRow>> result = await _search.SearchWithStatusAsync( query, token );
			if( token.IsCancellationRequested || !ReferenceEquals( Volatile.Read( ref _searchCts ), localCts ) )
				return;

			bool hasRows = result.Ok && result.Value is not null;
			this.SelectedResults = [];
			if( hasRows ) {
				this._resultsAreLocalOnly = query.LocalOnly;
				this._resultsAreDeletedRemotely = query.DeletedRemotely;
				this._resultsAreCheckedOutMe = query.CheckedOutToMe;
				this.SearchResultsList.ReplaceAll( result.Value! );
			} else {
				this._resultsAreLocalOnly = false;
				this._resultsAreDeletedRemotely = false;
				this._resultsAreCheckedOutMe = false;
				this.SearchResultsList.ClearIfNonEmpty();
			}
			SearchStatusText = SearchRules.FormatSearchStatusText( result );
			OnPropertyChanged( nameof( QuickResultsPlaceholder ) );
			SearchCompleted?.Invoke( hasRows ? result.Value!.Count : 0 );
		} catch( OperationCanceledException ) when( token.IsCancellationRequested ) {
			if( ReferenceEquals( Volatile.Read( ref _searchCts ), localCts ) && SearchStatusText == "Searching…" )
				SearchStatusText = string.Empty;
		} catch( Exception ex ) {
			HackLogger.Error( LogCategory, $"Search failed: {ex.Message}", ex );
			if( ReferenceEquals( Volatile.Read( ref _searchCts ), localCts ) )
				SearchStatusText = $"Search failed: {ex.Message}";
		} finally {
			CancellationTokenSource? current = Volatile.Read( ref _searchCts );
			if( ReferenceEquals( current, localCts ) || current is null )
				IsSearching = false;
		}
	}

	[RelayCommand]
	private void Reset()
	{
		CtsHelper.CancelAndDispose( ref _searchCts );
		FileName = string.Empty;
		SelectedProperty = null;
		PropertyValue = string.Empty;
		CheckedOutMe = false;
		DeletedRemotely = false;
		LocalOnly = false;
		MaxResults = DefaultMaxResults;
		ClearSearchResults();
		PropertiesActive.ClearIfNonEmpty();
		SelectedActiveProperties = [];
		EnsureDefaultOperators( overwrite: true );
	}

	[RelayCommand]
	private async Task AddPropertyAsync()
	{
		try {
			string? propType = SelectedProperty is { } sel && OdooDefaults.Instance.IdToProp.TryGetValue( sel.ID, out HpProperty? hpProp )
				? hpProp.prop_type
				: null;
			(bool isValid, string? errorMessage) = SearchRules.ValidatePropertyFilter(
				SelectedProperty, SelectedPropertyOperator, PropertyValue, propType );
			if( !isValid ) {
				bool missingField = SelectedProperty is null || SelectedPropertyOperator is null;
				await Dialogs.ShowMessageAsync(
					errorMessage ?? "Select both a Property and a Comparer before adding a filter.",
					missingField ? "Missing Filter Field" : "Invalid Filter Value",
					MessageBoxButtons.OK,
					missingField ? MessageBoxIcon.Information : MessageBoxIcon.Warning );
				return;
			}

			SearchPropertiesRow prop = SelectedProperty!;
			PropertiesActive.Add( new SearchPropertiesRow {
				ID = prop.ID,
				Comparer = SelectedPropertyOperator!.Operator,
				Value = PropertyValue,
				Name = prop.Name,
				Text = prop.Text,
				IsTextOrDate = prop.IsTextOrDate,
			} );
			PropertyValue = string.Empty;
		} catch( Exception ex ) {
			HackLogger.Warn( LogCategory, $"Adding property filter failed: {ex.Message}", ex );
		}
	}

	[RelayCommand]
	private void DeleteProperties()
	{
		foreach( SearchPropertiesRow row in SelectedActiveProperties.ToList() )
			PropertiesActive.Remove( row );
	}

	[RelayCommand]
	private void ResetProperties() => PropertiesActive.ClearIfNonEmpty();

	// ------------------------------------------------------------------ PDM actions & locate

	public bool CanLocateSelected => SearchRules.CanLocateSelected( SelectedResults, IsOperationLocked );
	public bool CanCheckoutSubmenu
		=> SearchRules.CanCheckoutSubmenu(
			SelectedResults, _resultsAreLocalOnly, _resultsAreDeletedRemotely, _resultsAreCheckedOutMe, IsOperationLocked );

	private bool CanCheckoutSelected()
		=> SearchRules.CanCheckout(
			SelectedResults, _resultsAreLocalOnly, _resultsAreDeletedRemotely, _resultsAreCheckedOutMe, IsOperationLocked );

	private bool CanUndoCheckoutSelected()
		=> SearchRules.CanUndoCheckout(
			SelectedResults, _resultsAreLocalOnly, _resultsAreDeletedRemotely, IsOperationLocked );

	private bool CanOpenSelected()
		=> SearchRules.CanOpen( SelectedResults, _resultsAreDeletedRemotely, IsOperationLocked );

	[RelayCommand( CanExecute = nameof( CanCheckoutSelected ) )]
	private Task CheckoutAsync() => RunCheckoutActionAsync( checkout: true, openAfter: false );

	[RelayCommand( CanExecute = nameof( CanUndoCheckoutSelected ) )]
	private Task UndoCheckoutAsync() => RunCheckoutActionAsync( checkout: false, openAfter: false );

	[RelayCommand( CanExecute = nameof( CanCheckoutSelected ) )]
	private Task CheckoutAndOpenAsync() => RunCheckoutActionAsync( checkout: true, openAfter: true );

	[RelayCommand( CanExecute = nameof( CanOpenSelected ) )]
	private Task OpenAsync() => RunSelectedActionAsync(
		"Open",
		warnIfEmpty: false,
		( selected, token ) => {
			SearchRow[] eligible = [ .. selected.Where( r => EntryActionRules.IsSearchOpenEligible( r, _resultsAreDeletedRemotely ) ) ];
			return eligible.Length == 0
				? Task.FromResult<ActionAlert>( default )
				: ExecuteOpenCoreAsync( eligible, token );
		} );

	[RelayCommand]
	private async Task LocateAsync( SearchRow? row )
	{
		if( row is null || IsOperationLocked )
			return;
		try {
			await _locate( _search.TreeSegmentsBelowRoot( row ), row.Name );
		} catch( OperationCanceledException ) {
		} catch( Exception ex ) {
			HackLogger.Error( LogCategory, $"Locating '{row.Name}' failed: {ex.Message}", ex );
		}
	}

	private Task RunCheckoutActionAsync( bool checkout, bool openAfter )
	{
		string opName = checkout ? "Checkout" : "Undo Checkout";
		return RunSelectedActionAsync( opName, warnIfEmpty: true, async ( selected, token ) => {
			SearchRow[] eligible =
			[
				.. selected.Where( r => checkout
					? EntryActionRules.IsSearchCheckoutEligible( r, _resultsAreLocalOnly, _resultsAreDeletedRemotely, _resultsAreCheckedOutMe )
					: EntryActionRules.IsSearchUndoCheckoutEligible( r, _resultsAreLocalOnly, _resultsAreDeletedRemotely ) )
			];
			int[] ids = RemoteIds( eligible.Select( static r => r.Id ) );
			if( ids.Length == 0 ) {
				return new ActionAlert(
					checkout ? "Can't checkout local only entries" : "Can't uncheckout local only entries",
					Title: null,
					Icon: MessageBoxIcon.Information );
			}

			(bool ok, ActionAlert checkoutAlert) = await ExecuteCheckoutCoreAsync( ids, checkout, token );
			return ok && openAfter ? await ExecuteOpenCoreAsync( eligible, token ) : checkoutAlert;
		} );
	}

	private Task RunSelectedActionAsync(
		string opName,
		bool warnIfEmpty,
		Func<SearchRow[], CancellationToken, Task<ActionAlert>> work )
		=> GuardAsync( opName, () => RunWithLockAsync( opName, async () => {
			SearchRow[] selected = [ .. SelectedResults ];
			if( selected.Length == 0 ) {
				if( warnIfEmpty )
					await ShowSafelyAsync( "Select at least one search result first." );
				return;
			}

			CancellationToken token = CtsHelper.Replace( ref _actionCts ).Token;
			ActionAlert alert = await work( selected, token );
			if( alert.Message is not null )
				await ShowSafelyAsync( alert.Message, alert.Title, alert.Icon );
		} ) );

	private async Task<(bool Ok, ActionAlert Alert)> ExecuteCheckoutCoreAsync( int[] ids, bool checkout, CancellationToken token )
	{
		string opName = checkout ? "Checkout" : "Undo Checkout";
		try {
			token.ThrowIfCancellationRequested();
			async Task RunCoreAsync()
			{
				Reporter.ShowWindow();
				if( checkout )
					await _workflow.CheckoutLatestAsync( ids, token );
				else
					await _workflow.UnCheckoutAsync( ids, token );
			}

			bool ok = _runTracked is not null
				? await _runTracked( RunCoreAsync ).WaitAsync( token )
				: await RunUntrackedAsync( RunCoreAsync, token );
			return (ok, default);
		} catch( PdmOperationInProgressException ex ) {
			HackLogger.Info( LogCategory, ex.Message );
			Reporter.Log( StatusMessage.INFO, ex.Message );
			return (false, new ActionAlert( ex.Message, "Operation In Progress", MessageBoxIcon.Information ));
		} catch( OperationCanceledException ) {
			if( !token.IsCancellationRequested ) {
				HackLogger.Info( LogCategory, $"{opName} operation cancelled." );
				Reporter.Log( StatusMessage.INFO, $"{opName}: cancelled." );
			}
			return (false, default);
		} catch( Exception ex ) {
			HackLogger.Error( LogCategory, $"{opName} operation failed: {ex.Message}", ex );
			Reporter.Log( StatusMessage.ERROR, $"{opName} operation failed: {ex.Message}" );
			return (false, new ActionAlert( $"Operation failed: {ex.Message}" ));
		}

		static async Task<bool> RunUntrackedAsync( Func<Task> body, CancellationToken ct )
		{
			await body().WaitAsync( ct );
			return true;
		}
	}

	private async Task<ActionAlert> ExecuteOpenCoreAsync( IReadOnlyList<SearchRow> selected, CancellationToken token )
	{
		try {
			List<string> errors = [];
			await Task.Run( async () => {
				foreach( SearchRow row in selected ) {
					token.ThrowIfCancellationRequested();
					if( row.Id is int id and not 0 ) {
						Result<bool> res = await _files.OpenLatestRemoteAsync( id, token );
						if( !res.Ok || !res.Value )
							errors.Add( res.Error ?? $"Could not open entry {id}." );
					} else if( row.Directory is { Length: > 0 } directory ) {
						if( !Path.IsPathFullyQualified( directory )
							|| !PwaPaths.IsInsideDirectory( directory, PwaPaths.Vault, allowRoot: true ) ) {
							errors.Add( $"Refused opening path outside vault: '{directory}'." );
							continue;
						}
						if( row.Name is { Length: > 0 } name ) {
							if( !LocalFileWriter.IsSingleSafeFileName( name )
								|| PwaPaths.ResolveInsideRoot( directory, name, allowRoot: false ) is not { } targetPath
								|| PwaPaths.IsReparsePointOrSymlink( targetPath ) ) {
								errors.Add( $"Refused opening unsafe or symlinked file '{name}'." );
								continue;
							}
							if( !_files.OpenFile( targetPath ) )
								errors.Add( $"Could not open '{name}'." );
						} else if( !_files.OpenFolder( directory ) ) {
							errors.Add( $"Could not open folder '{directory}'." );
						}
					}
				}
			}, token );
			return errors.Count > 0
				? new ActionAlert( string.Join( Environment.NewLine, errors ), "Open Failed" )
				: default;
		} catch( PdmOperationInProgressException ex ) {
			return new ActionAlert( ex.Message, "Operation In Progress", MessageBoxIcon.Information );
		} catch( OperationCanceledException ) {
			return default;
		} catch( Exception ex ) {
			HackLogger.Error( LogCategory, $"Opening selected files failed: {ex.Message}", ex );
			return new ActionAlert( $"Could not open file(s): {ex.Message}", "Open Failed" );
		}
	}

	// ------------------------------------------------------------------ helpers

	private void ClearSearchResults()
	{
		this._resultsAreLocalOnly = false;
		this._resultsAreDeletedRemotely = false;
		this._resultsAreCheckedOutMe = false;
		this.SelectedResults = [];
		this.SearchResultsList.ClearIfNonEmpty();
		this.SearchStatusText = string.Empty;
		this.OnPropertyChanged( nameof( this.QuickResultsPlaceholder ) );
	}

	private void ClearActivePropertyFilters()
	{
		SelectedProperty = null;
		PropertiesActive.ClearIfNonEmpty();
		SelectedActiveProperties = [];
	}

	private void EnsureDefaultOperators( bool overwrite )
	{
		if( overwrite || SelectedComparer is null )
			SelectedComparer = OperatorList.FirstOrDefault( static o => o.Operator == Operators.ILike );
		if( overwrite || SelectedPropertyOperator is null )
			SelectedPropertyOperator = OperatorList.FirstOrDefault( static o => o.Operator == Operators.Equal );
	}

	private static IReadOnlyList<SearchRow> NormalizeSelectedRows( IReadOnlyList<SearchRow>? rows )
	{
		if( rows is null || rows.Count == 0 ) {
			return [];
		}
		for( int i = 0; i < rows.Count; i++ ) {
			if( rows[ i ] is null ) {
				List<SearchRow> filtered = new( rows.Count - 1 );
				for( int j = 0; j < rows.Count; j++ ) {
					if( rows[ j ] is { } valid ) {
						filtered.Add( valid );
					}
				}
				return filtered;
			}
		}
		return rows;
	}

	private static string CurrentAccountKey()
	{
		OdooDefaults odoo = OdooDefaults.Instance;
		return $"{odoo.OdooUrl}|{odoo.OdooDb}|{odoo.OdooUser}|{HackDefaults.Instance.PwaPathAbsolute}";
	}
}