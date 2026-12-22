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
	public void DetachStatusWindow() => UiDispatcher.RunOrPost( () => _ = _status.DetachAndObserveAsync() );
	public Task DetachStatusWindowAsync( CancellationToken token = default ) => _status.DetachOnUiAsync( token );
	public void DockStatusWindow() => UiDispatcher.RunOrPost( _status.Dock );
	public void SetStatusMinimalMode( bool minimal ) => UiDispatcher.RunOrPost( () => _status.SetMinimal( minimal ) );
	public void ShowFullStatusWindow() => UiDispatcher.RunOrPost( _status.ShowFull );

	public void ShowSearchWindow() => UiDispatcher.RunOrPost( _search.Show );
	public void ToggleSearchWindow() => UiDispatcher.RunOrPost( _search.Toggle );
	public void CloseSearchWindow() => UiDispatcher.RunOrPost( _search.Close );
	public void DetachSearchWindow() => UiDispatcher.RunOrPost( () => _ = _search.DetachAndObserveAsync() );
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
		private PanelTransitionState _state;
		private Window? _window;
		private Window? _pendingWindow;
		private Task? _detachTask;
		private CancellationTokenSource? _detachCts;

		public TPage? CurrentPage { get; private set; }

		public void ShowFull()
		{
			this.SetMinimal( false );
			this.Show();
		}

		public void Show()
		{
			if( !this.CanOpen() ) {
				this.Close();
				return;
			}
			bool inFlight = this._detachTask is { IsCompleted: false };
			if( !inFlight && this._window is { } open ) {
				if( UiLockPolicy.ShouldActivateWindowOnStatusShow( MessageBox.OpenDialogs.Count > 0 ) ) {
					open.Activate();
				}
				return;
			}
			this.Supersede( PanelIntent.Docked );
			if( this._window is { } halfBuilt ) {
				this._window = null;
				this.UnbindWindow( halfBuilt, this.CurrentPage, clearContent: true, closeWindow: true );
			}
			if( HackApp.HomePage is { } home ) {
				TPage page = this.CurrentPage ?? spec.CreatePage();
				this.CurrentPage = page;
				CloseOpenPopups( page.XamlRoot );
				ResetDetachedPopups( page );
				page.HostWindow = null;
				page.SetHostMode( isDocked: true );
				home.ShowDrawer( spec.Kind, page );
				if( UiLockPolicy.ShouldActivateWindowOnStatusShow( MessageBox.OpenDialogs.Count > 0 ) ) {
					HackApp.Window?.Activate();
				}
				return;
			}
			this.DetachSync();
		}

		public void Toggle()
		{
			bool isDockedOpen = HackApp.HomePage is { } home && home.IsDrawerOpen( spec.Kind );
			if( DialogRules.ResolveToggleAction( this._window is not null, isDockedOpen ) == PanelToggleAction.Close ) {
				this.Close();
			} else {
				this.Show();
			}
		}

		public void Close()
		{
			bool inFlight = this._detachTask is { IsCompleted: false };
			this.Supersede( PanelIntent.Closed );
			if( this._window is { } win ) {
				if( inFlight ) {
					TPage? page = this.CurrentPage;
					this.CurrentPage = null;
					this._window = null;
					this.UnbindWindow( win, page, clearContent: true, closeWindow: true );
				} else {
					win.Close();
				}
				return;
			}
			HackApp.HomePage?.HideDrawerImmediate( spec.Kind );
		}

		public async Task DetachAndObserveAsync()
		{
			try {
				await this.DetachOnUiAsync();
			} catch( OperationCanceledException ) {
			} catch( Exception ex ) {
				HackLogger.Error( "Dialogs", $"Failed to detach panel {spec.Kind}: {ex.Message}", ex );
			}
		}

		public Task DetachOnUiAsync( CancellationToken token = default )
			=> UiDispatcher.RunAsync( () => this.DetachAsync( token ), token );

		public async Task DetachAsync( CancellationToken token = default )
		{
			long beforeWaitGen = this._state.Generation;
			while( this._detachTask is { IsCompleted: false } inFlight ) {
				try {
					await inFlight.WaitAsync( token );
				} catch( OperationCanceledException ) when( !token.IsCancellationRequested ) {
				} catch( Exception ex ) when( !token.IsCancellationRequested ) {
					HackLogger.Warn( "Dialogs", $"Previous detach for panel {spec.Kind} faulted: {ex.Message}", ex );
				}
			}
			token.ThrowIfCancellationRequested();
			if( !this._state.Owns( beforeWaitGen ) || !this.EnsureCanOpenOrActivate() ) {
				return;
			}

			long gen = this.Supersede( PanelIntent.Detached );
			CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource( token );
			this._detachCts = linkedCts;
			this._detachTask = this.DetachCoreAsync( gen, linkedCts.Token );
			try {
				await this._detachTask;
			} finally {
				if( ReferenceEquals( this._detachCts, linkedCts ) ) {
					this._detachCts = null;
					this._detachTask = null;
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
			if( !this.CanOpen() ) {
				this.Close();
				return;
			}
			TPage? page = this.CurrentPage;
			Window? open = this._window;
			if( open is not null && page is not null && HackApp.HomePage is null ) {
				return;
			}
			if( this._detachTask is { IsCompleted: false } ) {
				this.Supersede( PanelIntent.Docked );
			}
			if( open is null || page is null ) {
				this.Show();
				return;
			}
			HomeView home = HackApp.HomePage!;
			this._state.Next( PanelIntent.Docked );
			CloseOpenPopups( page.XamlRoot );
			ResetDetachedPopups( page );
			page.SetHostMode( isDocked: true );
			this._window = null;
			this.UnbindWindow( open, page, clearContent: true, closeWindow: true );
			home.ShowDrawer( spec.Kind, page );
			if( UiLockPolicy.ShouldActivateWindowOnStatusShow( MessageBox.OpenDialogs.Count > 0 ) ) {
				HackApp.Window?.Activate();
			}
		}

		private bool CanOpen() => spec.CanOpen?.Invoke() != false;
		private string ActivePresetKey( bool minimal ) => DialogRules.ResolvePresetKey( minimal, spec.PresetKey, spec.MinimalPresetKey );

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

		private bool EnsureCanOpenOrActivate()
		{
			if( !this.CanOpen() ) {
				this.Close();
				return false;
			}
			if( this._window is { } open ) {
				if( UiLockPolicy.ShouldActivateWindowOnStatusShow( MessageBox.OpenDialogs.Count > 0 ) ) {
					open.Activate();
				}
				return false;
			}
			return true;
		}

		private void DetachSync()
		{
			if( !this.CanOpen() ) {
				this.Close();
				return;
			}
			bool inFlight = this._detachTask is { IsCompleted: false };
			if( !inFlight && this._window is { } open ) {
				if( UiLockPolicy.ShouldActivateWindowOnStatusShow( MessageBox.OpenDialogs.Count > 0 ) ) {
					open.Activate();
				}
				return;
			}

			long gen = this.Supersede( PanelIntent.Detached );
			if( this._window is { } halfBuilt ) {
				this._window = null;
				this.UnbindWindow( halfBuilt, this.CurrentPage, clearContent: true, closeWindow: true );
			}

			HomeView? startHome = HackApp.HomePage;
			bool wasDockedOpen = startHome is not null && startHome.IsDrawerOpen( spec.Kind );
			TPage? detachedFromHome = startHome?.TakeDrawerPageForDetach<TPage>( spec.Kind );
			TPage page = detachedFromHome ?? this.CurrentPage ?? spec.CreatePage();
			this.CurrentPage = page;
			CloseOpenPopups( page.XamlRoot );
			bool minimal = spec.GetMinimal();
			string activeKey = this.ActivePresetKey( minimal );

			Window? window = null;
			bool completed = false;
			try {
				window = WindowHelper.CreateWindow<Window>(
					presetName: activeKey, activated: false, withFrame: true, persistBounds: true );
				this._pendingWindow = window;
				window.Closed += this.OnClosed;

				AttachPageToWindow( page, window, minimal, attachFrameContent: true, applyPresetIfNotMinimal: false );
				WindowHelper.RegisterPageWindow( page, window );

				if( !this._state.Owns( gen ) || !ReferenceEquals( this._pendingWindow, window ) ) {
					return;
				}
				this._pendingWindow = null;
				this._window = window;

				window.Activate();
				if( this._state.Owns( gen ) && ReferenceEquals( this._window, window ) ) {
					WindowHelper.FinishActivation( window, this.PresetFor( minimal ) );
				}
				completed = this._state.Owns( gen ) && ReferenceEquals( this._window, window );
			} finally {
				if( !completed ) {
					this.RollbackFailedDetach( gen, window, page, detachedFromHome, wasDockedOpen );
				}
			}
		}

		private async Task DetachCoreAsync( long gen, CancellationToken token )
		{
			HomeView? startHome = HackApp.HomePage;
			bool wasDockedOpen = startHome is not null && startHome.IsDrawerOpen( spec.Kind );
			TPage? detachedFromHome = startHome?.TakeDrawerPageForDetach<TPage>( spec.Kind );
			TPage? page = detachedFromHome ?? this.CurrentPage;
			if( page is not null ) {
				this.CurrentPage = page;
			}
			Window? createdWindow = null;
			bool completed = false;

			try {
				CloseOpenPopups( page?.XamlRoot );
				bool minimal = spec.GetMinimal();
				string activeKey = this.ActivePresetKey( minimal );

				if( !await UiDispatcher.TryYieldSliceAsync( token ) || !this._state.Owns( gen ) || !this.CanOpen() )
					return;
				if( this._window is { } alreadyOpen ) {
					if( UiLockPolicy.ShouldActivateWindowOnStatusShow( MessageBox.OpenDialogs.Count > 0 ) ) {
						alreadyOpen.Activate();
					}
					completed = true;
					return;
				}
				if( page is null ) {
					page = spec.CreatePage();
					this.CurrentPage = page;
					CloseOpenPopups( page.XamlRoot );
					if( !await UiDispatcher.TryYieldSliceAsync( token ) || !this._state.Owns( gen ) || !this.CanOpen() )
						return;
				}

				Window window = WindowHelper.CreateWindow<Window>(
					presetName: activeKey, activated: false, withFrame: true, persistBounds: true );
				createdWindow = window;
				this._pendingWindow = window;
				window.Closed += this.OnClosed;
				if( !await this.YieldWhilePendingAsync( gen, window, token ) )
					return;

				// Re-read minimal mode and recompute activeKey after yields in case SetMinimal ran mid-detach.
				bool latestMinimal = spec.GetMinimal();
				string latestKey = this.ActivePresetKey( latestMinimal );
				bool presetChanged = !string.Equals( latestKey, activeKey, StringComparison.Ordinal );
				if( presetChanged ) {
					activeKey = latestKey;
					WindowStateTracker.RetargetTrackedWindow( window, activeKey );
				}
				minimal = latestMinimal;

				AttachPageToWindow( page, window, minimal, attachFrameContent: true, applyPresetIfNotMinimal: presetChanged );
				WindowHelper.RegisterPageWindow( page, window );
				this._pendingWindow = null;
				this._window = window;
				if( !await this.YieldWhileActiveAsync( gen, window, token ) )
					return;

				window.Activate();
				if( !await this.YieldWhileActiveAsync( gen, window, token ) )
					return;

				WindowHelper.FinishActivation( window, this.PresetFor( minimal ) );
				completed = this._state.Owns( gen ) && ReferenceEquals( this._window, window );
			} finally {
				if( !completed )
					this.RollbackFailedDetach( gen, createdWindow, page, detachedFromHome, wasDockedOpen );
			}
		}

		private async Task<bool> YieldWhilePendingAsync( long gen, Window window, CancellationToken token )
			=> await UiDispatcher.TryYieldSliceAsync( token )
				&& this._state.Owns( gen )
				&& ReferenceEquals( this._pendingWindow, window );

		private async Task<bool> YieldWhileActiveAsync( long gen, Window window, CancellationToken token )
			=> await UiDispatcher.TryYieldSliceAsync( token )
				&& this._state.Owns( gen )
				&& ReferenceEquals( this._window, window );

		private long Supersede( PanelIntent next )
		{
			long gen = this._state.Next( next );
			this._detachCts?.Cancel();
			this.TeardownPendingWindow();
			return gen;
		}

		private void TeardownPendingWindow()
		{
			if( this._pendingWindow is not { } pending ) {
				return;
			}
			this._pendingWindow = null;
			this.UnbindWindow( pending, this.CurrentPage, clearContent: true, closeWindow: true );
		}

		private void RollbackFailedDetach(
			long gen, Window? createdWindow, TPage? page, TPage? detachedFromHome, bool wasDockedOpen )
		{
			if( this._state.Owns( gen ) ) {
				if( createdWindow is not null ) {
					if( ReferenceEquals( this._pendingWindow, createdWindow ) ) {
						this._pendingWindow = null;
					}
					if( ReferenceEquals( this._window, createdWindow ) ) {
						this._window = null;
					}
					this.UnbindWindow( createdWindow, page, clearContent: true, closeWindow: true );
				}
				DetachCleanupAction action = this._state.ResolveDetachCleanup(
					gen,
					completed: false,
					hasDetachedFromHome: detachedFromHome is not null,
					wasDockedOpen: wasDockedOpen,
					canOpen: this.CanOpen() );
				if( action == DetachCleanupAction.RestoreDocked && detachedFromHome is not null ) {
					detachedFromHome.HostWindow = null;
					detachedFromHome.SetHostMode( isDocked: true );
					ResetDetachedPopups( detachedFromHome );
					if( HackApp.HomePage is { } home ) {
						home.ShowDrawer( spec.Kind, detachedFromHome );
						_ = this._state.TrySetIntent( gen, PanelIntent.Docked );
					} else {
						_ = this._state.TrySetIntent( gen, PanelIntent.Closed );
					}
				} else if( action != DetachCleanupAction.None ) {
					if( page is not null ) {
						ResetDetachedPopups( page );
						page.HostWindow = null;
						page.SetHostMode( isDocked: true );
					}
					_ = this._state.TrySetIntent( gen, PanelIntent.Closed );
				}
			} else if( createdWindow is not null ) {
				if( ReferenceEquals( this._pendingWindow, createdWindow ) ) {
					this._pendingWindow = null;
				}
				this.UnbindWindow( createdWindow, page: null, clearContent: true, closeWindow: true );
			}
		}

		private void UnbindWindow( Window window, TPage? page, bool clearContent, bool closeWindow )
		{
			window.Closed -= this.OnClosed;
			if( clearContent ) {
				if( window.Content is Frame frame && ( page is null || ReferenceEquals( frame.Content, page ) ) )
					frame.Content = null;
				window.Content = null;
			}
			if( page is not null ) {
				if( ReferenceEquals( page.HostWindow, window ) ) {
					page.HostWindow = null;
					page.SetHostMode( isDocked: true );
				}
				if( ReferenceEquals( WindowHelper.WindowOf( page ), window ) ) {
					WindowHelper.UnregisterPageWindow( page );
				}
			}
			if( ReferenceEquals( this._window, window ) )
				this._window = null;
			if( ReferenceEquals( this._pendingWindow, window ) )
				this._pendingWindow = null;
			if( closeWindow ) {
				try {
					window.Close();
				} catch { }
			}
		}

		private void AttachPageToWindow(
			TPage page,
			Window window,
			bool minimal,
			bool attachFrameContent,
			bool applyPresetIfNotMinimal )
		{
			page.HostWindow = window;
			page.SetHostMode( isDocked: false );
			ConfigureDetachedPopups( page );
			page.SetMinimalMode( minimal );
			if( minimal )
				WindowHelper.ApplyPreset( window, PresetFor( minimal: true ), forceRestoreIfMaximized: true );
			else if( applyPresetIfNotMinimal )
				WindowHelper.ApplyPreset( window, PresetFor( minimal: false ) );
			if( attachFrameContent && window.Content is Frame frame )
				frame.Content = page;
		}

		private void OnClosed( object sender, WindowEventArgs args )
		{
			if( sender is Window win )
				win.Closed -= this.OnClosed;
			bool isLive = ReferenceEquals( sender, this._window );
			bool isPending = ReferenceEquals( sender, this._pendingWindow );
			if( !this._state.TryHandleWindowClosed( isLive || isPending, out _ ) )
				return;

			this._detachCts?.Cancel();
			TPage? page = this.CurrentPage;
			this.CurrentPage = null;
			this._window = null;
			Window? pendingToClose = isPending ? null : this._pendingWindow;
			this._pendingWindow = null;

			if( sender is Window closingWindow )
				this.UnbindWindow( closingWindow, page, clearContent: false, closeWindow: false );
			if( pendingToClose is not null )
				this.UnbindWindow( pendingToClose, page, clearContent: true, closeWindow: true );
			if( page is not null ) {
				ResetDetachedPopups( page );
				page.HostWindow = null;
				page.SetHostMode( isDocked: true );
				WindowHelper.UnregisterPageWindow( page );
			}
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