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
	internal void RespondForAutomation( DialogResult result ) => Close( result );

	public MessageBox() => InitializeComponent();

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
		_window = window;
		_result = result;
		TrackOpenDialog( caption, message, buttons, result );
		ApplyBody( message, icon );
		DialogResult defaultResult = BuildButtons( buttons );
		WireFocusAndKeyboard( buttons, defaultResult );
	}

	private void TrackOpenDialog(
		string caption, string message, MessageBoxButtons buttons, TaskCompletionSource<DialogResult> result )
	{
		OpenDialog entry = new(
			Interlocked.Increment( ref _nextDialogId ), caption, message, buttons, DateTimeOffset.Now, this );
		lock( OpenGate )
			Open.Add( entry );
		NotifyDialogChanged( entry, true, null );
		_ = result.Task.ContinueWith( t =>
		{
			lock( OpenGate )
				Open.Remove( entry );
			DialogResult? answer = t.IsCompletedSuccessfully ? t.Result : null;
			UiDispatcher.RunOrPost( () => NotifyDialogChanged( entry, false, answer ) );
		}, TaskScheduler.Default );
	}

	private void ApplyBody( string message, MessageBoxIcon icon )
	{
		MessageText.Text = message;
		(string glyph, string brushKey)? spec = icon switch
		{
			MessageBoxIcon.Error => ( "\uEA39", "ErrorBrush" ),
			MessageBoxIcon.Warning => ( "\uE7BA", "TertiaryBrush" ),
			MessageBoxIcon.Question => ( "\uE9CE", "PrimaryBrush" ),
			MessageBoxIcon.Information => ( "\uE946", "PrimaryBrush" ),
			_ => null,
		};
		if( spec is not var (glyph, brushKey) )
			return;
		IconGlyph.Glyph = glyph;
		if( ThemeResources.TryGetBrush<Brush>( brushKey ) is { } fg )
			IconGlyph.Foreground = fg;
		IconGlyph.Visibility = Visibility.Visible;
	}

	private DialogResult BuildButtons( MessageBoxButtons buttons )
	{
		var (results, defaultIndex) = LayoutFor( buttons );
		ReadOnlySpan<int> cols = results.Length switch { 1 => [ 3 ], 2 => [ 2, 3 ], _ => [ 0, 2, 3 ] };
		for( int i = 0; i < results.Length; i++ )
		{
			DialogResult res = results[ i ];
			bool isDefault = i == defaultIndex;
			Button btn = new()
			{
				Content = res == DialogResult.TryAgain ? "Try" : res.ToString(),
				Style = (Style)Resources[ isDefault ? "ChoiceDefaultButtonStyle" : "ChoiceButtonStyle" ],
				HorizontalAlignment = HorizontalAlignment.Stretch,
				VerticalAlignment = VerticalAlignment.Center,
				Height = 32,
			};
			btn.Click += ( _, _ ) => Close( res );
			btn.SetGrid( ButtonRow, cols[ i ] );
			RootGrid.Children.Add( btn );
			if( isDefault )
				_defaultButton = btn;
		}
		return results[ defaultIndex ];
	}

	private void WireFocusAndKeyboard( MessageBoxButtons buttons, DialogResult defaultResult )
	{
		void FocusDefault()
		{
			_defaultButton?.Focus( FocusState.Programmatic );
		}
		if( IsLoaded )
			FocusDefault();
		else
			Loaded += ( _, _ ) => FocusDefault();

		KeyDown += ( _, e ) =>
		{
			if( e.Handled )
				return;
			if( e.Key == Windows.System.VirtualKey.Escape )
			{
				e.Handled = true;
				Close( DialogResult.Cancel );
			}
			else if( e.Key == Windows.System.VirtualKey.Enter
				&& ( XamlRoot is null
					|| FocusManager.GetFocusedElement( XamlRoot ) is not Button focused
					|| ReferenceEquals( focused, _defaultButton ) ) )
			{
				e.Handled = true;
				Close( defaultResult );
			}
		};
	}

	private void Close( DialogResult result )
	{
		_result?.TrySetResult( result );
		_window?.Close();
	}

	private static void NotifyDialogChanged( OpenDialog entry, bool opened, DialogResult? answer )
	{
		try
		{
			DialogChanged?.Invoke( entry, opened, answer );
		}
		catch { }
	}

	internal static async Task<DialogResult> ShowAsync(
		string message, string? caption, MessageBoxButtons buttons, MessageBoxIcon icon )
	{
		TaskCompletionSource<DialogResult> result = new( TaskCreationOptions.RunContinuationsAsynchronously );
		try
		{
			await UiDispatcher.Current.RunAsync( () => OpenDialogWindow( message, caption, buttons, icon, result ) );
		}
		catch( Exception ex )
		{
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
#if WINDOWS
		Window? owner = WindowHelper.GetActiveWindow();
#endif
		Window window = WindowHelper.CreateWindow<Window>(
			WindowHelper.Presets.MessageBox, activated: false, persistBounds: false, title: resolvedTitle );
		try {
			(int width, int height) = DialogRules.ComputeDialogSize( message, icon != MessageBoxIcon.None );
#if WINDOWS
			if( ReferenceEquals( owner, window ) )
				owner = HackApp.Window;
			IntPtr ownerHwnd = ResolveOwnerHandle( owner );
			ConfigureWindowsDialog( window, owner, ownerHwnd, width, height );
#else
			if( window.AppWindow?.Presenter is OverlappedPresenter presenter ) {
				try {
					presenter.IsMaximizable = false;
					presenter.IsMinimizable = false;
				} catch { }
			}
			WindowHelper.ResizeWindow( window, width, height );
#endif
			if( window.Content is Frame frame )
				frame.Content = page;
			else
				window.Content = page;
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
				result.TrySetResult( DialogResult.Cancel );
#if WINDOWS
				if( owner is not null && !ReferenceEquals( owner, window ) ) {
					try {
						owner.Activate();
					} catch { }
				}
#endif
			};
		} catch {
			try {
				window.Close();
			} catch { }
			throw;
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
	private const int GwlpHwndParent = -8;

	private static void ConfigureWindowsDialog( Window window, Window? owner, IntPtr ownerHwnd, int width, int height )
	{
		IntPtr dialogHwnd = window.IntPtrHandle;
		bool hasOwner = dialogHwnd != IntPtr.Zero && ownerHwnd != IntPtr.Zero && dialogHwnd != ownerHwnd;
		if( hasOwner ) {
			try {
				SetWindowOwner( dialogHwnd, ownerHwnd );
			} catch {
				hasOwner = false;
			}
		}

		if( window.AppWindow is { } appWindow ) {
			try {
				appWindow.IsShownInSwitchers = false;
			} catch { }
			try {
				OverlappedPresenter dialogPresenter = OverlappedPresenter.CreateForDialog();
				dialogPresenter.IsMaximizable = false;
				dialogPresenter.IsMinimizable = false;
				if( hasOwner ) {
					try {
						dialogPresenter.IsModal = true;
					} catch { }
				}
				appWindow.SetPresenter( dialogPresenter );
			} catch {
				if( appWindow.Presenter is OverlappedPresenter fallbackPresenter ) {
					try {
						fallbackPresenter.IsMaximizable = false;
						fallbackPresenter.IsMinimizable = false;
					} catch { }
				}
			}
		}

		WindowHelper.CenterOverWindow( window, owner, width, height );
	}

	private static IntPtr ResolveOwnerHandle( Window? owner )
	{
		if( owner is not null ) {
			try {
				IntPtr hwnd = owner.IntPtrHandle;
				if( hwnd != IntPtr.Zero )
					return hwnd;
			} catch { }
		}
		return WindowHelper.MainWindowHandle;
	}

	private static IntPtr ResolveNativeOwnerHandle()
	{
		if( WindowHelper.MainWindowHandle != IntPtr.Zero )
			return WindowHelper.MainWindowHandle;
		if( UiDispatcher.Current.HasThreadAccess && HackApp.Window is { } mainWindow ) {
			try {
				return mainWindow.IntPtrHandle;
			} catch { }
		}
		return IntPtr.Zero;
	}

	private static void SetWindowOwner( IntPtr dialogHwnd, IntPtr ownerHwnd )
	{
		if( IntPtr.Size == 8 )
			_ = SetWindowLongPtrW( dialogHwnd, GwlpHwndParent, ownerHwnd );
		else
			_ = SetWindowLongW( dialogHwnd, GwlpHwndParent, ownerHwnd.ToInt32() );
	}

	[LibraryImport( "User32.dll", EntryPoint = "MessageBoxW", StringMarshalling = StringMarshalling.Utf16 )]
	private static partial int MsgBox( IntPtr hWnd, string lpText, string lpCaption, uint uType );

	[LibraryImport( "User32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true )]
	private static partial IntPtr SetWindowLongPtrW( IntPtr hWnd, int nIndex, IntPtr dwNewLong );

	[LibraryImport( "User32.dll", EntryPoint = "SetWindowLongW", SetLastError = true )]
	private static partial int SetWindowLongW( IntPtr hWnd, int nIndex, int dwNewLong );
#endif
}