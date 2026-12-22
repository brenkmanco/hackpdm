namespace HackPDM.Tests.Core;

/// <summary>The settings file that replaced the packaged app's LocalSettings.</summary>
public sealed class JsonFileSettingsProviderTests : IDisposable
{
	private readonly TempDir _dir = new( "settings", create: false );
	private string FilePath => this._dir.Combine( "config", "settings.json" );
	private JsonFileSettingsProvider Open() => new( this.FilePath );
	public void Dispose() => this._dir.Dispose();

	[Fact]
	public void Values_AreKeptAcrossRuns_WithTheirTypes()
	{
		JsonFileSettingsProvider first = Open();
		Assert.False( first.Existed );
		first.Set( "OdooAddress", "10.0.0.68" );
		first.Set( "OdooPort", "8069" );
		first.Set( "AreaFactor", 0.0254m );
		first.Set( "Retries", 3 );
		first.Set( "Enabled", true );

		JsonFileSettingsProvider second = Open();
		Assert.True( second.Existed );
		Assert.Equal( "10.0.0.68", second.Get<string>( "OdooAddress" ) );
		Assert.Equal( "8069", second.Get<string>( "OdooPort" ) );
		Assert.Equal( 0.0254m, second.Get<decimal>( "AreaFactor" ) );
		Assert.Equal( 3, second.Get<int>( "Retries" ) );
		Assert.True( second.Get<bool>( "Enabled" ) );
	}

	[Fact]
	public void MissingOrMismatchedValues_GiveTheDefault()
	{
		JsonFileSettingsProvider settings = Open();
		settings.Set( "OdooPort", "not a number" );
		Assert.Equal( "fallback", settings.Get( "Nothing", "fallback" ) );
		Assert.Equal( 8069, settings.Get( "OdooPort", 8069 ) );
		Assert.Null( settings.Get<string>( "Nothing" ) );
	}

	[Fact]
	public void SettingNull_RemovesTheKey()
	{
		JsonFileSettingsProvider settings = Open();
		settings.Set( "SwLicenseKey", "abc" );
		settings.Set<string?>( "SwLicenseKey", null );
		Assert.False( settings.Contains( "SwLicenseKey" ) );
		Assert.False( Open().Contains( "SwLicenseKey" ) );
	}

	[Fact]
	public void ImportMissing_BringsOldValuesOver_WithoutReplacingNewOnes()
	{
		JsonFileSettingsProvider settings = Open();
		settings.Set( "OdooDb", "new-db" );
		int imported = settings.ImportMissing(
			[ new( "OdooDb", "old-db" ), new( "OdooAddress", "old-host" ), new( "Empty", null ) ] );
		Assert.Equal( 1, imported );
		Assert.Equal( "new-db", settings.Get<string>( "OdooDb" ) );
		Assert.Equal( "old-host", Open().Get<string>( "OdooAddress" ) );
	}

	[Theory]
	[InlineData( "{ not json", true )]
	[InlineData( "null", false )]
	[InlineData( "[1, 2, 3]", false )]
	public void UnreadableOrNonObjectJson_RecordsErrorAndBacksUpFile( string content, bool verifyWriteRecovery )
	{
		_dir.WriteText( "config/settings.json", content );
		JsonFileSettingsProvider settings = Open();
		Assert.Null( settings.Get<string>( "OdooAddress" ) );
		Assert.Single( settings.Errors );
		Assert.Single( Directory.GetFiles( Path.GetDirectoryName( FilePath )!, "settings.json.unreadable-*" ) );
		if( verifyWriteRecovery ) {
			settings.Set( "OdooAddress", "host" );
			Assert.Equal( "host", this.Open().Get<string>( "OdooAddress" ) );
		}
	}

	[Fact]
	public void SavedFile_IsPlainJson_ForPeopleToRead()
	{
		Open().Set( "OdooDb", "odoopdm" );
		Assert.Contains( "\"OdooDb\": \"odoopdm\"", File.ReadAllText( FilePath ) );
		Assert.Empty( Directory.GetFiles( Path.GetDirectoryName( FilePath )!, "*.tmp" ) );
	}

	[Fact]
	public void ZeroReflectionPaths_SupportFloatJsonElementAndAllPrimitives()
	{
		JsonFileSettingsProvider settings = Open();
		settings.Set( "Scale", 1.25f );
		settings.Set( "Big", 9876543210L );
		settings.Set( "Ratio", 2.5d );
		using JsonDocument doc = JsonDocument.Parse( "{\"A\":42,\"B\":\"ok\"}" );
		settings.Set( "Obj", doc.RootElement );

		int added = settings.ImportMissing(
		[
			new( "ImportedFloat", 3.5f ), new( "ImportedBool", true ), new( "ImportedInt", 7 ),
			new( "ImportedLong", 1234567890123L ), new( "ImportedDouble", 6.25d ),
			new( "ImportedDecimal", 0.125m ), new( "ImportedStrings", new[] { "x", "y" } ),
		] );
		Assert.Equal( 7, added );

		JsonFileSettingsProvider reloaded = Open();
		Assert.Equal( 1.25f, reloaded.Get<float>( "Scale" ) );
		Assert.Equal( 9876543210L, reloaded.Get<long>( "Big" ) );
		Assert.Equal( 2.5d, reloaded.Get<double>( "Ratio" ) );
		Assert.Equal( 3.5f, reloaded.Get<float>( "ImportedFloat" ) );
		Assert.True( reloaded.Get<bool>( "ImportedBool" ) );
		Assert.Equal( 7, reloaded.Get<int>( "ImportedInt" ) );
		Assert.Equal( 1234567890123L, reloaded.Get<long>( "ImportedLong" ) );
		Assert.Equal( 6.25d, reloaded.Get<double>( "ImportedDouble" ) );
		Assert.Equal( 0.125m, reloaded.Get<decimal>( "ImportedDecimal" ) );

		JsonElement obj = reloaded.Get<JsonElement>( "Obj" );
		Assert.Equal( JsonValueKind.Object, obj.ValueKind );
		Assert.Equal( 42, obj.GetProperty( "A" ).GetInt32() );
		Assert.Equal( "ok", obj.GetProperty( "B" ).GetString() );
	}

	[Fact]
	public void SetMany_BatchesAndPersistsValuesCleanly()
	{
		JsonFileSettingsProvider settings = Open();
		settings.SetMany( [ new( "KeyA", "alpha" ), new( "KeyB", 42 ), new( "KeyC", true ) ] );
		settings.SetMany( [ new( "KeyD", "delta" ), new( "KeyB", null ) ] );
		settings.Set( "KeyE", 99L );

		JsonFileSettingsProvider reloaded = Open();
		Assert.Equal( "alpha", reloaded.Get<string>( "KeyA" ) );
		Assert.Null( reloaded.Get<int?>( "KeyB" ) );
		Assert.True( reloaded.Get<bool>( "KeyC" ) );
		Assert.Equal( "delta", reloaded.Get<string>( "KeyD" ) );
		Assert.Equal( 99L, reloaded.Get<long>( "KeyE" ) );
	}

	[Fact]
	public void UnreadableFile_WhenBackupFails_ProtectsExistingFileFromOverwrite()
	{
		if( OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable( "USER" ) == "root" )
			return;
		const string originalBytes = "{\"OdooAddress\":\"keep-me\"}";
		_dir.WriteText( "config/settings.json", originalBytes );
		string configDir = Path.GetDirectoryName( FilePath )!;
		File.SetUnixFileMode( FilePath, UnixFileMode.None );
		File.SetUnixFileMode( configDir, UnixFileMode.UserRead | UnixFileMode.UserExecute );
		try {
			JsonFileSettingsProvider settings = this.Open();
			Assert.True( settings.IsWriteProtected );
			Assert.NotEmpty( settings.Errors );
			List<string> errorEvents = [];
			settings.ErrorOccurred += errorEvents.Add;
			settings.Set( "OdooAddress", "clobber" );
			Assert.Single( errorEvents );
			Assert.False( settings.TrySet( "OdooAddress", "clobber-try", out string? protectedError ) );
			Assert.NotNull( protectedError );
			Assert.Single( errorEvents );
			_ = Assert.Throws<IOException>( () => settings.SetOrThrow( "OdooAddress", "clobber-throw" ) );
		} finally {
			File.SetUnixFileMode( configDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute );
			File.SetUnixFileMode( FilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite );
		}
		Assert.Equal( originalBytes, File.ReadAllText( FilePath ) );
	}

	[Fact]
	public void ExternalModification_IsPreservedAcrossSubsequentSet()
	{
		JsonFileSettingsProvider first = Open();
		first.Set( "OdooAddress", "host-1" );
		Open().Set( "ExternalKey", "from-second" );
		first.Set( "OdooDb", "db-1" );

		JsonFileSettingsProvider reloaded = Open();
		Assert.Equal( "host-1", reloaded.Get<string>( "OdooAddress" ) );
		Assert.Equal( "from-second", reloaded.Get<string>( "ExternalKey" ) );
		Assert.Equal( "db-1", reloaded.Get<string>( "OdooDb" ) );
	}

	[Fact]
	public async Task ConcurrentMultiInstanceSet_PreservesAllKeysAcrossInstances()
	{
		const int rounds = 30;
		JsonFileSettingsProvider first = this.Open();
		JsonFileSettingsProvider second = this.Open();
		for( int i = 0; i < rounds; i++ ) {
			int round = i;
			using Barrier barrier = new( 2 );
			Task RunWrite( JsonFileSettingsProvider provider, string key ) => Task.Run( () =>
			{
				Assert.True( barrier.SignalAndWait( TimeSpan.FromSeconds( 10 ) ) );
				provider.Set( key, round );
			} );
			await Task.WhenAll( RunWrite( first, $"a_{round}" ), RunWrite( second, $"b_{round}" ) );
		}

		Assert.Empty( first.Errors );
		Assert.Empty( second.Errors );
		using JsonDocument doc = JsonDocument.Parse( File.ReadAllText( FilePath ) );
		Assert.Equal( rounds * 2, doc.RootElement.EnumerateObject().Count() );

		JsonFileSettingsProvider reloaded = this.Open();
		for( int i = 0; i < rounds; i++ ) {
			Assert.Equal( i, reloaded.Get<int?>( $"a_{i}" ) );
			Assert.Equal( i, reloaded.Get<int?>( $"b_{i}" ) );
		}
	}

	[Fact]
	public void TrySet_And_SetOrThrow_SurfaceWriteFailure_AndRecoverWhenWritable()
	{
		Directory.CreateDirectory( this.FilePath );
		try {
			JsonFileSettingsProvider settings = this.Open();
			List<string> errorEvents = [];
			settings.ErrorOccurred += errorEvents.Add;

			Assert.False( settings.TrySet( "Theme", "Dark", out string? error ) );
			Assert.NotNull( error );
			Assert.False( settings.TrySet( "Theme", "Light" ) );
			Exception thrown = Assert.ThrowsAny<Exception>( () => settings.SetOrThrow( "Theme", "Dark" ) );
			Assert.True( thrown is IOException or UnauthorizedAccessException );
			settings.Set( "Theme", "System" );

			Assert.Equal( 4, errorEvents.Count );
			Assert.Equal( 4, settings.Errors.Count );

			Directory.Delete( this.FilePath );
			Assert.True( settings.TrySet( "Theme", "Dark", out string? retryError ) );
			Assert.Null( retryError );
			Assert.Equal( "Dark", this.Open().Get<string>( "Theme" ) );
		} finally {
			if( Directory.Exists( this.FilePath ) ) {
				Directory.Delete( this.FilePath, recursive: true );
			}
		}
	}
}