using System.Collections.Concurrent;

using HackPDM.Storage;

namespace HackPDM.Tests.Client;

public sealed class M3_1AppSettingsStoreTests : IDisposable
{
	private readonly TempDir _temp = new( "m31-settings" );
	private string SettingsPath => _temp.Combine( "settings.json" );
	private string LegacyPath => _temp.Combine( "AppConfig.json" );
	public void Dispose() => _temp.Dispose();

	private static Task RunInlineAsync( Action action, CancellationToken ct )
	{
		ct.ThrowIfCancellationRequested();
		action();
		return Task.CompletedTask;
	}

	private AppSettingsBackend CreateBackend(
		bool isConfigOverridden = true, Action<JsonFileSettingsProvider>? importPackagedSettings = null,
		Func<bool>? hasUiThreadAccess = null,
		Func<Action, CancellationToken, Task>? runOnUiThreadAsync = null, int debounceMs = 15 )
		=> new( SettingsPath, LegacyPath, () => isConfigOverridden, hasUiThreadAccess ?? ( static () => true ),
			runOnUiThreadAsync ?? RunInlineAsync, importPackagedSettings, debounceMs: debounceMs );

	private async Task<AppSettingsBackend> PreloadNewBackendAsync()
	{
		AppSettingsBackend backend = CreateBackend();
		await backend.PreloadAsync();
		return backend;
	}

	private Task WriteLegacyConfigAsync( PaletteName? palette = null, double? foldersWidth = null )
	{
		AppUiConfig config = new();
		if( palette is PaletteName p )
			config.Theme.Palette = p;
		if( foldersWidth is double w )
			config.WorkspaceLayout.FoldersPaneWidth = w;
		return File.WriteAllTextAsync( LegacyPath, JsonSerializer.Serialize( config, AppUiConfig.JsonOptions ) );
	}

	private sealed class GatedBackend : IDisposable
	{
		private readonly string _key;
		public RpcGate Gate { get; } = new();
		public AppSettingsBackend Backend { get; }

		public GatedBackend( M3_1AppSettingsStoreTests owner, string key )
		{
			_key = key;
			Backend = owner.CreateBackend( isConfigOverridden: false, importPackagedSettings: p =>
			{
				Gate.Enter( waitSeconds: 5 );
				p.Set( key, "ok" );
			} );
		}

		public void AssertLoaded( JsonFileSettingsProvider first, JsonFileSettingsProvider second )
		{
			Assert.True( Gate.ReleasedCleanly );
			Assert.Equal( 1, Gate.Entries );
			Assert.Same( first, second );
			Assert.True( Backend.IsPreloaded );
			Assert.True( Backend.IsUiConfigLoaded );
			Assert.Equal( "ok", second.Get<string>( _key ) );
		}

		public void Dispose() => Gate.Dispose();
	}

	[Fact]
	public async Task PreloadAsync_LoadsSettingsAndUiConfig_AndIsIdempotent()
	{
		AppUiConfig seed = new();
		(seed.Theme.Palette, seed.Theme.Form) = (PaletteName.NavyBlue, FormName.Fancy);
		await File.WriteAllTextAsync( SettingsPath, JsonSerializer.Serialize( new Dictionary<string, JsonElement>
		{
			[ AppSettingsBackend.UiConfigKey ] = JsonSerializer.SerializeToElement( seed, AppUiConfig.JsonOptions ),
		} ) );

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
		AppSettingsBackend backend = CreateBackend( isConfigOverridden: false, importPackagedSettings: provider =>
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
		using GatedBackend gated = new( this, "NonBlockingKey" );
		gated.Backend.StartPreload();
		gated.Gate.WaitStarted();

		Assert.True( gated.Backend.PreloadAsync( TestKit.Canceled ).IsCanceled );
		Task<JsonFileSettingsProvider> ensuredTask = gated.Backend.EnsureLoadedAsync();
		Task<JsonFileSettingsProvider> secondPreloadTask = gated.Backend.PreloadAsync();
		Assert.False( ensuredTask.IsCompleted );
		Assert.False( secondPreloadTask.IsCompleted );
		Assert.False( gated.Backend.IsPreloaded );
		Assert.Same( ensuredTask, secondPreloadTask );

		gated.Gate.Release();
		JsonFileSettingsProvider[] results = await Task.WhenAll( ensuredTask, secondPreloadTask );
		gated.AssertLoaded( results[ 0 ], results[ 1 ] );
	}

	[Fact]
	public async Task EnsureLoadedAsync_ReturnsImmediatelyWhileGetOrOpenIsInOpenCore()
	{
		using GatedBackend gated = new( this, "OpenKey" );
		Task<JsonFileSettingsProvider> openTask = Task.Run( () => gated.Backend.GetOrOpen() );
		gated.Gate.WaitStarted();

		Task<JsonFileSettingsProvider> ensuredTask = gated.Backend.EnsureLoadedAsync();
		Assert.False( ensuredTask.IsCompleted );

		gated.Gate.Release();
		gated.AssertLoaded( await openTask, await ensuredTask );
	}

	[Fact]
	public async Task FlushUiConfigAsync_AndQueueSave_PreserveNewestSnapshot_AndSerializeOnOwnerThread()
	{
		using UiThreadHost ui = new();
		AppSettingsBackend backend = CreateBackend(
			hasUiThreadAccess: ui.HasAccess, runOnUiThreadAsync: ui.RunAsync, debounceMs: 25 );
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

		await Task.WhenAll(
			uiMutator,
			Task.Run( () => backend.FlushUiConfigAsync( config ) ),
			Task.Run( () => backend.SaveUiConfigAsync( config ) ) );
		await backend.FlushUiConfigAsync( config );

		AppSettingsBackend verify = await PreloadNewBackendAsync();
		Assert.Equal( PaletteName.Light, verify.GlobalData.Theme.Palette );
		Assert.True( verify.GlobalData.ColumnsSettings.Columns.ContainsKey( "Col29" ) );
	}

	[Fact]
	public async Task OpenAndSave_ProtectsUnreadableSettingsFile_WhenNoBackupExists()
	{
		if( OperatingSystem.IsWindows() || string.Equals( Environment.UserName, "root", StringComparison.Ordinal ) )
			return;

		const string originalContent = "{\"OdooServer\":\"keep-me\"}";
		await File.WriteAllTextAsync( SettingsPath, originalContent );
		await WriteLegacyConfigAsync();
		File.SetUnixFileMode( SettingsPath, UnixFileMode.None );

		AppSettingsBackend backend = CreateBackend();
		JsonFileSettingsProvider settings = backend.GetOrOpen();
		Assert.NotEmpty( settings.Errors );
		Assert.True( backend.IsUnreadableFileProtected );
		Assert.True( File.Exists( LegacyPath ) );

		backend.GlobalData.Theme.Palette = PaletteName.NavyBlue;
		await backend.FlushUiConfigAsync( backend.GlobalData );

		File.SetUnixFileMode( SettingsPath, UnixFileMode.UserRead | UnixFileMode.UserWrite );
		Assert.Equal( originalContent, await File.ReadAllTextAsync( SettingsPath ) );
	}

	[Fact]
	public async Task LoadUiConfig_CorruptSection_CreatesOneTimeBackup_AndRecoversValidSections()
	{
		const string json = """
			{"UiConfig":{"Theme":{"Mode":"Light","Palette":"Light","Form":"Modern","ShowTreeBranchLines":false},
			 "Accessibility":{"HighContrastText":true,"TextSize":"Large"},
			 "WorkspaceLayout":{"SearchDrawerWidth":512,"SearchMinimalMode":true},
			 "ColumnSettings":{"RowHeight":"not-a-number"}}}
			""";
		await File.WriteAllTextAsync( SettingsPath, json );

		AppSettingsBackend backend = await PreloadNewBackendAsync();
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
		await WriteLegacyConfigAsync( PaletteName.NavyBlue, foldersWidth: 333 );

		AppSettingsBackend backend = await PreloadNewBackendAsync();
		Assert.Equal( PaletteName.NavyBlue, backend.GlobalData.Theme.Palette );
		Assert.Equal( 333, backend.GlobalData.WorkspaceLayout.FoldersPaneWidth );
		Assert.False( File.Exists( LegacyPath ) );
		Assert.True( File.Exists( LegacyPath + ".migrated" ) );
	}

	[Fact]
	public async Task Open_DoesNotMigrateLegacyAppConfig_WhenSettingsJsonAlreadyExists()
	{
		await File.WriteAllTextAsync( SettingsPath, "{\"OdooServer\":\"https://example.invalid\"}" );
		await WriteLegacyConfigAsync( PaletteName.NavyBlue );

		AppSettingsBackend backend = await PreloadNewBackendAsync();
		Assert.Null( backend.GlobalData.Theme.Palette );
		Assert.False( backend.GlobalData.IsLoadedFromFile );
		Assert.True( File.Exists( LegacyPath ) );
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
				foreach( Action work in _queue.GetConsumingEnumerable() )
					work();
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
			TaskCompletionSource tcs = TestKit.Tcs();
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
			_queue.CompleteAdding();
			_thread.Join( TimeSpan.FromSeconds( 2 ) );
			_queue.Dispose();
		}
	}
}
