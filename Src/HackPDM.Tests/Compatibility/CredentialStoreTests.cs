using HackPDM.Tests.Characterization;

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
	private readonly string _file;

	public CredentialStoreTests() => _file = _temp.Combine( "cred.dat" );

	public void Dispose()
	{
		CrossPlatformCredentialManager.PlatformStore = _previous;
		_temp.Dispose();
	}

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

		CrossPlatformCredentialManager.WriteCredential( "HackPDM-OdooUser", "engineer", "s3cret", forceFallback: false, customFilePath: _file );

		Assert.Equal( new StoredCredential( "engineer", "s3cret" ), keychain.Items[ "HackPDM-OdooUser" ] );
		Assert.False( File.Exists( _file ) );
		Assert.Equal( ( "engineer", "s3cret" ), CrossPlatformCredentialManager.ReadCredential( "HackPDM-OdooUser", false, _file ) );
	}

	[Fact]
	public void LoginInTheOldFile_IsMovedIntoTheKeychain()
	{
		CrossPlatformCredentialManager.WriteFallback( "HackPDM-OdooUser", "engineer", "old-pass", _file );
		CrossPlatformCredentialManager.WriteFallback( "other-target", "someone", "x", _file );
		FakeKeychain keychain = new();
		CrossPlatformCredentialManager.PlatformStore = keychain;

		var read = CrossPlatformCredentialManager.ReadCredential( "HackPDM-OdooUser", false, _file );

		Assert.Equal( ( "engineer", "old-pass" ), read );
		Assert.Equal( new StoredCredential( "engineer", "old-pass" ), keychain.Items[ "HackPDM-OdooUser" ] );
		Assert.Null( CrossPlatformCredentialManager.ReadFallback( "HackPDM-OdooUser", _file ) );
		Assert.NotNull( CrossPlatformCredentialManager.ReadFallback( "other-target", _file ) );
	}

	[Fact]
	public void UnreachableKeychain_FallsBackToTheFile()
	{
		CrossPlatformCredentialManager.PlatformStore = new FakeKeychain( reachable: false );
		CrossPlatformCredentialManager.WriteCredential( "HackPDM-OdooUser", "engineer", "s3cret", false, _file );

		Assert.Equal( ( "engineer", "s3cret" ), CrossPlatformCredentialManager.ReadFallback( "HackPDM-OdooUser", _file ) );
		Assert.Equal( ( "engineer", "s3cret" ), CrossPlatformCredentialManager.ReadCredential( "HackPDM-OdooUser", false, _file ) );
	}

	[UnixFact]
	public void FallbackFile_IsReadableByTheUserOnly()
	{
		if( OperatingSystem.IsWindows() )
			return;
		CrossPlatformCredentialManager.WriteFallback( "t", "u", "p", _file );
		Assert.Equal( UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode( _file ) );
	}

	[Fact]
	public void NoKeychain_UsesTheFile()
	{
		CrossPlatformCredentialManager.PlatformStore = null;
		CrossPlatformCredentialManager.WriteCredential( "t", "u", "p", false, _file );

		Assert.Equal( ( "u", "p" ), CrossPlatformCredentialManager.ReadCredential( "t", false, _file ) );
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
			Assert.Null( store.Read( null! ) );
			Assert.Null( store.Read( "" ) );
			Assert.False( store.Write( null!, "u", "p" ) );
			Assert.False( store.Write( "", "u", "p" ) );
			Assert.False( store.Write( "t", null!, "p" ) );
			Assert.False( store.Write( "t", "u", null! ) );
			Assert.False( store.Delete( null! ) );
			Assert.False( store.Delete( "" ) );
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
	public void SecretService_IsServiceUnavailableError_DistinguishesMissingDaemonFromTransientFailure( string? message, bool expectedUnavailable )
		=> Assert.Equal( expectedUnavailable, SecretServiceStore.IsServiceUnavailableError( message ) );
#pragma warning restore CA1416

	[Fact]
	public void CredentialSecret_EncodesAndDecodesWithoutReflection()
	{
		string encoded = CredentialSecret.Encode( "alice", "p@ss\"1" );
		Assert.Equal( new StoredCredential( "alice", "p@ss\"1" ), CredentialSecret.Decode( encoded ) );
		Assert.Null( CredentialSecret.Decode( null ) );
		Assert.Null( CredentialSecret.Decode( "" ) );
		Assert.Null( CredentialSecret.Decode( "null" ) );
		Assert.Null( CredentialSecret.Decode( "{bad json" ) );
	}

	[Fact]
	public async Task FallbackStore_ConcurrentWritesAndReads_AreSerializedAndAtomic()
	{
		Task[] workers = Enumerable.Range( 0, 12 ).Select( i => Task.Run( () =>
		{
			string target = $"worker-{i}";
			CrossPlatformCredentialManager.WriteFallback( target, $"user-{i}", $"pass-{i}", _file );
			Assert.Equal( ( $"user-{i}", $"pass-{i}" ), CrossPlatformCredentialManager.ReadFallback( target, _file ) );
		} ) ).ToArray();

		await Task.WhenAll( workers );

		for( int i = 0; i < 12; i++ )
			Assert.Equal( ( $"user-{i}", $"pass-{i}" ), CrossPlatformCredentialManager.ReadFallback( $"worker-{i}", _file ) );

		Assert.Empty( Directory.GetFiles( _temp.Path, "cred.dat.*.tmp" ) );
	}
}
