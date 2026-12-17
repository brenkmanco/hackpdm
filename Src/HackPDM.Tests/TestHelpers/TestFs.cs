using System.Collections.Specialized;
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
		TestKit.TryIgnore( () =>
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
		} );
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
			TestKit.TryIgnore( () => ClearReadOnly( file ) );
	}

	private static void TrySetUnixMode( string path, UnixFileMode mode )
		=> TestKit.TryIgnore( () =>
		{
			if( !OperatingSystem.IsWindows() )
				File.SetUnixFileMode( path, mode );
		} );

	public void Dispose() => SafeDelete( Path );
}

/// <summary>
/// A [Fact] that tests symbolic-link security boundaries. Skips explicitly ([SKIP]) on local developer
/// workstations whose OS refuses symlink creation, and runs unconditionally in CI so missing privileges
/// fail loudly instead of passing with 0 assertions.
/// </summary>
public sealed class SymlinkFactAttribute : FactAttribute
{
	private static readonly bool s_isCi =
		string.Equals( Environment.GetEnvironmentVariable( "CI" ), "true", StringComparison.OrdinalIgnoreCase )
		|| string.Equals( Environment.GetEnvironmentVariable( "GITHUB_ACTIONS" ), "true", StringComparison.OrdinalIgnoreCase );

	private static readonly Lazy<(bool Supported, string? Reason)> s_probe = new( ProbeSymlinkSupport );

	public SymlinkFactAttribute()
	{
		if( !s_isCi ) {
			(bool supported, string? reason) = s_probe.Value;
			if( !supported ) {
				this.Skip = reason ?? "OS refused symbolic link creation.";
			}
		}
	}

	private static (bool Supported, string? Reason) ProbeSymlinkSupport()
	{
		using TempDir probeDir = new( "symlink-probe" );
		string targetDir = probeDir.SubDir( "target-dir" );
		string targetFile = probeDir.WriteText( "target-file.txt", "probe" );
		string dirLink = probeDir.Combine( "dir-link" );
		string fileLink = probeDir.Combine( "file-link.txt" );

		try {
			Directory.CreateSymbolicLink( dirLink, targetDir );
			File.CreateSymbolicLink( fileLink, targetFile );
			return ( true, null );
		} catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException ) {
			return ( false, $"Symbolic links are unavailable on this machine ({ex.GetType().Name}: {ex.Message})." );
		}
	}
}

/// <summary>Scoped temporary vault + outside + temp layout for symlink escape tests.</summary>
internal sealed class SymlinkVaultScope : IDisposable
{
	private readonly TempDir _root;
	private readonly string _vaultRel;
	private readonly string _prevVault = HackDefaults.Instance.PwaPathAbsolute;
	private readonly string _prevTemp = PdmConstants.TemporaryPath;

	public string Root => this._root.Path;
	public string Vault { get; }
	public string Outside { get; }
	public string Temp { get; }

	public SymlinkVaultScope( string prefix, string? vaultSubPath = null )
	{
		this._root = new TempDir( prefix );
		this._vaultRel = vaultSubPath ?? "vault";
		this.Vault = this._root.SubDir( this._vaultRel.Split( '/', '\\' ) );
		this.Outside = this._root.SubDir( "outside" );
		this.Temp = this._root.SubDir( "temp" );
		HackDefaults.Instance.PwaPathAbsolute = this.Vault;
		PdmConstants.TemporaryPath = this.Temp;
	}

	public string WriteOutside( string name, string content ) => this._root.WriteText( $"outside/{name}", content );
	public string WriteVault( string name, string content ) => this._root.WriteText( $"{this._vaultRel}/{name}", content );
	public bool LinkDir( string vaultRel, string target ) => TryLinkDirectory( Path.Combine( this.Vault, vaultRel ), target );
	public bool LinkFile( string vaultRel, string target ) => TryLinkFile( Path.Combine( this.Vault, vaultRel ), target );

	public void RequireLinkDir( string vaultRel, string target )
		=> Assert.True( this.LinkDir( vaultRel, target ), $"Expected directory symlink '{vaultRel}' -> '{target}' to succeed." );

	public void RequireLinkFile( string vaultRel, string target )
		=> Assert.True( this.LinkFile( vaultRel, target ), $"Expected file symlink '{vaultRel}' -> '{target}' to succeed." );

	public static void RequireDirectoryLink( string linkPath, string targetPath )
		=> Assert.True( TryLinkDirectory( linkPath, targetPath ), $"Expected directory symlink '{linkPath}' -> '{targetPath}' to succeed." );

	public static void RequireFileLink( string linkPath, string targetPath )
		=> Assert.True( TryLinkFile( linkPath, targetPath ), $"Expected file symlink '{linkPath}' -> '{targetPath}' to succeed." );

	public static bool TryLinkDirectory( string linkPath, string targetPath )
		=> TestKit.TryIgnore( () => Directory.CreateSymbolicLink( linkPath, targetPath ) );

	public static bool TryLinkFile( string linkPath, string targetPath )
		=> TestKit.TryIgnore( () => File.CreateSymbolicLink( linkPath, targetPath ) );

	public void Dispose()
	{
		HackDefaults.Instance.PwaPathAbsolute = this._prevVault;
		PdmConstants.TemporaryPath = this._prevTemp;
		this._root.Dispose();
	}
}

/// <summary>Shared SHA-1, PNG, wait, directory-node, and async-lock helpers for tests.</summary>
internal static class TestKit
{
	public static readonly TimeSpan Timeout = TimeSpan.FromSeconds( 5 );
	public static readonly CancellationToken Canceled = new( canceled: true );
	public static readonly byte[] PngHeader = [ 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A ];
	public static readonly byte[] MinimalPng = Convert.FromBase64String(
		"iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGP4z8AAAAMBAQDJ/pLvAAAAAElFTkSuQmCC" );

	public static string Sha1Hex( ReadOnlySpan<byte> bytes ) => Convert.ToHexStringLower( SHA1.HashData( bytes ) );
	public static string Sha1File( string path ) => Sha1Hex( File.ReadAllBytes( path ) );
	public static TaskCompletionSource Tcs() => new( TaskCreationOptions.RunContinuationsAsynchronously );
	public static Task Wait5s( this Task task ) => task.WaitAsync( Timeout );
	public static Task<T> Wait5s<T>( this Task<T> task ) => task.WaitAsync( Timeout );
	public static Task Wait5s( this ValueTask task ) => task.AsTask().WaitAsync( Timeout );

	public static bool TryIgnore( Action action )
	{
		try
		{
			action();
			return true;
		}
		catch
		{
			return false;
		}
	}

	public static async Task WaitUntilAsync( Func<bool> condition, int timeoutMs = 5000 )
		=> Assert.True(
			await AsyncHelper.WaitUntil( condition, pollingMs: 5, msTimeout: timeoutMs ),
			$"Timed out after {timeoutMs}ms waiting for expected condition." );

	public static Task RunIndependentAsync( Action action )
	{
		using( ExecutionContext.SuppressFlow() )
			return Task.Run( action );
	}

	public static DirectoryNode Dir( string name, int id = 0, bool existsLocally = false, params DirectoryNode[] children )
	{
		DirectoryNode node = new( name, id ) { ExistsLocally = existsLocally };
		foreach( DirectoryNode child in children )
			node.Children.Add( child );
		return node;
	}

	public static HpVersion HpVer(
		int id, string name, byte[]? bytes = null, string? checksum = null, int? size = null,
		string? winPath = null, string? wcn = null, bool inline = false )
		=> new()
		{
			id = id, name = name, WinPathway = winPath, windows_complete_name = wcn,
			checksum = checksum ?? ( bytes is not null ? Sha1Hex( bytes ) : null ),
			file_size = size ?? bytes?.Length ?? 0, file_contents = inline ? bytes : null,
		};

	public static HackFile StubFile( string name, string dir, string? text = null, bool owner = false )
		=> new()
		{
			Name = name, DirectoryName = dir, Owner = owner,
			FileContents = text is null ? null : Encoding.UTF8.GetBytes( text ),
		};

	public static OdooLookupCache PropCache( params (int Id, string Name, string Type)[] props )
	{
		Dictionary<int, HpProperty> byId = new( props.Length );
		Dictionary<string, HpProperty> byName = new( StringComparer.OrdinalIgnoreCase );
		foreach( var (id, name, type) in props )
			byId[ id ] = byName[ name ] = new() { id = id, name = name, prop_type = type };
		return new() { IdToProp = byId, ExtToProp = byName };
	}

	public static Func<int> TrackResets<T>( ObservableRingBuffer<T> buffer )
	{
		int resets = 0;
		buffer.CollectionChanged += ( _, e ) =>
		{
			if( e.Action == NotifyCollectionChangedAction.Reset )
				resets++;
		};
		return () => resets;
	}

	public static IDisposable WithEnvVar( string name, string? value )
	{
		string? previous = Environment.GetEnvironmentVariable( name );
		Environment.SetEnvironmentVariable( name, value );
		return new CallbackDisposable( () => Environment.SetEnvironmentVariable( name, previous ) );
	}

	public static IDisposable TransferLimits( long? inlineBytes = null, int? chunkBytes = null )
	{
		long prevInline = ContentTransfer.InlineLimitBytes;
		int prevChunk = ContentTransfer.ChunkBytes;
		if( inlineBytes is long inline )
			ContentTransfer.InlineLimitBytes = inline;
		if( chunkBytes is int chunk )
			ContentTransfer.ChunkBytes = chunk;
		return new CallbackDisposable( () =>
		{
			ContentTransfer.InlineLimitBytes = prevInline;
			ContentTransfer.ChunkBytes = prevChunk;
		} );
	}

	public static async Task<IAsyncDisposable> HoldLockAsync( PdmOperationLock opLock, string operationName )
	{
		TaskCompletionSource locked = Tcs();
		TaskCompletionSource release = Tcs();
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
		await locked.Task.Wait5s();
		return new AsyncCallbackDisposable( async () =>
		{
			release.TrySetResult();
			await holder.Wait5s();
		} );
	}

	private sealed class CallbackDisposable( Action onDispose ) : IDisposable
	{
		public void Dispose() => onDispose();
	}

	private sealed class AsyncCallbackDisposable( Func<Task> onDispose ) : IAsyncDisposable
	{
		public async ValueTask DisposeAsync() => await onDispose();
	}
}

/// <summary>Thread-safe enter/release gate for deterministic concurrency and RPC lock tests; releases on dispose.</summary>
internal sealed class RpcGate : IDisposable
{
	private readonly ManualResetEventSlim _started = new( false );
	private readonly ManualResetEventSlim _release = new( false );
	private int _entries;
	private int _timedOut;

	public int Entries => Volatile.Read( ref this._entries );
	public bool ReleasedCleanly => Volatile.Read( ref this._entries ) > 0 && Volatile.Read( ref this._timedOut ) == 0;

	public void Enter( int waitSeconds = 10 )
	{
		Interlocked.Increment( ref this._entries );
		this._started.Set();
		if( !this._release.Wait( TimeSpan.FromSeconds( waitSeconds ) ) ) {
			Interlocked.Exchange( ref this._timedOut, 1 );
		}
	}

	public T Enter<T>( T result, int waitSeconds = 10 )
	{
		Enter( waitSeconds );
		return result;
	}

	public void WaitStarted( string? message = null )
		=> Assert.True( _started.Wait( TestKit.Timeout ), message ?? "Timed out waiting for gated operation to start." );

	public void Release() => _release.Set();

	public void Dispose()
	{
		_release.Set();
		_started.Dispose();
		_release.Dispose();
	}
}