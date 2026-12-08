using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;
using HackPDM.Infrastructure;

namespace HackPDM.Storage;

/// <summary>Opens unified settings.json in <see cref="AppDataPaths.Config"/>, importing legacy packaged settings and AppConfig.json on first run.</summary>
public static class AppSettingsStore
{
	public const string UiConfigKey = AppSettingsBackend.UiConfigKey;

	public static string FilePath => Path.Combine( AppDataPaths.Config, "settings.json" );

	/// <summary>Legacy AppConfig.json location used for one-time migration into <see cref="FilePath"/>.</summary>
	private static string LegacyAppConfigPath => Path.Combine(
		AppDataPaths.IsConfigOverridden
			? AppDataPaths.Config
			: Environment.GetFolderPath( Environment.SpecialFolder.Personal ),
		"AppConfig.json" );

	private static readonly AppSettingsBackend Backend = new(
		settingsFilePath: FilePath,
		legacyAppConfigPath: LegacyAppConfigPath,
		isConfigOverridden: static () => AppDataPaths.IsConfigOverridden,
		hasUiThreadAccess: static () => UiDispatcher.Current.HasThreadAccess,
		runOnUiThreadAsync: static ( action, ct ) => UiDispatcher.Current.RunAsync( action, ct ),
		importPackagedSettings: ImportPackagedSettings,
		onGlobalDataChanged: StatusBrushes.InvalidateCache );

	public static bool IsPreloaded => Backend.IsPreloaded;
	internal static bool IsUiConfigLoaded => Backend.IsUiConfigLoaded;
	internal static AppUiConfig GlobalData
	{
		get => Backend.GlobalData;
		set => Backend.GlobalData = value;
	}

	public static void StartPreload() => Backend.StartPreload();
	public static Task<JsonFileSettingsProvider> PreloadAsync( CancellationToken ct = default ) => Backend.PreloadAsync( ct );
	public static Task<JsonFileSettingsProvider> EnsureLoadedAsync( CancellationToken ct = default ) => Backend.EnsureLoadedAsync( ct );
	public static JsonFileSettingsProvider GetOrOpen() => Backend.GetOrOpen();
	public static JsonFileSettingsProvider Open() => Backend.GetOrOpen();

	internal static AppUiConfig LoadUiConfig() => Backend.LoadUiConfig();
	internal static void FlushUiConfig( AppUiConfig config ) => Backend.FlushUiConfig( config );
	internal static void SaveUiConfig( AppUiConfig config ) => Backend.SaveUiConfig( config );
	internal static Task SaveUiConfigAsync( AppUiConfig config, CancellationToken ct = default ) => Backend.SaveUiConfigAsync( config, ct );
	internal static Task FlushUiConfigAsync( AppUiConfig config, CancellationToken ct = default ) => Backend.FlushUiConfigAsync( config, ct );
	internal static Task BeginFlushFromUiThread( AppUiConfig config, CancellationToken ct = default ) => Backend.BeginFlushFromUiThread( config, ct );
	internal static void QueueSaveUiConfig( AppUiConfig config ) => Backend.QueueSaveUiConfig( config );

	private static void ImportPackagedSettings( JsonFileSettingsProvider settings )
	{
		try
		{
			List<KeyValuePair<string, object?>> values = Windows.Storage.ApplicationData.Current.LocalSettings.Values
				.Where( v => !v.Key.StartsWith( "__UNO__", StringComparison.Ordinal ) && !v.Key.StartsWith( "__Uno.", StringComparison.Ordinal ) )
				.Select( v => new KeyValuePair<string, object?>( v.Key, AppSettingsBackend.UnwrapLocalSettingValue( v.Value ) ) )
				.ToList();
			int imported = settings.ImportMissing( values );
			if( imported > 0 )
				HackLogger.Info( "Settings", $"Imported {imported} value(s) from packaged app settings to '{settings.FilePath}'" );
		}
		catch( Exception e )
		{
			HackLogger.Debug( "Settings", $"No packaged settings to import: {e.Message}" );
		}
	}

	internal static object? UnwrapLocalSettingValue( object? value )
		=> AppSettingsBackend.UnwrapLocalSettingValue( value );
}

/// <summary>Process-wide access to the unified UI configuration stored in <c>settings.json</c>.</summary>
public static class UIStorage
{
	public static bool IsLoaded => AppSettingsStore.IsUiConfigLoaded;

	public static AppUiConfig GlobalData
	{
		get => AppSettingsStore.GlobalData;
		set => AppSettingsStore.GlobalData = value;
	}

	public static ColorSettingsData ColorData => GlobalData.EColors;
	public static OdooEntryColumns ColumnsInfo => GlobalData.ColumnsSettings;
	public static Dictionary<string, OdooEntryColumnID?> Columns => GlobalData.ColumnsSettings.Columns;
	public static WorkspaceLayoutSettings WorkspaceLayout => GlobalData.WorkspaceLayout;

	public static Task PreloadAsync( CancellationToken ct = default ) => AppSettingsStore.PreloadAsync( ct );
	public static Task EnsureLoadedAsync( CancellationToken ct = default ) => AppSettingsStore.EnsureLoadedAsync( ct );

	public static void Save() => AppSettingsStore.SaveUiConfig( GlobalData );

	public static void SaveSafe()
	{
		try { AppSettingsStore.QueueSaveUiConfig( GlobalData ); }
		catch( Exception e ) { HackLogger.Warn( "Settings", $"Could not save UI config: {e.Message}", e ); }
	}

	public static Task SaveAsync( CancellationToken ct = default )
		=> AppSettingsStore.SaveUiConfigAsync( GlobalData, ct );

	public static void Flush()
	{
		try { AppSettingsStore.FlushUiConfig( GlobalData ); }
		catch( Exception e ) { HackLogger.Warn( "Settings", $"Could not flush UI config: {e.Message}", e ); }
	}

	public static Task FlushAsync( CancellationToken ct = default )
		=> AppSettingsStore.FlushUiConfigAsync( GlobalData, ct );

	internal static Task BeginFlushFromUiThread( CancellationToken ct = default )
		=> AppSettingsStore.BeginFlushFromUiThread( GlobalData, ct );
}
