using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;

using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;

namespace HackPDM.Common;

/// <summary>Tracks active windows' bounds and maximized states, persists changes debounced, and captures registered shell layouts.</summary>
public static class WindowStateTracker
{
	private const long ProgrammaticSuppressMs = 250;
	private const int SaveDebounceMs = 250;

	private static readonly ConditionalWeakTable<Window, TrackedWindowSession> Trackers = new();
	private static readonly List<WeakReference<TrackedWindowSession>> ActiveTrackers = [];
	private static readonly Lock LayoutCallbacksGate = new();
	private static readonly List<Action> LayoutCallbacks = [];

	public static void TrackWindow( Window window, string presetKey )
	{
		if( string.IsNullOrWhiteSpace( presetKey ) )
			return;
		if( Trackers.TryGetValue( window, out TrackedWindowSession? existing ) )
		{
			existing.PresetKey = presetKey;
			return;
		}
		TrackedWindowSession tracker = new( window, presetKey );
		Trackers.AddOrUpdate( window, tracker );
		ActiveTrackers.Add( new WeakReference<TrackedWindowSession>( tracker ) );
		tracker.Attach();
	}

	public static void RetargetTrackedWindow( Window window, string newPresetKey )
	{
		if( string.IsNullOrWhiteSpace( newPresetKey ) )
			return;
		if( Trackers.TryGetValue( window, out TrackedWindowSession? existing ) )
		{
			existing.CaptureNow( save: false );
			existing.PresetKey = newPresetKey;
			return;
		}
		TrackWindow( window, newPresetKey );
	}

	public static void CaptureAllTrackedLayouts()
	{
		for( int i = ActiveTrackers.Count - 1; i >= 0; i-- )
		{
			if( !ActiveTrackers[ i ].TryGetTarget( out TrackedWindowSession? tracker ) || tracker.IsClosed )
			{
				ActiveTrackers.RemoveAt( i );
				continue;
			}
			tracker.CaptureNow( save: false );
		}

		Action[] callbacks;
		lock( LayoutCallbacksGate )
			callbacks = [ .. LayoutCallbacks ];
		foreach( Action capture in callbacks )
		{
			try { capture(); }
			catch( Exception ex ) { HackLogger.Warn( nameof( WindowStateTracker ), $"Layout capture callback failed: {ex.Message}", ex ); }
		}
	}

	public static async Task FlushAllTrackedLayoutsAsync( CancellationToken ct = default )
	{
		if( UiDispatcher.Current.HasThreadAccess )
			CaptureAllTrackedLayouts();
		else
			await UiDispatcher.Current.RunAsync( CaptureAllTrackedLayouts, ct ).ConfigureAwait( false );

		await UIStorage.FlushAsync( ct ).ConfigureAwait( false );
	}

	internal static IDisposable RegisterLayoutCapture( Action capture )
	{
		ArgumentNullException.ThrowIfNull( capture );
		lock( LayoutCallbacksGate )
			LayoutCallbacks.Add( capture );
		return new LayoutCaptureRegistration( capture );
	}

	internal static void BeginProgrammaticChange( Window window, (int Width, int Height)? dipSize = null )
	{
		if( Trackers.TryGetValue( window, out TrackedWindowSession? tracker ) )
			tracker.BeginProgrammaticChange( dipSize );
	}

	internal static string? GetPresetKey( Window window )
		=> Trackers.TryGetValue( window, out TrackedWindowSession? tracker ) ? tracker.PresetKey : null;

	private sealed class LayoutCaptureRegistration( Action capture ) : IDisposable
	{
		private Action? _capture = capture;

		public void Dispose()
		{
			if( Interlocked.Exchange( ref _capture, null ) is not { } target )
				return;
			lock( LayoutCallbacksGate )
				LayoutCallbacks.Remove( target );
		}
	}

	private sealed class TrackedWindowSession( Window window, string presetKey )
	{
		private readonly Window _window = window;
		private DispatcherQueueTimer? _saveTimer;
		private long _suppressUntilTick;
		private (int Width, int Height)? _lastProgrammaticDipSize;
		private bool _hasLastNormalBounds;
		private (int X, int Y, int Width, int Height) _lastNormalBounds;
		private bool _lastMaximized;

		public string PresetKey { get; set; } = presetKey;
		public bool IsClosed { get; private set; }

		public void Attach()
		{
			if( _window.AppWindow is { } appWindow )
				appWindow.Changed += OnAppWindowChanged;
			_window.Closed += OnWindowClosed;
		}

		public void BeginProgrammaticChange( (int Width, int Height)? dipSize = null )
		{
			_suppressUntilTick = Environment.TickCount64 + ProgrammaticSuppressMs;
			if( dipSize is { } sz )
				_lastProgrammaticDipSize = sz;
		}

		private bool MatchesProgrammaticSize( int dipW, int dipH )
			=> WindowPresetPolicy.MatchesProgrammaticSize( _lastProgrammaticDipSize, dipW, dipH );

		private void OnAppWindowChanged( AppWindow sender, AppWindowChangedEventArgs args )
		{
			if( IsClosed || ( !args.DidPositionChange && !args.DidSizeChange && !args.DidPresenterChange ) )
				return;
			if( Environment.TickCount64 < _suppressUntilTick )
				return;

			OverlappedPresenterState state = OverlappedPresenterState.Restored;
			try
			{
				if( sender.Presenter is OverlappedPresenter overlapped )
					state = overlapped.State;
			}
			catch
			{
			}

			if( state == OverlappedPresenterState.Minimized )
				return;

			WindowConfigData cfg = GetOrCreateConfig( PresetKey );
			if( state == OverlappedPresenterState.Maximized )
			{
				_lastMaximized = true;
				cfg.IsMaximized = true;
				cfg.HasSavedPosition = true;
				ScheduleSave();
				return;
			}

			_lastMaximized = false;
			cfg.IsMaximized = false;

			double scale = WindowPresetService.GetDpiScale( _window );
			var pos = sender.Position;
			var px = X11WindowInterop.ClientSize( _window, sender.Size );
			int dipW = px.Width > 0 ? WindowPresetPolicy.PhysicalToDip( px.Width, scale ) : 0;
			int dipH = px.Height > 0 ? WindowPresetPolicy.PhysicalToDip( px.Height, scale ) : 0;
			(int minW, int minH) = WindowPresetPolicy.MinimumDimensionsFor( PresetKey );
			bool validSize = dipW >= minW && dipH >= minH;

			if( args.DidSizeChange && validSize && !MatchesProgrammaticSize( dipW, dipH ) )
			{
				_lastProgrammaticDipSize = null;
				cfg.PositionAndSize = ( pos.X, pos.Y, dipW, dipH );
				cfg.HasSavedSize = true;
				cfg.HasSavedPosition = true;
				_lastNormalBounds = ( pos.X, pos.Y, dipW, dipH );
				_hasLastNormalBounds = true;
			}
			else if( args.DidPositionChange )
			{
				int keptW = cfg.PositionAndSize.z > 0 ? cfg.PositionAndSize.z : ( validSize ? dipW : 900 );
				int keptH = cfg.PositionAndSize.w > 0 ? cfg.PositionAndSize.w : ( validSize ? dipH : 620 );
				cfg.PositionAndSize = ( pos.X, pos.Y, keptW, keptH );
				cfg.HasSavedPosition = true;
				_lastNormalBounds = ( pos.X, pos.Y, keptW, keptH );
				_hasLastNormalBounds = true;
			}
			else if( args.DidPresenterChange && validSize && !MatchesProgrammaticSize( dipW, dipH ) )
			{
				cfg.PositionAndSize = ( pos.X, pos.Y, dipW, dipH );
				cfg.HasSavedPosition = true;
				_lastNormalBounds = ( pos.X, pos.Y, dipW, dipH );
				_hasLastNormalBounds = true;
			}

			ScheduleSave();
		}

		public void CaptureNow( bool save )
		{
			StopSaveTimer();
			if( IsClosed )
				return;

			WindowConfigData cfg = GetOrCreateConfig( PresetKey );
			try
			{
				if( _window.AppWindow is { } appWindow )
				{
					OverlappedPresenterState state = OverlappedPresenterState.Restored;
					try
					{
						if( appWindow.Presenter is OverlappedPresenter overlapped )
							state = overlapped.State;
					}
					catch
					{
					}

					if( state == OverlappedPresenterState.Minimized )
					{
						cfg.IsMaximized = _lastMaximized;
						if( save )
							UIStorage.SaveSafe();
						return;
					}

					if( state == OverlappedPresenterState.Maximized )
					{
						_lastMaximized = true;
						cfg.IsMaximized = true;
						cfg.HasSavedPosition = true;
						if( save )
							UIStorage.SaveSafe();
						return;
					}

					double scale = WindowPresetService.GetDpiScale( _window );
					var pos = appWindow.Position;
					var px = X11WindowInterop.ClientSize( _window, appWindow.Size );
					int dipW = px.Width > 0 ? WindowPresetPolicy.PhysicalToDip( px.Width, scale ) : 0;
					int dipH = px.Height > 0 ? WindowPresetPolicy.PhysicalToDip( px.Height, scale ) : 0;
					(int minW, int minH) = WindowPresetPolicy.MinimumDimensionsFor( PresetKey );

					WindowPresetPolicy.ApplyCapturedBounds(
						cfg,
						PresetKey,
						pos.X,
						pos.Y,
						dipW,
						dipH,
						minW,
						minH,
						MatchesProgrammaticSize( dipW, dipH ),
						out bool updatedNormalBounds );

					if( updatedNormalBounds )
					{
						_lastNormalBounds = ( cfg.PositionAndSize.x, cfg.PositionAndSize.y, cfg.PositionAndSize.z, cfg.PositionAndSize.w );
						_hasLastNormalBounds = true;
					}
				}
			}
			catch
			{
				cfg.IsMaximized = _lastMaximized;
				if( _hasLastNormalBounds && cfg.HasSavedSize )
					cfg.PositionAndSize = _lastNormalBounds;
			}

			if( save )
				UIStorage.SaveSafe();
		}

		private static WindowConfigData GetOrCreateConfig( string key )
		{
			Dictionary<string, WindowConfigData> map = UIStorage.GlobalData.Win.PresetWindowConfig;
			if( map.TryGetValue( key, out WindowConfigData? cfg ) )
				return cfg;

			WindowConfigData? def = WindowPresetService.Defaults.PresetWindowConfig.GetValueOrDefault( key );
			cfg = new WindowConfigData
			{
				Title = def?.Title ?? key,
				PositionAndSize = def?.PositionAndSize ?? ( 0, 0, 900, 620 ),
				WindowKind = def?.WindowKind ?? WindowKind.Overlapped,
			};
			map[ key ] = cfg;
			return cfg;
		}

		private void ScheduleSave()
		{
			if( IsClosed )
				return;
			DispatcherQueue? queue = _window.DispatcherQueue;
			if( queue is null )
			{
				UIStorage.SaveSafe();
				return;
			}
			if( _saveTimer is null )
			{
				_saveTimer = queue.CreateTimer();
				_saveTimer.Interval = TimeSpan.FromMilliseconds( SaveDebounceMs );
				_saveTimer.IsRepeating = false;
				_saveTimer.Tick += OnSaveTimerTick;
			}
			_saveTimer.Stop();
			_saveTimer.Start();
		}

		private void OnSaveTimerTick( DispatcherQueueTimer sender, object args )
		{
			if( !IsClosed )
				UIStorage.SaveSafe();
		}

		private void StopSaveTimer()
		{
			if( _saveTimer is not { } timer )
				return;
			timer.Stop();
			timer.Tick -= OnSaveTimerTick;
			_saveTimer = null;
		}

		private void OnWindowClosed( object sender, WindowEventArgs args )
		{
			CaptureNow( save: !string.Equals( PresetKey, WindowPresetKeys.MainWindow, StringComparison.Ordinal ) );
			IsClosed = true;
			StopSaveTimer();
			try
			{
				if( _window.AppWindow is { } appWindow )
					appWindow.Changed -= OnAppWindowChanged;
			}
			catch
			{
			}
			_window.Closed -= OnWindowClosed;
		}
	}
}
