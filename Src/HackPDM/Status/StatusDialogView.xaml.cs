using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.Infrastructure;
using HackPDM.Settings;
using HackPDM.Storage;
using HackPDM.Windowing;

using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

using Windows.Foundation;

using WinUI.TableView;

namespace HackPDM.Status;

/// <summary>Status window: full 3-pane log or compact category bar with hover error/warning popups.</summary>
public sealed partial class StatusDialogView : Page, IDockablePanel
{
	private readonly record struct CategoryMeta(
		string Glyph,
		string Title,
		string EmptyMessage,
		string AccentRole,
		string ContainerRole,
		string OnContainerRole,
		string CountProperty );

	private const int HoverMaxMessages = 8;
	private const double HoverWidth = 440;
	private const double HoverMinHeight = 110;
	private const double HoverMaxHeight = 340;
	private const int HoverCloseDelayMs = 240;

	private static readonly SolidColorBrush NoBrush = new();

	private readonly RangeObservableCollection<BasicStatusMessage> _hoverMessages = [];
	private readonly List<BasicStatusMessage> _hoverScratch = new( HoverMaxMessages );

	private DispatcherQueueTimer? _hoverCloseTimer;
	private StatusMessage? _activeHoverKind;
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

	public Window? HostWindow
	{
		get => ParentWindow;
		set => ParentWindow = value;
	}

	private bool IsHoverOpen => _isDocked ? HoverCard.Parent is not null : StatusHoverPopup.IsOpen;

	public Window? ParentWindow
	{
		get;
		set
		{
			if( ReferenceEquals( field, value ) )
				return;
			if( field is not null )
			{
				try
				{
					field.AppWindow.Closing -= AppWindow_Closing;
				}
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
		StatusHoverPopup.Child = null;
		HoverItems.ItemsSource = _hoverMessages;
		ConfigureLogTables( OperationsTable, InfoTable, ErrorTable );
		ApplySplitRatios();
		Loaded += OnLoaded;
		Unloaded += OnUnloaded;
		SizeChanged += ( _, _ ) => UpdateDensity();
	}

#if SMOKE_TESTS
	internal bool IsMinimalMode => _isMinimal;
	internal void OpenHoverPopupForTest( StatusMessage kind ) => ShowHoverPopup( kind, PillFor( kind ) );

	internal void ClickHoverPopupForTest()
	{
		HideHoverPopup();
		AppComposition.Dialogs.ShowFullStatusWindow();
	}
#endif

	public void SetHostMode( bool isDocked )
	{
		_isDocked = isDocked;
		HideHoverPopup();
		if( isDocked )
			ParentWindow = null;
		UpdateHostButtons();
		UpdateDensity();
	}

	public void SetMinimalMode( bool minimal )
	{
		_isMinimal = minimal;
		if( !minimal )
			HideHoverPopup();
		FullStatusRoot.Visibility = ( !minimal ).ToVisibility();
		MinimalStatusRoot.Visibility = minimal.ToVisibility();
		UpdateHostButtons();
		UpdateCategoryPillAccents();
		UpdateDensity();
	}

	internal Task RequestCloseAsync() => CloseWindowAsync();

	private static CategoryMeta MetaFor( StatusMessage kind ) => kind switch
	{
		StatusMessage.ERROR => new(
			"\uEA39", "Errors", "No errors recorded.",
			"ErrorBrush", "ErrorContainerBrush", "OnErrorContainerBrush",
			nameof( StatusDialogViewModel.ErrorCount ) ),
		StatusMessage.INFO => new(
			"\uE946", "Info", "No info messages recorded.",
			"PrimaryBrush", "SecondaryContainerBrush", "OnSecondaryContainerBrush",
			nameof( StatusDialogViewModel.InfoCount ) ),
		_ => new(
			"\uE7BA", "Warnings", "No warnings recorded.",
			"TertiaryBrush", "TertiaryContainerBrush", "OnTertiaryContainerBrush",
			nameof( StatusDialogViewModel.WarningCount ) ),
	};

	private static Brush ThemeBrush( string key ) => ThemeResources.TryGetBrush<Brush>( key ) ?? NoBrush;

	private Border PillFor( StatusMessage kind ) => kind switch
	{
		StatusMessage.ERROR => ErrorsPill,
		StatusMessage.INFO => InfoPill,
		_ => WarningsPill,
	};

	private void ConfigureLogTables( params ReadOnlySpan<TableView> tables )
	{
		(GridLength Width, string Key, string Header, string Sort)[] cols =
		[
			( new GridLength( 86 ), "StatusTimestampCellTemplate", "Time", "Timestamp" ),
			( new GridLength( 128 ), "StatusActionCellTemplate", "Action", "Status" ),
			( new GridLength( 1, GridUnitType.Star ), "StatusMessageCellTemplate", "Description", "Message" ),
		];
		foreach( TableView table in tables )
		{
			foreach( var (width, key, header, sort) in cols )
			{
				table.Columns.Add( new TableViewTemplateColumn
				{
					Width = width,
					CellTemplate = Resources[ key ] as DataTemplate,
					Header = header,
					SortMemberPath = sort,
				} );
			}
		}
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

	private void UpdateHostButtons()
	{
		bool canDock = !_isDocked && HackApp.HomePage is not null;
		Visibility dockVis = canDock.ToVisibility();
		DockStatusBtn.Visibility = dockVis;
		MiniDockStatusBtn.Visibility = dockVis;
		MiniCloseStatusBtn.Visibility = ( !_isDocked ).ToVisibility();
	}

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

		bool narrow = ActualWidth > 0 && ActualWidth < 1250;
		if( _lastNarrowFooter == narrow )
			return;
		_lastNarrowFooter = narrow;
		StatusMetricsPanel.SetGrid( 0, 0, columnspan: narrow ? 2 : 1 );
		StatusActionsPanel.SetGrid( narrow ? 1 : 0, narrow ? 0 : 1, columnspan: narrow ? 2 : 1 );
	}

	private void SetSubscriptions( bool subscribe )
	{
		ViewModel.OperationCompleted -= OnOperationCompleted;
		ViewModel.PropertyChanged -= ViewModel_PropertyChanged;
		AppComposition.Theme.ThemeChanged -= OnThemeChanged;
		if( !subscribe )
			return;
		ViewModel.OperationCompleted += OnOperationCompleted;
		ViewModel.PropertyChanged += ViewModel_PropertyChanged;
		AppComposition.Theme.ThemeChanged += OnThemeChanged;
	}

	private void OnLoaded( object sender, RoutedEventArgs e )
	{
		ParentWindow = _isDocked ? null : ParentWindow ?? WindowHelper.WindowOf( this );
		SetSubscriptions( true );
		UpdateCategoryPillAccents();
		UpdateDensity();
	}

	private void OnUnloaded( object sender, RoutedEventArgs e )
	{
		SetSubscriptions( false );
		if( _settingsWindow is { } win )
		{
			win.Closed -= OnSettingsWindowClosed;
			_settingsWindow = null;
		}
		HideHoverPopup();
	}

	private void OnThemeChanged()
	{
		_lastWarningsActive = null;
		_lastErrorsActive = null;
		UpdateCategoryPillAccents();
		if( _activeHoverKind is { } kind )
		{
			Brush accent = ThemeBrush( MetaFor( kind ).AccentRole );
			HoverIcon.Foreground = accent;
			HoverCard.BorderBrush = accent;
		}
	}

	private void ViewModel_PropertyChanged( object? sender, PropertyChangedEventArgs e )
	{
		if( e.PropertyName is not ( nameof( StatusDialogViewModel.WarningCount )
			or nameof( StatusDialogViewModel.ErrorCount )
			or nameof( StatusDialogViewModel.InfoCount ) ) )
			return;
		UpdateCategoryPillAccents();
		if( _isMinimal
			&& IsHoverOpen
			&& _activeHoverKind is { } kind
			&& string.Equals( MetaFor( kind ).CountProperty, e.PropertyName, StringComparison.Ordinal ) )
			ShowHoverPopup( kind, PillFor( kind ) );
	}

	private void UpdateCategoryPillAccents()
	{
		UpdatePillAccent(
			WarningsPill, WarningsPillIcon, ViewModel.WarningCount > 0, ref _lastWarningsActive, StatusMessage.WARNING );
		UpdatePillAccent(
			ErrorsPill, ErrorsPillIcon, ViewModel.ErrorCount > 0, ref _lastErrorsActive, StatusMessage.ERROR );
	}

	private static void UpdatePillAccent(
		Border pill,
		FontIcon icon,
		bool active,
		ref bool? lastActive,
		StatusMessage kind )
	{
		if( lastActive == active )
			return;
		lastActive = active;
		CategoryMeta meta = MetaFor( kind );
		pill.BorderBrush = ThemeBrush( active ? meta.ContainerRole : "OutlineVariantBrush" );
		pill.Background = active ? ThemeBrush( meta.ContainerRole ) : null;
		icon.Foreground = ThemeBrush( active ? meta.OnContainerRole : "OnSurfaceVariantBrush" );
	}

	private void ShowHoverPopup( StatusMessage kind, Border anchorPill )
	{
		if( !_isMinimal || XamlRoot is not { } xamlRoot )
			return;
		_hoverCloseTimer?.Stop();
		bool sameOpen = _activeHoverKind == kind && IsHoverOpen;
		_activeHoverKind = kind;

		CategoryMeta meta = MetaFor( kind );
		ObservableRingBuffer<BasicStatusMessage> source = kind switch
		{
			StatusMessage.ERROR => ViewModel.OErrorsOnly,
			StatusMessage.INFO => ViewModel.OInfo,
			_ => ViewModel.OWarnings,
		};

		int take = Math.Min( source.Count, HoverMaxMessages );
		if( HasHoverMessagesChanged( source, take ) )
		{
			_hoverScratch.Clear();
			for( int i = 0; i < take; i++ )
				_hoverScratch.Add( source[ i ] );
			_hoverMessages.ReplaceAll( _hoverScratch );
		}

		if( !sameOpen )
		{
			HoverIcon.Glyph = meta.Glyph;
			Brush accent = ThemeBrush( meta.AccentRole );
			HoverIcon.Foreground = accent;
			HoverCard.BorderBrush = accent;
			HoverEmptyText.Text = meta.EmptyMessage;
		}
		HoverTitle.Text = $"{meta.Title} ({source.Count})";
		int hidden = source.Count - take;
		HoverOverflowText.Text = hidden > 0 ? $"+{hidden} more in full Status Log…" : string.Empty;
		HoverItems.Visibility = ( take > 0 ).ToVisibility();
		HoverEmptyText.Visibility = ( take == 0 ).ToVisibility();
		HoverOverflowText.Visibility = ( hidden > 0 ).ToVisibility();

		if( !sameOpen )
			PresentHoverCard( anchorPill, xamlRoot );
	}

	private void PresentHoverCard( Border anchorPill, XamlRoot xamlRoot )
	{
		StatusHoverPopup.IsOpen = false;
		HoverCard.Measure( new Size( HoverWidth, HoverMaxHeight ) );
		double popupH = Math.Clamp( HoverCard.DesiredSize.Height, HoverMinHeight, HoverMaxHeight );

		if( _isDocked && HackApp.HomePage is { } home )
		{
			StatusHoverPopup.Child = null;
			home.ShowOverlay( HoverCard, anchorPill, HoverWidth, popupH );
			return;
		}

		HackApp.HomePage?.HideOverlay( HoverCard );
		if( !ReferenceEquals( StatusHoverPopup.Child, HoverCard ) )
			StatusHoverPopup.Child = HoverCard;
		StatusHoverPopup.XamlRoot = xamlRoot;
#if WINDOWS
		StatusHoverPopup.ShouldConstrainToRootBounds = false;
#endif
		Point pillInGrid = anchorPill.TransformToVisual( StatusRootGrid ).TransformPoint( default );
		Point pillInWindow = xamlRoot.Content is UIElement rootContent
			? anchorPill.TransformToVisual( rootContent ).TransformPoint( default )
			: pillInGrid;
		double rootW = xamlRoot.Size.Width > 0 ? xamlRoot.Size.Width : ActualWidth;
		var (xOffset, yOffset) = PopupPositioner.ComputeAnchoredOffset(
			pillInGrid, pillInWindow.Y, anchorPill.ActualHeight,
			HoverWidth, popupH, rootW, rightMargin: 24, gapY: 6 );

		StatusHoverPopup.HorizontalOffset = xOffset;
		StatusHoverPopup.VerticalOffset = yOffset;
		StatusHoverPopup.IsOpen = true;
	}

	private void ScheduleHoverClose()
	{
		if( !UiDispatcher.RestartOneShotTimer(
			ref _hoverCloseTimer, DispatcherQueue, HoverCloseDelayMs, HideHoverPopup ) )
			HideHoverPopup();
	}

	private void HideHoverPopup()
	{
		_hoverCloseTimer?.Stop();
		_activeHoverKind = null;
		StatusHoverPopup.IsOpen = false;
		StatusHoverPopup.Child = null;
		HackApp.HomePage?.HideOverlay( HoverCard );
	}

	private bool HasHoverMessagesChanged( ObservableRingBuffer<BasicStatusMessage> source, int take )
	{
		if( _hoverMessages.Count != take )
			return true;
		for( int i = 0; i < take; i++ )
		{
			if( !ReferenceEquals( _hoverMessages[ i ], source[ i ] ) )
				return true;
		}
		return false;
	}

	private void DockStatusBtn_Click( object sender, RoutedEventArgs e ) => AppComposition.Dialogs.DockStatusWindow();

	private void SwitchToMinimalStatus_Click( object sender, RoutedEventArgs e )
		=> AppComposition.Dialogs.SetStatusMinimalMode( true );

	private void OpenFullStatus_Click( object sender, RoutedEventArgs e )
	{
		HideHoverPopup();
		AppComposition.Dialogs.ShowFullStatusWindow();
	}

	private void HoverCard_PointerEntered( object sender, PointerRoutedEventArgs e ) => _hoverCloseTimer?.Stop();

	private void CategoryPill_PointerEntered( object sender, PointerRoutedEventArgs e )
	{
		if( sender is Border { Tag: string tag } pill && Enum.TryParse( tag, out StatusMessage kind ) )
			ShowHoverPopup( kind, pill );
	}

	private void CategoryPill_PointerExited( object sender, PointerRoutedEventArgs e ) => ScheduleHoverClose();

	private void CategoryPill_PointerPressed( object sender, PointerRoutedEventArgs e )
	{
		e.Handled = true;
		HideHoverPopup();
		AppComposition.Dialogs.ShowFullStatusWindow();
	}

	private void OnOperationCompleted()
	{
		if( ViewModel.CanAutoClose )
			CloseImmediately();
	}

	private void CloseImmediately()
	{
		_allowClose = true;
		HideHoverPopup();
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
			if( await ViewModel.ConfirmCloseAsync() )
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

	private async void CmdCloseClick( object sender, RoutedEventArgs arg ) => await CloseWindowAsync();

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
		=> ApplySplit( OperationsRow.ActualHeight, LowerLogsRow.ActualHeight, delta, 180, 100, ( a, b, ratio ) =>
		{
			OperationsRow.Height = a;
			LowerLogsRow.Height = b;
			UIStorage.WorkspaceLayout.StatusTopSplitRatio = ratio;
		} );

	private void StatusVerticalSplitter_DragDelta( double delta )
		=> ApplySplit( InfoLogCol.ActualWidth, ErrorLogCol.ActualWidth, delta, 260, 160, ( a, b, ratio ) =>
		{
			InfoLogCol.Width = a;
			ErrorLogCol.Width = b;
			UIStorage.WorkspaceLayout.StatusLeftSplitRatio = ratio;
		} );

	private static void ApplySplit(
		double firstActual,
		double secondActual,
		double delta,
		double minTotal,
		double minPane,
		Action<GridLength, GridLength, double> apply )
	{
		double total = firstActual + secondActual;
		if( total <= minTotal )
			return;
		double first = Math.Clamp( firstActual + delta, minPane, total - minPane );
		apply(
			new GridLength( first, GridUnitType.Star ),
			new GridLength( Math.Max( minPane, total - first ), GridUnitType.Star ),
			first / total );
	}

	private void StatusSplitter_DragCompleted() => UIStorage.SaveSafe();

	private void CopyDiagnosticsBtn_Click( object sender, RoutedEventArgs e )
	{
		string summary = ViewModel.BuildDiagnosticSummary();
		if( ClipboardHelper.TrySetText( summary, "StatusDialog" ) )
		{
			ViewModel.AddLog( new BasicStatusMessage
			{
				Status = StatusMessage.INFO,
				Message = "Copied diagnostic summary to clipboard.",
			} );
		}
	}
}
