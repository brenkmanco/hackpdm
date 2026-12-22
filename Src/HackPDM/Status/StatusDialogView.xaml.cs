using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading.Tasks;

using HackPDM.Controls;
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

	public static readonly DependencyProperty IsFullModeProperty =
		PageHelpers.RegisterBoolDp<StatusDialogView>( nameof( IsFullMode ), true );

	private static readonly SolidColorBrush NoBrush = new();

	private readonly RangeObservableCollection<BasicStatusMessage> _hoverMessages = [];
	private readonly List<BasicStatusMessage> _hoverScratch = new( HoverMaxMessages );

	private DispatcherQueueTimer? _hoverCloseTimer;
	private StatusMessage? _activeHoverKind;
	private Border? _hoverCard;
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

	public bool IsFullMode {
		get => ( bool )GetValue( IsFullModeProperty );
		private set => SetValue( IsFullModeProperty, value );
	}

	public Window? HostWindow {
		get => ParentWindow;
		set => ParentWindow = value;
	}

	private bool IsHoverOpen => _isDocked
		? _hoverCard is { } hoverCard && hoverCard.Parent is not null
		: StatusHoverPopup?.IsOpen == true;

	public Window? ParentWindow {
		get;
		set {
			if( ReferenceEquals( field, value ) )
				return;
			if( field is not null ) {
				try {
					field.AppWindow.Closing -= AppWindow_Closing;
				} catch { }
			}
			field = value;
			if( field is not null ) {
				_allowClose = false;
				field.AppWindow.Closing += AppWindow_Closing;
			}
		}
	}

	public StatusDialogView()
	{
		_isMinimal = UIStorage.WorkspaceLayout.StatusMinimalMode;
		IsFullMode = !_isMinimal;
		InitializeComponent();
		_hoverCard = HoverCard;
		HoverItems.ItemsSource = _hoverMessages;
		MinimalStatusRoot.Visibility = _isMinimal.ToVisibility();
		WireFullStatusIfLoaded();
		Loaded += OnLoaded;
		Unloaded += OnUnloaded;
		SizeChanged += ( _, _ ) => UpdateDensity();
	}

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
		IsFullMode = !minimal;
		if( !minimal )
			HideHoverPopup();
		if( FullStatusRoot is not null ) {
			FullStatusRoot.Visibility = ( !minimal ).ToVisibility();
			if( !minimal )
				WireFullStatusIfLoaded();
		}
		MinimalStatusRoot.Visibility = minimal.ToVisibility();
		UpdateHostButtons();
		UpdateCategoryPillAccents();
		UpdateDensity();
	}

	private void FullStatusRoot_Loaded( object sender, RoutedEventArgs e )
	{
		WireFullStatusIfLoaded();
		_lastCompactDensity = null;
		_lastNarrowFooter = null;
		UpdateHostButtons();
		UpdateDensity();
	}

	private void WireFullStatusIfLoaded()
	{
		if( FullStatusRoot is null || OperationsTable is null || InfoTable is null || ErrorTable is null )
			return;
		if( OperationsTable.Columns.Count == 0 )
			ConfigureLogTables( OperationsTable, InfoTable, ErrorTable );
		ApplySplitRatios();
	}

	internal Task RequestCloseAsync() => CloseWindowAsync();

	internal bool FocusPrimaryControl()
	{
		Control? target = this.IsFullMode
			? ( this.ViewModel.CanTogglePause && this.FullTogglePauseBtn is { Visibility: Visibility.Visible }
				? this.FullTogglePauseBtn
				: this.ViewModel.IsInProcess && this.FullCancelBtn is not null
					? this.FullCancelBtn
					: this.FullCloseBtn )
			: ( this.ViewModel.CanTogglePause && this.MiniTogglePauseBtn.Visibility == Visibility.Visible
				? this.MiniTogglePauseBtn
				: this.ViewModel.IsInProcess && this.MiniCancelBtn.Visibility == Visibility.Visible
					? this.MiniCancelBtn
					: this.MiniFullLogBtn );
		return target is not null && target.Focus( FocusState.Programmatic );
	}

	private static CategoryMeta MetaFor( StatusMessage kind ) => kind switch {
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

	private static Brush ThemeBrush( string key ) => AppComposition.Theme.TryGetActiveBrush( key ) ?? NoBrush;

	private Border PillFor( StatusMessage kind ) => kind switch {
		StatusMessage.ERROR => ErrorsPill,
		StatusMessage.INFO => InfoPill,
		_ => WarningsPill,
	};

	private static readonly TableColumnSpec[] LogTableCols =
	[
		new( "Time", "StatusTimestampCellTemplate", 86, SortMemberPath: "Timestamp" ),
		new( "Action", "StatusActionCellTemplate", 128, SortMemberPath: "Status" ),
		new( "Description", "StatusMessageCellTemplate", SortMemberPath: "Message" ),
	];

	private void ConfigureLogTables( params ReadOnlySpan<TableView> tables )
	{
		foreach( TableView table in tables )
			TableColumns.Populate( table, null, LogTableCols );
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
		DockStatusBtn?.Visibility = dockVis;
		MiniDockStatusBtn.Visibility = dockVis;
		MiniCloseStatusBtn.Visibility = ( !_isDocked ).ToVisibility();
	}

	private void UpdateDensity()
	{
		if( _isMinimal || FullStatusRoot is null )
			return;
		bool compact = ActualHeight > 0 && ActualHeight < 340;
		if( _lastCompactDensity != compact ) {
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
		if( _settingsWindow is { } win ) {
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
		if( _activeHoverKind is { } kind ) {
			Brush accent = ThemeBrush( MetaFor( kind ).AccentRole );
			HoverIcon.Foreground = accent;
			if( _hoverCard is { } hoverCard )
				hoverCard.BorderBrush = accent;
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
			WarningsPill, WarningsPillIcon, WarningsPillText, ViewModel.WarningCount > 0, ref _lastWarningsActive, StatusMessage.WARNING );
		UpdatePillAccent(
			ErrorsPill, ErrorsPillIcon, ErrorsPillText, ViewModel.ErrorCount > 0, ref _lastErrorsActive, StatusMessage.ERROR );
	}

	private static void UpdatePillAccent(
		Border pill,
		FontIcon icon,
		TextBlock label,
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
		label.Foreground = ThemeBrush( active ? meta.OnContainerRole : "OnSurfaceBrush" );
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
		if( HasHoverMessagesChanged( source, take ) ) {
			_hoverScratch.Clear();
			for( int i = 0; i < take; i++ )
				_hoverScratch.Add( source[ i ] );
			_hoverMessages.ReplaceAll( _hoverScratch );
		}

		if( !sameOpen ) {
			HoverIcon.Glyph = meta.Glyph;
			Brush accent = ThemeBrush( meta.AccentRole );
			HoverIcon.Foreground = accent;
			if( _hoverCard is { } hoverCard )
				hoverCard.BorderBrush = accent;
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
		if( this.StatusHoverPopup is not { } popup || this._hoverCard is not { } hoverCard ) {
			return;
		}
		popup.IsOpen = false;

		if( this._isDocked && HackApp.HomePage is { } home ) {
			double dockedH = MeasureHoverCardHeight( hoverCard );
			popup.Child = null;
			home.ShowOverlay( hoverCard, anchorPill, HoverWidth, dockedH );
			return;
		}

		HackApp.HomePage?.HideOverlay( hoverCard );
		if( !ReferenceEquals( popup.Child, hoverCard ) ) {
			popup.Child = hoverCard;
		}
#if WINDOWS
		popup.ShouldConstrainToRootBounds = false;
#endif
		double popupH = MeasureHoverCardHeight( hoverCard );

		Point pillInGrid;
		Point pillInWindow;
		try {
			pillInGrid = anchorPill.TransformToVisual( this.StatusRootGrid ).TransformPoint( default );
			pillInWindow = xamlRoot.Content is UIElement rootContent
				? anchorPill.TransformToVisual( rootContent ).TransformPoint( default )
				: pillInGrid;
		} catch( Exception ex ) {
			HackLogger.Debug( "StatusDialog", $"Could not compute hover popup position: {ex.Message}", ex );
			return;
		}

		double rootW = xamlRoot.Size.Width > 0 ? xamlRoot.Size.Width : this.ActualWidth;
		(double xOffset, double yOffset) = PopupPositioner.ComputeAnchoredOffset(
			pillInGrid, pillInWindow.Y, anchorPill.ActualHeight,
			HoverWidth, popupH, rootW, rightMargin: 24, gapY: 6 );

		popup.HorizontalOffset = xOffset;
		popup.VerticalOffset = yOffset;
		popup.IsOpen = true;
	}

	private static double MeasureHoverCardHeight( Border hoverCard )
	{
		try {
			hoverCard.Measure( new Size( HoverWidth, HoverMaxHeight ) );
			double desired = hoverCard.DesiredSize.Height;
			return double.IsFinite( desired ) && desired > 0
				? Math.Clamp( desired, HoverMinHeight, HoverMaxHeight )
				: HoverMinHeight;
		} catch {
			return HoverMinHeight;
		}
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
		if( StatusHoverPopup is { } popup ) {
			popup.IsOpen = false;
			popup.Child = null;
		}
		if( _hoverCard is { } hoverCard )
			HackApp.HomePage?.HideOverlay( hoverCard );
	}

	private bool HasHoverMessagesChanged( ObservableRingBuffer<BasicStatusMessage> source, int take )
	{
		if( _hoverMessages.Count != take )
			return true;
		for( int i = 0; i < take; i++ ) {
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
		try {
			if( await ViewModel.ConfirmCloseAsync() )
				CloseImmediately();
		} catch( Exception ex ) {
			HackLogger.Warn( "StatusDialog", $"Closing status window failed: {ex.Message}", ex );
		} finally {
			_isClosing = false;
		}
	}

	private async void CmdCloseClick( object sender, RoutedEventArgs arg ) => await CloseWindowAsync();

	private void StatusSettings_Click( object sender, RoutedEventArgs arg )
	{
		if( ViewModel.IsOperationLocked )
			return;
		if( _settingsWindow is { } open ) {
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
		try {
			if( _allowClose || _isDocked || ParentWindow is not { } parent || !ReferenceEquals( parent.AppWindow, sender ) )
				return;
			object? hosted = ( parent.Content as Frame )?.Content ?? parent.Content;
			if( !ReferenceEquals( hosted, this ) || !ViewModel.IsInProcess )
				return;
			args.Cancel = true;
			await CloseWindowAsync();
		} catch( Exception ex ) {
			HackLogger.Warn( "StatusDialog", $"AppWindow closing handler failed: {ex.Message}", ex );
		}
	}

	private void StatusHorizontalSplitter_DragDelta( double delta )
		=> ApplySplit( OperationsRow.ActualHeight, LowerLogsRow.ActualHeight, delta, 180, 100, ( a, b, ratio ) => {
			OperationsRow.Height = a;
			LowerLogsRow.Height = b;
			UIStorage.WorkspaceLayout.StatusTopSplitRatio = ratio;
		} );

	private void StatusVerticalSplitter_DragDelta( double delta )
		=> ApplySplit( InfoLogCol.ActualWidth, ErrorLogCol.ActualWidth, delta, 260, 160, ( a, b, ratio ) => {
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
		if( ClipboardHelper.TrySetText( summary, "StatusDialog" ) ) {
			ViewModel.AddLog( new BasicStatusMessage {
				Status = StatusMessage.INFO,
				Message = "Copied diagnostic summary to clipboard.",
			} );
		}
	}
}