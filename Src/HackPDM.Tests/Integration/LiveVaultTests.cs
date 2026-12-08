using HackPDM.Tests.Core;

namespace HackPDM.Tests.Integration;

/// <summary>
/// Shared plumbing for the live-Odoo tests that work in a temporary working folder: remembers the
/// settings and working folder they replace, points the client at the test server, provides common
/// RPC/vault helpers, and puts everything back afterwards.
/// </summary>
public abstract class LiveVaultTests
{
	private static readonly string[] DefaultEntryFields = [ "name", "deleted", "dir_id", "latest_version_id",
		"version_ids", "checkout_user", "checkout_node", "is_checked_out", "directory_complete_name" ];

	private readonly ISettingsProvider? _previousSettings = HackDefaults.Instance.SettingsProvider;
	private readonly string _previousPwa = HackDefaults.Instance.PwaPathAbsolute;
	private protected readonly TempDir _temp;
	private protected readonly RecordingReporter _reporter = new();
	private protected readonly PdmWorkflowService _service;
	private protected readonly QueryEntryList _list = new();
	private protected readonly StringBuilder _steps = new();
	protected readonly string _folder;

	protected LiveVaultTests( string tempPrefix = "vault", string? folderPrefix = null )
	{
		_temp = new TempDir( tempPrefix );
		_folder = NewFolder( folderPrefix ?? tempPrefix );
		_service = new PdmWorkflowService( _reporter );
	}

	protected static string NewFolder( string prefix ) => $"{prefix}{Guid.NewGuid():N}"[ ..14 ];
	protected static HackFile Hack( string path ) => HackFile.GetFromPath( path ) ?? throw new InvalidOperationException( path );
	protected static string Sha1( string path ) => TestKit.Sha1File( path );
	protected static int Id( object? many2one ) => OdooValues.Many2OneId( many2one ) ?? 0;
	protected static int RowId( OdooRow row ) => Convert.ToInt32( row[ "id" ] );
	protected static int LatestVersionId( OdooRow entry ) => Id( entry[ "latest_version_id" ] );
	protected static int CheckoutUserId( OdooRow entry ) => Id( entry[ "checkout_user" ] );
	protected static HashSet<int> IdSet( object? many ) => [ .. OdooValues.Ids( many ) ];
	protected static string Short( string name ) => name.Length > 40 ? name[ ..37 ] + "..." : name;

	protected void Step( string text ) => _steps.AppendLine( $"\n== {text}" );
	protected void Note( string text ) => _steps.AppendLine( $"   {text}" );

	protected static void CopyKitBot( string destDir, IEnumerable<string> names )
	{
		foreach( string name in names )
			File.Copy( SwSamples.KitBot( name ), Path.Combine( destDir, name ) );
	}

	/// <summary>
	/// Configures the client for the test server with in-memory settings and, when given,
	/// <paramref name="vault"/> as the working folder.
	/// </summary>
	protected static void UseTestServer( string? vault )
	{
		OdooTestServer.ConfigureClient();
		HackDefaults.Instance.SettingsProvider = new InMemorySettingsProvider();
		if( vault is not null )
			HackDefaults.Instance.PwaPathAbsolute = vault;
	}

	protected static void UseVault( string vault )
	{
		Directory.CreateDirectory( vault );
		HackDefaults.Instance.PwaPathAbsolute = vault;
	}

	/// <summary>Logs in as the test user and loads the client defaults; returns the user id.</summary>
	protected static async Task<int> LoginAndInitializeAsync()
	{
		int me = await OdooTestServer.LoginAsync();
		OdooDefaults.Instance.OdooId = me;
		await OdooDefaults.Instance.InitializeAsync();
		return me;
	}

	/// <summary>Puts the settings and working folder back and deletes the temporary directory.</summary>
	protected void RestoreAndDispose()
	{
		HackDefaults.Instance.SettingsProvider = _previousSettings;
		HackDefaults.Instance.PwaPathAbsolute = _previousPwa;
		_temp.Dispose();
	}

	protected void AssertNoErrors() => Assert.False( _reporter.Errors.Any(), _reporter.Dump() );

	protected string LocalPath( string vault, params string[] relative )
		=> Path.Combine( [ vault, _folder, .. relative ] );

	protected string WriteVaultFile( string vault, string relative, string contents )
	{
		string path = LocalPath( vault, relative.Split( '/' ) );
		Directory.CreateDirectory( Path.GetDirectoryName( path )! );
		if( File.Exists( path ) )
			File.SetAttributes( path, FileAttributes.Normal );
		File.WriteAllText( path, contents );
		return path;
	}

	protected static void MoveAll( string from, string to, IEnumerable<string> names )
	{
		foreach( string name in names )
			File.Move( Path.Combine( from, name ), Path.Combine( to, name ), overwrite: true );
	}

	protected static void AppendPadding( string path, int bytes = 512 )
	{
		using FileStream stream = new( path, FileMode.Append );
		stream.Write( new byte[ bytes ] );
	}

	protected static async Task<int?> DirectoryIdAsync( string name, int? parentId = null )
	{
		OdooDomain domain = OdooDomain.Where( "name", name );
		if( parentId is int pid )
			domain = domain.And( "parent_id", pid );
		var ids = ( await OdooRpc.SearchAsync( "hp.directory", domain ) ).Unwrap();
		return ids.Count > 0 ? ids[ 0 ] : null;
	}

	private OdooDomain EntryDomain( string relative, bool includeDeleted )
	{
		OdooDomain domain = OdooDomain.Where( "windows_complete_name", $@"root\{_folder}\{relative.Replace( '/', '\\' )}" );
		return includeDeleted ? domain : domain.And( "deleted", false );
	}

	protected async Task<int?> EntryIdAsync( string relative, bool includeDeleted = false )
	{
		var ids = ( await OdooRpc.SearchAsync( "hp.entry", EntryDomain( relative, includeDeleted ) ) ).Unwrap();
		return ids.Count > 0 ? ids[ 0 ] : null;
	}

	protected async Task<OdooRow?> EntryAsync( string relative, bool includeDeleted = false )
	{
		var ids = ( await OdooRpc.SearchAsync( "hp.entry", EntryDomain( relative, includeDeleted ) ) ).Unwrap();
		if( ids.Count == 0 )
			return null;
		Assert.True( ids.Count == 1, $@"{ids.Count} entries named root\{_folder}\{relative}" );
		return ( await OdooRpc.ReadAsync( "hp.entry", ids, DefaultEntryFields ) ).Unwrap()[ 0 ];
	}

	protected async Task<OdooRow> RequireEntryAsync( string relative, bool includeDeleted = false )
		=> await EntryAsync( relative, includeDeleted )
			?? throw new Xunit.Sdk.XunitException( $"no entry for {relative}\n{_reporter.Dump()}" );

	protected async Task<int> RequireEntryIdAsync( string relative ) => RowId( await RequireEntryAsync( relative ) );
	protected async Task<int> VersionCountAsync( string relative )
		=> ( await RequireEntryAsync( relative ) ).RefIds( "version_ids" ).Count;
	protected async Task<int> HolderAsync( string relative ) => CheckoutUserId( await RequireEntryAsync( relative ) );

	protected static async Task<OdooRow> VersionAsync( int id, params string[] extraFields )
		=> ( await OdooRpc.ReadAsync( "hp.version", [ id ],
			[ "name", "checksum", "file_size", "entry_id", .. extraFields ] ) ).Unwrap()[ 0 ];

	protected static async Task<(string Login, int Id)> CreateUserAsync( string login, string? password = null )
	{
		Dictionary<string, object?> values = new() { [ "name" ] = login, [ "login" ] = login };
		if( password is not null )
			values[ "password" ] = password;
		int id = ( await OdooRpc.CreateAsync( "res.users", values ) ).Unwrap();
		Assert.True( id > 0 );
		return ( login, id );
	}

	protected async Task DeleteFolderEntriesAsync()
	{
		if( await DirectoryIdAsync( _folder ) is int dir )
		{
			var ids = await _service.GetDirectoryEntryIdsAsync( dir, withSubdirectories: true, withDeleted: true );
			if( ids.Count > 0 )
				await _service.PermanentDeleteAsync( ids );
		}
	}

	protected async Task AssertEntryStatusesAsync( string? subFolder, IEnumerable<string> names, FileStatus expected )
	{
		string treePath = subFolder is null ? $@"root\{_folder}" : $@"root\{_folder}\{subFolder}";
		int? dirId = await DirectoryIdAsync( _folder );
		if( subFolder is not null )
			dirId = dirId is int top ? await DirectoryIdAsync( subFolder, top ) : null;
		var rows = ( await _list.LoadAsync(
			dirId, treePath, includeDeleted: true, filterUnknownTypes: false, CancellationToken.None ) ).Rows;
		string prefix = subFolder is null ? "" : $"{subFolder}/";
		foreach( string name in names )
		{
			FileStatus? actual = rows
				.FirstOrDefault( r => string.Equals( r.Name, name, StringComparison.OrdinalIgnoreCase ) )?.Status;
			string actualText = actual?.ToString() ?? "no row";
			string tag = actual == expected ? "ok  " : "FAIL";
			_steps.AppendLine( $"   {tag} {prefix}{Short( name )}: {actualText} (expected {expected})" );
			Assert.True( actual == expected, $"{name}: {actualText}, expected {expected}\n{_steps}\n{_reporter.Dump()}" );
		}
	}
}
