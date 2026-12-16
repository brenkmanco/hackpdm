using System.Text;

namespace HackPDM.Core.Configuration;

/// <summary>Cross-platform single-instance file lock keyed by the HackPDM data directory.</summary>
public sealed class SingleInstanceGuard : IDisposable
{
	public const string LockFileName = "hackpdm.instance.lock";
	public const string AllowMultiInstanceEnvVar = "HACKPDM_ALLOW_MULTI_INSTANCE";

	private readonly bool _isBypassed;
	private FileStream? _stream;

	public string LockFilePath { get; }
	public bool IsBypassed => this._isBypassed;

	private SingleInstanceGuard( string lockFilePath, FileStream? stream, bool isBypassed )
	{
		this.LockFilePath = lockFilePath;
		this._stream = stream;
		this._isBypassed = isBypassed;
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
			FileStream stream = new(
				lockPath,
				FileMode.OpenOrCreate,
				FileAccess.ReadWrite,
				FileShare.None,
				4096,
				FileOptions.DeleteOnClose );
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
		} catch( IOException ) {
			return null;
		}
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