using System;
using System.Collections.Generic;
using System.Linq;

using HackPDM.Core.Pdm;
using HackPDM.Infrastructure;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace HackPDM.Controls;

/// <summary>
/// Reusable five-tab entry detail inspector (History, Where Used, Dependents, Properties, Info)
/// with lazy per-tab table creation and shared declarative column specs.
/// </summary>
public sealed partial class EntryDetailTabs : TabView
{
	private readonly record struct DetailCol(
		string Header,
		string TemplateKey,
		double Width = 0,
		double CompactWidth = -1,
		double MinWidth = 0,
		double CompactMinWidth = -1 )
	{
		public TableColumnSpec ToSpec( bool compact ) => new(
			Header,
			TemplateKey,
			compact && CompactWidth >= 0 ? CompactWidth : Width,
			compact && CompactMinWidth >= 0 ? CompactMinWidth : MinWidth );
	}

	private sealed record TabSpec(
		string Name,
		string Header,
		string TableName,
		Func<EntryDetailStore, object> Items,
		DetailCol[] Columns,
		bool CanSort = true );

	private static readonly TabSpec[] Specs =
	[
		new( PdmConstants.HistoryTab, "History", "OdooHistory", static s => s.History,
		[
			new( "Version", "HistoryVersionCellTemplate", 95, 80 ),
			new( "Mod User", "HistoryModUserCellTemplate", 135, 96 ),
			new( "Mod Date", "HistoryModDateCellTemplate", 155, 156 ),
			new( "Size", "HistorySizeCellTemplate", 105, 80 ),
			new( "Rel Date", "HistoryRelDateCellTemplate", 0, 0, 115, 88 ),
		] ),
		new( PdmConstants.ParentTab, "Where Used", "OdooParents", static s => s.Parents,
		[
			new( "Version", "ParentVersionCellTemplate", 95 ),
			new( "Name", "ParentNameCellTemplate", 220, 200 ),
			new( "Folder Path", "ParentPathCellTemplate" ),
		], CanSort: false ),
		new( PdmConstants.ChildTab, "Dependents", "OdooChildren", static s => s.Children,
		[
			new( "Version", "ChildVersionCellTemplate", 95 ),
			new( "Name", "ChildNameCellTemplate", 220, 200 ),
			new( "Folder Path", "ChildPathCellTemplate" ),
		] ),
		new( PdmConstants.PropertiesTab, "Properties", "OdooPropertiesTable", static s => s.Properties,
		[
			new( "Version", "PropertyVersionCellTemplate", 95 ),
			new( "Property", "PropertyNameCellTemplate", 160, 150 ),
			new( "Configuration", "PropertyConfigurationCellTemplate", 150, 140 ),
			new( "Type", "PropertyTypeCellTemplate", 95 ),
			new( "Value", "PropertyValueCellTemplate" ),
		] ),
		new( PdmConstants.InfoTab, "Info", "OdooInfoTable", static s => s.Versions,
		[
			new( "Version Id", "VersionIdCellTemplate", 105 ),
			new( "File Size", "VersionFileSizeCellTemplate", 105 ),
			new( "Directory Id", "VersionDirectoryIdCellTemplate", 115 ),
			new( "Node Id", "VersionNodeIdCellTemplate", 95 ),
			new( "Entry Id", "VersionEntryIdCellTemplate", 95 ),
			new( "Attachment Id", "VersionAttachmentIdCellTemplate", 125 ),
			new( "Modify Date", "VersionModifyDateCellTemplate", 155 ),
			new( "Checksum", "VersionChecksumCellTemplate", 180 ),
			new( "Odoo Complete Path", "VersionOdooPathCellTemplate", 260 ),
		] ),
	];

	private readonly Dictionary<string, EntryTableView> _tables = new( StringComparer.Ordinal );
	private bool _suppressSelectionChanged;

	public EntryDetailTabs()
	{
		VerticalAlignment = VerticalAlignment.Stretch;
		IsAddTabButtonVisible = false;
		TabWidthMode = TabViewWidthMode.SizeToContent;
		if( Application.Current.Resources.TryGetValue( "HackSecondaryTabForegroundSelectedBrush", out object? brush ) )
			Resources[ "TabViewItemHeaderForegroundSelected" ] = brush;
		foreach( TabSpec spec in Specs )
			TabItems.Add( new TabViewItem { Name = spec.Name, Header = spec.Header, IsClosable = false } );
		SelectionChanged += OnSelectionChanged;
	}

	public event Action<string?, bool>? TabSelectionChanged;
	public event Action<string, EntryTableView>? TableRealized;

	public TabViewItem HistoryTabItem => (TabViewItem)TabItems[ 0 ];
	public TabViewItem? SelectedTabItem => SelectedItem as TabViewItem;
	public string? SelectedTabName => SelectedTabItem?.Name;
	public EntryTableView? HistoryTable => _tables.GetValueOrDefault( PdmConstants.HistoryTab );
	public EntryTableView? ParentsTable => _tables.GetValueOrDefault( PdmConstants.ParentTab );
	public EntryTableView? ChildrenTable => _tables.GetValueOrDefault( PdmConstants.ChildTab );

	public EntryDetailStore? DetailSource
	{
		get;
		set
		{
			field = value;
			foreach( var (name, table) in _tables )
				table.ItemsSource = value is { } store ? Specs[ FindSpecIndex( name ) ].Items( store ) : null;
		}
	}

	public FlyoutBase? HistoryContextFlyout
	{
		get;
		set
		{
			field = value;
			if( HistoryTable is { } table )
				table.ContextFlyout = value;
		}
	}

	public bool CompactLayout
	{
		get;
		set
		{
			if( field == value )
				return;
			field = value;
			if( value )
				Resources[ "TabViewItemHeaderPadding" ] = new Thickness( 12, 0, 12, 0 );
			else
				Resources.Remove( "TabViewItemHeaderPadding" );
			foreach( var (name, table) in _tables )
				PopulateColumns( Specs[ FindSpecIndex( name ) ], table );
		}
	}

	public bool AllowMultiSelectChildren
	{
		get;
		set
		{
			field = value;
			if( ChildrenTable is { } table )
				table.SelectionMode = value ? ListViewSelectionMode.Extended : ListViewSelectionMode.Single;
		}
	}

	public EntryTableView? EnsureTabLoaded( string? tabName )
	{
		int idx = tabName is null ? -1 : FindSpecIndex( tabName );
		if( idx < 0 )
			return null;
		if( _tables.TryGetValue( tabName!, out EntryTableView? existing ) )
			return existing;

		TabSpec spec = Specs[ idx ];
		EntryTableView table = new()
		{
			Name = spec.TableName,
			CanSortColumns = spec.CanSort,
			SelectionMode = spec.Name == PdmConstants.ChildTab && AllowMultiSelectChildren
				? ListViewSelectionMode.Extended
				: ListViewSelectionMode.Single,
		};
		if( Application.Current.Resources.TryGetValue( "HackReadOnlyEntryTableStyle", out object? s ) && s is Style style )
			table.Style = style;
		if( spec.Name == PdmConstants.HistoryTab )
			table.ContextFlyout = HistoryContextFlyout;
		PopulateColumns( spec, table );
		if( DetailSource is { } store )
			table.ItemsSource = spec.Items( store );

		_tables[ tabName! ] = table;
		( (TabViewItem)TabItems[ idx ] ).Content = table;
		TableRealized?.Invoke( tabName!, table );
		return table;
	}

	public void SelectTab( TabViewItem? item, bool notify = true )
	{
		if( item is null )
			return;
		EnsureTabLoaded( item.Name );
		if( notify )
			SelectedItem = item;
		else
			UiGuards.RunSuppressed( ref _suppressSelectionChanged, () => SelectedItem = item );
	}

	public bool SelectTabByName( string? tabName, bool notify = false )
		=> SelectMatching( t => t.Name == tabName, notify );

	public bool SelectTabByHeader( string header, bool notify = true )
		=> SelectMatching( t => t.Header as string == header, notify );

	public bool SelectTabByIndex( int index, bool notify = false )
	{
		if( index < 0 || index >= TabItems.Count || TabItems[ index ] is not TabViewItem item )
			return false;
		SelectTab( item, notify );
		return true;
	}

	private bool SelectMatching( Func<TabViewItem, bool> match, bool notify )
	{
		if( TabItems.OfType<TabViewItem>().FirstOrDefault( match ) is not { } item )
			return false;
		SelectTab( item, notify );
		return true;
	}

	private void OnSelectionChanged( object sender, SelectionChangedEventArgs e )
	{
		TabViewItem? selected = SelectedTabItem;
		EnsureTabLoaded( selected?.Name );
		if( !_suppressSelectionChanged )
			TabSelectionChanged?.Invoke( selected?.Name, e.AddedItems.Count > 0 );
	}

	private void PopulateColumns( TabSpec spec, EntryTableView table )
	{
		bool compact = CompactLayout;
		TableColumnSpec[] resolved = new TableColumnSpec[ spec.Columns.Length ];
		for( int i = 0; i < spec.Columns.Length; i++ )
			resolved[ i ] = spec.Columns[ i ].ToSpec( compact );
		TableColumns.Populate( table, null, resolved );
	}

	private static int FindSpecIndex( string tabName )
		=> Array.FindIndex( Specs, s => s.Name == tabName );
}
