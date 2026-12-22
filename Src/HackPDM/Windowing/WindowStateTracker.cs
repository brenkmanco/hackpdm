using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;

using HackPDM.Core.Configuration;
using HackPDM.Infrastructure;
using HackPDM.Storage;

using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;

namespace HackPDM.Windowing;

/// <summary>Tracks active windows' bounds and maximized states, persists changes, and captures shell layouts.</summary>
public static class WindowStateTracker
{
	private const long ProgrammaticSuppressMs = 250;
	private const int SaveDebounceMs = 250;

	private static readonly ConditionalWeakTable<Window, TrackedWindowSession> Trackers = new();
	private static readonly List<WeakReference<TrackedWindowSession>> ActiveTrackers = [];
	private static readonly Lock LayoutCallbacksGate = new();
	private static readonly List<Action> LayoutCallbacks = [];

	public static void TrackWindow( Window window, string presetKey )
		=> TrackOrRetarget( window, presetKey, captureBeforeRetarget: false );

	public static void RetargetTrackedWindow( Window window, string newPresetKey )
		=> TrackOrRetarget( window, newPresetKey, captureBeforeRetarget: true );

	public static void CaptureAllTrackedLayouts()
	{
		for( int i = ActiveTrackers.Count - 1; i >= 0; i-- ) {
			if( !ActiveTrackers[ i ].TryGetTarget( out TrackedWindowSession? tracker ) || tracker.IsClosed )
				ActiveTrackers.RemoveAt( i );
			else
				tracker.CaptureNow( save: false );
		}

		Action[] callbacks;
		lock( LayoutCallbacksGate )
			callbacks = [ .. LayoutCallbacks ];
		foreach( Action capture in callbacks ) {
			try {
				capture();
			} catch( Exception ex ) {
				HackLogger.Warn( nameof( WindowStateTracker ), $"Layout capture callback failed: {ex.Message}", ex );
			}
		}
	}

	internal static IDisposable RegisterLayoutCapture( Action capture )
	{
		ArgumentNullException.ThrowIfNull( capture );
		lock( LayoutCallbacksGate )
			LayoutCallbacks.Add( capture );
		return new CallbackRegistration( capture );
	}

	internal static void BeginProgrammaticChange( Window window, (int Width, int Height)? dipSize = null )
	{
		if( Trackers.TryGetValue( window, out TrackedWindowSession? tracker ) )
			tracker.BeginProgrammaticChange( dipSize );
	}

	internal static string? GetPresetKey( Window window )
		=> Trackers.TryGetValue( window, out TrackedWindowSession? tracker ) ? tracker.PresetKey : null;

	private static void TrackOrRetarget( Window window, string presetKey, bool captureBeforeRetarget )
	{
		if( string.IsNullOrWhiteSpace( presetKey ) )
			return;
		if( Trackers.TryGetValue( window, out TrackedWindowSession? existing ) ) {
			if( captureBeforeRetarget )
				existing.CaptureNow( save: false );
			existing.PresetKey = presetKey;
			return;
		}
		TrackedWindowSession tracker = new( window, presetKey );
		Trackers.AddOrUpdate( window, tracker );
		ActiveTrackers.Add( new WeakReference<TrackedWindowSession>( tracker ) );
		tracker.Attach();
	}

	private sealed class CallbackRegistration( Action capture ) : IDisposable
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
		private DispatcherQueueTimer? _saveTimer;
		private long _suppressUntilTick;
		private (int Width, int Height)? _lastProgrammaticDipSize;
		private (int X, int Y, int Width, int Height, bool IsMaximized)? _lastObservedBounds;
		private bool _hasLastNormalBounds;
		private Vector4<int> _lastNormalBounds;
		private bool _lastMaximized;
		private bool _capturedOnClosing;

		public string PresetKey { get; set; } = presetKey;
		public bool IsClosed { get; private set; }

		public void Attach()
		{
			if( window.AppWindow is { } appWindow ) {
				appWindow.Changed += this.OnAppWindowChanged;
				appWindow.Closing += this.OnAppWindowClosing;
			}
			window.Closed += this.OnWindowClosed;
		}

		public void BeginProgrammaticChange( (int Width, int Height)? dipSize = null )
		{
			this._suppressUntilTick = Environment.TickCount64 + ProgrammaticSuppressMs;
			this._lastObservedBounds = null;
			if( dipSize is { } sz )
				this._lastProgrammaticDipSize = sz;
		}

		public void CaptureNow( bool save )
		{
			StopSaveTimer();
			if( IsClosed )
				return;

			WindowConfigData cfg = GetOrCreateConfig( this.PresetKey );
			try {
				if( window.AppWindow is { } appWindow )
					this.CaptureAppWindowBounds( appWindow, cfg );
			} catch {
				cfg.IsMaximized = this._lastMaximized;
				if( this._hasLastNormalBounds && cfg.HasSavedSize )
					cfg.PositionAndSize = this._lastNormalBounds;
			}
			if( save )
				UIStorage.SaveSafe();
		}

		private void OnAppWindowChanged( AppWindow sender, AppWindowChangedEventArgs args )
		{
			this._capturedOnClosing = false;
			if( this.IsClosed
				|| ( !args.DidPositionChange && !args.DidSizeChange && !args.DidPresenterChange )
				|| Environment.TickCount64 < this._suppressUntilTick ) {
				return;
			}

			WindowConfigData cfg = GetOrCreateConfig( this.PresetKey );
			if( this.TryHandleNonRestoredState( sender, cfg, preserveMinimizedFlag: false, out bool shouldSave ) ) {
				if( shouldSave && !( this._lastObservedBounds is { IsMaximized: true } ) ) {
					this._lastObservedBounds = ( 0, 0, 0, 0, true );
					this.ScheduleSave();
				}
				return;
			}

			this._lastMaximized = false;
			cfg.IsMaximized = false;
			(Windows.Graphics.PointInt32 pos, int dipW, int dipH, int minW, int minH) = this.GetDipMetrics( sender );
			bool validSize = dipW >= minW && dipH >= minH;
			bool programmatic = WindowPresetRules.MatchesProgrammaticSize( this._lastProgrammaticDipSize, dipW, dipH );

			int nextW;
			int nextH;
			bool saveSize;
			if( args.DidSizeChange && validSize && !programmatic ) {
				this._lastProgrammaticDipSize = null;
				nextW = dipW;
				nextH = dipH;
				saveSize = true;
			} else if( args.DidPositionChange ) {
				nextW = cfg.PositionAndSize.z > 0 ? cfg.PositionAndSize.z : ( validSize ? dipW : 900 );
				nextH = cfg.PositionAndSize.w > 0 ? cfg.PositionAndSize.w : ( validSize ? dipH : 620 );
				saveSize = false;
			} else if( args.DidPresenterChange && validSize && !programmatic ) {
				nextW = dipW;
				nextH = dipH;
				saveSize = false;
			} else {
				return;
			}

			if( this._lastObservedBounds is { IsMaximized: false } prev
				&& prev.X == pos.X
				&& prev.Y == pos.Y
				&& prev.Width == nextW
				&& prev.Height == nextH ) {
				return;
			}

			this._lastObservedBounds = ( pos.X, pos.Y, nextW, nextH, false );
			this.RecordBounds( cfg, pos.X, pos.Y, nextW, nextH, saveSize );
			this.ScheduleSave();
		}

		private void CaptureAppWindowBounds( AppWindow appWindow, WindowConfigData cfg )
		{
			if( TryHandleNonRestoredState( appWindow, cfg, preserveMinimizedFlag: true, out _ ) )
				return;

			var (pos, dipW, dipH, minW, minH) = GetDipMetrics( appWindow );
			bool programmatic = WindowPresetRules.MatchesProgrammaticSize( _lastProgrammaticDipSize, dipW, dipH );
			WindowPresetRules.ApplyCapturedBounds(
				cfg, this.PresetKey, pos.X, pos.Y, dipW, dipH, minW, minH, programmatic, out bool updated );
			if( updated ) {
				this._lastNormalBounds = cfg.PositionAndSize;
				this._hasLastNormalBounds = true;
			}
		}

		private bool TryHandleNonRestoredState(
			AppWindow appWindow,
			WindowConfigData cfg,
			bool preserveMinimizedFlag,
			out bool shouldSave )
		{
			OverlappedPresenterState state = GetPresenterState( appWindow );
			if( state == OverlappedPresenterState.Minimized ) {
				if( preserveMinimizedFlag )
					cfg.IsMaximized = this._lastMaximized;
				shouldSave = false;
				return true;
			}
			if( state == OverlappedPresenterState.Maximized ) {
				this._lastMaximized = true;
				cfg.IsMaximized = true;
				cfg.HasSavedPosition = true;
				shouldSave = true;
				return true;
			}
			shouldSave = false;
			return false;
		}

		private (Windows.Graphics.PointInt32 Pos, int DipW, int DipH, int MinW, int MinH) GetDipMetrics(
			AppWindow appWindow )
		{
			var (dipW, dipH) = WindowHelper.GetClientDipSize( window, appWindow );
			var (minW, minH) = WindowPresetRules.MinimumDimensionsFor( PresetKey );
			return ( appWindow.Position, dipW, dipH, minW, minH );
		}

		private void RecordBounds( WindowConfigData cfg, int x, int y, int width, int height, bool saveSize )
		{
			cfg.PositionAndSize = ( x, y, width, height );
			cfg.HasSavedPosition = true;
			if( saveSize )
				cfg.HasSavedSize = true;
			_lastNormalBounds = cfg.PositionAndSize;
			_hasLastNormalBounds = true;
		}

		private void ScheduleSave()
		{
			if( IsClosed )
				return;
			if( !UiDispatcher.RestartOneShotTimer(
				ref _saveTimer, window.DispatcherQueue, SaveDebounceMs, SaveIfOpen ) )
				UIStorage.SaveSafe();
		}

		private void SaveIfOpen()
		{
			if( !IsClosed )
				UIStorage.SaveSafe();
		}

		private void StopSaveTimer()
		{
			_saveTimer?.Stop();
			_saveTimer = null;
		}

		private void OnAppWindowClosing( AppWindow sender, AppWindowClosingEventArgs args )
		{
			if( this.IsClosed )
				return;
			this.CaptureNow( save: !ReferenceEquals( window, HackApp.Window ) );
			this._capturedOnClosing = true;
		}

		private void OnWindowClosed( object sender, WindowEventArgs args )
		{
			if( !this._capturedOnClosing )
				this.CaptureNow( save: !ReferenceEquals( window, HackApp.Window ) );
			this.IsClosed = true;
			this.StopSaveTimer();
			try {
				if( window.AppWindow is { } appWindow ) {
					appWindow.Changed -= this.OnAppWindowChanged;
					appWindow.Closing -= this.OnAppWindowClosing;
				}
			} catch { }
			window.Closed -= this.OnWindowClosed;
		}

		private static OverlappedPresenterState GetPresenterState( AppWindow appWindow )
		{
			try {
				return appWindow.Presenter is OverlappedPresenter o ? o.State : OverlappedPresenterState.Restored;
			} catch {
				return OverlappedPresenterState.Restored;
			}
		}

		private static WindowConfigData GetOrCreateConfig( string key )
		{
			Dictionary<string, WindowConfigData> map = UIStorage.GlobalData.Win.PresetWindowConfig;
			if( map.TryGetValue( key, out WindowConfigData? cfg ) )
				return cfg;
			WindowConfigData? def = WindowHelper.Defaults.PresetWindowConfig.GetValueOrDefault( key );
			return map[ key ] = new WindowConfigData
			{
				Title = def?.Title ?? key,
				PositionAndSize = def?.PositionAndSize ?? ( 0, 0, 900, 620 ),
				WindowKind = def?.WindowKind ?? WindowKind.Overlapped,
			};
		}
	}
}