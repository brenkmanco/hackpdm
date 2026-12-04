using System;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Common;
using HackPDM.Core.Configuration;
using HackPDM.Core.Services;

using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

using WinUI.TableView;

namespace HackPDM.Search;

/// <summary>View for <see cref="SearchOdooViewModel"/>: supports both full search and compact bar + quick-jump combolist.</summary>
public sealed partial class SearchOdooView : Page, IDockablePanel
{
	public static readonly DependencyProperty IsMinimalModeProperty = DependencyProperty.Register(
		nameof( IsMinimalMode ), typeof( bool ), typeof( SearchOdooView ), new PropertyMetadata( false ) );

	public static readonly DependencyProperty IsFullModeProperty = DependencyProperty.Register(
		nameof( IsFullMode ), typeof( bool ), typeof( SearchOdooView ), new PropertyMetadata( true ) );

	public static readonly DependencyProperty IsQueryLoadedProperty = DependencyProperty.Register(
		nameof( IsQueryLoaded ), typeof( bool ), typeof( SearchOdooView ), new PropertyMetadata( false ) );

	public static readonly DependencyProperty IsRulesLoadedProperty = DependencyProperty.Register(
		nameof( IsRulesLoaded ), typeof( bool ), typeof( SearchOdooView ), new PropertyMetadata( false ) );

	public static readonly DependencyProperty IsResultsLoadedProperty = DependencyProperty.Register(
		nameof( IsResultsLoaded ), typeof( bool ), typeof( SearchOdooView ), new PropertyMetadata( false ) );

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

	private void EnsureFullSearchWired()
	{
		if( OdooSearchResults is { } results && !ReferenceEquals( _wiredResultsTable, results ) )
		{
			_wiredResultsTable = results;
			_lastCompact = null;
			_lastVeryNarrow = null;
			_propertyRuleTwoRows = null;
			results.SelectionChanged += ( _, _ ) =>
			{
				if( !results.IsUpdatingSelection )
					ViewModel.SelectedResults = results.SelectedItems.ExtractSelected<SearchRow>();
			};
			results.SelectionBatchCompleted += ( _, _ ) =>
				ViewModel.SelectedResults = results.SelectedItems.ExtractSelected<SearchRow>();
		}
		if( OdooSearchPropList is { } props && !ReferenceEquals( _wiredPropsTable, props ) )
		{
			_wiredPropsTable = props;
			props.SelectionChanged += ( _, _ ) =>
			{
				if( !props.IsUpdatingSelection )
					ViewModel.SelectedActiveProperties = props.SelectedItems.ExtractSelected<SearchPropertiesRow>();
			};
			props.SelectionBatchCompleted += ( _, _ ) =>
				ViewModel.SelectedActiveProperties = props.SelectedItems.ExtractSelected<SearchPropertiesRow>();
		}
	}

	private void FullSearchRoot_Loaded( object sender, RoutedEventArgs e )
	{
		EnsureFullSearchWired();
		UpdateHostButtons();
		UpdateResponsiveLayout();
	}

	private void QueryBuilderCard_Loaded( object sender, RoutedEventArgs e )
	{
		_lastCompact = null;
		_lastVeryNarrow = null;
		_propertyRuleTwoRows = null;
		UpdateResponsiveLayout();
		if( PropertySection is { ActualWidth: > 0 } section )
		{
			bool twoRows = section.ActualWidth < 600;
			_propertyRuleTwoRows = twoRows;
			ArrangePropertyRule( twoRows );
		}
	}

	private void FullSearchTable_Loaded( object sender, RoutedEventArgs e )
		=> EnsureFullSearchWired();

	private void MinimalSearchRoot_Loaded( object sender, RoutedEventArgs e )
		=> UpdateHostButtons();

	public Window? HostWindow
	{
		get => _parentWindow;
		set => StoreWindowInstance( value );
	}

	/// <summary>Remembers the window this page is shown in, or clears it when docked inside the main window.</summary>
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
		CancellationTokenSource cts = CtsHelper.Replace( ref _loadCts );
		CancellationToken token = cts.Token;
		try
		{
			await UiDispatcher.YieldAsync( DispatcherQueuePriority.Low, token );
			if( token.IsCancellationRequested || !IsLoaded )
				return;
			if( IsFullMode )
			{
				IsQueryLoaded = true;
				await Task.Delay( 16, token );
				await UiDispatcher.YieldAsync( DispatcherQueuePriority.Low, token );
				if( token.IsCancellationRequested || !IsLoaded )
					return;
				IsRulesLoaded = true;
				EnsureFullSearchWired();
				await Task.Delay( 16, token );
				await UiDispatcher.YieldAsync( DispatcherQueuePriority.Low, token );
				if( token.IsCancellationRequested || !IsLoaded )
					return;
				IsResultsLoaded = true;
				EnsureFullSearchWired();
				await Task.Delay( 16, token );
				await UiDispatcher.YieldAsync( DispatcherQueuePriority.Low, token );
				if( token.IsCancellationRequested || !IsLoaded )
					return;
			}
			ViewModel.LoadLookups();
		}
		catch( OperationCanceledException ) { }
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
			FullSearchRoot.Margin = compact ? new Thickness( 10 ) : new Thickness( 16 );
			FullSearchRoot.RowSpacing = compact ? 8 : 12;
			QueryBuilderCard.Padding = compact ? new Thickness( 10 ) : new Thickness( 14 );
			if( OdooSearchPropList is not null )
				OdooSearchPropList.Height = compact ? 84 : 110;
			btnSearch.MinWidth = compact ? 110 : 200;

			QueryLayoutGrid.ColumnDefinitions.Clear();
			QueryLayoutGrid.RowDefinitions.Clear();
			if( compact )
			{
				QueryLayoutGrid.ColumnDefinitions.Add( new ColumnDefinition { Width = new GridLength( 1, GridUnitType.Star ) } );
				QueryLayoutGrid.RowDefinitions.Add( new RowDefinition { Height = GridLength.Auto } );
				QueryLayoutGrid.RowDefinitions.Add( new RowDefinition { Height = GridLength.Auto } );
				QueryLayoutGrid.RowDefinitions.Add( new RowDefinition { Height = GridLength.Auto } );

				FilenameSection.SetGrid( 0, 0 );
				QueryDivider.Width = double.NaN;
				QueryDivider.Height = 1;
				QueryDivider.SetGrid( 1, 0 );
				PropertySection.SetGrid( 2, 0 );
			}
			else
			{
				QueryLayoutGrid.ColumnDefinitions.Add( new ColumnDefinition { Width = new GridLength( 1, GridUnitType.Star ) } );
				QueryLayoutGrid.ColumnDefinitions.Add( new ColumnDefinition { Width = GridLength.Auto } );
				QueryLayoutGrid.ColumnDefinitions.Add( new ColumnDefinition { Width = new GridLength( 1.15, GridUnitType.Star ) } );
				QueryLayoutGrid.RowDefinitions.Add( new RowDefinition { Height = GridLength.Auto } );

				FilenameSection.SetGrid( 0, 0 );
				QueryDivider.Width = 1;
				QueryDivider.Height = double.NaN;
				QueryDivider.SetGrid( 0, 1 );
				PropertySection.SetGrid( 0, 2 );
			}
		}

		if( compact )
		{
			CheckboxesPanel.Orientation = veryNarrow ? Orientation.Vertical : Orientation.Horizontal;
			CheckboxesPanel.Spacing = veryNarrow ? 4 : 8;
		}
		else
		{
			CheckboxesPanel.Orientation = Orientation.Horizontal;
			CheckboxesPanel.Spacing = 16;
		}
	}

	/// <summary>
	/// Lays out the property rule's controls in one row (Property | Comparer | Value | Add Rule), or, when the section is
	/// narrow (the docked drawer, or half of a mid-size window), in two: Property across the full width, then Comparer | Value | Add Rule. Four columns don't fit the
	/// drawer: the boxes got so narrow their text broke mid-word.
	/// </summary>
	private void PropertySection_SizeChanged( object sender, SizeChangedEventArgs e )
	{
		// The section is ~450px wide both in the docked drawer and in the right half of a mid-size window, so it
		// goes by its own width rather than the page's.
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
		PropertyRuleGrid.ColumnDefinitions.Clear();
		PropertyRuleGrid.RowDefinitions.Clear();
		if( twoRows )
		{
			PropertyRuleGrid.ColumnDefinitions.Add( new ColumnDefinition { Width = new GridLength( 116 ) } );
			PropertyRuleGrid.ColumnDefinitions.Add( new ColumnDefinition { Width = new GridLength( 1, GridUnitType.Star ) } );
			PropertyRuleGrid.ColumnDefinitions.Add( new ColumnDefinition { Width = GridLength.Auto } );
			PropertyRuleGrid.RowDefinitions.Add( new RowDefinition { Height = GridLength.Auto } );
			PropertyRuleGrid.RowDefinitions.Add( new RowDefinition { Height = GridLength.Auto } );
			PropertyCombo.SetGrid( 0, 0 );
			Grid.SetColumnSpan( PropertyCombo, 3 );
			ComparerCombo.SetGrid( 1, 0 );
			PropertyValueBox.SetGrid( 1, 1 );
			AddRuleButton.SetGrid( 1, 2 );
			AddRuleButton.MinWidth = 0;
		}
		else
		{
			PropertyRuleGrid.ColumnDefinitions.Add( new ColumnDefinition { Width = new GridLength( 1, GridUnitType.Star ) } );
			PropertyRuleGrid.ColumnDefinitions.Add( new ColumnDefinition { Width = new GridLength( 124 ) } );
			PropertyRuleGrid.ColumnDefinitions.Add( new ColumnDefinition { Width = new GridLength( 1, GridUnitType.Star ) } );
			PropertyRuleGrid.ColumnDefinitions.Add( new ColumnDefinition { Width = GridLength.Auto } );
			PropertyRuleGrid.RowDefinitions.Add( new RowDefinition { Height = GridLength.Auto } );
			PropertyCombo.SetGrid( 0, 0 );
			Grid.SetColumnSpan( PropertyCombo, 1 );
			ComparerCombo.SetGrid( 0, 1 );
			PropertyValueBox.SetGrid( 0, 2 );
			AddRuleButton.SetGrid( 0, 3 );
			AddRuleButton.MinWidth = 84;
		}
	}

	private void SwitchToMinimalSearch_Click( object sender, RoutedEventArgs e )
		=> AppComposition.Dialogs.SetSearchMinimalMode( true );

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
		if( _suppressComboNavigate || row is null )
			return;
		try
		{
			await LocateAndFocusMainWindowAsync( row );
		}
		catch( Exception ex )
		{
			HackLogger.Warn( "Search", $"Locating entry '{row.Name}' failed: {ex.Message}", ex );
		}
	}

	private async void MiniLocate_Click( object sender, RoutedEventArgs e )
	{
		if( MiniResultsCombo?.SelectedItem is not SearchRow row )
			return;
		try
		{
			await LocateAndFocusMainWindowAsync( row );
		}
		catch( Exception ex )
		{
			HackLogger.Warn( "Search", $"Locating entry '{row.Name}' failed: {ex.Message}", ex );
		}
	}

	private void OdooDock_Click( object sender, RoutedEventArgs e )
		=> AppComposition.Dialogs.DockSearchWindow();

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
		if( ( e.OriginalSource as DependencyObject ).FindAncestor<TableViewRow>( OdooSearchResults ) is not null
			&& OdooSearchResults.SelectedItem is SearchRow row )
		{
			try
			{
				await LocateAndFocusMainWindowAsync( row );
			}
			catch( Exception ex )
			{
				HackLogger.Warn( "Search", $"Locating entry '{row.Name}' failed: {ex.Message}", ex );
			}
		}
	}

	private async void LocateSelected_Click( object sender, RoutedEventArgs e )
	{
		if( OdooSearchResults.SelectedItem is not SearchRow row )
			return;
		try
		{
			await LocateAndFocusMainWindowAsync( row );
		}
		catch( Exception ex )
		{
			HackLogger.Warn( "Search", $"Locating entry '{row.Name}' failed: {ex.Message}", ex );
		}
	}

	private async Task LocateAndFocusMainWindowAsync( SearchRow? row )
	{
		if( row is null )
			return;
		if( _parentWindow is not null )
			HackApp.Window?.Activate();
		await ViewModel.LocateCommand.ExecuteAsync( row );
	}

	private void SearchOdooView_KeyDown( object sender, KeyRoutedEventArgs e )
	{
		if( e.Key == Windows.System.VirtualKey.Escape )
		{
			e.Handled = true;
			OdooCancel_Click( sender, e );
		}
	}

	private async void FileNameTextbox_KeyDown( object sender, KeyRoutedEventArgs e )
	{
		if( e.Key == Windows.System.VirtualKey.Enter && ViewModel.SearchCommand.CanExecute( null ) )
		{
			e.Handled = true;
			try
			{
				await ViewModel.SearchCommand.ExecuteAsync( null );
			}
			catch( Exception ex )
			{
				HackLogger.Warn( "Search", $"Search command failed: {ex.Message}", ex );
			}
		}
	}

	private async void OdooSearchPropValue_KeyDown( object sender, KeyRoutedEventArgs e )
	{
		if( e.Key == Windows.System.VirtualKey.Enter && ViewModel.AddPropertyCommand.CanExecute( null ) )
		{
			e.Handled = true;
			try
			{
				await ViewModel.AddPropertyCommand.ExecuteAsync( null );
			}
			catch( Exception ex )
			{
				HackLogger.Warn( "Search", $"Add property filter failed: {ex.Message}", ex );
			}
		}
	}
}
