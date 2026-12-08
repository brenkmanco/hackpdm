namespace HackPDM.Tests.Compatibility;

public sealed class UnixFactAttribute : FactAttribute
{
	public UnixFactAttribute()
	{
		if( OperatingSystem.IsWindows() )
			Skip = "Unix file permissions apply only on non-Windows platforms.";
	}
}

public sealed class SecretServiceFactAttribute : FactAttribute
{
	public SecretServiceFactAttribute()
	{
		if( !OperatingSystem.IsLinux() || Environment.GetEnvironmentVariable( "HACKPDM_TEST_KEYRING" ) != "1" )
			Skip = "Set HACKPDM_TEST_KEYRING=1 on Linux with a running Secret Service.";
	}
}

/// <summary>
/// Credential store routing: system keychain when available, fallback file otherwise, and
/// migrating fallback entries into the keychain.
/// </summary>
[Collection( SharedStateCollection.Name )]
public sealed class CredentialStoreTests : IDisposable
{
	private readonly ICredentialStore? _previous = CrossPlatformCredentialManager.PlatformStore;
	private readonly TempDir _temp = new( "cred-store" );
	private string CredFile => _temp.Combine( "cred.dat" );

	public void Dispose()
	{
		CrossPlatformCredentialManager.PlatformStore = _previous;
		_temp.Dispose();
	}

	private void WriteCred( string target, string user, string pass )
		=> CrossPlatformCredentialManager.WriteCredential( target, user, pass, forceFallback: false, customFilePath: CredFile );
	private (string? UserName, string? Password)? ReadCred( string target )
		=> CrossPlatformCredentialManager.ReadCredential( target, false, CredFile );
	private void WriteFb( string target, string user, string pass )
		=> CrossPlatformCredentialManager.WriteFallback( target, user, pass, CredFile );
	private (string? UserName, string? Password)? ReadFb( string target )
		=> CrossPlatformCredentialManager.ReadFallback( target, CredFile );

	private sealed class FakeKeychain( bool reachable = true ) : ICredentialStore
	{
		public Dictionary<string, StoredCredential> Items { get; } = [];
		public string Name => "fake keychain";
		public StoredCredential? Read( string target ) => reachable && Items.TryGetValue( target, out var c ) ? c : null;
		public bool Write( string target, string userName, string password )
		{
			if( reachable )
				Items[ target ] = new( userName, password );
			return reachable;
		}
		public bool Delete( string target ) => reachable && Items.Remove( target );
	}

	[Fact]
	public void Login_GoesToTheKeychain_NotTheFile()
	{
		FakeKeychain keychain = new();
		CrossPlatformCredentialManager.PlatformStore = keychain;
		WriteCred( "HackPDM-OdooUser", "engineer", "s3cret" );

		Assert.Equal( new StoredCredential( "engineer", "s3cret" ), keychain.Items[ "HackPDM-OdooUser" ] );
		Assert.False( File.Exists( CredFile ) );
		Assert.Equal( ( "engineer", "s3cret" ), ReadCred( "HackPDM-OdooUser" ) );
	}

	[Fact]
	public void LoginInTheOldFile_IsMovedIntoTheKeychain()
	{
		WriteFb( "HackPDM-OdooUser", "engineer", "old-pass" );
		WriteFb( "other-target", "someone", "x" );
		FakeKeychain keychain = new();
		CrossPlatformCredentialManager.PlatformStore = keychain;

		Assert.Equal( ( "engineer", "old-pass" ), ReadCred( "HackPDM-OdooUser" ) );
		Assert.Equal( new StoredCredential( "engineer", "old-pass" ), keychain.Items[ "HackPDM-OdooUser" ] );
		Assert.Null( ReadFb( "HackPDM-OdooUser" ) );
		Assert.NotNull( ReadFb( "other-target" ) );
	}

	[Fact]
	public void UnreachableKeychain_FallsBackToTheFile()
	{
		CrossPlatformCredentialManager.PlatformStore = new FakeKeychain( reachable: false );
		WriteCred( "HackPDM-OdooUser", "engineer", "s3cret" );
		Assert.Equal( ( "engineer", "s3cret" ), ReadFb( "HackPDM-OdooUser" ) );
		Assert.Equal( ( "engineer", "s3cret" ), ReadCred( "HackPDM-OdooUser" ) );
	}

	[UnixFact]
	public void FallbackFile_IsReadableByTheUserOnly()
	{
		if( OperatingSystem.IsWindows() )
			return;
		WriteFb( "t", "u", "p" );
		Assert.Equal( UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode( CredFile ) );
	}

	[Fact]
	public void NoKeychain_UsesTheFile()
	{
		CrossPlatformCredentialManager.PlatformStore = null;
		WriteCred( "t", "u", "p" );
		Assert.Equal( ( "u", "p" ), ReadCred( "t" ) );
		Assert.Equal( "fallback file", CrossPlatformCredentialManager.StoreName );
	}

	[SecretServiceFact]
	public void SecretService_RoundTrip_WhenAskedFor()
	{
		if( !OperatingSystem.IsLinux() )
			return;
		SecretServiceStore store = new();
		string target = $"hackpdm-test-{Guid.NewGuid():N}";
		try
		{
			Assert.True( store.Write( target, "engineer", "pässwörd \"quoted\"" ) );
			Assert.Equal( new StoredCredential( "engineer", "pässwörd \"quoted\"" ), store.Read( target ) );
			Assert.True( store.Write( target, "engineer", "changed" ) );
			Assert.Equal( "changed", store.Read( target )?.Password );
		}
		finally
		{
			Assert.True( store.Delete( target ) );
		}
		Assert.Null( store.Read( target ) );
	}

#pragma warning disable CA1416
	[Fact]
	public void CredentialStores_GuardNullAndEmptyInputsWithoutThrowing()
	{
		ICredentialStore[] stores = [ new MacKeychainStore(), new SecretServiceStore(), new WindowsCredentialStore() ];
		foreach( ICredentialStore store in stores )
		{
			Assert.All( new[] { null!, "" }, bad => Assert.Null( store.Read( bad ) ) );
			Assert.All( new[] { ( null!, "u", "p" ), ( "", "u", "p" ), ( "t", null!, "p" ), ( "t", "u", null! ) },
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
		=> Assert.Equal( expectedUnavailable, SecretServiceStore.IsServiceUnavailableError( message ) );
#pragma warning restore CA1416

	[Fact]
	public void CredentialSecret_EncodesAndDecodesWithoutReflection()
	{
		string encoded = CredentialSecret.Encode( "alice", "p@ss\"1" );
		Assert.Equal( new StoredCredential( "alice", "p@ss\"1" ), CredentialSecret.Decode( encoded ) );
		foreach( string? bad in new[] { null, "", "null", "{bad json" } )
			Assert.Null( CredentialSecret.Decode( bad ) );
	}

	[Fact]
	public async Task FallbackStore_ConcurrentWritesAndReads_AreSerializedAndAtomic()
	{
		await Task.WhenAll( Enumerable.Range( 0, 12 ).Select( i => Task.Run( () =>
		{
			WriteFb( $"worker-{i}", $"user-{i}", $"pass-{i}" );
			Assert.Equal( ( $"user-{i}", $"pass-{i}" ), ReadFb( $"worker-{i}" ) );
		} ) ) );
		for( int i = 0; i < 12; i++ )
			Assert.Equal( ( $"user-{i}", $"pass-{i}" ), ReadFb( $"worker-{i}" ) );
		Assert.Empty( Directory.GetFiles( _temp.Path, "cred.dat.*.tmp" ) );
	}
}
