using System;

using HackPDM.Controls;
using HackPDM.Infrastructure;
using HackPDM.Windowing;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

using Windows.System;

namespace HackPDM.Settings;

/// <summary>Displays the Odoo server's registered <c>hp.type</c> extensions/categories and <c>hp.entry.name.filter</c> ignore rules.</summary>
public sealed partial class OdooFileTypeManagerView : Page
{
	private static readonly TableColumnSpec[] TypeCols =
	[
		new( "Extension", "TypeExtensionCell", 115, SortMemberPath: "Extension" ),
		new( "Category", "TypeCategoryCell", 170, SortMemberPath: "Category" ),
		new( "Regex", "TypeRegexCell", 220, SortMemberPath: "RegEx" ),
		new( "Description", "TypeDescriptionCell", SortMemberPath: "Description" ),
	];

	private static readonly TableColumnSpec[] FilterCols =
	[
		new( "Pattern", "FilterProtoCell", 160, SortMemberPath: "Proto" ),
		new( "Regular Expression", "FilterRegexCell", 240, SortMemberPath: "RegEx" ),
		new( "Description", "FilterDescriptionCell", SortMemberPath: "Description" ),
	];

	private WeakReference<Window>? _windowRef;

	public OdooFileTypeManagerViewModel ViewModel { get; } = new( AppComposition.Session, AppComposition.OperationLock );

	public OdooFileTypeManagerView()
	{
		InitializeComponent();
		TableColumns.Populate( FileTypesTable, Resources, TypeCols );
		TableColumns.Populate( EntryFiltersTable, Resources, FilterCols );
		KeyDown += OnPageKeyDown;
		OperationLockedViewModelBase.BindLifecycle(
			this,
			ViewModel,
			onLoaded: () => _ = ViewModel.LoadFromCacheAsync(),
			onUnloaded: Cleanup );
	}

	public void StoreWindowInstance( Window? window )
	{
		DetachWindowClosed();
		_windowRef = window is null ? null : new WeakReference<Window>( window );
		if( window is not null )
			window.Closed += OnHostWindowClosed;
	}

	private void OnHostWindowClosed( object sender, WindowEventArgs args )
	{
		ViewModel.Detach();
		Cleanup();
	}

	private void Cleanup()
	{
		DetachWindowClosed();
		ViewModel.CancelPendingOperations();
	}

	private void DetachWindowClosed()
	{
		if( _windowRef is not null && _windowRef.TryGetTarget( out Window? existing ) )
			existing.Closed -= OnHostWindowClosed;
		_windowRef = null;
	}

	private void CloseButton_Click( object sender, RoutedEventArgs e ) => CloseHostWindow();

	private void OnPageKeyDown( object sender, KeyRoutedEventArgs e )
	{
		if( e.Key != VirtualKey.Escape || ViewModel.IsOperationLocked )
			return;
		e.Handled = true;
		CloseHostWindow();
	}

	private void CloseHostWindow()
	{
		Window? target = this.Window;
		if( target is null && _windowRef is not null )
			_windowRef.TryGetTarget( out target );
		target?.Close();
	}
}
