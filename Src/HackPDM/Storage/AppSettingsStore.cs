using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;
using HackPDM.Infrastructure;

namespace HackPDM.Storage;

/// <summary>Opens unified settings.json in <see cref="AppDataPaths.Config"/>, migrating legacy settings.</summary>
public static class AppSettingsStore
{
	public const string UiConfigKey = AppSettingsBackend.UiConfigKey;
	public static string FilePath => Path.Combine( AppDataPaths.Config, "settings.json" );

	private static string LegacyAppConfigPath => Path.Combine(
		AppDataPaths.IsConfigOverridden
			? AppDataPaths.Config
			: Environment.GetFolderPath( Environment.SpecialFolder.Personal ),
		"AppConfig.json" );

	internal static readonly AppSettingsBackend Backend = new(
		settingsFilePath: FilePath,
		legacyAppConfigPath: LegacyAppConfigPath,
		isConfigOverridden: static () => AppDataPaths.IsConfigOverridden,
		hasUiThreadAccess: static () => UiDispatcher.Current.HasThreadAccess,
		runOnUiThreadAsync: static ( action, ct ) => UiDispatcher.Current.RunAsync( action, ct ),
		importPackagedSettings: ImportPackagedSettings,
		onGlobalDataChanged: StatusBrushes.InvalidateCache );

	public static bool IsPreloaded => Backend.IsPreloaded;
	public static void StartPreload() => Backend.StartPreload();
	public static Task<JsonFileSettingsProvider> PreloadAsync( CancellationToken ct = default )
		=> Backend.PreloadAsync( ct );
	public static Task<JsonFileSettingsProvider> EnsureLoadedAsync( CancellationToken ct = default )
		=> Backend.EnsureLoadedAsync( ct );
	public static JsonFileSettingsProvider GetOrOpen() => Backend.GetOrOpen();
	public static JsonFileSettingsProvider Open() => Backend.GetOrOpen();
	internal static AppUiConfig LoadUiConfig() => Backend.LoadUiConfig();

	private static void ImportPackagedSettings( JsonFileSettingsProvider settings )
	{
		try
		{
			List<KeyValuePair<string, object?>> values = Windows.Storage.ApplicationData.Current.LocalSettings.Values
				.Where( v => !v.Key.StartsWith( "__UNO__", StringComparison.Ordinal )
					&& !v.Key.StartsWith( "__Uno.", StringComparison.Ordinal ) )
				.Select( v => new KeyValuePair<string, object?>(
					v.Key, AppSettingsBackend.UnwrapLocalSettingValue( v.Value ) ) )
				.ToList();
			int imported = settings.ImportMissing( values );
			if( imported > 0 )
			{
				HackLogger.Info(
					"Settings", $"Imported {imported} value(s) from packaged app settings to '{settings.FilePath}'" );
			}
		}
		catch( Exception e )
		{
			HackLogger.Debug( "Settings", $"No packaged settings to import: {e.Message}" );
		}
	}
}

/// <summary>Process-wide access to the unified UI configuration stored in <c>settings.json</c>.</summary>
public static class UIStorage
{
	public static bool IsLoaded => AppSettingsStore.Backend.IsUiConfigLoaded;
	public static AppUiConfig GlobalData
	{
		get => AppSettingsStore.Backend.GlobalData;
		set => AppSettingsStore.Backend.GlobalData = value;
	}

	public static ColorSettingsData ColorData => GlobalData.EColors;
	public static OdooEntryColumns ColumnsInfo => GlobalData.ColumnsSettings;
	public static Dictionary<string, OdooEntryColumnID?> Columns => GlobalData.ColumnsSettings.Columns;
	public static WorkspaceLayoutSettings WorkspaceLayout => GlobalData.WorkspaceLayout;

	public static Task PreloadAsync( CancellationToken ct = default ) => AppSettingsStore.PreloadAsync( ct );
	public static Task EnsureLoadedAsync( CancellationToken ct = default ) => AppSettingsStore.EnsureLoadedAsync( ct );
	public static void Save() => AppSettingsStore.Backend.SaveUiConfig( GlobalData );
	public static Task SaveAsync( CancellationToken ct = default )
		=> AppSettingsStore.Backend.SaveUiConfigAsync( GlobalData, ct );
	public static Task FlushAsync( CancellationToken ct = default )
		=> AppSettingsStore.Backend.FlushUiConfigAsync( GlobalData, ct );
	internal static Task BeginFlushFromUiThread( CancellationToken ct = default )
		=> AppSettingsStore.Backend.BeginFlushFromUiThread( GlobalData, ct );

	public static void SaveSafe()
	{
		try
		{
			AppSettingsStore.Backend.QueueSaveUiConfig( GlobalData );
		}
		catch( Exception e )
		{
			HackLogger.Warn( "Settings", $"Could not save UI config: {e.Message}", e );
		}
	}

	public static void Flush()
	{
		try
		{
			AppSettingsStore.Backend.FlushUiConfig( GlobalData );
		}
		catch( Exception e )
		{
			HackLogger.Warn( "Settings", $"Could not flush UI config: {e.Message}", e );
		}
	}
}
