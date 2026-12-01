using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Common;
using HackPDM.Core.Automation;

using Microsoft.UI.Xaml;

namespace HackPDM.Automation;

/// <summary>Runs automation work on the UI thread and returns its result to the (background) caller.</summary>
internal static class UiThread
{
	public static Task<T> RunAsync<T>( Func<T> work, CancellationToken token = default )
		=> RunAsync( () => Task.FromResult( work() ), token );

	public static Task RunAsync( Action work, CancellationToken token = default )
		=> RunAsync( () => { work(); return Task.FromResult( true ); }, token );

	public static Task<T> RunAsync<T>( Func<Task<T>> work, CancellationToken token = default )
	{
		if( UiDispatcher.Current.HasThreadAccess )
			return work();

		TaskCompletionSource<T> tcs = new( TaskCreationOptions.RunContinuationsAsynchronously );
		CancellationTokenRegistration reg = token.Register( () => tcs.TrySetCanceled( token ) );
		bool posted = UiDispatcher.Post( async () =>
		{
			try
			{
				if( token.IsCancellationRequested )
				{
					tcs.TrySetCanceled( token );
					return;
				}
				tcs.TrySetResult( await work() );
			}
			catch( Exception e )
			{
				tcs.TrySetException( e );
			}
		} );
		if( !posted )
			tcs.TrySetException( new AutomationException( AutomationErrorCodes.UiUnavailable, "the UI dispatcher did not accept the work item (shutting down?)" ) );
		_ = tcs.Task.ContinueWith( _ => reg.Dispose(), TaskScheduler.Default );
		return tcs.Task;
	}

	/// <summary>Polls <paramref name="condition"/> on the UI thread until true or the timeout passes.</summary>
	public static async Task<bool> WaitUntilAsync( Func<bool> condition, TimeSpan timeout, CancellationToken token = default, int pollMs = 100 )
	{
		DateTime deadline = DateTime.UtcNow + timeout;
		while( true )
		{
			if( await RunAsync( condition, token ) )
				return true;
			if( DateTime.UtcNow >= deadline )
				return false;
			await Task.Delay( pollMs, token );
		}
	}
}

/// <summary>Keeps track of every open window (main window, detached panels, message boxes, PiP) for automation.</summary>
internal static class AutomationWindows
{
	private static readonly Lock Gate = new();
	private static readonly List<(int Id, WeakReference<Window> Window)> Windows = [];
	private static int _nextId;

	/// <summary>Raised on the UI thread when a window is tracked or closed.</summary>
	public static event Action<int, Window, bool>? Changed;

	public static int Track( Window window )
	{
		lock( Gate )
		{
			foreach( var (id, weak) in Windows )
			{
				if( weak.TryGetTarget( out Window? existing ) && ReferenceEquals( existing, window ) )
					return id;
			}
			int newId = ++_nextId;
			Windows.Add( ( newId, new WeakReference<Window>( window ) ) );
			window.Closed += ( _, _ ) =>
			{
				lock( Gate )
					Windows.RemoveAll( w => w.Id == newId );
				try { Changed?.Invoke( newId, window, false ); }
				catch { }
			};
			try { Changed?.Invoke( newId, window, true ); }
			catch { }
			return newId;
		}
	}

	public static IReadOnlyList<(int Id, Window Window)> All
	{
		get
		{
			lock( Gate )
			{
				Windows.RemoveAll( w => !w.Window.TryGetTarget( out _ ) );
				return [ .. Windows.Select( w => ( w.Id, w.Window.TryGetTarget( out Window? win ) ? win : null! ) ).Where( w => w.Item2 is not null ) ];
			}
		}
	}

	public static Window? Find( int id ) => All.FirstOrDefault( w => w.Id == id ).Window;

	public static int? IdOf( Window window ) => All.FirstOrDefault( w => ReferenceEquals( w.Window, window ) ) is { Window: not null } found ? found.Id : null;
}
