using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Automation;
using HackPDM.Infrastructure;

using Microsoft.UI.Xaml;

namespace HackPDM.Automation;

/// <summary>Runs automation work on the UI thread and returns its result to the (background) caller.</summary>
internal static class UiThread
{
	public static Task<T> RunAsync<T>( Func<T> work, CancellationToken token = default )
	{
		ArgumentNullException.ThrowIfNull( work );
		return RunAsync( () => Task.FromResult( work() ), token );
	}

	public static Task RunAsync( Action work, CancellationToken token = default )
	{
		ArgumentNullException.ThrowIfNull( work );
		return RunAsync( () =>
		{
			work();
			return Task.FromResult( true );
		}, token );
	}

	public static Task RunAsync( Func<Task> work, CancellationToken token = default )
	{
		ArgumentNullException.ThrowIfNull( work );
		return RunAsync( async () =>
		{
			await work();
			return true;
		}, token );
	}

	public static Task<T> RunAsync<T>( Func<Task<T>> work, CancellationToken token = default )
	{
		ArgumentNullException.ThrowIfNull( work );
		if( token.IsCancellationRequested )
			return Task.FromCanceled<T>( token );
		if( UiDispatcher.Current.HasThreadAccess )
			return work();

		TaskCompletionSource<T> tcs = new( TaskCreationOptions.RunContinuationsAsynchronously );
		CancellationTokenRegistration reg = token.Register( () => tcs.TrySetCanceled( token ) );
		bool posted = UiDispatcher.Post( async () =>
		{
			try
			{
				token.ThrowIfCancellationRequested();
				tcs.TrySetResult( await work() );
			}
			catch( OperationCanceledException ) when( token.IsCancellationRequested )
			{
				tcs.TrySetCanceled( token );
			}
			catch( Exception e )
			{
				tcs.TrySetException( e );
			}
		} );
		if( !posted )
		{
			reg.Dispose();
			tcs.TrySetException( AutomationException.UiUnavailable( "the UI dispatcher did not accept the work item (shutting down?)" ) );
		}
		else
		{
			_ = tcs.Task.ContinueWith( _ => reg.Dispose(), TaskScheduler.Default );
		}
		return tcs.Task;
	}

	/// <summary>Polls <paramref name="condition"/> on the UI thread until true or the timeout passes.</summary>
	public static async Task<bool> WaitUntilAsync( Func<bool> condition, TimeSpan timeout, CancellationToken token = default, int pollMs = 100 )
	{
		long deadline = Environment.TickCount64 + Math.Max( 0L, (long)timeout.TotalMilliseconds );
		while( true )
		{
			if( await RunAsync( condition, token ) )
				return true;
			if( Environment.TickCount64 >= deadline )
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
		int trackId;
		lock( Gate )
		{
			foreach( var (id, weak) in Windows )
			{
				if( weak.TryGetTarget( out Window? existing ) && ReferenceEquals( existing, window ) )
					return id;
			}
			trackId = ++_nextId;
			Windows.Add( ( trackId, new WeakReference<Window>( window ) ) );
			window.Closed += ( _, _ ) =>
			{
				lock( Gate )
					Windows.RemoveAll( w => w.Id == trackId );
				AutomationSafe.RunQuiet( () => Changed?.Invoke( trackId, window, false ) );
			};
		}
		AutomationSafe.RunQuiet( () => Changed?.Invoke( trackId, window, true ) );
		return trackId;
	}

	public static IReadOnlyList<(int Id, Window Window)> All
	{
		get
		{
			lock( Gate )
			{
				Windows.RemoveAll( static w => !w.Window.TryGetTarget( out _ ) );
				return [ .. Windows
					.Select( static w => ( w.Id, w.Window.TryGetTarget( out Window? win ) ? win : null! ) )
					.Where( static w => w.Item2 is not null ) ];
			}
		}
	}

	public static Window? Find( int id ) => All.FirstOrDefault( w => w.Id == id ).Window;
}