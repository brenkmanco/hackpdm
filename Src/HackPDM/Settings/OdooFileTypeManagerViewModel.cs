using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using HackPDM.Common;
using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Services;

using Microsoft.UI.Xaml.Data;

namespace HackPDM.Settings;

/// <summary>View model for <see cref="OdooFileTypeManagerView"/>: registered file types, ignore filters, debounced search, and cancellable refresh.</summary>
[Bindable]
public sealed partial class OdooFileTypeManagerViewModel : ObservableObject, IDisposable
{
	private const int FilterDebounceMs = 180;

	private readonly LoginSession? _session;
	private readonly IPdmOperationLock? _operationLock;
	private bool _attached;
	private List<FileTypeRow> _allTypes = [];
	private List<FileTypeEntryFilterRow> _allFilters = [];
	private CancellationTokenSource? _refreshCts;
	private CancellationTokenSource? _cacheLoadCts;
	private CancellationTokenSource? _filterDebounceCts;

	public OdooFileTypeManagerViewModel( LoginSession? session = null, IPdmOperationLock? operationLock = null )
	{
		_session = session;
		_operationLock = operationLock;
		IsOperationLocked = _operationLock?.IsLocked ?? false;
	}

	public RangeObservableCollection<FileTypeRow> FilteredTypes { get; } = [];
	public RangeObservableCollection<FileTypeEntryFilterRow> FilteredEntryFilters { get; } = [];

	[ObservableProperty] public partial string FilterQuery { get; set; } = string.Empty;
	[ObservableProperty] public partial string PolicySummaryText { get; set; } = string.Empty;
	[ObservableProperty] public partial string TypesTabHeader { get; set; } = "Registered Types";
	[ObservableProperty] public partial string FiltersTabHeader { get; set; } = "Ignore Filters";
	[ObservableProperty] public partial string CountSummaryText { get; set; } = string.Empty;

	[ObservableProperty]
	[NotifyCanExecuteChangedFor( nameof( RefreshCommand ) )]
	public partial bool IsRefreshing { get; set; }

	[ObservableProperty]
	[NotifyCanExecuteChangedFor( nameof( RefreshCommand ) )]
	public partial bool IsOperationLocked { get; private set; }

	private bool CanRefresh() => !IsRefreshing && !IsOperationLocked;

	public void Attach()
	{
		if( _attached )
			return;
		if( _operationLock is not null )
			_operationLock.StateChanged += OnOperationLockStateChanged;
		_attached = true;
		IsOperationLocked = _operationLock?.IsLocked ?? false;
	}

	public void Detach()
	{
		if( !_attached )
			return;
		if( _operationLock is not null )
			_operationLock.StateChanged -= OnOperationLockStateChanged;
		_attached = false;
	}

	private void OnOperationLockStateChanged()
	{
		if( _attached )
			UiDispatcher.RunOrPost( () =>
			{
				if( _attached )
					IsOperationLocked = _operationLock?.IsLocked ?? false;
			} );
	}

	partial void OnFilterQueryChanged( string value )
	{
		CancellationToken token = CtsHelper.Replace( ref _filterDebounceCts ).Token;
		_ = DebounceApplyFilterAsync( value, token );
	}

	public async Task LoadFromCacheAsync()
	{
		CtsHelper.CancelAndDispose( ref _filterDebounceCts );
		CancellationTokenSource opCts = CtsHelper.Replace( ref _cacheLoadCts );
		CancellationToken token = opCts.Token;

		OdooLookupCache cache = OdooDefaults.Instance.Lookups;
		string rawQuery = FilterQuery;
		try
		{
			var built = await Task.Run( () =>
			{
				var (allTypes, allFilters, policySummary) = OdooFileTypeLogic.BuildRows( cache );
				var (filteredTypes, filteredFilters) = OdooFileTypeLogic.FilterRows( allTypes, allFilters, rawQuery );
				return (allTypes, allFilters, policySummary, filteredTypes, filteredFilters);
			}, token );
			if( token.IsCancellationRequested || !ReferenceEquals( Volatile.Read( ref _cacheLoadCts ), opCts ) )
				return;

			_allTypes = built.allTypes;
			_allFilters = built.allFilters;
			PolicySummaryText = built.policySummary;
			ApplyFilteredResults( built.filteredTypes, built.filteredFilters );
		}
		catch( OperationCanceledException ) when( token.IsCancellationRequested )
		{
		}
		catch( Exception ex )
		{
			HackLogger.Warn( "FileTypes", $"Loading cached file types failed: {ex.Message}", ex );
			PolicySummaryText = $"Could not read cached server rules: {ex.Message}";
		}
	}

	[RelayCommand( CanExecute = nameof( CanRefresh ) )]
	private async Task RefreshAsync()
	{
		if( IsRefreshing )
			return;
		if( _operationLock is { IsLocked: true } opLock && !opLock.IsHeldByCurrentFlow )
		{
			PolicySummaryText = opLock.FormatBusyMessage( "Refresh File Types" );
			return;
		}
		if( OdooDefaults.Instance is not OdooDefaults concrete || concrete.OdooId == 0 )
		{
			await LoadFromCacheAsync();
			return;
		}

		OdooSessionEpoch epoch = OdooFileTypeLogic.CaptureEpoch( concrete, _session );
		CancellationToken token = CtsHelper.Replace( ref _refreshCts ).Token;
		bool shouldReloadCache = false;
		IsRefreshing = true;
		try
		{
			using( IDisposable? lease = _operationLock?.TryAcquire( "Refresh File Types" ) )
			{
				if( _operationLock is not null && lease is null )
				{
					PolicySummaryText = _operationLock.FormatBusyMessage( "Refresh File Types" );
					return;
				}

				OdooLookupCache loaded = await Task.Run( () => OdooLookupCache.LoadAsync( token ), token );
				if( token.IsCancellationRequested )
					return;

				if( !OdooFileTypeLogic.IsCompleteLookupCache( loaded ) )
				{
					HackLogger.Warn( "FileTypes", "Discarded partial Odoo lookup cache returned during refresh." );
					PolicySummaryText = "Could not refresh server rules: server returned incomplete lookup data.";
					return;
				}

				if( !OdooFileTypeLogic.IsStillValid( epoch, OdooDefaults.Instance, _session ) )
				{
					HackLogger.Warn( "FileTypes", "Discarded stale Odoo lookup refresh because the session or account changed." );
					shouldReloadCache = true;
				}
				else
				{
					concrete.Lookups = loaded;
					shouldReloadCache = true;
				}
			}

			if( shouldReloadCache )
				await LoadFromCacheAsync();
		}
		catch( OperationCanceledException ) when( token.IsCancellationRequested )
		{
		}
		catch( Exception ex )
		{
			HackLogger.Warn( "FileTypes", $"Refreshing file types failed: {ex.Message}", ex );
			PolicySummaryText = $"Could not refresh server rules: {ex.Message}";
		}
		finally
		{
			IsRefreshing = false;
		}
	}

	public void CancelPendingOperations()
	{
		CtsHelper.CancelAndDispose( ref _refreshCts );
		CtsHelper.CancelAndDispose( ref _cacheLoadCts );
		CtsHelper.CancelAndDispose( ref _filterDebounceCts );
	}

	public void Dispose()
	{
		Detach();
		CancelPendingOperations();
	}

	private async Task DebounceApplyFilterAsync( string rawQuery, CancellationToken token )
	{
		try
		{
			await Task.Delay( FilterDebounceMs, token );
			List<FileTypeRow> sourceTypes = _allTypes;
			List<FileTypeEntryFilterRow> sourceFilters = _allFilters;
			var (types, filters) = await Task.Run( () => FilterRows( sourceTypes, sourceFilters, rawQuery ), token );
			if( token.IsCancellationRequested )
				return;
			ApplyFilteredResults( types, filters );
		}
		catch( OperationCanceledException ) when( token.IsCancellationRequested )
		{
		}
	}

	private void ApplyFilteredResults( List<FileTypeRow> types, List<FileTypeEntryFilterRow> filters )
	{
		FilteredTypes.ReplaceAll( types );
		FilteredEntryFilters.ReplaceAll( filters );
		TypesTabHeader = $"Registered Types ({types.Count})";
		FiltersTabHeader = $"Ignore Filters ({filters.Count})";
		CountSummaryText = $"{types.Count} of {_allTypes.Count} file type(s) · {filters.Count} of {_allFilters.Count} ignore filter(s)";
	}

	private static (List<FileTypeRow> Types, List<FileTypeEntryFilterRow> Filters) FilterRows(
		List<FileTypeRow> allTypes,
		List<FileTypeEntryFilterRow> allFilters,
		string rawQuery )
		=> OdooFileTypeLogic.FilterRows( allTypes, allFilters, rawQuery );
}
