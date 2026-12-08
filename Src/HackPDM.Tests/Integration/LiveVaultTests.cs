using System.Text;

namespace HackPDM.Tests.Integration;

/// <summary>
/// Shared plumbing for the live-Odoo tests that work in a temporary working folder: remembers the
/// settings and working folder they replace, points the client at the test server, provides common
/// RPC/vault helpers, and puts everything back afterwards.
/// </summary>
public abstract class LiveVaultTests
{
	private static readonly string[] DefaultEntryFields =
	[
		"name", "deleted", "dir_id", "latest_version_id", "version_ids",
		"checkout_user", "checkout_node", "is_checked_out", "directory_complete_name",
	];

	private readonly ISettingsProvider? _previousSettings = HackDefaults.Instance.SettingsProvider;
	private readonly string _previousPwa = HackDefaults.Instance.PwaPathAbsolute;
	private protected readonly RecordingReporter _reporter = new();
	private protected readonly PdmWorkflowService _service;

	protected LiveVaultTests() => _service = new PdmWorkflowService( _reporter );

	protected static string NewFolder( string prefix ) => $"{prefix}{Guid.NewGuid():N}"[ ..14 ];
	protected static HackFile Hack( string path ) => HackFile.GetFromPath( path ) ?? throw new InvalidOperationException( path );
	protected static string Sha1( string path ) => TestKit.Sha1File( path );
	protected static int Id( object? many2one ) => OdooValues.Many2OneId( many2one ) ?? 0;
	protected static HashSet<int> IdSet( object? many ) => [ .. OdooValues.Ids( many ) ];
	protected static string Short( string name ) => name.Length > 40 ? name[ ..37 ] + "..." : name;

	/// <summary>Configures the client for the test server with in-memory settings and, when given, <paramref name="vault"/> as the working folder.</summary>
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

	/// <summary>Puts the settings and working folder back and deletes <paramref name="tempDirs"/>.</summary>
	protected void RestoreDefaults( params string[] tempDirs )
	{
		HackDefaults.Instance.SettingsProvider = _previousSettings;
		HackDefaults.Instance.PwaPathAbsolute = _previousPwa;
		foreach( string dir in tempDirs )
		{
			try
			{
				Directory.Delete( dir, true );
			}
			catch { }
		}
	}

	protected void AssertNoErrors() => Assert.False( _reporter.Errors.Any(), _reporter.Dump() );

	protected static string VaultPath( string vault, string folder, params string[] relative )
		=> Path.Combine( [ vault, folder, .. relative ] );

	protected static string WriteVaultFile( string vault, string folder, string relative, string contents )
	{
		string path = VaultPath( vault, folder, relative.Split( '/' ) );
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

	protected static async Task<int?> DirectoryIdAsync( string name, int? parentId = null )
	{
		OdooDomain domain = OdooDomain.Where( "name", name );
		if( parentId is int pid )
			domain = domain.And( "parent_id", pid );
		var ids = ( await OdooRpc.SearchAsync( "hp.directory", domain ) ).Unwrap();
		return ids.Count > 0 ? ids[ 0 ] : null;
	}

	protected static async Task<int?> EntryIdAsync( string folder, string relative, bool includeDeleted = false )
	{
		OdooDomain domain = OdooDomain.Where( "windows_complete_name", $@"root\{folder}\{relative.Replace( '/', '\\' )}" );
		if( !includeDeleted )
			domain = domain.And( "deleted", false );
		var ids = ( await OdooRpc.SearchAsync( "hp.entry", domain ) ).Unwrap();
		return ids.Count > 0 ? ids[ 0 ] : null;
	}

	protected static async Task<OdooRow?> EntryAsync( string folder, string relative, bool includeDeleted = false )
	{
		string windowsName = $@"root\{folder}\{relative.Replace( '/', '\\' )}";
		OdooDomain domain = OdooDomain.Where( "windows_complete_name", windowsName );
		if( !includeDeleted )
			domain = domain.And( "deleted", false );
		var ids = ( await OdooRpc.SearchAsync( "hp.entry", domain ) ).Unwrap();
		if( ids.Count == 0 )
			return null;
		Assert.True( ids.Count == 1, $"{ids.Count} entries named {windowsName}" );
		return ( await OdooRpc.ReadAsync( "hp.entry", ids, DefaultEntryFields ) ).Unwrap()[ 0 ];
	}

	protected async Task<OdooRow> RequireEntryAsync( string folder, string relative, bool includeDeleted = false )
		=> await EntryAsync( folder, relative, includeDeleted )
			?? throw new Xunit.Sdk.XunitException( $"no entry for {relative}\n{_reporter.Dump()}" );

	protected static async Task<OdooRow> VersionAsync( int id, params string[] extraFields )
	{
		string[] fields = [ "name", "checksum", "file_size", "entry_id", .. extraFields ];
		return ( await OdooRpc.ReadAsync( "hp.version", [ id ], fields ) ).Unwrap()[ 0 ];
	}

	protected static async Task<(string Login, int Id)> CreateUserAsync( string login, string? password = null )
	{
		Dictionary<string, object?> values = new() { [ "name" ] = login, [ "login" ] = login };
		if( password is not null )
			values[ "password" ] = password;
		int id = ( await OdooRpc.CreateAsync( "res.users", values ) ).Unwrap();
		Assert.True( id > 0 );
		return ( login, id );
	}

	protected async Task DeleteFolderEntriesAsync( string folder )
	{
		if( await DirectoryIdAsync( folder ) is int dir )
		{
			var ids = await _service.GetDirectoryEntryIdsAsync( dir, withSubdirectories: true, withDeleted: true );
			if( ids.Count > 0 )
				await _service.PermanentDeleteAsync( ids );
		}
	}

	protected async Task AssertEntryStatusesAsync(
		QueryEntryList list,
		string folder,
		string? subFolder,
		IEnumerable<string> names,
		FileStatus expected,
		StringBuilder steps )
	{
		string treePath = subFolder is null ? $@"root\{folder}" : $@"root\{folder}\{subFolder}";
		int? dirId = await DirectoryIdAsync( folder );
		if( subFolder is not null )
			dirId = dirId is int top ? await DirectoryIdAsync( subFolder, top ) : null;
		var rows = ( await list.LoadAsync( dirId, treePath, includeDeleted: true, filterUnknownTypes: false, CancellationToken.None ) ).Rows;
		string prefix = subFolder is null ? "" : $"{subFolder}/";
		foreach( string name in names )
		{
			FileStatus? actual = rows
				.FirstOrDefault( r => string.Equals( r.Name, name, StringComparison.OrdinalIgnoreCase ) )?.Status;
			string tag = actual == expected ? "ok  " : "FAIL";
			string actualText = actual?.ToString() ?? "no row";
			steps.AppendLine( $"   {tag} {prefix}{Short( name )}: {actualText} (expected {expected})" );
			Assert.True( actual == expected, $"{name}: {actualText}, expected {expected}\n{steps}\n{_reporter.Dump()}" );
		}
	}
}
