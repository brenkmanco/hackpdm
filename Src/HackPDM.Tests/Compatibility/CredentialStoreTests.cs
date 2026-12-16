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
}