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
	private readonly Lock _gate = new();
	private ISettingsProvider? _settings = settings;
	private string? _user;
	private string? _pass;
	private string? _address;
	private string? _port;
	private string? _db;
	private string? _url;
	private string? _credentialTarget;
	private bool? _useHttps;
	private long _epoch;

	public long Epoch => Volatile.Read( ref this._epoch );

	public ISettingsProvider? Settings
	{
		get
		{
			lock( this._gate )
			{
				return this._settings;
			}
		}
		set
		{
			lock( this._gate )
			{
				if( ReferenceEquals( this._settings, value ) )
					return;
				this._settings = value;
				this._user = null;
				this._pass = null;
				this._address = null;
				this._port = null;
				this._db = null;
				this._url = null;
				this._credentialTarget = null;
				this._useHttps = null;
				Interlocked.Increment( ref this._epoch );
			}
		}
	}

	private (string? UserName, string? Password)? ReadCredsLocked()
		=> CrossPlatformCredentialManager.ReadCredential( this.GetCredentialTargetLocked() ?? PdmConstants.DefaultOdooCredentials );

	private string? GetUserLocked()
		=> !string.IsNullOrEmpty( this._user ) ? this._user : this._user = this.ReadCredsLocked()?.UserName;

	private string? GetPassLocked()
		=> this._pass ??= this.ReadCredsLocked()?.Password;

	private string? GetAddressLocked()
		=> this.GetSettingLocked( ref this._address, nameof( this.OdooAddress ) );

	private string? GetPortLocked()
		=> this.GetSettingLocked( ref this._port, nameof( this.OdooPort ) );

	private bool GetUseHttpsLocked()
		=> this._useHttps ??= this._settings?.Get( nameof( this.OdooUseHttps ), true ) ?? true;

	private string? GetCredentialTargetLocked()
		=> this.GetSettingLocked( ref this._credentialTarget, nameof( this.OdooCredentialTarget ), PdmConstants.DefaultOdooCredentials );

	public string? OdooUser
	{
		get
		{
			lock( this._gate )
			{
				return this.GetUserLocked();
			}
		}
		set
		{
			lock( this._gate )
			{
				this._user = value;
				Interlocked.Increment( ref this._epoch );
			}
		}
	}

	public string? OdooPass
	{
		get
		{
			lock( this._gate )
			{
				return this.GetPassLocked();
			}
		}
		set
		{
			lock( this._gate )
			{
				this._pass = value;
				Interlocked.Increment( ref this._epoch );
			}
		}
	}

	public bool SaveCredentials()
	{
		string? user;
		string? pass;
		string? target;
		lock( this._gate )
		{
			user = this.GetUserLocked();
			pass = this.GetPassLocked();
			target = this.GetCredentialTargetLocked();
		}
		return SaveCredentials( user, pass, target );
	}

	public static bool SaveCredentials( string? username, string? password, string? credentialName = null )
	{
		if( string.IsNullOrEmpty( password ) || string.IsNullOrEmpty( username ) )
			return false;
		CrossPlatformCredentialManager.WriteCredential( credentialName ?? PdmConstants.DefaultOdooCredentials, username, password );
		return true;
	}

	private string? GetSettingLocked( ref string? cache, string key, string? fallback = null )
		=> cache ??= fallback is null ? this._settings?.Get<string>( key ) : this._settings?.Get( key, fallback );

	private void ApplySettingLocked<T>(
		ref T cache, T value, string key, bool clearUrl = false, List<KeyValuePair<string, object?>>? batch = null )
	{
		cache = value;
		if( clearUrl )
			this._url = null;
		Interlocked.Increment( ref this._epoch );
		if( batch is not null )
			batch.Add( new( key, value ) );
		else
			this._settings?.Set( key, value );
	}

	private void UpdateCredentialTargetLocked( string? value, List<KeyValuePair<string, object?>>? batch = null )
	{
		string? currentTarget = this.GetCredentialTargetLocked();
		if( !string.Equals( currentTarget, value, StringComparison.Ordinal ) ) {
			this._user = null;
			this._pass = null;
		}
		this.ApplySettingLocked( ref this._credentialTarget, value, nameof( this.OdooCredentialTarget ), batch: batch );
	}

	public string? OdooAddress
	{
		get
		{
			lock( this._gate )
			{
				return this.GetAddressLocked();
			}
		}
		set
		{
			lock( this._gate )
			{
				this.ApplySettingLocked( ref this._address, value, nameof( this.OdooAddress ), clearUrl: true );
			}
		}
	}

	public string? OdooPort
	{
		get
		{
			lock( this._gate )
			{
				return this.GetPortLocked();
			}
		}
		set
		{
			lock( this._gate )
			{
				this.ApplySettingLocked( ref this._port, value, nameof( this.OdooPort ), clearUrl: true );
			}
		}
	}

	public string? OdooDb
	{
		get
		{
			lock( this._gate )
			{
				return this.GetSettingLocked( ref this._db, nameof( this.OdooDb ) );
			}
		}
		set
		{
			lock( this._gate )
			{
				this.ApplySettingLocked( ref this._db, value, nameof( this.OdooDb ) );
			}
		}
	}

	public bool OdooUseHttps
	{
		get
		{
			lock( this._gate )
			{
				return this.GetUseHttpsLocked();
			}
		}
		set
		{
			lock( this._gate )
			{
				this.ApplySettingLocked( ref this._useHttps, (bool?)value, nameof( this.OdooUseHttps ), clearUrl: true );
			}
		}
	}

	public string? OdooUrl
	{
		get
		{
			lock( this._gate )
			{
				return this._url ??= OdooEndpoint.BuildUrl( this.GetAddressLocked(), this.GetPortLocked(), this.GetUseHttpsLocked() );
			}
		}
		set
		{
			lock( this._gate )
			{
				this._url = value;
				Interlocked.Increment( ref this._epoch );
			}
		}
	}

	public string? OdooCredentialTarget
	{
		get
		{
			lock( this._gate )
			{
				return this.GetCredentialTargetLocked();
			}
		}
		set
		{
			lock( this._gate )
			{
				this.UpdateCredentialTargetLocked( value );
			}
		}
	}

	internal void ApplyBatch(
		string? address, string? port, string? db, bool? useHttps, string? credentialTarget,
		List<KeyValuePair<string, object?>> batch )
	{
		lock( this._gate )
		{
			bool applied = false;
			if( address is not null )
			{
				this.ApplySettingLocked( ref this._address, address, nameof( this.OdooAddress ), clearUrl: true, batch: batch );
				applied = true;
			}
			if( port is not null )
			{
				this.ApplySettingLocked( ref this._port, port, nameof( this.OdooPort ), clearUrl: true, batch: batch );
				applied = true;
			}
			if( db is not null )
			{
				this.ApplySettingLocked( ref this._db, db, nameof( this.OdooDb ), batch: batch );
				applied = true;
			}
			if( useHttps is bool https )
			{
				this.ApplySettingLocked( ref this._useHttps, (bool?)https, nameof( this.OdooUseHttps ), clearUrl: true, batch: batch );
				applied = true;
			}
			if( credentialTarget is not null )
			{
				this.UpdateCredentialTargetLocked( credentialTarget, batch );
				applied = true;
			}
			if( !applied )
				Interlocked.Increment( ref this._epoch );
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

	private readonly Lock _stateGate = new();
	private readonly SemaphoreSlim _loginGate = new( 1, 1 );
	private OdooLookupCache _lookups = OdooLookupCache.Empty;
	private int _odooId;
	private string? _loginError;
	private long _authEpoch;

	public OdooConnectionSettings Connection { get; }

	public long ConnectionEpoch => this.Connection.Epoch + Interlocked.Read( ref this._authEpoch );

	public OdooLookupCache Lookups
	{
		get
		{
			lock( this._stateGate )
			{
				return this._lookups;
			}
		}
		set
		{
			lock( this._stateGate )
			{
				this._lookups = value;
			}
		}
	}

	public OdooDefaults() => this.Connection = new OdooConnectionSettings( null );

	public OdooDefaults( ISettingsProvider settingsProvider )
	{
		this.Connection = new OdooConnectionSettings( settingsProvider );
		if( Instance is not null )
			Instance.Settings = settingsProvider;
		else
			Instance = this;
	}

	public ISettingsProvider? Settings { get => this.Connection.Settings; set => this.Connection.Settings = value; }
	public string? OdooUser { get => this.Connection.OdooUser; set => this.Connection.OdooUser = value; }
	public string? OdooPass { get => this.Connection.OdooPass; set => this.Connection.OdooPass = value; }
	public string? OdooAddress { get => this.Connection.OdooAddress; set => this.Connection.OdooAddress = value; }
	public string? OdooPort { get => this.Connection.OdooPort; set => this.Connection.OdooPort = value; }
	public string? OdooDb { get => this.Connection.OdooDb; set => this.Connection.OdooDb = value; }
	public string? OdooUrl { get => this.Connection.OdooUrl; set => this.Connection.OdooUrl = value; }
	public bool OdooUseHttps { get => this.Connection.OdooUseHttps; set => this.Connection.OdooUseHttps = value; }
	public string? OdooCredentialTarget { get => this.Connection.OdooCredentialTarget; set => this.Connection.OdooCredentialTarget = value; }

	public bool SaveCredentials() => this.Connection.SaveCredentials();

	public int OdooId
	{
		get
		{
			lock( this._stateGate )
			{
				return this._odooId;
			}
		}
		set
		{
			lock( this._stateGate )
			{
				this._odooId = value;
				if( value == 0 )
					Interlocked.Increment( ref this._authEpoch );
			}
		}
	}

	public string? LoginError
	{
		get
		{
			lock( this._stateGate )
			{
				return this._loginError;
			}
		}
		private set
		{
			lock( this._stateGate )
			{
				this._loginError = value;
			}
		}
	}

	public void ClearCachedOdooAuth()
	{
		lock( this._stateGate )
		{
			Interlocked.Increment( ref this._authEpoch );
			this._odooId = 0;
			this._loginError = null;
			this._lookups = OdooLookupCache.Empty;
		}
	}

	internal void ClearOdooIdFromLoginFailure( long expectedEpoch )
	{
		lock( this._stateGate )
		{
			if( this.ConnectionEpoch == expectedEpoch )
				this._odooId = 0;
		}
	}

	internal bool TryCommitLogin( long expectedEpoch, int uid )
	{
		lock( this._stateGate )
		{
			if( this.ConnectionEpoch != expectedEpoch )
				return false;
			this._odooId = uid;
			this._loginError = null;
			return true;
		}
	}

	public async ValueTask InitializeLoginAsync( CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		if( this.OdooId != 0 )
			return;
		await this._loginGate.WaitAsync( token ).ConfigureAwait( false );
		try
		{
			if( this.OdooId != 0 )
				return;
			long startEpoch = this.ConnectionEpoch;
			Result<int> login = await OdooRpc.LoginAsync( 7000, token ).ConfigureAwait( false );
			lock( this._stateGate )
			{
				if( this.ConnectionEpoch != startEpoch )
					throw new OperationCanceledException( "Odoo connection settings changed during login.", token );
				this._loginError = login.Error;
				this._odooId = login.ValueOr( 0 );
			}
		}
		finally
		{
			this._loginGate.Release();
		}
	}

	public Task InitializeAsync( CancellationToken token ) => this.InitializeAsync( progress: null, token );

	public async Task InitializeAsync( IProgress<string>? progress = null, CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		long startEpoch = this.ConnectionEpoch;
		progress?.Report( "Signing in to Odoo…" );
		await this.InitializeLoginAsync( token ).ConfigureAwait( false );

		int uid;
		string? loginError;
		long postLoginEpoch = this.ConnectionEpoch;
		lock( this._stateGate )
		{
			uid = this._odooId;
			loginError = this._loginError;
		}
		if( postLoginEpoch != startEpoch )
			throw new OperationCanceledException( "Odoo connection settings changed during login.", token );
		if( uid == 0 )
			throw new Exception( $"login failed: {loginError ?? "no user id"}" );

		OdooLookupCache lookups = await OdooLookupCache.LoadAsync( progress, token ).ConfigureAwait( false );
		lock( this._stateGate )
		{
			if( this.ConnectionEpoch != startEpoch || this._odooId == 0 )
				throw new OperationCanceledException( "Odoo connection settings changed while loading server metadata.", token );

			if( lookups.HpSettings is null )
			{
				this._odooId = 0;
				this._lookups = OdooLookupCache.Empty;
				this._loginError = lookups.SettingsError ?? "could not load server settings";
				throw new InvalidOperationException( $"settings load failed: {this._loginError}" );
			}
			this._lookups = lookups;
		}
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