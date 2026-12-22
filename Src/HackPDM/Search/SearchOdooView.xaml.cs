using System;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Controls;
using HackPDM.Core.Configuration;
using HackPDM.Core.Services;
using HackPDM.FileManager;
using HackPDM.Infrastructure;
using HackPDM.Storage;
using HackPDM.Windowing;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

using Windows.System;

namespace HackPDM.Search;

/// <summary>View for <see cref="SearchOdooViewModel"/>: supports both full search and compact bar + quick-jump combolist.</summary>
public sealed partial class SearchOdooView : Page, IDockablePanel
{
	public static readonly DependencyProperty IsMinimalModeProperty =
		PageHelpers.RegisterBoolDp<SearchOdooView>( nameof( IsMinimalMode ) );
	public static readonly DependencyProperty IsFullModeProperty =
		PageHelpers.RegisterBoolDp<SearchOdooView>( nameof( IsFullMode ), true );
	public static readonly DependencyProperty IsQueryLoadedProperty =
		PageHelpers.RegisterBoolDp<SearchOdooView>( nameof( IsQueryLoaded ) );
	public static readonly DependencyProperty IsRulesLoadedProperty =
		PageHelpers.RegisterBoolDp<SearchOdooView>( nameof( IsRulesLoaded ) );
	public static readonly DependencyProperty IsResultsLoadedProperty =
		PageHelpers.RegisterBoolDp<SearchOdooView>( nameof( IsResultsLoaded ) );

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

	public bool IsMinimalMode {
		get => ( bool )GetValue( IsMinimalModeProperty );
		private set => SetValue( IsMinimalModeProperty, value );
	}

	public bool IsFullMode {
		get => ( bool )GetValue( IsFullModeProperty );
		private set => SetValue( IsFullModeProperty, value );
	}

	public bool IsQueryLoaded {
		get => ( bool )GetValue( IsQueryLoadedProperty );
		private set => SetValue( IsQueryLoadedProperty, value );
	}

	public bool IsRulesLoaded {
		get => ( bool )GetValue( IsRulesLoadedProperty );
		private set => SetValue( IsRulesLoadedProperty, value );
	}

	public bool IsResultsLoaded {
		get => ( bool )GetValue( IsResultsLoadedProperty );
		private set => SetValue( IsResultsLoadedProperty, value );
	}

	public Window? HostWindow {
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
		if( this._isMinimal != minimal ) {
			this.CloseOpenDropdownsAndFlyouts();
		}
		_isMinimal = minimal;
		IsMinimalMode = minimal;
		IsFullMode = !minimal;
		if( !minimal && IsLoaded && !IsQueryLoaded ) {
			IsQueryLoaded = true;
			IsRulesLoaded = true;
			IsResultsLoaded = true;
		}
		if( FullSearchRoot is not null ) {
			FullSearchRoot.Visibility = ( !minimal ).ToVisibility();
			EnsureFullSearchWired();
		}
		if( MinimalSearchRoot is not null )
			MinimalSearchRoot.Visibility = minimal.ToVisibility();
		UpdateHostButtons();
		UpdateResponsiveLayout();
		FocusSearchInput();
	}

	// ------------------------------------------------------------------ lifecycle & wiring

	private void EnsureFullSearchWired()
	{
		if( EntryTableView.WireSelection<SearchRow>(
			OdooSearchResults, ref _wiredResultsTable, rows => ViewModel.SelectedResults = rows )
			&& OdooSearchResults is { } resultsTable ) {
			EntryTableView.OnRowDoubleTapped(
				resultsTable, () => _ = this.LocateRowSafeAsync( resultsTable.SelectedItem as SearchRow ) );
			ResetResponsiveCache();
		}
		EntryTableView.WireSelection<SearchPropertiesRow>(
			OdooSearchPropList, ref _wiredPropsTable, rows => ViewModel.SelectedActiveProperties = rows );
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
		if( PropertySection is { ActualWidth: > 0 } section ) {
			_propertyRuleTwoRows = section.ActualWidth < 600;
			ArrangePropertyRule( _propertyRuleTwoRows.Value );
		}
		FocusSearchInput();
	}

	private void FullSearchTable_Loaded( object sender, RoutedEventArgs e ) => EnsureFullSearchWired();

	private void MinimalSearchRoot_Loaded( object sender, RoutedEventArgs e )
	{
		UpdateHostButtons();
		FocusSearchInput();
	}

	private void FocusSearchInput()
	{
		TextBox? box = _isMinimal ? MiniFileNameBox : FullFileNameBox;
		if( box is not { IsLoaded: true } )
			return;
		box.Focus( FocusState.Programmatic );
		box.SelectAll();
	}

	private void UpdateHostButtons()
	{
		bool canDock = _parentWindow is not null && HackApp.HomePage is not null;
		btnDock?.Visibility = canDock.ToVisibility();
		MiniDockBtn?.Visibility = canDock.ToVisibility();
		MiniCloseBtn?.Visibility = ( _parentWindow is not null ).ToVisibility();
	}

	private void OnLoaded( object sender, RoutedEventArgs e )
	{
		ViewModel.SearchCompleted -= OnSearchCompleted;
		ViewModel.SearchCompleted += OnSearchCompleted;
		_ = PageHelpers.RunPhasedLoadAsync(
			this, CtsHelper.Replace( ref _loadCts ).Token, "Search", "Deferred search lookup load",
			async token => {
				ViewModel.LoadLookups();
				if( IsFullMode ) {
					DependencyProperty[] loadProps = [ IsQueryLoadedProperty, IsRulesLoadedProperty, IsResultsLoadedProperty ];
					foreach( DependencyProperty prop in loadProps ) {
						if( ( bool )GetValue( prop ) )
							continue;
						SetValue( prop, true );
						if( prop != IsQueryLoadedProperty )
							EnsureFullSearchWired();
						if( !await PageHelpers.WaitPhaseAsync( this, 16, token ) )
							return;
					}
				}
				FocusSearchInput();
			} );
	}

	private void OnUnloaded( object sender, RoutedEventArgs e )
	{
		CtsHelper.CancelAndDispose( ref _loadCts );
		ViewModel.SearchCompleted -= OnSearchCompleted;
		this.CloseOpenDropdownsAndFlyouts();
	}

	private void CloseOpenDropdownsAndFlyouts()
	{
		CloseComboDropDown( this.MiniResultsCombo );
		CloseComboDropDown( this.MiniMatchCombo );
		CloseComboDropDown( this.FullMatchCombo );
		CloseComboDropDown( this.PropertyCombo );
		CloseComboDropDown( this.ComparerCombo );
		try {
			this.SearchResultsContextFlyout?.Hide();
		} catch( Exception ex ) {
			HackLogger.Debug( "Search", $"Hiding search context flyout failed: {ex.Message}", ex );
		}
	}

	private static void CloseComboDropDown( ComboBox? combo )
	{
		if( combo is not { IsDropDownOpen: true } ) {
			return;
		}
		try {
			combo.IsDropDownOpen = false;
		} catch( Exception ex ) {
			HackLogger.Debug( "Search", $"Closing search dropdown failed: {ex.Message}", ex );
		}
	}

	private void OnSearchCompleted( int count )
	{
		if( !_isMinimal || MiniResultsCombo is null || MiniLocateBtn is null )
			return;
		UiGuards.RunSuppressed( ref _suppressComboNavigate, () => {
			MiniResultsCombo.SelectedIndex = -1;
			MiniLocateBtn.IsEnabled = false;
		} );

		if( count == 0 ) {
			CloseComboDropDown( this.MiniResultsCombo );
			return;
		}
		if( this.IsLoaded ) {
			void TryOpenDropDown()
			{
				if( !this._isMinimal || !this.IsLoaded
					|| this.MiniResultsCombo is not { IsLoaded: true, XamlRoot: not null } combo
					|| this.ViewModel.SearchResultsList.Count == 0 ) {
					return;
				}
				try {
					combo.IsDropDownOpen = true;
				} catch( Exception ex ) {
					HackLogger.Debug( "Search", $"Opening minimal results dropdown failed: {ex.Message}", ex );
				}
			}

			if( this.DispatcherQueue is { } queue ) {
				queue.TryEnqueue( Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal, TryOpenDropDown );
			} else {
				TryOpenDropDown();
			}
		}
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

		if( compactChanged ) {
			FullSearchRoot.Margin = new Thickness( compact ? 10 : 16 );
			FullSearchRoot.RowSpacing = compact ? 8 : 12;
			QueryBuilderCard.Padding = new Thickness( compact ? 10 : 14 );
			if( OdooSearchPropList is not null )
				OdooSearchPropList.Height = compact ? 84 : 110;
			btnSearch.MinWidth = compact ? 110 : 200;

			QueryLayoutGrid.SetGridTracks(
				compact ? [ GridLength.Auto, GridLength.Auto, GridLength.Auto ] : [ GridLength.Auto ],
				compact ? [ Star ] : [ Star, GridLength.Auto, new GridLength( 1.15, GridUnitType.Star ) ] );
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

		PropertyRuleGrid.SetGridTracks(
			twoRows ? [ GridLength.Auto, GridLength.Auto ] : [ GridLength.Auto ],
			twoRows ? [ new GridLength( 116 ), Star, GridLength.Auto ] : [ Star, new GridLength( 124 ), Star, GridLength.Auto ] );
		PropertyCombo.SetGrid( 0, 0, columnspan: twoRows ? 3 : 1 );
		ComparerCombo.SetGrid( twoRows ? 1 : 0, twoRows ? 0 : 1 );
		PropertyValueBox.SetGrid( twoRows ? 1 : 0, twoRows ? 1 : 2 );
		AddRuleButton.SetGrid( twoRows ? 1 : 0, twoRows ? 2 : 3 );
		AddRuleButton.MinWidth = twoRows ? 0 : 84;
	}

	// ------------------------------------------------------------------ UI events

	private void SwitchToMinimalSearch_Click( object sender, RoutedEventArgs e ) => AppComposition.Dialogs.SetSearchMinimalMode( true );
	private void OdooDock_Click( object sender, RoutedEventArgs e ) => AppComposition.Dialogs.DockSearchWindow();

	private void OpenFullSearch_Click( object sender, RoutedEventArgs e )
	{
		this.CloseOpenDropdownsAndFlyouts();
		AppComposition.Dialogs.ShowFullSearchWindow();
	}

	private async void MiniResultsCombo_SelectionChanged( object sender, SelectionChangedEventArgs e )
	{
		try {
			if( this.MiniResultsCombo is null || this.MiniLocateBtn is null ) {
				return;
			}
			SearchRow? row = this.MiniResultsCombo.SelectedItem as SearchRow;
			this.MiniLocateBtn.IsEnabled = row is not null;
			if( !this._suppressComboNavigate && row is not null ) {
				await this.LocateRowSafeAsync( row );
			}
		} catch( Exception ex ) {
			HackLogger.Warn( "Search", $"Handling minimal search result selection failed: {ex.Message}", ex );
		}
	}

	private async void MiniLocate_Click( object sender, RoutedEventArgs e )
	{
		try {
			await this.LocateRowSafeAsync( this.MiniResultsCombo?.SelectedItem as SearchRow );
		} catch( Exception ex ) {
			HackLogger.Warn( "Search", $"Locating minimal search result failed: {ex.Message}", ex );
		}
	}

	private void OdooCancel_Click( object sender, RoutedEventArgs e )
	{
		this.CloseOpenDropdownsAndFlyouts();
		if( Frame?.CanGoBack is true )
			Frame.GoBack();
		else if( _parentWindow is not null )
			_parentWindow.Close();
		else
			AppComposition.Dialogs.CloseSearchWindow();
	}

	private void SearchResultsContextFlyout_Opening( object? sender, object e )
	{
		MenuFlyout? flyout = sender as MenuFlyout ?? this.SearchResultsContextFlyout;
		try {
			if( !this.IsLoaded || this._isMinimal || this.OdooSearchResults is not { IsLoaded: true } table ) {
				flyout?.Hide();
				return;
			}
			this.ViewModel.SelectedResults = table.SelectedItems.ExtractSelected<SearchRow>();
			HackFileManagerView.SyncMenuFlyoutEnabledStates( flyout );
		} catch( Exception ex ) {
			HackLogger.Warn( "Search", $"Preparing search context menu failed: {ex.Message}", ex );
		}
	}

	private async void LocateSelected_Click( object sender, RoutedEventArgs e )
	{
		try {
			if( this.OdooSearchResults is not { } table ) {
				return;
			}
			await this.LocateRowSafeAsync( table.SelectedItem as SearchRow );
		} catch( Exception ex ) {
			HackLogger.Warn( "Search", $"Locating selected search result failed: {ex.Message}", ex );
		}
	}

	private async Task LocateRowSafeAsync( SearchRow? row )
	{
		if( row is null )
			return;
		try {
			if( _parentWindow is not null )
				HackApp.Window?.Activate();
			await ViewModel.LocateCommand.ExecuteAsync( row );
		} catch( Exception ex ) {
			HackLogger.Warn( "Search", $"Locating entry '{row.Name}' failed: {ex.Message}", ex );
		}
	}

	private void SearchOdooView_KeyDown( object sender, KeyRoutedEventArgs e )
	{
		if( e.Key != VirtualKey.Escape || this.ViewModel.IsOperationLocked ) {
			return;
		}
		if( this.MiniResultsCombo?.IsDropDownOpen == true
			|| this.MiniMatchCombo?.IsDropDownOpen == true
			|| this.FullMatchCombo?.IsDropDownOpen == true
			|| this.PropertyCombo?.IsDropDownOpen == true
			|| this.ComparerCombo?.IsDropDownOpen == true
			|| ( this.XamlRoot is { } root && VisualTreeHelper.GetOpenPopupsForXamlRoot( root ).Count > 0 ) ) {
			return;
		}
		e.Handled = true;
		this.OdooCancel_Click( sender, e );
	}

	private async void FileNameTextbox_KeyDown( object sender, KeyRoutedEventArgs e )
		=> await PageHelpers.ExecuteOnEnterAsync( e, ViewModel.SearchCommand, "Search", "Search command" );

	private async void OdooSearchPropValue_KeyDown( object sender, KeyRoutedEventArgs e )
		=> await PageHelpers.ExecuteOnEnterAsync( e, ViewModel.AddPropertyCommand, "Search", "Add property filter" );
}