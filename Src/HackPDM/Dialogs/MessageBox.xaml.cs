using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;
using HackPDM.Core.Pdm;
using HackPDM.Infrastructure;
using HackPDM.Windowing;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace HackPDM.Dialogs;

public sealed partial class MessageBox : Page
{
	private const int ButtonRow = 3;

#if SMOKE_TESTS
	internal static Action<MessageBox, MessageBoxButtons>? TestOpenedCallback;
#endif

	private sealed record ButtonSpec( string Label, DialogResult Result, int Column, bool IsDefault = false );

	private static readonly Dictionary<MessageBoxButtons, ButtonSpec[]> Layouts = new()
	{
		[ MessageBoxButtons.OK ] = [ new( "OK", DialogResult.OK, 3, true ) ],
		[ MessageBoxButtons.OKCancel ] = [ new( "Cancel", DialogResult.Cancel, 2 ), new( "OK", DialogResult.OK, 3, true ) ],
		[ MessageBoxButtons.AbortRetryIgnore ] = [ new( "Abort", DialogResult.Abort, 0 ), new( "Retry", DialogResult.Retry, 2, true ), new( "Ignore", DialogResult.Ignore, 3 ) ],
		[ MessageBoxButtons.YesNoCancel ] = [ new( "Cancel", DialogResult.Cancel, 0 ), new( "No", DialogResult.No, 2 ), new( "Yes", DialogResult.Yes, 3, true ) ],
		[ MessageBoxButtons.YesNo ] = [ new( "No", DialogResult.No, 2 ), new( "Yes", DialogResult.Yes, 3, true ) ],
		[ MessageBoxButtons.RetryCancel ] = [ new( "Cancel", DialogResult.Cancel, 2 ), new( "Retry", DialogResult.Retry, 3, true ) ],
		[ MessageBoxButtons.CancelTryContinue ] = [ new( "Cancel", DialogResult.Cancel, 0 ), new( "Try", DialogResult.TryAgain, 2 ), new( "Continue", DialogResult.Continue, 3, true ) ],
	};

	private TaskCompletionSource<DialogResult>? _result;
	private Window? _window;
	private Button? _defaultButton;

	/// <summary>A message box that is open right now (for automation: <c>dialogs.list</c> / <c>dialogs.respond</c>).</summary>
	internal sealed record OpenDialog( int Id, string Caption, string Message, MessageBoxButtons Buttons, DateTimeOffset OpenedAt, MessageBox Page );

	private static readonly Lock OpenGate = new();
	private static readonly List<OpenDialog> Open = [];
	private static int _nextDialogId;

	/// <summary>Raised on the UI thread when a message box opens (true) or closes (false, with its result).</summary>
	internal static event Action<OpenDialog, bool, DialogResult?>? DialogChanged;

	internal static IReadOnlyList<OpenDialog> OpenDialogs
	{
		get { lock( OpenGate ) return [ .. Open ]; }
	}

	/// <summary>The results the buttons of <paramref name="buttons"/> produce.</summary>
	internal static IReadOnlyList<DialogResult> ResultsFor( MessageBoxButtons buttons )
		=> [ .. ( Layouts.GetValueOrDefault( buttons ) ?? Layouts[ MessageBoxButtons.OK ] ).Select( s => s.Result ) ];

	/// <summary>Answers an open message box as if its button had been clicked. Must run on the UI thread.</summary>
	internal void RespondForAutomation( DialogResult result ) => Close( result );


	public MessageBox()
	{
		InitializeComponent();
	}

#if SMOKE_TESTS
	internal Button? DefaultButtonForTest => _defaultButton;
	internal void CloseForTest( DialogResult result ) => Close( result );
#endif

	private void Populate( string message, MessageBoxButtons buttons, MessageBoxIcon icon, Window window, TaskCompletionSource<DialogResult> result, string caption )
	{
		_window = window;
		_result = result;
		OpenDialog entry = new( Interlocked.Increment( ref _nextDialogId ), caption, message, buttons, DateTimeOffset.Now, this );
		lock( OpenGate )
			Open.Add( entry );
		try { DialogChanged?.Invoke( entry, true, null ); }
		catch { }
		_ = result.Task.ContinueWith( t =>
		{
			lock( OpenGate )
				Open.Remove( entry );
			DialogResult? answer = t.IsCompletedSuccessfully ? t.Result : null;
			UiDispatcher.RunOrPost( () =>
			{
				try { DialogChanged?.Invoke( entry, false, answer ); }
				catch { }
			} );
		}, TaskScheduler.Default );

		ScrollView text = new()
		{
			Content = new TextBlock
			{
				Text = message,
				FontSize = 14,
				TextWrapping = TextWrapping.WrapWholeWords,
				IsTextSelectionEnabled = true,
			},
		};
		if( TryBuildIconElement( icon ) is { } iconElement )
		{
			Grid body = new() { ColumnSpacing = 16 };
			body.ColumnDefinitions.Add( new ColumnDefinition { Width = GridLength.Auto } );
			body.ColumnDefinitions.Add( new ColumnDefinition { Width = new GridLength( 1, GridUnitType.Star ) } );
			iconElement.SetGrid( 0, 0 );
			text.SetGrid( 0, 1 );
			body.Children.Add( iconElement );
			body.Children.Add( text );
			body.SetGrid( 0, 0, rowspan: 3, columnspan: 4 );
			RootGrid.Children.Add( body );
		}
		else
		{
			text.SetGrid( 0, 0, rowspan: 3, columnspan: 4 );
			RootGrid.Children.Add( text );
		}

		ButtonSpec[] specs = Layouts.GetValueOrDefault( buttons ) ?? Layouts[ MessageBoxButtons.OK ];
		ButtonSpec defaultSpec = Array.Find( specs, s => s.IsDefault ) ?? specs[ ^1 ];
		Button? defaultButton = null;
		foreach( ButtonSpec spec in specs )
		{
			Button button = new()
			{
				Content = spec.Label,
				Style = (Style)Resources[ spec.IsDefault ? "ChoiceDefaultButtonStyle" : "ChoiceButtonStyle" ],
				HorizontalAlignment = HorizontalAlignment.Stretch,
				VerticalAlignment = VerticalAlignment.Center,
				Height = 32,
			};
			button.Click += ( _, _ ) => Close( spec.Result );
			button.SetGrid( ButtonRow, spec.Column );
			RootGrid.Children.Add( button );
			if( spec.IsDefault || defaultButton is null )
				defaultButton = button;
		}
		_defaultButton = defaultButton;

		void FocusDefault()
		{
			_defaultButton?.Focus( FocusState.Programmatic );
#if SMOKE_TESTS
			TestOpenedCallback?.Invoke( this, buttons );
#endif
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
			else if( e.Key == Windows.System.VirtualKey.Enter )
			{
				if( XamlRoot is not null && FocusManager.GetFocusedElement( XamlRoot ) is Button focused && !ReferenceEquals( focused, _defaultButton ) )
					return;
				e.Handled = true;
				Close( defaultSpec.Result );
			}
		};
	}

	private void Close( DialogResult result )
	{
		_result?.TrySetResult( result );
		_window?.Close();
	}

	private static FontIcon? TryBuildIconElement( MessageBoxIcon icon )
	{
		(string glyph, string brushKey)? spec = icon switch
		{
			MessageBoxIcon.Error => ( "\uEA39", "ErrorBrush" ),
			MessageBoxIcon.Warning => ( "\uE7BA", "TertiaryBrush" ),
			MessageBoxIcon.Question => ( "\uE9CE", "PrimaryBrush" ),
			MessageBoxIcon.Information => ( "\uE946", "PrimaryBrush" ),
			_ => null,
		};
		if( spec is not { } s )
			return null;
		FontIcon iconElement = new()
		{
			Glyph = s.glyph,
			FontSize = 28,
			VerticalAlignment = VerticalAlignment.Top,
			Margin = new Thickness( 0, 2, 0, 0 ),
		};
		if( ThemeResources.TryGetBrush<Microsoft.UI.Xaml.Media.Brush>( s.brushKey ) is { } foreground )
			iconElement.Foreground = foreground;
		return iconElement;
	}

	internal static async Task<DialogResult> ShowAsync( string message, string? caption, MessageBoxButtons buttons, MessageBoxIcon icon )
	{
		TaskCompletionSource<DialogResult> result = new( TaskCreationOptions.RunContinuationsAsynchronously );
		try
		{
			await UiDispatcher.Current.RunAsync( () =>
			{
				MessageBox page = new();
				Window window = WindowHelper.CreateWindow<Window>( WindowHelper.Presets.MessageBox, activated: false, persistBounds: false );
				try
				{
					window.Title = string.IsNullOrWhiteSpace( caption ) ? "Info" : caption;
					if( window.AppWindow?.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter )
					{
						try
						{
							presenter.IsMaximizable = false;
							presenter.IsMinimizable = false;
						}
						catch
						{
						}
					}
					var (width, height) = DialogRules.ComputeDialogSize( message, icon != MessageBoxIcon.None );
					WindowHelper.ResizeWindow( window, width, height );
					if( window.Content is Frame frame )
						frame.Content = page;
					else
						window.Content = page;
					page.Populate( message, buttons, icon, window, result, window.Title );
					window.Activate();
					WindowPreset activePreset = WindowHelper.Preset( WindowHelper.Presets.MessageBox ) with
					{
						Title = window.Title,
						Width = width,
						Height = height,
						IsMaximized = false,
					};
					WindowHelper.FinishActivation( window, activePreset );
					window.Closed += ( _, _ ) => result.TrySetResult( DialogResult.Cancel );
				}
				catch
				{
					try { window.Close(); } catch { }
					throw;
				}
			} );
		}
		catch( Exception ex )
		{
			HackLogger.Warn( nameof( MessageBox ), $"XAML MessageBox failed; falling back to native dialog: {ex.Message}", ex );
			result.TrySetResult( ShowNative( message, caption ?? "Information", (uint)buttons | (uint)icon | 0x00040000u ) );
		}
		return await result.Task;
	}

	private static DialogResult ShowNative( string message, string title, uint type )
	{
#if WINDOWS
		return (DialogResult)MsgBox( HackApp.Window?.IntPtrHandle ?? 0, message, title, type );
#else
		HackLogger.Warn( nameof( MessageBox ), $"[Native MessageBox Fallback] XAML dialog unavailable for '{title}': {message}" );
		return DialogRules.FailClosedNativeResult();
#endif
	}

#if WINDOWS
	[LibraryImport( "User32.dll", EntryPoint = "MessageBoxW", StringMarshalling = StringMarshalling.Utf16 )]
	private static partial int MsgBox( IntPtr hWnd, string lpText, string lpCaption, uint uType );
#endif
}
