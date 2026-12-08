using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Controls;
using HackPDM.Core.Configuration;
using HackPDM.Core.Services;
using HackPDM.Infrastructure;
using HackPDM.Storage;
using HackPDM.Windowing;

using CommunityToolkit.Mvvm.Input;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

using Windows.System;
using WinUI.TableView;

using DispatcherQueuePriority = Microsoft.UI.Dispatching.DispatcherQueuePriority;

namespace HackPDM.Search;

/// <summary>View for <see cref="SearchOdooViewModel"/>: supports both full search and compact bar + quick-jump combolist.</summary>
public sealed partial class SearchOdooView : Page, IDockablePanel
{
	public static readonly DependencyProperty IsMinimalModeProperty = RegisterBoolDp( nameof( IsMinimalMode ) );
	public static readonly DependencyProperty IsFullModeProperty = RegisterBoolDp( nameof( IsFullMode ), defaultValue: true );
	public static readonly DependencyProperty IsQueryLoadedProperty = RegisterBoolDp( nameof( IsQueryLoaded ) );
	public static readonly DependencyProperty IsRulesLoadedProperty = RegisterBoolDp( nameof( IsRulesLoaded ) );
	public static readonly DependencyProperty IsResultsLoadedProperty = RegisterBoolDp( nameof( IsResultsLoaded ) );

	private static readonly GridLength Star = new( 1, GridUnitType.Star );

	public SearchOdooViewModel ViewModel => AppComposition.SearchOdoo;

	private Window? _parentWindow;
	private bool _isMinimal;
	private bool _suppressComboNavigate;
	private bool? _lastCompact;
	private bool? _lastVeryNarrow;
	private bool? _propertyRuleTwoRows;
	private EntryTableView? _wiredResultsTable;
	private EntryTableView? _wiredPropsTable;
	private CancellationTokenSource? _loadCts;

	public SearchOdooView()
	{
		_isMinimal = UIStorage.WorkspaceLayout.SearchMinimalMode;
		IsMinimalMode = _isMinimal;
		IsFullMode = !_isMinimal;
		InitializeComponent();
		EnsureFullSearchWired();
		KeyDown += SearchOdooView_KeyDown;
		SizeChanged += ( _, _ ) => UpdateResponsiveLayout();
		Loaded += OnLoaded;
		Unloaded += OnUnloaded;
	}

	public bool IsMinimalMode
	{
		get => (bool)GetValue( IsMinimalModeProperty );
		private set => SetValue( IsMinimalModeProperty, value );
	}

	public bool IsFullMode
	{
		get => (bool)GetValue( IsFullModeProperty );
		private set => SetValue( IsFullModeProperty, value );
	}

	public bool IsQueryLoaded
	{
		get => (bool)GetValue( IsQueryLoadedProperty );
		private set => SetValue( IsQueryLoadedProperty, value );
	}

	public bool IsRulesLoaded
	{
		get => (bool)GetValue( IsRulesLoadedProperty );
		private set => SetValue( IsRulesLoadedProperty, value );
	}

	public bool IsResultsLoaded
	{
		get => (bool)GetValue( IsResultsLoadedProperty );
		private set => SetValue( IsResultsLoadedProperty, value );
	}

	public Window? HostWindow
	{
		get => _parentWindow;
		set => StoreWindowInstance( value );
	}

	public void StoreWindowInstance( Window? window )
	{
		_parentWindow = window;
		UpdateHostButtons();
	}

	public void SetHostMode( bool isDocked )
	{
		if( isDocked )
			_parentWindow = null;
		UpdateHostButtons();
		UpdateResponsiveLayout();
	}

	public void SetMinimalMode( bool minimal )
	{
		_isMinimal = minimal;
		IsMinimalMode = minimal;
		IsFullMode = !minimal;
		if( !minimal && IsLoaded && !IsQueryLoaded )
		{
			IsQueryLoaded = true;
			IsRulesLoaded = true;
			IsResultsLoaded = true;
		}
		if( FullSearchRoot is not null )
		{
			FullSearchRoot.Visibility = ( !minimal ).ToVisibility();
			EnsureFullSearchWired();
		}
		if( MinimalSearchRoot is not null )
			MinimalSearchRoot.Visibility = minimal.ToVisibility();
		UpdateHostButtons();
		UpdateResponsiveLayout();
	}

	// ------------------------------------------------------------------ lifecycle & wiring

	private void EnsureFullSearchWired()
	{
		if( WireTableSelection<SearchRow>( OdooSearchResults, ref _wiredResultsTable, rows => ViewModel.SelectedResults = rows ) )
			ResetResponsiveCache();
		WireTableSelection<SearchPropertiesRow>( OdooSearchPropList, ref _wiredPropsTable, rows => ViewModel.SelectedActiveProperties = rows );
	}

	private static bool WireTableSelection<TRow>(
		EntryTableView? table,
		ref EntryTableView? wiredSlot,
		Action<IReadOnlyList<TRow>> applySelection )
		where TRow : class
	{
		if( table is null || ReferenceEquals( wiredSlot, table ) )
			return false;
		wiredSlot = table;
		table.SelectionChanged += ( _, _ ) =>
		{
			if( !table.IsUpdatingSelection )
				applySelection( table.SelectedItems.ExtractSelected<TRow>() );
		};
		table.SelectionBatchCompleted += ( _, _ ) => applySelection( table.SelectedItems.ExtractSelected<TRow>() );
		return true;
	}

	private void ResetResponsiveCache()
	{
		_lastCompact = null;
		_lastVeryNarrow = null;
		_propertyRuleTwoRows = null;
	}

	private void FullSearchRoot_Loaded( object sender, RoutedEventArgs e )
	{
		EnsureFullSearchWired();
		UpdateHostButtons();
		UpdateResponsiveLayout();
	}

	private void QueryBuilderCard_Loaded( object sender, RoutedEventArgs e )
	{
		ResetResponsiveCache();
		UpdateResponsiveLayout();
		if( PropertySection is { ActualWidth: > 0 } section )
		{
			_propertyRuleTwoRows = section.ActualWidth < 600;
			ArrangePropertyRule( _propertyRuleTwoRows.Value );
		}
	}

	private void FullSearchTable_Loaded( object sender, RoutedEventArgs e ) => EnsureFullSearchWired();
	private void MinimalSearchRoot_Loaded( object sender, RoutedEventArgs e ) => UpdateHostButtons();

	private void UpdateHostButtons()
	{
		bool canDock = _parentWindow is not null && HackApp.HomePage is not null;
		btnDock?.Visibility = canDock.ToVisibility();
		MiniDockBtn?.Visibility = canDock.ToVisibility();
		MiniCloseBtn?.Visibility = ( _parentWindow is not null ).ToVisibility();
	}

	private async void OnLoaded( object sender, RoutedEventArgs e )
	{
		ViewModel.SearchCompleted -= OnSearchCompleted;
		ViewModel.SearchCompleted += OnSearchCompleted;
		CancellationToken token = CtsHelper.Replace( ref _loadCts ).Token;
		try
		{
			await UiDispatcher.YieldAsync( DispatcherQueuePriority.Low, token );
			if( token.IsCancellationRequested || !IsLoaded )
				return;

			if( IsFullMode )
			{
				DependencyProperty[] loadProps = [ IsQueryLoadedProperty, IsRulesLoadedProperty, IsResultsLoadedProperty ];
				foreach( DependencyProperty prop in loadProps )
				{
					SetValue( prop, true );
					if( prop != IsQueryLoadedProperty )
						EnsureFullSearchWired();
					await Task.Delay( 16, token );
					await UiDispatcher.YieldAsync( DispatcherQueuePriority.Low, token );
					if( token.IsCancellationRequested || !IsLoaded )
						return;
				}
			}
			ViewModel.LoadLookups();
		}
		catch( OperationCanceledException )
		{
		}
		catch( Exception ex )
		{
			HackLogger.Warn( "Search", $"Deferred search lookup load failed: {ex.Message}", ex );
		}
	}

	private void OnUnloaded( object sender, RoutedEventArgs e )
	{
		CtsHelper.CancelAndDispose( ref _loadCts );
		ViewModel.SearchCompleted -= OnSearchCompleted;
		if( MiniResultsCombo is not null )
			MiniResultsCombo.IsDropDownOpen = false;
	}

	private void OnSearchCompleted( int count )
	{
		if( !_isMinimal || MiniResultsCombo is null || MiniLocateBtn is null )
			return;
		_suppressComboNavigate = true;
		try
		{
			MiniResultsCombo.SelectedIndex = -1;
			MiniLocateBtn.IsEnabled = false;
		}
		finally
		{
			_suppressComboNavigate = false;
		}

		if( count > 0 && IsLoaded )
			MiniResultsCombo.IsDropDownOpen = true;
	}

	// ------------------------------------------------------------------ responsive layout

	private void UpdateResponsiveLayout()
	{
		if( _isMinimal || FullSearchRoot is null || QueryBuilderCard is null )
			return;
		bool compact = ActualWidth > 0 && ActualWidth < 860;
		bool veryNarrow = compact && ActualWidth < 430;
		if( _lastCompact == compact && _lastVeryNarrow == veryNarrow )
			return;

		bool compactChanged = _lastCompact != compact;
		_lastCompact = compact;
		_lastVeryNarrow = veryNarrow;

		if( compactChanged )
		{
			FullSearchRoot.Margin = new Thickness( compact ? 10 : 16 );
			FullSearchRoot.RowSpacing = compact ? 8 : 12;
			QueryBuilderCard.Padding = new Thickness( compact ? 10 : 14 );
			if( OdooSearchPropList is not null )
				OdooSearchPropList.Height = compact ? 84 : 110;
			btnSearch.MinWidth = compact ? 110 : 200;

			SetGridLayout(
				QueryLayoutGrid,
				compact ? [ Star ] : [ Star, GridLength.Auto, new GridLength( 1.15, GridUnitType.Star ) ],
				rowCount: compact ? 3 : 1 );
			FilenameSection.SetGrid( 0, 0 );
			QueryDivider.Width = compact ? double.NaN : 1;
			QueryDivider.Height = compact ? 1 : double.NaN;
			QueryDivider.SetGrid( compact ? 1 : 0, compact ? 0 : 1 );
			PropertySection.SetGrid( compact ? 2 : 0, compact ? 0 : 2 );
		}

		CheckboxesPanel.Orientation = veryNarrow ? Orientation.Vertical : Orientation.Horizontal;
		CheckboxesPanel.Spacing = compact ? ( veryNarrow ? 4 : 8 ) : 16;
	}

	private void PropertySection_SizeChanged( object sender, SizeChangedEventArgs e )
	{
		bool twoRows = e.NewSize.Width > 0 && e.NewSize.Width < 600;
		if( _propertyRuleTwoRows == twoRows )
			return;
		_propertyRuleTwoRows = twoRows;
		ArrangePropertyRule( twoRows );
	}

	private void ArrangePropertyRule( bool twoRows )
	{
		if( PropertyRuleGrid is null || PropertyCombo is null || ComparerCombo is null || PropertyValueBox is null || AddRuleButton is null )
			return;

		SetGridLayout(
			PropertyRuleGrid,
			twoRows ? [ new GridLength( 116 ), Star, GridLength.Auto ] : [ Star, new GridLength( 124 ), Star, GridLength.Auto ],
			rowCount: twoRows ? 2 : 1 );
		PropertyCombo.SetGrid( 0, 0 );
		Grid.SetColumnSpan( PropertyCombo, twoRows ? 3 : 1 );
		ComparerCombo.SetGrid( twoRows ? 1 : 0, twoRows ? 0 : 1 );
		PropertyValueBox.SetGrid( twoRows ? 1 : 0, twoRows ? 1 : 2 );
		AddRuleButton.SetGrid( twoRows ? 1 : 0, twoRows ? 2 : 3 );
		AddRuleButton.MinWidth = twoRows ? 0 : 84;
	}

	private static void SetGridLayout( Grid grid, GridLength[] columns, int rowCount )
	{
		grid.ColumnDefinitions.Clear();
		grid.RowDefinitions.Clear();
		foreach( GridLength width in columns )
			grid.ColumnDefinitions.Add( new ColumnDefinition { Width = width } );
		for( int i = 0; i < rowCount; i++ )
			grid.RowDefinitions.Add( new RowDefinition { Height = GridLength.Auto } );
	}

	// ------------------------------------------------------------------ UI events

	private void SwitchToMinimalSearch_Click( object sender, RoutedEventArgs e ) => AppComposition.Dialogs.SetSearchMinimalMode( true );
	private void OdooDock_Click( object sender, RoutedEventArgs e ) => AppComposition.Dialogs.DockSearchWindow();

	private void OpenFullSearch_Click( object sender, RoutedEventArgs e )
	{
		if( MiniResultsCombo is not null )
			MiniResultsCombo.IsDropDownOpen = false;
		AppComposition.Dialogs.ShowFullSearchWindow();
	}

	private async void MiniResultsCombo_SelectionChanged( object sender, SelectionChangedEventArgs e )
	{
		if( MiniResultsCombo is null || MiniLocateBtn is null )
			return;
		SearchRow? row = MiniResultsCombo.SelectedItem as SearchRow;
		MiniLocateBtn.IsEnabled = row is not null;
		if( !_suppressComboNavigate && row is not null )
			await LocateRowSafeAsync( row );
	}

	private async void MiniLocate_Click( object sender, RoutedEventArgs e )
		=> await LocateRowSafeAsync( MiniResultsCombo?.SelectedItem as SearchRow );

	private void OdooCancel_Click( object sender, RoutedEventArgs e )
	{
		if( MiniResultsCombo is not null )
			MiniResultsCombo.IsDropDownOpen = false;
		if( Frame?.CanGoBack is true )
			Frame.GoBack();
		else if( _parentWindow is not null )
			_parentWindow.Close();
		else
			AppComposition.Dialogs.CloseSearchWindow();
	}

	private async void OdooSearchResults_DoubleTapped( object sender, DoubleTappedRoutedEventArgs e )
	{
		if( ( e.OriginalSource as DependencyObject ).FindAncestor<TableViewRow>( OdooSearchResults ) is not null )
			await LocateRowSafeAsync( OdooSearchResults.SelectedItem as SearchRow );
	}

	private async void LocateSelected_Click( object sender, RoutedEventArgs e )
		=> await LocateRowSafeAsync( OdooSearchResults.SelectedItem as SearchRow );

	private async Task LocateRowSafeAsync( SearchRow? row )
	{
		if( row is null )
			return;
		try
		{
			if( _parentWindow is not null )
				HackApp.Window?.Activate();
			await ViewModel.LocateCommand.ExecuteAsync( row );
		}
		catch( Exception ex )
		{
			HackLogger.Warn( "Search", $"Locating entry '{row.Name}' failed: {ex.Message}", ex );
		}
	}

	private void SearchOdooView_KeyDown( object sender, KeyRoutedEventArgs e )
	{
		if( e.Key != VirtualKey.Escape )
			return;
		e.Handled = true;
		OdooCancel_Click( sender, e );
	}

	private async void FileNameTextbox_KeyDown( object sender, KeyRoutedEventArgs e )
		=> await ExecuteOnEnterAsync( e, ViewModel.SearchCommand, "Search command" );

	private async void OdooSearchPropValue_KeyDown( object sender, KeyRoutedEventArgs e )
		=> await ExecuteOnEnterAsync( e, ViewModel.AddPropertyCommand, "Add property filter" );

	private static async Task ExecuteOnEnterAsync( KeyRoutedEventArgs e, IAsyncRelayCommand command, string actionName )
	{
		if( e.Key != VirtualKey.Enter || !command.CanExecute( null ) )
			return;
		e.Handled = true;
		try
		{
			await command.ExecuteAsync( null );
		}
		catch( Exception ex )
		{
			HackLogger.Warn( "Search", $"{actionName} failed: {ex.Message}", ex );
		}
	}

	private static DependencyProperty RegisterBoolDp( string name, bool defaultValue = false )
		=> DependencyProperty.Register( name, typeof( bool ), typeof( SearchOdooView ), new PropertyMetadata( defaultValue ) );
}
