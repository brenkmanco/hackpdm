using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;
using HackPDM.Core.Theming;

namespace HackPDM.Storage;

/// <summary>
/// Pure C# settings persistence backend handling off-UI-thread preload, UI-thread snapshot serialization
/// (<c>SaveGate</c>), monotonic serialized disk writes, unreadable-file protection, per-section <c>UiConfig</c>
/// recovery, and one-time legacy <c>AppConfig.json</c> migration.
/// </summary>
internal sealed class AppSettingsBackend
{
	public const string UiConfigKey = "UiConfig";

	private readonly string _settingsFilePath;
	private readonly string _legacyAppConfigPath;
	private readonly Func<bool> _isConfigOverridden;
	private readonly Func<bool> _hasUiThreadAccess;
	private readonly Func<Action, CancellationToken, Task> _runOnUiThreadAsync;
	private readonly Action<JsonFileSettingsProvider>? _importPackagedSettings;
	private readonly Action? _onGlobalDataChanged;
	private readonly int _debounceMs;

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
	private volatile bool _unreadableFileProtected;
	private int _unreadableWarnLogged;
	private int _corruptBackupCreated;

	public AppSettingsBackend(
		string settingsFilePath,
		string legacyAppConfigPath,
		Func<bool> isConfigOverridden,
		Func<bool> hasUiThreadAccess,
		Func<Action, CancellationToken, Task> runOnUiThreadAsync,
		Action<JsonFileSettingsProvider>? importPackagedSettings = null,
		Action? onGlobalDataChanged = null,
		int debounceMs = 50 )
	{
		_settingsFilePath = settingsFilePath;
		_legacyAppConfigPath = legacyAppConfigPath;
		_isConfigOverridden = isConfigOverridden;
		_hasUiThreadAccess = hasUiThreadAccess;
		_runOnUiThreadAsync = runOnUiThreadAsync;
		_importPackagedSettings = importPackagedSettings;
		_onGlobalDataChanged = onGlobalDataChanged;
		_debounceMs = Math.Max( 0, debounceMs );
	}

	public string FilePath => _settingsFilePath;
	public bool IsPreloaded => Volatile.Read( ref _settings ) is not null && Volatile.Read( ref _globalData ) is not null;
	public bool IsUiConfigLoaded => Volatile.Read( ref _globalData ) is not null;
	public bool IsUnreadableFileProtected => _unreadableFileProtected;

	public AppUiConfig GlobalData
	{
		get => Volatile.Read( ref _globalData ) ?? EnsureUiConfigLoaded( GetOrOpen() );
		set
		{
			Volatile.Write( ref _globalData, value ?? new AppUiConfig() );
			_onGlobalDataChanged?.Invoke();
		}
	}

	public void StartPreload() => _ = PreloadAsync();

	public Task<JsonFileSettingsProvider> PreloadAsync( CancellationToken ct = default )
	{
		if( ct.IsCancellationRequested )
			return Task.FromCanceled<JsonFileSettingsProvider>( ct );

		Task<JsonFileSettingsProvider> task;
		lock( _preloadGate )
		{
			if( _preloadTask is { IsFaulted: false, IsCanceled: false } existing )
			{
				task = existing;
			}
			else
			{
				task = Task.Run( () =>
				{
					JsonFileSettingsProvider opened = GetOrOpen();
					_ = EnsureUiConfigLoaded( opened );
					return opened;
				} );
				_preloadTask = task;
				_ = task.ContinueWith(
					static ( _, state ) =>
					{
						var (backend, expectedTask) = ((AppSettingsBackend, Task<JsonFileSettingsProvider>))state!;
						lock( backend._preloadGate )
						{
							if( ReferenceEquals( backend._preloadTask, expectedTask ) )
								backend._preloadTask = null;
						}
					},
					(this, task),
					CancellationToken.None,
					TaskContinuationOptions.NotOnRanToCompletion | TaskContinuationOptions.ExecuteSynchronously,
					TaskScheduler.Default );
			}
		}
		return ct.CanBeCanceled ? task.WaitAsync( ct ) : task;
	}

	public Task<JsonFileSettingsProvider> EnsureLoadedAsync( CancellationToken ct = default )
		=> PreloadAsync( ct );

	public JsonFileSettingsProvider GetOrOpen()
	{
		if( Volatile.Read( ref _settings ) is { } existing )
			return existing;
		lock( _openGate )
		{
			if( _settings is { } existingLocked )
				return existingLocked;
			JsonFileSettingsProvider opened = OpenCore();
			Volatile.Write( ref _settings, opened );
			return opened;
		}
	}

	private JsonFileSettingsProvider OpenCore()
	{
		JsonFileSettingsProvider settings = new( _settingsFilePath );
		bool unreadable = settings.Errors.Count > 0 && File.Exists( _settingsFilePath );
		if( unreadable )
		{
			EnsureUnreadableBackup( _settingsFilePath );
			if( !HasUnreadableBackup( _settingsFilePath ) )
			{
				_unreadableFileProtected = true;
				HackLogger.Warn( "Settings", $"Protecting unreadable settings file '{_settingsFilePath}' from overwrite because no backup exists." );
			}
			return settings;
		}

		if( !settings.Existed && !_isConfigOverridden() )
			_importPackagedSettings?.Invoke( settings );

		if( !settings.Existed && settings.Errors.Count == 0 && !settings.Contains( UiConfigKey ) )
			TryImportLegacyAppConfig( settings );

		return settings;
	}

	internal AppUiConfig LoadUiConfig() => LoadUiConfig( GetOrOpen() );

	internal AppUiConfig LoadUiConfig( JsonFileSettingsProvider settings )
	{
		JsonElement raw = settings.Get<JsonElement>( UiConfigKey );
		if( raw.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null )
			return new AppUiConfig();

		if( raw.ValueKind != JsonValueKind.Object )
		{
			HackLogger.Warn( "Settings", $"Unexpected JSON kind '{raw.ValueKind}' for {UiConfigKey}; using defaults." );
			CreateUiConfigCorruptBackupOnce();
			return new AppUiConfig();
		}

		try
		{
			AppUiConfig? parsed = raw.Deserialize<AppUiConfig>( AppUiConfig.JsonOptions );
			if( parsed is not null )
			{
				parsed.IsLoadedFromFile = true;
				return parsed;
			}
		}
		catch( Exception e ) when( e is JsonException or NotSupportedException )
		{
			HackLogger.Warn( "Settings", $"Could not deserialize {UiConfigKey}; attempting per-section recovery: {e.Message}", e );
			CreateUiConfigCorruptBackupOnce();
			return RecoverUiConfigSections( raw );
		}

		return new AppUiConfig();
	}

	private AppUiConfig EnsureUiConfigLoaded( JsonFileSettingsProvider settings )
	{
		if( Volatile.Read( ref _globalData ) is { } existing )
			return existing;
		AppUiConfig loaded = LoadUiConfig( settings );
		AppUiConfig? raced = Interlocked.CompareExchange( ref _globalData, loaded, null );
		return raced ?? loaded;
	}

	internal void SaveUiConfig( AppUiConfig config )
	{
		_ = SnapshotOnOwnerThread( config, cancelDebounce: true );
		DrainPendingToDiskSync();
	}

	internal void FlushUiConfig( AppUiConfig config ) => SaveUiConfig( config );

	internal Task SaveUiConfigAsync( AppUiConfig config, CancellationToken ct = default )
		=> FlushUiConfigAsync( config, ct );

	internal async Task FlushUiConfigAsync( AppUiConfig config, CancellationToken ct = default )
	{
		_ = await SnapshotOnOwnerThreadAsync( config, cancelDebounce: true, ct ).ConfigureAwait( false );
		await Task.Run( () => DrainPendingToDiskAsync( ct ), ct ).ConfigureAwait( false );
	}

	internal Task BeginFlushFromUiThread( AppUiConfig config, CancellationToken ct = default )
	{
		_ = SnapshotLocked( config, cancelDebounce: true );
		return Task.Run( () => DrainPendingToDiskAsync( ct ), ct );
	}

	internal void QueueSaveUiConfig( AppUiConfig config )
	{
		if( _hasUiThreadAccess() )
		{
			EnqueueOnUiThread( config );
			return;
		}
		_ = EnqueueFromBackgroundAsync( config );
	}

	private async Task EnqueueFromBackgroundAsync( AppUiConfig config )
	{
		try
		{
			await _runOnUiThreadAsync( () => EnqueueOnUiThread( config ), CancellationToken.None ).ConfigureAwait( false );
		}
		catch( Exception e )
		{
			HackLogger.Warn( "Settings", $"Could not enqueue UI config save from background thread: {e.Message}", e );
		}
	}

	private void EnqueueOnUiThread( AppUiConfig config )
	{
		JsonElement snapshot = JsonSerializer.SerializeToElement( config, AppUiConfig.JsonOptions );
		lock( _saveGate )
		{
			long seq = ++_latestSaveSeq;
			_pendingUiConfig = ( seq, snapshot );
			config.IsLoadedFromFile = true;
			if( _scheduledWorkerTask is null || _scheduledWorkerTask.IsCompleted )
			{
				CancellationTokenSource newCts = new();
				_debounceCts = newCts;
				_scheduledWorkerTask = Task.Run( () => RunDebouncedWorkerAsync( newCts ) );
			}
		}
	}

	private long SnapshotOnOwnerThread( AppUiConfig config, bool cancelDebounce )
	{
		if( _hasUiThreadAccess() )
			return SnapshotLocked( config, cancelDebounce );

		long seq = 0;
		try
		{
			_runOnUiThreadAsync( () => seq = SnapshotLocked( config, cancelDebounce ), CancellationToken.None )
				.GetAwaiter()
				.GetResult();
			return seq;
		}
		catch( InvalidOperationException )
		{
			// Dispatcher unavailable (e.g. shutting down): fall back to locked snapshot.
			return SnapshotLocked( config, cancelDebounce );
		}
	}

	private async Task<long> SnapshotOnOwnerThreadAsync( AppUiConfig config, bool cancelDebounce, CancellationToken ct )
	{
		if( _hasUiThreadAccess() )
			return SnapshotLocked( config, cancelDebounce );

		long seq = 0;
		try
		{
			await _runOnUiThreadAsync( () => seq = SnapshotLocked( config, cancelDebounce ), ct ).ConfigureAwait( false );
			return seq;
		}
		catch( InvalidOperationException )
		{
			return SnapshotLocked( config, cancelDebounce );
		}
	}

	private long SnapshotLocked( AppUiConfig config, bool cancelDebounce )
	{
		CancellationTokenSource? debounceToCancel = null;
		JsonElement snapshot = JsonSerializer.SerializeToElement( config, AppUiConfig.JsonOptions );
		long seq;
		lock( _saveGate )
		{
			seq = ++_latestSaveSeq;
			_pendingUiConfig = ( seq, snapshot );
			config.IsLoadedFromFile = true;
			if( cancelDebounce )
			{
				debounceToCancel = _debounceCts;
				_debounceCts = null;
			}
		}
		if( debounceToCancel is not null )
		{
			try { debounceToCancel.Cancel(); }
			catch( ObjectDisposedException ) { }
		}
		return seq;
	}

	private async Task RunDebouncedWorkerAsync( CancellationTokenSource initialCts )
	{
		try
		{
			try
			{
				if( _debounceMs > 0 )
					await Task.Delay( _debounceMs, initialCts.Token ).ConfigureAwait( false );
			}
			catch( OperationCanceledException )
			{
			}
			finally
			{
				lock( _saveGate )
				{
					if( ReferenceEquals( _debounceCts, initialCts ) )
						_debounceCts = null;
				}
				initialCts.Dispose();
			}

			while( true )
			{
				await _writeSemaphore.WaitAsync().ConfigureAwait( false );
				try
				{
					if( TryDrainPendingLocked() )
						continue;
					lock( _saveGate )
					{
						if( _pendingUiConfig is null )
						{
							_scheduledWorkerTask = null;
							return;
						}
					}
				}
				finally
				{
					_writeSemaphore.Release();
				}
			}
		}
		catch( Exception e )
		{
			lock( _saveGate )
				_scheduledWorkerTask = null;
			HackLogger.Warn( "Settings", $"Could not flush queued UI config: {e.Message}", e );
		}
	}

	private void DrainPendingToDiskSync()
	{
		_writeSemaphore.Wait();
		try
		{
			_ = TryDrainPendingLocked();
		}
		finally
		{
			_writeSemaphore.Release();
		}
	}

	private async Task DrainPendingToDiskAsync( CancellationToken ct )
	{
		await _writeSemaphore.WaitAsync( ct ).ConfigureAwait( false );
		try
		{
			_ = TryDrainPendingLocked();
		}
		finally
		{
			_writeSemaphore.Release();
		}
	}

	private bool TryDrainPendingLocked()
	{
		(long Seq, JsonElement Snapshot)? work;
		lock( _saveGate )
		{
			work = _pendingUiConfig;
			_pendingUiConfig = null;
		}
		if( work is not { Seq: long seq, Snapshot: JsonElement snapshot } )
			return false;
		if( seq > Volatile.Read( ref _lastWrittenSeq ) )
		{
			WriteUiConfigLocked( GetOrOpen(), snapshot );
			Volatile.Write( ref _lastWrittenSeq, seq );
		}
		return true;
	}

	private void WriteUiConfigLocked( JsonFileSettingsProvider settings, JsonElement element )
	{
		if( _unreadableFileProtected && File.Exists( _settingsFilePath ) )
		{
			if( Interlocked.Exchange( ref _unreadableWarnLogged, 1 ) == 0 )
				HackLogger.Warn( "Settings", $"Skipping UiConfig save because existing unreadable '{_settingsFilePath}' could not be backed up." );
			return;
		}
		settings.Set( UiConfigKey, element );
	}

	private AppUiConfig RecoverUiConfigSections( JsonElement raw )
	{
		AppUiConfig recovered = new() { IsLoadedFromFile = true };
		foreach( JsonProperty prop in raw.EnumerateObject() )
		{
			try
			{
				if( TrySection<WindowSettingsData>( prop, "WindowSettings", out WindowSettingsData? win ) )
					recovered.Win = win!;
				else if( TrySection<ColorSettingsData>( prop, "OdooEntryColors", out ColorSettingsData? colors ) )
					recovered.EColors = colors!;
				else if( TrySection<OdooEntryColumns>( prop, "ColumnSettings", out OdooEntryColumns? cols ) )
					recovered.ColumnsSettings = cols!;
				else if( TrySection<ThemeSettings>( prop, nameof( AppUiConfig.Theme ), out ThemeSettings? theme ) )
					recovered.Theme = theme!;
				else if( TrySection<WorkspaceLayoutSettings>( prop, nameof( AppUiConfig.WorkspaceLayout ), out WorkspaceLayoutSettings? layout ) )
					recovered.WorkspaceLayout = layout!;
				else if( TrySection<AccessibilitySettings>( prop, nameof( AppUiConfig.Accessibility ), out AccessibilitySettings? acc ) )
					recovered.Accessibility = acc!;
			}
			catch( Exception ex ) when( ex is JsonException or NotSupportedException )
			{
				HackLogger.Warn( "Settings", $"Resetting corrupt {UiConfigKey} section '{prop.Name}' to defaults: {ex.Message}", ex );
			}

			static bool TrySection<T>( JsonProperty property, string name, out T? value ) where T : class
			{
				if( string.Equals( property.Name, name, StringComparison.OrdinalIgnoreCase ) )
				{
					value = property.Value.Deserialize<T>( AppUiConfig.JsonOptions );
					return value is not null;
				}
				value = null;
				return false;
			}
		}
		return recovered;
	}

	private void CreateUiConfigCorruptBackupOnce()
	{
		if( Interlocked.Exchange( ref _corruptBackupCreated, 1 ) != 0 )
			return;
		if( TryBackUpFile( _settingsFilePath, "uiconfig-corrupt" ) is { } backupPath )
			HackLogger.Warn( "Settings", $"Backed up settings with corrupt {UiConfigKey} to '{backupPath}'." );
	}

	private static void EnsureUnreadableBackup( string filePath )
	{
		if( HasUnreadableBackup( filePath ) )
			return;
		if( TryBackUpFile( filePath, "unreadable" ) is { } backupPath )
			HackLogger.Warn( "Settings", $"Backed up unreadable settings file to '{backupPath}'." );
	}

	private static bool HasUnreadableBackup( string filePath )
	{
		try
		{
			string? dir = Path.GetDirectoryName( filePath );
			string fileName = Path.GetFileName( filePath );
			if( string.IsNullOrEmpty( dir ) || !Directory.Exists( dir ) )
				return false;
			foreach( string _ in Directory.EnumerateFiles( dir, $"{fileName}.unreadable-*" ) )
				return true;
		}
		catch( Exception e ) when( e is IOException or UnauthorizedAccessException )
		{
		}
		return false;
	}

	internal static string? TryBackUpFile( string filePath, string suffix )
	{
		try
		{
			if( !File.Exists( filePath ) )
				return null;
			string backupPath = $"{filePath}.{suffix}-{DateTime.UtcNow:yyyyMMdd-HHmmss}";
			if( File.Exists( backupPath ) )
				backupPath = $"{backupPath}-{Guid.NewGuid():N}";
			File.Copy( filePath, backupPath, overwrite: false );
			return backupPath;
		}
		catch( Exception e ) when( e is IOException or UnauthorizedAccessException )
		{
			return null;
		}
	}

	private void TryImportLegacyAppConfig( JsonFileSettingsProvider settings )
	{
		try
		{
			if( !File.Exists( _legacyAppConfigPath ) )
				return;
			AppUiConfig? legacy = JsonSerializer.Deserialize<AppUiConfig>( File.ReadAllText( _legacyAppConfigPath ), AppUiConfig.JsonOptions );
			if( legacy is null )
				return;
			settings.Set( UiConfigKey, JsonSerializer.SerializeToElement( legacy, AppUiConfig.JsonOptions ) );
			HackLogger.Info( "Settings", $"Migrated legacy UI configuration from '{_legacyAppConfigPath}' into '{settings.FilePath}'." );
			TryMarkLegacyAppConfigMigrated();
		}
		catch( Exception e ) when( e is JsonException or IOException or UnauthorizedAccessException )
		{
			HackLogger.Warn( "Settings", $"Legacy AppConfig.json could not be migrated: {e.Message}", e );
		}
	}

	private void TryMarkLegacyAppConfigMigrated()
	{
		try
		{
			if( !File.Exists( _legacyAppConfigPath ) )
				return;
			string migratedPath = $"{_legacyAppConfigPath}.migrated";
			if( File.Exists( migratedPath ) )
				migratedPath = $"{migratedPath}-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}";
			File.Move( _legacyAppConfigPath, migratedPath );
		}
		catch( Exception e ) when( e is IOException or UnauthorizedAccessException )
		{
			HackLogger.Warn( "Settings", $"Could not rename migrated AppConfig.json: {e.Message}", e );
		}
	}

	internal static object? UnwrapLocalSettingValue( object? value )
	{
		if( value is not string raw )
			return value;

		int sep = raw.IndexOf( ':' );
		if( sep <= 0 )
			return raw;

		ReadOnlySpan<char> typeName = raw.AsSpan( 0, sep );
		ReadOnlySpan<char> payload = raw.AsSpan( sep + 1 );
		return typeName switch
		{
			"System.String" => payload.ToString(),
			"System.Boolean" when bool.TryParse( payload, out bool b ) => b,
			"System.Int32" when int.TryParse( payload, NumberStyles.Integer, CultureInfo.InvariantCulture, out int i ) => i,
			"System.Int64" when long.TryParse( payload, NumberStyles.Integer, CultureInfo.InvariantCulture, out long l ) => l,
			"System.Double" when double.TryParse( payload, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out double d ) => d,
			"System.Single" when float.TryParse( payload, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out float f ) => f,
			"System.Decimal" when decimal.TryParse( payload, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal m ) => m,
			_ => raw,
		};
	}
}
