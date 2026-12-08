using System;
using System.ComponentModel;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.Infrastructure;
using HackPDM.Settings;
using HackPDM.Storage;
using HackPDM.Windowing;

using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace HackPDM.Status;

/// <summary>The status window: full 3-pane log or compact category bar with hover error/warning popups, bound to <see cref="StatusDialogViewModel"/>.</summary>
public sealed partial class StatusDialogView : Page, IDockablePanel
{
	private readonly StatusHoverPopupController _hoverController;

	private bool _allowClose;
	private bool _isClosing;
	private bool _isDocked;
	private bool _isMinimal;
	private bool? _lastCompactDensity;
	private bool? _lastNarrowFooter;
	private bool? _lastWarningsActive;
	private bool? _lastErrorsActive;
	private Window? _settingsWindow;

	public StatusDialogViewModel ViewModel => AppComposition.StatusLog;

	/// <summary>The window showing this page; closing it while work runs asks for confirmation.</summary>
	public Window? HostWindow
	{
		get => ParentWindow;
		set => ParentWindow = value;
	}

	public Window? ParentWindow
	{
		get;
		set
		{
			if( ReferenceEquals( field, value ) )
				return;
			if( field is not null )
			{
				try { field.AppWindow.Closing -= AppWindow_Closing; }
				catch { }
			}
			field = value;
			if( field is not null )
			{
				_allowClose = false;
				field.AppWindow.Closing += AppWindow_Closing;
			}
		}
	}

	public StatusDialogView()
	{
		InitializeComponent();
		_hoverController = new StatusHoverPopupController(
			ViewModel,
			StatusRootGrid,
			StatusHoverPopup,
			InfoPill,
			WarningsPill,
			ErrorsPill,
			() => _isMinimal,
			() => _isDocked,
			() => XamlRoot,
			() => ActualWidth,
			() => DispatcherQueue );
		ApplySplitRatios();
		Loaded += OnLoaded;
		Unloaded += OnUnloaded;
		SizeChanged += ( _, _ ) => UpdateDensity();
	}

	private void ApplySplitRatios()
	{
		var layout = UIStorage.WorkspaceLayout;
		double top = Math.Clamp( layout.StatusTopSplitRatio, 0.2, 0.8 );
		OperationsRow.Height = new GridLength( top, GridUnitType.Star );
		LowerLogsRow.Height = new GridLength( 1.0 - top, GridUnitType.Star );

		double left = Math.Clamp( layout.StatusLeftSplitRatio, 0.2, 0.8 );
		InfoLogCol.Width = new GridLength( left, GridUnitType.Star );
		ErrorLogCol.Width = new GridLength( 1.0 - left, GridUnitType.Star );
	}

#if SMOKE_TESTS
	internal bool IsMinimalMode => _isMinimal;
#endif

	public void SetHostMode( bool isDocked )
	{
		_isDocked = isDocked;
		_hoverController.Hide();
		if( isDocked )
			ParentWindow = null;
		UpdateHostButtons();
		UpdateDensity();
	}

	public void SetMinimalMode( bool minimal )
	{
		_isMinimal = minimal;
		if( !minimal )
			_hoverController.Hide();
		FullStatusRoot.Visibility = ( !minimal ).ToVisibility();
		MinimalStatusRoot.Visibility = minimal.ToVisibility();
		UpdateHostButtons();
		UpdateCategoryPillAccents();
		UpdateDensity();
	}

	private void UpdateHostButtons()
	{
		bool canDock = !_isDocked && HackApp.HomePage is not null;
		DockStatusBtn.Visibility = canDock.ToVisibility();
		MiniDockStatusBtn.Visibility = canDock.ToVisibility();
		MiniCloseStatusBtn.Visibility = ( !_isDocked ).ToVisibility();
	}

	internal Task RequestCloseAsync() => CloseWindowAsync();

#if SMOKE_TESTS
	internal void OpenHoverPopupForTest( StatusMessage kind )
	{
		Border pill = kind switch
		{
			StatusMessage.ERROR => ErrorsPill,
			StatusMessage.INFO => InfoPill,
			_ => WarningsPill,
		};
		_hoverController.Show( kind, pill );
	}

	internal void ClickHoverPopupForTest()
	{
		_hoverController.Hide();
		AppComposition.Dialogs.ShowFullStatusWindow();
	}
#endif

	private void UpdateDensity()
	{
		if( _isMinimal )
			return;
		bool compact = ActualHeight > 0 && ActualHeight < 340;
		if( _lastCompactDensity != compact )
		{
			_lastCompactDensity = compact;
			FullStatusRoot.Margin = compact ? new Thickness( 10, 6, 10, 8 ) : new Thickness( 12 );
			FullStatusRoot.RowSpacing = compact ? 4 : 8;
		}

		bool narrowFooter = ActualWidth > 0 && ActualWidth < 1250;
		if( _lastNarrowFooter == narrowFooter )
			return;
		_lastNarrowFooter = narrowFooter;
		StatusFooterGrid.ColumnDefinitions.Clear();
		StatusFooterGrid.RowDefinitions.Clear();
		if( narrowFooter )
		{
			StatusFooterGrid.ColumnDefinitions.Add( new ColumnDefinition { Width = new GridLength( 1, GridUnitType.Star ) } );
			StatusFooterGrid.RowDefinitions.Add( new RowDefinition { Height = GridLength.Auto } );
			StatusFooterGrid.RowDefinitions.Add( new RowDefinition { Height = GridLength.Auto } );
			Grid.SetRow( StatusMetricsPanel, 0 );
			Grid.SetColumn( StatusMetricsPanel, 0 );
			Grid.SetRow( StatusActionsPanel, 1 );
			Grid.SetColumn( StatusActionsPanel, 0 );
		}
		else
		{
			StatusFooterGrid.ColumnDefinitions.Add( new ColumnDefinition { Width = new GridLength( 1, GridUnitType.Star ) } );
			StatusFooterGrid.ColumnDefinitions.Add( new ColumnDefinition { Width = GridLength.Auto } );
			StatusFooterGrid.RowDefinitions.Add( new RowDefinition { Height = GridLength.Auto } );
			Grid.SetRow( StatusMetricsPanel, 0 );
			Grid.SetColumn( StatusMetricsPanel, 0 );
			Grid.SetRow( StatusActionsPanel, 0 );
			Grid.SetColumn( StatusActionsPanel, 1 );
		}
	}

	private void DockStatusBtn_Click( object sender, RoutedEventArgs e )
		=> AppComposition.Dialogs.DockStatusWindow();

	private void SwitchToMinimalStatus_Click( object sender, RoutedEventArgs e )
		=> AppComposition.Dialogs.SetStatusMinimalMode( true );

	private void OpenFullStatus_Click( object sender, RoutedEventArgs e )
	{
		_hoverController.Hide();
		AppComposition.Dialogs.ShowFullStatusWindow();
	}

	private void OnLoaded( object sender, RoutedEventArgs e )
	{
		if( _isDocked )
			ParentWindow = null;
		else
			ParentWindow ??= WindowHelper.WindowOf( this );
		ViewModel.OperationCompleted -= OnOperationCompleted;
		ViewModel.OperationCompleted += OnOperationCompleted;
		ViewModel.PropertyChanged -= ViewModel_PropertyChanged;
		ViewModel.PropertyChanged += ViewModel_PropertyChanged;
		AppComposition.Theme.ThemeChanged -= OnThemeChanged;
		AppComposition.Theme.ThemeChanged += OnThemeChanged;
		UpdateCategoryPillAccents();
		UpdateDensity();
	}

	private void OnUnloaded( object sender, RoutedEventArgs e )
	{
		ViewModel.OperationCompleted -= OnOperationCompleted;
		ViewModel.PropertyChanged -= ViewModel_PropertyChanged;
		AppComposition.Theme.ThemeChanged -= OnThemeChanged;
		if( _settingsWindow is { } settingsWindow )
		{
			settingsWindow.Closed -= OnSettingsWindowClosed;
			_settingsWindow = null;
		}
		_hoverController.Hide();
	}

	private void OnThemeChanged()
	{
		_lastWarningsActive = null;
		_lastErrorsActive = null;
		UpdateCategoryPillAccents();
		_hoverController.RefreshBrushes();
	}

	private void ViewModel_PropertyChanged( object? sender, PropertyChangedEventArgs e )
	{
		if( e.PropertyName is nameof( StatusDialogViewModel.WarningCount )
			or nameof( StatusDialogViewModel.ErrorCount )
			or nameof( StatusDialogViewModel.InfoCount ) )
		{
			UpdateCategoryPillAccents();
			_hoverController.RefreshActiveKindIfOpen( e.PropertyName );
		}
	}

	private void UpdateCategoryPillAccents()
	{
		bool warningsActive = ViewModel.WarningCount > 0;
		if( _lastWarningsActive != warningsActive )
		{
			_lastWarningsActive = warningsActive;
			ApplyPillAccent( WarningsPill, WarningsPillIcon, warningsActive, StatusMessage.WARNING );
		}
		bool errorsActive = ViewModel.ErrorCount > 0;
		if( _lastErrorsActive != errorsActive )
		{
			_lastErrorsActive = errorsActive;
			ApplyPillAccent( ErrorsPill, ErrorsPillIcon, errorsActive, StatusMessage.ERROR );
		}
	}

	private static void ApplyPillAccent( Border pill, FontIcon icon, bool active, StatusMessage kind )
	{
		(string _, string container, string onContainer) = StatusHoverPopupController.Roles( kind );
		if( active )
		{
			pill.BorderBrush = StatusHoverPopupController.Theme( container );
			pill.Background = StatusHoverPopupController.Theme( container );
			icon.Foreground = StatusHoverPopupController.Theme( onContainer );
			return;
		}
		pill.BorderBrush = StatusHoverPopupController.Theme( "OutlineVariantBrush" );
		pill.Background = null;
		icon.Foreground = StatusHoverPopupController.Theme( "OnSurfaceVariantBrush" );
	}

	private void InfoPill_PointerEntered( object sender, PointerRoutedEventArgs e ) => _hoverController.Show( StatusMessage.INFO, InfoPill );
	private void WarningsPill_PointerEntered( object sender, PointerRoutedEventArgs e ) => _hoverController.Show( StatusMessage.WARNING, WarningsPill );
	private void ErrorsPill_PointerEntered( object sender, PointerRoutedEventArgs e ) => _hoverController.Show( StatusMessage.ERROR, ErrorsPill );
	private void CategoryPill_PointerExited( object sender, PointerRoutedEventArgs e ) => _hoverController.ScheduleClose();

	private void CategoryPill_PointerPressed( object sender, PointerRoutedEventArgs e )
	{
		e.Handled = true;
		_hoverController.Hide();
		AppComposition.Dialogs.ShowFullStatusWindow();
	}

	private void OnOperationCompleted()
	{
		// S3-08: evaluate per-operation errors/warnings/cancellations and outer-scope completion
		if( ViewModel.CanAutoClose )
			CloseImmediately();
	}

	private void CloseImmediately()
	{
		_allowClose = true;
		_hoverController.Hide();
		if( !_isDocked && ( ParentWindow ?? WindowHelper.WindowOf( this ) ) is { } win )
			win.Close();
		else
			AppComposition.Dialogs.CloseStatusWindow();
	}

	private async Task CloseWindowAsync()
	{
		if( _isClosing )
			return;
		_isClosing = true;
		try
		{
			if( !await ViewModel.ConfirmCloseAsync() )
				return;
			CloseImmediately();
		}
		catch( Exception ex )
		{
			HackLogger.Warn( "StatusDialog", $"Closing status window failed: {ex.Message}", ex );
		}
		finally
		{
			_isClosing = false;
		}
	}

	private async void CmdCloseClick( object sender, RoutedEventArgs arg )
		=> await CloseWindowAsync();

	private void StatusSettings_Click( object sender, RoutedEventArgs arg )
	{
		if( _settingsWindow is { } open )
		{
			open.Activate();
			return;
		}
		WindowHelper.CreateWindowAndPage<ApplicationSettingsView>( out var page, out var window );
		page.SelectSection( ApplicationSettingsView.StatusSectionKey );
		window.Title = "Status Settings";
		_settingsWindow = window;
		window.Closed += OnSettingsWindowClosed;
	}

	private void OnSettingsWindowClosed( object sender, WindowEventArgs args )
	{
		if( sender is Window win )
			win.Closed -= OnSettingsWindowClosed;
		_settingsWindow = null;
	}

	private async void AppWindow_Closing( AppWindow sender, AppWindowClosingEventArgs args )
	{
		try
		{
			if( _allowClose || _isDocked || ParentWindow is not { } parent || !ReferenceEquals( parent.AppWindow, sender ) )
				return;
			object? hosted = ( parent.Content as Frame )?.Content ?? parent.Content;
			if( !ReferenceEquals( hosted, this ) || !ViewModel.IsInProcess )
				return;
			args.Cancel = true;
			await CloseWindowAsync();
		}
		catch( Exception ex )
		{
			HackLogger.Warn( "StatusDialog", $"AppWindow closing handler failed: {ex.Message}", ex );
		}
	}

	private void StatusHorizontalSplitter_DragDelta( double delta )
		=> ApplySplitterDelta( OperationsRow.ActualHeight, LowerLogsRow.ActualHeight, delta, 180, 100,
			( first, second ) =>
			{
				OperationsRow.Height = new GridLength( first, GridUnitType.Star );
				LowerLogsRow.Height = new GridLength( second, GridUnitType.Star );
			},
			ratio => UIStorage.WorkspaceLayout.StatusTopSplitRatio = ratio );

	private void StatusVerticalSplitter_DragDelta( double delta )
		=> ApplySplitterDelta( InfoLogCol.ActualWidth, ErrorLogCol.ActualWidth, delta, 260, 160,
			( first, second ) =>
			{
				InfoLogCol.Width = new GridLength( first, GridUnitType.Star );
				ErrorLogCol.Width = new GridLength( second, GridUnitType.Star );
			},
			ratio => UIStorage.WorkspaceLayout.StatusLeftSplitRatio = ratio );

	private static void ApplySplitterDelta(
		double firstActual,
		double secondActual,
		double delta,
		double minTotal,
		double minPane,
		Action<double, double> applySizes,
		Action<double> saveRatio )
	{
		double total = firstActual + secondActual;
		if( total <= minTotal )
			return;
		double first = Math.Clamp( firstActual + delta, minPane, total - minPane );
		applySizes( first, Math.Max( minPane, total - first ) );
		saveRatio( first / total );
	}

	private void StatusSplitter_DragCompleted() => UIStorage.SaveSafe();

	private void CopyDiagnosticsBtn_Click( object sender, RoutedEventArgs e )
	{
		string summary = ViewModel.BuildDiagnosticSummary();
		if( ClipboardHelper.TrySetText( summary, "StatusDialog" ) )
			ViewModel.AddLog( new BasicStatusMessage { Status = StatusMessage.INFO, Message = "Copied diagnostic summary to clipboard." } );
	}
}
