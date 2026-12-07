using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace HackPDM.Core.Credentials;

/// <summary>
/// The macOS login keychain: one generic password per target (service "HackPDM", account = target), the
/// secret being the user name and password as JSON. Uses the SecKeychain generic-password calls of
/// Security.framework, which take plain C arguments.
/// </summary>
[SupportedOSPlatform( "macos" )]
internal sealed unsafe partial class MacKeychainStore : ICredentialStore
{
	private const string Security = "/System/Library/Frameworks/Security.framework/Security";
	private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
	private const int ErrSecItemNotFound = -25300;
	private static readonly byte[] Service = Encoding.UTF8.GetBytes( "HackPDM" );

	public string Name => "macOS Keychain";

	public StoredCredential? Read( string target )
		=> RunWithFind( "read", target, default( StoredCredential? ), static ( _, status, length, ref data, _ ) =>
		{
			if( status == ErrSecItemNotFound )
				return null;
			if( status != 0 )
			{
				CredentialLog.Warn( "macOS Keychain", "read", $"OSStatus {status}" );
				return null;
			}
			return data == IntPtr.Zero || length > int.MaxValue
				? null
				: CredentialSecret.Decode( Marshal.PtrToStringUTF8( data, (int)length ) );
		} );

	public bool Write( string target, string userName, string password )
	{
		if( string.IsNullOrEmpty( target ) || userName is null || password is null )
			return false;
		byte[] secret = Encoding.UTF8.GetBytes( CredentialSecret.Encode( userName, password ) );
		try
		{
			return RunWithFind( "write", target, false, ( account, status, _, ref old, item ) =>
			{
				FreeContent( ref old );
				if( status == 0 && item != IntPtr.Zero )
					status = SecKeychainItemModifyAttributesAndData( item, IntPtr.Zero, (uint)secret.Length, secret );
				else if( status == ErrSecItemNotFound )
					status = SecKeychainAddGenericPassword( IntPtr.Zero, (uint)Service.Length, Service, (uint)account.Length, account, (uint)secret.Length, secret, IntPtr.Zero );
				if( status != 0 )
					CredentialLog.Warn( Name, "write", $"OSStatus {status}" );
				return status == 0;
			} );
		}
		finally
		{
			Array.Clear( secret );
		}
	}

	public bool Delete( string target )
		=> RunWithFind( "delete", target, false, ( _, status, _, ref data, item ) =>
		{
			if( status == ErrSecItemNotFound )
				return true;
			if( status != 0 || item == IntPtr.Zero )
			{
				if( status != 0 )
					CredentialLog.Warn( Name, "delete", $"OSStatus {status}" );
				return false;
			}
			FreeContent( ref data );
			status = SecKeychainItemDelete( item );
			if( status != 0 )
				CredentialLog.Warn( Name, "delete", $"OSStatus {status}" );
			return status == 0;
		} );

	private delegate T KeychainFindHandler<out T>( byte[] account, int status, uint length, ref IntPtr data, IntPtr item );

	private T RunWithFind<T>( string action, string target, T failureResult, KeychainFindHandler<T> handler )
	{
		if( string.IsNullOrEmpty( target ) )
			return failureResult;
		try
		{
			byte[] account = Encoding.UTF8.GetBytes( target );
			IntPtr data = IntPtr.Zero;
			IntPtr item = IntPtr.Zero;
			try
			{
				int status = SecKeychainFindGenericPassword( IntPtr.Zero, (uint)Service.Length, Service, (uint)account.Length, account, out uint length, out data, out item );
				return handler( account, status, length, ref data, item );
			}
			finally
			{
				FreeContent( ref data );
				if( item != IntPtr.Zero )
					CFRelease( item );
			}
		}
		catch( Exception e ) when( e is DllNotFoundException or EntryPointNotFoundException )
		{
			CredentialLog.Warn( Name, action, e.Message );
			return failureResult;
		}
	}

	private static void FreeContent( ref IntPtr data )
	{
		if( data != IntPtr.Zero )
		{
			_ = SecKeychainItemFreeContent( IntPtr.Zero, data );
			data = IntPtr.Zero;
		}
	}

	[LibraryImport( Security )]
	private static partial int SecKeychainFindGenericPassword( IntPtr keychainOrArray, uint serviceNameLength, byte[] serviceName, uint accountNameLength, byte[] accountName, out uint passwordLength, out IntPtr passwordData, out IntPtr itemRef );

	[LibraryImport( Security )]
	private static partial int SecKeychainAddGenericPassword( IntPtr keychain, uint serviceNameLength, byte[] serviceName, uint accountNameLength, byte[] accountName, uint passwordLength, byte[] passwordData, IntPtr itemRef );

	[LibraryImport( Security )]
	private static partial int SecKeychainItemModifyAttributesAndData( IntPtr itemRef, IntPtr attrList, uint length, byte[] data );

	[LibraryImport( Security )]
	private static partial int SecKeychainItemFreeContent( IntPtr attrList, IntPtr data );

	[LibraryImport( Security )]
	private static partial int SecKeychainItemDelete( IntPtr itemRef );

	[LibraryImport( CoreFoundation )]
	private static partial void CFRelease( IntPtr cf );
}
