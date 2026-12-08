using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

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

	void SetMany( IEnumerable<KeyValuePair<string, object?>> values )
	{
		foreach( var (key, value) in values )
		{
			if( value is null )
				Remove( key );
			else
				Set( key, value );
		}
	}
}

/// <summary>Thread-safe JSON file settings store written atomically via a temp file.</summary>
public sealed class JsonFileSettingsProvider : ISettingsProvider
{
	private readonly record struct FileStamp( bool Exists, long Length, long LastWriteUtcTicks );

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
		FilePath = filePath;
		_canonicalPath = GetCanonicalPath( filePath );
		_syncState = FileSyncStates.GetOrAdd( _canonicalPath, static _ => new FileSyncState() );
		_syncState.Gate.Wait();
		try
		{
			Existed = File.Exists( filePath );
			_values = Load( filePath, _errors, out bool writeProtected, out FileStamp diskStamp );
			_unreadableFileProtected = writeProtected;
			_lastDiskStamp = diskStamp;
			_lastSyncEpoch = Volatile.Read( ref _syncState.WriteEpoch );
		}
		finally
		{
			_syncState.Gate.Release();
		}
	}

	public string FilePath { get; }
	public bool Existed { get; }
	public bool IsWriteProtected => _unreadableFileProtected;

	public IReadOnlyList<string> Errors
	{
		get
		{
			lock( _gate )
				return [ .. _errors ];
		}
	}

	public event Action<string>? ErrorOccurred;

	public T? Get<T>( string key, T? defaultValue = default )
	{
		JsonElement value;
		lock( _gate )
		{
			if( !_values.TryGetValue( key, out value ) || value.ValueKind == JsonValueKind.Null )
				return defaultValue;
		}
		if( ResolveTypeInfo( typeof( T ) ) is not JsonTypeInfo<T> typeInfo )
			return defaultValue;
		try
		{
			return JsonSerializer.Deserialize( value, typeInfo );
		}
		catch( Exception e ) when( e is JsonException or NotSupportedException or InvalidOperationException )
		{
			return defaultValue;
		}
	}

	public void Set<T>( string key, T value )
	{
		if( IsNullOrUndefined( value ) )
			Remove( key );
		else
			CommitBatch( [ ( key, SerializeToJsonElement( value ) ) ] );
	}

	public void SetMany( IEnumerable<KeyValuePair<string, object?>> values )
	{
		ArgumentNullException.ThrowIfNull( values );
		List<(string Key, JsonElement? Element)> updates = PrepareBatchUpdates( values );
		if( updates.Count > 0 )
			CommitBatch( updates );
	}

	public bool Contains( string key )
	{
		lock( _gate )
			return _values.ContainsKey( key );
	}

	public void Remove( string key ) => CommitBatch( [ ( key, null ) ] );

	public int ImportMissing( IEnumerable<KeyValuePair<string, object?>> values )
	{
		List<(string Key, JsonElement? Element)>? added = null;
		long version = 0;
		lock( _gate )
		{
			foreach( var (key, value) in values )
			{
				if( value is null || _values.ContainsKey( key ) || !TryToJsonElement( value, out JsonElement element ) )
					continue;
				_values[ key ] = element;
				( added ??= [] ).Add( ( key, element ) );
			}
			if( added is not null )
				version = RecordDirtyLocked( added );
		}
		if( version > 0 )
			FlushSnapshot( version );
		return added?.Count ?? 0;
	}

	private void CommitBatch( List<(string Key, JsonElement? Element)> updates )
	{
		long version = 0;
		lock( _gate )
		{
			if( ApplyBatchUpdatesLocked( updates ) )
				version = RecordDirtyLocked( updates );
		}
		if( version > 0 )
			FlushSnapshot( version );
	}

	private long RecordDirtyLocked( List<(string Key, JsonElement? Element)> updates )
	{
		long version = ++_stateVersion;
		foreach( var (k, el) in updates )
			_dirtyChanges[ k ] = ( el, version );
		return version;
	}

	private void FlushSnapshot( long version )
	{
		if( WriteSnapshot( version ) is { } error )
			ErrorOccurred?.Invoke( error );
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
		foreach( var (key, value) in values )
		{
			if( IsNullOrUndefined( value ) )
			{
				updates.Add( ( key, null ) );
				continue;
			}
			if( !TryToJsonElement( value, out JsonElement element ) )
				throw new NotSupportedException( $"Settings type '{value.GetType().Name}' is not supported without reflection." );
			updates.Add( ( key, element ) );
		}
		return updates;
	}

	private bool ApplyBatchUpdatesLocked( List<(string Key, JsonElement? Element)> updates )
	{
		bool changed = false;
		foreach( var (key, element) in updates )
		{
			if( element is { } value )
			{
				_values[ key ] = value;
				changed = true;
			}
			else if( _values.Remove( key ) )
			{
				changed = true;
			}
		}
		return changed;
	}

	private static bool TryToJsonElement( object value, out JsonElement element )
	{
		if( value is JsonElement je )
		{
			element = je.ValueKind == JsonValueKind.Undefined ? default : je.Clone();
			return je.ValueKind != JsonValueKind.Undefined;
		}
		if( ( value is float f && !float.IsFinite( f ) ) || ( value is double d && !double.IsFinite( d ) ) )
		{
			element = default;
			return false;
		}
		if( ResolveTypeInfo( value.GetType() ) is { } typeInfo )
		{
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
		if( File.Exists( filePath ) )
		{
			var (values, error, _) = ReadJsonObject( filePath );
			if( values is not null )
				return values;

			string msg = $"Settings file '{filePath}' could not be read ({error!.Message}); starting with defaults.";
			errors.Add( msg );
			HackLogger.Warn( "Settings", msg, error );
			if( !EnsureBackedUp( filePath ) && File.Exists( filePath ) )
			{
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
		try
		{
			FileInfo info = new( filePath );
			return info.Exists ? new FileStamp( true, info.Length, info.LastWriteTimeUtc.Ticks ) : default;
		}
		catch( Exception e ) when( e is IOException or UnauthorizedAccessException )
		{
			return default;
		}
	}

	private static (Dictionary<string, JsonElement>? Values, Exception? Error, bool IsCorruptJson) ReadJsonObject(
		string filePath )
	{
		try
		{
			using FileStream stream = File.OpenRead( filePath );
			using JsonDocument doc = JsonDocument.Parse( stream );
			if( doc.RootElement.ValueKind != JsonValueKind.Object )
				throw new JsonException( $"Expected JSON object root, found {doc.RootElement.ValueKind}." );

			Dictionary<string, JsonElement> parsed = new( StringComparer.Ordinal );
			foreach( JsonProperty prop in doc.RootElement.EnumerateObject() )
				parsed[ prop.Name ] = prop.Value.Clone();
			return ( parsed, null, false );
		}
		catch( JsonException e )
		{
			return ( null, e, true );
		}
		catch( Exception e ) when( e is IOException or UnauthorizedAccessException )
		{
			return ( null, e, false );
		}
	}

	private (long Version, byte[] Payload) SnapshotCurrentLocked()
	{
		string[] keys = [ .. _values.Keys ];
		Array.Sort( keys, StringComparer.Ordinal );
		using MemoryStream memory = new( Math.Max( 256, keys.Length * 48 ) );
		using( Utf8JsonWriter writer = new( memory, IndentedWriterOptions ) )
		{
			writer.WriteStartObject();
			foreach( string k in keys )
			{
				writer.WritePropertyName( k );
				_values[ k ].WriteTo( writer );
			}
			writer.WriteEndObject();
		}
		return ( _stateVersion, memory.ToArray() );
	}

	private static string GetCanonicalPath( string filePath )
	{
		try
		{
			return Path.GetFullPath( filePath );
		}
		catch
		{
			return filePath;
		}
	}

	private static Mutex? TryAcquireCrossProcessMutex( string canonicalPath, out bool owned, out Exception? timeoutError )
	{
		owned = false;
		timeoutError = null;
		Mutex? mutex = null;
		try
		{
			string normalized = OperatingSystem.IsWindows() ? canonicalPath.ToUpperInvariant() : canonicalPath;
			string hash = Convert.ToHexString( SHA256.HashData( Encoding.UTF8.GetBytes( normalized ) ) );
			string mutexName = OperatingSystem.IsWindows() ? $"Local\\HackPDM_Settings_{hash}" : $"HackPDM_Settings_{hash}";
			mutex = new Mutex( initiallyOwned: false, name: mutexName );
			try
			{
				owned = mutex.WaitOne( TimeSpan.FromSeconds( 30 ) );
			}
			catch( AbandonedMutexException )
			{
				owned = true;
			}
			if( !owned )
			{
				timeoutError = new TimeoutException( $"Timed out waiting for cross-process lock on settings file '{canonicalPath}'." );
				mutex.Dispose();
				return null;
			}
			return mutex;
		}
		catch( Exception e ) when( e is UnauthorizedAccessException or IOException or PlatformNotSupportedException )
		{
			mutex?.Dispose();
			owned = false;
			return null;
		}
	}

	private string? WriteSnapshot( long version )
	{
		_syncState.Gate.Wait();
		try
		{
			if( _writtenVersion >= version )
				return null;
			if( _unreadableFileProtected && File.Exists( FilePath ) )
				return RecordUnreadableProtectionError();

			using Mutex? crossProcessMutex = TryAcquireCrossProcessMutex( _canonicalPath, out bool mutexOwned, out Exception? lockTimeout );
			if( lockTimeout is not null )
				return RecordWriteError( lockTimeout );
			try
			{
				if( SyncExternalChanges() is { } syncError )
					return syncError;

				long snapVersion;
				byte[] payload;
				lock( _gate )
					( snapVersion, payload ) = SnapshotCurrentLocked();

				string? error = WritePayloadSync( payload );
				if( error is null )
				{
					_lastDiskStamp = GetFileStamp( FilePath );
					_lastSyncEpoch = Interlocked.Increment( ref _syncState.WriteEpoch );
					_writtenVersion = snapVersion;
					ClearFlushedDirty( snapVersion );
				}
				return error;
			}
			finally
			{
				ReleaseMutexSafe( crossProcessMutex, mutexOwned );
			}
		}
		finally
		{
			_syncState.Gate.Release();
		}
	}

	private string? SyncExternalChanges()
	{
		FileStamp currentStamp = GetFileStamp( FilePath );
		long currentEpoch = Volatile.Read( ref _syncState.WriteEpoch );
		if( !currentStamp.Exists || ( currentStamp == _lastDiskStamp && currentEpoch == _lastSyncEpoch ) )
			return null;

		var (externalValues, readError, isCorruptJson) = ReadJsonObject( FilePath );
		if( externalValues is not null )
		{
			MergeExternalLocked( externalValues );
			return null;
		}
		if( !isCorruptJson && readError is not null )
			return RecordWriteError( readError );
		if( isCorruptJson && !EnsureBackedUp( FilePath ) )
		{
			_unreadableFileProtected = true;
			return RecordUnreadableProtectionError();
		}
		return null;
	}

	private void MergeExternalLocked( Dictionary<string, JsonElement> externalValues )
	{
		lock( _gate )
		{
			_values.Clear();
			foreach( var (k, el) in externalValues )
				_values[ k ] = el;
			foreach( var (k, dirty) in _dirtyChanges )
			{
				if( dirty.Element is { } el )
					_values[ k ] = el;
				else
					_values.Remove( k );
			}
		}
	}

	private void ClearFlushedDirty( long snapVersion )
	{
		lock( _gate )
		{
			foreach( string k in _dirtyChanges.Where( kv => kv.Value.Version <= snapVersion ).Select( kv => kv.Key ).ToArray() )
				_dirtyChanges.Remove( k );
		}
	}

	private static void ReleaseMutexSafe( Mutex? mutex, bool owned )
	{
		if( mutex is null || !owned )
			return;
		try
		{
			mutex.ReleaseMutex();
		}
		catch( ApplicationException )
		{
		}
	}

	private string? RecordUnreadableProtectionError()
		=> Interlocked.Exchange( ref _unreadableErrorRecorded, 1 ) != 0
			? null
			: RecordError( $"Settings file '{FilePath}' is unreadable and could not be backed up; refusing to overwrite." );

	private string? WritePayloadSync( byte[] payload )
	{
		try
		{
			AtomicFileStore.WriteAtomic( FilePath, payload, flushToDisk: true );
			return null;
		}
		catch( Exception e ) when( e is IOException or UnauthorizedAccessException )
		{
			return RecordWriteError( e );
		}
	}

	private string RecordWriteError( Exception e )
		=> RecordError( $"Settings could not be saved to '{FilePath}': {e.Message}", e );

	private string RecordError( string msg, Exception? ex = null )
	{
		lock( _gate )
			_errors.Add( msg );
		if( ex is not null )
			HackLogger.Error( "Settings", msg, ex );
		else
			HackLogger.Warn( "Settings", msg );
		return msg;
	}
}
