using System;
using System.Collections.Generic;
using System.Windows.Input;

using HackPDM.Common;
using HackPDM.Core.Configuration;
using HackPDM.Core.Services;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

using WinUI.TableView;

using TableView = WinUI.TableView.TableView;

namespace HackPDM.FileManager;

/// <summary>
/// Manages entry table column sizing, ordering, persistence, and lazy Group-By flyout creation.
/// </summary>
internal sealed class EntryListColumnManager( Func<bool> isLeft, Action scheduleSave )
{
	private readonly List<(TableViewColumn Column, long Token)> _columnWidthCallbacks = [];
	private TableView? _table;
	private MenuFlyoutSubItem? _entryGroupBy;
	private MenuFlyout? _toolbarGroupBy;
	private ICommand? _groupByCommand;
	private bool _applyingColumns;
	private bool _columnTrackingAttached;
	private bool _flyoutsPopulated;
	private bool _flyoutHooksAttached;

	public void Attach( TableView table, MenuFlyoutSubItem entryGroupBy, MenuFlyout toolbarGroupBy, ICommand groupByCommand )
	{
		_table = table;
		_entryGroupBy = entryGroupBy;
		_toolbarGroupBy = toolbarGroupBy;
		_groupByCommand = groupByCommand;

		ApplyColumnSettings();
		AttachLazyFlyouts( table );
	}

	public void ApplyColumnSettings()
	{
		if( _table is not { } table )
			return;

		OdooEntryColumns info = UIStorage.ColumnsInfo;
		double fontSize = Math.Clamp( info.FontSize, 10, 14 );
		double rowHeight = Math.Clamp( info.RowHeight, 24, 48 );
		RowSizing.SetBaseFontSize( table, fontSize );
		RowSizing.SetBaseHeight( table, rowHeight );
		table.RowDetailsVisibilityMode = info.GroupCollapsed
			? TableViewRowDetailsVisibilityMode.VisibleWhenSelected
			: TableViewRowDetailsVisibilityMode.Collapsed;
#if WINDOWS
		table.DefaultGroupState = info.GroupCollapsed
			? TableViewGroupState.Collapsed
			: TableViewGroupState.Expanded;
#endif

		_applyingColumns = true;
		try
		{
			Dictionary<string, OdooEntryColumnID?> defaults = new OdooEntryColumns().Columns;
			foreach( TableViewColumn column in table.Columns )
			{
				if( column.SortMemberPath is not { } property )
					continue;

				ResolvedColumnSpec spec = EntryColumnLayoutPolicy.ResolveColumn(
					property,
					UIStorage.Columns.GetValueOrDefault( property ),
					defaults.GetValueOrDefault( property ) );

				column.Header = spec.Header;
				if( spec.DisplayIndex >= 0 )
					column.Order = spec.DisplayIndex;
				if( spec.AutoSize )
				{
					column.MinWidth = spec.MinWidth;
					column.Width = new GridLength( 1, GridUnitType.Star );
				}
				else
				{
					RowSizing.SetColumnWidth( column, spec.Width );
				}

				long token = column.RegisterPropertyChangedCallback( TableViewColumn.WidthProperty, OnEntryColumnWidthChanged );
				_columnWidthCallbacks.Add( ( column, token ) );
			}

			if( !_columnTrackingAttached )
			{
				table.ColumnReordered += OnEntryColumnsReordered;
				_columnTrackingAttached = true;
			}
		}
		finally
		{
			_applyingColumns = false;
		}
	}

	public void EnsureGroupByFlyoutsPopulated()
	{
		if( _flyoutsPopulated || _entryGroupBy is null || _toolbarGroupBy is null || _groupByCommand is null )
			return;
		_flyoutsPopulated = true;
		foreach( string field in EntryRowKeys.Names )
		{
			_entryGroupBy.Items.Add( new MenuFlyoutItem { Text = field, Command = _groupByCommand, CommandParameter = field } );
			_toolbarGroupBy.Items.Add( new MenuFlyoutItem { Text = field, Command = _groupByCommand, CommandParameter = field } );
		}
	}

	public void SaveColumnSettings()
	{
		if( _applyingColumns || _table is not { } table )
			return;

		Dictionary<string, OdooEntryColumnID?> map = UIStorage.Columns;
		for( int i = 0; i < table.Columns.Count; i++ )
		{
			TableViewColumn column = table.Columns[ i ];
			if( column.SortMemberPath is not { Length: > 0 } property )
				continue;

			EntryColumnLayoutPolicy.SaveColumnState(
				map,
				property,
				column.Header?.ToString(),
				i,
				column.Order,
				column.Width.IsStar,
				column.Width.IsAbsolute,
				column.Width.Value,
				column.ActualWidth,
				column.MinWidth,
				RowSizing.NormalWidth );
		}
	}

	public void Detach()
	{
		if( _table is { } table && _columnTrackingAttached )
		{
			table.ColumnReordered -= OnEntryColumnsReordered;
			_columnTrackingAttached = false;
		}
		if( _flyoutHooksAttached )
		{
			if( _table?.ContextFlyout is MenuFlyout contextFlyout )
				contextFlyout.Opening -= OnFlyoutOpening;
			if( _toolbarGroupBy is not null )
				_toolbarGroupBy.Opening -= OnFlyoutOpening;
			_flyoutHooksAttached = false;
		}
		for( int i = 0; i < _columnWidthCallbacks.Count; i++ )
		{
			(TableViewColumn col, long token) = _columnWidthCallbacks[ i ];
			col.UnregisterPropertyChangedCallback( TableViewColumn.WidthProperty, token );
		}
		_columnWidthCallbacks.Clear();
	}

	private void AttachLazyFlyouts( TableView table )
	{
		if( _flyoutHooksAttached )
			return;
		_flyoutHooksAttached = true;
		if( table.ContextFlyout is MenuFlyout contextFlyout )
			contextFlyout.Opening += OnFlyoutOpening;
		if( _toolbarGroupBy is not null )
			_toolbarGroupBy.Opening += OnFlyoutOpening;
	}

	private void OnFlyoutOpening( object? sender, object e ) => EnsureGroupByFlyoutsPopulated();

	private void OnEntryColumnWidthChanged( DependencyObject sender, DependencyProperty dp )
		=> PersistColumnChanges();

	private void OnEntryColumnsReordered( object? sender, TableViewColumnReorderedEventArgs e )
		=> PersistColumnChanges();

	private void PersistColumnChanges()
	{
		if( _applyingColumns || isLeft() )
			return;
		SaveColumnSettings();
		scheduleSave();
	}
}
