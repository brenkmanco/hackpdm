using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;
using HackPDM.Core.Theming;

namespace HackPDM.Common;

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
	private (long Seq, AppUiConfig Snapshot)? _pendingUiConfig;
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
		long seq = SnapshotOnOwnerThread( config, cancelDebounce: true );
		DrainPendingToDiskSync( seq );
	}

	internal void FlushUiConfig( AppUiConfig config ) => SaveUiConfig( config );

	internal Task SaveUiConfigAsync( AppUiConfig config, CancellationToken ct = default )
		=> FlushUiConfigAsync( config, ct );

	internal async Task FlushUiConfigAsync( AppUiConfig config, CancellationToken ct = default )
	{
		long seq = await SnapshotOnOwnerThreadAsync( config, cancelDebounce: true, ct ).ConfigureAwait( false );
		await Task.Run( () => DrainPendingToDiskAsync( seq, ct ), ct ).ConfigureAwait( false );
	}

	internal Task BeginFlushFromUiThread( AppUiConfig config, CancellationToken ct = default )
	{
		long seq = SnapshotLocked( config, cancelDebounce: true );
		return Task.Run( () => DrainPendingToDiskAsync( seq, ct ), ct );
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
		CancellationTokenSource? newCts = null;
		AppUiConfig snapshot = CloneUiConfig( config );
		lock( _saveGate )
		{
			long seq = ++_latestSaveSeq;
			_pendingUiConfig = ( seq, snapshot );
			config.IsLoadedFromFile = true;
			if( _scheduledWorkerTask is null || _scheduledWorkerTask.IsCompleted )
			{
				newCts = new CancellationTokenSource();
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
		catch( Exception e ) when( e is InvalidOperationException )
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
		AppUiConfig snapshot = CloneUiConfig( config );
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
					(long Seq, AppUiConfig Snapshot)? work;
					lock( _saveGate )
					{
						work = _pendingUiConfig;
						_pendingUiConfig = null;
					}
					if( work is { Seq: var seq, Snapshot: var snapshot } )
					{
						if( seq > Volatile.Read( ref _lastWrittenSeq ) )
						{
							JsonElement element = JsonSerializer.SerializeToElement( snapshot, AppUiConfig.JsonOptions );
							JsonFileSettingsProvider settings = GetOrOpen();
							WriteUiConfigLocked( settings, element );
							Volatile.Write( ref _lastWrittenSeq, seq );
						}
						continue;
					}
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

	private void DrainPendingToDiskSync( long targetSeq )
	{
		_writeSemaphore.Wait();
		try
		{
			DrainPendingLocked( targetSeq );
		}
		finally
		{
			_writeSemaphore.Release();
		}
	}

	private async Task DrainPendingToDiskAsync( long targetSeq, CancellationToken ct )
	{
		await _writeSemaphore.WaitAsync( ct ).ConfigureAwait( false );
		try
		{
			DrainPendingLocked( targetSeq );
		}
		finally
		{
			_writeSemaphore.Release();
		}
	}

	private void DrainPendingLocked( long targetSeq )
	{
		(long Seq, AppUiConfig Snapshot)? work;
		lock( _saveGate )
		{
			work = _pendingUiConfig;
			_pendingUiConfig = null;
		}
		if( work is { Seq: var seq, Snapshot: var snapshot } && seq > Volatile.Read( ref _lastWrittenSeq ) )
		{
			JsonElement element = JsonSerializer.SerializeToElement( snapshot, AppUiConfig.JsonOptions );
			JsonFileSettingsProvider settings = GetOrOpen();
			WriteUiConfigLocked( settings, element );
			Volatile.Write( ref _lastWrittenSeq, seq );
		}
		_ = targetSeq;
	}

	private static AppUiConfig CloneUiConfig( AppUiConfig src )
	{
		Dictionary<string, WindowConfigData> clonedWindows = new( src.Win.PresetWindowConfig.Count, src.Win.PresetWindowConfig.Comparer );
		foreach( var (k, v) in src.Win.PresetWindowConfig )
		{
			if( v is null )
				continue;
			clonedWindows[ k ] = new WindowConfigData
			{
				Title = v.Title,
				PositionAndSize = v.PositionAndSize,
				HasSavedPosition = v.HasSavedPosition,
				HasSavedSize = v.HasSavedSize,
				IsMaximized = v.IsMaximized,
				WindowKind = v.WindowKind,
			};
		}

		Dictionary<string, OdooEntryColumnID?> clonedColumns = new( src.ColumnsSettings.Columns.Count, src.ColumnsSettings.Columns.Comparer );
		foreach( var (k, v) in src.ColumnsSettings.Columns )
		{
			clonedColumns[ k ] = v is null
				? null
				: new OdooEntryColumnID
				{
					BindingPath = v.BindingPath,
					Column = new OdooEntryColumn
					{
						DisplayIndex = v.Column.DisplayIndex,
						Header = v.Column.Header,
						Width = v.Column.Width,
						AutoSize = v.Column.AutoSize,
					},
				};
		}

		return new AppUiConfig
		{
			IsLoadedFromFile = true,
			Win = new WindowSettingsData { PresetWindowConfig = clonedWindows },
			EColors = new ColorSettingsData
			{
				White = src.EColors.White,
				Black = src.EColors.Black,
				LightGray = src.EColors.LightGray,
				Gray = src.EColors.Gray,
				MustardYellow = src.EColors.MustardYellow,
				DarkGray = src.EColors.DarkGray,
				DarkRed = src.EColors.DarkRed,
				DarkBlue = src.EColors.DarkBlue,
				DarkOliveGreen = src.EColors.DarkOliveGreen,
				OrangeEntry = src.EColors.OrangeEntry,
				BlueEntry = src.EColors.BlueEntry,
			},
			ColumnsSettings = new OdooEntryColumns
			{
				RowHeight = src.ColumnsSettings.RowHeight,
				FontSize = src.ColumnsSettings.FontSize,
				GroupingEnabled = src.ColumnsSettings.GroupingEnabled,
				GroupCollapsed = src.ColumnsSettings.GroupCollapsed,
				GroupBy = new GroupByField
				{
					FieldName = src.ColumnsSettings.GroupBy.FieldName,
					SortDirection = src.ColumnsSettings.GroupBy.SortDirection,
				},
				Columns = clonedColumns,
			},
			Theme = new ThemeSettings
			{
				Mode = src.Theme.Mode,
				Palette = src.Theme.Palette,
				Form = src.Theme.Form,
				ShowTreeBranchLines = src.Theme.ShowTreeBranchLines,
				Light = new Dictionary<string, string>( src.Theme.Light ?? [], StringComparer.Ordinal ),
				Dark = new Dictionary<string, string>( src.Theme.Dark ?? [], StringComparer.Ordinal ),
			},
			WorkspaceLayout = new WorkspaceLayoutSettings
			{
				ShowFoldersPane = src.WorkspaceLayout.ShowFoldersPane,
				FoldersDock = src.WorkspaceLayout.FoldersDock,
				FoldersPaneWidth = src.WorkspaceLayout.FoldersPaneWidth,
				ShowDetailsPane = src.WorkspaceLayout.ShowDetailsPane,
				DetailsDock = src.WorkspaceLayout.DetailsDock,
				DetailsPaneHeight = src.WorkspaceLayout.DetailsPaneHeight,
				DetailsRightWidth = src.WorkspaceLayout.DetailsRightWidth,
				ShowPreviewPane = src.WorkspaceLayout.ShowPreviewPane,
				PreviewPlacement = src.WorkspaceLayout.PreviewPlacement,
				PreviewPaneSize = src.WorkspaceLayout.PreviewPaneSize,
				ShowGraphFoldersPane = src.WorkspaceLayout.ShowGraphFoldersPane,
				ShowGraphFilesPane = src.WorkspaceLayout.ShowGraphFilesPane,
				GraphFoldersWidth = src.WorkspaceLayout.GraphFoldersWidth,
				GraphFilesWidth = src.WorkspaceLayout.GraphFilesWidth,
				GraphMaxDepth = src.WorkspaceLayout.GraphMaxDepth,
				GraphMaxBreadth = src.WorkspaceLayout.GraphMaxBreadth,
				GraphMaxBranchDepth = src.WorkspaceLayout.GraphMaxBranchDepth,
				SearchDock = src.WorkspaceLayout.SearchDock,
				SearchDrawerWidth = src.WorkspaceLayout.SearchDrawerWidth,
				StatusDrawerHeight = src.WorkspaceLayout.StatusDrawerHeight,
				StatusTopSplitRatio = src.WorkspaceLayout.StatusTopSplitRatio,
				StatusLeftSplitRatio = src.WorkspaceLayout.StatusLeftSplitRatio,
				SearchMinimalMode = src.WorkspaceLayout.SearchMinimalMode,
				StatusMinimalMode = src.WorkspaceLayout.StatusMinimalMode,
			},
			Accessibility = new AccessibilitySettings
			{
				HighContrastText = src.Accessibility.HighContrastText,
				ComfortableRowSpacing = src.Accessibility.ComfortableRowSpacing,
				TextSize = src.Accessibility.TextSize,
			},
		};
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
				if( string.Equals( prop.Name, "WindowSettings", StringComparison.OrdinalIgnoreCase ) )
				{
					if( prop.Value.Deserialize<WindowSettingsData>( AppUiConfig.JsonOptions ) is { } win )
						recovered.Win = win;
				}
				else if( string.Equals( prop.Name, "OdooEntryColors", StringComparison.OrdinalIgnoreCase ) )
				{
					if( prop.Value.Deserialize<ColorSettingsData>( AppUiConfig.JsonOptions ) is { } colors )
						recovered.EColors = colors;
				}
				else if( string.Equals( prop.Name, "ColumnSettings", StringComparison.OrdinalIgnoreCase ) )
				{
					if( prop.Value.Deserialize<OdooEntryColumns>( AppUiConfig.JsonOptions ) is { } cols )
						recovered.ColumnsSettings = cols;
				}
				else if( string.Equals( prop.Name, nameof( AppUiConfig.Theme ), StringComparison.OrdinalIgnoreCase ) )
				{
					if( prop.Value.Deserialize<ThemeSettings>( AppUiConfig.JsonOptions ) is { } theme )
						recovered.Theme = theme;
				}
				else if( string.Equals( prop.Name, nameof( AppUiConfig.WorkspaceLayout ), StringComparison.OrdinalIgnoreCase ) )
				{
					if( prop.Value.Deserialize<WorkspaceLayoutSettings>( AppUiConfig.JsonOptions ) is { } layout )
						recovered.WorkspaceLayout = layout;
				}
				else if( string.Equals( prop.Name, nameof( AppUiConfig.Accessibility ), StringComparison.OrdinalIgnoreCase ) )
				{
					if( prop.Value.Deserialize<AccessibilitySettings>( AppUiConfig.JsonOptions ) is { } acc )
						recovered.Accessibility = acc;
				}
			}
			catch( Exception ex ) when( ex is JsonException or NotSupportedException )
			{
				HackLogger.Warn( "Settings", $"Resetting corrupt {UiConfigKey} section '{prop.Name}' to defaults: {ex.Message}", ex );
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
