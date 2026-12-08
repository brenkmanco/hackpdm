using System;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Automation;
using HackPDM.Core.Configuration;
using HackPDM.Core.Pdm;
using HackPDM.Infrastructure;
using HackPDM.Search;
using HackPDM.Shell;
using HackPDM.Status;
using HackPDM.Storage;
using HackPDM.Windowing;

using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace HackPDM.Dialogs;

public interface IDialogService
{
	Task<DialogResult> ShowMessageAsync(
		string message,
		string? caption = null,
		MessageBoxButtons buttons = MessageBoxButtons.OK,
		MessageBoxIcon icon = MessageBoxIcon.Information );

	Task<bool> ConfirmAsync( string message, string caption, MessageBoxIcon icon = MessageBoxIcon.Question );

	void ShowStatusWindow();
	void ToggleStatusWindow();
	void CloseStatusWindow();
	void DetachStatusWindow();
	Task DetachStatusWindowAsync( CancellationToken token = default );
	void DockStatusWindow();
	void SetStatusMinimalMode( bool minimal );
	void ShowFullStatusWindow();

	void ShowSearchWindow();
	void ToggleSearchWindow();
	void CloseSearchWindow();
	void DetachSearchWindow();
	Task DetachSearchWindowAsync( CancellationToken token = default );
	void DockSearchWindow();
	void SetSearchMinimalMode( bool minimal );
	void ShowFullSearchWindow();
}

/// <summary>Opens message boxes and manages dockable/detachable Status Log and Search Vault panels.</summary>
public sealed class DialogService : IDialogService
{
	private readonly DockablePanelController<StatusDialogView> _status;
	private readonly DockablePanelController<SearchOdooView> _search;

	public DialogService()
	{
		_status = new(
			presetKey: WindowHelper.Presets.StatusDialogView,
			minimalPresetKey: WindowHelper.Presets.StatusDialogViewMinimal,
#if WINDOWS
			minimalSize: ( 920, 170 ),
#else
			minimalSize: ( 920, 420 ),
#endif
			createPage: () => new StatusDialogView(),
			getMinimal: () => UIStorage.WorkspaceLayout.StatusMinimalMode,
			setMinimal: v => UIStorage.WorkspaceLayout.StatusMinimalMode = v,
			isDrawerOpen: h => h.IsStatusDrawerOpen,
			showDocked: ( h, p ) => h.ShowStatusPanel( p ),
			hideDocked: h => h.HideStatusPanelImmediate(),
			takeForDetach: h => h.TakeStatusPageForDetach(),
			refreshDocked: h => h.ApplyStatusDrawerMode() );

		_search = new(
			presetKey: WindowHelper.Presets.SearchOdooView,
			minimalPresetKey: WindowHelper.Presets.SearchOdooViewMinimal,
			minimalSize: ( 980, 320 ),
			createPage: () => new SearchOdooView(),
			getMinimal: () => UIStorage.WorkspaceLayout.SearchMinimalMode,
			setMinimal: v => UIStorage.WorkspaceLayout.SearchMinimalMode = v,
			isDrawerOpen: h => h.IsSearchDrawerOpen,
			showDocked: ( h, p ) => h.ShowSearchPanel( p ),
			hideDocked: h => h.HideSearchPanelImmediate(),
			takeForDetach: h => h.TakeSearchPageForDetach(),
			refreshDocked: h => h.ArrangeSearchDrawer(),
			canOpen: () => !AppComposition.Session.IsVersionMismatch );
	}

	internal StatusDialogView? CurrentStatusPage => _status.CurrentPage;
	internal SearchOdooView? CurrentSearchPage => _search.CurrentPage;

	public Task<DialogResult> ShowMessageAsync(
		string message,
		string? caption = null,
		MessageBoxButtons buttons = MessageBoxButtons.OK,
		MessageBoxIcon icon = MessageBoxIcon.Information )
	{
		// an automation caller may have asked for dialogs raised by its operation to be answered without showing them
		if( AutomationDialogScope.TryAutoAnswer( message, caption, buttons, out DialogResult automated ) )
		{
			HackLogger.Info( "Automation", $"Auto-answered dialog '{caption}' with {automated}: {message}" );
			return Task.FromResult( automated );
		}
		return MessageBox.ShowAsync( message, caption, buttons, icon );
	}

	public async Task<bool> ConfirmAsync( string message, string caption, MessageBoxIcon icon = MessageBoxIcon.Question )
		=> DialogRules.IsConfirmResultApproved( await ShowMessageAsync( message, caption, MessageBoxButtons.YesNoCancel, icon ) );

	public void ShowStatusWindow() => UiDispatcher.RunOrPost( _status.Show );
	public void ToggleStatusWindow() => UiDispatcher.RunOrPost( _status.Toggle );
	public void CloseStatusWindow() => UiDispatcher.RunOrPost( _status.Close );
	public void DetachStatusWindow() => UiDispatcher.RunOrPost( () => _ = _status.DetachOnUiAsync() );
	public Task DetachStatusWindowAsync( CancellationToken token = default ) => _status.DetachOnUiAsync( token );
	public void DockStatusWindow() => UiDispatcher.RunOrPost( _status.Dock );
	public void SetStatusMinimalMode( bool minimal ) => UiDispatcher.RunOrPost( () => _status.SetMinimal( minimal ) );
	public void ShowFullStatusWindow() => UiDispatcher.RunOrPost( () => { _status.SetMinimal( false ); _status.Show(); } );

	public void ShowSearchWindow() => UiDispatcher.RunOrPost( _search.Show );
	public void ToggleSearchWindow() => UiDispatcher.RunOrPost( _search.Toggle );
	public void CloseSearchWindow() => UiDispatcher.RunOrPost( _search.Close );
	public void DetachSearchWindow() => UiDispatcher.RunOrPost( () => _ = _search.DetachOnUiAsync() );
	public Task DetachSearchWindowAsync( CancellationToken token = default ) => _search.DetachOnUiAsync( token );
	public void DockSearchWindow() => UiDispatcher.RunOrPost( _search.Dock );
	public void SetSearchMinimalMode( bool minimal ) => UiDispatcher.RunOrPost( () => _search.SetMinimal( minimal ) );
	public void ShowFullSearchWindow() => UiDispatcher.RunOrPost( () => { _search.SetMinimal( false ); _search.Show(); } );

	private sealed class DockablePanelController<TPage>(
		string presetKey,
		string minimalPresetKey,
		(int Width, int Height) minimalSize,
		Func<TPage> createPage,
		Func<bool> getMinimal,
		Action<bool> setMinimal,
		Func<HomeView, bool> isDrawerOpen,
		Action<HomeView, TPage> showDocked,
		Action<HomeView> hideDocked,
		Func<HomeView, TPage?> takeForDetach,
		Action<HomeView> refreshDocked,
		Func<bool>? canOpen = null ) where TPage : Page, IDockablePanel
	{
		private Window? _window;
		private Task? _detachTask;
		private CancellationTokenSource? _detachCts;
		private bool _suppressDockRestore;

		public TPage? CurrentPage { get; private set; }

		public void Show()
		{
			if( canOpen?.Invoke() == false )
			{
				Close();
				return;
			}
			CancelInFlightDetach( suppressDockRestore: false );
			if( _window is { } open )
			{
				open.Activate();
				return;
			}
			if( HackApp.HomePage is { } home )
			{
				TPage page = CurrentPage ?? createPage();
				CurrentPage = page;
				showDocked( home, page );
				HackApp.Window?.Activate();
				return;
			}
			Detach();
		}

		public void Toggle()
		{
			bool isDetachedOpen = _window is not null;
			bool isDockedOpen = HackApp.HomePage is { } home && isDrawerOpen( home );
			if( DialogRules.ResolveToggleAction( isDetachedOpen, isDockedOpen ) == PanelToggleAction.Close )
				Close();
			else
				Show();
		}

		public void Close()
		{
			CancelInFlightDetach( suppressDockRestore: true );
			if( _window is { } win )
			{
				win.Close();
				return;
			}
			if( HackApp.HomePage is { } home )
				hideDocked( home );
		}

		public async Task DetachOnUiAsync( CancellationToken token = default )
		{
			if( UiDispatcher.Current.HasThreadAccess )
			{
				await DetachAsync( token );
				return;
			}
			Task inner = Task.CompletedTask;
			await UiDispatcher.Current.RunAsync( () => inner = DetachAsync( token ), token );
			await inner;
		}

		public async Task DetachAsync( CancellationToken token = default )
		{
			while( _detachTask is { IsCompleted: false } inFlight )
			{
				try
				{
					await inFlight.WaitAsync( token );
				}
				catch when( !token.IsCancellationRequested )
				{
				}
			}

			token.ThrowIfCancellationRequested();
			if( canOpen?.Invoke() == false )
			{
				Close();
				return;
			}
			if( _window is { } open )
			{
				open.Activate();
				return;
			}

			CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource( token );
			_suppressDockRestore = false;
			_detachCts = linkedCts;
			Task detachTask = DetachCoreAsync( linkedCts.Token );
			_detachTask = detachTask;
			try
			{
				await detachTask;
			}
			finally
			{
				if( ReferenceEquals( _detachCts, linkedCts ) )
				{
					_detachCts = null;
					_detachTask = null;
				}
				linkedCts.Dispose();
			}
		}

		private async Task DetachCoreAsync( CancellationToken token )
		{
			HomeView? startHome = HackApp.HomePage;
			bool wasDockedOpen = startHome is not null && isDrawerOpen( startHome );
			TPage? detachedFromHome = startHome is not null ? takeForDetach( startHome ) : null;
			TPage? page = detachedFromHome ?? CurrentPage;
			Window? createdWindow = null;
			bool completed = false;

			try
			{
				if( page is not null )
					CloseOpenPopups( page.XamlRoot );
				bool minimal = getMinimal();
				string activeKey = minimal ? minimalPresetKey : presetKey;

				await UiDispatcher.YieldSliceAsync( token );
				if( token.IsCancellationRequested || canOpen?.Invoke() == false )
					return;
				if( _window is { } alreadyOpen )
				{
					alreadyOpen.Activate();
					completed = true;
					return;
				}

				if( page is null )
				{
					page = createPage();
					CurrentPage = page;
					CloseOpenPopups( page.XamlRoot );
					await UiDispatcher.YieldSliceAsync( token );
					if( token.IsCancellationRequested || canOpen?.Invoke() == false )
						return;
				}
				else
				{
					CurrentPage = page;
				}

				Window window = WindowHelper.CreateWindow<Window>( presetName: activeKey, activated: false, withFrame: true, persistBounds: true );
				createdWindow = window;
				_window = window;
				window.Closed += OnClosed;

				await UiDispatcher.YieldSliceAsync( token );
				if( token.IsCancellationRequested || !ReferenceEquals( _window, window ) )
					return;

				AttachPageToWindow( page, window, minimal, activeKey, attachFrameContent: true );
				WindowHelper.RegisterPageWindow( page, window );

				await UiDispatcher.YieldSliceAsync( token );
				if( token.IsCancellationRequested || !ReferenceEquals( _window, window ) )
					return;

				window.Activate();
				await UiDispatcher.YieldSliceAsync( token );
				if( token.IsCancellationRequested || !ReferenceEquals( _window, window ) )
					return;

				WindowPreset activePreset = minimal ? ResolveMinimalPreset( activeKey ) : WindowHelper.Preset( activeKey );
				WindowHelper.FinishActivation( window, activePreset );
				completed = true;
			}
			finally
			{
				if( !completed )
				{
					if( createdWindow is not null )
					{
						createdWindow.Closed -= OnClosed;
						if( createdWindow.Content is Frame frame )
							frame.Content = null;
						createdWindow.Content = null;
						if( page is not null )
						{
							page.HostWindow = null;
							WindowHelper.UnregisterPageWindow( page );
						}
						if( ReferenceEquals( _window, createdWindow ) )
							_window = null;
						try { createdWindow.Close(); }
						catch { }
					}

					if( detachedFromHome is not null
						&& wasDockedOpen
						&& !_suppressDockRestore
						&& canOpen?.Invoke() != false
						&& HackApp.HomePage is { } restoreHome )
					{
						detachedFromHome.HostWindow = null;
						detachedFromHome.SetHostMode( isDocked: true );
						showDocked( restoreHome, detachedFromHome );
					}
				}
			}
		}

		private void CancelInFlightDetach( bool suppressDockRestore )
		{
			if( _detachCts is { } cts )
			{
				_suppressDockRestore = suppressDockRestore;
				cts.Cancel();
			}
		}

		public void Detach()
		{
			if( canOpen?.Invoke() == false )
			{
				Close();
				return;
			}
			CancelInFlightDetach( suppressDockRestore: false );
			if( _window is { } open )
			{
				open.Activate();
				return;
			}
			TPage page = ( HackApp.HomePage is { } home ? takeForDetach( home ) : null ) ?? CurrentPage ?? createPage();
			CloseOpenPopups( page.XamlRoot );
			CurrentPage = page;
			bool minimal = getMinimal();
			string activeKey = minimal ? minimalPresetKey : presetKey;
			Window window = WindowHelper.CreateWindowForExistingPage( page, presetName: activeKey );
			AttachPageToWindow( page, window, minimal, activeKey, attachFrameContent: false );
			_window = window;
			window.Closed += OnClosed;
		}

		private void AttachPageToWindow( TPage page, Window window, bool minimal, string activeKey, bool attachFrameContent )
		{
			page.HostWindow = window;
			page.SetHostMode( isDocked: false );
			ConfigureDetachedPopups( page );
			page.SetMinimalMode( minimal );
			if( minimal )
				ApplyMinimalSize( window, activeKey );
			if( attachFrameContent && window.Content is Frame frame )
				frame.Content = page;
		}

		public void SetMinimal( bool minimal )
		{
			setMinimal( minimal );
			UIStorage.SaveSafe();
			CurrentPage?.SetMinimalMode( minimal );
			if( _window is { } win )
			{
				string targetKey = minimal ? minimalPresetKey : presetKey;
				WindowHelper.RetargetTrackedWindow( win, targetKey );
				if( minimal )
					ApplyMinimalSize( win, targetKey );
				else
					WindowHelper.ApplyPreset( win, WindowHelper.Preset( targetKey ) );
			}
			else if( HackApp.HomePage is { } home && isDrawerOpen( home ) )
			{
				refreshDocked( home );
			}
		}

		public void Dock()
		{
			CancelInFlightDetach( suppressDockRestore: false );
			if( _window is not { } win || CurrentPage is not { } page )
			{
				Show();
				return;
			}
			if( HackApp.HomePage is not { } home )
				return;

			CloseOpenPopups( page.XamlRoot );
			win.Closed -= OnClosed;
			page.HostWindow = null;
			page.SetHostMode( isDocked: true );
			if( win.Content is Frame frame )
				frame.Content = null;
			win.Content = null;
			WindowHelper.UnregisterPageWindow( page );
			_window = null;
			win.Close();

			showDocked( home, page );
			HackApp.Window?.Activate();
		}

		private static void CloseOpenPopups( XamlRoot? root )
		{
			if( root is null )
				return;
			try
			{
				foreach( Popup popup in VisualTreeHelper.GetOpenPopupsForXamlRoot( root ) )
					popup.IsOpen = false;
			}
			catch
			{
			}
		}

		private static void ConfigureDetachedPopups( Page page )
		{
#if WINDOWS
			if( page.Content is not Panel root )
				return;
			for( int i = 0; i < root.Children.Count; i++ )
			{
				if( root.Children[ i ] is Popup popup && !popup.IsOpen )
					popup.ShouldConstrainToRootBounds = false;
			}
#else
			_ = page;
#endif
		}

		private void OnClosed( object sender, WindowEventArgs args )
		{
			if( sender is Window win )
				win.Closed -= OnClosed;
			if( CurrentPage is { } page )
			{
				page.HostWindow = null;
				WindowHelper.UnregisterPageWindow( page );
			}
			CurrentPage = null;
			_window = null;
		}

		private WindowPreset ResolveMinimalPreset( string key )
		{
			WindowPreset preset = WindowHelper.Preset( key );
			return preset.HasSavedSize
				? preset
				: preset with
				{
					Width = Math.Max( preset.Width, minimalSize.Width ),
					Height = Math.Max( preset.Height, minimalSize.Height ),
				};
		}

		private void ApplyMinimalSize( Window window, string key )
			=> WindowHelper.ApplyPreset( window, ResolveMinimalPreset( key ), forceRestoreIfMaximized: true );
	}
}
