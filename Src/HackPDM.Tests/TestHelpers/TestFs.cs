using System.Security.Cryptography;

namespace HackPDM.Tests.TestHelpers;

/// <summary>Auto-cleaned unique temporary directory with convenience file helpers.</summary>
internal sealed class TempDir : IDisposable
{
	public string Path { get; }

	public TempDir( string prefix = "test", bool create = true )
	{
		Path = System.IO.Path.Combine( System.IO.Path.GetTempPath(), $"hackpdm-{prefix}-{Guid.NewGuid():N}" );
		if( create )
			Directory.CreateDirectory( Path );
	}

	public string Combine( params string[] segments ) => System.IO.Path.Combine( [ Path, .. segments ] );
	public string SubDir( params string[] segments ) => Directory.CreateDirectory( Combine( segments ) ).FullName;

	public string WriteText( string relativePath, string content )
	{
		string full = PrepareParent( relativePath );
		File.WriteAllText( full, content );
		return full;
	}

	public string WriteBytes( string relativePath, byte[] content )
	{
		string full = PrepareParent( relativePath );
		File.WriteAllBytes( full, content );
		return full;
	}

	private string PrepareParent( string relativePath )
	{
		string full = Combine( relativePath.Split( '/', '\\' ) );
		Directory.CreateDirectory( System.IO.Path.GetDirectoryName( full )! );
		return full;
	}

	public static void SafeDelete( string? path )
	{
		if( string.IsNullOrEmpty( path ) )
			return;
		try
		{
			if( File.Exists( path ) )
			{
				ClearReadOnly( path );
				File.Delete( path );
			}
			else if( Directory.Exists( path ) )
			{
				RestorePermissions( path );
				Directory.Delete( path, recursive: true );
			}
		}
		catch { }
	}

	private static void ClearReadOnly( string file )
	{
		TrySetUnixMode( file, UnixFileMode.UserRead | UnixFileMode.UserWrite );
		FileAttributes attrs = File.GetAttributes( file );
		if( ( attrs & FileAttributes.ReadOnly ) != 0 )
			File.SetAttributes( file, attrs & ~FileAttributes.ReadOnly );
	}

	private static void RestorePermissions( string dir )
	{
		const UnixFileMode rwx = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
		TrySetUnixMode( dir, rwx );
		foreach( string sub in Directory.EnumerateDirectories( dir, "*", SearchOption.AllDirectories ) )
			TrySetUnixMode( sub, rwx );
		foreach( string file in Directory.EnumerateFiles( dir, "*", SearchOption.AllDirectories ) )
		{
			try
			{
				ClearReadOnly( file );
			}
			catch { }
		}
	}

	private static void TrySetUnixMode( string path, UnixFileMode mode )
	{
		if( OperatingSystem.IsWindows() )
			return;
		try
		{
			File.SetUnixFileMode( path, mode );
		}
		catch { }
	}

	public void Dispose() => SafeDelete( Path );
}

/// <summary>Scoped temporary vault + outside + temp layout for symlink escape tests.</summary>
internal sealed class SymlinkVaultScope : IDisposable
{
	private readonly TempDir _root;
	private readonly string _prevVault = HackDefaults.Instance.PwaPathAbsolute;
	private readonly string _prevTemp = PdmConstants.TemporaryPath;

	public string Root => _root.Path;
	public string Vault { get; }
	public string Outside { get; }
	public string Temp { get; }

	public SymlinkVaultScope( string prefix, string? vaultSubPath = null )
	{
		_root = new TempDir( prefix );
		Vault = vaultSubPath is null ? _root.SubDir( "vault" ) : _root.SubDir( vaultSubPath.Split( '/', '\\' ) );
		Outside = _root.SubDir( "outside" );
		Temp = _root.SubDir( "temp" );
		HackDefaults.Instance.PwaPathAbsolute = Vault;
		PdmConstants.TemporaryPath = Temp;
	}

	public static bool TryLinkDirectory( string linkPath, string targetPath )
		=> TryLink( () => Directory.CreateSymbolicLink( linkPath, targetPath ) );

	public static bool TryLinkFile( string linkPath, string targetPath )
		=> TryLink( () => File.CreateSymbolicLink( linkPath, targetPath ) );

	private static bool TryLink( Action create )
	{
		try
		{
			create();
			return true;
		}
		catch
		{
			return false;
		}
	}

	public void Dispose()
	{
		HackDefaults.Instance.PwaPathAbsolute = _prevVault;
		PdmConstants.TemporaryPath = _prevTemp;
		_root.Dispose();
	}
}

/// <summary>Shared SHA-1, wait, and async-lock helpers for tests.</summary>
internal static class TestKit
{
	public static string Sha1Hex( ReadOnlySpan<byte> bytes ) => Convert.ToHexStringLower( SHA1.HashData( bytes ) );
	public static string Sha1File( string path ) => Sha1Hex( File.ReadAllBytes( path ) );

	public static async Task WaitUntilAsync( Func<bool> condition, int timeoutMs = 5000 )
	{
		bool reached = await AsyncHelper.WaitUntil( condition, pollingMs: 5, msTimeout: timeoutMs );
		Assert.True( reached, $"Timed out after {timeoutMs}ms waiting for expected condition." );
	}

	public static Task RunIndependentAsync( Action action )
	{
		using( ExecutionContext.SuppressFlow() )
			return Task.Run( action );
	}

	public static async Task<IAsyncDisposable> HoldLockAsync( PdmOperationLock opLock, string operationName )
	{
		TaskCompletionSource locked = new( TaskCreationOptions.RunContinuationsAsynchronously );
		TaskCompletionSource release = new( TaskCreationOptions.RunContinuationsAsynchronously );
		Task holder;
		using( ExecutionContext.SuppressFlow() )
		{
			holder = Task.Run( async () =>
			{
				using IDisposable lease = opLock.AcquireOrThrow( operationName );
				locked.TrySetResult();
				await release.Task;
			} );
		}
		await locked.Task.WaitAsync( TimeSpan.FromSeconds( 5 ) );
		return new AsyncCallbackDisposable( async () =>
		{
			release.TrySetResult();
			await holder.WaitAsync( TimeSpan.FromSeconds( 5 ) );
		} );
	}

	private sealed class AsyncCallbackDisposable( Func<Task> onDispose ) : IAsyncDisposable
	{
		public async ValueTask DisposeAsync() => await onDispose();
	}
}
