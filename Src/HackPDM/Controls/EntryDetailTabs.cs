using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.Infrastructure;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

using WinUI.TableView;

namespace HackPDM.Controls;

/// <summary>Identified Where Used (parent) or Dependents (child) row invoked from <see cref="EntryDetailTabs"/>.</summary>
public readonly record struct RelatedEntryTarget( string Kind, int VersionId, string? BasePath, string? Name );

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
		double CompactMinWidth = -1,
		string? SortMemberPath = null,
		bool CanSort = true )
	{
		public TableColumnSpec ToSpec( bool compact, bool tableCanSort ) => new(
			Header,
			TemplateKey,
			this.ResolveWidth( compact ),
			this.ResolveMinWidth( compact ),
			SortMemberPath,
			tableCanSort && CanSort && SortMemberPath is not null );

		public double ResolveWidth( bool compact ) => compact && CompactWidth >= 0 ? CompactWidth : Width;
		public double ResolveMinWidth( bool compact ) => compact && CompactMinWidth >= 0 ? CompactMinWidth : MinWidth;
	}

	private sealed record TabSpec(
		string Name,
		string Header,
		string TableName,
		Func<EntryDetailStore, object> Items,
		DetailCol[] Columns,
		bool CanSort = true,
		bool UseAlternatingRowColors = true );

	private static readonly TabSpec[] Specs =
	[
		new( PdmConstants.HistoryTab, "History", "OdooHistory", static s => s.History,
		[
			new( "Version", "HistoryVersionCellTemplate", 95, 80, SortMemberPath: "Version" ),
			new( "Mod User", "HistoryModUserCellTemplate", 135, 96, SortMemberPath: "ModUser" ),
			new( "Mod Date", "HistoryModDateCellTemplate", 180, 172, SortMemberPath: "ModDate" ),
			new( "Size", "HistorySizeCellTemplate", 105, 80, SortMemberPath: "Size" ),
			new( "Rel Date", "HistoryRelDateCellTemplate", 0, 0, 115, 88, SortMemberPath: "RelDate" ),
		] ),
		new( PdmConstants.ParentTab, "Where Used", "OdooParents", static s => s.Parents,
		[
			new( "Version", "ParentVersionCellTemplate", 95, CanSort: false ),
			new( "Name", "ParentNameCellTemplate", 220, 200, CanSort: false ),
			new( "Folder Path", "ParentPathCellTemplate", CanSort: false ),
		], CanSort: false ),
		new( PdmConstants.ChildTab, "Dependents", "OdooChildren", static s => s.Children,
		[
			new( "Version", "ChildVersionCellTemplate", 95, SortMemberPath: "Version" ),
			new( "Name", "ChildNameCellTemplate", 220, 200, SortMemberPath: "Name" ),
			new( "Folder Path", "ChildPathCellTemplate", SortMemberPath: "BasePath" ),
		] ),
		new( PdmConstants.PropertiesTab, "Properties", "OdooPropertiesTable", static s => s.Properties,
		[
			new( "Version", "PropertyVersionCellTemplate", 95, SortMemberPath: "Version" ),
			new( "Property", "PropertyNameCellTemplate", 160, 150, SortMemberPath: "Name" ),
			new( "Configuration", "PropertyConfigurationCellTemplate", 150, 140, SortMemberPath: "Configuration" ),
			new( "Type", "PropertyTypeCellTemplate", 95, SortMemberPath: "Type" ),
			new( "Value", "PropertyValueCellTemplate", CanSort: false ),
		] ),
		new( PdmConstants.InfoTab, "Info", "OdooInfoTable", static s => s.Versions,
		[
			new( "Version Id", "VersionIdCellTemplate", 105, SortMemberPath: "Id" ),
			new( "File Size", "VersionFileSizeCellTemplate", 105, SortMemberPath: "FileSize" ),
			new( "Directory Id", "VersionDirectoryIdCellTemplate", 115, SortMemberPath: "DirectoryId" ),
			new( "Node Id", "VersionNodeIdCellTemplate", 95, SortMemberPath: "NodeId" ),
			new( "Entry Id", "VersionEntryIdCellTemplate", 95, SortMemberPath: "EntryId" ),
			new( "Attachment Id", "VersionAttachmentIdCellTemplate", 125, SortMemberPath: "AttachmentId" ),
			new( "Modify Date", "VersionModifyDateCellTemplate", 180, SortMemberPath: "ModifyDate" ),
			new( "Checksum", "VersionChecksumCellTemplate", 180, SortMemberPath: "Checksum" ),
			new( "Odoo Complete Path", "VersionOdooPathCellTemplate", 260, SortMemberPath: "OdooCompletePath" ),
		], UseAlternatingRowColors: false ),
	];

	private readonly Dictionary<string, EntryTableView> _tables = new( StringComparer.Ordinal );
	private bool _suppressSelectionChanged;

	public EntryDetailTabs()
	{
		VerticalAlignment = VerticalAlignment.Stretch;
		IsAddTabButtonVisible = false;
		TabWidthMode = TabViewWidthMode.SizeToContent;
		if( Application.Current.Resources.TryGetValue( "HackSecondaryTabForegroundSelectedBrush", out object? brush ) )
			ThemeResources.Set( this.Resources, "TabViewItemHeaderForegroundSelected", brush );
		foreach( TabSpec spec in Specs )
		{
			TabItems.Add( new TabViewItem
			{
				Name = spec.Name,
				Header = spec.Header,
				IsClosable = false,
				Content = new Grid(),
			} );
		}
		SelectionChanged += OnSelectionChanged;
	}

	public event Action<string?, bool>? TabSelectionChanged;
	public event Action<string, EntryTableView>? TableRealized;
	public event Action<RelatedEntryTarget>? RelatedEntryInvoked;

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
				ThemeResources.Set( this.Resources, "TabViewItemHeaderPadding", new Thickness( 12, 0, 12, 0 ) );
			else
				this.Resources.Remove( "TabViewItemHeaderPadding" );
			foreach( KeyValuePair<string, EntryTableView> pair in this._tables ) {
				this.UpdateColumnWidths( Specs[ FindSpecIndex( pair.Key ) ], pair.Value );
			}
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
			UseAlternatingRowColors = spec.UseAlternatingRowColors,
			SelectionMode = spec.Name == PdmConstants.ChildTab && AllowMultiSelectChildren
				? ListViewSelectionMode.Extended
				: ListViewSelectionMode.Single,
		};
		if( Application.Current.Resources.TryGetValue( "HackReadOnlyEntryTableStyle", out object? s ) && s is Style style )
			table.Style = style;
		if( spec.Name == PdmConstants.HistoryTab )
			table.ContextFlyout = HistoryContextFlyout;
		if( spec.Name is PdmConstants.ParentTab or PdmConstants.ChildTab ) {
			table.AddHandler(
				UIElement.DoubleTappedEvent,
				new DoubleTappedEventHandler( this.OnRelatedTableDoubleTapped ),
				handledEventsToo: true );
		}
		PopulateColumns( spec, table );
		if( DetailSource is { } store )
			table.ItemsSource = spec.Items( store );

		_tables[ tabName! ] = table;
		if( TabItems[ idx ] is TabViewItem { Content: Grid host } )
			host.Children.Add( table );
		else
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
		bool compact = this.CompactLayout;
		TableColumnSpec[] resolved = new TableColumnSpec[ spec.Columns.Length ];
		for( int i = 0; i < spec.Columns.Length; i++ ) {
			resolved[ i ] = spec.Columns[ i ].ToSpec( compact, spec.CanSort );
		}
		TableColumns.Populate( table, null, resolved );
	}

	private void UpdateColumnWidths( TabSpec spec, EntryTableView table )
	{
		if( table.Columns.Count != spec.Columns.Length ) {
			this.PopulateColumns( spec, table );
			return;
		}
		bool compact = this.CompactLayout;
		for( int i = 0; i < spec.Columns.Length; i++ ) {
			WinUI.TableView.TableViewColumn column = table.Columns[ i ];
			double width = spec.Columns[ i ].ResolveWidth( compact );
			double minWidth = spec.Columns[ i ].ResolveMinWidth( compact );
			if( width > 0 ) {
				RowSizing.SetColumnWidth( column, width );
			} else {
				column.Width = new GridLength( 1, GridUnitType.Star );
			}
			column.MinWidth = minWidth > 0 ? minWidth : 0;
		}
	}

	/// <summary>Validates a related-entry target and extracts safe folder segments and file name for locating in File Manager.</summary>
	public static bool TryResolveRelatedLocateTarget(
		RelatedEntryTarget target,
		out string[] segments,
		out string fileName,
		out string? error )
	{
		segments = [];
		fileName = string.Empty;
		if( string.IsNullOrWhiteSpace( target.Name ) ) {
			error = "This entry has no file name and cannot be located (it may be missing or unsynced).";
			return false;
		}
		string trimmedName = target.Name.Trim();
		if( !LocalFileWriter.IsSingleSafeFileName( trimmedName ) ) {
			error = $"Cannot locate '{trimmedName}': invalid file name.";
			return false;
		}
		if( !string.IsNullOrWhiteSpace( target.BasePath ) ) {
			string rawPath = target.BasePath;
			string trimmedStart = rawPath.TrimStart();
			if( rawPath.Contains( ':' )
				|| trimmedStart.StartsWith( @"\\", StringComparison.Ordinal )
				|| trimmedStart.StartsWith( "//", StringComparison.Ordinal )
				|| trimmedStart.StartsWith( '\\' )
				|| trimmedStart.StartsWith( '/' )
				|| Path.IsPathRooted( rawPath )
				|| ContainsTraversalSegment( rawPath ) ) {
				error = $"Cannot locate '{trimmedName}': invalid folder path '{rawPath}'.";
				return false;
			}
			segments = PwaPaths.Segments( rawPath );
		}
		fileName = trimmedName;
		error = null;
		return true;
	}

	private void OnRelatedTableDoubleTapped( object sender, DoubleTappedRoutedEventArgs e )
	{
		if( sender is not EntryTableView table ) {
			return;
		}
		object? item = ResolveDoubleTappedItem( table, e.OriginalSource as DependencyObject );
		if( item is null || TryExtractRelatedTarget( item ) is not { } target ) {
			return;
		}
		e.Handled = true;
		this.RelatedEntryInvoked?.Invoke( target );
	}

	private static object? ResolveDoubleTappedItem( EntryTableView table, DependencyObject? source )
	{
		TableViewRow? row = FindDataRow( source, table );
		if( row is null ) {
			return null;
		}
		object? item = table.ItemFromContainer( row );
		if( item is null || ReferenceEquals( item, DependencyProperty.UnsetValue ) ) {
			item = row.Content;
		}
		return ReferenceEquals( item, DependencyProperty.UnsetValue ) ? null : item;
	}

	private static TableViewRow? FindDataRow( DependencyObject? source, EntryTableView table )
	{
		for( DependencyObject? current = source;
			current is not null && !ReferenceEquals( current, table );
			current = VisualTreeHelper.GetParent( current ) ) {
			if( current is TableViewRow row ) {
				return row;
			}
			if( current is TableViewHeaderRow or TableViewColumnHeader or ScrollBar or ButtonBase ) {
				return null;
			}
		}
		return null;
	}

	private static RelatedEntryTarget? TryExtractRelatedTarget( object item )
	{
		return item switch {
			ParentRow parent => new RelatedEntryTarget( "parent", parent.Version, parent.BasePath, parent.Name ),
			ChildrenRow child => new RelatedEntryTarget( "child", child.Version, child.BasePath, child.Name ),
			_ => null,
		};
	}

	private static bool ContainsTraversalSegment( string path )
	{
		foreach( string segment in path.Split( [ '\\', '/' ], StringSplitOptions.RemoveEmptyEntries ) ) {
			string trimmed = segment.Trim();
			if( trimmed is "." or ".." ) {
				return true;
			}
		}
		return false;
	}

	private static int FindSpecIndex( string tabName )
		=> Array.FindIndex( Specs, s => s.Name == tabName );
}