using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;
using HackPDM.Core.Pdm;
using HackPDM.Infrastructure;
using HackPDM.Windowing;

using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace HackPDM.Dialogs;

public sealed partial class MessageBox : Page
{
	private const int ButtonRow = 3;

	internal sealed record OpenDialog(
		int Id, string Caption, string Message, MessageBoxButtons Buttons, DateTimeOffset OpenedAt, MessageBox Page );

	private static readonly Lock OpenGate = new();
	private static readonly List<OpenDialog> Open = [];
	private static int _nextDialogId;

	private TaskCompletionSource<DialogResult>? _result;
	private Window? _window;
	private Button? _defaultButton;
	private OpenDialog? _entry;
	private bool _closed;

	internal static event Action<OpenDialog, bool, DialogResult?>? DialogChanged;
	internal static IReadOnlyList<OpenDialog> OpenDialogs
	{
		get
		{
			lock( OpenGate )
				return [ .. Open ];
		}
	}

	internal static IReadOnlyList<DialogResult> ResultsFor( MessageBoxButtons buttons ) => LayoutFor( buttons ).Results;
	internal void RespondForAutomation( DialogResult result ) => this.Close( result );

	public MessageBox() => this.InitializeComponent();

	private static (DialogResult[] Results, int DefaultIndex) LayoutFor( MessageBoxButtons buttons ) => buttons switch
	{
		MessageBoxButtons.OKCancel => ( [ DialogResult.Cancel, DialogResult.OK ], 1 ),
		MessageBoxButtons.AbortRetryIgnore => ( [ DialogResult.Abort, DialogResult.Retry, DialogResult.Ignore ], 1 ),
		MessageBoxButtons.YesNoCancel => ( [ DialogResult.Cancel, DialogResult.No, DialogResult.Yes ], 2 ),
		MessageBoxButtons.YesNo => ( [ DialogResult.No, DialogResult.Yes ], 1 ),
		MessageBoxButtons.RetryCancel => ( [ DialogResult.Cancel, DialogResult.Retry ], 1 ),
		MessageBoxButtons.CancelTryContinue => ( [ DialogResult.Cancel, DialogResult.TryAgain, DialogResult.Continue ], 2 ),
		_ => ( [ DialogResult.OK ], 0 ),
	};

	private void Populate(
		string message, MessageBoxButtons buttons, MessageBoxIcon icon,
		Window window, TaskCompletionSource<DialogResult> result, string caption )
	{
		this._window = window;
		this._result = result;
		this.TrackOpenDialog( caption, message, buttons, result );
		this.ApplyBody( message, icon );
		DialogResult defaultResult = this.BuildButtons( buttons );
		this.WireFocusAndKeyboard( buttons, defaultResult );
	}

	private void TrackOpenDialog(
		string caption, string message, MessageBoxButtons buttons, TaskCompletionSource<DialogResult> result )
	{
		OpenDialog entry = new(
			Interlocked.Increment( ref _nextDialogId ), caption, message, buttons, DateTimeOffset.Now, this );
		this._entry = entry;
		lock( OpenGate ) {
			Open.Add( entry );
		}
		NotifyDialogChanged( entry, true, null );
		_ = result.Task.ContinueWith( t =>
		{
			RemoveOpenEntry( entry );
			DialogResult? answer = t.IsCompletedSuccessfully ? t.Result : null;
			UiDispatcher.RunOrPost( () => NotifyDialogChanged( entry, false, answer ) );
		}, TaskScheduler.Default );
	}

	private void MarkClosed()
	{
		this._closed = true;
		RemoveOpenEntry( this._entry );
	}

	private static void RemoveOpenEntry( OpenDialog? entry )
	{
		if( entry is null ) {
			return;
		}
		lock( OpenGate ) {
			_ = Open.Remove( entry );
		}
	}

	private static bool HasOpenDialogs()
	{
		lock( OpenGate ) {
			return Open.Count > 0;
		}
	}

	private static Window? GetTopmostOpenDialogWindow()
	{
		lock( OpenGate ) {
			for( int i = Open.Count - 1; i >= 0; i-- ) {
				if( Open[ i ].Page._window is { } openWindow ) {
					return openWindow;
				}
			}
		}
		return null;
	}

	private void ApplyBody( string message, MessageBoxIcon icon )
	{
		this.MessageText.Text = message;
		(string glyph, string brushKey)? spec = icon switch
		{
			MessageBoxIcon.Error => ( "\uEA39", "ErrorBrush" ),
			MessageBoxIcon.Warning => ( "\uE7BA", "TertiaryBrush" ),
			MessageBoxIcon.Question => ( "\uE9CE", "PrimaryBrush" ),
			MessageBoxIcon.Information => ( "\uE946", "PrimaryBrush" ),
			_ => null,
		};
		if( spec is not (string glyph, string brushKey) ) {
			return;
		}
		this.IconGlyph.Glyph = glyph;
		if( ThemeResources.TryGetBrush<Brush>( brushKey ) is { } fg ) {
			this.IconGlyph.Foreground = fg;
		}
		this.IconGlyph.Visibility = Visibility.Visible;
	}

	private DialogResult BuildButtons( MessageBoxButtons buttons )
	{
		(DialogResult[] results, int defaultIndex) = LayoutFor( buttons );
		ReadOnlySpan<int> cols = results.Length switch { 1 => [ 3 ], 2 => [ 2, 3 ], _ => [ 0, 2, 3 ] };
		for( int i = 0; i < results.Length; i++ ) {
			DialogResult res = results[ i ];
			bool isDefault = i == defaultIndex;
			Button btn = new()
			{
				Content = res == DialogResult.TryAgain ? "Try" : res.ToString(),
				Style = (Style)this.Resources[ isDefault ? "ChoiceDefaultButtonStyle" : "ChoiceButtonStyle" ],
				HorizontalAlignment = HorizontalAlignment.Stretch,
				VerticalAlignment = VerticalAlignment.Center,
				Height = 32,
			};
			btn.Click += ( _, _ ) => this.Close( res );
			btn.SetGrid( ButtonRow, cols[ i ] );
			this.RootGrid.Children.Add( btn );
			if( isDefault ) {
				this._defaultButton = btn;
			}
		}
		return results[ defaultIndex ];
	}

	private void WireFocusAndKeyboard( MessageBoxButtons buttons, DialogResult defaultResult )
	{
		_ = buttons;
		void FocusDefault()
		{
			this._defaultButton?.Focus( FocusState.Programmatic );
		}
		if( this.IsLoaded ) {
			FocusDefault();
		} else {
			this.Loaded += ( _, _ ) => FocusDefault();
		}

		this.KeyDown += ( _, e ) =>
		{
			if( e.Handled ) {
				return;
			}
			if( e.Key == Windows.System.VirtualKey.Escape ) {
				e.Handled = true;
				this.Close( DialogResult.Cancel );
			} else if( e.Key == Windows.System.VirtualKey.Enter
				&& ( this.XamlRoot is null
					|| FocusManager.GetFocusedElement( this.XamlRoot ) is not Button focused
					|| ReferenceEquals( focused, this._defaultButton ) ) ) {
				e.Handled = true;
				this.Close( defaultResult );
			}
		};
	}

	private void Close( DialogResult result )
	{
		this._result?.TrySetResult( result );
		this._window?.Close();
	}

	private static void NotifyDialogChanged( OpenDialog entry, bool opened, DialogResult? answer )
	{
		try {
			DialogChanged?.Invoke( entry, opened, answer );
		} catch {
		}
	}

	internal static async Task<DialogResult> ShowAsync(
		string message, string? caption, MessageBoxButtons buttons, MessageBoxIcon icon )
	{
		TaskCompletionSource<DialogResult> result = new( TaskCreationOptions.RunContinuationsAsynchronously );
		try {
			await UiDispatcher.Current.RunAsync( () => OpenDialogWindow( message, caption, buttons, icon, result ) );
		} catch( Exception ex ) {
			HackLogger.Warn(
				nameof( MessageBox ), $"XAML MessageBox failed; falling back to native dialog: {ex.Message}", ex );
			result.TrySetResult(
				ShowNative( message, caption ?? "Information", (uint)buttons | (uint)icon | 0x00040000u ) );
		}
		return await result.Task;
	}

	private static void OpenDialogWindow(
		string message, string? caption, MessageBoxButtons buttons, MessageBoxIcon icon,
		TaskCompletionSource<DialogResult> result )
	{
		MessageBox page = new();
		string resolvedTitle = string.IsNullOrWhiteSpace( caption ) ? "Info" : caption;
		Window? owner = GetTopmostOpenDialogWindow() ?? WindowHelper.GetActiveWindow();
		Window window = WindowHelper.CreateWindow<Window>(
			WindowHelper.Presets.MessageBox, activated: false, persistBounds: false, title: resolvedTitle );
		try {
			if( ReferenceEquals( owner, window ) ) {
				owner = HackApp.Window;
			}
			(int width, int height) = DialogRules.ComputeDialogSize( message, icon != MessageBoxIcon.None );
#if WINDOWS
			IntPtr ownerHwnd = ResolveOwnerHandle( owner );
			ConfigureWindowsDialog( window, owner, ownerHwnd, width, height );
#else
			ConfigureNonDialogPresenter( window.AppWindow?.Presenter as OverlappedPresenter );
			WindowHelper.ResizeWindow( window, width, height );
#endif
			if( window.Content is Frame frame ) {
				frame.Content = page;
			} else {
				window.Content = page;
			}
			page.Populate( message, buttons, icon, window, result, resolvedTitle );
			window.Activate();
#if !WINDOWS
			WindowHelper.FinishActivation( window, WindowHelper.Preset( WindowHelper.Presets.MessageBox ) with
			{
				Title = resolvedTitle,
				Width = width,
				Height = height,
				IsMaximized = false,
			} );
#endif
			window.Closed += ( _, _ ) =>
			{
				page.MarkClosed();
				result.TrySetResult( DialogResult.Cancel );
				RestoreOwnerAfterDialogClose( window, owner );
			};
		} catch {
			page.MarkClosed();
			try {
				window.Close();
			} catch {
			}
			throw;
		}
	}

	private static void RestoreOwnerAfterDialogClose( Window closedWindow, Window? owner )
	{
		Window? nextDialog = GetTopmostOpenDialogWindow();
		if( nextDialog is not null && !ReferenceEquals( nextDialog, closedWindow ) ) {
			_ = TryActivateWindow( nextDialog, reenableOwner: true );
			return;
		}
		if( HasOpenDialogs() ) {
			return;
		}
		Window? target = owner is not null && !ReferenceEquals( owner, closedWindow ) && !IsClosedDialogWindow( owner )
			? owner
			: HackApp.Window;
		if( target is not null && !ReferenceEquals( target, closedWindow ) ) {
			if( !TryActivateWindow( target, reenableOwner: true )
				&& !ReferenceEquals( target, HackApp.Window )
				&& HackApp.Window is { } mainWindow
				&& !ReferenceEquals( mainWindow, closedWindow ) ) {
				_ = TryActivateWindow( mainWindow, reenableOwner: true );
			}
		}
	}

	private static bool IsClosedDialogWindow( Window window )
	{
		MessageBox? page = window.Content switch
		{
			MessageBox direct => direct,
			Frame { Content: MessageBox framed } => framed,
			_ => null,
		};
		return page?._closed == true;
	}

	private static bool TryActivateWindow( Window window, bool reenableOwner )
	{
		try {
			if( reenableOwner ) {
				WindowHelper.EnsureWindowEnabled( window );
			}
			window.Activate();
			return true;
		} catch {
			return false;
		}
	}

	private static void ConfigureNonDialogPresenter( OverlappedPresenter? presenter )
	{
		if( presenter is null ) {
			return;
		}
		try {
			presenter.IsMaximizable = false;
			presenter.IsMinimizable = false;
		} catch {
		}
	}

	private static DialogResult ShowNative( string message, string title, uint type )
	{
#if WINDOWS
		return (DialogResult)MsgBox( ResolveNativeOwnerHandle(), message, title, type );
#else
		HackLogger.Warn(
			nameof( MessageBox ), $"[Native MessageBox Fallback] XAML dialog unavailable for '{title}': {message}" );
		return DialogRules.FailClosedNativeResult();
#endif
	}

#if WINDOWS
	private static void ConfigureWindowsDialog( Window window, Window? owner, IntPtr ownerHwnd, int width, int height )
	{
		IntPtr dialogHwnd = WindowHelper.TryGetHandle( window );
		bool hasOwner = WindowHelper.TrySetOwner( dialogHwnd, ownerHwnd );

		if( window.AppWindow is { } appWindow ) {
			try {
				appWindow.IsShownInSwitchers = false;
			} catch {
			}
			try {
				OverlappedPresenter dialogPresenter = OverlappedPresenter.CreateForDialog();
				ConfigureNonDialogPresenter( dialogPresenter );
				if( hasOwner ) {
					try {
						dialogPresenter.IsModal = true;
					} catch {
					}
				}
				appWindow.SetPresenter( dialogPresenter );
			} catch {
				ConfigureNonDialogPresenter( appWindow.Presenter as OverlappedPresenter );
			}
		}

		WindowHelper.CenterOverWindow( window, owner, width, height );
	}

	private static IntPtr ResolveOwnerHandle( Window? owner )
	{
		IntPtr hwnd = WindowHelper.TryGetHandle( owner );
		return hwnd != IntPtr.Zero ? hwnd : WindowHelper.MainWindowHandle;
	}

	private static IntPtr ResolveNativeOwnerHandle()
	{
		if( !UiDispatcher.Current.HasThreadAccess ) {
			return IntPtr.Zero;
		}
		return WindowHelper.MainWindowHandle != IntPtr.Zero
			? WindowHelper.MainWindowHandle
			: WindowHelper.TryGetHandle( HackApp.Window );
	}

	[LibraryImport( "User32.dll", EntryPoint = "MessageBoxW", StringMarshalling = StringMarshalling.Utf16 )]
	private static partial int MsgBox( IntPtr hWnd, string lpText, string lpCaption, uint uType );
#endif
}