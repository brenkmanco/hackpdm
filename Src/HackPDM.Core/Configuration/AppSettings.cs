using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

using HackPDM.Core.Odoo;
using HackPDM.Core.Pdm;

namespace HackPDM.Core.Configuration;

[JsonSerializable( typeof( string ) )]
[JsonSerializable( typeof( bool ) )]
[JsonSerializable( typeof( byte ) )]
[JsonSerializable( typeof( sbyte ) )]
[JsonSerializable( typeof( short ) )]
[JsonSerializable( typeof( ushort ) )]
[JsonSerializable( typeof( int ) )]
[JsonSerializable( typeof( uint ) )]
[JsonSerializable( typeof( long ) )]
[JsonSerializable( typeof( ulong ) )]
[JsonSerializable( typeof( float ) )]
[JsonSerializable( typeof( double ) )]
[JsonSerializable( typeof( decimal ) )]
[JsonSerializable( typeof( DateTime ) )]
[JsonSerializable( typeof( DateTimeOffset ) )]
[JsonSerializable( typeof( Guid ) )]
[JsonSerializable( typeof( bool? ) )]
[JsonSerializable( typeof( int? ) )]
[JsonSerializable( typeof( long? ) )]
[JsonSerializable( typeof( float? ) )]
[JsonSerializable( typeof( double? ) )]
[JsonSerializable( typeof( decimal? ) )]
[JsonSerializable( typeof( string[] ) )]
[JsonSerializable( typeof( JsonElement ) )]
[JsonSerializable( typeof( JsonElement? ) )]
[JsonSerializable( typeof( Dictionary<string, string> ) )]
internal sealed partial class AppSettingsJsonContext : JsonSerializerContext;

/// <summary>Key/value persistence abstraction for application settings.</summary>
public interface ISettingsProvider
{
	T? Get<T>( string key, T? defaultValue = default );
	void Set<T>( string key, T value );
	bool Contains( string key );
	void Remove( string key );

	void SetOrThrow<T>( string key, T value ) => this.Set( key, value );

	void SetMany( IEnumerable<KeyValuePair<string, object?>> values )
	{
		foreach( (string key, object? value) in values ) {
			if( value is null ) {
				this.Remove( key );
			} else {
				this.Set( key, value );
			}
		}
	}

	void SetManyOrThrow( IEnumerable<KeyValuePair<string, object?>> values ) => this.SetMany( values );

	bool TrySetMany( IEnumerable<KeyValuePair<string, object?>> values, [NotNullWhen( false )] out string? error )
	{
		try {
			this.SetManyOrThrow( values );
			error = null;
			return true;
		} catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException or TimeoutException ) {
			error = ex.Message;
			return false;
		}
	}
}

/// <summary>Thread-safe JSON file settings store written atomically via a temp file.</summary>
public sealed class JsonFileSettingsProvider : ISettingsProvider
{
	private readonly record struct FileStamp( bool Exists, long Length, long LastWriteUtcTicks );
	private readonly record struct WriteOutcome( string? Error, Exception? Exception, bool ShouldNotify );

	private sealed class FileSyncState
	{
		public SemaphoreSlim Gate { get; } = new( 1, 1 );
		public long WriteEpoch;
	}

	private static readonly ConcurrentDictionary<string, FileSyncState> FileSyncStates = new( PwaPaths.PathComparer );
	private static readonly JsonWriterOptions IndentedWriterOptions = new() { Indented = true };

	private readonly object _gate = new();
	private readonly string _canonicalPath;
	private readonly FileSyncState _syncState;
	private readonly Dictionary<string, JsonElement> _values;
	private readonly Dictionary<string, (JsonElement? Element, long Version)> _dirtyChanges = new( StringComparer.Ordinal );
	private readonly List<string> _errors = [];
	private long _stateVersion;
	private long _writtenVersion;
	private long _lastSyncEpoch;
	private FileStamp _lastDiskStamp;
	private volatile bool _unreadableFileProtected;
	private int _unreadableErrorRecorded;

	public JsonFileSettingsProvider( string filePath )
	{
		this.FilePath = filePath;
		this._canonicalPath = PwaPaths.TryFullPath( filePath );
		this._syncState = FileSyncStates.GetOrAdd( this._canonicalPath, static _ => new FileSyncState() );
		this._syncState.Gate.Wait();
		try {
			this.Existed = File.Exists( filePath );
			this._values = Load( filePath, this._errors, out bool writeProtected, out FileStamp diskStamp );
			this._unreadableFileProtected = writeProtected;
			this._lastDiskStamp = diskStamp;
			this._lastSyncEpoch = Volatile.Read( ref this._syncState.WriteEpoch );
		} finally {
			this._syncState.Gate.Release();
		}
	}

	public string FilePath { get; }
	public bool Existed { get; }
	public bool IsWriteProtected => this._unreadableFileProtected;

	public IReadOnlyList<string> Errors
	{
		get
		{
			lock( this._gate ) {
				return [ .. this._errors ];
			}
		}
	}

	public event Action<string>? ErrorOccurred;

	public T? Get<T>( string key, T? defaultValue = default )
	{
		JsonElement value;
		lock( this._gate ) {
			if( !this._values.TryGetValue( key, out value ) || value.ValueKind == JsonValueKind.Null ) {
				return defaultValue;
			}
		}
		if( ResolveTypeInfo( typeof( T ) ) is not JsonTypeInfo<T> typeInfo ) {
			return defaultValue;
		}
		try {
			return JsonSerializer.Deserialize( value, typeInfo );
		} catch( Exception e ) when( e is JsonException or NotSupportedException or InvalidOperationException ) {
			return defaultValue;
		}
	}

	public void Set<T>( string key, T value ) => this.TrySet( key, value, out _ );

	public bool TrySet<T>( string key, T value ) => this.TrySet( key, value, out _ );

	public bool TrySet<T>( string key, T value, [NotNullWhen( false )] out string? error )
	{
		this.CommitBatch( CreateSingleUpdate( key, value ), out error, out _ );
		return error is null;
	}

	public void SetOrThrow<T>( string key, T value )
	{
		this.CommitBatch( CreateSingleUpdate( key, value ), out string? error, out Exception? exception );
		ThrowIfWriteFailed( error, exception );
	}

	public void SetMany( IEnumerable<KeyValuePair<string, object?>> values ) => this.TrySetMany( values, out _ );

	public bool TrySetMany( IEnumerable<KeyValuePair<string, object?>> values ) => this.TrySetMany( values, out _ );

	public bool TrySetMany( IEnumerable<KeyValuePair<string, object?>> values, [NotNullWhen( false )] out string? error )
	{
		ArgumentNullException.ThrowIfNull( values );
		List<(string Key, JsonElement? Element)> updates = PrepareBatchUpdates( values );
		if( updates.Count == 0 ) {
			error = null;
			return true;
		}
		this.CommitBatch( updates, out error, out _ );
		return error is null;
	}

	public void SetManyOrThrow( IEnumerable<KeyValuePair<string, object?>> values )
	{
		ArgumentNullException.ThrowIfNull( values );
		List<(string Key, JsonElement? Element)> updates = PrepareBatchUpdates( values );
		if( updates.Count == 0 ) {
			return;
		}
		this.CommitBatch( updates, out string? error, out Exception? exception );
		ThrowIfWriteFailed( error, exception );
	}

	private static void ThrowIfWriteFailed( string? error, Exception? exception )
	{
		if( exception is not null ) {
			ExceptionDispatchInfo.Capture( exception ).Throw();
		}
		if( error is not null ) {
			throw new IOException( error );
		}
	}

	public bool Contains( string key )
	{
		lock( this._gate ) {
			return this._values.ContainsKey( key );
		}
	}

	public void Remove( string key ) => this.CommitBatch( [ ( key, null ) ], out _, out _ );

	public int ImportMissing( IEnumerable<KeyValuePair<string, object?>> values )
	{
		List<(string Key, JsonElement? Element)>? added = null;
		long version = 0;
		lock( this._gate ) {
			foreach( (string key, object? value) in values ) {
				if( value is null || this._values.ContainsKey( key ) || !TryToJsonElement( value, out JsonElement element ) ) {
					continue;
				}
				this._values[ key ] = element;
				( added ??= [] ).Add( ( key, element ) );
			}
			if( added is not null ) {
				version = this.RecordDirtyLocked( added );
			}
		}
		if( version > 0 ) {
			this.FlushSnapshot( version, out _, out _ );
		}
		return added?.Count ?? 0;
	}

	private static List<(string Key, JsonElement? Element)> CreateSingleUpdate<T>( string key, T value )
		=> IsNullOrUndefined( value )
			? [ ( key, null ) ]
			: [ ( key, SerializeToJsonElement( value ) ) ];

	private void CommitBatch(
		List<(string Key, JsonElement? Element)> updates,
		out string? error,
		out Exception? exception )
	{
		long version = 0;
		lock( this._gate ) {
			if( this.ApplyBatchUpdatesLocked( updates ) || this._stateVersion > this._writtenVersion ) {
				version = this.RecordDirtyLocked( updates );
			}
		}
		if( version > 0 ) {
			this.FlushSnapshot( version, out error, out exception );
		} else {
			error = null;
			exception = null;
		}
	}

	private long RecordDirtyLocked( List<(string Key, JsonElement? Element)> updates )
	{
		long version = ++this._stateVersion;
		foreach( (string k, JsonElement? el) in updates ) {
			this._dirtyChanges[ k ] = ( el, version );
		}
		return version;
	}

	private void FlushSnapshot( long version, out string? error, out Exception? exception )
	{
		WriteOutcome outcome = this.WriteSnapshot( version );
		error = outcome.Error;
		exception = outcome.Exception;
		if( outcome.ShouldNotify && outcome.Error is not null ) {
			this.ErrorOccurred?.Invoke( outcome.Error );
		}
	}

	private static JsonTypeInfo? ResolveTypeInfo( Type type )
		=> AppSettingsJsonContext.Default.GetTypeInfo( type )
			?? AppUiConfigJsonContext.Default.GetTypeInfo( type );

	private static bool IsNullOrUndefined<T>( [NotNullWhen( false )] T value )
		=> value is null || ( value is JsonElement je && je.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined );

	private static JsonElement SerializeToJsonElement<T>( T value )
	{
		if( TryToJsonElement( value!, out JsonElement element ) )
			return element;
		if( ResolveTypeInfo( typeof( T ) ) is not JsonTypeInfo<T> typeInfo )
			throw new NotSupportedException( $"Settings type '{typeof( T ).Name}' is not supported without reflection." );
		return JsonSerializer.SerializeToElement( value, typeInfo );
	}

	private static List<(string Key, JsonElement? Element)> PrepareBatchUpdates( IEnumerable<KeyValuePair<string, object?>> values )
	{
		List<(string Key, JsonElement? Element)> updates = [];
		foreach( (string key, object? value) in values ) {
			if( IsNullOrUndefined( value ) ) {
				updates.Add( ( key, null ) );
				continue;
			}
			if( !TryToJsonElement( value, out JsonElement element ) ) {
				throw new NotSupportedException( $"Settings type '{value.GetType().Name}' is not supported without reflection." );
			}
			updates.Add( ( key, element ) );
		}
		return updates;
	}

	private bool ApplyBatchUpdatesLocked( List<(string Key, JsonElement? Element)> updates )
	{
		bool changed = false;
		foreach( (string key, JsonElement? element) in updates ) {
			if( element is { } value ) {
				this._values[ key ] = value;
				changed = true;
			} else if( this._values.Remove( key ) ) {
				changed = true;
			}
		}
		return changed;
	}

	private static bool TryToJsonElement( object value, out JsonElement element )
	{
		if( value is JsonElement je ) {
			element = je.ValueKind == JsonValueKind.Undefined ? default : je.Clone();
			return je.ValueKind != JsonValueKind.Undefined;
		}
		if( ( value is float f && !float.IsFinite( f ) ) || ( value is double d && !double.IsFinite( d ) ) ) {
			element = default;
			return false;
		}
		if( ResolveTypeInfo( value.GetType() ) is { } typeInfo ) {
			element = JsonSerializer.SerializeToElement( value, typeInfo );
			return true;
		}
		element = default;
		return false;
	}

	private static Dictionary<string, JsonElement> Load(
		string filePath, List<string> errors, out bool writeProtected, out FileStamp diskStamp )
	{
		writeProtected = false;
		diskStamp = GetFileStamp( filePath );
		if( File.Exists( filePath ) ) {
			(Dictionary<string, JsonElement>? values, Exception? error, bool _) = ReadJsonObject( filePath );
			if( values is not null ) {
				return values;
			}

			string msg = $"Settings file '{filePath}' could not be read ({error!.Message}); starting with defaults.";
			errors.Add( msg );
			HackLogger.Warn( "Settings", msg, error );
			if( !EnsureBackedUp( filePath ) && File.Exists( filePath ) ) {
				writeProtected = true;
				HackLogger.Warn( "Settings", $"Protecting unreadable settings file '{filePath}' from overwrite because no backup could be created." );
			}
		}
		return new( StringComparer.Ordinal );
	}

	private static bool EnsureBackedUp( string filePath )
		=> AtomicFileStore.TryBackUp( filePath ) is not null || AtomicFileStore.HasBackup( filePath );

	private static FileStamp GetFileStamp( string filePath )
	{
		try {
			FileInfo info = new( filePath );
			return info.Exists ? new FileStamp( true, info.Length, info.LastWriteTimeUtc.Ticks ) : default;
		} catch( Exception e ) when( e is IOException or UnauthorizedAccessException ) {
			return default;
		}
	}

	private static (Dictionary<string, JsonElement>? Values, Exception? Error, bool IsCorruptJson) ReadJsonObject(
		string filePath )
	{
		try {
			using FileStream stream = File.OpenRead( filePath );
			using JsonDocument doc = JsonDocument.Parse( stream );
			if( doc.RootElement.ValueKind != JsonValueKind.Object )
				throw new JsonException( $"Expected JSON object root, found {doc.RootElement.ValueKind}." );

			return ( OdooTransport.CloneObjectProperties( doc.RootElement ), null, false );
		} catch( JsonException e ) {
			return ( null, e, true );
		} catch( Exception e ) when( e is IOException or UnauthorizedAccessException ) {
			return ( null, e, false );
		}
	}

	private (long Version, byte[] Payload) SnapshotCurrentLocked()
	{
		string[] keys = [ .. this._values.Keys ];
		Array.Sort( keys, StringComparer.Ordinal );
		using MemoryStream memory = new( Math.Max( 256, keys.Length * 48 ) );
		using( Utf8JsonWriter writer = new( memory, IndentedWriterOptions ) ) {
			writer.WriteStartObject();
			foreach( string k in keys ) {
				writer.WritePropertyName( k );
				this._values[ k ].WriteTo( writer );
			}
			writer.WriteEndObject();
		}
		return ( this._stateVersion, memory.ToArray() );
	}

	private static Mutex? TryAcquireCrossProcessMutex( string canonicalPath, out bool owned, out Exception? timeoutError )
	{
		owned = false;
		timeoutError = null;
		Mutex? mutex = null;
		try {
			string normalized = OperatingSystem.IsWindows() ? canonicalPath.ToUpperInvariant() : canonicalPath;
			string hash = Convert.ToHexString( SHA256.HashData( Encoding.UTF8.GetBytes( normalized ) ) );
			string mutexName = OperatingSystem.IsWindows() ? $"Local\\HackPDM_Settings_{hash}" : $"HackPDM_Settings_{hash}";
			mutex = new Mutex( initiallyOwned: false, name: mutexName );
			try {
				owned = mutex.WaitOne( TimeSpan.FromSeconds( 30 ) );
			} catch( AbandonedMutexException ) {
				owned = true;
			}
			if( !owned ) {
				timeoutError = new TimeoutException( $"Timed out waiting for cross-process lock on settings file '{canonicalPath}'." );
				mutex.Dispose();
				return null;
			}
			return mutex;
		} catch( Exception e ) when( e is UnauthorizedAccessException or IOException or PlatformNotSupportedException ) {
			mutex?.Dispose();
			owned = false;
			return null;
		}
	}

	private WriteOutcome WriteSnapshot( long version )
	{
		this._syncState.Gate.Wait();
		try {
			if( this._writtenVersion >= version ) {
				return default;
			}
			if( this._unreadableFileProtected && File.Exists( this.FilePath ) ) {
				return this.RecordUnreadableProtectionError();
			}

			using Mutex? crossProcessMutex = TryAcquireCrossProcessMutex( this._canonicalPath, out bool mutexOwned, out Exception? lockTimeout );
			if( lockTimeout is not null ) {
				return new WriteOutcome( this.RecordWriteError( lockTimeout ), lockTimeout, ShouldNotify: true );
			}
			try {
				if( this.SyncExternalChanges() is { Error: not null } syncError ) {
					return syncError;
				}

				long snapVersion;
				byte[] payload;
				lock( this._gate ) {
					( snapVersion, payload ) = this.SnapshotCurrentLocked();
				}

				WriteOutcome writeResult = this.WritePayloadSync( payload );
				if( writeResult.Error is null ) {
					this._lastDiskStamp = GetFileStamp( this.FilePath );
					this._lastSyncEpoch = Interlocked.Increment( ref this._syncState.WriteEpoch );
					this._writtenVersion = snapVersion;
					this.ClearFlushedDirty( snapVersion );
				}
				return writeResult;
			} finally {
				ReleaseMutexSafe( crossProcessMutex, mutexOwned );
			}
		} finally {
			this._syncState.Gate.Release();
		}
	}

	private WriteOutcome SyncExternalChanges()
	{
		FileStamp currentStamp = GetFileStamp( this.FilePath );
		long currentEpoch = Volatile.Read( ref this._syncState.WriteEpoch );
		if( !currentStamp.Exists || ( currentStamp == this._lastDiskStamp && currentEpoch == this._lastSyncEpoch ) ) {
			return default;
		}

		(Dictionary<string, JsonElement>? externalValues, Exception? readError, bool isCorruptJson) = ReadJsonObject( this.FilePath );
		if( externalValues is not null ) {
			this.MergeExternalLocked( externalValues );
			return default;
		}
		if( !isCorruptJson && readError is not null ) {
			return new WriteOutcome( this.RecordWriteError( readError ), readError, ShouldNotify: true );
		}
		if( isCorruptJson && !EnsureBackedUp( this.FilePath ) ) {
			this._unreadableFileProtected = true;
			return this.RecordUnreadableProtectionError();
		}
		return default;
	}

	private void MergeExternalLocked( Dictionary<string, JsonElement> externalValues )
	{
		lock( this._gate ) {
			this._values.Clear();
			foreach( (string k, JsonElement el) in externalValues ) {
				this._values[ k ] = el;
			}
			foreach( (string k, (JsonElement? Element, long Version) dirty) in this._dirtyChanges ) {
				if( dirty.Element is { } el ) {
					this._values[ k ] = el;
				} else {
					this._values.Remove( k );
				}
			}
		}
	}

	private void ClearFlushedDirty( long snapVersion )
	{
		lock( this._gate ) {
			foreach( string k in this._dirtyChanges.Where( kv => kv.Value.Version <= snapVersion ).Select( kv => kv.Key ).ToArray() ) {
				this._dirtyChanges.Remove( k );
			}
		}
	}

	private static void ReleaseMutexSafe( Mutex? mutex, bool owned )
	{
		if( mutex is null || !owned ) {
			return;
		}
		try {
			mutex.ReleaseMutex();
		} catch( ApplicationException ) {
		}
	}

	private WriteOutcome RecordUnreadableProtectionError()
	{
		string msg = $"Settings file '{this.FilePath}' is unreadable and could not be backed up; refusing to overwrite.";
		bool firstRecord = Interlocked.Exchange( ref this._unreadableErrorRecorded, 1 ) == 0;
		if( firstRecord ) {
			this.RecordError( msg );
		}
		return new WriteOutcome( msg, null, ShouldNotify: firstRecord );
	}

	private WriteOutcome WritePayloadSync( byte[] payload )
	{
		try {
			AtomicFileStore.WriteAtomic( this.FilePath, payload, flushToDisk: true );
			return default;
		} catch( Exception e ) when( e is IOException or UnauthorizedAccessException ) {
			return new WriteOutcome( this.RecordWriteError( e ), e, ShouldNotify: true );
		}
	}

	private string RecordWriteError( Exception e )
		=> this.RecordError( $"Settings could not be saved to '{this.FilePath}': {e.Message}", e );

	private string RecordError( string msg, Exception? ex = null )
	{
		lock( this._gate ) {
			this._errors.Add( msg );
		}
		if( ex is not null ) {
			HackLogger.Error( "Settings", msg, ex );
		} else {
			HackLogger.Warn( "Settings", msg );
		}
		return msg;
	}
}