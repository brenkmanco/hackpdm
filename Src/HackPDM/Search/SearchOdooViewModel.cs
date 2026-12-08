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
	private readonly IQuerySearch search;
	private readonly IPdmWorkflowService workflow;
	private readonly IEntryFileService files;
	private readonly Func<IReadOnlyList<string>, string?, Task> locate;
	private readonly Func<Func<Task>, Task<bool>>? runTracked;
	private bool _disposed;

	public SearchOdooViewModel(
		IQuerySearch search,
		IPdmWorkflowService workflow,
		IEntryFileService files,
		IDialogService dialogs,
		IOperationReporter reporter,
		Func<IReadOnlyList<string>, string?, Task> locate,
		Func<Func<Task>, Task<bool>>? runTracked = null ) : base( dialogs, reporter )
	{
		this.search = search;
		this.workflow = workflow;
		this.files = files;
		this.locate = locate;
		this.runTracked = runTracked;
		IsOperationLocked = workflow.OperationLock.IsLocked;
		workflow.OperationLock.StateChanged += OnOperationLockStateChanged;
	}

	private const string DefaultMaxResults = "100";
	private static readonly OperatorsRow[] SharedOperators =
	[
		.. Enum.GetValues<Operators>().Select( static op => new OperatorsRow { Operator = op } )
	];

	private OdooLookupCache? _loadedLookups;
	private string? _loadedAccountKey;
	private CancellationTokenSource? _searchCts;
	private CancellationTokenSource? _actionCts;

	public RangeObservableCollection<SearchRow> SearchResultsList { get; } = [];
	public RangeObservableCollection<SearchPropertiesRow> PropertiesActive { get; } = [];
	public IReadOnlyList<OperatorsRow> OperatorList => SharedOperators;
	public RangeObservableCollection<SearchPropertiesRow> PropertiesSearchable { get; } = [];

	[ObservableProperty] public partial string FileName { get; set; } = string.Empty;
	[ObservableProperty] public partial string MaxResults { get; set; } = DefaultMaxResults;
	[ObservableProperty] public partial OperatorsRow? SelectedComparer { get; set; }
	[ObservableProperty] public partial bool IsSearching { get; set; }
	[ObservableProperty] public partial string SearchStatusText { get; set; } = string.Empty;

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( IsNotOperationLocked ) )]
	[NotifyCanExecuteChangedFor( nameof( CheckoutCommand ) )]
	[NotifyCanExecuteChangedFor( nameof( UndoCheckoutCommand ) )]
	[NotifyCanExecuteChangedFor( nameof( CheckoutAndOpenCommand ) )]
	[NotifyCanExecuteChangedFor( nameof( OpenCommand ) )]
	public partial bool IsOperationLocked { get; private set; }

	public bool IsNotOperationLocked => !IsOperationLocked;

	private void OnOperationLockStateChanged()
	{
		if( !_disposed )
			UiDispatcher.RunOrPost( () =>
			{
				if( !_disposed )
					IsOperationLocked = workflow.OperationLock.IsLocked;
			} );
	}

	public void Dispose()
	{
		if( _disposed )
			return;
		_disposed = true;
		workflow.OperationLock.StateChanged -= OnOperationLockStateChanged;
		CancelPendingOperations();
		GC.SuppressFinalize( this );
	}

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( IsLocalOnlyEnabled ) )]
	public partial bool CheckedOutMe { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( IsLocalOnlyEnabled ) )]
	public partial bool DeletedRemotely { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor( nameof( AreRemoteFiltersEnabled ) )]
	public partial bool LocalOnly { get; set; }

	partial void OnLocalOnlyChanged( bool value )
	{
		if( !value )
			return;
		CheckedOutMe = false;
		DeletedRemotely = false;
		// The name comparer is left as chosen: the local scan matches by name itself (audit S4-01/S4-04).
	}

	public bool AreRemoteFiltersEnabled => !LocalOnly;
	public bool IsLocalOnlyEnabled => !CheckedOutMe && !DeletedRemotely;

	[ObservableProperty] public partial SearchPropertiesRow? SelectedProperty { get; set; }
	[ObservableProperty] public partial OperatorsRow? SelectedPropertyOperator { get; set; }
	[ObservableProperty] public partial string PropertyValue { get; set; } = string.Empty;

	public IReadOnlyList<SearchRow> SelectedResults { get; set; } = [];
	public IReadOnlyList<SearchPropertiesRow> SelectedActiveProperties { get; set; } = [];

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
				PropertiesSearchable.ReplaceAll( search.GetSearchableProperties() );
				SelectedProperty = null;
				PropertiesActive.ClearIfNonEmpty();
				SelectedActiveProperties = [];
				if( accountChanged || ReferenceEquals( currentLookups, OdooLookupCache.Empty ) )
					ClearSearchResults();
			} );
		}
		SelectedComparer ??= OperatorList.FirstOrDefault( o => o.Operator == Operators.ILike );
		SelectedPropertyOperator ??= OperatorList.FirstOrDefault( o => o.Operator == Operators.Equal );
	}

	public void ResetForSessionChange()
	{
		CancelPendingOperations();
		_loadedLookups = null;
		_loadedAccountKey = null;
		UiDispatcher.RunOrPost( () =>
		{
			ClearSearchResults();
			PropertiesActive.ClearIfNonEmpty();
			SelectedActiveProperties = [];
			PropertiesSearchable.ClearIfNonEmpty();
			SelectedProperty = null;
		} );
	}

	private void ClearSearchResults()
	{
		SearchResultsList.ClearIfNonEmpty();
		SelectedResults = [];
		SearchStatusText = string.Empty;
		OnPropertyChanged( nameof( QuickResultsPlaceholder ) );
	}

	public void CancelPendingOperations()
	{
		CtsHelper.CancelAndDispose( ref _searchCts );
		CtsHelper.CancelAndDispose( ref _actionCts );
	}

	private static string CurrentAccountKey()
	{
		OdooDefaults odoo = OdooDefaults.Instance;
		return $"{odoo.OdooUrl}|{odoo.OdooDb}|{odoo.OdooUser}|{HackDefaults.Instance.PwaPathAbsolute}";
	}

	[RelayCommand]
	private async Task SearchAsync()
	{
		if( !SearchRules.TryParseMaxResults( MaxResults, out int maxResults ) )
		{
			await Dialogs.ShowMessageAsync( "Max Results must be a positive whole number.", "Invalid Limit", MessageBoxButtons.OK, MessageBoxIcon.Warning );
			return;
		}

		CancellationTokenSource localCts = CtsHelper.Replace( ref _searchCts );
		CancellationToken token = localCts.Token;
		IsSearching = true;
		SearchStatusText = "Searching…";
		try
		{
			EntrySearchQuery query = SearchRules.BuildQuery(
				FileName,
				SelectedComparer?.OpRepr,
				CheckedOutMe,
				DeletedRemotely,
				LocalOnly,
				maxResults,
				PropertiesActive );

			Result<List<SearchRow>> result = await search.SearchWithStatusAsync( query, token );
			if( token.IsCancellationRequested || !ReferenceEquals( Volatile.Read( ref _searchCts ), localCts ) )
				return;

			bool hasRows = result.Ok && result.Value is { } rows;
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
			HackLogger.Error( "Search", $"Search failed: {ex.Message}", ex );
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

	public event Action<int>? SearchCompleted;

	public string QuickResultsPlaceholder => SearchResultsList.Count == 0
		? "Jump to result…"
		: $"Jump to result ({SearchResultsList.Count})…";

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
		SelectedComparer = OperatorList.FirstOrDefault( o => o.Operator == Operators.ILike );
		SelectedPropertyOperator = OperatorList.FirstOrDefault( o => o.Operator == Operators.Equal );
	}

	[RelayCommand]
	private async Task AddPropertyAsync()
	{
		try
		{
			string? propType = SelectedProperty is { } selectedProp
				&& OdooDefaults.Instance.IdToProp.TryGetValue( selectedProp.ID, out HpProperty? hpProp )
				? hpProp.prop_type
				: null;

			(bool isValid, string? errorMessage) = SearchRules.ValidatePropertyFilter(
				SelectedProperty,
				SelectedPropertyOperator,
				PropertyValue,
				propType );

			if( !isValid )
			{
				await Dialogs.ShowMessageAsync(
					errorMessage ?? "Select both a Property and a Comparer before adding a filter.",
					SelectedProperty is null || SelectedPropertyOperator is null ? "Missing Filter Field" : "Invalid Filter Value",
					MessageBoxButtons.OK,
					SelectedProperty is null || SelectedPropertyOperator is null ? MessageBoxIcon.Information : MessageBoxIcon.Warning );
				return;
			}

			SearchPropertiesRow property = SelectedProperty!;
			OperatorsRow op = SelectedPropertyOperator!;
			PropertiesActive.Add( new SearchPropertiesRow
			{
				ID = property.ID,
				Comparer = op.Operator,
				Value = PropertyValue,
				Name = property.Name,
				Text = property.Text,
				IsTextOrDate = property.IsTextOrDate,
			} );
			PropertyValue = string.Empty;
		}
		catch( Exception ex )
		{
			HackLogger.Warn( "Search", $"Adding property filter failed: {ex.Message}", ex );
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

	private bool CanRunPdmAction() => !IsOperationLocked;

	[RelayCommand( CanExecute = nameof( CanRunPdmAction ) )] private Task CheckoutAsync() => SetCheckoutAsync( checkout: true );
	[RelayCommand( CanExecute = nameof( CanRunPdmAction ) )] private Task UndoCheckoutAsync() => SetCheckoutAsync( checkout: false );

	[RelayCommand( CanExecute = nameof( CanRunPdmAction ) )]
	private async Task CheckoutAndOpenAsync()
	{
		(SearchRow[]? selected, int[]? ids) = await PrepareSelectionAsync( "Checkout", requireRemoteIds: true, localOnlyMessage: "Can't checkout local only entries" );
		if( selected is null || ids is null )
			return;
		await RunWithOperationLockAsync( "Checkout", async token =>
		{
			(bool ok, string? checkoutError, string checkoutTitle, MessageBoxIcon checkoutIcon) = await ExecuteCheckoutCoreAsync( ids, checkout: true, token );
			return ok ? await ExecuteOpenCoreAsync( selected, token ) : (checkoutError, checkoutTitle, checkoutIcon);
		} );
	}

	private async Task<bool> SetCheckoutAsync( bool checkout )
	{
		string opName = checkout ? "Checkout" : "Undo Checkout";
		(SearchRow[]? selected, int[]? ids) = await PrepareSelectionAsync(
			opName,
			requireRemoteIds: true,
			localOnlyMessage: checkout ? "Can't checkout local only entries" : "Can't uncheckout local only entries" );
		if( selected is null || ids is null )
			return false;
		bool ok = false;
		await RunWithOperationLockAsync( opName, async token =>
		{
			(ok, string? errorMessage, string errorTitle, MessageBoxIcon errorIcon) = await ExecuteCheckoutCoreAsync( ids, checkout, token );
			return (errorMessage, errorTitle, errorIcon);
		} );
		return ok;
	}

	[RelayCommand( CanExecute = nameof( CanRunPdmAction ) )]
	private async Task OpenAsync()
	{
		if( !await EnsureOperationNotLockedAsync( "Open" ) )
			return;
		SearchRow[] selected = [ .. SelectedResults ];
		if( selected.Length == 0 )
			return;

		CancellationToken token = CtsHelper.Replace( ref _actionCts ).Token;
		(string? errorMessage, string errorTitle, MessageBoxIcon errorIcon) = await ExecuteOpenCoreAsync( selected, token );
		if( errorMessage is not null )
			await ShowSafelyAsync( errorMessage, errorTitle, errorIcon );
	}

	private async Task<bool> EnsureOperationNotLockedAsync( string opName )
	{
		if( !workflow.OperationLock.IsLocked || workflow.OperationLock.IsHeldByCurrentFlow )
			return true;
		await ShowSafelyAsync( workflow.OperationLock.FormatBusyMessage( opName ), "Operation In Progress", MessageBoxIcon.Information );
		return false;
	}

	private async Task<(SearchRow[]? Selected, int[]? Ids)> PrepareSelectionAsync( string opName, bool requireRemoteIds, string? localOnlyMessage )
	{
		if( !await EnsureOperationNotLockedAsync( opName ) )
			return (null, null);
		SearchRow[] selected = [ .. SelectedResults ];
		if( selected.Length == 0 )
		{
			await ShowSafelyAsync( "Select at least one search result first." );
			return (null, null);
		}
		if( !requireRemoteIds )
			return (selected, null);
		int[] ids = RemoteIds( selected.Select( static r => r.Id ) );
		if( ids.Length == 0 )
		{
			await ShowSafelyAsync( localOnlyMessage! );
			return (null, null);
		}
		return (selected, ids);
	}

	private async Task RunWithOperationLockAsync( string opName, Func<CancellationToken, Task<(string? ErrorMessage, string ErrorTitle, MessageBoxIcon ErrorIcon)>> action )
	{
		string? errorMessage;
		string errorTitle;
		MessageBoxIcon errorIcon;
		using( IDisposable? lease = workflow.OperationLock.TryAcquire( opName ) )
		{
			if( lease is null )
			{
				errorMessage = workflow.OperationLock.FormatBusyMessage( opName );
				errorTitle = "Operation In Progress";
				errorIcon = MessageBoxIcon.Information;
			}
			else
			{
				CancellationToken token = CtsHelper.Replace( ref _actionCts ).Token;
				(errorMessage, errorTitle, errorIcon) = await action( token );
			}
		}
		if( errorMessage is not null )
			await ShowSafelyAsync( errorMessage, errorTitle, errorIcon );
	}

	private async Task<(bool Ok, string? ErrorMessage, string ErrorTitle, MessageBoxIcon ErrorIcon)> ExecuteCheckoutCoreAsync(
		int[] ids,
		bool checkout,
		CancellationToken token )
	{
		string opName = checkout ? "Checkout" : "Undo Checkout";
		try
		{
			token.ThrowIfCancellationRequested();
			async Task RunCoreAsync()
			{
				Reporter.ShowWindow();
				if( checkout )
					await workflow.CheckoutLatestAsync( ids, token );
				else
					await workflow.UnCheckoutAsync( ids, token );
			}

			bool ok = runTracked is not null
				? await runTracked( RunCoreAsync ).WaitAsync( token )
				: await RunWithoutTrackingAsync( RunCoreAsync, token );
			return (ok, null, "Error", MessageBoxIcon.Error);
		}
		catch( PdmOperationInProgressException ex )
		{
			HackLogger.Info( "Search", ex.Message );
			Reporter.Log( StatusMessage.INFO, ex.Message );
			return (false, ex.Message, "Operation In Progress", MessageBoxIcon.Information);
		}
		catch( OperationCanceledException )
		{
			if( !token.IsCancellationRequested )
			{
				HackLogger.Info( "Search", $"{opName} operation cancelled." );
				Reporter.Log( StatusMessage.INFO, $"{opName}: cancelled." );
			}
			return (false, null, "Error", MessageBoxIcon.Error);
		}
		catch( Exception ex )
		{
			HackLogger.Error( "Search", $"{opName} operation failed: {ex.Message}", ex );
			Reporter.Log( StatusMessage.ERROR, $"{opName} operation failed: {ex.Message}" );
			return (false, $"Operation failed: {ex.Message}", "Error", MessageBoxIcon.Error);
		}
	}

	private static async Task<bool> RunWithoutTrackingAsync( Func<Task> operation, CancellationToken token )
	{
		await operation().WaitAsync( token );
		return true;
	}

	private async Task<(string? ErrorMessage, string ErrorTitle, MessageBoxIcon ErrorIcon)> ExecuteOpenCoreAsync(
		IReadOnlyList<SearchRow> selected,
		CancellationToken token )
	{
		try
		{
			await Task.Run( async () =>
			{
				foreach( SearchRow row in selected )
				{
					token.ThrowIfCancellationRequested();
					if( row.Id is int id and not 0 )
						await files.OpenLatestRemoteAsync( id, token );
					else if( row.Directory is { Length: > 0 } directory )
					{
						if( row.Name is { Length: > 0 } name )
							files.OpenFile( Path.Combine( directory, name ) );
						else
							files.OpenFolder( directory );
					}
				}
			}, token );
			return (null, "Open Failed", MessageBoxIcon.Error);
		}
		catch( PdmOperationInProgressException ex )
		{
			return (ex.Message, "Operation In Progress", MessageBoxIcon.Information);
		}
		catch( OperationCanceledException )
		{
			return (null, "Open Failed", MessageBoxIcon.Error);
		}
		catch( Exception ex )
		{
			HackLogger.Error( "Search", $"Opening selected files failed: {ex.Message}", ex );
			return ($"Could not open file(s): {ex.Message}", "Open Failed", MessageBoxIcon.Error);
		}
	}

	[RelayCommand]
	private async Task LocateAsync( SearchRow? row )
	{
		if( row is null )
			return;
		try
		{
			await locate( search.TreeSegmentsBelowRoot( row ), row.Name );
		}
		catch( OperationCanceledException )
		{
		}
		catch( Exception ex )
		{
			HackLogger.Error( "Search", $"Locating '{row.Name}' failed: {ex.Message}", ex );
		}
	}
}
