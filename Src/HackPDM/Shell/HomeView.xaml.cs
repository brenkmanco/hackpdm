using System;
using System.Collections.Frozen;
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

using Windows.System;

namespace HackPDM.Shell;

public interface INavigationService
{
	void NavigateTo( NavigatePageMenu page );
}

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

/// <summary>
/// The main window's page: a navigation menu and the frame showing the chosen page. Each menu item's
/// Tag is its <see cref="NavigatePageMenu"/> name; <see cref="NavigationService"/> selects items from
/// view models.
/// </summary>
public sealed partial class HomeView : Page
{
	private const int MinimalSearchMinWidth = 960;
	private const int FullSearchMinWidth = 1120;
	private const int FullStatusMinHeight = 720;
	private const double MinSearchDrawerWidth = 340;
	private const double MaxSearchDrawerWidth = 760;
	private const double MinStatusDrawerHeight = 160;
	private const double MaxStatusDrawerHeight = 560;

	/// <summary>Each page and the window size, title, and menu order it uses.</summary>
	private static readonly FrozenDictionary<NavigatePageMenu, (Type Page, string Config, int Order)> Pages = new Dictionary<NavigatePageMenu, (Type Page, string Config, int Order)>
	{
		[ NavigatePageMenu.HackFileManager ] = ( typeof( HackFileManagerView ), WindowHelper.Presets.HackFileManager, 0 ),
		[ NavigatePageMenu.DependencyGraph ] = ( typeof( DependencyGraphView ), WindowHelper.Presets.DependencyGraph, 1 ),
		[ NavigatePageMenu.ProfileManager ] = ( typeof( ProfileManagerView ), WindowHelper.Presets.ProfileManager, 2 ),
		[ NavigatePageMenu.Configuration ] = ( typeof( ConfigurationView ), WindowHelper.Presets.ConfigSettings, 3 ),
		[ NavigatePageMenu.Settings ] = ( typeof( ApplicationSettingsView ), WindowHelper.Presets.AppSettings, 4 ),
	}.ToFrozenDictionary();

	private NavigatePageMenu _currentMenu = NavigatePageMenu.ProfileManager;
	private ColumnDefinition? _searchColumn;
	private readonly IDisposable _layoutCaptureRegistration;

	public HomeView()
	{
		InitializeComponent();
		AppComposition.Navigation.Attach( this );
		_layoutCaptureRegistration = WindowStateTracker.RegisterLayoutCapture( CaptureLayoutState );
		NavFrame.Navigated += ( _, _ ) => RailBackButton.IsEnabled = NavFrame.CanGoBack;
		Loaded += HomeView_Loaded;
		Unloaded += HomeView_Unloaded;
		ArrangeSearchDrawer();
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

	/// <summary>The rail page last navigated to (for automation).</summary>
	internal NavigatePageMenu CurrentMenu => _currentMenu;

	/// <summary>The page type each rail item shows (for automation).</summary>
	internal static Type PageTypeOf( NavigatePageMenu page ) => Pages[ page ].Page;

	/// <summary>The frame that hosts the page selected in the navigation menu.</summary>
	internal Frame ContentFrame => NavFrame;

	internal StatusDialogView? StatusPage => DockedStatusHost.Content as StatusDialogView;
	internal SearchOdooView? SearchPage => DockedSearchHost.Content as SearchOdooView;
	internal bool IsStatusDrawerOpen => DockedStatusDrawer.Visibility == Visibility.Visible;
	internal bool IsSearchDrawerOpen => DockedSearchDrawer.Visibility == Visibility.Visible;

	/// <summary>Selects the page's rail item and shows the page.</summary>
	internal void Select( NavigatePageMenu page )
	{
		// Re-selecting a locked tab (e.g. NotLoggedInView) after signing in must still show the real page, so this
		// always shows it; Navigate skips a page that is already open.
		SetRailSelection( Pages.ContainsKey( page ) ? page : NavigatePageMenu.ProfileManager );
		Show( Pages.ContainsKey( page ) ? page : NavigatePageMenu.ProfileManager );
	}

	/// <summary>Fills the indicator pill of the rail item for <paramref name="page"/> (none for null).</summary>
	private void SetRailSelection( NavigatePageMenu? page )
	{
		foreach( NavRailItem item in (NavRailItem[])[ FilesRailItem, GraphRailItem, ProfilesRailItem, ConfigsRailItem, SettingsRailItem ] )
			item.IsSelected = page is { } p && string.Equals( item.Tag as string, p.ToString(), StringComparison.Ordinal );
	}

	private void RailItem_Click( object sender, RoutedEventArgs e )
	{
		if( sender is NavRailItem { Tag: string tag } && Enum.TryParse( tag, out NavigatePageMenu page ) )
			Select( page );
	}

	private void SearchRail_Click( object sender, RoutedEventArgs e ) => AppComposition.Dialogs.ToggleSearchWindow();
	private void StatusRail_Click( object sender, RoutedEventArgs e ) => AppComposition.Dialogs.ToggleStatusWindow();
	private void RailBack_Click( object sender, RoutedEventArgs e ) => _ = GoBackAsync();

	private void Show( NavigatePageMenu page )
	{
		if( AppComposition.Session.IsVersionMismatch )
		{
			AppComposition.Dialogs.CloseSearchWindow();
			if( page is not NavigatePageMenu.ProfileManager and not NavigatePageMenu.Configuration and not NavigatePageMenu.Settings )
			{
				Navigate( typeof( NotLoggedInView ), WindowHelper.Presets.NotLoggedIn, page, NavigationSlideAxis.Up );
				return;
			}
		}
		if( page is NavigatePageMenu.HackFileManager or NavigatePageMenu.DependencyGraph && !AppComposition.Session.IsLoggedIn )
		{
			Navigate( typeof( NotLoggedInView ), WindowHelper.Presets.NotLoggedIn, page, NavigationSlideAxis.Up );
			return;
		}
		var (type, config, _) = Pages[ page ];
		NavigationSlideAxis slide = ChooseSlideDirection( _currentMenu, page );
		Navigate( type, config, page, slide );
	}

	private static NavigationSlideAxis ChooseSlideDirection( NavigatePageMenu from, NavigatePageMenu to )
	{
		if( from == to )
			return NavigationSlideAxis.Up;
		if( from == NavigatePageMenu.ProfileManager && to is NavigatePageMenu.HackFileManager or NavigatePageMenu.DependencyGraph )
			return NavigationSlideAxis.Left;
		if( Pages.TryGetValue( from, out var fromEntry ) && Pages.TryGetValue( to, out var toEntry ) )
			return toEntry.Order > fromEntry.Order ? NavigationSlideAxis.Up : NavigationSlideAxis.Down;
		return NavigationSlideAxis.Up;
	}

	private async void Navigate( Type page, string config, NavigatePageMenu menu, NavigationSlideAxis slide )
	{
		try
		{
			// Resize first, then show the page once the new size has reached the app, so the page lays out once at its
			// own size. Shown straight away, it laid out at the old size and was stretched (or left a strip unpainted)
			// when the size arrived a few milliseconds later.
			int request = ++_navigationRequest;
			bool sizeChanging = HackApp.Window is { } window && ApplyWindowPreset( window, config );

			if( NavFrame.CurrentSourcePageType == page )
			{
				if( NavFrame.Content is NotLoggedInView existing )
					existing.RefreshMessage();
				return;
			}
			if( sizeChanging && HackApp.Window is { } resized )
			{
				await WhenSizeChangedAsync( resized, TimeSpan.FromMilliseconds( 250 ) );
				if( request != _navigationRequest || NavFrame.CurrentSourcePageType == page )
					return; // another page was picked meanwhile
			}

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
			PruneStaleBackStack( AppComposition.Session.IsLoggedIn && !AppComposition.Session.IsVersionMismatch );
			RailBackButton.IsEnabled = NavFrame.CanGoBack;
		}
		catch( Exception ex )
		{
			HackLogger.Error( "Shell", $"Navigation to '{page.Name}' failed: {ex.Message}", ex );
		}
	}

	private int _navigationRequest;

	/// <returns>Whether the window's size is changing (see <see cref="WindowHelper.SwitchMainWindowPage"/>).</returns>
	private bool ApplyWindowPreset( Window window, string config )
	{
		var (minWidth, minHeight) = ActiveDrawerMinimums();
		return WindowHelper.SwitchMainWindowPage( window, config, minWidth, minHeight );
	}

	/// <summary>Completes on the window's next size change, or after <paramref name="timeout"/> if none comes.</summary>
	private static async Task WhenSizeChangedAsync( Window window, TimeSpan timeout )
	{
		TaskCompletionSource changed = new( TaskCreationOptions.RunContinuationsAsynchronously );
		void OnSizeChanged( object sender, WindowSizeChangedEventArgs e ) => changed.TrySetResult();
		window.SizeChanged += OnSizeChanged;
		try
		{
			await Task.WhenAny( changed.Task, Task.Delay( timeout ) );
		}
		finally
		{
			window.SizeChanged -= OnSizeChanged;
		}
	}

	internal void CaptureLayoutState()
		=> ( NavFrame.Content as HackFileManagerView )?.CaptureLayoutState();

	private (int MinWidth, int MinHeight) ActiveDrawerMinimums()
	{
		int minWidth = !IsSearchDrawerOpen ? 0
			: UIStorage.WorkspaceLayout.SearchMinimalMode ? MinimalSearchMinWidth : FullSearchMinWidth;
		int minHeight = IsStatusDrawerOpen && !UIStorage.WorkspaceLayout.StatusMinimalMode ? FullStatusMinHeight : 0;
		return ( minWidth, minHeight );
	}

	private void PruneStaleBackStack( bool isLoggedIn )
	{
		for( int i = NavFrame.BackStack.Count - 1; i >= 0; i-- )
		{
			Type pageType = NavFrame.BackStack[ i ].SourcePageType;
			if( isLoggedIn && pageType == typeof( NotLoggedInView ) )
				NavFrame.BackStack.RemoveAt( i );
			else if( !isLoggedIn && ( pageType == typeof( HackFileManagerView ) || pageType == typeof( DependencyGraphView ) ) )
				NavFrame.BackStack.RemoveAt( i );
		}
	}

	internal void GoBack() => _ = GoBackAsync();

	internal async Task GoBackAsync()
	{
		try
		{
			PruneStaleBackStack( AppComposition.Session.IsLoggedIn && !AppComposition.Session.IsVersionMismatch );
			if( !NavFrame.CanGoBack )
			{
				RailBackButton.IsEnabled = false;
				return;
			}

			int request = ++_navigationRequest;
			NavFrame.GoBack();
			RailBackButton.IsEnabled = NavFrame.CanGoBack;

			string? targetConfig = null;
			Type? current = NavFrame.CurrentSourcePageType;
			if( current == typeof( NotLoggedInView ) )
			{
				if( NavFrame.Content is NotLoggedInView notLoggedIn )
					notLoggedIn.RefreshMessage();
				SetRailSelection( null );
				targetConfig = WindowHelper.Presets.NotLoggedIn;
			}
			else
			{
				foreach( var (menu, entry) in Pages )
				{
					if( entry.Page != current )
						continue;
					_currentMenu = menu;
					SetRailSelection( menu );
					targetConfig = entry.Config;
					break;
				}
			}

			await UiDispatcher.YieldSliceAsync();
			if( request != _navigationRequest )
				return;

			if( targetConfig is not null && HackApp.Window is { } window && ApplyWindowPreset( window, targetConfig ) )
			{
				await WhenSizeChangedAsync( window, TimeSpan.FromMilliseconds( 250 ) );
				if( request != _navigationRequest )
					return;
			}
			if( current != typeof( NotLoggedInView ) )
				NavigationTransitions.Play( NavFrame.Content, NavigationSlideAxis.Right );
		}
		catch( Exception ex )
		{
			HackLogger.Error( "Shell", $"Navigating back failed: {ex.Message}", ex );
		}
	}

	private void HomeView_KeyDown( object sender, KeyRoutedEventArgs e )
	{
		bool ctrl = KeyboardHelper.IsDown( VirtualKey.Control );
		bool alt = KeyboardHelper.IsDown( VirtualKey.Menu );

		if( alt && e.Key == VirtualKey.Left )
		{
			e.Handled = true;
			_ = GoBackAsync();
			return;
		}
		if( alt && e.Key == VirtualKey.S )
		{
			e.Handled = true;
			AppComposition.Dialogs.ToggleStatusWindow();
			return;
		}
		if( ctrl && e.Key == VirtualKey.F )
		{
			e.Handled = true;
			AppComposition.Dialogs.ToggleSearchWindow();
			return;
		}
		if( !ctrl )
			return;

		NavigatePageMenu? shortcut = e.Key switch
		{
			VirtualKey.Number1 or VirtualKey.NumberPad1 => NavigatePageMenu.HackFileManager,
			VirtualKey.Number2 or VirtualKey.NumberPad2 => NavigatePageMenu.DependencyGraph,
			VirtualKey.Number3 or VirtualKey.NumberPad3 => NavigatePageMenu.ProfileManager,
			VirtualKey.Number4 or VirtualKey.NumberPad4 => NavigatePageMenu.Configuration,
			VirtualKey.Number5 or VirtualKey.NumberPad5 => NavigatePageMenu.Settings,
			_ => null,
		};
		if( shortcut is { } target )
		{
			e.Handled = true;
			Select( target );
		}
	}

	#region Docked Extension Drawers (Status Log & Search Vault)

	internal void ShowStatusPanel( StatusDialogView page )
	{
		page.ParentWindow = null;
		AttachDockedDrawer( DockedStatusHost, DockedStatusDrawer, page, UIStorage.WorkspaceLayout.StatusMinimalMode, ApplyStatusDrawerMode );
	}

	internal void ApplyStatusDrawerMode()
	{
		if( !IsStatusDrawerOpen )
			return;
		bool minimal = UIStorage.WorkspaceLayout.StatusMinimalMode;
		StatusPage?.SetMinimalMode( minimal );
		StatusDrawerHeader.Visibility = StatusSplitter.Visibility = ( !minimal ).ToVisibility();
		MiniStatusHostActions.Visibility = minimal.ToVisibility();

		if( minimal )
		{
			StatusDrawerRow.Height = GridLength.Auto;
			return;
		}
		StatusDrawerRow.Height = new GridLength( ClampStatusHeight( UIStorage.WorkspaceLayout.StatusDrawerHeight ) );
		EnsureMinimumWindowDimensions( minWidth: 0, minHeight: FullStatusMinHeight );
	}

	internal void HideStatusPanelImmediate()
	{
		HideOverlay( _overlayElement );
		ShellOverlayCanvas.Children.Clear();
		DockedStatusDrawer.Visibility = StatusSplitter.Visibility = Visibility.Collapsed;
		StatusDrawerRow.Height = new GridLength( 0 );
	}

	internal StatusDialogView? TakeStatusPageForDetach()
		=> TakePageFromDrawer<StatusDialogView>( DockedStatusHost, HideStatusPanelImmediate );

	internal void ShowSearchPanel( SearchOdooView page )
	{
		if( AppComposition.Session.IsVersionMismatch )
			return;
		page.StoreWindowInstance( null );
		AttachDockedDrawer( DockedSearchHost, DockedSearchDrawer, page, UIStorage.WorkspaceLayout.SearchMinimalMode, ArrangeSearchDrawer );
	}

	internal void HideSearchPanelImmediate()
	{
		DockedSearchDrawer.Visibility = SearchSplitter.Visibility = Visibility.Collapsed;
		ArrangeSearchDrawer();
	}

	internal SearchOdooView? TakeSearchPageForDetach()
		=> TakePageFromDrawer<SearchOdooView>( DockedSearchHost, HideSearchPanelImmediate );

	private static void AttachDockedDrawer(
		ContentControl host,
		Border drawer,
		IDockablePanel page,
		bool minimal,
		Action applyLayout )
	{
		page.SetHostMode( isDocked: true );
		page.SetMinimalMode( minimal );
		if( !ReferenceEquals( host.Content, page ) )
			host.Content = page;
		drawer.Visibility = Visibility.Visible;
		applyLayout();
	}

	private static TPage? TakePageFromDrawer<TPage>( ContentControl host, Action hideDrawer ) where TPage : class
	{
		TPage? page = host.Content as TPage;
		host.Content = null;
		hideDrawer();
		return page;
	}

	internal void ArrangeSearchDrawer()
	{
		MainAndSearchGrid.ColumnDefinitions.Clear();
		MainAndSearchGrid.RowDefinitions.Clear();
		_searchColumn = null;

		GridLength star = new( 1, GridUnitType.Star );
		if( !IsSearchDrawerOpen )
		{
			MainAndSearchGrid.RowDefinitions.Add( new RowDefinition { Height = star } );
			MainAndSearchGrid.ColumnDefinitions.Add( new ColumnDefinition { Width = star } );
			NavFrame.SetGrid( 0, 0 );
			SearchSplitter.Visibility = Visibility.Collapsed;
			return;
		}

		bool minimal = UIStorage.WorkspaceLayout.SearchMinimalMode;
		SearchPage?.SetMinimalMode( minimal );
		SearchDrawerHeader.Visibility = ( !minimal ).ToVisibility();
		MiniSearchHostActions.Visibility = minimal.ToVisibility();
		SearchSplitter.Visibility = ( !minimal ).ToVisibility();

		if( minimal )
		{
			DockedSearchDrawer.BorderThickness = new Thickness( 0, 0, 0, 1 );
			MainAndSearchGrid.ColumnDefinitions.Add( new ColumnDefinition { Width = star } );
			MainAndSearchGrid.RowDefinitions.Add( new RowDefinition { Height = GridLength.Auto } );
			MainAndSearchGrid.RowDefinitions.Add( new RowDefinition { Height = star } );
			DockedSearchDrawer.SetGrid( 0, 0 );
			NavFrame.SetGrid( 1, 0 );
			EnsureMinimumWindowDimensions( minWidth: MinimalSearchMinWidth, minHeight: 0 );
			return;
		}

		bool onLeft = UIStorage.WorkspaceLayout.SearchDock == FolderDockSide.Left;
		DockedSearchDrawer.BorderThickness = onLeft ? new Thickness( 0, 0, 1, 0 ) : new Thickness( 1, 0, 0, 0 );
		MainAndSearchGrid.RowDefinitions.Add( new RowDefinition { Height = star } );
		_searchColumn = new ColumnDefinition { Width = new GridLength( ClampSearchWidth( UIStorage.WorkspaceLayout.SearchDrawerWidth ) ) };
		ColumnDefinition mainCol = new() { Width = star };

		MainAndSearchGrid.ColumnDefinitions.Add( onLeft ? _searchColumn : mainCol );
		MainAndSearchGrid.ColumnDefinitions.Add( new ColumnDefinition { Width = GridLength.Auto } );
		MainAndSearchGrid.ColumnDefinitions.Add( onLeft ? mainCol : _searchColumn );
		DockedSearchDrawer.SetGrid( 0, onLeft ? 0 : 2 );
		SearchSplitter.SetGrid( 0, 1 );
		NavFrame.SetGrid( 0, onLeft ? 2 : 0 );
		EnsureMinimumWindowDimensions( minWidth: FullSearchMinWidth, minHeight: 0 );
	}

	private static void EnsureMinimumWindowDimensions( int minWidth, int minHeight )
	{
		if( HackApp.Window is { } window )
			WindowHelper.EnsureMinimumSize( window, minWidth, minHeight );
	}

	private void SearchSplitter_DragDelta( double delta )
	{
		if( _searchColumn is null )
			return;
		double sign = UIStorage.WorkspaceLayout.SearchDock == FolderDockSide.Left ? 1 : -1;
		double next = ClampSearchWidth( _searchColumn.Width.Value + delta * sign );
		_searchColumn.Width = new GridLength( next );
		UIStorage.WorkspaceLayout.SearchDrawerWidth = next;
	}

	private void StatusSplitter_DragDelta( double delta )
	{
		double next = ClampStatusHeight( StatusDrawerRow.Height.Value - delta );
		StatusDrawerRow.Height = new GridLength( next );
		UIStorage.WorkspaceLayout.StatusDrawerHeight = next;
	}

	private static double ClampSearchWidth( double width )
		=> Math.Clamp( width, MinSearchDrawerWidth, MaxSearchDrawerWidth );

	private static double ClampStatusHeight( double height )
		=> Math.Clamp( height, MinStatusDrawerHeight, MaxStatusDrawerHeight );

	private void ShellSplitter_DragCompleted() => SaveLayoutAsync();
	private void SwitchSearchMinimal_Click( object sender, RoutedEventArgs e ) => AppComposition.Dialogs.SetSearchMinimalMode( true );
	private void SwitchStatusMinimal_Click( object sender, RoutedEventArgs e ) => AppComposition.Dialogs.SetStatusMinimalMode( true );
	private void DetachSearch_Click( object sender, RoutedEventArgs e ) => AppComposition.Dialogs.DetachSearchWindow();
	private void CloseSearchDrawer_Click( object sender, RoutedEventArgs e ) => AppComposition.Dialogs.CloseSearchWindow();
	private void DetachStatus_Click( object sender, RoutedEventArgs e ) => AppComposition.Dialogs.DetachStatusWindow();

	private void SwapSearchSide_Click( object sender, RoutedEventArgs e )
	{
		UIStorage.WorkspaceLayout.SearchDock = UIStorage.WorkspaceLayout.SearchDock == FolderDockSide.Right
			? FolderDockSide.Left
			: FolderDockSide.Right;
		ArrangeSearchDrawer();
		SaveLayoutAsync();
	}

	private static void SaveLayoutAsync() => UIStorage.SaveSafe();

	private async void CloseStatusDrawer_Click( object sender, RoutedEventArgs e )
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

	private FrameworkElement? _overlayElement;
	private FrameworkElement? _overlayAnchor;
	private double _overlayWidth;
	private double _overlayFallbackHeight;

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

		element.Measure( new Windows.Foundation.Size( width, 420 ) );
		RepositionOverlay();
	}

	private void OverlayElement_SizeChanged( object sender, SizeChangedEventArgs e ) => RepositionOverlay();

	private void RepositionOverlay()
	{
		if( _overlayElement is not { } element || _overlayAnchor is not { } anchor || !ShellOverlayCanvas.Children.Contains( element ) )
			return;

		double actualH = Math.Max( element.ActualHeight, element.DesiredSize.Height );
		if( actualH <= 0 )
			actualH = Math.Clamp( _overlayFallbackHeight, 110, 380 );

		Windows.Foundation.Point anchorPos;
		try
		{
			anchorPos = anchor.TransformToVisual( ShellOverlayCanvas ).TransformPoint( new Windows.Foundation.Point( 0, 0 ) );
		}
		catch
		{
			return;
		}
		double maxW = ShellOverlayCanvas.ActualWidth > 0 ? ShellOverlayCanvas.ActualWidth : ActualWidth;
		double left = Math.Clamp( anchorPos.X, 8, Math.Max( 8, maxW - _overlayWidth - 16 ) );
		double top = anchorPos.Y >= actualH + 14
			? anchorPos.Y - actualH - 8
			: anchorPos.Y + anchor.ActualHeight + 8;

		Canvas.SetLeft( element, left );
		Canvas.SetTop( element, top );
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

	#endregion
}
