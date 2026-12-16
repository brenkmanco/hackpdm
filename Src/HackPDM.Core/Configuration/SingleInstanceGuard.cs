using System.Text;

namespace HackPDM.Core.Configuration;

/// <summary>Cross-platform single-instance file lock keyed by the HackPDM data directory.</summary>
public sealed class SingleInstanceGuard : IDisposable
{
	public const string LockFileName = "hackpdm.instance.lock";
	public const string AllowMultiInstanceEnvVar = "HACKPDM_ALLOW_MULTI_INSTANCE";

	private FileStream? _stream;

	public string LockFilePath { get; }
	public bool IsBypassed { get; }

	private SingleInstanceGuard( string lockFilePath, FileStream? stream, bool isBypassed )
	{
		this.LockFilePath = lockFilePath;
		this._stream = stream;
		this.IsBypassed = isBypassed;
	}

	/// <summary>
	/// Attempts to acquire an exclusive lock in <paramref name="dataDirectory"/> (defaulting to
	/// <see cref="AppDataPaths.Data"/>). Returns <see langword="null"/> when another instance holds the lock.
	/// </summary>
	public static SingleInstanceGuard? TryAcquire( string? dataDirectory = null, bool allowMultiInstance = false )
	{
		if( dataDirectory is not null && string.IsNullOrWhiteSpace( dataDirectory ) ) {
			throw new ArgumentException( "Data directory cannot be empty or whitespace.", nameof( dataDirectory ) );
		}

		string canonicalDir = CanonicalizeDirectory( dataDirectory ?? AppDataPaths.Data );
		string lockPath = Path.Combine( canonicalDir, LockFileName );
		if( allowMultiInstance || IsMultiInstanceAllowedByEnv() ) {
			return new SingleInstanceGuard( lockPath, stream: null, isBypassed: true );
		}

		Directory.CreateDirectory( canonicalDir );
		try {
			// On Unix, DeleteOnClose unlinks after flock release, racing a concurrent opener into creating a second inode.
			FileOptions options = OperatingSystem.IsWindows() ? FileOptions.DeleteOnClose : FileOptions.None;
			FileStream stream = new( lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 4096, options );
			try {
				stream.SetLength( 0 );
				byte[] pidBytes = Encoding.UTF8.GetBytes( $"{Environment.ProcessId}{Environment.NewLine}" );
				stream.Write( pidBytes, 0, pidBytes.Length );
				stream.Flush();
				return new SingleInstanceGuard( lockPath, stream, isBypassed: false );
			} catch {
				stream.Dispose();
				throw;
			}
		} catch( IOException ex ) when( IsLockContention( ex ) ) {
			return null;
		}
	}

	internal static bool IsLockContention( IOException ex )
	{
		if( ex.GetType() != typeof( IOException ) ) {
			return false;
		}
		// Win32 ERROR_SHARING_VIOLATION / ERROR_LOCK_VIOLATION; Unix flock EAGAIN/EWOULDBLOCK (Linux=11, macOS/BSD=35).
		return ex.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021) or 11 or 35;
	}

	public void Dispose()
	{
		FileStream? stream = Interlocked.Exchange( ref this._stream, null );
		stream?.Dispose();
	}

	private static string CanonicalizeDirectory( string directory )
	{
		string fullPath = Path.GetFullPath( directory );
		return Path.TrimEndingDirectorySeparator( fullPath );
	}

	private static bool IsMultiInstanceAllowedByEnv()
	{
		string? value = Environment.GetEnvironmentVariable( AllowMultiInstanceEnvVar );
		return string.Equals( value?.Trim(), "1", StringComparison.Ordinal );
	}
}