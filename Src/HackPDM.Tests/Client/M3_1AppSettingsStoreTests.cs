using System.IO;
using System.Text.Json;

using HackPDM.Core.Theming;
using HackPDM.Storage;

namespace HackPDM.Tests.Client;

public sealed class M3_1AppSettingsStoreTests : IDisposable
{
	private readonly string _tempDir;
	private readonly string _settingsPath;
	private readonly string _legacyPath;

	public M3_1AppSettingsStoreTests()
	{
		_tempDir = Path.Combine( Path.GetTempPath(), $"hackpdm-m31-settings-{Guid.NewGuid():N}" );
		Directory.CreateDirectory( _tempDir );
		_settingsPath = Path.Combine( _tempDir, "settings.json" );
		_legacyPath = Path.Combine( _tempDir, "AppConfig.json" );
	}

	public void Dispose()
	{
		try
		{
			if( File.Exists( _settingsPath ) && !OperatingSystem.IsWindows() )
				File.SetUnixFileMode( _settingsPath, UnixFileMode.UserRead | UnixFileMode.UserWrite );
		}
		catch
		{
		}
		try
		{
			if( Directory.Exists( _tempDir ) )
				Directory.Delete( _tempDir, recursive: true );
		}
		catch
		{
		}
	}

	private AppSettingsBackend CreateInlineBackend( int debounceMs = 15 )
		=> new(
			settingsFilePath: _settingsPath,
			legacyAppConfigPath: _legacyPath,
			isConfigOverridden: static () => true,
			hasUiThreadAccess: static () => true,
			runOnUiThreadAsync: static ( action, ct ) =>
			{
				ct.ThrowIfCancellationRequested();
				action();
				return Task.CompletedTask;
			},
			debounceMs: debounceMs );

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

		AppSettingsBackend backend = CreateInlineBackend();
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
		AppSettingsBackend backend = new(
			settingsFilePath: _settingsPath,
			legacyAppConfigPath: _legacyPath,
			isConfigOverridden: static () => false,
			hasUiThreadAccess: static () => true,
			runOnUiThreadAsync: static ( action, ct ) =>
			{
				ct.ThrowIfCancellationRequested();
				action();
				return Task.CompletedTask;
			},
			importPackagedSettings: provider =>
			{
				if( Interlocked.Increment( ref attempts ) == 1 )
					throw new InvalidOperationException( "Transient preload error" );
				provider.Set( "RecoveredKey", "ok" );
			},
			debounceMs: 15 );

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
		using ManualResetEventSlim enteredOpenCore = new( false );
		using ManualResetEventSlim releaseOpenCore = new( false );
		bool releasedCleanly = false;
		int opens = 0;

		AppSettingsBackend backend = new(
			settingsFilePath: _settingsPath,
			legacyAppConfigPath: _legacyPath,
			isConfigOverridden: static () => false,
			hasUiThreadAccess: static () => true,
			runOnUiThreadAsync: static ( action, ct ) =>
			{
				ct.ThrowIfCancellationRequested();
				action();
				return Task.CompletedTask;
			},
			importPackagedSettings: provider =>
			{
				Interlocked.Increment( ref opens );
				enteredOpenCore.Set();
				releasedCleanly = releaseOpenCore.Wait( TimeSpan.FromSeconds( 5 ) );
				provider.Set( "NonBlockingKey", "ok" );
			},
			debounceMs: 15 );

		backend.StartPreload();
		Assert.True( enteredOpenCore.Wait( TimeSpan.FromSeconds( 5 ) ) );

		using CancellationTokenSource preCanceledCts = new();
		preCanceledCts.Cancel();

		Task<JsonFileSettingsProvider> canceledTask = backend.PreloadAsync( preCanceledCts.Token );
		Assert.True( canceledTask.IsCanceled );

		Task<JsonFileSettingsProvider> ensuredTask = backend.EnsureLoadedAsync();
		Task<JsonFileSettingsProvider> secondPreloadTask = backend.PreloadAsync();
		Assert.False( ensuredTask.IsCompleted );
		Assert.False( secondPreloadTask.IsCompleted );
		Assert.False( backend.IsPreloaded );
		Assert.Same( ensuredTask, secondPreloadTask );

		releaseOpenCore.Set();

		JsonFileSettingsProvider[] results = await Task.WhenAll( ensuredTask, secondPreloadTask );
		Assert.True( releasedCleanly );
		Assert.Equal( 1, opens );
		Assert.Same( results[ 0 ], results[ 1 ] );
		Assert.True( backend.IsPreloaded );
		Assert.True( backend.IsUiConfigLoaded );
		Assert.Equal( "ok", results[ 0 ].Get<string>( "NonBlockingKey" ) );
	}

	[Fact]
	public async Task EnsureLoadedAsync_ReturnsImmediatelyWhileGetOrOpenIsInOpenCore()
	{
		using ManualResetEventSlim enteredOpenCore = new( false );
		using ManualResetEventSlim releaseOpenCore = new( false );
		bool releasedCleanly = false;
		int opens = 0;

		AppSettingsBackend backend = new(
			settingsFilePath: _settingsPath,
			legacyAppConfigPath: _legacyPath,
			isConfigOverridden: static () => false,
			hasUiThreadAccess: static () => true,
			runOnUiThreadAsync: static ( action, ct ) =>
			{
				ct.ThrowIfCancellationRequested();
				action();
				return Task.CompletedTask;
			},
			importPackagedSettings: provider =>
			{
				Interlocked.Increment( ref opens );
				enteredOpenCore.Set();
				releasedCleanly = releaseOpenCore.Wait( TimeSpan.FromSeconds( 5 ) );
				provider.Set( "OpenKey", "ok" );
			},
			debounceMs: 15 );

		Task<JsonFileSettingsProvider> openTask = Task.Run( () => backend.GetOrOpen() );
		Assert.True( enteredOpenCore.Wait( TimeSpan.FromSeconds( 5 ) ) );

		Task<JsonFileSettingsProvider> ensuredTask = backend.EnsureLoadedAsync();
		Assert.False( ensuredTask.IsCompleted );

		releaseOpenCore.Set();

		JsonFileSettingsProvider opened = await openTask;
		JsonFileSettingsProvider ensured = await ensuredTask;
		Assert.True( releasedCleanly );
		Assert.Equal( 1, opens );
		Assert.Same( opened, ensured );
		Assert.True( backend.IsPreloaded );
		Assert.True( backend.IsUiConfigLoaded );
		Assert.Equal( "ok", ensured.Get<string>( "OpenKey" ) );
	}

	[Fact]
	public async Task FlushUiConfigAsync_AndQueueSave_PreserveNewestSnapshot_AndSerializeOnOwnerThread()
	{
		// Simulate a dedicated single-threaded UI dispatcher so concurrent UI mutations run strictly on the owner thread
		// while background threads call FlushUiConfigAsync.
		using ManualResetEventSlim uiThreadStarted = new();
		using CancellationTokenSource uiCts = new();
		var uiQueue = new System.Collections.Concurrent.BlockingCollection<Action>();
		int uiThreadId = -1;

		Thread uiThread = new( () =>
		{
			uiThreadId = Environment.CurrentManagedThreadId;
			uiThreadStarted.Set();
			try
			{
				foreach( Action work in uiQueue.GetConsumingEnumerable( uiCts.Token ) )
					work();
			}
			catch( OperationCanceledException )
			{
			}
		} ) { IsBackground = true };
		uiThread.Start();
		uiThreadStarted.Wait();

		Task RunOnUiAsync( Action action, CancellationToken ct )
		{
			if( Environment.CurrentManagedThreadId == uiThreadId )
			{
				action();
				return Task.CompletedTask;
			}
			TaskCompletionSource tcs = new( TaskCreationOptions.RunContinuationsAsynchronously );
			uiQueue.Add( () =>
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

		try
		{
			AppSettingsBackend backend = new(
				settingsFilePath: _settingsPath,
				legacyAppConfigPath: _legacyPath,
				isConfigOverridden: static () => true,
				hasUiThreadAccess: () => Environment.CurrentManagedThreadId == uiThreadId,
				runOnUiThreadAsync: RunOnUiAsync,
				debounceMs: 25 );

			await backend.PreloadAsync();
			AppUiConfig config = backend.GlobalData;

			// Mutate live dictionaries on the UI thread while background callers trigger Save/Queue/Flush concurrently.
			Task uiMutator = RunOnUiAsync( () =>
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

			AppSettingsBackend verify = CreateInlineBackend();
			await verify.PreloadAsync();
			Assert.Equal( PaletteName.Light, verify.GlobalData.Theme.Palette );
			Assert.True( verify.GlobalData.ColumnsSettings.Columns.ContainsKey( "Col29" ) );
		}
		finally
		{
			uiCts.Cancel();
			uiQueue.CompleteAdding();
			uiThread.Join( TimeSpan.FromSeconds( 2 ) );
		}
	}

	[Fact]
	public async Task OpenAndSave_ProtectsUnreadableSettingsFile_WhenNoBackupExists()
	{
		if( OperatingSystem.IsWindows() || string.Equals( Environment.UserName, "root", StringComparison.Ordinal ) )
			return;

		const string originalContent = "{\"OdooServer\":\"keep-me\"}";
		await File.WriteAllTextAsync( _settingsPath, originalContent );
		await File.WriteAllTextAsync( _legacyPath, JsonSerializer.Serialize( new AppUiConfig(), AppUiConfig.JsonOptions ) );
		File.SetUnixFileMode( _settingsPath, UnixFileMode.None );

		AppSettingsBackend backend = CreateInlineBackend();
		JsonFileSettingsProvider settings = backend.GetOrOpen();

		Assert.NotEmpty( settings.Errors );
		Assert.True( backend.IsUnreadableFileProtected );
		Assert.True( File.Exists( _legacyPath ) ); // legacy migration must NOT run when settings.json is unreadable

		backend.GlobalData.Theme.Palette = PaletteName.NavyBlue;
		await backend.FlushUiConfigAsync( backend.GlobalData );

		File.SetUnixFileMode( _settingsPath, UnixFileMode.UserRead | UnixFileMode.UserWrite );
		string afterContent = await File.ReadAllTextAsync( _settingsPath );
		Assert.Equal( originalContent, afterContent );
	}

	[Fact]
	public async Task LoadUiConfig_CorruptSection_CreatesOneTimeBackup_AndRecoversValidSections()
	{
		const string json = """
		{
		  "UiConfig": {
		    "Theme": {
		      "Mode": "Light",
		      "Palette": "Light",
		      "Form": "Modern",
		      "ShowTreeBranchLines": false
		    },
		    "Accessibility": {
		      "HighContrastText": true,
		      "TextSize": "Large"
		    },
		    "WorkspaceLayout": {
		      "SearchDrawerWidth": 512,
		      "SearchMinimalMode": true
		    },
		    "ColumnSettings": {
		      "RowHeight": "not-a-number"
		    }
		  }
		}
		""";
		await File.WriteAllTextAsync( _settingsPath, json );

		AppSettingsBackend backend = CreateInlineBackend();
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
		// Corrupt section fell back cleanly to defaults
		Assert.Equal( 36, loaded.ColumnsSettings.RowHeight );

		// Second load does not create duplicate corrupt backups
		_ = backend.LoadUiConfig();
		string[] backups = Directory.GetFiles( _tempDir, "settings.json.uiconfig-corrupt-*" );
		Assert.Single( backups );
	}

	[Fact]
	public async Task Open_MigratesLegacyAppConfigOnlyOnFirstRun_AndRenamesToMigrated()
	{
		AppUiConfig legacy = new();
		legacy.Theme.Palette = PaletteName.NavyBlue;
		legacy.WorkspaceLayout.FoldersPaneWidth = 333;
		await File.WriteAllTextAsync( _legacyPath, JsonSerializer.Serialize( legacy, AppUiConfig.JsonOptions ) );

		AppSettingsBackend backend = CreateInlineBackend();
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
		await File.WriteAllTextAsync( _legacyPath, JsonSerializer.Serialize( legacy, AppUiConfig.JsonOptions ) );

		AppSettingsBackend backend = CreateInlineBackend();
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
	{
		object? actual = AppSettingsBackend.UnwrapLocalSettingValue( raw );
		Assert.Equal( expected, actual );
	}
}
