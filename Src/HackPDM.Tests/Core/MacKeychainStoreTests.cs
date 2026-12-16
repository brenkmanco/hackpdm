namespace HackPDM.Tests.Core;

public sealed class MacKeychainStoreTests
{
	[Fact]
	public void Name_IsMacOsKeychain()
	{
		ICredentialStore store = CreateStore();
		Assert.Equal( "macOS Keychain", store.Name );
	}

	[Fact]
	public void EmptyOrNullInputs_FailClosedWithoutCallingNativeKeychain()
	{
		ICredentialStore store = CreateStore();

		Assert.Null( store.Read( string.Empty ) );
		Assert.Null( store.Read( null! ) );

		Assert.False( store.Write( string.Empty, "user", "pass" ) );
		Assert.False( store.Write( null!, "user", "pass" ) );
		Assert.False( store.Write( "target", null!, "pass" ) );
		Assert.False( store.Write( "target", "user", null! ) );

		Assert.False( store.Delete( string.Empty ) );
		Assert.False( store.Delete( null! ) );
	}

	[Fact]
	public void NonMacPlatforms_FailClosedWhenSecurityFrameworkIsMissing()
	{
		if( OperatingSystem.IsMacOS() ) {
			// Never mutate or probe the real macOS login keychain in automated offline tests.
			return;
		}

		ICredentialStore store = CreateStore();
		Assert.Null( store.Read( "hackpdm-nonexistent-target" ) );
		Assert.False( store.Write( "hackpdm-nonexistent-target", "user", "pass" ) );
		Assert.False( store.Delete( "hackpdm-nonexistent-target" ) );
	}

	[System.Diagnostics.CodeAnalysis.SuppressMessage( "Interoperability", "CA1416:Validate platform compatibility", Justification = "Tests fail-closed behavior across platforms without touching a real macOS keychain." )]
	private static ICredentialStore CreateStore() => new MacKeychainStore();
}