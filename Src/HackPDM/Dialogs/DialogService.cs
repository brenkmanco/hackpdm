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

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
#if WINDOWS
using Microsoft.UI.Xaml.Controls.Primitives;
#endif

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
	private readonly DockablePanelController<StatusDialogView> _status = new( new(
		DockPanelKind.Status,
		WindowHelper.Presets.StatusDialogView,
		WindowHelper.Presets.StatusDialogViewMinimal,
#if WINDOWS
		( 920, 170 ),
#else
		( 920, 420 ),
#endif
		static () => UIStorage.WorkspaceLayout.StatusMinimalMode,
		static v => UIStorage.WorkspaceLayout.StatusMinimalMode = v,
		static () => new StatusDialogView() ) );

	private readonly DockablePanelController<SearchOdooView> _search = new( new(
		DockPanelKind.Search,
		WindowHelper.Presets.SearchOdooView,
		WindowHelper.Presets.SearchOdooViewMinimal,
		( 980, 320 ),
		static () => UIStorage.WorkspaceLayout.SearchMinimalMode,
		static v => UIStorage.WorkspaceLayout.SearchMinimalMode = v,
		static () => new SearchOdooView(),
		static () => !AppComposition.Session.IsVersionMismatch ) );

	internal StatusDialogView? CurrentStatusPage => _status.CurrentPage;
	internal SearchOdooView? CurrentSearchPage => _search.CurrentPage;

	public Task<DialogResult> ShowMessageAsync(
		string message,
		string? caption = null,
		MessageBoxButtons buttons = MessageBoxButtons.OK,
		MessageBoxIcon icon = MessageBoxIcon.Information )
	{
		if( AutomationDialogScope.TryAutoAnswer( message, caption, buttons, out DialogResult automated ) ) {
			HackLogger.Info( "Automation", $"Auto-answered dialog '{caption}' with {automated}: {message}" );
			return Task.FromResult( automated );
		}
		return MessageBox.ShowAsync( message, caption, buttons, icon );
	}

	public async Task<bool> ConfirmAsync( string message, string caption, MessageBoxIcon icon = MessageBoxIcon.Question )
		=> DialogRules.IsConfirmResultApproved(
			await ShowMessageAsync( message, caption, MessageBoxButtons.YesNoCancel, icon ) );

	public void ShowStatusWindow() => UiDispatcher.RunOrPost( _status.Show );
	public void ToggleStatusWindow() => UiDispatcher.RunOrPost( _status.Toggle );
	public void CloseStatusWindow() => UiDispatcher.RunOrPost( _status.Close );
	public void DetachStatusWindow() => UiDispatcher.RunOrPost( () => _ = _status.DetachOnUiAsync() );
	public Task DetachStatusWindowAsync( CancellationToken token = default ) => _status.DetachOnUiAsync( token );
	public void DockStatusWindow() => UiDispatcher.RunOrPost( _status.Dock );
	public void SetStatusMinimalMode( bool minimal ) => UiDispatcher.RunOrPost( () => _status.SetMinimal( minimal ) );
	public void ShowFullStatusWindow() => UiDispatcher.RunOrPost( _status.ShowFull );

	public void ShowSearchWindow() => UiDispatcher.RunOrPost( _search.Show );
	public void ToggleSearchWindow() => UiDispatcher.RunOrPost( _search.Toggle );
	public void CloseSearchWindow() => UiDispatcher.RunOrPost( _search.Close );
	public void DetachSearchWindow() => UiDispatcher.RunOrPost( () => _ = _search.DetachOnUiAsync() );
	public Task DetachSearchWindowAsync( CancellationToken token = default ) => _search.DetachOnUiAsync( token );
	public void DockSearchWindow() => UiDispatcher.RunOrPost( _search.Dock );
	public void SetSearchMinimalMode( bool minimal ) => UiDispatcher.RunOrPost( () => _search.SetMinimal( minimal ) );
	public void ShowFullSearchWindow() => UiDispatcher.RunOrPost( _search.ShowFull );

	private sealed record PanelSpec<TPage>(
		DockPanelKind Kind, string PresetKey, string MinimalPresetKey, (int Width, int Height) MinimalSize,
		Func<bool> GetMinimal, Action<bool> SetMinimal, Func<TPage> CreatePage, Func<bool>? CanOpen = null )
		where TPage : Page, IDockablePanel;

	private sealed class DockablePanelController<TPage>( PanelSpec<TPage> spec ) where TPage : Page, IDockablePanel
	{
		private Window? _window;
		private Task? _detachTask;
		private CancellationTokenSource? _detachCts;
		private bool _suppressDockRestore;

		public TPage? CurrentPage { get; private set; }

		public void ShowFull()
		{
			SetMinimal( false );
			Show();
		}

		public void Show()
		{
			if( !EnsureCanOpenOrActivate( cancelInFlightDetach: true ) )
				return;
			if( HackApp.HomePage is { } home ) {
				home.ShowDrawer( spec.Kind, CurrentPage ??= spec.CreatePage() );
				if( UiLockPolicy.ShouldActivateWindowOnStatusShow( MessageBox.OpenDialogs.Count > 0 ) )
					HackApp.Window?.Activate();
				return;
			}
			DetachSync();
		}

		public void Toggle()
		{
			bool isDockedOpen = HackApp.HomePage is { } home && home.IsDrawerOpen( spec.Kind );
			if( DialogRules.ResolveToggleAction( _window is not null, isDockedOpen ) == PanelToggleAction.Close )
				Close();
			else
				Show();
		}

		public void Close()
		{
			CancelInFlightDetach( suppressDockRestore: true );
			if( _window is { } win )
				win.Close();
			else
				HackApp.HomePage?.HideDrawerImmediate( spec.Kind );
		}

		public Task DetachOnUiAsync( CancellationToken token = default )
			=> UiDispatcher.RunAsync( () => DetachAsync( token ), token );

		public async Task DetachAsync( CancellationToken token = default )
		{
			while( _detachTask is { IsCompleted: false } inFlight ) {
				try {
					await inFlight.WaitAsync( token );
				} catch when( !token.IsCancellationRequested ) { }
			}
			token.ThrowIfCancellationRequested();
			if( !EnsureCanOpenOrActivate() )
				return;

			CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource( token );
			_suppressDockRestore = false;
			_detachCts = linkedCts;
			_detachTask = DetachCoreAsync( linkedCts.Token );
			try {
				await _detachTask;
			} finally {
				if( ReferenceEquals( _detachCts, linkedCts ) ) {
					_detachCts = null;
					_detachTask = null;
				}
				linkedCts.Dispose();
			}
		}

		public void SetMinimal( bool minimal )
		{
			spec.SetMinimal( minimal );
			UIStorage.SaveSafe();
			CurrentPage?.SetMinimalMode( minimal );
			if( _window is { } win ) {
				WindowStateTracker.RetargetTrackedWindow( win, ActivePresetKey( minimal ) );
				WindowHelper.ApplyPreset( win, PresetFor( minimal ), forceRestoreIfMaximized: minimal );
			} else if( HackApp.HomePage is { } home && home.IsDrawerOpen( spec.Kind ) ) {
				home.RefreshDrawer( spec.Kind );
			}
		}

		public void Dock()
		{
			CancelInFlightDetach( suppressDockRestore: false );
			if( _window is not { } win || CurrentPage is not { } page ) {
				Show();
				return;
			}
			if( HackApp.HomePage is not { } home )
				return;
			CloseOpenPopups( page.XamlRoot );
			ResetDetachedPopups( page );
			page.SetHostMode( isDocked: true );
			this.UnbindWindow( win, page, clearContent: true, closeWindow: true );
			home.ShowDrawer( spec.Kind, page );
			if( UiLockPolicy.ShouldActivateWindowOnStatusShow( MessageBox.OpenDialogs.Count > 0 ) )
				HackApp.Window?.Activate();
		}

		private bool CanOpen() => spec.CanOpen?.Invoke() != false;
		private string ActivePresetKey( bool minimal ) => minimal ? spec.MinimalPresetKey : spec.PresetKey;

		private WindowPreset PresetFor( bool minimal )
		{
			WindowPreset preset = WindowHelper.Preset( ActivePresetKey( minimal ) );
			if( !minimal || preset.HasSavedSize )
				return preset;
			return preset with {
				Width = Math.Max( preset.Width, spec.MinimalSize.Width ),
				Height = Math.Max( preset.Height, spec.MinimalSize.Height ),
			};
		}

		private bool EnsureCanOpenOrActivate( bool cancelInFlightDetach = false )
		{
			if( !CanOpen() ) {
				Close();
				return false;
			}
			if( cancelInFlightDetach )
				CancelInFlightDetach( suppressDockRestore: false );
			if( _window is { } open ) {
				if( UiLockPolicy.ShouldActivateWindowOnStatusShow( MessageBox.OpenDialogs.Count > 0 ) )
					open.Activate();
				return false;
			}
			return true;
		}

		private void DetachSync()
		{
			TPage page = HackApp.HomePage?.TakeDrawerPageForDetach<TPage>( spec.Kind ) ?? CurrentPage ?? spec.CreatePage();
			CloseOpenPopups( page.XamlRoot );
			CurrentPage = page;
			bool minimal = spec.GetMinimal();
			Window window = WindowHelper.CreateWindowForExistingPage( page, presetName: ActivePresetKey( minimal ) );
			AttachPageToWindow( page, window, minimal, attachFrameContent: false );
			_window = window;
			window.Closed += OnClosed;
		}

		private async Task DetachCoreAsync( CancellationToken token )
		{
			HomeView? startHome = HackApp.HomePage;
			bool wasDockedOpen = startHome is not null && startHome.IsDrawerOpen( spec.Kind );
			TPage? detachedFromHome = startHome?.TakeDrawerPageForDetach<TPage>( spec.Kind );
			TPage? page = detachedFromHome ?? CurrentPage;
			Window? createdWindow = null;
			bool completed = false;

			try {
				CloseOpenPopups( page?.XamlRoot );
				bool minimal = spec.GetMinimal();
				string activeKey = ActivePresetKey( minimal );

				if( !await UiDispatcher.TryYieldSliceAsync( token ) || !CanOpen() )
					return;
				if( _window is { } alreadyOpen ) {
					alreadyOpen.Activate();
					completed = true;
					return;
				}
				if( page is null ) {
					page = spec.CreatePage();
					CurrentPage = page;
					CloseOpenPopups( page.XamlRoot );
					if( !await UiDispatcher.TryYieldSliceAsync( token ) || !CanOpen() )
						return;
				} else {
					CurrentPage = page;
				}

				Window window = WindowHelper.CreateWindow<Window>(
					presetName: activeKey, activated: false, withFrame: true, persistBounds: true );
				createdWindow = window;
				_window = window;
				window.Closed += OnClosed;
				if( !await YieldWhileActiveAsync( window, token ) )
					return;

				AttachPageToWindow( page, window, minimal, attachFrameContent: true );
				WindowHelper.RegisterPageWindow( page, window );
				if( !await YieldWhileActiveAsync( window, token ) )
					return;

				window.Activate();
				if( !await YieldWhileActiveAsync( window, token ) )
					return;

				WindowHelper.FinishActivation( window, PresetFor( minimal ) );
				completed = true;
			} finally {
				if( !completed )
					RollbackFailedDetach( createdWindow, page, detachedFromHome, wasDockedOpen );
			}
		}

		private async Task<bool> YieldWhileActiveAsync( Window window, CancellationToken token )
			=> await UiDispatcher.TryYieldSliceAsync( token ) && ReferenceEquals( _window, window );

		private void CancelInFlightDetach( bool suppressDockRestore )
		{
			if( _detachCts is not { } cts )
				return;
			_suppressDockRestore = suppressDockRestore;
			cts.Cancel();
		}

		private void RollbackFailedDetach(
			Window? createdWindow, TPage? page, TPage? detachedFromHome, bool wasDockedOpen )
		{
			if( createdWindow is not null )
				UnbindWindow( createdWindow, page, clearContent: true, closeWindow: true );
			if( detachedFromHome is not null
				&& wasDockedOpen
				&& !_suppressDockRestore
				&& CanOpen()
				&& HackApp.HomePage is { } home ) {
				detachedFromHome.HostWindow = null;
				home.ShowDrawer( spec.Kind, detachedFromHome );
			}
		}

		private void UnbindWindow( Window window, TPage? page, bool clearContent, bool closeWindow )
		{
			window.Closed -= OnClosed;
			if( clearContent ) {
				if( window.Content is Frame frame )
					frame.Content = null;
				window.Content = null;
			}
			if( page is not null ) {
				page.HostWindow = null;
				WindowHelper.UnregisterPageWindow( page );
			}
			if( ReferenceEquals( _window, window ) )
				_window = null;
			if( closeWindow ) {
				try {
					window.Close();
				} catch { }
			}
		}

		private void AttachPageToWindow( TPage page, Window window, bool minimal, bool attachFrameContent )
		{
			page.HostWindow = window;
			page.SetHostMode( isDocked: false );
			ConfigureDetachedPopups( page );
			page.SetMinimalMode( minimal );
			if( minimal )
				WindowHelper.ApplyPreset( window, PresetFor( minimal: true ), forceRestoreIfMaximized: true );
			if( attachFrameContent && window.Content is Frame frame )
				frame.Content = page;
		}

		private void OnClosed( object sender, WindowEventArgs args )
		{
			if( sender is Window win )
				UnbindWindow( win, CurrentPage, clearContent: false, closeWindow: false );
			CurrentPage = null;
			_window = null;
		}

		private static void CloseOpenPopups( XamlRoot? root )
			=> UiLockCoordinator.CloseOpenPopups( root );

		private static void ConfigureDetachedPopups( Page page )
			=> SetClosedPopupConstraint( page, constrainToRootBounds: false );

		private static void ResetDetachedPopups( Page page )
			=> SetClosedPopupConstraint( page, constrainToRootBounds: true );

		private static void SetClosedPopupConstraint( Page page, bool constrainToRootBounds )
		{
#if WINDOWS
			if( page.Content is not Panel root )
				return;
			foreach( UIElement child in root.Children ) {
				if( child is Popup { IsOpen: false } popup )
					popup.ShouldConstrainToRootBounds = constrainToRootBounds;
			}
#else
			_ = ( page, constrainToRootBounds );
#endif
		}
	}
}