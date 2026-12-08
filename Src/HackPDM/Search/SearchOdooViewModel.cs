using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Odoo.Models;
using HackPDM.Core.Pdm;
using HackPDM.Core.Queries;
using HackPDM.Core.Services;
using HackPDM.Dialogs;
using HackPDM.Infrastructure;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using Microsoft.UI.Xaml.Data;

namespace HackPDM.Search;

[Bindable]
public sealed partial class SearchOdooViewModel : OperationViewModel, IDisposable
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
	private readonly OperationLockGate _lockGate;

	private bool _disposed;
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
		Func<Func<Task>, Task<bool>>? runTracked = null ) : base( dialogs, reporter )
	{
		_search = search;
		_workflow = workflow;
		_files = files;
		_locate = locate;
		_runTracked = runTracked;
		_lockGate = new OperationLockGate( workflow.OperationLock, OnOperationLockStateChanged );
		_lockGate.Attach();
		IsOperationLocked = _lockGate.IsLocked;
	}

	public event Action<int>? SearchCompleted;

	public RangeObservableCollection<SearchRow> SearchResultsList { get; } = [];
	public RangeObservableCollection<SearchPropertiesRow> PropertiesActive { get; } = [];
	public RangeObservableCollection<SearchPropertiesRow> PropertiesSearchable { get; } = [];
	public IReadOnlyList<OperatorsRow> OperatorList => SharedOperators;

	public IReadOnlyList<SearchRow> SelectedResults { get; set; } = [];
	public IReadOnlyList<SearchPropertiesRow> SelectedActiveProperties { get; set; } = [];

	[ObservableProperty] public partial string FileName { get; set; } = string.Empty;
	[ObservableProperty] public partial string MaxResults { get; set; } = DefaultMaxResults;
	[ObservableProperty] public partial OperatorsRow? SelectedComparer { get; set; }
	[ObservableProperty] public partial bool IsSearching { get; set; }
	[ObservableProperty] public partial string SearchStatusText { get; set; } = string.Empty;
	[ObservableProperty] public partial SearchPropertiesRow? SelectedProperty { get; set; }
	[ObservableProperty] public partial OperatorsRow? SelectedPropertyOperator { get; set; }
	[ObservableProperty] public partial string PropertyValue { get; set; } = string.Empty;

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( IsNotOperationLocked ) )]
	[NotifyCanExecuteChangedFor(
		nameof( CheckoutCommand ),
		nameof( UndoCheckoutCommand ),
		nameof( CheckoutAndOpenCommand ),
		nameof( OpenCommand ) )]
	public partial bool IsOperationLocked { get; private set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( IsLocalOnlyEnabled ) )]
	public partial bool CheckedOutMe { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( IsLocalOnlyEnabled ) )]
	public partial bool DeletedRemotely { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( AreRemoteFiltersEnabled ) )]
	public partial bool LocalOnly { get; set; }

	public bool IsNotOperationLocked => !IsOperationLocked;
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

	private void OnOperationLockStateChanged()
	{
		if( !_disposed )
			IsOperationLocked = _lockGate.IsLocked;
	}

	public void LoadLookups()
	{
		OdooLookupCache currentLookups = OdooDefaults.Instance.Lookups;
		string accountKey = CurrentAccountKey();
		bool accountChanged = _loadedAccountKey is not null
			&& !string.Equals( _loadedAccountKey, accountKey, StringComparison.OrdinalIgnoreCase );

		if( SearchRules.HasSessionOrLookupsChanged( _loadedAccountKey, accountKey, _loadedLookups, currentLookups ) )
		{
			_loadedLookups = currentLookups;
			_loadedAccountKey = accountKey;
			UiDispatcher.RunOrPost( () =>
			{
				PropertiesSearchable.ReplaceAll( _search.GetSearchableProperties() );
				ClearActivePropertyFilters();
				if( accountChanged || ReferenceEquals( currentLookups, OdooLookupCache.Empty ) )
					ClearSearchResults();
			} );
		}
		EnsureDefaultOperators( overwrite: false );
	}

	public void ResetForSessionChange()
	{
		CancelPendingOperations();
		_loadedLookups = null;
		_loadedAccountKey = null;
		UiDispatcher.RunOrPost( () =>
		{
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

	public void Dispose()
	{
		if( _disposed )
			return;
		_disposed = true;
		_lockGate.Dispose();
		CancelPendingOperations();
		GC.SuppressFinalize( this );
	}

	// ------------------------------------------------------------------ search & property filters

	[RelayCommand]
	private async Task SearchAsync()
	{
		if( !SearchRules.TryParseMaxResults( MaxResults, out int maxResults ) )
		{
			await Dialogs.ShowMessageAsync(
				"Max Results must be a positive whole number.", "Invalid Limit", MessageBoxButtons.OK, MessageBoxIcon.Warning );
			return;
		}

		CancellationTokenSource localCts = CtsHelper.Replace( ref _searchCts );
		CancellationToken token = localCts.Token;
		IsSearching = true;
		SearchStatusText = "Searching…";
		try
		{
			EntrySearchQuery query = SearchRules.BuildQuery(
				FileName, SelectedComparer?.OpRepr, CheckedOutMe, DeletedRemotely, LocalOnly, maxResults, PropertiesActive );
			Result<List<SearchRow>> result = await _search.SearchWithStatusAsync( query, token );
			if( token.IsCancellationRequested || !ReferenceEquals( Volatile.Read( ref _searchCts ), localCts ) )
				return;

			bool hasRows = result.Ok && result.Value is not null;
			if( hasRows )
				SearchResultsList.ReplaceAll( result.Value! );
			else
			{
				SearchResultsList.ClearIfNonEmpty();
				SelectedResults = [];
			}
			SearchStatusText = SearchRules.FormatSearchStatusText( result );
			OnPropertyChanged( nameof( QuickResultsPlaceholder ) );
			SearchCompleted?.Invoke( hasRows ? result.Value!.Count : 0 );
		}
		catch( OperationCanceledException ) when( token.IsCancellationRequested )
		{
			if( ReferenceEquals( Volatile.Read( ref _searchCts ), localCts ) && SearchStatusText == "Searching…" )
				SearchStatusText = string.Empty;
		}
		catch( Exception ex )
		{
			HackLogger.Error( LogCategory, $"Search failed: {ex.Message}", ex );
			if( ReferenceEquals( Volatile.Read( ref _searchCts ), localCts ) )
				SearchStatusText = $"Search failed: {ex.Message}";
		}
		finally
		{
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
		SearchResultsList.ClearIfNonEmpty();
		OnPropertyChanged( nameof( QuickResultsPlaceholder ) );
		PropertiesActive.ClearIfNonEmpty();
		SearchStatusText = string.Empty;
		EnsureDefaultOperators( overwrite: true );
	}

	[RelayCommand]
	private async Task AddPropertyAsync()
	{
		try
		{
			string? propType = SelectedProperty is { } sel && OdooDefaults.Instance.IdToProp.TryGetValue( sel.ID, out HpProperty? hpProp )
				? hpProp.prop_type
				: null;
			(bool isValid, string? errorMessage) = SearchRules.ValidatePropertyFilter(
				SelectedProperty, SelectedPropertyOperator, PropertyValue, propType );
			if( !isValid )
			{
				bool missingField = SelectedProperty is null || SelectedPropertyOperator is null;
				await Dialogs.ShowMessageAsync(
					errorMessage ?? "Select both a Property and a Comparer before adding a filter.",
					missingField ? "Missing Filter Field" : "Invalid Filter Value",
					MessageBoxButtons.OK,
					missingField ? MessageBoxIcon.Information : MessageBoxIcon.Warning );
				return;
			}

			SearchPropertiesRow prop = SelectedProperty!;
			PropertiesActive.Add( new SearchPropertiesRow
			{
				ID = prop.ID,
				Comparer = SelectedPropertyOperator!.Operator,
				Value = PropertyValue,
				Name = prop.Name,
				Text = prop.Text,
				IsTextOrDate = prop.IsTextOrDate,
			} );
			PropertyValue = string.Empty;
		}
		catch( Exception ex )
		{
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

	private bool CanRunPdmAction() => !IsOperationLocked;

	[RelayCommand( CanExecute = nameof( CanRunPdmAction ) )]
	private Task CheckoutAsync() => RunCheckoutActionAsync( checkout: true, openAfter: false );

	[RelayCommand( CanExecute = nameof( CanRunPdmAction ) )]
	private Task UndoCheckoutAsync() => RunCheckoutActionAsync( checkout: false, openAfter: false );

	[RelayCommand( CanExecute = nameof( CanRunPdmAction ) )]
	private Task CheckoutAndOpenAsync() => RunCheckoutActionAsync( checkout: true, openAfter: true );

	[RelayCommand( CanExecute = nameof( CanRunPdmAction ) )]
	private Task OpenAsync() => RunSelectedActionAsync(
		"Open",
		warnIfEmpty: false,
		selected => ExecuteOpenCoreAsync( selected, CtsHelper.Replace( ref _actionCts ).Token ) );

	[RelayCommand]
	private async Task LocateAsync( SearchRow? row )
	{
		if( row is null )
			return;
		try
		{
			await _locate( _search.TreeSegmentsBelowRoot( row ), row.Name );
		}
		catch( OperationCanceledException )
		{
		}
		catch( Exception ex )
		{
			HackLogger.Error( LogCategory, $"Locating '{row.Name}' failed: {ex.Message}", ex );
		}
	}

	private Task RunCheckoutActionAsync( bool checkout, bool openAfter )
	{
		string opName = checkout ? "Checkout" : "Undo Checkout";
		return RunSelectedActionAsync( opName, warnIfEmpty: true, async selected =>
		{
			int[] ids = RemoteIds( selected.Select( static r => r.Id ) );
			if( ids.Length == 0 )
			{
				return new ActionAlert(
					checkout ? "Can't checkout local only entries" : "Can't uncheckout local only entries",
					Title: null,
					Icon: MessageBoxIcon.Information );
			}

			using IDisposable? lease = _workflow.OperationLock.TryAcquire( opName );
			if( lease is null )
			{
				return new ActionAlert(
					_workflow.OperationLock.FormatBusyMessage( opName ),
					"Operation In Progress",
					MessageBoxIcon.Information );
			}

			CancellationToken token = CtsHelper.Replace( ref _actionCts ).Token;
			(bool ok, ActionAlert checkoutAlert) = await ExecuteCheckoutCoreAsync( ids, checkout, token );
			return ok && openAfter ? await ExecuteOpenCoreAsync( selected, token ) : checkoutAlert;
		} );
	}

	private async Task RunSelectedActionAsync(
		string opName,
		bool warnIfEmpty,
		Func<SearchRow[], Task<ActionAlert>> work )
	{
		if( !await _lockGate.EnsureNotLockedAsync( Dialogs, opName ) )
			return;
		SearchRow[] selected = [ .. SelectedResults ];
		if( selected.Length == 0 )
		{
			if( warnIfEmpty )
				await ShowSafelyAsync( "Select at least one search result first." );
			return;
		}

		ActionAlert alert = await work( selected );
		if( alert.Message is not null )
			await ShowSafelyAsync( alert.Message, alert.Title, alert.Icon );
	}

	private async Task<(bool Ok, ActionAlert Alert)> ExecuteCheckoutCoreAsync( int[] ids, bool checkout, CancellationToken token )
	{
		string opName = checkout ? "Checkout" : "Undo Checkout";
		try
		{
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
		}
		catch( PdmOperationInProgressException ex )
		{
			HackLogger.Info( LogCategory, ex.Message );
			Reporter.Log( StatusMessage.INFO, ex.Message );
			return (false, new ActionAlert( ex.Message, "Operation In Progress", MessageBoxIcon.Information ));
		}
		catch( OperationCanceledException )
		{
			if( !token.IsCancellationRequested )
			{
				HackLogger.Info( LogCategory, $"{opName} operation cancelled." );
				Reporter.Log( StatusMessage.INFO, $"{opName}: cancelled." );
			}
			return (false, default);
		}
		catch( Exception ex )
		{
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
		try
		{
			await Task.Run( async () =>
			{
				foreach( SearchRow row in selected )
				{
					token.ThrowIfCancellationRequested();
					if( row.Id is int id and not 0 )
						await _files.OpenLatestRemoteAsync( id, token );
					else if( row.Directory is { Length: > 0 } directory )
					{
						if( row.Name is { Length: > 0 } name )
							_files.OpenFile( Path.Combine( directory, name ) );
						else
							_files.OpenFolder( directory );
					}
				}
			}, token );
			return default;
		}
		catch( PdmOperationInProgressException ex )
		{
			return new ActionAlert( ex.Message, "Operation In Progress", MessageBoxIcon.Information );
		}
		catch( OperationCanceledException )
		{
			return default;
		}
		catch( Exception ex )
		{
			HackLogger.Error( LogCategory, $"Opening selected files failed: {ex.Message}", ex );
			return new ActionAlert( $"Could not open file(s): {ex.Message}", "Open Failed" );
		}
	}

	// ------------------------------------------------------------------ helpers

	private void ClearSearchResults()
	{
		SearchResultsList.ClearIfNonEmpty();
		SelectedResults = [];
		SearchStatusText = string.Empty;
		OnPropertyChanged( nameof( QuickResultsPlaceholder ) );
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

	private static string CurrentAccountKey()
	{
		OdooDefaults odoo = OdooDefaults.Instance;
		return $"{odoo.OdooUrl}|{odoo.OdooDb}|{odoo.OdooUser}|{HackDefaults.Instance.PwaPathAbsolute}";
	}
}
