using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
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
		lock( _gate )
		{
			if( !_values.TryGetValue( key, out JsonElement value ) || value.ValueKind == JsonValueKind.Null )
				return defaultValue;

			if( typeof( T ) == typeof( JsonElement ) )
			{
				JsonElement cloned = value.Clone();
				return Unsafe.As<JsonElement, T>( ref cloned );
			}
			if( typeof( T ) == typeof( JsonElement? ) )
			{
				JsonElement? cloned = value.Clone();
				return Unsafe.As<JsonElement?, T?>( ref cloned );
			}
			if( typeof( T ) == typeof( string ) )
			{
				if( value.ValueKind != JsonValueKind.String )
					return defaultValue;
				string? s = value.GetString();
				return Unsafe.As<string?, T?>( ref s );
			}
			if( typeof( T ) == typeof( bool ) || typeof( T ) == typeof( bool? ) )
				return value.ValueKind is JsonValueKind.True or JsonValueKind.False ? FromValue<T, bool>( value.ValueKind == JsonValueKind.True ) : defaultValue;
			if( typeof( T ) == typeof( int ) || typeof( T ) == typeof( int? ) )
				return value.ValueKind == JsonValueKind.Number && value.TryGetInt32( out int i ) ? FromValue<T, int>( i ) : defaultValue;
			if( typeof( T ) == typeof( long ) || typeof( T ) == typeof( long? ) )
				return value.ValueKind == JsonValueKind.Number && value.TryGetInt64( out long l ) ? FromValue<T, long>( l ) : defaultValue;
			if( typeof( T ) == typeof( float ) || typeof( T ) == typeof( float? ) )
				return value.ValueKind == JsonValueKind.Number && value.TryGetSingle( out float f ) ? FromValue<T, float>( f ) : defaultValue;
			if( typeof( T ) == typeof( double ) || typeof( T ) == typeof( double? ) )
				return value.ValueKind == JsonValueKind.Number && value.TryGetDouble( out double d ) ? FromValue<T, double>( d ) : defaultValue;
			if( typeof( T ) == typeof( decimal ) || typeof( T ) == typeof( decimal? ) )
				return value.ValueKind == JsonValueKind.Number && value.TryGetDecimal( out decimal m ) ? FromValue<T, decimal>( m ) : defaultValue;

			try
			{
				if( typeof( T ) == typeof( AppUiConfig ) )
				{
					AppUiConfig? ui = JsonSerializer.Deserialize( value, AppUiConfigJsonContext.Default.AppUiConfig );
					return Unsafe.As<AppUiConfig?, T?>( ref ui );
				}
				if( AppSettingsJsonContext.Default.GetTypeInfo( typeof( T ) ) is JsonTypeInfo<T> typeInfo )
					return JsonSerializer.Deserialize( value, typeInfo );
				return defaultValue;
			}
			catch( Exception e ) when( e is JsonException or NotSupportedException or InvalidOperationException )
			{
				return defaultValue;
			}
		}
	}

	public void Set<T>( string key, T value )
	{
		if( value is null || ( value is JsonElement je && je.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ) )
		{
			Remove( key );
			return;
		}
		JsonElement element = SerializeToJsonElement( value );
		long version;
		lock( _gate )
		{
			_values[ key ] = element;
			version = ++_stateVersion;
			_dirtyChanges[ key ] = ( element, version );
		}
		string? error = WriteSnapshot( version );
		if( error is not null )
			ErrorOccurred?.Invoke( error );
	}

	public void SetMany( IEnumerable<KeyValuePair<string, object?>> values )
	{
		ArgumentNullException.ThrowIfNull( values );
		List<(string Key, JsonElement? Element)> updates = PrepareBatchUpdates( values );
		if( updates.Count == 0 )
			return;
		long version = 0;
		bool changed = false;
		lock( _gate )
		{
			if( ApplyBatchUpdatesLocked( updates ) )
			{
				version = ++_stateVersion;
				for( int i = 0; i < updates.Count; i++ )
				{
					var (k, el) = updates[ i ];
					_dirtyChanges[ k ] = ( el, version );
				}
				changed = true;
			}
		}
		if( !changed )
			return;
		string? error = WriteSnapshot( version );
		if( error is not null )
			ErrorOccurred?.Invoke( error );
	}

	public bool Contains( string key )
	{
		lock( _gate )
			return _values.ContainsKey( key );
	}

	public void Remove( string key )
	{
		long version = 0;
		bool removed = false;
		lock( _gate )
		{
			if( _values.Remove( key ) )
			{
				version = ++_stateVersion;
				_dirtyChanges[ key ] = ( null, version );
				removed = true;
			}
		}
		if( !removed )
			return;
		string? error = WriteSnapshot( version );
		if( error is not null )
			ErrorOccurred?.Invoke( error );
	}

	public int ImportMissing( IEnumerable<KeyValuePair<string, object?>> values )
	{
		int added = 0;
		long version = 0;
		lock( _gate )
		{
			List<(string Key, JsonElement Element)>? addedPairs = null;
			foreach( var (key, value) in values )
			{
				if( value is null || _values.ContainsKey( key ) )
					continue;
				if( TryToJsonElement( value, out JsonElement element ) )
				{
					_values[ key ] = element;
					( addedPairs ??= [] ).Add( ( key, element ) );
					added++;
				}
			}
			if( added > 0 )
			{
				version = ++_stateVersion;
				foreach( var (k, el) in addedPairs! )
					_dirtyChanges[ k ] = ( el, version );
			}
		}
		if( added > 0 && WriteSnapshot( version ) is { } error )
			ErrorOccurred?.Invoke( error );
		return added;
	}

	/// <summary>Returns <paramref name="value"/> as <typeparamref name="T"/>, which is either <typeparamref name="TValue"/> or its nullable form.</summary>
	private static T? FromValue<T, TValue>( TValue value ) where TValue : struct
	{
		if( typeof( T ) == typeof( TValue ) )
			return Unsafe.As<TValue, T>( ref value );
		TValue? nullable = value;
		return Unsafe.As<TValue?, T?>( ref nullable );
	}

	private static JsonElement SerializeToJsonElement<T>( T value )
	{
		if( TryToJsonElement( value!, out JsonElement element ) )
			return element;
		if( AppSettingsJsonContext.Default.GetTypeInfo( typeof( T ) ) is not JsonTypeInfo<T> typeInfo )
			throw new NotSupportedException( $"Settings type '{typeof( T ).Name}' is not supported without reflection." );
		return JsonSerializer.SerializeToElement( value, typeInfo );
	}

	private static List<(string Key, JsonElement? Element)> PrepareBatchUpdates( IEnumerable<KeyValuePair<string, object?>> values )
	{
		List<(string Key, JsonElement? Element)> updates = [];
		foreach( var (key, value) in values )
		{
			if( value is null || ( value is JsonElement je && je.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ) )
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
		for( int i = 0; i < updates.Count; i++ )
		{
			var (key, element) = updates[ i ];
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
		switch( value )
		{
			case JsonElement je:
				if( je.ValueKind == JsonValueKind.Undefined )
				{
					element = default;
					return false;
				}
				element = je.Clone();
				return true;
			case float f when !float.IsFinite( f ):
			case double d when !double.IsFinite( d ):
				element = default;
				return false;
			case AppUiConfig ui:
				element = JsonSerializer.SerializeToElement( ui, AppUiConfigJsonContext.Default.AppUiConfig );
				return true;
		}
		// Every other supported value (primitives, DateTime/Offset, Guid, string[], Dictionary<string, string>) is in the source-generated context.
		if( AppSettingsJsonContext.Default.GetTypeInfo( value.GetType() ) is { } typeInfo )
		{
			element = JsonSerializer.SerializeToElement( value, typeInfo );
			return true;
		}
		element = default;
		return false;
	}

	private static Dictionary<string, JsonElement> Load(
		string filePath,
		List<string> errors,
		out bool writeProtected,
		out FileStamp diskStamp )
	{
		writeProtected = false;
		diskStamp = GetFileStamp( filePath );
		try
		{
			if( File.Exists( filePath ) )
			{
				using FileStream stream = File.OpenRead( filePath );
				using JsonDocument doc = JsonDocument.Parse( stream );
				if( doc.RootElement.ValueKind != JsonValueKind.Object )
					throw new JsonException( $"Expected JSON object root, found {doc.RootElement.ValueKind}." );

				Dictionary<string, JsonElement> values = new( StringComparer.Ordinal );
				foreach( JsonProperty prop in doc.RootElement.EnumerateObject() )
					values[ prop.Name ] = prop.Value.Clone();
				return values;
			}
		}
		catch( Exception e ) when( e is JsonException or IOException or UnauthorizedAccessException )
		{
			string msg = $"Settings file '{filePath}' could not be read ({e.Message}); starting with defaults.";
			errors.Add( msg );
			HackLogger.Warn( "Settings", msg, e );
			bool backedUp = TryBackUp( filePath ) || HasUnreadableBackup( filePath );
			if( !backedUp && File.Exists( filePath ) )
			{
				writeProtected = true;
				HackLogger.Warn( "Settings", $"Protecting unreadable settings file '{filePath}' from overwrite because no backup could be created." );
			}
		}
		return new( StringComparer.Ordinal );
	}

	private static bool TryBackUp( string filePath )
	{
		try
		{
			string backupPath = $"{filePath}.unreadable-{DateTime.Now:yyyyMMdd-HHmmss}";
			if( File.Exists( backupPath ) )
				backupPath = $"{backupPath}-{Guid.NewGuid():N}";
			File.Copy( filePath, backupPath, overwrite: false );
			return true;
		}
		catch( Exception e ) when( e is IOException or UnauthorizedAccessException )
		{
			return false;
		}
	}

	private static bool HasUnreadableBackup( string filePath )
	{
		try
		{
			string? dir = Path.GetDirectoryName( filePath );
			string fileName = Path.GetFileName( filePath );
			if( string.IsNullOrEmpty( dir ) || !Directory.Exists( dir ) )
				return false;
			foreach( string _ in Directory.EnumerateFiles( dir, $"{fileName}.unreadable-*" ) )
				return true;
		}
		catch( Exception e ) when( e is IOException or UnauthorizedAccessException )
		{
		}
		return false;
	}

	private static FileStamp GetFileStamp( string filePath )
	{
		try
		{
			FileInfo info = new( filePath );
			return info.Exists
				? new FileStamp( true, info.Length, info.LastWriteTimeUtc.Ticks )
				: default;
		}
		catch( Exception e ) when( e is IOException or UnauthorizedAccessException )
		{
			return default;
		}
	}

	private static bool TryReadExternalValues(
		string filePath,
		out Dictionary<string, JsonElement>? values,
		out Exception? ioError,
		out bool isCorruptJson )
	{
		values = null;
		ioError = null;
		isCorruptJson = false;
		try
		{
			using FileStream stream = File.OpenRead( filePath );
			using JsonDocument doc = JsonDocument.Parse( stream );
			if( doc.RootElement.ValueKind != JsonValueKind.Object )
			{
				isCorruptJson = true;
				return false;
			}
			Dictionary<string, JsonElement> parsed = new( StringComparer.Ordinal );
			foreach( JsonProperty prop in doc.RootElement.EnumerateObject() )
				parsed[ prop.Name ] = prop.Value.Clone();
			values = parsed;
			return true;
		}
		catch( JsonException )
		{
			isCorruptJson = true;
			return false;
		}
		catch( Exception e ) when( e is IOException or UnauthorizedAccessException )
		{
			ioError = e;
			return false;
		}
	}

	private (long Version, byte[] Payload) SnapshotCurrentLocked()
	{
		long version = _stateVersion;
		string[] keys = new string[ _values.Count ];
		_values.Keys.CopyTo( keys, 0 );
		Array.Sort( keys, StringComparer.Ordinal );
		using MemoryStream memory = new( Math.Max( 256, keys.Length * 48 ) );
		using( Utf8JsonWriter writer = new( memory, IndentedWriterOptions ) )
		{
			writer.WriteStartObject();
			for( int i = 0; i < keys.Length; i++ )
			{
				string k = keys[ i ];
				writer.WritePropertyName( k );
				_values[ k ].WriteTo( writer );
			}
			writer.WriteEndObject();
		}
		return ( version, memory.ToArray() );
	}

	private static string GetCanonicalPath( string filePath )
	{
		try
		{
			return Path.GetFullPath( filePath );
		}
		catch( Exception )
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
			string normalized = OperatingSystem.IsWindows()
				? canonicalPath.ToUpperInvariant()
				: canonicalPath;
			byte[] hashBytes = SHA256.HashData( Encoding.UTF8.GetBytes( normalized ) );
			string hash = Convert.ToHexString( hashBytes );
			string mutexName = OperatingSystem.IsWindows()
				? $"Local\\HackPDM_Settings_{hash}"
				: $"HackPDM_Settings_{hash}";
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
				FileStamp currentStamp = GetFileStamp( FilePath );
				long currentEpoch = Volatile.Read( ref _syncState.WriteEpoch );
				if( currentStamp.Exists && ( currentStamp != _lastDiskStamp || currentEpoch != _lastSyncEpoch ) )
				{
					if( TryReadExternalValues( FilePath, out Dictionary<string, JsonElement>? externalValues, out Exception? ioError, out bool isCorruptJson ) )
					{
						lock( _gate )
						{
							_values.Clear();
							foreach( var (k, el) in externalValues! )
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
					else if( ioError is not null )
					{
						return RecordWriteError( ioError );
					}
					else if( isCorruptJson && !TryBackUp( FilePath ) && !HasUnreadableBackup( FilePath ) )
					{
						_unreadableFileProtected = true;
						return RecordUnreadableProtectionError();
					}
				}

				long snapVersion;
				byte[] payload;
				lock( _gate )
					(snapVersion, payload) = SnapshotCurrentLocked();

				string? error = WritePayloadSync( payload );
				if( error is null )
				{
					_lastDiskStamp = GetFileStamp( FilePath );
					_lastSyncEpoch = Interlocked.Increment( ref _syncState.WriteEpoch );
					_writtenVersion = snapVersion;
					lock( _gate )
					{
						if( _dirtyChanges.Count > 0 )
						{
							List<string>? cleared = null;
							foreach( var (k, dirty) in _dirtyChanges )
							{
								if( dirty.Version <= snapVersion )
									( cleared ??= [] ).Add( k );
							}
							if( cleared is not null )
							{
								foreach( string k in cleared )
									_dirtyChanges.Remove( k );
							}
						}
					}
				}
				return error;
			}
			finally
			{
				if( crossProcessMutex is not null && mutexOwned )
				{
					try
					{
						crossProcessMutex.ReleaseMutex();
					}
					catch( ApplicationException )
					{
					}
				}
			}
		}
		finally
		{
			_syncState.Gate.Release();
		}
	}

	private string? RecordUnreadableProtectionError()
	{
		if( Interlocked.Exchange( ref _unreadableErrorRecorded, 1 ) != 0 )
			return null;
		string msg = $"Settings file '{FilePath}' is unreadable and could not be backed up; refusing to overwrite.";
		lock( _gate )
			_errors.Add( msg );
		HackLogger.Warn( "Settings", msg );
		return msg;
	}

	private string? WritePayloadSync( byte[] payload )
	{
		if( _unreadableFileProtected && File.Exists( FilePath ) )
			return RecordUnreadableProtectionError();
		try
		{
			if( Path.GetDirectoryName( FilePath ) is { Length: > 0 } dir )
				Directory.CreateDirectory( dir );
			FileOps.WriteAtomic( FilePath, payload, flushToDisk: true );
			return null;
		}
		catch( Exception e ) when( e is IOException or UnauthorizedAccessException )
		{
			return RecordWriteError( e );
		}
	}

	private string RecordWriteError( Exception e )
	{
		string msg = $"Settings could not be saved to '{FilePath}': {e.Message}";
		lock( _gate )
			_errors.Add( msg );
		HackLogger.Error( "Settings", msg, e );
		return msg;
	}
}
