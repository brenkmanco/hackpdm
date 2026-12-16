using System;
using System.Collections.Generic;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;
using HackPDM.Core.Pdm;
using HackPDM.Dialogs;
using HackPDM.FileManager;
using HackPDM.Graph;
using HackPDM.Infrastructure;
using HackPDM.Login;
using HackPDM.Search;
using HackPDM.Settings;
using HackPDM.Status;
using HackPDM.Storage;
using HackPDM.Windowing;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.System;

namespace HackPDM.Shell;

public interface INavigationService
{
	void NavigateTo( NavigatePageMenu page );
}

internal enum DockPanelKind { Status, Search }

/// <summary>Navigation through the home page's menu. Does nothing until the home page exists.</summary>
public sealed class NavigationService : INavigationService
{
	private WeakReference<HomeView>? _home;

	internal void Attach( HomeView home ) => _home = new( home );

	public void NavigateTo( NavigatePageMenu page )
	{
		if( _home is not null && _home.TryGetTarget( out HomeView? home ) )
			home.Select( page );
	}
}

/// <summary>Main shell hosting navigation rail, content frame, docked Search/Status drawers, and overlays.</summary>
public sealed partial class HomeView : Page
{
	private readonly record struct NavIconTint(
		SolidColorBrush DarkUnselected, SolidColorBrush DarkSelected,
		SolidColorBrush LightUnselected, SolidColorBrush LightSelected );

	private sealed record PageSpec(
		NavigatePageMenu Menu, Type Page, string Config, int Order,
		string RailName, string Glyph, string Label, string Tip, NavIconTint Tint, bool Bottom = false );

	private static NavIconTint CreateTint( uint darkUnsel, uint darkSel, uint lightUnsel, uint lightSel )
		=> new( new( UiColors.ToUiColor( darkUnsel ) ), new( UiColors.ToUiColor( darkSel ) ),
			new( UiColors.ToUiColor( lightUnsel ) ), new( UiColors.ToUiColor( lightSel ) ) );

	private static readonly NavIconTint FilesTint    = CreateTint( 0xFF_DFB45E, 0xFF_F5CC72, 0xFF_9A6910, 0xFF_7E5306 );
	private static readonly NavIconTint GraphTint    = CreateTint( 0xFF_66C4C8, 0xFF_82E0E4, 0xFF_157880, 0xFF_0C6068 );
	private static readonly NavIconTint ProfilesTint = CreateTint( 0xFF_B59EE8, 0xFF_CCB8FA, 0xFF_674DA6, 0xFF_51388E );
	private static readonly NavIconTint ConfigsTint  = CreateTint( 0xFF_E09775, 0xFF_F4AF8E, 0xFF_A65632, 0xFF_8A4220 );
	private static readonly NavIconTint SearchTint   = CreateTint( 0xFF_7AB6F2, 0xFF_9ACEFF, 0xFF_2165AA, 0xFF_15508E );
	private static readonly NavIconTint StatusTint   = CreateTint( 0xFF_6DCA8D, 0xFF_88E2A6, 0xFF_1F7C45, 0xFF_146434 );
	private static readonly NavIconTint SettingsTint = CreateTint( 0xFF_A8B6C8, 0xFF_C6D4E6, 0xFF_526176, 0xFF_3C4A5D );

	private const int MinimalSearchMinWidth = 960;
	private const int FullSearchMinWidth = 1120;
	private const int FullStatusMinHeight = 720;
	private const double MinSearchDrawerWidth = 340;
	private const double MaxSearchDrawerWidth = 760;
	private const double MinStatusDrawerHeight = 160;
	private const double MaxStatusDrawerHeight = 560;
	private static readonly TimeSpan ResizeWaitTimeout = TimeSpan.FromMilliseconds( 250 );

	private static readonly PageSpec[] PageSpecs =
	[
		new( NavigatePageMenu.HackFileManager, typeof( HackFileManagerView ), WindowHelper.Presets.HackFileManager, 0,
			"FilesRailItem", "\uE8B7", "Files", "Hack File Manager (Ctrl+1)", FilesTint ),
		new( NavigatePageMenu.DependencyGraph, typeof( DependencyGraphView ), WindowHelper.Presets.DependencyGraph, 1,
			"GraphRailItem", "\uE71D", "Graph", "Dependency Graph (Ctrl+2)", GraphTint ),
		new( NavigatePageMenu.ProfileManager, typeof( ProfileManagerView ), WindowHelper.Presets.ProfileManager, 2,
			"ProfilesRailItem", "\uE77B", "Profiles", "Profile Manager (Ctrl+3)", ProfilesTint ),
		new( NavigatePageMenu.Configuration, typeof( ConfigurationView ), WindowHelper.Presets.ConfigSettings, 3,
			"ConfigsRailItem", "\uE9E9", "Configs", "Server & Folder Configurations (Ctrl+4)", ConfigsTint ),
		new( NavigatePageMenu.Settings, typeof( ApplicationSettingsView ), WindowHelper.Presets.AppSettings, 4,
			"SettingsRailItem", "\uE713", "Settings", "Settings", SettingsTint, Bottom: true ),
	];

	private readonly IDisposable _layoutCaptureRegistration;
	private readonly OperationLockGate _uiLockGate;
	private readonly List<NavRailItem> _pageRailItems = [];
	private readonly List<(NavRailItem Item, NavIconTint Tint)> _tintedRailItems = [];
	private NavRailItem? _searchRailItem;
	private NavRailItem? _statusRailItem;
	private NavigatePageMenu _currentMenu = NavigatePageMenu.ProfileManager;
	private ColumnDefinition? _searchColumn;
	private int _navigationRequest;
	private bool _isUiLocked;
	private bool _initialNavScheduled;
	private FrameworkElement? _overlayElement;
	private FrameworkElement? _overlayAnchor;
	private double _overlayWidth;
	private double _overlayFallbackHeight;

	public HomeView()
	{
		InitializeComponent();
		BuildNavRail();
		BuildDrawerActionBars();
		AppComposition.Navigation.Attach( this );
		AppComposition.Theme.ThemeChanged += ApplyNavIconTints;
		_layoutCaptureRegistration = WindowStateTracker.RegisterLayoutCapture( CaptureLayoutState );
		_uiLockGate = new OperationLockGate( AppComposition.OperationLock, ApplyUiLockState );
		_uiLockGate.Attach();
		NavFrame.Navigated += ( _, _ ) => {
			UpdateRailBackButtonEnabled();
			AccessibilityService.ApplyToElement( NavFrame.Content as FrameworkElement );
		};
		Loaded += HomeView_Loaded;
		Unloaded += HomeView_Unloaded;
		ArrangeSearchDrawer();
		ApplyUiLockState();
	}

	internal NavigatePageMenu CurrentMenu => _currentMenu;
	internal static Type PageTypeOf( NavigatePageMenu page ) => FindSpec( page )!.Page;
	internal Frame ContentFrame => NavFrame;
	internal StatusDialogView? StatusPage => DockedStatusHost.Content as StatusDialogView;
	internal SearchOdooView? SearchPage => DockedSearchHost.Content as SearchOdooView;
	internal bool IsStatusDrawerOpen => DockedStatusDrawer.Visibility == Visibility.Visible;
	internal bool IsSearchDrawerOpen => DockedSearchDrawer.Visibility == Visibility.Visible;
	internal bool IsMainUiLocked => _isUiLocked;

	private static bool IsSessionActive => AppComposition.Session.IsLoggedIn && !AppComposition.Session.IsVersionMismatch;

	internal void Select( NavigatePageMenu page )
	{
		NavigatePageMenu resolved = FindSpec( page ) is not null ? page : NavigatePageMenu.ProfileManager;
		SetRailSelection( resolved );
		Show( resolved );
	}

	internal void CaptureLayoutState() => ( NavFrame.Content as HackFileManagerView )?.CaptureLayoutState();
	internal void GoBack() => _ = GoBackAsync();

	internal async Task GoBackAsync()
	{
		try {
			PruneStaleBackStack( IsSessionActive );
			if( !NavFrame.CanGoBack ) {
				UpdateRailBackButtonEnabled();
				return;
			}
			int request = ++_navigationRequest;
			NavFrame.GoBack();
			UpdateRailBackButtonEnabled();

			Type? current = NavFrame.CurrentSourcePageType;
			string? targetConfig = SyncSelectionForPage( current );
			await UiDispatcher.YieldSliceAsync();
			if( request != _navigationRequest )
				return;
			if( targetConfig is not null && !await ApplyPresetAndWaitResizeAsync( targetConfig, request ) )
				return;
			if( current != typeof( NotLoggedInView ) )
				NavigationTransitions.Play( NavFrame.Content, NavigationSlideAxis.Right );
		} catch( Exception ex ) {
			HackLogger.Error( "Shell", $"Navigating back failed: {ex.Message}", ex );
		}
	}

	internal bool IsDrawerOpen( DockPanelKind kind )
		=> kind == DockPanelKind.Status ? IsStatusDrawerOpen : IsSearchDrawerOpen;

	internal void ShowDrawer( DockPanelKind kind, IDockablePanel page )
	{
		if( kind == DockPanelKind.Search && AppComposition.Session.IsVersionMismatch )
			return;
		if( page is SearchOdooView search )
			search.StoreWindowInstance( null );
		else if( page is StatusDialogView status )
			status.ParentWindow = null;

		var (host, drawer, minimal) = DrawerTarget( kind );
		page.SetHostMode( isDocked: true );
		page.SetMinimalMode( minimal );
		if( !ReferenceEquals( host.Content, page ) )
			host.Content = page;
		drawer.Visibility = Visibility.Visible;
		SetDrawerRailSelected( kind, true );
		RefreshDrawer( kind );
		if( kind == DockPanelKind.Status
			&& this._isUiLocked
			&& UiLockPolicy.ShouldActivateWindowOnStatusShow( MessageBox.OpenDialogs.Count > 0 )
			&& this.XamlRoot is { } root
			&& page is StatusDialogView statusView ) {
			DependencyObject? focused = FocusManager.GetFocusedElement( root ) as DependencyObject;
			if( !UiLockCoordinator.IsDescendantOf( focused, this.DockedStatusDrawer ) )
				statusView.FocusPrimaryControl();
		}
	}

	internal void HideDrawerImmediate( DockPanelKind kind )
	{
		SetDrawerRailSelected( kind, false );
		if( kind == DockPanelKind.Search ) {
			DockedSearchDrawer.Visibility = Visibility.Collapsed;
			SearchSplitter.Visibility = Visibility.Collapsed;
			ArrangeSearchDrawer();
			return;
		}
		bool refocusStatusRail = this._isUiLocked
			&& this.XamlRoot is { } root
			&& FocusManager.GetFocusedElement( root ) is DependencyObject focused
			&& ( UiLockCoordinator.IsDescendantOf( focused, this.DockedStatusDrawer )
				|| UiLockCoordinator.IsDescendantOf( focused, this.ShellOverlayCanvas ) );
		HideOverlay( _overlayElement );
		ShellOverlayCanvas.Children.Clear();
		DockedStatusDrawer.Visibility = Visibility.Collapsed;
		StatusSplitter.Visibility = Visibility.Collapsed;
		StatusDrawerRow.Height = new GridLength( 0 );
		if( refocusStatusRail )
			this._statusRailItem?.Focus( FocusState.Programmatic );
	}

	internal TPage? TakeDrawerPageForDetach<TPage>( DockPanelKind kind ) where TPage : class
	{
		ContentControl host = DrawerTarget( kind ).Host;
		TPage? page = host.Content as TPage;
		host.Content = null;
		HideDrawerImmediate( kind );
		return page;
	}

	internal void RefreshDrawer( DockPanelKind kind )
	{
		if( kind == DockPanelKind.Status )
			ApplyStatusDrawerMode();
		else
			ArrangeSearchDrawer();
	}

	internal void ShowOverlay( FrameworkElement element, FrameworkElement anchor, double width, double height )
	{
		if( !ReferenceEquals( _overlayElement, element ) ) {
			if( _overlayElement is not null )
				_overlayElement.SizeChanged -= OverlayElement_SizeChanged;
			_overlayElement = element;
			element.SizeChanged += OverlayElement_SizeChanged;
		}
		_overlayAnchor = anchor;
		_overlayWidth = width;
		_overlayFallbackHeight = height;

		if( !ShellOverlayCanvas.Children.Contains( element ) )
			ShellOverlayCanvas.Children.Add( element );
		element.Measure( new Size( width, 420 ) );
		RepositionOverlay();
	}

	internal void HideOverlay( FrameworkElement? element )
	{
		if( element is null )
			return;
		if( ReferenceEquals( _overlayElement, element ) ) {
			element.SizeChanged -= OverlayElement_SizeChanged;
			_overlayElement = null;
			_overlayAnchor = null;
		}
		ShellOverlayCanvas.Children.Remove( element );
	}

	private static PageSpec? FindSpec( NavigatePageMenu menu ) => Array.Find( PageSpecs, s => s.Menu == menu );

	private (ContentControl Host, Border Drawer, bool Minimal) DrawerTarget( DockPanelKind kind )
		=> kind == DockPanelKind.Status
			? (DockedStatusHost, DockedStatusDrawer, UIStorage.WorkspaceLayout.StatusMinimalMode)
			: (DockedSearchHost, DockedSearchDrawer, UIStorage.WorkspaceLayout.SearchMinimalMode);

	private void BuildNavRail()
	{
		foreach( PageSpec s in PageSpecs ) {
			if( !s.Bottom )
				AddRail( s.RailName, s.Glyph, s.Label, s.Menu.ToString(), s.Tip, s.Tint, () => { if( !_isUiLocked ) Select( s.Menu ); }, false );
		}
		_searchRailItem = AddRail(
			"SearchRailItem", "\uE721", "Search", null, "Toggle Search Vault Panel (Ctrl+F)", SearchTint,
			() => { if( !_isUiLocked ) AppComposition.Dialogs.ToggleSearchWindow(); }, false );
		_statusRailItem = AddRail(
			"StatusRailItem", "\uE9D9", "Status", null, "Toggle Status Log Panel (Alt+S)", StatusTint,
			() => AppComposition.Dialogs.ToggleStatusWindow(), false );
		PageSpec bottom = PageSpecs[ ^1 ];
		AddRail(
			bottom.RailName, bottom.Glyph, bottom.Label, bottom.Menu.ToString(), bottom.Tip, bottom.Tint,
			() => { if( !_isUiLocked ) Select( bottom.Menu ); }, true );
		ApplyNavIconTints();

		NavRailItem AddRail(
			string name, string glyph, string label, string? tag, string tip, NavIconTint tint, Action click, bool isBottom )
		{
			NavRailItem item = new() { Name = name, Glyph = glyph, Label = label, Tag = tag };
			ToolTipService.SetToolTip( item, tip );
			item.Click += ( _, _ ) => click();
			_tintedRailItems.Add( (item, tint) );
			if( tag is not null )
				_pageRailItems.Add( item );
			if( isBottom ) {
				Grid.SetRow( item, 2 );
				NavRail.Children.Add( item );
			} else {
				NavRailItemsPanel.Children.Add( item );
			}
			return item;
		}
	}

	private void ApplyNavIconTints()
	{
		bool isDark = AppComposition.Theme.IsDarkActive;
		bool highContrast = AppComposition.Theme.HighContrastText;
		foreach( (NavRailItem item, NavIconTint tint) in _tintedRailItems ) {
			SolidColorBrush selected = isDark ? tint.DarkSelected : tint.LightSelected;
			item.IconForeground = highContrast ? selected : ( isDark ? tint.DarkUnselected : tint.LightUnselected );
			item.SelectedIconForeground = selected;
		}
		SearchDrawerIcon.Foreground = isDark ? SearchTint.DarkSelected : SearchTint.LightSelected;
		StatusDrawerIcon.Foreground = isDark ? StatusTint.DarkSelected : StatusTint.LightSelected;
	}

	private void SetDrawerRailSelected( DockPanelKind kind, bool selected )
	{
		if( ( kind == DockPanelKind.Status ? _statusRailItem : _searchRailItem ) is { } item )
			item.IsSelected = selected;
	}

	private void BuildDrawerActionBars()
	{
		var d = AppComposition.Dialogs;
		Style? style = Application.Current.Resources.TryGetValue( "PaneIconButtonStyle", out object? s )
			? s as Style
			: null;

		AddBar( SearchHeaderActions, MiniSearchHostActions,
			"Switch to minimal search bar", () => d.SetSearchMinimalMode( true ),
			"Detach Search into separate window", d.DetachSearchWindow,
			"Close Search", d.CloseSearchWindow,
			("\uE8AB", "Move Search Left or Right", SwapSearchSide) );
		AddBar( StatusHeaderActions, MiniStatusHostActions,
			"Switch to minimal status category bar", () => d.SetStatusMinimalMode( true ),
			"Detach Status Log into separate window", d.DetachStatusWindow,
			"Hide Status Log", CloseStatusDrawer );

		void AddBar(
			StackPanel full, StackPanel mini, string minTip, Action onMin,
			string detachTip, Action onDetach, string closeLabel, Action onClose,
			(string Glyph, string Tip, Action Click)? extra = null )
		{
			AddBtn( full, "\uE73F", 13, minTip, onMin );
			if( extra is var (g, tip, click) )
				AddBtn( full, g, 13, tip, click );
			AddBtn( full, "\uE8A7", 13, detachTip, onDetach );
			AddBtn( full, "\uE711", 14, $"{closeLabel} panel", onClose );
			AddBtn( mini, "\uE8A7", 13, detachTip, onDetach );
			AddBtn( mini, "\uE711", 14, $"{closeLabel} bar", onClose );
		}

		void AddBtn( StackPanel panel, string glyph, double size, string tip, Action click )
		{
			Button btn = new() { Style = style, Content = new FontIcon { FontSize = size, Glyph = glyph } };
			ToolTipService.SetToolTip( btn, tip );
			btn.Click += ( _, _ ) => click();
			panel.Children.Add( btn );
		}
	}

	private void HomeView_Loaded( object sender, RoutedEventArgs e )
	{
		_uiLockGate.Attach();
		ApplyUiLockState();
		if( _initialNavScheduled || NavFrame.Content is not null )
			return;
		_initialNavScheduled = true;
		if( DispatcherQueue is { } dq ) {
			dq.TryEnqueue( Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => {
				if( IsLoaded && NavFrame.Content is null )
					Select( NavigatePageMenu.ProfileManager );
			} );
		} else {
			Select( NavigatePageMenu.ProfileManager );
		}
	}

	private void HomeView_Unloaded( object sender, RoutedEventArgs e )
	{
		_uiLockGate.Detach();
		AppComposition.Theme.ThemeChanged -= ApplyNavIconTints;
		_layoutCaptureRegistration.Dispose();
		HideOverlay( _overlayElement );
		ShellOverlayCanvas.Children.Clear();
	}

	private void ApplyUiLockState()
	{
		bool locked = AppComposition.OperationLock.IsLocked;
		string? activeOp = AppComposition.OperationLock.ActiveOperation;
		bool newlyLocked = locked && !_isUiLocked;
		_isUiLocked = locked;

		MainUiLockHost.IsEnabled = !locked;
		MainUiLockHost.IsHitTestVisible = !locked;
		MainUiLockOverlay.Visibility = locked.ToVisibility();
		ToolTipService.SetToolTip( MainUiLockOverlay, locked ? UiLockRules.FormatLockTooltip( activeOp ) : null );

		UpdateRailBackButtonEnabled();
		RailBackButton.IsHitTestVisible = !locked;

		bool nonStatusRailEnabled = UiLockRules.IsNavRailItemEnabled( locked, isStatusItem: false );
		foreach( NavRailItem item in _pageRailItems ) {
			item.IsEnabled = nonStatusRailEnabled;
			item.IsHitTestVisible = nonStatusRailEnabled;
		}
		if( _searchRailItem is not null ) {
			_searchRailItem.IsEnabled = nonStatusRailEnabled;
			_searchRailItem.IsHitTestVisible = nonStatusRailEnabled;
		}
		if( _statusRailItem is not null ) {
			bool statusRailEnabled = UiLockRules.IsNavRailItemEnabled( locked, isStatusItem: true );
			_statusRailItem.IsEnabled = statusRailEnabled;
			_statusRailItem.IsHitTestVisible = statusRailEnabled;
		}

		if( newlyLocked ) {
			UiLockCoordinator.CloseOpenPopups( XamlRoot, exemptSubtree: DockedStatusDrawer );
			EvictFocusFromLockedUi();
		}
	}

	private void UpdateRailBackButtonEnabled()
		=> RailBackButton.IsEnabled = UiLockRules.IsNavRailItemEnabled(
			_isUiLocked, isStatusItem: false, baseEnabled: NavFrame.CanGoBack );

	private void EvictFocusFromLockedUi()
	{
		if( XamlRoot is not { } root )
			return;
		try {
			DependencyObject? focused = FocusManager.GetFocusedElement( root ) as DependencyObject;
			bool shouldEvict = UiLockPolicy.ShouldEvictFocus(
				hasFocusedElement: focused is not null,
				isFocusedOnStatusRail: ReferenceEquals( focused, _statusRailItem ),
				isFocusedInStatusDrawer: UiLockCoordinator.IsDescendantOf( focused, DockedStatusDrawer ),
				isFocusedInShellOverlay: UiLockCoordinator.IsDescendantOf( focused, ShellOverlayCanvas ) );
			if( shouldEvict )
				this.FocusUnlockedShellControl();
		} catch { }
	}

	private void FocusUnlockedShellControl()
	{
		ShellFocusTarget target = UiLockPolicy.ResolveLockedFocusTarget(
			isStatusDrawerOpen: this.IsStatusDrawerOpen,
			hasStatusDrawerTarget: this.StatusPage is not null,
			hasStatusRailItem: this._statusRailItem is not null );
		if( target == ShellFocusTarget.StatusDrawer && this.StatusPage?.FocusPrimaryControl() == true )
			return;
		if( target != ShellFocusTarget.None )
			this._statusRailItem?.Focus( FocusState.Programmatic );
	}

	private void MainUiLockHost_PreviewKeyDown( object sender, KeyRoutedEventArgs e )
	{
		ShellShortcutKind shortcut = IsToggleStatusShortcut( e.Key ) ? ShellShortcutKind.ToggleStatus : ShellShortcutKind.None;
		if( !UiLockRules.IsMainHostInputAllowed( shortcut, _isUiLocked ) )
			e.Handled = true;
	}

	private void MainUiLockHost_PreviewKeyUp( object sender, KeyRoutedEventArgs e )
	{
		ShellShortcutKind shortcut = IsToggleStatusShortcut( e.Key ) ? ShellShortcutKind.ToggleStatus : ShellShortcutKind.None;
		if( !UiLockRules.IsMainHostInputAllowed( shortcut, _isUiLocked ) )
			e.Handled = true;
	}

	private void MainUiLockHost_ContextRequested( UIElement sender, ContextRequestedEventArgs e )
	{
		if( _isUiLocked )
			e.Handled = true;
	}

	private void MainUiLockHost_GettingFocus( UIElement sender, GettingFocusEventArgs e )
	{
		if( _isUiLocked )
			e.TryCancel();
	}

	private void MainUiLockOverlay_SwallowPointer( object sender, PointerRoutedEventArgs e ) => e.Handled = true;
	private void MainUiLockOverlay_SwallowTapped( object sender, TappedRoutedEventArgs e ) => e.Handled = true;
	private void MainUiLockOverlay_SwallowDoubleTapped( object sender, DoubleTappedRoutedEventArgs e ) => e.Handled = true;
	private void MainUiLockOverlay_SwallowRightTapped( object sender, RightTappedRoutedEventArgs e ) => e.Handled = true;
	private void MainUiLockOverlay_SwallowHolding( object sender, HoldingRoutedEventArgs e ) => e.Handled = true;
	private void MainUiLockOverlay_SwallowContextRequested( UIElement sender, ContextRequestedEventArgs e ) => e.Handled = true;

	private void MainUiLockOverlay_SwallowDrag( object sender, DragEventArgs e )
	{
		e.AcceptedOperation = DataPackageOperation.None;
		e.Handled = true;
	}

	private void SetRailSelection( NavigatePageMenu? page )
	{
		string? targetTag = page?.ToString();
		foreach( NavRailItem item in _pageRailItems ) {
			item.IsSelected = targetTag is not null
				&& string.Equals( item.Tag as string, targetTag, StringComparison.Ordinal );
		}
	}

	private string? SyncSelectionForPage( Type? pageType )
	{
		if( pageType == typeof( NotLoggedInView ) ) {
			( NavFrame.Content as NotLoggedInView )?.RefreshMessage();
			SetRailSelection( null );
			return WindowHelper.Presets.NotLoggedIn;
		}
		if( Array.Find( PageSpecs, s => s.Page == pageType ) is not { } spec )
			return null;
		_currentMenu = spec.Menu;
		SetRailSelection( spec.Menu );
		return spec.Config;
	}

	private void RailBack_Click( object sender, RoutedEventArgs e )
	{
		if( !_isUiLocked )
			_ = GoBackAsync();
	}

	private void Show( NavigatePageMenu page )
	{
		if( AppComposition.Session.IsVersionMismatch )
			AppComposition.Dialogs.CloseSearchWindow();

		bool blocked = ( AppComposition.Session.IsVersionMismatch
				&& page is not ( NavigatePageMenu.ProfileManager
					or NavigatePageMenu.Configuration or NavigatePageMenu.Settings ) )
			|| ( !AppComposition.Session.IsLoggedIn
				&& page is NavigatePageMenu.HackFileManager or NavigatePageMenu.DependencyGraph );
		if( blocked ) {
			Navigate( typeof( NotLoggedInView ), WindowHelper.Presets.NotLoggedIn, page, NavigationSlideAxis.Up );
			return;
		}
		PageSpec spec = FindSpec( page )!;
		Navigate( spec.Page, spec.Config, page, ChooseSlideDirection( _currentMenu, page ) );
	}

	private static NavigationSlideAxis ChooseSlideDirection( NavigatePageMenu from, NavigatePageMenu to )
	{
		if( from == to )
			return NavigationSlideAxis.Up;
		if( from == NavigatePageMenu.ProfileManager
			&& to is NavigatePageMenu.HackFileManager or NavigatePageMenu.DependencyGraph )
			return NavigationSlideAxis.Left;
		if( FindSpec( from ) is { } f && FindSpec( to ) is { } t )
			return t.Order > f.Order ? NavigationSlideAxis.Up : NavigationSlideAxis.Down;
		return NavigationSlideAxis.Up;
	}

	private async void Navigate( Type page, string config, NavigatePageMenu menu, NavigationSlideAxis slide )
	{
		try {
			int request = ++_navigationRequest;
			if( NavFrame.CurrentSourcePageType == page ) {
				if( HackApp.Window is { } win )
					ApplyWindowPreset( win, config );
				( NavFrame.Content as NotLoggedInView )?.RefreshMessage();
				return;
			}
			if( !await ApplyPresetAndWaitResizeAsync( config, request ) || NavFrame.CurrentSourcePageType == page )
				return;

			bool firstPage = NavFrame.Content is null;
			if( !firstPage ) {
				await UiDispatcher.YieldSliceAsync();
				if( request != _navigationRequest || NavFrame.CurrentSourcePageType == page )
					return;
			}
			_currentMenu = menu;
			NavFrame.Navigate( page, null, new SuppressNavigationTransitionInfo() );
			if( !firstPage )
				NavigationTransitions.Play( NavFrame.Content, slide );
			PruneStaleBackStack( IsSessionActive );
			UpdateRailBackButtonEnabled();
		} catch( Exception ex ) {
			HackLogger.Error( "Shell", $"Navigation to '{page.Name}' failed: {ex.Message}", ex );
		}
	}

	private async Task<bool> ApplyPresetAndWaitResizeAsync( string config, int request )
	{
		if( HackApp.Window is not { } window || !ApplyWindowPreset( window, config ) )
			return true;
		TaskCompletionSource changed = new( TaskCreationOptions.RunContinuationsAsynchronously );
		void OnSizeChanged( object s, WindowSizeChangedEventArgs e ) => changed.TrySetResult();
		window.SizeChanged += OnSizeChanged;
		try {
			await Task.WhenAny( changed.Task, Task.Delay( ResizeWaitTimeout ) );
		} finally {
			window.SizeChanged -= OnSizeChanged;
		}
		return request == _navigationRequest;
	}

	private bool ApplyWindowPreset( Window window, string config )
	{
		int minW = !IsSearchDrawerOpen ? 0
			: UIStorage.WorkspaceLayout.SearchMinimalMode ? MinimalSearchMinWidth : FullSearchMinWidth;
		int minH = IsStatusDrawerOpen && !UIStorage.WorkspaceLayout.StatusMinimalMode ? FullStatusMinHeight : 0;
		return WindowHelper.SwitchMainWindowPage( window, config, minW, minH );
	}

	private void PruneStaleBackStack( bool isLoggedIn )
	{
		for( int i = NavFrame.BackStack.Count - 1; i >= 0; i-- ) {
			Type t = NavFrame.BackStack[ i ].SourcePageType;
			bool stale = isLoggedIn
				? t == typeof( NotLoggedInView )
				: t == typeof( HackFileManagerView ) || t == typeof( DependencyGraphView );
			if( stale )
				NavFrame.BackStack.RemoveAt( i );
		}
	}

	private void HomeView_PreviewKeyDown( object sender, KeyRoutedEventArgs e )
	{
		if( IsToggleStatusShortcut( e.Key ) ) {
			e.Handled = true;
			if( UiLockRules.IsShortcutAllowed( ShellShortcutKind.ToggleStatus, _isUiLocked ) )
				AppComposition.Dialogs.ToggleStatusWindow();
			return;
		}
		if( !_isUiLocked )
			return;
		bool ctrl = KeyboardHelper.IsDown( VirtualKey.Control );
		bool alt = KeyboardHelper.IsDown( VirtualKey.Menu );
		if( ( alt && e.Key == VirtualKey.Left )
			|| ( ctrl && ( e.Key == VirtualKey.F || ResolvePageShortcutIndex( e.Key ) >= 0 ) ) ) {
			e.Handled = true;
		}
	}

	private void HomeView_KeyDown( object sender, KeyRoutedEventArgs e )
	{
		if( e.Handled )
			return;
		bool ctrl = KeyboardHelper.IsDown( VirtualKey.Control );
		bool alt = KeyboardHelper.IsDown( VirtualKey.Menu );

		if( alt && e.Key == VirtualKey.S ) {
			e.Handled = true;
			if( UiLockRules.IsShortcutAllowed( ShellShortcutKind.ToggleStatus, _isUiLocked ) )
				AppComposition.Dialogs.ToggleStatusWindow();
			return;
		}
		if( alt && e.Key == VirtualKey.Left ) {
			e.Handled = true;
			if( UiLockRules.IsShortcutAllowed( ShellShortcutKind.GoBack, _isUiLocked ) )
				_ = GoBackAsync();
			return;
		}
		if( !ctrl )
			return;
		if( e.Key == VirtualKey.F ) {
			e.Handled = true;
			if( UiLockRules.IsShortcutAllowed( ShellShortcutKind.ToggleSearch, _isUiLocked ) )
				AppComposition.Dialogs.ToggleSearchWindow();
			return;
		}
		int idx = ResolvePageShortcutIndex( e.Key );
		if( idx >= 0 ) {
			e.Handled = true;
			if( UiLockRules.IsShortcutAllowed( ShellShortcutKind.NavigatePage, _isUiLocked ) )
				Select( PageSpecs[ idx ].Menu );
		}
	}

	private static bool IsToggleStatusShortcut( VirtualKey key )
		=> key == VirtualKey.S && KeyboardHelper.IsDown( VirtualKey.Menu );

	private static int ResolvePageShortcutIndex( VirtualKey key )
		=> key is >= VirtualKey.Number1 and <= VirtualKey.Number5 ? key - VirtualKey.Number1
			: key is >= VirtualKey.NumberPad1 and <= VirtualKey.NumberPad5 ? key - VirtualKey.NumberPad1
			: -1;

	private void ApplyStatusDrawerMode()
	{
		if( !IsStatusDrawerOpen )
			return;
		bool minimal = UIStorage.WorkspaceLayout.StatusMinimalMode;
		StatusPage?.SetMinimalMode( minimal );
		SetDrawerChrome( StatusDrawerHeader, StatusSplitter, MiniStatusHostActions, minimal );
		if( minimal ) {
			StatusDrawerRow.Height = GridLength.Auto;
			return;
		}
		double h = Math.Clamp(
			UIStorage.WorkspaceLayout.StatusDrawerHeight, MinStatusDrawerHeight, MaxStatusDrawerHeight );
		StatusDrawerRow.Height = new GridLength( h );
		if( HackApp.Window is { } win )
			WindowHelper.EnsureMinimumSize( win, 0, FullStatusMinHeight );
	}

	private void ArrangeSearchDrawer()
	{
		GridLength star = new( 1, GridUnitType.Star );
		_searchColumn = null;
		if( !IsSearchDrawerOpen ) {
			MainAndSearchGrid.SetGridTracks( [ star ], [ star ] );
			NavFrame.SetGrid( 0, 0 );
			SearchSplitter.Visibility = Visibility.Collapsed;
			return;
		}

		bool minimal = UIStorage.WorkspaceLayout.SearchMinimalMode;
		SearchPage?.SetMinimalMode( minimal );
		SetDrawerChrome( SearchDrawerHeader, SearchSplitter, MiniSearchHostActions, minimal );
		if( minimal ) {
			DockedSearchDrawer.BorderThickness = new Thickness( 0, 0, 0, 1 );
			MainAndSearchGrid.SetGridTracks( [ GridLength.Auto, star ], [ star ] );
			DockedSearchDrawer.SetGrid( 0, 0 );
			NavFrame.SetGrid( 1, 0 );
			if( HackApp.Window is { } minWin )
				WindowHelper.EnsureMinimumSize( minWin, MinimalSearchMinWidth, 0 );
			return;
		}

		bool onLeft = UIStorage.WorkspaceLayout.SearchDock == FolderDockSide.Left;
		double w = Math.Clamp(
			UIStorage.WorkspaceLayout.SearchDrawerWidth, MinSearchDrawerWidth, MaxSearchDrawerWidth );
		DockedSearchDrawer.BorderThickness = onLeft ? new Thickness( 0, 0, 1, 0 ) : new Thickness( 1, 0, 0, 0 );
		MainAndSearchGrid.SetGridTracks(
			[ star ],
			onLeft ? [ new GridLength( w ), GridLength.Auto, star ] : [ star, GridLength.Auto, new GridLength( w ) ] );
		_searchColumn = MainAndSearchGrid.ColumnDefinitions[ onLeft ? 0 : 2 ];
		DockedSearchDrawer.SetGrid( 0, onLeft ? 0 : 2 );
		SearchSplitter.SetGrid( 0, 1 );
		NavFrame.SetGrid( 0, onLeft ? 2 : 0 );
		if( HackApp.Window is { } fullWin )
			WindowHelper.EnsureMinimumSize( fullWin, FullSearchMinWidth, 0 );
	}

	private static void SetDrawerChrome( UIElement header, UIElement splitter, UIElement miniActions, bool minimal )
	{
		Visibility fullVis = ( !minimal ).ToVisibility();
		header.Visibility = fullVis;
		splitter.Visibility = fullVis;
		miniActions.Visibility = minimal.ToVisibility();
	}

	private void SearchSplitter_DragDelta( double delta )
	{
		if( _searchColumn is null )
			return;
		double sign = UIStorage.WorkspaceLayout.SearchDock == FolderDockSide.Left ? 1 : -1;
		double next = Math.Clamp( _searchColumn.Width.Value + delta * sign, MinSearchDrawerWidth, MaxSearchDrawerWidth );
		_searchColumn.Width = new GridLength( next );
		UIStorage.WorkspaceLayout.SearchDrawerWidth = next;
	}

	private void StatusSplitter_DragDelta( double delta )
	{
		double next = Math.Clamp(
			StatusDrawerRow.Height.Value - delta, MinStatusDrawerHeight, MaxStatusDrawerHeight );
		StatusDrawerRow.Height = new GridLength( next );
		UIStorage.WorkspaceLayout.StatusDrawerHeight = next;
	}

	private void ShellSplitter_DragCompleted() => UIStorage.SaveSafe();

	private void SwapSearchSide()
	{
		UIStorage.WorkspaceLayout.SearchDock = UIStorage.WorkspaceLayout.SearchDock == FolderDockSide.Right
			? FolderDockSide.Left
			: FolderDockSide.Right;
		ArrangeSearchDrawer();
		UIStorage.SaveSafe();
	}

	private async void CloseStatusDrawer()
	{
		try {
			if( StatusPage is { } page )
				await page.RequestCloseAsync();
			else
				AppComposition.Dialogs.CloseStatusWindow();
		} catch( Exception ex ) {
			HackLogger.Warn( "Shell", $"Closing status drawer failed: {ex.Message}", ex );
		}
	}

	private void OverlayElement_SizeChanged( object sender, SizeChangedEventArgs e ) => RepositionOverlay();

	private void RepositionOverlay()
	{
		if( _overlayElement is not { } element
			|| _overlayAnchor is not { } anchor
			|| !ShellOverlayCanvas.Children.Contains( element ) )
			return;
		double actualH = Math.Max( element.ActualHeight, element.DesiredSize.Height );
		if( actualH <= 0 )
			actualH = Math.Clamp( _overlayFallbackHeight, 110, 380 );

		Point anchorPos;
		try {
			anchorPos = anchor.TransformToVisual( ShellOverlayCanvas ).TransformPoint( default );
		} catch {
			return;
		}

		double maxW = ShellOverlayCanvas.ActualWidth > 0 ? ShellOverlayCanvas.ActualWidth : ActualWidth;
		var (left, top) = PopupPositioner.ComputeAnchoredOffset(
			anchorPos, anchorPos.Y, anchor.ActualHeight, _overlayWidth, actualH, maxW, rightMargin: 16, gapY: 8 );
		Canvas.SetLeft( element, left );
		Canvas.SetTop( element, top );
	}
}