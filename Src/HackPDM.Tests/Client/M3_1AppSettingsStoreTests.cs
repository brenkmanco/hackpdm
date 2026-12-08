using System.Collections.Concurrent;
using System.Text.Json;

using HackPDM.Core.Theming;
using HackPDM.Storage;

namespace HackPDM.Tests.Client;

public sealed class M3_1AppSettingsStoreTests : IDisposable
{
	private readonly TempDir _temp = new( "m31-settings" );
	private readonly string _settingsPath;
	private readonly string _legacyPath;

	public M3_1AppSettingsStoreTests()
	{
		_settingsPath = _temp.Combine( "settings.json" );
		_legacyPath = _temp.Combine( "AppConfig.json" );
	}

	public void Dispose() => _temp.Dispose();

	private static Task RunInlineAsync( Action action, CancellationToken ct )
	{
		ct.ThrowIfCancellationRequested();
		action();
		return Task.CompletedTask;
	}

	private AppSettingsBackend CreateBackend(
		bool isConfigOverridden = true,
		Action<JsonFileSettingsProvider>? importPackagedSettings = null,
		Func<bool>? hasUiThreadAccess = null,
		Func<Action, CancellationToken, Task>? runOnUiThreadAsync = null,
		int debounceMs = 15 )
		=> new(
			settingsFilePath: _settingsPath,
			legacyAppConfigPath: _legacyPath,
			isConfigOverridden: () => isConfigOverridden,
			hasUiThreadAccess: hasUiThreadAccess ?? ( static () => true ),
			runOnUiThreadAsync: runOnUiThreadAsync ?? RunInlineAsync,
			importPackagedSettings: importPackagedSettings,
			debounceMs: debounceMs );

	private (
		AppSettingsBackend Backend, ManualResetEventSlim Entered, ManualResetEventSlim Release,
		Func<int> Opens, Func<bool> ReleasedCleanly) CreateGatedBackend( string key )
	{
		ManualResetEventSlim entered = new( false );
		ManualResetEventSlim release = new( false );
		bool releasedCleanly = false;
		int opens = 0;

		AppSettingsBackend backend = CreateBackend(
			isConfigOverridden: false,
			importPackagedSettings: provider =>
			{
				Interlocked.Increment( ref opens );
				entered.Set();
				releasedCleanly = release.Wait( TimeSpan.FromSeconds( 5 ) );
				provider.Set( key, "ok" );
			} );

		return ( backend, entered, release, () => opens, () => releasedCleanly );
	}

	private Task WriteLegacyConfigAsync( AppUiConfig config )
		=> File.WriteAllTextAsync( _legacyPath, JsonSerializer.Serialize( config, AppUiConfig.JsonOptions ) );

	private static void AssertGatedLoaded(
		AppSettingsBackend backend,
		string key,
		JsonFileSettingsProvider first,
		JsonFileSettingsProvider second,
		Func<int> opens,
		Func<bool> releasedCleanly )
	{
		Assert.True( releasedCleanly() );
		Assert.Equal( 1, opens() );
		Assert.Same( first, second );
		Assert.True( backend.IsPreloaded );
		Assert.True( backend.IsUiConfigLoaded );
		Assert.Equal( "ok", second.Get<string>( key ) );
	}

	[Fact]
	public async Task PreloadAsync_LoadsSettingsAndUiConfig_AndIsIdempotent()
	{
		AppUiConfig seed = new();
		seed.Theme.Palette = PaletteName.NavyBlue;
		seed.Theme.Form = FormName.Fancy;
		string rawJson = JsonSerializer.Serialize(
			new Dictionary<string, JsonElement>
			{
				[ AppSettingsBackend.UiConfigKey ] = JsonSerializer.SerializeToElement( seed, AppUiConfig.JsonOptions ),
			} );
		await File.WriteAllTextAsync( _settingsPath, rawJson );

		AppSettingsBackend backend = CreateBackend();
		Assert.False( backend.IsPreloaded );

		JsonFileSettingsProvider first = await backend.PreloadAsync();
		JsonFileSettingsProvider second = await backend.EnsureLoadedAsync();

		Assert.Same( first, second );
		Assert.True( backend.IsPreloaded );
		Assert.True( backend.IsUiConfigLoaded );
		Assert.Equal( PaletteName.NavyBlue, backend.GlobalData.Theme.Palette );
		Assert.Equal( FormName.Fancy, backend.GlobalData.Theme.Form );
		Assert.True( backend.GlobalData.IsLoadedFromFile );
	}

	[Fact]
	public async Task PreloadAsync_DoesNotCacheFaultedTask_AndRetriesOnSubsequentCall()
	{
		int attempts = 0;
		AppSettingsBackend backend = CreateBackend(
			isConfigOverridden: false,
			importPackagedSettings: provider =>
			{
				if( Interlocked.Increment( ref attempts ) == 1 )
					throw new InvalidOperationException( "Transient preload error" );
				provider.Set( "RecoveredKey", "ok" );
			} );

		await Assert.ThrowsAsync<InvalidOperationException>( () => backend.PreloadAsync() );
		Assert.False( backend.IsPreloaded );

		JsonFileSettingsProvider retried = await backend.PreloadAsync();
		JsonFileSettingsProvider ensured = await backend.EnsureLoadedAsync();

		Assert.Same( retried, ensured );
		Assert.Equal( 2, attempts );
		Assert.True( backend.IsPreloaded );
		Assert.Equal( "ok", retried.Get<string>( "RecoveredKey" ) );
	}

	[Fact]
	public async Task EnsureLoadedAsync_AndPreloadWithCanceledToken_ReturnImmediatelyWhileOpenCoreIsGated()
	{
		var (backend, entered, release, opens, releasedCleanly) = CreateGatedBackend( "NonBlockingKey" );
		using var _1 = entered;
		using var _2 = release;

		backend.StartPreload();
		Assert.True( entered.Wait( TimeSpan.FromSeconds( 5 ) ) );

		using CancellationTokenSource preCanceledCts = new();
		preCanceledCts.Cancel();
		Assert.True( backend.PreloadAsync( preCanceledCts.Token ).IsCanceled );

		Task<JsonFileSettingsProvider> ensuredTask = backend.EnsureLoadedAsync();
		Task<JsonFileSettingsProvider> secondPreloadTask = backend.PreloadAsync();
		Assert.False( ensuredTask.IsCompleted );
		Assert.False( secondPreloadTask.IsCompleted );
		Assert.False( backend.IsPreloaded );
		Assert.Same( ensuredTask, secondPreloadTask );

		release.Set();

		JsonFileSettingsProvider[] results = await Task.WhenAll( ensuredTask, secondPreloadTask );
		AssertGatedLoaded( backend, "NonBlockingKey", results[ 0 ], results[ 1 ], opens, releasedCleanly );
	}

	[Fact]
	public async Task EnsureLoadedAsync_ReturnsImmediatelyWhileGetOrOpenIsInOpenCore()
	{
		var (backend, entered, release, opens, releasedCleanly) = CreateGatedBackend( "OpenKey" );
		using var _1 = entered;
		using var _2 = release;

		Task<JsonFileSettingsProvider> openTask = Task.Run( () => backend.GetOrOpen() );
		Assert.True( entered.Wait( TimeSpan.FromSeconds( 5 ) ) );

		Task<JsonFileSettingsProvider> ensuredTask = backend.EnsureLoadedAsync();
		Assert.False( ensuredTask.IsCompleted );

		release.Set();

		AssertGatedLoaded( backend, "OpenKey", await openTask, await ensuredTask, opens, releasedCleanly );
	}

	[Fact]
	public async Task FlushUiConfigAsync_AndQueueSave_PreserveNewestSnapshot_AndSerializeOnOwnerThread()
	{
		using UiThreadHost ui = new();
		AppSettingsBackend backend = CreateBackend(
			hasUiThreadAccess: ui.HasAccess,
			runOnUiThreadAsync: ui.RunAsync,
			debounceMs: 25 );

		await backend.PreloadAsync();
		AppUiConfig config = backend.GlobalData;

		Task uiMutator = ui.RunAsync( () =>
		{
			for( int i = 0; i < 30; i++ )
			{
				config.Theme.Dark[ $"Custom{i}" ] = "#FF112233";
				config.ColumnsSettings.Columns[ $"Col{i}" ] = new OdooEntryColumnID { BindingPath = $"Col{i}" };
				if( i % 5 == 0 )
					backend.QueueSaveUiConfig( config );
			}
			config.Theme.Palette = PaletteName.Light;
			backend.QueueSaveUiConfig( config );
		}, CancellationToken.None );

		Task bgFlush1 = Task.Run( () => backend.FlushUiConfigAsync( config ) );
		Task bgFlush2 = Task.Run( () => backend.SaveUiConfigAsync( config ) );

		await Task.WhenAll( uiMutator, bgFlush1, bgFlush2 );
		await backend.FlushUiConfigAsync( config );

		AppSettingsBackend verify = CreateBackend();
		await verify.PreloadAsync();
		Assert.Equal( PaletteName.Light, verify.GlobalData.Theme.Palette );
		Assert.True( verify.GlobalData.ColumnsSettings.Columns.ContainsKey( "Col29" ) );
	}

	[Fact]
	public async Task OpenAndSave_ProtectsUnreadableSettingsFile_WhenNoBackupExists()
	{
		if( OperatingSystem.IsWindows() || string.Equals( Environment.UserName, "root", StringComparison.Ordinal ) )
			return;

		const string originalContent = "{\"OdooServer\":\"keep-me\"}";
		await File.WriteAllTextAsync( _settingsPath, originalContent );
		await WriteLegacyConfigAsync( new AppUiConfig() );
		File.SetUnixFileMode( _settingsPath, UnixFileMode.None );

		AppSettingsBackend backend = CreateBackend();
		JsonFileSettingsProvider settings = backend.GetOrOpen();

		Assert.NotEmpty( settings.Errors );
		Assert.True( backend.IsUnreadableFileProtected );
		Assert.True( File.Exists( _legacyPath ) ); // legacy migration must NOT run when settings.json is unreadable

		backend.GlobalData.Theme.Palette = PaletteName.NavyBlue;
		await backend.FlushUiConfigAsync( backend.GlobalData );

		File.SetUnixFileMode( _settingsPath, UnixFileMode.UserRead | UnixFileMode.UserWrite );
		Assert.Equal( originalContent, await File.ReadAllTextAsync( _settingsPath ) );
	}

	[Fact]
	public async Task LoadUiConfig_CorruptSection_CreatesOneTimeBackup_AndRecoversValidSections()
	{
		const string json = """
		{
		  "UiConfig": {
		    "Theme": { "Mode": "Light", "Palette": "Light", "Form": "Modern", "ShowTreeBranchLines": false },
		    "Accessibility": { "HighContrastText": true, "TextSize": "Large" },
		    "WorkspaceLayout": { "SearchDrawerWidth": 512, "SearchMinimalMode": true },
		    "ColumnSettings": { "RowHeight": "not-a-number" }
		  }
		}
		""";
		await File.WriteAllTextAsync( _settingsPath, json );

		AppSettingsBackend backend = CreateBackend();
		await backend.PreloadAsync();

		AppUiConfig loaded = backend.GlobalData;
		Assert.True( loaded.IsLoadedFromFile );
		Assert.Equal( PaletteName.Light, loaded.Theme.Palette );
		Assert.Equal( FormName.Modern, loaded.Theme.Form );
		Assert.False( loaded.Theme.ShowTreeBranchLines );
		Assert.True( loaded.Accessibility.HighContrastText );
		Assert.Equal( TextSize.Large, loaded.Accessibility.TextSize );
		Assert.Equal( 512, loaded.WorkspaceLayout.SearchDrawerWidth );
		Assert.True( loaded.WorkspaceLayout.SearchMinimalMode );
		Assert.Equal( 36, loaded.ColumnsSettings.RowHeight );

		_ = backend.LoadUiConfig();
		Assert.Single( Directory.GetFiles( _temp.Path, "settings.json.uiconfig-corrupt-*" ) );
	}

	[Fact]
	public async Task Open_MigratesLegacyAppConfigOnlyOnFirstRun_AndRenamesToMigrated()
	{
		AppUiConfig legacy = new();
		legacy.Theme.Palette = PaletteName.NavyBlue;
		legacy.WorkspaceLayout.FoldersPaneWidth = 333;
		await WriteLegacyConfigAsync( legacy );

		AppSettingsBackend backend = CreateBackend();
		await backend.PreloadAsync();

		Assert.Equal( PaletteName.NavyBlue, backend.GlobalData.Theme.Palette );
		Assert.Equal( 333, backend.GlobalData.WorkspaceLayout.FoldersPaneWidth );
		Assert.False( File.Exists( _legacyPath ) );
		Assert.True( File.Exists( _legacyPath + ".migrated" ) );
	}

	[Fact]
	public async Task Open_DoesNotMigrateLegacyAppConfig_WhenSettingsJsonAlreadyExists()
	{
		await File.WriteAllTextAsync( _settingsPath, "{\"OdooServer\":\"https://example.invalid\"}" );
		AppUiConfig legacy = new();
		legacy.Theme.Palette = PaletteName.NavyBlue;
		await WriteLegacyConfigAsync( legacy );

		AppSettingsBackend backend = CreateBackend();
		await backend.PreloadAsync();

		Assert.Null( backend.GlobalData.Theme.Palette );
		Assert.False( backend.GlobalData.IsLoadedFromFile );
		Assert.True( File.Exists( _legacyPath ) );
	}

	[Theory]
	[InlineData( "System.String:hello:world", "hello:world" )]
	[InlineData( "System.Boolean:true", true )]
	[InlineData( "System.Int32:42", 42 )]
	[InlineData( "System.Int64:9000000000", 9000000000L )]
	[InlineData( "System.Double:3.5", 3.5d )]
	[InlineData( "System.Single:1.25", 1.25f )]
	public void UnwrapLocalSettingValue_DecodesTypedWinRtPayloads( string raw, object expected )
		=> Assert.Equal( expected, AppSettingsBackend.UnwrapLocalSettingValue( raw ) );

	/// <summary>Dedicated single-threaded dispatcher simulating a UI owner thread.</summary>
	private sealed class UiThreadHost : IDisposable
	{
		private readonly CancellationTokenSource _cts = new();
		private readonly BlockingCollection<Action> _queue = new();
		private readonly Thread _thread;
		private int _threadId = -1;

		public UiThreadHost()
		{
			using ManualResetEventSlim started = new();
			_thread = new Thread( () =>
			{
				_threadId = Environment.CurrentManagedThreadId;
				started.Set();
				try
				{
					foreach( Action work in _queue.GetConsumingEnumerable( _cts.Token ) )
						work();
				}
				catch( OperationCanceledException ) { }
			} ) { IsBackground = true };
			_thread.Start();
			started.Wait();
		}

		public bool HasAccess() => Environment.CurrentManagedThreadId == _threadId;

		public Task RunAsync( Action action, CancellationToken ct )
		{
			if( HasAccess() )
			{
				action();
				return Task.CompletedTask;
			}
			TaskCompletionSource tcs = new( TaskCreationOptions.RunContinuationsAsynchronously );
			_queue.Add( () =>
			{
				if( ct.IsCancellationRequested )
				{
					tcs.TrySetCanceled( ct );
					return;
				}
				try
				{
					action();
					tcs.TrySetResult();
				}
				catch( Exception ex )
				{
					tcs.TrySetException( ex );
				}
			} );
			return tcs.Task;
		}

		public void Dispose()
		{
			_cts.Cancel();
			_queue.CompleteAdding();
			_thread.Join( TimeSpan.FromSeconds( 2 ) );
			_cts.Dispose();
		}
	}
}
