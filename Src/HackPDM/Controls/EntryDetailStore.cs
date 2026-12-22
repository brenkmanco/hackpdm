using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Pdm;
using HackPDM.Core.Queries;
using HackPDM.Core.Services;
using HackPDM.Infrastructure;

using Microsoft.UI.Xaml;

using WinUI.TableView;

namespace HackPDM.Controls;

/// <summary>
/// Shared observable backing store and loader for the five entry detail tables
/// (History, Where Used, Dependents, Properties, Info).
/// </summary>
public sealed class EntryDetailStore( IQueryEntryDetails details )
{
	public static readonly string[] TabNames =
	[
		PdmConstants.HistoryTab,
		PdmConstants.ParentTab,
		PdmConstants.ChildTab,
		PdmConstants.PropertiesTab,
		PdmConstants.InfoTab,
	];

	private readonly IQueryEntryDetails _details = details;
	private readonly HashSet<string> _loadedTabs = new( StringComparer.Ordinal );
	private (int? Id, int? LatestId, string? FullName)? _loadedEntryKey;

	public RangeObservableCollection<HistoryRow> History { get; } = [];
	public RangeObservableCollection<ParentRow> Parents { get; } = [];
	public RangeObservableCollection<ChildrenRow> Children { get; } = [];
	public RangeObservableCollection<PropertiesRow> Properties { get; } = [];
	public RangeObservableCollection<VersionRow> Versions { get; } = [];

	public bool IsTabLoaded( string? tabName, EntryRow entry )
		=> tabName is not null && _loadedEntryKey == (entry.Id, entry.LatestId, entry.FullName) && _loadedTabs.Contains( tabName );

	public void Clear()
	{
		_loadedEntryKey = null;
		_loadedTabs.Clear();
		History.ClearIfNonEmpty();
		Parents.ClearIfNonEmpty();
		Children.ClearIfNonEmpty();
		Properties.ClearIfNonEmpty();
		Versions.ClearIfNonEmpty();
	}

	public Task LoadTabAsync( string? tabName, EntryRow entry, CancellationToken token, Func<bool>? canApply = null )
	{
		if( IsTabLoaded( tabName, entry ) )
			return Task.CompletedTask;
		var key = (entry.Id, entry.LatestId, entry.FullName);
		return tabName switch {
			PdmConstants.HistoryTab => LoadAsync( tabName, key, History, _details.GetHistoryAsync( entry, token ), token, canApply ),
			PdmConstants.ParentTab => LoadAsync( tabName, key, Parents, _details.GetParentsAsync( entry, token ), token, canApply ),
			PdmConstants.ChildTab => LoadAsync( tabName, key, Children, _details.GetChildrenAsync( entry, token ), token, canApply ),
			PdmConstants.PropertiesTab => LoadAsync( tabName, key, Properties, _details.GetPropertiesAsync( entry, token ), token, canApply ),
			PdmConstants.InfoTab => LoadAsync( tabName, key, Versions, _details.GetVersionInfoAsync( entry, token ), token, canApply ),
			_ => Task.CompletedTask,
		};
	}

	private async Task LoadAsync<TRow>(
		string tabName, (int? Id, int? LatestId, string? FullName) key,
		RangeObservableCollection<TRow> target, Task<List<TRow>> fetch, CancellationToken token, Func<bool>? canApply )
	{
		List<TRow> rows = await fetch;
		if( token.IsCancellationRequested || canApply?.Invoke() == false )
			return;
		target.ReplaceAll( rows );
		if( _loadedEntryKey != key ) {
			_loadedEntryKey = key;
			_loadedTabs.Clear();
		}
		_loadedTabs.Add( tabName );
	}
}

/// <summary>Declarative column definition for read-only <see cref="TableView"/> template tables.</summary>
internal readonly record struct TableColumnSpec(
	string Header,
	string TemplateKey,
	double Width = 0,
	double MinWidth = 0,
	string? SortMemberPath = null,
	bool CanSort = true,
	string? HeaderStyleKey = null );

/// <summary>Populates <see cref="TableView"/> template columns from compact <see cref="TableColumnSpec"/> tables.</summary>
internal static class TableColumns
{
	public static void Populate(
		TableView table,
		ResourceDictionary? localResources,
		params ReadOnlySpan<TableColumnSpec> specs )
	{
		table.Columns.Clear();
		foreach( TableColumnSpec spec in specs ) {
			TableViewTemplateColumn column = new()
			{
				Header = spec.Header,
				Width = spec.Width > 0 ? new GridLength( spec.Width ) : new GridLength( 1, GridUnitType.Star ),
				CellTemplate = ResolveTemplate( localResources, spec.TemplateKey ),
				CanSort = spec.CanSort,
			};
			if( spec.MinWidth > 0 )
				column.MinWidth = spec.MinWidth;
			if( spec.SortMemberPath is not null )
				column.SortMemberPath = spec.SortMemberPath;
			if( spec.HeaderStyleKey is { Length: > 0 } styleKey
				&& TryResolveResource<Style>( localResources, styleKey ) is { } headerStyle ) {
				column.HeaderStyle = headerStyle;
			}
			table.Columns.Add( column );
		}
	}

	private static DataTemplate ResolveTemplate( ResourceDictionary? localResources, string key )
	{
		return TryResolveResource<DataTemplate>( localResources, key )
			?? throw new KeyNotFoundException( $"DataTemplate resource '{key}' was not found." );
	}

	private static T? TryResolveResource<T>( ResourceDictionary? localResources, string key ) where T : class
	{
		if( localResources is not null
			&& localResources.TryGetValue( key, out object? local )
			&& local is T localValue ) {
			return localValue;
		}
		return Application.Current.Resources.TryGetValue( key, out object? app ) && app is T appValue
			? appValue
			: null;
	}
}