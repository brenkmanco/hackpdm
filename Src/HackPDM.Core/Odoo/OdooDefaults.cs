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
	private string? _url;
	private string? _credentialTarget;
	private bool? _useHttps;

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
			_url = null;
			_credentialTarget = null;
			_useHttps = null;
		}
	}

	private (string? UserName, string? Password)? ReadCreds()
		=> CrossPlatformCredentialManager.ReadCredential( OdooCredentialTarget ?? PdmConstants.DefaultOdooCredentials );

	public string? OdooUser
	{
		get => !string.IsNullOrEmpty( _user ) ? _user : _user = ReadCreds()?.UserName;
		set => _user = value;
	}

	public string? OdooPass
	{
		get => _pass ??= ReadCreds()?.Password;
		set => _pass = value;
	}

	public bool SaveCredentials() => SaveCredentials( OdooUser, OdooPass, OdooCredentialTarget );

	public static bool SaveCredentials( string? username, string? password, string? credentialName = null )
	{
		if( string.IsNullOrEmpty( password ) || string.IsNullOrEmpty( username ) )
			return false;
		CrossPlatformCredentialManager.WriteCredential( credentialName ?? PdmConstants.DefaultOdooCredentials, username, password );
		return true;
	}

	private string? GetSetting( ref string? cache, string key, string? fallback = null )
		=> cache ??= fallback is null ? _settings?.Get<string>( key ) : _settings?.Get( key, fallback );

	private void ApplySetting<T>(
		ref T cache, T value, string key, bool clearUrl = false, List<KeyValuePair<string, object?>>? batch = null )
	{
		cache = value;
		if( clearUrl )
			_url = null;
		if( batch is not null )
			batch.Add( new( key, value ) );
		else
			_settings?.Set( key, value );
	}

	private void UpdateCredentialTarget( string? value, List<KeyValuePair<string, object?>>? batch = null )
	{
		if( !string.Equals( _credentialTarget, value, StringComparison.Ordinal ) )
			_user = _pass = null;
		ApplySetting( ref _credentialTarget, value, nameof( OdooCredentialTarget ), batch: batch );
	}

	public string? OdooAddress
	{
		get => GetSetting( ref _address, nameof( OdooAddress ) );
		set => ApplySetting( ref _address, value, nameof( OdooAddress ), clearUrl: true );
	}

	public string? OdooPort
	{
		get => GetSetting( ref _port, nameof( OdooPort ) );
		set => ApplySetting( ref _port, value, nameof( OdooPort ), clearUrl: true );
	}

	public string? OdooDb
	{
		get => GetSetting( ref _db, nameof( OdooDb ) );
		set => ApplySetting( ref _db, value, nameof( OdooDb ) );
	}

	public bool OdooUseHttps
	{
		get => _useHttps ??= _settings?.Get( nameof( OdooUseHttps ), true ) ?? true;
		set => ApplySetting( ref _useHttps, (bool?)value, nameof( OdooUseHttps ), clearUrl: true );
	}

	public string? OdooUrl
	{
		get => _url ??= OdooEndpoint.BuildUrl( OdooAddress, OdooPort, OdooUseHttps );
		set => _url = value;
	}

	public string? OdooCredentialTarget
	{
		get => GetSetting( ref _credentialTarget, nameof( OdooCredentialTarget ), PdmConstants.DefaultOdooCredentials );
		set => UpdateCredentialTarget( value );
	}

	internal void ApplyBatch(
		string? address, string? port, string? db, bool? useHttps, string? credentialTarget,
		List<KeyValuePair<string, object?>> batch )
	{
		if( address is not null )
			ApplySetting( ref _address, address, nameof( OdooAddress ), clearUrl: true, batch: batch );
		if( port is not null )
			ApplySetting( ref _port, port, nameof( OdooPort ), clearUrl: true, batch: batch );
		if( db is not null )
			ApplySetting( ref _db, db, nameof( OdooDb ), batch: batch );
		if( useHttps is bool https )
			ApplySetting( ref _useHttps, (bool?)https, nameof( OdooUseHttps ), clearUrl: true, batch: batch );
		if( credentialTarget is not null )
			UpdateCredentialTarget( credentialTarget, batch );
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
	public bool? EnforceSandboxIsolation { get; init; }
	public string? ProtocolVersion { get; init; }
	public string? ClientReleasesJson { get; init; }
	public string? SwApi { get; init; }
	public int? MaxBatchSize { get; init; }
	public int? MaxConcurrency { get; init; }

	public int DownloadBatchSize => this.MaxBatchSize is > 0 and int size ? size : DefaultBatchSize;
	public int ConcurrencySize => this.MaxConcurrency is > 0 and int count ? count : DefaultConcurrency;
	public bool IsSandboxIsolationEnforced => this.EnforceSandboxIsolation ?? true;

	public string[] EntryFilterPatterns
	{
		get;
		init
		{
			field = value ?? [];
			EntryFilterRegex = BuildFilterRegex( field );
		}
	} = [];
	public Regex? EntryFilterRegex { get; init; }
	public Dictionary<string, HpType> ExtToType { get; init; } = [];
	public Dictionary<string, HpCategory> ExtToCat { get; init; } = [];
	public Dictionary<string, HpProperty> ExtToProp { get; init; } = new( StringComparer.OrdinalIgnoreCase );
	public Dictionary<int, HpProperty> IdToProp { get; init; } = [];
	public Dictionary<int, HpUser> IdToUser { get; init; } = [];
	public FrozenDictionary<string, HpCategory> NameToCategory { get; init; } = FrozenDictionary<string, HpCategory>.Empty;
	internal string? SettingsError { get; init; }

	public static Task<OdooLookupCache> LoadAsync( CancellationToken token ) => LoadAsync( progress: null, token );

	public static async Task<OdooLookupCache> LoadAsync( IProgress<string>? progress = null, CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		string machine = Environment.MachineName.ToLowerInvariant();
		progress?.Report( "Loading workspace metadata (nodes, users, types, settings)…" );

		Task<Result<HpNode[]>> nodesTask = LoadAllAsync<HpNode>( token );
		Task<HpDirectory?> rootTask = LoadRootAsync( token );
		Task<Result<HpUser[]>> usersTask = LoadAllAsync<HpUser>( token );
		Task<Result<HpProperty[]>> propsTask = LoadAllAsync<HpProperty>( token );
		Task<Result<HpType[]>> typesTask = LoadAllAsync<HpType>( token );
		Task<Result<HpCategory[]>> catsTask = LoadAllAsync<HpCategory>( token );
		Task<Result<HpEntryNameFilter[]>> filtersTask = LoadAllAsync<HpEntryNameFilter>( token );
		Task<Result<HpSetting[]>> settingsTask = LoadAllAsync<HpSetting>( token, logAsError: true );

		await Task.WhenAll( nodesTask, rootTask, usersTask, propsTask, typesTask, catsTask, filtersTask, settingsTask ).ConfigureAwait( false );
		token.ThrowIfCancellationRequested();

		Result<HpNode[]> nodesRes = nodesTask.Result;
		HpNode[]? nodes = nodesRes.Ok ? nodesRes.Value : null;
		HpNode? myNode = await ResolveOrRegisterNodeAsync( nodes, nodesRes.Ok, machine, progress, token ).ConfigureAwait( false );

		HpUser[]? users = usersTask.Result.Value;
		HpProperty[]? properties = propsTask.Result.Value;
		HpType[]? types = typesTask.Result.Value;
		HpCategory[]? categories = catsTask.Result.Value;
		HpEntryNameFilter[]? filters = filtersTask.Result.Value;
		Result<HpSetting[]> settingsRes = settingsTask.Result;
		HpSetting[]? settings = settingsRes.Ok ? settingsRes.Value ?? [] : null;

		HpSetting? Setting( string name ) => settings?.FirstOrDefault( s => s.name == name );
		Dictionary<int, HpCategory> categoryById = MapBy( categories, static c => c.id ?? 0 );
		var (extToType, extToCat) = BuildExtensionMaps( types, categoryById );
		string[] patterns = [ .. filters?.Select( static f => f.name_regex ).OfType<string>() ?? [] ];

		return new OdooLookupCache
		{
			HpNodes = nodes,
			MyNode = myNode,
			HpDirectoryRoot = rootTask.Result,
			HpUsers = users,
			HpProperties = properties,
			HpTypes = types,
			HpCategories = categories,
			HpEntryNameFilters = filters,
			HpSettings = settings,
			SettingsError = settingsRes.Ok ? null : settingsRes.Error ?? $"failed reading {HpSetting.ModelName}",
			RestrictTypes = settings is null ? null : Setting( PdmConstants.RestrictTypesKey )?.bool_value ?? true,
			RestrictProperties = settings is null ? null : Setting( PdmConstants.RestrictPropKey )?.bool_value ?? true,
			EnforceSandboxIsolation = settings is null ? null : Setting( PdmConstants.EnforceSandboxIsolationKey )?.bool_value ?? true,
			ProtocolVersion = settings is null ? null : Setting( PdmConstants.ProtocolVersionKey )?.char_value,
			ClientReleasesJson = settings is null ? null : Setting( PdmConstants.ClientReleasesJsonKey )?.char_value,
			SwApi = settings is null ? null : Setting( PdmConstants.SwKeyName )?.char_value ?? "",
			MaxBatchSize = Setting( "max_batch_size" )?.int_value,
			MaxConcurrency = Setting( "max_concurrency" )?.int_value,
			EntryFilterPatterns = patterns,
			IdToUser = MapBy( users, static u => u.id ?? 0 ),
			ExtToProp = MapBy( properties, static p => p.name ?? "", StringComparer.OrdinalIgnoreCase ),
			IdToProp = MapBy( properties, static p => p.id ?? 0 ),
			ExtToType = extToType,
			ExtToCat = extToCat,
			NameToCategory = MapBy( categories, static c => c.name ).ToFrozenDictionary( StringComparer.Ordinal ),
		};
	}

	private static async Task<TResult> TryLookupAsync<TResult>(
		Func<Task<TResult>> load, Func<Exception, TResult> onError, CancellationToken token )
	{
		try
		{
			return await load().ConfigureAwait( false );
		}
		catch( OperationCanceledException ) when( token.IsCancellationRequested )
		{
			throw;
		}
		catch( Exception ex )
		{
			HackLogger.Warn( "OdooLookup", $"Reference lookup failed: {ex.Message}", ex );
			return onError( ex );
		}
	}

	private static Task<Result<T[]>> LoadAllAsync<T>( CancellationToken token, bool logAsError = false )
		where T : HpRecord<T>, IOdooModel<T>, new()
		=> TryLookupAsync( async () =>
		{
			Result<T[]> res = await Repository<T>.SearchReadAsync( token: token ).ConfigureAwait( false );
			if( !res.Ok )
			{
				string msg = $"Failed loading {T.ModelName}: {res.Error}";
				if( logAsError )
					HackLogger.Error( "OdooLookup", msg );
				else
					HackLogger.Warn( "OdooLookup", msg );
			}
			return res;
		}, static ex => Result<T[]>.Fail( ex.Message ), token );

	private static Task<HpDirectory?> LoadRootAsync( CancellationToken token )
		=> TryLookupAsync( async () =>
		{
			Result<HpDirectory[]> res = await Repository<HpDirectory>.ReadAsync( [ 1 ], token: token ).ConfigureAwait( false );
			if( res.Ok )
				return res.Value?.FirstOrDefault();
			HackLogger.Warn( "OdooLookup", $"Failed loading {HpDirectory.ModelName}(1): {res.Error}" );
			return null;
		}, static _ => null, token );

	private static Task<HpNode?> ResolveOrRegisterNodeAsync(
		HpNode[]? nodes, bool nodesRead, string machine, IProgress<string>? progress, CancellationToken token )
	{
		HpNode? myNode = nodes?.FirstOrDefault( node => string.Equals( node.name, machine, StringComparison.OrdinalIgnoreCase ) );
		if( myNode is not null || !nodesRead )
			return Task.FromResult( myNode );
		progress?.Report( $"Registering workstation node '{machine}'…" );
		return TryLookupAsync( async () =>
		{
			int createdId = await new HpNode { name = machine }.CreateAsync( token: token ).ConfigureAwait( false );
			return createdId != 0 ? await HpNode.GetRecordByIdAsync( createdId, token: token ).ConfigureAwait( false ) : null;
		}, static _ => null, token );
	}

	private static (Dictionary<string, HpType> ExtToType, Dictionary<string, HpCategory> ExtToCat) BuildExtensionMaps(
		HpType[]? types, Dictionary<int, HpCategory> categoryById )
	{
		Dictionary<string, HpType> extToType = new( StringComparer.OrdinalIgnoreCase );
		Dictionary<string, HpCategory> extToCat = new( StringComparer.OrdinalIgnoreCase );
		foreach( HpType t in types ?? [] )
		{
			if( Extension( t.file_ext ) is not { } ext )
				continue;
			extToType.TryAdd( ext, t );
			if( t.cat_id?.id is int catId && categoryById.TryGetValue( catId, out HpCategory? cat ) )
				extToCat.TryAdd( ext, cat );
		}
		return ( extToType, extToCat );
	}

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

	private static Dictionary<TKey, TValue> MapBy<TValue, TKey>(
		IEnumerable<TValue>? records, Func<TValue, TKey?> key, IEqualityComparer<TKey>? comparer = null ) where TKey : notnull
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
			Instance.Settings = settingsProvider;
		else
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

	public async ValueTask InitializeLoginAsync( CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		if( OdooId != 0 )
			return;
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

	public Task InitializeAsync( CancellationToken token ) => InitializeAsync( progress: null, token );

	public async Task InitializeAsync( IProgress<string>? progress = null, CancellationToken token = default )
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
	public string? SwApi => this.Lookups.SwApi;
	public bool? RestrictProperties => this.Lookups.RestrictProperties;
	public bool? RestrictTypes => this.Lookups.RestrictTypes;
	public bool EnforceSandboxIsolation => this.Lookups.IsSandboxIsolationEnforced;
	public string? ProtocolVersion => this.Lookups.ProtocolVersion;
	public string? ClientReleasesJson => this.Lookups.ClientReleasesJson;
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