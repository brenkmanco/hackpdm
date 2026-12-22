namespace HackPDM.Tests.Compatibility;

public sealed class UnixFactAttribute : FactAttribute
{
	public UnixFactAttribute()
	{
		if( OperatingSystem.IsWindows() ) {
			this.Skip = "Unix file permissions apply only on non-Windows platforms.";
		}
	}
}

public sealed class SecretServiceFactAttribute : FactAttribute
{
	public SecretServiceFactAttribute()
	{
		if( !OperatingSystem.IsLinux() || Environment.GetEnvironmentVariable( "HACKPDM_TEST_KEYRING" ) != "1" ) {
			this.Skip = "Set HACKPDM_TEST_KEYRING=1 on Linux with a running Secret Service.";
		}
	}
}

/// <summary>
/// Credential store routing: system keychain when available, fail-closed in-memory session store otherwise,
/// degraded status/warning reporting, and migrating session entries into the keychain once reachable.
/// </summary>
[Collection( SharedStateCollection.Name )]
public sealed class CredentialStoreTests : IDisposable
{
	private readonly ICredentialStore? _previous = CrossPlatformCredentialManager.PlatformStore;
	private readonly TempDir _temp = new( "cred-store" );

	public CredentialStoreTests()
	{
		CrossPlatformCredentialManager.ClearSessionStore();
	}

	public void Dispose()
	{
		CrossPlatformCredentialManager.ClearSessionStore();
		CrossPlatformCredentialManager.PlatformStore = this._previous;
		this._temp.Dispose();
	}

	private static void WriteCred( string target, string user, string pass )
	{
		CrossPlatformCredentialManager.WriteCredential( target, user, pass );
	}

	private static (string? UserName, string? Password)? ReadCred( string target )
	{
		return CrossPlatformCredentialManager.ReadCredential( target );
	}

	private static void WriteSess( string target, string user, string pass )
	{
		CrossPlatformCredentialManager.WriteSession( target, user, pass );
	}

	private static (string? UserName, string? Password)? ReadSess( string target )
	{
		return CrossPlatformCredentialManager.ReadSession( target );
	}

	private sealed class FakeKeychain( bool reachable = true ) : ICredentialStore
	{
		public bool Reachable { get; set; } = reachable;
		public bool CanWrite { get; set; } = true;
		public Dictionary<string, StoredCredential> Items { get; } = [];
		public string Name => "fake keychain";

		public StoredCredential? Read( string target )
		{
			return this.Reachable && this.Items.TryGetValue( target, out StoredCredential? c ) ? c : null;
		}

		public bool Write( string target, string userName, string password )
		{
			if( this.Reachable && this.CanWrite ) {
				this.Items[ target ] = new( userName, password );
				return true;
			}
			return false;
		}

		public bool Delete( string target )
		{
			return this.Reachable && this.Items.Remove( target );
		}
	}

	[Fact]
	public void Login_GoesToTheKeychain_AndIsNotDegraded()
	{
		FakeKeychain keychain = new();
		CrossPlatformCredentialManager.PlatformStore = keychain;
		WriteCred( "HackPDM-OdooUser", "engineer", "s3cret" );

		Assert.Equal( new StoredCredential( "engineer", "s3cret" ), keychain.Items[ "HackPDM-OdooUser" ] );
		Assert.Null( ReadSess( "HackPDM-OdooUser" ) );
		Assert.False( CrossPlatformCredentialManager.IsDegraded );
		Assert.Null( CrossPlatformCredentialManager.DegradedWarning );
		Assert.Equal( ("engineer", "s3cret"), ReadCred( "HackPDM-OdooUser" ) );
	}

	[Fact]
	public void LoginInSessionStore_IsMovedIntoTheKeychainOnceAvailable()
	{
		WriteSess( "HackPDM-OdooUser", "engineer", "old-pass" );
		WriteSess( "other-target", "someone", "x" );
		FakeKeychain keychain = new();
		CrossPlatformCredentialManager.PlatformStore = keychain;

		Assert.True( CrossPlatformCredentialManager.IsDegraded );
		Assert.Equal( ("engineer", "old-pass"), ReadCred( "HackPDM-OdooUser" ) );
		Assert.Equal( new StoredCredential( "engineer", "old-pass" ), keychain.Items[ "HackPDM-OdooUser" ] );
		Assert.Null( ReadSess( "HackPDM-OdooUser" ) );
		Assert.NotNull( ReadSess( "other-target" ) );
		Assert.True( CrossPlatformCredentialManager.IsDegraded );

		Assert.Equal( ("someone", "x"), ReadCred( "other-target" ) );
		Assert.Null( ReadSess( "other-target" ) );
		Assert.False( CrossPlatformCredentialManager.IsDegraded );
		Assert.Null( CrossPlatformCredentialManager.DegradedWarning );
	}

	[Fact]
	public void UnreachableKeychain_FailsClosedToSessionMemory_WithoutWritingToDisk()
	{
		using IDisposable configScope = TestKit.WithEnvVar( AppDataPaths.ConfigDirVariable, this._temp.Path );
		CrossPlatformCredentialManager.PlatformStore = new FakeKeychain( reachable: false );

		WriteCred( "HackPDM-OdooUser", "engineer", "s3cret" );

		Assert.True( CrossPlatformCredentialManager.IsDegraded );
		Assert.NotNull( CrossPlatformCredentialManager.DegradedWarning );
		Assert.Contains( "fake keychain", CrossPlatformCredentialManager.DegradedWarning );
		Assert.Contains( "session only", CrossPlatformCredentialManager.DegradedWarning, StringComparison.OrdinalIgnoreCase );
		Assert.Equal( ("engineer", "s3cret"), ReadSess( "HackPDM-OdooUser" ) );
		Assert.Equal( ("engineer", "s3cret"), ReadCred( "HackPDM-OdooUser" ) );
		Assert.Empty( Directory.GetFiles( this._temp.Path ) );
	}

	[Fact]
	public void UnreachableKeychain_RecoversAndClearsDegraded_WhenWriteSucceeds()
	{
		FakeKeychain keychain = new( reachable: false );
		CrossPlatformCredentialManager.PlatformStore = keychain;

		WriteCred( "HackPDM-OdooUser", "engineer", "temp-pass" );
		Assert.True( CrossPlatformCredentialManager.IsDegraded );

		keychain.Reachable = true;
		WriteCred( "HackPDM-OdooUser", "engineer", "persisted-pass" );

		Assert.False( CrossPlatformCredentialManager.IsDegraded );
		Assert.Null( CrossPlatformCredentialManager.DegradedWarning );
		Assert.Null( ReadSess( "HackPDM-OdooUser" ) );
		Assert.Equal( new StoredCredential( "engineer", "persisted-pass" ), keychain.Items[ "HackPDM-OdooUser" ] );
	}

	[Fact]
	public void NoKeychain_UsesSessionMemory_AndReportsDegraded()
	{
		using IDisposable configScope = TestKit.WithEnvVar( AppDataPaths.ConfigDirVariable, this._temp.Path );
		CrossPlatformCredentialManager.PlatformStore = null;

		WriteCred( "t", "u", "p" );

		Assert.Equal( ("u", "p"), ReadCred( "t" ) );
		Assert.Equal( "in-memory (session only)", CrossPlatformCredentialManager.StoreName );
		Assert.True( CrossPlatformCredentialManager.IsDegraded );
		Assert.NotNull( CrossPlatformCredentialManager.DegradedWarning );
		Assert.Empty( Directory.GetFiles( this._temp.Path ) );

		CrossPlatformCredentialManager.DeleteCredential( "t" );
		Assert.Null( ReadCred( "t" ) );
	}

	[SecretServiceFact]
	public void SecretService_RoundTrip_WhenAskedFor()
	{
		if( !OperatingSystem.IsLinux() ) {
			return;
		}
		SecretServiceStore store = new();
		string target = $"hackpdm-test-{Guid.NewGuid():N}";
		try {
			Assert.True( store.Write( target, "engineer", "pässwörd \"quoted\"" ) );
			Assert.Equal( new StoredCredential( "engineer", "pässwörd \"quoted\"" ), store.Read( target ) );
			Assert.True( store.Write( target, "engineer", "changed" ) );
			Assert.Equal( "changed", store.Read( target )?.Password );
		} finally {
			Assert.True( store.Delete( target ) );
		}
		Assert.Null( store.Read( target ) );
	}

#pragma warning disable CA1416
	[Fact]
	public void CredentialStores_GuardNullAndEmptyInputsWithoutThrowing()
	{
		ICredentialStore[] stores = [ new MacKeychainStore(), new SecretServiceStore(), new WindowsCredentialStore() ];
		foreach( ICredentialStore store in stores ) {
			Assert.All( new[] { null!, "" }, bad => Assert.Null( store.Read( bad ) ) );
			Assert.All( new[] { (null!, "u", "p"), ("", "u", "p"), ("t", null!, "p"), ("t", "u", null!) },
				t => Assert.False( store.Write( t.Item1, t.Item2, t.Item3 ) ) );
			Assert.All( new[] { null!, "" }, bad => Assert.False( store.Delete( bad ) ) );
		}
	}

	[Theory]
	[InlineData( "The name org.freedesktop.secrets was not provided by any .service files", true )]
	[InlineData( "Cannot autolaunch D-Bus without X11 $DISPLAY", true )]
	[InlineData( "Failed to connect to socket /run/user/1000/bus: Connection refused", true )]
	[InlineData( "Operation was cancelled by user", false )]
	[InlineData( "Cannot create an item in a locked collection", false )]
	[InlineData( "Prompt dismissed", false )]
	[InlineData( null, false )]
	public void SecretService_IsServiceUnavailableError_DistinguishesMissingDaemonFromTransientFailure(
		string? message, bool expectedUnavailable )
	{
		Assert.Equal( expectedUnavailable, SecretServiceStore.IsServiceUnavailableError( message ) );
	}
#pragma warning restore CA1416

	[Fact]
	public void CredentialSecret_EncodesAndDecodesWithoutReflection()
	{
		string encoded = CredentialSecret.Encode( "alice", "p@ss\"1" );
		Assert.Equal( new StoredCredential( "alice", "p@ss\"1" ), CredentialSecret.Decode( encoded ) );
		foreach( string? bad in new[] { null, "", "null", "{bad json" } ) {
			Assert.Null( CredentialSecret.Decode( bad ) );
		}
	}

	[Fact]
	public void CreatePlatformStore_HonorsOnlyMemoryOverride_AndRejectsLegacyFileAlias()
	{
		using( TestKit.WithEnvVar( CrossPlatformCredentialManager.StoreVariable, "memory" ) ) {
			Assert.Null( CrossPlatformCredentialManager.CreatePlatformStore() );
		}

		using( TestKit.WithEnvVar( CrossPlatformCredentialManager.StoreVariable, "MEMORY" ) ) {
			Assert.Null( CrossPlatformCredentialManager.CreatePlatformStore() );
		}

		if( OperatingSystem.IsWindowsVersionAtLeast( 5, 1, 2600 )
			|| OperatingSystem.IsMacOS()
			|| OperatingSystem.IsLinux()
			|| OperatingSystem.IsFreeBSD() ) {
			using( TestKit.WithEnvVar( CrossPlatformCredentialManager.StoreVariable, "file" ) ) {
				Assert.NotNull( CrossPlatformCredentialManager.CreatePlatformStore() );
			}
		}
	}

	[Fact]
	public async Task SessionStore_ConcurrentWritesAndReads_AreThreadSafe()
	{
		await Task.WhenAll( Enumerable.Range( 0, 12 ).Select( i => Task.Run( () => {
			WriteSess( $"worker-{i}", $"user-{i}", $"pass-{i}" );
			Assert.Equal( ($"user-{i}", $"pass-{i}"), ReadSess( $"worker-{i}" ) );
		} ) ) );
		for( int i = 0; i < 12; i++ ) {
			Assert.Equal( ($"user-{i}", $"pass-{i}"), ReadSess( $"worker-{i}" ) );
		}
	}

	[Fact]
	public void ReadCredential_PrefersNewerSessionEntryOverStaleKeychain_AndMigratesWhenWritable()
	{
		FakeKeychain keychain = new();
		CrossPlatformCredentialManager.PlatformStore = keychain;
		WriteCred( "HackPDM-OdooUser", "engineer", "stale-pass" );

		// Keychain becomes read-only (write fails while stale read still succeeds).
		keychain.CanWrite = false;
		WriteCred( "HackPDM-OdooUser", "engineer", "newer-pass" );
		Assert.True( CrossPlatformCredentialManager.IsDegraded );
		Assert.Equal( ("engineer", "newer-pass"), ReadCred( "HackPDM-OdooUser" ) );
		Assert.Equal( "stale-pass", keychain.Items[ "HackPDM-OdooUser" ].Password );

		// Once keychain becomes writable again, ReadCredential migrates the newer session entry into it.
		keychain.CanWrite = true;
		Assert.Equal( ("engineer", "newer-pass"), ReadCred( "HackPDM-OdooUser" ) );
		Assert.Equal( new StoredCredential( "engineer", "newer-pass" ), keychain.Items[ "HackPDM-OdooUser" ] );
		Assert.Null( ReadSess( "HackPDM-OdooUser" ) );
		Assert.False( CrossPlatformCredentialManager.IsDegraded );
		Assert.Null( CrossPlatformCredentialManager.DegradedWarning );
	}

	[Fact]
	public void DeleteCredential_ResetsDegradedState_WhenLastSessionEntryIsRemoved()
	{
		FakeKeychain keychain = new( reachable: false );
		CrossPlatformCredentialManager.PlatformStore = keychain;

		WriteCred( "target-a", "u1", "p1" );
		WriteCred( "target-b", "u2", "p2" );
		Assert.True( CrossPlatformCredentialManager.IsDegraded );
		Assert.NotNull( CrossPlatformCredentialManager.DegradedWarning );

		CrossPlatformCredentialManager.DeleteCredential( "target-a" );
		Assert.True( CrossPlatformCredentialManager.IsDegraded );

		CrossPlatformCredentialManager.DeleteCredential( "target-b" );
		Assert.False( CrossPlatformCredentialManager.IsDegraded );
		Assert.Null( CrossPlatformCredentialManager.DegradedWarning );
	}

	[Fact]
	public void ProfileStore_Apply_PreventsCredentialBleedOnDbChangeBlankUserAndTargetTransitions()
	{
		FakeKeychain keychain = new();
		keychain.Items[ PdmConstants.DefaultOdooCredentials ] = new( "default-user", "default-pass" );
		keychain.Items[ "ServerA" ] = new( "alice", "pass-a" );
		keychain.Items[ "ServerB" ] = new( "bob", "pass-b" );
		CrossPlatformCredentialManager.PlatformStore = keychain;

		using Operations.ScopedOdooEnvironment env = new( "https://server-a.example:443" );
		InMemorySettingsProvider settings = new();
		OdooDefaults odoo = OdooDefaults.Instance;
		odoo.Settings = settings;
		odoo.OdooAddress = "server-a.example";
		odoo.OdooPort = "443";
		odoo.OdooUseHttps = true;
		odoo.OdooDb = "dba";
		odoo.OdooCredentialTarget = "ServerA";
		Assert.True( odoo.SaveCredentials() );

		// DB-only change without password clears credentials and suppresses fallback.
		ProfileStore.Apply( new SavedProfileData
		{
			OdooDb = "dbb",
			Username = "",
			Password = "",
		} );
		Assert.Equal( "", odoo.OdooUser );
		Assert.Equal( "", odoo.OdooPass );

		// Switch to ServerB with dedicated target "ServerB" and blank password -> reads ONLY ServerB.
		ProfileStore.Apply( new SavedProfileData
		{
			OdooAddress = "server-b.example",
			OdooPort = "443",
			OdooUseHttps = true,
			OdooDb = "dbb",
			OdooCredentialTarget = "ServerB",
			Username = "",
			Password = "",
		} );
		Assert.Equal( "bob", odoo.OdooUser );
		Assert.Equal( "pass-b", odoo.OdooPass );
		Assert.Equal( "", settings.Get<string>( OdooConnectionSettings.CredentialScopeSettingKey ) );

		// Switch from custom target "ServerB" with OdooCredentialTarget = "" -> must NOT pull DefaultOdooCredentials.
		ProfileStore.Apply( new SavedProfileData
		{
			OdooAddress = "server-c.example",
			OdooPort = "443",
			OdooUseHttps = true,
			OdooDb = "dbc",
			OdooCredentialTarget = "",
			Username = "",
			Password = "",
		} );
		Assert.Equal( "", odoo.OdooUser );
		Assert.Equal( "", odoo.OdooPass );

		// Same endpoint/db with OdooCredentialTarget = "" from custom target must also suppress default fallback.
		odoo.OdooCredentialTarget = "ServerB";
		Assert.Equal( "bob", odoo.OdooUser );
		Assert.Equal( "pass-b", odoo.OdooPass );
		ProfileStore.Apply( new SavedProfileData
		{
			OdooCredentialTarget = "",
			Username = "",
			Password = "",
		} );
		Assert.Equal( "", odoo.OdooUser );
		Assert.Equal( "", odoo.OdooPass );
	}

	[Fact]
	public void OdooConnectionSettings_TargetSetter_And_InMemoryOnlyApply_And_ScopeBackwardCompat()
	{
		FakeKeychain keychain = new();
		keychain.Items[ PdmConstants.DefaultOdooCredentials ] = new( "default-user", "default-pass" );
		keychain.Items[ "CustomTarget" ] = new( "custom-user", "custom-pass" );
		CrossPlatformCredentialManager.PlatformStore = keychain;

		// Setting effective-same default target when _credentialTarget was not yet loaded must NOT wipe cached creds.
		InMemorySettingsProvider settings = new();
		settings.Set( nameof( OdooConnectionSettings.OdooAddress ), "server-a.example" );
		settings.Set( nameof( OdooConnectionSettings.OdooPort ), "443" );
		settings.Set( nameof( OdooConnectionSettings.OdooUseHttps ), true );
		settings.Set( nameof( OdooConnectionSettings.OdooDb ), "dba" );
		OdooConnectionSettings conn = new( settings )
		{
			OdooUser = "alice",
			OdooPass = "in-mem-pass",
		};
		conn.OdooCredentialTarget = PdmConstants.DefaultOdooCredentials;
		Assert.Equal( "alice", conn.OdooUser );
		Assert.Equal( "in-mem-pass", conn.OdooPass );

		// Switching from custom target to "" clears & suppresses default keychain fallback.
		conn.OdooCredentialTarget = "CustomTarget";
		Assert.Equal( "custom-user", conn.OdooUser );
		conn.OdooCredentialTarget = "";
		Assert.Equal( "", conn.OdooUser );
		Assert.Equal( "", conn.OdooPass );

		// Switching from "" to DefaultOdooCredentials is effectively the same target and must keep suppression intact.
		conn.OdooCredentialTarget = PdmConstants.DefaultOdooCredentials;
		Assert.Equal( "", conn.OdooUser );
		Assert.Equal( "", conn.OdooPass );
		conn.ApplyConnectionAndCredentials(
			address: null,
			port: null,
			db: null,
			useHttps: null,
			credentialTarget: PdmConstants.DefaultOdooCredentials,
			hasExplicitDedicatedTarget: true,
			username: "",
			password: "",
			persistBatch: null );
		Assert.Equal( "", conn.OdooUser );
		Assert.Equal( "", conn.OdooPass );

		// Persisted empty OdooCredentialTarget normalizes to DefaultOdooCredentials in SaveCredentials().
		InMemorySettingsProvider emptyTargetSettings = new();
		emptyTargetSettings.Set( nameof( OdooConnectionSettings.OdooAddress ), "empty-target.example" );
		emptyTargetSettings.Set( nameof( OdooConnectionSettings.OdooPort ), "443" );
		emptyTargetSettings.Set( nameof( OdooConnectionSettings.OdooUseHttps ), true );
		emptyTargetSettings.Set( nameof( OdooConnectionSettings.OdooDb ), "emptydb" );
		emptyTargetSettings.Set( nameof( OdooConnectionSettings.OdooCredentialTarget ), "" );
		OdooConnectionSettings emptyTargetConn = new( emptyTargetSettings )
		{
			OdooUser = "saved-default",
			OdooPass = "saved-pass",
		};
		Assert.True( emptyTargetConn.SaveCredentials() );
		Assert.Equal( new StoredCredential( "saved-default", "saved-pass" ), keychain.Items[ PdmConstants.DefaultOdooCredentials ] );
		Assert.Equal( "https://empty-target.example:443|emptydb", emptyTargetSettings.Get<string>( OdooConnectionSettings.CredentialScopeSettingKey ) );
		keychain.Items[ PdmConstants.DefaultOdooCredentials ] = new( "default-user", "default-pass" );

		// Switching to a distinct non-empty target resets suppression and loads that target.
		conn.OdooCredentialTarget = "CustomTarget";
		Assert.Equal( "custom-user", conn.OdooUser );
		Assert.Equal( "custom-pass", conn.OdooPass );

		// persistBatch: null updates in memory only without modifying settings.
		conn.ApplyConnectionAndCredentials(
			address: "temp.example",
			port: "8069",
			db: "tempdb",
			useHttps: false,
			credentialTarget: null,
			hasExplicitDedicatedTarget: false,
			username: "temp-user",
			password: "",
			persistBatch: null );
		Assert.Equal( "temp.example", conn.OdooAddress );
		Assert.Equal( "temp-user", conn.OdooUser );
		Assert.Equal( "", conn.OdooPass );
		Assert.Equal( "server-a.example", settings.Get<string>( nameof( OdooConnectionSettings.OdooAddress ) ) );
		Assert.Equal( "dba", settings.Get<string>( nameof( OdooConnectionSettings.OdooDb ) ) );

		// Legacy settings.json without OdooCredentialScope remains backward compatible.
		InMemorySettingsProvider legacySettings = new();
		legacySettings.Set( nameof( OdooConnectionSettings.OdooAddress ), "legacy.example" );
		legacySettings.Set( nameof( OdooConnectionSettings.OdooPort ), "443" );
		legacySettings.Set( nameof( OdooConnectionSettings.OdooUseHttps ), true );
		legacySettings.Set( nameof( OdooConnectionSettings.OdooDb ), "legacydb" );
		OdooConnectionSettings legacy = new( legacySettings );
		Assert.Equal( "default-user", legacy.OdooUser );
		Assert.Equal( "default-pass", legacy.OdooPass );

		// Matching recorded scope (case/trailing-slash insensitive URL, exact DB) loads keychain; mismatch blocks.
		legacySettings.Set( OdooConnectionSettings.CredentialScopeSettingKey, "HTTPS://LEGACY.EXAMPLE:443/|legacydb" );
		OdooConnectionSettings matched = new( legacySettings );
		Assert.Equal( "default-user", matched.OdooUser );
		Assert.Equal( "default-pass", matched.OdooPass );

		legacySettings.Set( OdooConnectionSettings.CredentialScopeSettingKey, "https://other.example:443|legacydb" );
		OdooConnectionSettings mismatched = new( legacySettings );
		Assert.Equal( "", mismatched.OdooUser );
		Assert.Equal( "", mismatched.OdooPass );
	}
}