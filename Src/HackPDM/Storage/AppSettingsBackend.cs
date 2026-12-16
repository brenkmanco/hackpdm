using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;
using HackPDM.Core.Services;
using HackPDM.Core.Theming;

namespace HackPDM.Storage;

/// <summary>
/// Pure C# settings persistence backend: off-UI-thread preload, UI-thread snapshot serialization,
/// monotonic serialized disk writes, unreadable-file protection, per-section recovery, and legacy migration.
/// </summary>
internal sealed class AppSettingsBackend(
	string settingsFilePath,
	string legacyAppConfigPath,
	Func<bool> isConfigOverridden,
	Func<bool> hasUiThreadAccess,
	Func<Action, CancellationToken, Task> runOnUiThreadAsync,
	Action<JsonFileSettingsProvider>? importPackagedSettings = null,
	Action? onGlobalDataChanged = null,
	int debounceMs = 250 )
{
	public const string UiConfigKey = "UiConfig";

	private static readonly Dictionary<string, Action<AppUiConfig, JsonElement>> SectionRecoverers =
		new( StringComparer.OrdinalIgnoreCase )
		{
			[ "WindowSettings" ] = Section<WindowSettingsData>( static ( c, v ) => c.Win = v ),
			[ "OdooEntryColors" ] = Section<ColorSettingsData>( static ( c, v ) => c.EColors = v ),
			[ "ColumnSettings" ] = Section<OdooEntryColumns>( static ( c, v ) => c.ColumnsSettings = v ),
			[ nameof( AppUiConfig.Theme ) ] = Section<ThemeSettings>( static ( c, v ) => c.Theme = v ),
			[ nameof( AppUiConfig.WorkspaceLayout ) ] =
				Section<WorkspaceLayoutSettings>( static ( c, v ) => c.WorkspaceLayout = v ),
			[ nameof( AppUiConfig.Accessibility ) ] =
				Section<AccessibilitySettings>( static ( c, v ) => c.Accessibility = v ),
		};

	private readonly int _debounceMs = Math.Max( 0, debounceMs );
	private readonly Lock _openGate = new();
	private readonly Lock _preloadGate = new();
	private readonly Lock _saveGate = new();
	private readonly SemaphoreSlim _writeSemaphore = new( 1, 1 );

	private JsonFileSettingsProvider? _settings;
	private Task<JsonFileSettingsProvider>? _preloadTask;
	private AppUiConfig? _globalData;
	private (long Seq, JsonElement Snapshot)? _pendingUiConfig;
	private long _latestSaveSeq;
	private long _lastWrittenSeq;
	private Task? _scheduledWorkerTask;
	private CancellationTokenSource? _debounceCts;
	private long _debounceDeadlineTick;
	private volatile bool _unreadableFileProtected;
	private int _unreadableWarnLogged;
	private int _corruptBackupCreated;

	public string FilePath => settingsFilePath;
	public bool IsPreloaded => Volatile.Read( ref this._settings ) is not null && Volatile.Read( ref this._globalData ) is not null;
	public bool IsUiConfigLoaded => Volatile.Read( ref this._globalData ) is not null;
	public bool IsUnreadableFileProtected => this._unreadableFileProtected;

	public AppUiConfig GlobalData
	{
		get => Volatile.Read( ref this._globalData ) ?? this.EnsureUiConfigLoaded( this.GetOrOpen() );
		set
		{
			Volatile.Write( ref this._globalData, value ?? new AppUiConfig() );
			onGlobalDataChanged?.Invoke();
		}
	}

	public void StartPreload() => _ = this.PreloadAsync();
	public Task<JsonFileSettingsProvider> EnsureLoadedAsync( CancellationToken ct = default ) => this.PreloadAsync( ct );

	public Task<JsonFileSettingsProvider> PreloadAsync( CancellationToken ct = default )
	{
		if( ct.IsCancellationRequested ) {
			return Task.FromCanceled<JsonFileSettingsProvider>( ct );
		}

		Task<JsonFileSettingsProvider> task;
		lock( this._preloadGate ) {
			if( this._preloadTask is { IsFaulted: false, IsCanceled: false } existing ) {
				task = existing;
			} else {
				task = this.StartPreloadCoreAsync();
				this._preloadTask = task;
			}
		}
		return ct.CanBeCanceled ? task.WaitAsync( ct ) : task;
	}

	public JsonFileSettingsProvider GetOrOpen()
	{
		if( Volatile.Read( ref this._settings ) is { } existing ) {
			return existing;
		}
		lock( this._openGate ) {
			if( this._settings is { } existingLocked ) {
				return existingLocked;
			}
			JsonFileSettingsProvider opened = this.OpenCore();
			Volatile.Write( ref this._settings, opened );
			return opened;
		}
	}

	internal AppUiConfig LoadUiConfig() => this.LoadUiConfig( this.GetOrOpen() );

	internal AppUiConfig LoadUiConfig( JsonFileSettingsProvider settings )
	{
		JsonElement raw = settings.Get<JsonElement>( UiConfigKey );
		if( raw.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ) {
			return new AppUiConfig();
		}
		if( raw.ValueKind != JsonValueKind.Object ) {
			HackLogger.Warn( "Settings", $"Unexpected JSON kind '{raw.ValueKind}' for {UiConfigKey}; using defaults." );
			this.CreateUiConfigCorruptBackupOnce();
			return new AppUiConfig();
		}

		try {
			if( raw.Deserialize<AppUiConfig>( AppUiConfig.JsonOptions ) is { } parsed ) {
				parsed.IsLoadedFromFile = true;
				return parsed;
			}
		} catch( Exception e ) when( e is JsonException or NotSupportedException ) {
			HackLogger.Warn(
				"Settings", $"Could not deserialize {UiConfigKey}; attempting per-section recovery: {e.Message}", e );
			this.CreateUiConfigCorruptBackupOnce();
			return RecoverUiConfigSections( raw );
		}
		return new AppUiConfig();
	}

	internal void SaveUiConfig( AppUiConfig config )
	{
		this.CaptureSnapshotOnOwnerAsync( config, startWorker: false, cancelDebounce: true, CancellationToken.None )
			.GetAwaiter().GetResult();
		this.DrainPendingToDiskAsync( CancellationToken.None ).GetAwaiter().GetResult();
	}

	internal void FlushUiConfig( AppUiConfig config ) => this.SaveUiConfig( config );
	internal Task SaveUiConfigAsync( AppUiConfig config, CancellationToken ct = default )
		=> this.FlushUiConfigAsync( config, ct );

	internal async Task FlushUiConfigAsync( AppUiConfig config, CancellationToken ct = default )
	{
		await this.CaptureSnapshotOnOwnerAsync( config, startWorker: false, cancelDebounce: true, ct ).ConfigureAwait( false );
		await Task.Run( () => this.DrainPendingToDiskAsync( ct ), ct ).ConfigureAwait( false );
	}

	internal Task BeginFlushFromUiThread( AppUiConfig config, CancellationToken ct = default )
	{
		this.RecordSnapshot( config, startWorker: false, cancelDebounce: true );
		return Task.Run( () => this.DrainPendingToDiskAsync( ct ), ct );
	}

	internal void QueueSaveUiConfig( AppUiConfig config )
	{
		if( hasUiThreadAccess() ) {
			this.RecordSnapshot( config, startWorker: true, cancelDebounce: false );
		} else {
			_ = this.CaptureSnapshotOnOwnerAsync(
				config, startWorker: true, cancelDebounce: false, CancellationToken.None, warnOnError: true );
		}
	}

	internal static object? UnwrapLocalSettingValue( object? value )
	{
		if( value is not string raw )
			return value;
		int sep = raw.IndexOf( ':' );
		if( sep <= 0 )
			return raw;

		ReadOnlySpan<char> payload = raw.AsSpan( sep + 1 );
		const NumberStyles floatStyle = NumberStyles.Float | NumberStyles.AllowThousands;
		CultureInfo inv = CultureInfo.InvariantCulture;
		return raw.AsSpan( 0, sep ) switch
		{
			"System.String" => payload.ToString(),
			"System.Boolean" when bool.TryParse( payload, out bool b ) => b,
			"System.Int32" when int.TryParse( payload, NumberStyles.Integer, inv, out int i ) => i,
			"System.Int64" when long.TryParse( payload, NumberStyles.Integer, inv, out long l ) => l,
			"System.Double" when double.TryParse( payload, floatStyle, inv, out double d ) => d,
			"System.Single" when float.TryParse( payload, floatStyle, inv, out float f ) => f,
			"System.Decimal" when decimal.TryParse( payload, NumberStyles.Number, inv, out decimal m ) => m,
			_ => raw,
		};
	}

	private Task<JsonFileSettingsProvider> StartPreloadCoreAsync()
	{
		Task<JsonFileSettingsProvider>? created = null;
		created = Task.Run( () =>
		{
			try {
				JsonFileSettingsProvider opened = this.GetOrOpen();
				_ = this.EnsureUiConfigLoaded( opened );
				return opened;
			} catch {
				lock( this._preloadGate ) {
					if( ReferenceEquals( this._preloadTask, created ) ) {
						this._preloadTask = null;
					}
				}
				throw;
			}
		} );
		return created;
	}

	private JsonFileSettingsProvider OpenCore()
	{
		JsonFileSettingsProvider settings = new( settingsFilePath );
		if( settings.Errors.Count > 0 && File.Exists( settingsFilePath ) ) {
			if( !AtomicFileStore.HasBackup( settingsFilePath, "unreadable" ) ) {
				if( AtomicFileStore.TryBackUp( settingsFilePath, "unreadable", useUtcTimestamp: true ) is { } backupPath ) {
					HackLogger.Warn( "Settings", $"Backed up unreadable settings file to '{backupPath}'." );
				} else {
					this._unreadableFileProtected = true;
					HackLogger.Warn(
						"Settings", $"Protecting unreadable settings file '{settingsFilePath}' because no backup exists." );
				}
			}
			return settings;
		}

		if( !settings.Existed && !isConfigOverridden() ) {
			importPackagedSettings?.Invoke( settings );
		}
		if( !settings.Existed && settings.Errors.Count == 0 && !settings.Contains( UiConfigKey ) ) {
			this.TryImportLegacyAppConfig( settings );
		}
		return settings;
	}

	private AppUiConfig EnsureUiConfigLoaded( JsonFileSettingsProvider settings )
	{
		if( Volatile.Read( ref this._globalData ) is { } existing ) {
			return existing;
		}
		AppUiConfig loaded = this.LoadUiConfig( settings );
		return Interlocked.CompareExchange( ref this._globalData, loaded, null ) ?? loaded;
	}

	private async Task CaptureSnapshotOnOwnerAsync(
		AppUiConfig config,
		bool startWorker,
		bool cancelDebounce,
		CancellationToken ct,
		bool warnOnError = false )
	{
		if( hasUiThreadAccess() ) {
			this.RecordSnapshot( config, startWorker, cancelDebounce );
			return;
		}
		try {
			await runOnUiThreadAsync( () => this.RecordSnapshot( config, startWorker, cancelDebounce ), ct )
				.ConfigureAwait( false );
		} catch( InvalidOperationException ) when( !warnOnError ) {
			this.RecordSnapshot( config, startWorker, cancelDebounce );
		} catch( Exception e ) when( warnOnError ) {
			HackLogger.Warn( "Settings", $"Could not enqueue UI config save from background thread: {e.Message}", e );
		}
	}

	private void RecordSnapshot( AppUiConfig config, bool startWorker, bool cancelDebounce )
	{
		CancellationTokenSource? debounceToCancel = null;
		JsonElement snapshot = JsonSerializer.SerializeToElement( config, AppUiConfig.JsonOptions );
		lock( this._saveGate ) {
			this._pendingUiConfig = ( ++this._latestSaveSeq, snapshot );
			config.IsLoadedFromFile = true;
			if( cancelDebounce ) {
				this._debounceDeadlineTick = 0;
				debounceToCancel = this._debounceCts;
				this._debounceCts = null;
			} else if( startWorker ) {
				this._debounceDeadlineTick = this._debounceMs > 0 ? Environment.TickCount64 + this._debounceMs : 0;
				if( this._scheduledWorkerTask is null || this._scheduledWorkerTask.IsCompleted ) {
					this._scheduledWorkerTask = Task.Run( this.RunDebouncedWorkerAsync );
				}
			}
		}
		if( debounceToCancel is not null ) {
			debounceToCancel.Cancel();
			debounceToCancel.Dispose();
		}
	}

	private async Task RunDebouncedWorkerAsync()
	{
		try {
			while( true ) {
				await this.WaitForDebounceDeadlineAsync().ConfigureAwait( false );
				await this._writeSemaphore.WaitAsync().ConfigureAwait( false );
				try {
					if( this.TryDrainPendingLocked() ) {
						continue;
					}
					lock( this._saveGate ) {
						if( this._pendingUiConfig is null ) {
							this._scheduledWorkerTask = null;
							return;
						}
					}
				} finally {
					this._writeSemaphore.Release();
				}
			}
		} catch( Exception e ) {
			lock( this._saveGate ) {
				this._scheduledWorkerTask = null;
			}
			HackLogger.Warn( "Settings", $"Could not flush queued UI config: {e.Message}", e );
		}
	}

	private async Task WaitForDebounceDeadlineAsync()
	{
		while( true ) {
			int waitMs;
			CancellationTokenSource cts;
			lock( this._saveGate ) {
				if( this._pendingUiConfig is null ) {
					return;
				}
				long remaining = this._debounceDeadlineTick - Environment.TickCount64;
				if( remaining <= 0 ) {
					return;
				}
				waitMs = (int)Math.Min( remaining, int.MaxValue );
				cts = new CancellationTokenSource();
				this._debounceCts = cts;
			}
			try {
				if( !await AsyncDelay.WaitAsync( waitMs, cts.Token ).ConfigureAwait( false ) ) {
					return;
				}
			} finally {
				bool shouldDispose;
				lock( this._saveGate ) {
					shouldDispose = ReferenceEquals( this._debounceCts, cts );
					if( shouldDispose ) {
						this._debounceCts = null;
					}
				}
				if( shouldDispose ) {
					cts.Dispose();
				}
			}
		}
	}

	private async Task DrainPendingToDiskAsync( CancellationToken ct )
	{
		await this._writeSemaphore.WaitAsync( ct ).ConfigureAwait( false );
		try {
			_ = this.TryDrainPendingLocked();
		} finally {
			this._writeSemaphore.Release();
		}
	}

	private bool TryDrainPendingLocked()
	{
		(long Seq, JsonElement Snapshot)? work;
		lock( this._saveGate ) {
			work = this._pendingUiConfig;
			this._pendingUiConfig = null;
		}
		if( work is not { Seq: long seq, Snapshot: JsonElement snapshot } ) {
			return false;
		}
		if( seq > Volatile.Read( ref this._lastWrittenSeq ) ) {
			this.WriteUiConfigLocked( this.GetOrOpen(), snapshot );
			Volatile.Write( ref this._lastWrittenSeq, seq );
		}
		return true;
	}

	private void WriteUiConfigLocked( JsonFileSettingsProvider settings, JsonElement element )
	{
		if( this._unreadableFileProtected && File.Exists( settingsFilePath ) ) {
			string msg = $"Skipping UiConfig save because unreadable '{settingsFilePath}' could not be backed up.";
			if( Interlocked.Exchange( ref this._unreadableWarnLogged, 1 ) == 0 ) {
				HackLogger.Warn( "Settings", msg );
			}
			throw new IOException( msg );
		}
		settings.SetOrThrow( UiConfigKey, element );
	}

	private static AppUiConfig RecoverUiConfigSections( JsonElement raw )
	{
		AppUiConfig recovered = new() { IsLoadedFromFile = true };
		foreach( JsonProperty prop in raw.EnumerateObject() ) {
			if( !SectionRecoverers.TryGetValue( prop.Name, out Action<AppUiConfig, JsonElement>? apply ) ) {
				continue;
			}
			try {
				apply( recovered, prop.Value );
			} catch( Exception ex ) when( ex is JsonException or NotSupportedException ) {
				HackLogger.Warn(
					"Settings", $"Resetting corrupt {UiConfigKey} section '{prop.Name}' to defaults: {ex.Message}", ex );
			}
		}
		return recovered;
	}

	private static Action<AppUiConfig, JsonElement> Section<T>( Action<AppUiConfig, T> assign ) where T : class
		=> ( cfg, el ) =>
		{
			if( el.Deserialize<T>( AppUiConfig.JsonOptions ) is { } val ) {
				assign( cfg, val );
			}
		};

	private void CreateUiConfigCorruptBackupOnce()
	{
		if( Interlocked.Exchange( ref this._corruptBackupCreated, 1 ) == 0
			&& AtomicFileStore.TryBackUp( settingsFilePath, "uiconfig-corrupt", useUtcTimestamp: true ) is { } backupPath ) {
			HackLogger.Warn( "Settings", $"Backed up settings with corrupt {UiConfigKey} to '{backupPath}'." );
		}
	}

	private void TryImportLegacyAppConfig( JsonFileSettingsProvider settings )
	{
		try {
			if( !File.Exists( legacyAppConfigPath ) ) {
				return;
			}
			string json = File.ReadAllText( legacyAppConfigPath );
			if( JsonSerializer.Deserialize<AppUiConfig>( json, AppUiConfig.JsonOptions ) is not { } legacy ) {
				return;
			}
			settings.SetOrThrow( UiConfigKey, JsonSerializer.SerializeToElement( legacy, AppUiConfig.JsonOptions ) );
			HackLogger.Info(
				"Settings", $"Migrated legacy UI config from '{legacyAppConfigPath}' into '{settings.FilePath}'." );

			string migratedPath = $"{legacyAppConfigPath}.migrated";
			if( File.Exists( migratedPath ) ) {
				migratedPath = $"{migratedPath}-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}";
			}
			File.Move( legacyAppConfigPath, migratedPath );
		} catch( Exception e ) when( e is JsonException or IOException or UnauthorizedAccessException ) {
			HackLogger.Warn( "Settings", $"Legacy AppConfig.json could not be migrated: {e.Message}", e );
		}
	}
}