using System.Collections.Frozen;
using System.Text.RegularExpressions;

using HackPDM.Core.Configuration;
using HackPDM.Core.Credentials;
using HackPDM.Core.Odoo.Models;
using HackPDM.Core.Pdm;

namespace HackPDM.Core.Odoo;

/// <summary>Connection settings backed by local JSON settings and the OS credential store.</summary>
public sealed class OdooConnectionSettings( ISettingsProvider? settings )
{
	private ISettingsProvider? _settings = settings;
	private string? _user;
	private string? _pass;
	private string? _address;
	private string? _port;
	private string? _db;
	private bool? _useHttps;
	private string? _url;
	private string? _credentialTarget;

	public ISettingsProvider? Settings
	{
		get => _settings;
		set
		{
			if( ReferenceEquals( _settings, value ) )
				return;
			_settings = value;
			_user = null;
			_pass = null;
			_address = null;
			_port = null;
			_db = null;
			_useHttps = null;
			_url = null;
			_credentialTarget = null;
		}
	}

	public string? OdooUser
	{
		get
		{
			if( !string.IsNullOrEmpty( _user ) )
				return _user;
			var cm = CrossPlatformCredentialManager.ReadCredential( OdooCredentialTarget ?? PdmConstants.DefaultOdooCredentials );
			return _user = cm?.UserName;
		}
		set => _user = value;
	}

	public string? OdooPass
	{
		get
		{
			if( _pass is not null )
				return _pass;
			var cm = CrossPlatformCredentialManager.ReadCredential( OdooCredentialTarget ?? PdmConstants.DefaultOdooCredentials );
			return _pass = cm?.Password;
		}
		set => _pass = value;
	}

	public bool SaveCredentials()
		=> SaveCredentials( OdooUser, OdooPass, OdooCredentialTarget );

	public static bool SaveCredentials( string? username, string? password, string? credentialName = null )
	{
		if( string.IsNullOrEmpty( password ) || string.IsNullOrEmpty( username ) )
			return false;
		CrossPlatformCredentialManager.WriteCredential(
			credentialName ?? PdmConstants.DefaultOdooCredentials,
			username,
			password );
		return true;
	}

	public string? OdooAddress
	{
		get => _address ??= _settings?.Get<string>( nameof( OdooAddress ) );
		set
		{
			_address = value;
			_url = null;
			_settings?.Set( nameof( OdooAddress ), value );
		}
	}

	public string? OdooPort
	{
		get => _port ??= _settings?.Get<string>( nameof( OdooPort ) );
		set
		{
			_port = value;
			_url = null;
			_settings?.Set( nameof( OdooPort ), value );
		}
	}

	public string? OdooDb
	{
		get => _db ??= _settings?.Get<string>( nameof( OdooDb ) );
		set
		{
			_db = value;
			_settings?.Set( nameof( OdooDb ), value );
		}
	}

	public bool OdooUseHttps
	{
		get => _useHttps ??= _settings?.Get( nameof( OdooUseHttps ), true ) ?? true;
		set
		{
			_useHttps = value;
			_url = null;
			_settings?.Set( nameof( OdooUseHttps ), value );
		}
	}

	public string? OdooUrl
	{
		get => _url ??= OdooEndpoint.BuildUrl( OdooAddress, OdooPort, OdooUseHttps );
		set => _url = value;
	}

	public string? OdooCredentialTarget
	{
		get => _credentialTarget ??= _settings?.Get( nameof( OdooCredentialTarget ), PdmConstants.DefaultOdooCredentials );
		set
		{
			if( !string.Equals( _credentialTarget, value, StringComparison.Ordinal ) )
			{
				_user = null;
				_pass = null;
			}
			_credentialTarget = value;
			_settings?.Set( nameof( OdooCredentialTarget ), value );
		}
	}

	internal void ApplyBatch(
		string? address,
		string? port,
		string? db,
		bool? useHttps,
		string? credentialTarget,
		List<KeyValuePair<string, object?>> batch )
	{
		if( address is not null )
		{
			_address = address;
			_url = null;
			batch.Add( new( nameof( OdooAddress ), address ) );
		}
		if( port is not null )
		{
			_port = port;
			_url = null;
			batch.Add( new( nameof( OdooPort ), port ) );
		}
		if( db is not null )
		{
			_db = db;
			batch.Add( new( nameof( OdooDb ), db ) );
		}
		if( useHttps is bool https )
		{
			_useHttps = https;
			_url = null;
			batch.Add( new( nameof( OdooUseHttps ), https ) );
		}
		if( credentialTarget is not null )
		{
			if( !string.Equals( _credentialTarget, credentialTarget, StringComparison.Ordinal ) )
			{
				_user = null;
				_pass = null;
			}
			_credentialTarget = credentialTarget;
			batch.Add( new( nameof( OdooCredentialTarget ), credentialTarget ) );
		}
	}
}

/// <summary>Immutable reference data read from Odoo after login.</summary>
public sealed record OdooLookupCache
{
	public const int DefaultBatchSize = 50;
	public const int DefaultConcurrency = 2;

	public static OdooLookupCache Empty { get; } = new();

	public HpNode[]? HpNodes { get; init; }
	public HpNode? MyNode { get; init; }
	public HpDirectory? HpDirectoryRoot { get; init; }
	public HpUser[]? HpUsers { get; init; }
	public HpProperty[]? HpProperties { get; init; }
	public HpType[]? HpTypes { get; init; }
	public HpCategory[]? HpCategories { get; init; }
	public HpEntryNameFilter[]? HpEntryNameFilters { get; init; }
	public HpSetting[]? HpSettings { get; init; }

	public bool? RestrictTypes { get; init; }
	public bool? RestrictProperties { get; init; }
	public string? SwApi { get; init; }
	public int? MaxBatchSize { get; init; }
	public int? MaxConcurrency { get; init; }

	public int DownloadBatchSize => MaxBatchSize is > 0 and int size ? size : DefaultBatchSize;
	public int ConcurrencySize => MaxConcurrency is > 0 and int count ? count : DefaultConcurrency;

	public string[] EntryFilterPatterns { get; init; } = [];
	public Regex? EntryFilterRegex { get; init; }
	public Dictionary<string, HpType> ExtToType { get; init; } = [];
	public Dictionary<string, HpCategory> ExtToCat { get; init; } = [];
	public Dictionary<string, HpProperty> ExtToProp { get; init; } = new( StringComparer.OrdinalIgnoreCase );
	public Dictionary<int, HpProperty> IdToProp { get; init; } = [];
	public Dictionary<int, HpUser> IdToUser { get; init; } = [];
	public FrozenDictionary<string, HpCategory> NameToCategory { get; init; } = FrozenDictionary<string, HpCategory>.Empty;
	internal string? SettingsError { get; init; }

	public static Task<OdooLookupCache> LoadAsync() => LoadAsync( progress: null, CancellationToken.None );

	public static Task<OdooLookupCache> LoadAsync( CancellationToken token ) => LoadAsync( progress: null, token );

	public static async Task<OdooLookupCache> LoadAsync( IProgress<string>? progress, CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		string machine = Environment.MachineName.ToLowerInvariant();
		HpNode[]? nodes = null;
		HpNode? myNode = null;
		HpDirectory? root = null;
		HpUser[]? users = null;
		HpProperty[]? properties = null;
		HpType[]? types = null;
		HpCategory[]? categories = null;
		HpEntryNameFilter[]? filters = null;
		HpSetting[]? settings = null;
		bool nodesRead = false;
		bool settingsRead = false;
		string? settingsError = null;

		progress?.Report( "Loading workspace metadata (nodes, users, types, settings)…" );
		await Task.WhenAll(
			Load<HpNode>( value =>
			{
				nodes = value;
				nodesRead = true;
			}, token ),
			TryAsync( async () =>
			{
				Result<HpDirectory[]> res = await Repository<HpDirectory>.ReadAsync( [ 1 ], token: token ).ConfigureAwait( false );
				if( res.Ok )
					root = res.Value?.FirstOrDefault();
				else
					HackLogger.Warn( "OdooLookup", $"Failed loading {HpDirectory.ModelName}(1): {res.Error}" );
			}, token ),
			Load<HpUser>( value => users = value, token ),
			Load<HpProperty>( value => properties = value, token ),
			Load<HpType>( value => types = value, token ),
			Load<HpCategory>( value => categories = value, token ),
			Load<HpEntryNameFilter>( value => filters = value, token ),
			TryAsync(
				async () =>
				{
					Result<HpSetting[]> res = await Repository<HpSetting>.SearchReadAsync( token: token ).ConfigureAwait( false );
					if( res.Ok )
					{
						settings = res.Value;
						settingsRead = true;
					}
					else
					{
						settingsError = res.Error ?? $"failed reading {HpSetting.ModelName}";
						HackLogger.Error( "OdooLookup", $"Failed loading {HpSetting.ModelName}: {settingsError}" );
					}
				},
				token,
				onException: ex => settingsError = ex.Message ) ).ConfigureAwait( false );

		token.ThrowIfCancellationRequested();
		myNode = nodes?.FirstOrDefault( node => string.Equals( node.name, machine, StringComparison.OrdinalIgnoreCase ) );
		if( myNode is null && nodesRead )
		{
			progress?.Report( $"Registering workstation node '{machine}'…" );
			await TryAsync( async () =>
			{
				HpNode created = new() { name = machine };
				int createdId = await created.CreateAsync( token: token ).ConfigureAwait( false );
				if( createdId != 0 )
					myNode = await HpNode.GetRecordByIdAsync( createdId, token: token ).ConfigureAwait( false );
			}, token ).ConfigureAwait( false );
		}

		HpSetting? Setting( string name ) => settings?.FirstOrDefault( s => s.name == name );
		Dictionary<int, HpCategory> categoryById = MapBy( categories, c => c.id ?? 0 );
		Dictionary<string, HpCategory> nameToCategory = MapBy( categories, c => c.name );

		Dictionary<string, HpType> extToType = new( StringComparer.OrdinalIgnoreCase );
		Dictionary<string, HpCategory> extToCat = new( StringComparer.OrdinalIgnoreCase );
		if( types is not null )
		{
			foreach( HpType t in types )
			{
				if( Extension( t.file_ext ) is not { } ext )
					continue;
				extToType.TryAdd( ext, t );
				if( t.cat_id?.id is int catId && categoryById.TryGetValue( catId, out HpCategory? cat ) )
					extToCat.TryAdd( ext, cat );
			}
		}

		string[] patterns = [ .. filters?.Select( f => f.name_regex ).OfType<string>() ?? [] ];
		Regex? compiledFilter = BuildFilterRegex( patterns );

		return new OdooLookupCache
		{
			HpNodes = nodes,
			MyNode = myNode,
			HpDirectoryRoot = root,
			HpUsers = users,
			HpProperties = properties,
			HpTypes = types,
			HpCategories = categories,
			HpEntryNameFilters = filters,
			HpSettings = settingsRead ? settings ?? [] : null,
			SettingsError = settingsError,
			RestrictTypes = !settingsRead ? null : Setting( PdmConstants.RestrictTypesKey )?.bool_value ?? true,
			RestrictProperties = !settingsRead ? null : Setting( PdmConstants.RestrictPropKey )?.bool_value ?? true,
			SwApi = !settingsRead ? null : Setting( PdmConstants.SwKeyName )?.char_value ?? "",
			MaxBatchSize = Setting( "max_batch_size" )?.int_value,
			MaxConcurrency = Setting( "max_concurrency" )?.int_value,
			EntryFilterPatterns = patterns,
			EntryFilterRegex = compiledFilter,
			IdToUser = MapBy( users, u => u.id ?? 0 ),
			ExtToProp = MapBy( properties, p => p.name ?? "", StringComparer.OrdinalIgnoreCase ),
			IdToProp = MapBy( properties, p => p.id ?? 0 ),
			ExtToType = extToType,
			ExtToCat = extToCat,
			NameToCategory = nameToCategory.ToFrozenDictionary( StringComparer.Ordinal ),
		};
	}

	/// <summary>Reads every <typeparamref name="T"/> record and hands it to <paramref name="assign"/>; a failure is logged as a warning.</summary>
	private static Task Load<T>( Action<T[]?> assign, CancellationToken token ) where T : HpRecord<T>, IOdooModel<T>, new()
		=> TryAsync( async () =>
		{
			Result<T[]> res = await Repository<T>.SearchReadAsync( token: token ).ConfigureAwait( false );
			if( res.Ok )
				assign( res.Value );
			else
				HackLogger.Warn( "OdooLookup", $"Failed loading {T.ModelName}: {res.Error}" );
		}, token );

	internal static Regex? BuildFilterRegex( string[]? patterns )
	{
		if( patterns is not { Length: > 0 } )
			return null;
		List<string>? valid = null;
		for( int i = 0; i < patterns.Length; i++ )
		{
			string pattern = patterns[ i ];
			if( string.IsNullOrEmpty( pattern ) )
				continue;
			try
			{
				_ = new Regex( pattern, RegexOptions.IgnoreCase );
				( valid ??= new( patterns.Length ) ).Add( $"(?:{pattern})" );
			}
			catch( ArgumentException ex )
			{
				HackLogger.Warn( "OdooLookup", $"Ignoring invalid entry filter regex '{pattern}': {ex.Message}" );
			}
		}
		return valid is null
			? null
			: new Regex( string.Join( "|", valid ), RegexOptions.IgnoreCase | RegexOptions.Compiled );
	}

	private static async Task TryAsync( Func<Task> action, CancellationToken token, Action<Exception>? onException = null )
	{
		try
		{
			await action().ConfigureAwait( false );
		}
		catch( OperationCanceledException ) when( token.IsCancellationRequested )
		{
			throw;
		}
		catch( Exception ex )
		{
			onException?.Invoke( ex );
			HackLogger.Warn( "OdooLookup", $"Reference lookup failed: {ex.Message}", ex );
		}
	}

	private static Dictionary<TKey, TValue> MapBy<TValue, TKey>(
		IEnumerable<TValue>? records,
		Func<TValue, TKey?> key,
		IEqualityComparer<TKey>? comparer = null )
		where TKey : notnull
	{
		Dictionary<TKey, TValue> map = new( comparer );
		foreach( TValue record in records ?? [] )
		{
			if( key( record ) is { } k )
				map.TryAdd( k, record );
		}
		return map;
	}

	private static string? Extension( string? fileExt )
	{
		if( string.IsNullOrWhiteSpace( fileExt ) )
			return null;
		string trimmed = fileExt.Trim().TrimStart( '.' );
		return trimmed.Length == 0 ? null : $".{trimmed.ToLowerInvariant()}";
	}
}

/// <summary>Process-wide Odoo session: connection settings, logged-in user id, and reference lookup cache.</summary>
public sealed class OdooDefaults
{
	public static OdooDefaults Instance { get; set; } = new();

	public OdooConnectionSettings Connection { get; }
	public OdooLookupCache Lookups { get; set; } = OdooLookupCache.Empty;

	public OdooDefaults() => Connection = new OdooConnectionSettings( null );

	public OdooDefaults( ISettingsProvider settingsProvider )
	{
		Connection = new OdooConnectionSettings( settingsProvider );
		if( Instance is not null )
		{
			Instance.Settings = settingsProvider;
			return;
		}
		Instance = this;
	}

	public ISettingsProvider? Settings { get => Connection.Settings; set => Connection.Settings = value; }
	public string? OdooUser { get => Connection.OdooUser; set => Connection.OdooUser = value; }
	public string? OdooPass { get => Connection.OdooPass; set => Connection.OdooPass = value; }
	public string? OdooAddress { get => Connection.OdooAddress; set => Connection.OdooAddress = value; }
	public string? OdooPort { get => Connection.OdooPort; set => Connection.OdooPort = value; }
	public string? OdooDb { get => Connection.OdooDb; set => Connection.OdooDb = value; }
	public string? OdooUrl { get => Connection.OdooUrl; set => Connection.OdooUrl = value; }
	public bool OdooUseHttps { get => Connection.OdooUseHttps; set => Connection.OdooUseHttps = value; }
	public string? OdooCredentialTarget { get => Connection.OdooCredentialTarget; set => Connection.OdooCredentialTarget = value; }

	public bool SaveCredentials() => Connection.SaveCredentials();

	private readonly SemaphoreSlim _loginGate = new( 1, 1 );

	public int OdooId { get; set; }
	public string? LoginError { get; private set; }

	public ValueTask InitializeLoginAsync( CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		if( OdooId != 0 )
			return ValueTask.CompletedTask;
		return InitializeLoginSlowAsync( token );
	}

	private async ValueTask InitializeLoginSlowAsync( CancellationToken token )
	{
		await _loginGate.WaitAsync( token ).ConfigureAwait( false );
		try
		{
			if( OdooId != 0 )
				return;
			Result<int> login = await OdooRpc.LoginAsync( 7000, token ).ConfigureAwait( false );
			LoginError = login.Error;
			OdooId = login.ValueOr( 0 );
		}
		finally
		{
			_loginGate.Release();
		}
	}

	public Task InitializeAsync() => InitializeAsync( progress: null, CancellationToken.None );

	public Task InitializeAsync( CancellationToken token ) => InitializeAsync( progress: null, token );

	public async Task InitializeAsync( IProgress<string>? progress, CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		progress?.Report( "Signing in to Odoo…" );
		await InitializeLoginAsync( token ).ConfigureAwait( false );
		if( OdooId == 0 )
			throw new Exception( $"login failed: {LoginError ?? "no user id"}" );
		OdooLookupCache lookups = await OdooLookupCache.LoadAsync( progress, token ).ConfigureAwait( false );
		if( lookups.HpSettings is null )
		{
			OdooId = 0;
			Lookups = OdooLookupCache.Empty;
			LoginError = lookups.SettingsError ?? "could not load server settings";
			throw new InvalidOperationException( $"settings load failed: {LoginError}" );
		}
		Lookups = lookups;
	}

	public HpNode? MyNode => Lookups.MyNode;
	public HpDirectory? HpDirectoryRoot => Lookups.HpDirectoryRoot;
	public FrozenDictionary<string, HpCategory> NameToCategory => Lookups.NameToCategory;
	public int DownloadBatchSize => Lookups.DownloadBatchSize;
	public int ConcurrencySize => Lookups.ConcurrencySize;
	public HpSetting[]? HpSettings => Lookups.HpSettings;
	public string? SwApi => Lookups.SwApi;
	public bool? RestrictProperties => Lookups.RestrictProperties;
	public bool? RestrictTypes => Lookups.RestrictTypes;
	public HpEntryNameFilter[]? HpEntryNameFilters => Lookups.HpEntryNameFilters;
	public HpCategory[]? HpCategories => Lookups.HpCategories;
	public HpType[]? HpTypes => Lookups.HpTypes;
	public HpProperty[]? HpProperties => Lookups.HpProperties;
	public HpNode[]? HpNodes => Lookups.HpNodes;
	public HpUser[]? HpUsers => Lookups.HpUsers;
	public Dictionary<string, HpType> ExtToType => Lookups.ExtToType;
	public Dictionary<string, HpCategory> ExtToCat => Lookups.ExtToCat;
	public Dictionary<string, HpProperty> ExtToProp => Lookups.ExtToProp;
	public Dictionary<int, HpProperty> IdToProp => Lookups.IdToProp;
	public Dictionary<int, HpUser> IdToUser => Lookups.IdToUser;
}
