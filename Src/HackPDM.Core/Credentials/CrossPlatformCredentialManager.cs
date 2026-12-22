using System.Runtime.Versioning;

using HackPDM.Core.Configuration;

using Meziantou.Framework.Win32;

namespace HackPDM.Core.Credentials;

/// <summary>
/// Saves and reads the login in the operating system's keychain:
/// <list type="bullet">
/// <item>Windows: Credential Manager (same targets as before, so saved logins keep working).</item>
/// <item>Linux: the Secret Service (GNOME Keyring, KWallet, ...) through libsecret.</item>
/// <item>macOS: the login keychain via Security.framework SecItem APIs.</item>
/// </list>
/// When there is no keychain (headless machines, CI, no Secret Service running), or
/// <c>HACKPDM_CREDENTIAL_STORE=memory</c>,
/// the manager fails closed to an in-memory session-only store and sets <see cref="IsDegraded"/> and
/// <see cref="DegradedWarning"/> instead of writing credentials to disk.
/// <para>A login held in the in-memory session store while a keychain becomes available is migrated into the keychain on read.</para>
/// </summary>
public static class CrossPlatformCredentialManager
{
	/// <summary>"memory" uses the in-memory session-only store; anything else, or unset, uses the OS keychain.</summary>
	public const string StoreVariable = "HACKPDM_CREDENTIAL_STORE";

	private const string DisabledStoreWarning =
		"OS credential store is disabled or unavailable. Credentials are kept in memory for this session only and will not persist after restart.";

	private readonly record struct SessionEntry( StoredCredential Credential, long Generation );

	private static readonly Lock s_sessionGate = new();
	private static readonly Dictionary<string, SessionEntry> s_sessionStore = new( StringComparer.Ordinal );
	private static long s_generation;
	private static ICredentialStore? s_platformStore = CreatePlatformStore();
	private static bool s_platformStoreFailed;
	private static string? s_platformFailureWarning;

	/// <summary>The keychain of this platform; null when running in session-only memory mode.</summary>
	internal static ICredentialStore? PlatformStore {
		get {
			lock( s_sessionGate ) {
				return s_platformStore;
			}
		}
		set {
			lock( s_sessionGate ) {
				s_platformStore = value;
				s_platformStoreFailed = false;
				s_platformFailureWarning = null;
			}
		}
	}

	/// <summary>Which store saves logins, for messages.</summary>
	public static string StoreName => PlatformStore?.Name ?? "in-memory (session only)";

	/// <summary>
	/// True when credentials cannot be persisted to an OS keychain (either disabled/unsupported or the last keychain write failed)
	/// and are instead held in memory for the current session only.
	/// </summary>
	public static bool IsDegraded {
		get {
			lock( s_sessionGate ) {
				return IsDegradedLocked();
			}
		}
	}

	/// <summary>
	/// User-facing warning when <see cref="IsDegraded"/> is true; null when credentials are persisted in the OS keychain.
	/// </summary>
	public static string? DegradedWarning {
		get {
			lock( s_sessionGate ) {
				return s_platformFailureWarning ?? ( IsDegradedLocked() ? DisabledStoreWarning : null );
			}
		}
	}

	private static bool IsDegradedLocked()
		=> s_platformStore is null || s_platformStoreFailed || s_sessionStore.Count > 0;

	internal static ICredentialStore? CreatePlatformStore()
	{
		string? configured = Environment.GetEnvironmentVariable( StoreVariable );
		if( string.Equals( configured, "memory", StringComparison.OrdinalIgnoreCase ) ) {
			return null;
		}
		if( OperatingSystem.IsWindowsVersionAtLeast( 5, 1, 2600 ) ) {
			return new WindowsCredentialStore();
		}
		if( OperatingSystem.IsMacOS() ) {
			return new MacKeychainStore();
		}
		if( OperatingSystem.IsLinux() || OperatingSystem.IsFreeBSD() ) {
			return new SecretServiceStore();
		}
		return null;
	}

	/// <summary>Reads the login saved under <paramref name="target"/>, checking the in-memory session store first (migrating to the platform keychain if available) before falling back to the platform keychain.</summary>
	/// <param name="target">The credential name, such as the profile's OdooCredentialTarget.</param>
	/// <returns>The saved user name and password, or null when nothing is saved under <paramref name="target"/>.</returns>
	/// <remarks>
	/// Side effect: a login held in the in-memory session store while a keychain is available is written to the keychain
	/// and removed from the in-memory store. Keychain errors are logged and swallowed, not thrown.
	/// </remarks>
	public static (string? UserName, string? Password)? ReadCredential( string target )
	{
		return ReadCredential( target, forceSessionOnly: false );
	}

	internal static (string? UserName, string? Password)? ReadCredential( string target, bool forceSessionOnly )
	{
		if( string.IsNullOrEmpty( target ) ) {
			return null;
		}
		ICredentialStore? store;
		SessionEntry? fromSession = null;
		lock( s_sessionGate ) {
			store = forceSessionOnly ? null : s_platformStore;
			if( s_sessionStore.TryGetValue( target, out SessionEntry entry ) ) {
				fromSession = entry;
			}
		}

		if( fromSession is { } sessionEntry ) {
			StoredCredential cred = sessionEntry.Credential;
			// held in memory while the keychain was unreachable: migrate it into the keychain once available
			if( cred is { UserName: { } user, Password: { } password } && store is not null && store.Write( target, user, password ) ) {
				TryRemoveMatchingSessionAndClearFailureIfEmpty( target, sessionEntry );
			}
			return ( cred.UserName, cred.Password );
		}

		return store?.Read( target ) is { } saved ? ( saved.UserName, saved.Password ) : null;
	}

	/// <summary>Saves a login under <paramref name="target"/> in the platform keychain, failing closed to the in-memory session store when unavailable.</summary>
	/// <param name="target">The credential name, such as the profile's OdooCredentialTarget.</param>
	/// <param name="username">The Odoo user name.</param>
	/// <param name="password">The Odoo password.</param>
	/// <remarks>
	/// After a successful keychain write, any copy in the in-memory session store is removed. If the keychain write fails,
	/// a warning is logged, <see cref="IsDegraded"/> becomes true, and the login is kept in memory for this session only
	/// (never written to disk).
	/// </remarks>
	public static void WriteCredential( string target, string username, string password )
	{
		WriteCredential( target, username, password, forceSessionOnly: false );
	}

	internal static void WriteCredential( string target, string username, string password, bool forceSessionOnly )
	{
		if( string.IsNullOrEmpty( target ) || username is null || password is null ) {
			return;
		}
		ICredentialStore? store;
		long writeStartGeneration;
		lock( s_sessionGate ) {
			store = forceSessionOnly ? null : s_platformStore;
			writeStartGeneration = ++s_generation;
		}
		if( store is not null && store.Write( target, username, password ) ) {
			RemoveSessionUpToGenerationAndClearFailureIfEmpty( target, writeStartGeneration );
			return;
		}
		if( store is not null ) {
			string warning = $"{store.Name} is unavailable. Credentials are kept in memory for this session only and will not persist after restart.";
			HackLogger.Warn( "Credentials", warning );
			lock( s_sessionGate ) {
				s_platformStoreFailed = true;
				s_platformFailureWarning = warning;
				s_sessionStore[ target ] = new( new StoredCredential( username, password ), ++s_generation );
			}
			return;
		}
		WriteSession( target, username, password );
	}

	/// <summary>Forgets the login saved under <paramref name="target"/>, in the keychain and in the in-memory session store.</summary>
	/// <param name="target">The credential name to delete.</param>
	/// <returns>True when the credential was removed from the platform store (or no platform store is active); false when platform deletion failed.</returns>
	/// <remarks>Deleting a login that isn't saved does nothing.</remarks>
	public static bool DeleteCredential( string target )
	{
		if( string.IsNullOrEmpty( target ) ) {
			return false;
		}
		ICredentialStore? store;
		bool hadSessionEntry;
		lock( s_sessionGate ) {
			store = s_platformStore;
			hadSessionEntry = s_sessionStore.ContainsKey( target );
		}

		bool platformDeleted = store is null || store.Delete( target );
		if( store is not null && !platformDeleted ) {
			string warning = $"{store.Name} could not delete credential '{target}'. A previously saved credential may still remain in the OS keychain.";
			HackLogger.Warn( "Credentials", warning );
			lock( s_sessionGate ) {
				bool removedSession = s_sessionStore.Remove( target );
				bool wasSessionFallbackOnly = hadSessionEntry || removedSession;
				if( !wasSessionFallbackOnly ) {
					s_platformStoreFailed = true;
					s_platformFailureWarning = warning;
				} else if( s_sessionStore.Count == 0 ) {
					s_platformStoreFailed = false;
					s_platformFailureWarning = null;
				}
			}
			return false;
		}

		RemoveSessionAndClearFailureIfEmpty( target );
		return true;
	}

	// ---------------------------------------------------------------- in-memory session store

	internal static (string? UserName, string? Password)? ReadSession( string target )
	{
		if( string.IsNullOrEmpty( target ) ) {
			return null;
		}
		lock( s_sessionGate ) {
			return s_sessionStore.TryGetValue( target, out SessionEntry entry )
				? ( entry.Credential.UserName, entry.Credential.Password )
				: null;
		}
	}

	internal static void WriteSession( string target, string username, string password )
	{
		if( string.IsNullOrEmpty( target ) || username is null || password is null ) {
			return;
		}
		lock( s_sessionGate ) {
			s_sessionStore[ target ] = new( new StoredCredential( username, password ), ++s_generation );
		}
	}

	internal static void ClearSessionStore()
	{
		lock( s_sessionGate ) {
			s_sessionStore.Clear();
			s_platformStoreFailed = false;
			s_platformFailureWarning = null;
			s_generation++;
		}
	}

	private static void TryRemoveMatchingSessionAndClearFailureIfEmpty( string target, SessionEntry expected )
	{
		if( string.IsNullOrEmpty( target ) ) {
			return;
		}
		lock( s_sessionGate ) {
			if( !s_sessionStore.TryGetValue( target, out SessionEntry current )
				|| current.Generation != expected.Generation
				|| current.Credential != expected.Credential ) {
				return;
			}
			_ = s_sessionStore.Remove( target );
			if( s_sessionStore.Count == 0 ) {
				s_platformStoreFailed = false;
				s_platformFailureWarning = null;
			}
		}
	}

	private static void RemoveSessionUpToGenerationAndClearFailureIfEmpty( string target, long maxGeneration )
	{
		if( string.IsNullOrEmpty( target ) ) {
			return;
		}
		lock( s_sessionGate ) {
			if( s_sessionStore.TryGetValue( target, out SessionEntry current ) && current.Generation > maxGeneration ) {
				return;
			}
			_ = s_sessionStore.Remove( target );
			if( s_sessionStore.Count == 0 ) {
				s_platformStoreFailed = false;
				s_platformFailureWarning = null;
			}
		}
	}

	private static void RemoveSessionAndClearFailureIfEmpty( string target )
	{
		if( string.IsNullOrEmpty( target ) ) {
			return;
		}
		lock( s_sessionGate ) {
			_ = s_sessionStore.Remove( target );
			if( s_sessionStore.Count == 0 ) {
				s_platformStoreFailed = false;
				s_platformFailureWarning = null;
			}
		}
	}
}

/// <summary>
/// The Windows Credential Manager (generic credentials, target name as given). Works for packaged and
/// unpackaged apps; credentials saved by earlier versions are found under the same target.
/// </summary>
[SupportedOSPlatform( "windows5.1.2600" )]
internal sealed class WindowsCredentialStore : ICredentialStore
{
	public string Name => "Windows Credential Manager";

	public StoredCredential? Read( string target )
	{
		return string.IsNullOrEmpty( target )
			? null
			: this.TryRun( "read", default( StoredCredential? ), () =>
				CredentialManager.ReadCredential( target, CredentialType.Generic ) is { } c ? new( c.UserName, c.Password ) : null );
	}

	public bool Write( string target, string userName, string password )
	{
		return !string.IsNullOrEmpty( target ) && userName is not null && password is not null
			&& this.TryRun( "write", false, () => {
				CredentialManager.WriteCredential( target, userName, password, CredentialPersistence.LocalMachine );
				return true;
			} );
	}

	public bool Delete( string target )
	{
		return !string.IsNullOrEmpty( target )
			&& this.TryRun( "delete", false, () => {
				if( CredentialManager.ReadCredential( target, CredentialType.Generic ) is not null ) {
					CredentialManager.DeleteCredential( target, CredentialType.Generic );
				}
				return true;
			} );
	}

	private T TryRun<T>( string action, T fallback, Func<T> work )
	{
		try {
			return work();
		} catch( Exception e ) {
			CredentialLog.Warn( this.Name, action, e.Message );
			return fallback;
		}
	}
}

internal static class CredentialLog
{
	public static void Warn( string store, string action, string message )
	{
		HackLogger.Warn( "Credentials", $"{store} could not {action}: {message}" );
	}
}