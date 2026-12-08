using System;
using System.Collections.Generic;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;
using HackPDM.Core.Pdm;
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
using Microsoft.UI.Xaml.Media.Animation;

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
	private sealed record PageSpec(
		NavigatePageMenu Menu, Type Page, string Config, int Order,
		string RailName, string Glyph, string Label, string Tip, bool Bottom = false );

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
			"FilesRailItem", "\uE8B7", "Files", "Hack File Manager (Ctrl+1)" ),
		new( NavigatePageMenu.DependencyGraph, typeof( DependencyGraphView ), WindowHelper.Presets.DependencyGraph, 1,
			"GraphRailItem", "\uE71D", "Graph", "Dependency Graph (Ctrl+2)" ),
		new( NavigatePageMenu.ProfileManager, typeof( ProfileManagerView ), WindowHelper.Presets.ProfileManager, 2,
			"ProfilesRailItem", "\uE77B", "Profiles", "Profile Manager (Ctrl+3)" ),
		new( NavigatePageMenu.Configuration, typeof( ConfigurationView ), WindowHelper.Presets.ConfigSettings, 3,
			"ConfigsRailItem", "\uE9E9", "Configs", "Server & Folder Configurations (Ctrl+4)" ),
		new( NavigatePageMenu.Settings, typeof( ApplicationSettingsView ), WindowHelper.Presets.AppSettings, 4,
			"SettingsRailItem", "\uE713", "Settings", "Settings", Bottom: true ),
	];

	private readonly IDisposable _layoutCaptureRegistration;
	private readonly List<NavRailItem> _pageRailItems = [];
	private NavigatePageMenu _currentMenu = NavigatePageMenu.ProfileManager;
	private ColumnDefinition? _searchColumn;
	private int _navigationRequest;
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
		_layoutCaptureRegistration = WindowStateTracker.RegisterLayoutCapture( CaptureLayoutState );
		NavFrame.Navigated += ( _, _ ) => RailBackButton.IsEnabled = NavFrame.CanGoBack;
		Loaded += HomeView_Loaded;
		Unloaded += HomeView_Unloaded;
		ArrangeSearchDrawer();
	}

	internal NavigatePageMenu CurrentMenu => _currentMenu;
	internal static Type PageTypeOf( NavigatePageMenu page ) => FindSpec( page )!.Page;
	internal Frame ContentFrame => NavFrame;
	internal StatusDialogView? StatusPage => DockedStatusHost.Content as StatusDialogView;
	internal SearchOdooView? SearchPage => DockedSearchHost.Content as SearchOdooView;
	internal bool IsStatusDrawerOpen => DockedStatusDrawer.Visibility == Visibility.Visible;
	internal bool IsSearchDrawerOpen => DockedSearchDrawer.Visibility == Visibility.Visible;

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
		try
		{
			PruneStaleBackStack( IsSessionActive );
			if( !NavFrame.CanGoBack )
			{
				RailBackButton.IsEnabled = false;
				return;
			}
			int request = ++_navigationRequest;
			NavFrame.GoBack();
			RailBackButton.IsEnabled = NavFrame.CanGoBack;

			Type? current = NavFrame.CurrentSourcePageType;
			string? targetConfig = SyncSelectionForPage( current );
			await UiDispatcher.YieldSliceAsync();
			if( request != _navigationRequest )
				return;
			if( targetConfig is not null && !await ApplyPresetAndWaitResizeAsync( targetConfig, request ) )
				return;
			if( current != typeof( NotLoggedInView ) )
				NavigationTransitions.Play( NavFrame.Content, NavigationSlideAxis.Right );
		}
		catch( Exception ex )
		{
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
		RefreshDrawer( kind );
	}

	internal void HideDrawerImmediate( DockPanelKind kind )
	{
		if( kind == DockPanelKind.Search )
		{
			DockedSearchDrawer.Visibility = Visibility.Collapsed;
			SearchSplitter.Visibility = Visibility.Collapsed;
			ArrangeSearchDrawer();
			return;
		}
		HideOverlay( _overlayElement );
		ShellOverlayCanvas.Children.Clear();
		DockedStatusDrawer.Visibility = Visibility.Collapsed;
		StatusSplitter.Visibility = Visibility.Collapsed;
		StatusDrawerRow.Height = new GridLength( 0 );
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
		if( !ReferenceEquals( _overlayElement, element ) )
		{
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
		if( ReferenceEquals( _overlayElement, element ) )
		{
			element.SizeChanged -= OverlayElement_SizeChanged;
			_overlayElement = null;
			_overlayAnchor = null;
		}
		ShellOverlayCanvas.Children.Remove( element );
	}

	private static PageSpec? FindSpec( NavigatePageMenu menu ) => Array.Find( PageSpecs, s => s.Menu == menu );

	private (ContentControl Host, Border Drawer, bool Minimal) DrawerTarget( DockPanelKind kind )
		=> kind == DockPanelKind.Status
			? ( DockedStatusHost, DockedStatusDrawer, UIStorage.WorkspaceLayout.StatusMinimalMode )
			: ( DockedSearchHost, DockedSearchDrawer, UIStorage.WorkspaceLayout.SearchMinimalMode );

	private void BuildNavRail()
	{
		foreach( PageSpec s in PageSpecs )
		{
			if( !s.Bottom )
				AddRail( s.RailName, s.Glyph, s.Label, s.Menu.ToString(), s.Tip, () => Select( s.Menu ), false );
		}
		AddRail(
			"SearchRailItem", "\uE721", "Search", null, "Toggle Search Vault Panel (Ctrl+F)",
			() => AppComposition.Dialogs.ToggleSearchWindow(), false );
		AddRail(
			"StatusRailItem", "\uE9D9", "Status", null, "Toggle Status Log Panel (Alt+S)",
			() => AppComposition.Dialogs.ToggleStatusWindow(), false );
		PageSpec bottom = PageSpecs[ ^1 ];
		AddRail(
			bottom.RailName, bottom.Glyph, bottom.Label, bottom.Menu.ToString(), bottom.Tip,
			() => Select( bottom.Menu ), true );

		void AddRail( string name, string glyph, string label, string? tag, string tip, Action click, bool isBottom )
		{
			NavRailItem item = new() { Name = name, Glyph = glyph, Label = label, Tag = tag };
			ToolTipService.SetToolTip( item, tip );
			item.Click += ( _, _ ) => click();
			if( tag is not null )
				_pageRailItems.Add( item );
			if( isBottom )
			{
				Grid.SetRow( item, 2 );
				NavRail.Children.Add( item );
			}
			else
			{
				NavRailItemsPanel.Children.Add( item );
			}
		}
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
			( "\uE8AB", "Move Search Left or Right", SwapSearchSide ) );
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
		Loaded -= HomeView_Loaded;
		if( NavFrame.Content is not null )
			return;
		if( DispatcherQueue is { } dq )
		{
			dq.TryEnqueue( Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
			{
				if( IsLoaded && NavFrame.Content is null )
					Select( NavigatePageMenu.ProfileManager );
			} );
		}
		else
		{
			Select( NavigatePageMenu.ProfileManager );
		}
	}

	private void HomeView_Unloaded( object sender, RoutedEventArgs e )
	{
		_layoutCaptureRegistration.Dispose();
		HideOverlay( _overlayElement );
		ShellOverlayCanvas.Children.Clear();
	}

	private void SetRailSelection( NavigatePageMenu? page )
	{
		string? targetTag = page?.ToString();
		foreach( NavRailItem item in _pageRailItems )
		{
			item.IsSelected = targetTag is not null
				&& string.Equals( item.Tag as string, targetTag, StringComparison.Ordinal );
		}
	}

	private string? SyncSelectionForPage( Type? pageType )
	{
		if( pageType == typeof( NotLoggedInView ) )
		{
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

	private void RailBack_Click( object sender, RoutedEventArgs e ) => _ = GoBackAsync();

	private void Show( NavigatePageMenu page )
	{
		if( AppComposition.Session.IsVersionMismatch )
			AppComposition.Dialogs.CloseSearchWindow();

		bool blocked = ( AppComposition.Session.IsVersionMismatch
				&& page is not ( NavigatePageMenu.ProfileManager
					or NavigatePageMenu.Configuration or NavigatePageMenu.Settings ) )
			|| ( !AppComposition.Session.IsLoggedIn
				&& page is NavigatePageMenu.HackFileManager or NavigatePageMenu.DependencyGraph );
		if( blocked )
		{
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
		try
		{
			int request = ++_navigationRequest;
			if( NavFrame.CurrentSourcePageType == page )
			{
				if( HackApp.Window is { } win )
					ApplyWindowPreset( win, config );
				( NavFrame.Content as NotLoggedInView )?.RefreshMessage();
				return;
			}
			if( !await ApplyPresetAndWaitResizeAsync( config, request ) || NavFrame.CurrentSourcePageType == page )
				return;

			bool firstPage = NavFrame.Content is null;
			if( !firstPage )
			{
				await UiDispatcher.YieldSliceAsync();
				if( request != _navigationRequest || NavFrame.CurrentSourcePageType == page )
					return;
			}
			_currentMenu = menu;
			NavFrame.Navigate( page, null, new SuppressNavigationTransitionInfo() );
			if( !firstPage )
			{
				await UiDispatcher.YieldSliceAsync();
				if( request == _navigationRequest )
					NavigationTransitions.Play( NavFrame.Content, slide );
			}
			PruneStaleBackStack( IsSessionActive );
			RailBackButton.IsEnabled = NavFrame.CanGoBack;
		}
		catch( Exception ex )
		{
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
		try
		{
			await Task.WhenAny( changed.Task, Task.Delay( ResizeWaitTimeout ) );
		}
		finally
		{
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
		for( int i = NavFrame.BackStack.Count - 1; i >= 0; i-- )
		{
			Type t = NavFrame.BackStack[ i ].SourcePageType;
			bool stale = isLoggedIn
				? t == typeof( NotLoggedInView )
				: t == typeof( HackFileManagerView ) || t == typeof( DependencyGraphView );
			if( stale )
				NavFrame.BackStack.RemoveAt( i );
		}
	}

	private void HomeView_KeyDown( object sender, KeyRoutedEventArgs e )
	{
		bool ctrl = KeyboardHelper.IsDown( VirtualKey.Control );
		bool alt = KeyboardHelper.IsDown( VirtualKey.Menu );

		if( alt && e.Key is VirtualKey.Left or VirtualKey.S )
		{
			e.Handled = true;
			if( e.Key == VirtualKey.Left )
				_ = GoBackAsync();
			else
				AppComposition.Dialogs.ToggleStatusWindow();
			return;
		}
		if( !ctrl )
			return;
		if( e.Key == VirtualKey.F )
		{
			e.Handled = true;
			AppComposition.Dialogs.ToggleSearchWindow();
			return;
		}
		int idx = e.Key is >= VirtualKey.Number1 and <= VirtualKey.Number5 ? e.Key - VirtualKey.Number1
			: e.Key is >= VirtualKey.NumberPad1 and <= VirtualKey.NumberPad5 ? e.Key - VirtualKey.NumberPad1
			: -1;
		if( idx >= 0 )
		{
			e.Handled = true;
			Select( PageSpecs[ idx ].Menu );
		}
	}

	private void ApplyStatusDrawerMode()
	{
		if( !IsStatusDrawerOpen )
			return;
		bool minimal = UIStorage.WorkspaceLayout.StatusMinimalMode;
		StatusPage?.SetMinimalMode( minimal );
		SetDrawerChrome( StatusDrawerHeader, StatusSplitter, MiniStatusHostActions, minimal );
		if( minimal )
		{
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
		if( !IsSearchDrawerOpen )
		{
			SetGridTracks( MainAndSearchGrid, [ star ], [ star ] );
			NavFrame.SetGrid( 0, 0 );
			SearchSplitter.Visibility = Visibility.Collapsed;
			return;
		}

		bool minimal = UIStorage.WorkspaceLayout.SearchMinimalMode;
		SearchPage?.SetMinimalMode( minimal );
		SetDrawerChrome( SearchDrawerHeader, SearchSplitter, MiniSearchHostActions, minimal );
		if( minimal )
		{
			DockedSearchDrawer.BorderThickness = new Thickness( 0, 0, 0, 1 );
			SetGridTracks( MainAndSearchGrid, [ GridLength.Auto, star ], [ star ] );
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
		SetGridTracks( MainAndSearchGrid, [ star ],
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

	private static void SetGridTracks( Grid grid, ReadOnlySpan<GridLength> rows, ReadOnlySpan<GridLength> cols )
	{
		grid.RowDefinitions.Clear();
		grid.ColumnDefinitions.Clear();
		foreach( GridLength h in rows )
			grid.RowDefinitions.Add( new RowDefinition { Height = h } );
		foreach( GridLength w in cols )
			grid.ColumnDefinitions.Add( new ColumnDefinition { Width = w } );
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
		try
		{
			if( StatusPage is { } page )
				await page.RequestCloseAsync();
			else
				AppComposition.Dialogs.CloseStatusWindow();
		}
		catch( Exception ex )
		{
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
		try
		{
			anchorPos = anchor.TransformToVisual( ShellOverlayCanvas ).TransformPoint( default );
		}
		catch
		{
			return;
		}

		double maxW = ShellOverlayCanvas.ActualWidth > 0 ? ShellOverlayCanvas.ActualWidth : ActualWidth;
		var (left, top) = PopupPositioner.ComputeAnchoredOffset(
			anchorPos, anchorPos.Y, anchor.ActualHeight, _overlayWidth, actualH, maxW, rightMargin: 16, gapY: 8 );
		Canvas.SetLeft( element, left );
		Canvas.SetTop( element, top );
	}
}
