using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;
using HackPDM.Core.Pdm;
using HackPDM.Core.Queries;
using HackPDM.Core.Services;
using HackPDM.Infrastructure;

namespace HackPDM.FileManager;

/// <summary>
/// Manages History, Where Used (Parents), Dependents (Children), Properties, and Version Info tabs
/// with safe clearing guards so clearing details does not race preview loading (<c>S3-03</c>).
/// </summary>
internal sealed class DetailTabController : IDisposable
{
	private readonly Dictionary<string, Func<EntryRow, CancellationToken, Task>> _detailTabs;
	private readonly CancellationTokenSource _pageCancellation;
	private readonly Func<bool> _isDisposed;
	private readonly Func<string?> _getSelectedTab;
	private readonly Action<bool> _setIsDetailsLoading;
	private readonly Action _clearSelectedHistory;

	private CancellationTokenSource? _detailsCancellation;

	public DetailTabController(
		IQueryEntryDetails details,
		CancellationTokenSource pageCancellation,
		RangeObservableCollection<HistoryRow> histories,
		RangeObservableCollection<ParentRow> parents,
		RangeObservableCollection<ChildrenRow> children,
		RangeObservableCollection<PropertiesRow> properties,
		RangeObservableCollection<VersionRow> versions,
		Func<bool> isDisposed,
		Func<string?> getSelectedTab,
		Action<bool> setIsDetailsLoading,
		Action clearSelectedHistory )
	{
		_pageCancellation = pageCancellation;
		_isDisposed = isDisposed;
		_getSelectedTab = getSelectedTab;
		_setIsDetailsLoading = setIsDetailsLoading;
		_clearSelectedHistory = clearSelectedHistory;
		Histories = histories;
		Parents = parents;
		Children = children;
		Properties = properties;
		Versions = versions;

		_detailTabs = new()
		{
			[ PdmConstants.HistoryTab ] = DetailTab( details.GetHistoryAsync, histories ),
			[ PdmConstants.ParentTab ] = DetailTab( details.GetParentsAsync, parents ),
			[ PdmConstants.ChildTab ] = DetailTab( details.GetChildrenAsync, children ),
			[ PdmConstants.PropertiesTab ] = DetailTab( details.GetPropertiesAsync, properties ),
			[ PdmConstants.InfoTab ] = DetailTab( details.GetVersionInfoAsync, versions ),
		};
	}

	public RangeObservableCollection<HistoryRow> Histories { get; }
	public RangeObservableCollection<ParentRow> Parents { get; }
	public RangeObservableCollection<ChildrenRow> Children { get; }
	public RangeObservableCollection<PropertiesRow> Properties { get; }
	public RangeObservableCollection<VersionRow> Versions { get; }

	public bool IsClearingDetails { get; private set; }

	public void ClearDetails()
	{
		IsClearingDetails = true;
		try
		{
			_clearSelectedHistory();
			Histories.ClearIfNonEmpty();
			Parents.ClearIfNonEmpty();
			Children.ClearIfNonEmpty();
			Properties.ClearIfNonEmpty();
			Versions.ClearIfNonEmpty();
		}
		finally
		{
			IsClearingDetails = false;
		}
	}

	public Task LoadForSelectionAsync( EntryRow? entry )
		=> LoadDetailsAsync( entry, clearFirst: false, "Loading details" );

	public Task LoadSelectedDetailTabAsync( EntryRow? entry )
		=> LoadDetailsAsync( entry, clearFirst: true, "Switching detail tab" );

	private async Task LoadDetailsAsync( EntryRow? entry, bool clearFirst, string actionLabel )
	{
		if( _isDisposed() )
			return;

		// S3-03: clear existing detail collections before replacing CTS so collection Reset doesn't race.
		if( clearFirst )
			ClearDetails();

		CancellationTokenSource nextDetails = CtsHelper.Replace( ref _detailsCancellation );
		CancellationTokenSource? linkedDetails = CtsHelper.TryLink( nextDetails.Token, _pageCancellation );
		if( linkedDetails is null )
			return;
		using CancellationTokenSource detailsGuard = linkedDetails;
		CancellationToken token = linkedDetails.Token;

		if( entry is null )
		{
			_setIsDetailsLoading( false );
			return;
		}

		_setIsDetailsLoading( true );
		try
		{
			if( _getSelectedTab() is { } tab && _detailTabs.TryGetValue( tab, out Func<EntryRow, CancellationToken, Task>? fill ) )
				await fill( entry, token );
		}
		catch( OperationCanceledException ) { }
		catch( ObjectDisposedException ) { }
		catch( Exception ex )
		{
			HackLogger.Warn( "FileManager", $"{actionLabel} ({_getSelectedTab()}) for '{entry.Name}' failed: {ex.Message}", ex );
		}
		finally
		{
			if( !token.IsCancellationRequested && !_isDisposed() )
				_setIsDetailsLoading( false );
		}
	}

	private static Func<EntryRow, CancellationToken, Task> DetailTab<TRow>(
		Func<EntryRow, CancellationToken, Task<List<TRow>>> load,
		RangeObservableCollection<TRow> target )
		=> async ( entry, ct ) =>
		{
			List<TRow> rows = await load( entry, ct );
			ct.ThrowIfCancellationRequested();
			target.ReplaceAll( rows );
		};

	public void Dispose()
	{
		CtsHelper.CancelAndDispose( ref _detailsCancellation );
	}
}
