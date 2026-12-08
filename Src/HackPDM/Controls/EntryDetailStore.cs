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

	public RangeObservableCollection<HistoryRow> History { get; } = [];
	public RangeObservableCollection<ParentRow> Parents { get; } = [];
	public RangeObservableCollection<ChildrenRow> Children { get; } = [];
	public RangeObservableCollection<PropertiesRow> Properties { get; } = [];
	public RangeObservableCollection<VersionRow> Versions { get; } = [];

	public void Clear()
	{
		History.ClearIfNonEmpty();
		Parents.ClearIfNonEmpty();
		Children.ClearIfNonEmpty();
		Properties.ClearIfNonEmpty();
		Versions.ClearIfNonEmpty();
	}

	public Task LoadTabAsync(
		string? tabName,
		EntryRow entry,
		CancellationToken token,
		Func<bool>? canApply = null )
		=> tabName switch
		{
			PdmConstants.HistoryTab => LoadAsync( History, _details.GetHistoryAsync( entry, token ), token, canApply ),
			PdmConstants.ParentTab => LoadAsync( Parents, _details.GetParentsAsync( entry, token ), token, canApply ),
			PdmConstants.ChildTab => LoadAsync( Children, _details.GetChildrenAsync( entry, token ), token, canApply ),
			PdmConstants.PropertiesTab => LoadAsync( Properties, _details.GetPropertiesAsync( entry, token ), token, canApply ),
			PdmConstants.InfoTab => LoadAsync( Versions, _details.GetVersionInfoAsync( entry, token ), token, canApply ),
			_ => Task.CompletedTask,
		};

	private static async Task LoadAsync<TRow>(
		RangeObservableCollection<TRow> target,
		Task<List<TRow>> fetch,
		CancellationToken token,
		Func<bool>? canApply )
	{
		List<TRow> rows = await fetch;
		if( !token.IsCancellationRequested && ( canApply?.Invoke() ?? true ) )
			target.ReplaceAll( rows );
	}
}

/// <summary>Declarative column definition for read-only <see cref="TableView"/> template tables.</summary>
internal readonly record struct TableColumnSpec(
	string Header,
	string TemplateKey,
	double Width = 0,
	double MinWidth = 0,
	string? SortMemberPath = null,
	bool CanSort = true );

/// <summary>Populates <see cref="TableView"/> template columns from compact <see cref="TableColumnSpec"/> tables.</summary>
internal static class TableColumns
{
	public static void Populate(
		TableView table,
		ResourceDictionary? localResources,
		params ReadOnlySpan<TableColumnSpec> specs )
	{
		table.Columns.Clear();
		foreach( TableColumnSpec spec in specs )
		{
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
			table.Columns.Add( column );
		}
	}

	private static DataTemplate ResolveTemplate( ResourceDictionary? localResources, string key )
	{
		if( localResources is not null
			&& localResources.TryGetValue( key, out object? local )
			&& local is DataTemplate localTemplate )
		{
			return localTemplate;
		}
		if( Application.Current.Resources.TryGetValue( key, out object? app ) && app is DataTemplate appTemplate )
			return appTemplate;
		throw new KeyNotFoundException( $"DataTemplate resource '{key}' was not found." );
	}
}
