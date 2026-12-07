using System.Text.Json;
using System.Text.Json.Nodes;

using HackPDM.Core.Configuration;
using HackPDM.Core.Graph;
using HackPDM.Core.Odoo;
using HackPDM.Core.Odoo.Models;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;

namespace HackPDM.Core.Automation;

public static partial class CoreAutomationCommands
{
	// ------------------------------------------------------------------ session

	private static void RegisterSession( AutomationRegistry r, CoreAutomationServices services )
	{
		r.Register(
			"session.status",
			"Session status",
			"Whether the client is signed in to Odoo, as whom, against which server/database, the workstation node, the vault (local working folder) "
				+ "root, any client/server version mismatch, and the most recent profile/connection status messages. Never returns the password.",
			s => s.Integer( "messages", "How many recent status messages to include", @default: 20, minimum: 0, maximum: 200 ),
			Read,
			( a, _ ) =>
			{
				OdooDefaults odoo = OdooDefaults.Instance;
				int messages = a.Int( "messages", 20 );
				return new
				{
					loggedIn = odoo.OdooId > 0 && ( services.Session?.IsLoggedIn ?? true ),
					account = services.Session?.Account ?? odoo.OdooUser,
					uid = odoo.OdooId,
					server = new { url = odoo.OdooUrl, address = odoo.OdooAddress, port = odoo.OdooPort, https = odoo.OdooUseHttps, database = odoo.OdooDb, user = odoo.OdooUser },
					loginError = odoo.LoginError,
					versionMismatch = services.Session?.VersionMismatchMessage,
					node = odoo.MyNode is { } n ? new { id = n.id, name = n.name } : null,
					rootDirectory = odoo.HpDirectoryRoot is { } d ? new { id = d.id, name = d.name } : null,
					vault = PwaPaths.Vault,
					clientVersion = ClientUpdate.CurrentText,
					lookups = new
					{
						types = odoo.HpTypes?.Length ?? 0,
						categories = odoo.HpCategories?.Length ?? 0,
						properties = odoo.HpProperties?.Length ?? 0,
						users = odoo.HpUsers?.Length ?? 0,
						nodes = odoo.HpNodes?.Length ?? 0,
					},
					recentMessages = services.Session?.LastErrors.TakeLast( messages )
						.Select( m => new { time = m.Timestamp, status = m.Status.ToString(), category = m.Category, message = m.Message } )
						.ToList(),
				};
			} );

		r.Register(
			"session.lookups",
			"Server lookup tables",
			"The lookup tables loaded at sign-in: file types (hp.type), categories (hp.category), properties (hp.property), users, nodes (workstations), "
				+ "entry name filters and server settings. Use them to interpret ids in other results.",
			s => s.StringArray( "tables", "Subset of: types, categories, properties, users, nodes, filters, settings (default all)" ),
			Read | AutomationHints.RequiresLogin,
			( a, _ ) =>
			{
				OdooDefaults odoo = OdooDefaults.Instance;
				HashSet<string> want = new( a.StringList( "tables" ), StringComparer.OrdinalIgnoreCase );
				bool W( string t ) => want.Count == 0 || want.Contains( t );
				Dictionary<string, object?> result = [];
				if( W( "types" ) ) result[ "types" ] = odoo.HpTypes;
				if( W( "categories" ) ) result[ "categories" ] = odoo.HpCategories;
				if( W( "properties" ) ) result[ "properties" ] = odoo.HpProperties;
				if( W( "users" ) ) result[ "users" ] = odoo.HpUsers;
				if( W( "nodes" ) ) result[ "nodes" ] = odoo.HpNodes;
				if( W( "filters" ) ) result[ "filters" ] = odoo.HpEntryNameFilters;
				if( W( "settings" ) ) result[ "settings" ] = odoo.HpSettings;
				return result;
			} );
	}

	// ------------------------------------------------------------------ directories & entries

	private static void RegisterDirectoriesAndEntries( AutomationRegistry r, CoreAutomationServices services )
	{
		r.Register(
			"dirs.tree",
			"Directory tree",
			"The merged server + local folder tree of the vault: each node has name, directoryId (0 = local-only folder), existsLocally, path and children. "
				+ "Use 'path' (segments below the root joined with '/') to start lower and 'max_depth' to limit size.",
			s => s.String( "path", "Start at this folder, relative to the vault root, '/'-separated" )
				.Integer( "max_depth", "Levels of children to include", @default: 3, minimum: 0, maximum: 64 ),
			OdooRead,
			async ( a, _, token ) =>
			{
				DirectoryNode? tree = await services.DirectoryTree.LoadAsync( null, token ).ConfigureAwait( false )
					?? throw new AutomationException( AutomationErrorCodes.ServerError, "could not load the directory tree" );
				string[] segments = SplitPath( a.String( "path" ) );
				DirectoryNode start = segments.Length == 0 ? tree : tree.FindBySegments( segments )
					?? throw new AutomationException( AutomationErrorCodes.NotFound, $"folder '{a.String( "path" )}' not found" );
				return TreeToJson( start, string.Join( '/', segments ), a.Int( "max_depth", 3 ) );
			} );

		r.Register(
			"dirs.find",
			"Find a folder",
			"Searches hp.directory by (partial) name or full path and returns ids and full paths.",
			s => s.String( "name", "Name or path fragment (case-insensitive)", required: true )
				.Integer( "limit", "Maximum results", @default: 50, minimum: 1, maximum: 1000 ),
			OdooRead,
			async ( a, _, token ) =>
			{
				string name = a.RequiredString( "name" );
				OdooDomain domain = OdooDomain.Where( "complete_name", "ilike", name );
				Result<IReadOnlyList<OdooRow>> rows = await OdooRpc.SearchReadAsync( HpDirectory.ModelName, domain, [ "id", "name", "complete_name", "parent_id" ], a.Int( "limit", 50 ), OdooRpc.LongTimeout, token ).ConfigureAwait( false );
				return Unwrap( rows );
			} );

		r.Register(
			"entries.list",
			"List folder contents",
			"Lists the files of one vault folder merged with the local working folder: id, name, status (e.g. Ok, Lo=local only, Ro=remote only, Lm=locally modified, Nv=newer version on server, Co checked out …), "
				+ "checkout user, size, type, category, local/remote dates, latest version id and local full path. Give directory_id, or 'path' relative to the vault root.",
			s => s.Integer( "directory_id", "hp.directory id" )
				.String( "path", "Folder path relative to the vault root, '/'-separated (alternative to directory_id)" )
				.Boolean( "include_deleted", "Include logically deleted entries", @default: false )
				.String( "name_filter", "Only names containing this (case-insensitive)" )
				.Integer( "limit", "Maximum rows", @default: 500, minimum: 1, maximum: 50_000 ),
			OdooRead,
			async ( a, _, token ) =>
			{
				(int? dirId, string treePath) = await ResolveDirectoryAsync( a, services, token ).ConfigureAwait( false );
				EntryListResult result = await services.EntryList.LoadAsync( dirId, treePath, a.Bool( "include_deleted", false ), filterUnknownTypes: true, token ).ConfigureAwait( false );
				string? filter = a.String( "name_filter" );
				List<object> rows = result.Rows
					.Where( e => filter is null || ( e.Name?.Contains( filter, StringComparison.OrdinalIgnoreCase ) ?? false ) )
					.Take( a.Int( "limit", 500 ) )
					.Select( EntryToJson )
					.ToList();
				return new { directoryId = dirId, treePath, result.RemoteCount, result.LocalOnlyCount, result.LocalAndRemoteCount, returned = rows.Count, total = result.Rows.Count, rows };
			} );

		Action<SchemaBuilder> entrySchema = s => s
			.Integer( "entry_id", "hp.entry id", required: true )
			.Integer( "latest_version_id", "Its latest hp.version id, if known (saves a lookup)" );

		r.Register( "entries.history", "Entry history", "All committed versions of an entry: version id, author, modified date, size.", entrySchema, OdooRead,
			async ( a, _, token ) => await services.EntryDetails.GetHistoryAsync( EntryFor( a ), token ).ConfigureAwait( false ) );
		r.Register( "entries.parents", "Where used", "Versions that reference (use) the entry's latest version — the assemblies/drawings it is used in.", entrySchema, OdooRead,
			async ( a, _, token ) => await services.EntryDetails.GetParentsAsync( EntryFor( a ), token ).ConfigureAwait( false ) );
		r.Register( "entries.children", "Dependencies", "Versions the entry's latest version references (its parts/sub-assemblies).", entrySchema, OdooRead,
			async ( a, _, token ) => await services.EntryDetails.GetChildrenAsync( EntryFor( a ), token ).ConfigureAwait( false ) );
		r.Register( "entries.properties", "Entry properties", "Custom property values of the entry's versions (configuration, property name, value).", entrySchema, OdooRead,
			async ( a, _, token ) => await services.EntryDetails.GetPropertiesAsync( EntryFor( a ), token ).ConfigureAwait( false ) );
		r.Register( "entries.versions", "Version info", "Detailed fields of the entry's versions.", entrySchema, OdooRead,
			async ( a, _, token ) => await services.EntryDetails.GetVersionInfoAsync( EntryFor( a ), token ).ConfigureAwait( false ) );

		r.Register(
			"entries.preview",
			"Preview image",
			"The preview image stored for a version (or extracted from a local file), base64-encoded, or null when there is none.",
			s => s.Integer( "version_id", "hp.version id" ).String( "local_path", "Instead: an absolute local file path" ),
			Read | AutomationHints.OpenWorld,
			async ( a, _, token ) =>
			{
				byte[]? bytes = a.String( "local_path" ) is { Length: > 0 } local
					? await services.EntryDetails.GetLocalPreviewImageAsync( local, token ).ConfigureAwait( false )
					: await services.EntryDetails.GetPreviewImageAsync( a.Int( "version_id" ) ?? throw AutomationArgs.Missing( "version_id" ), token ).ConfigureAwait( false );
				return bytes is null ? null : new { mimeType = SniffImageType( bytes ), size = bytes.Length, base64 = Convert.ToBase64String( bytes ) };
			} );

		r.Register(
			"entries.upload_preview",
			"Upload preview image",
			"Replaces the preview image of a version with the given PNG/JPEG/BMP/GIF/WebP (base64 or a local file path).",
			s => s.Integer( "version_id", "hp.version id", required: true ).String( "base64", "Image bytes, base64" ).String( "file", "Or: absolute path of an image file" ),
			OdooWrite | AutomationHints.Destructive,
			async ( a, _, token ) =>
			{
				services.Workflow().OperationLock.ThrowIfLockedByOther( "Upload Preview Image" );
				byte[] bytes;
				if( a.String( "file" ) is { Length: > 0 } file )
				{
					if( !File.Exists( file ) )
						throw new AutomationException( AutomationErrorCodes.NotFound, $"'{file}' does not exist" );
					bytes = await File.ReadAllBytesAsync( file, token ).ConfigureAwait( false );
				}
				else
				{
					string b64 = a.RequiredString( "base64" );
					try { bytes = Convert.FromBase64String( b64 ); }
					catch( FormatException ) { throw AutomationArgs.Invalid( "base64", "valid base64-encoded image bytes" ); }
				}
				Result<bool> ok = await services.EntryDetails.UploadPreviewImageAsync( a.RequiredInt( "version_id" ), bytes, token ).ConfigureAwait( false );
				return new { uploaded = Unwrap( ok ) };
			} );

		r.Register(
			"entries.directory_entry_ids",
			"Entry ids in a folder",
			"All hp.entry ids in a directory, optionally including subfolders and deleted entries.",
			s => s.Integer( "directory_id", "hp.directory id", required: true )
				.Boolean( "recursive", "Include subfolders", @default: false )
				.Boolean( "include_deleted", "Include deleted entries", @default: false ),
			OdooRead,
			async ( a, _, token ) =>
			{
				token.ThrowIfCancellationRequested();
				return await services.Workflow().GetDirectoryEntryIdsAsync( a.RequiredInt( "directory_id" ), a.Bool( "recursive", false ), a.Bool( "include_deleted", false ), token ).ConfigureAwait( false );
			} );

		r.Register(
			"files.open",
			"Open a file",
			"Opens a local file with the desktop's default application (e.g. SolidWorks for .sldprt), or the latest remote version of an entry.",
			s => s.String( "path", "Absolute local file path" ).Integer( "entry_id", "Instead: hp.entry id to open the latest remote version of" ),
			AutomationHints.OpenWorld,
			async ( a, _, token ) =>
			{
				token.ThrowIfCancellationRequested();
				services.Workflow().OperationLock.ThrowIfLockedByOther( a.Int( "entry_id" ) is not null ? "Preview Latest Remote" : "Open File" );
				if( a.Int( "entry_id" ) is int entryId )
				{
					await services.EntryFiles.OpenLatestRemoteAsync( entryId, token ).ConfigureAwait( false );
					return new { opened = true };
				}
				string path = a.RequiredString( "path" );
				token.ThrowIfCancellationRequested();
				return new { opened = services.EntryFiles.OpenFile( path ) };
			} );

		r.Register(
			"files.open_folder",
			"Open a folder",
			"Opens a local folder in the desktop's file manager.",
			s => s.String( "path", "Absolute local folder path", required: true ),
			AutomationHints.OpenWorld,
			( a, _ ) =>
			{
				services.Workflow().OperationLock.ThrowIfLockedByOther( "Open Folder" );
				return new { opened = services.EntryFiles.OpenFolder( a.RequiredString( "path" ) ) };
			} );

		r.Register(
			"files.list_local",
			"List local folder",
			"Files and subfolders physically present in a local folder (no server call).",
			s => s.String( "path", "Absolute local folder path (default: vault root)" ).Integer( "limit", "Maximum items", @default: 1000 ),
			Read,
			( a, _ ) =>
			{
				string path = a.String( "path" ) is { Length: > 0 } p ? p : PwaPaths.Vault;
				DirectoryInfo dir = new( path );
				if( !dir.Exists )
					throw new AutomationException( AutomationErrorCodes.NotFound, $"'{path}' does not exist" );
				return dir.EnumerateFileSystemInfos()
					.Take( a.Int( "limit", 1000 ) )
					.Select( i => new
					{
						name = i.Name,
						path = i.FullName,
						isDirectory = i is DirectoryInfo,
						size = ( i as FileInfo )?.Length,
						modified = i.LastWriteTime,
						serverPath = PwaPaths.ToServerName( i.FullName ),
					} )
					.ToList();
			} );
	}

	private static EntryRow EntryFor( AutomationArgs a )
		=> new() { Id = a.RequiredInt( "entry_id" ), LatestId = a.Int( "latest_version_id" ) };

	private static async Task<(int? DirectoryId, string TreePath)> ResolveDirectoryAsync( AutomationArgs a, CoreAutomationServices services, CancellationToken token )
	{
		DirectoryNode? tree = await services.DirectoryTree.LoadAsync( null, token ).ConfigureAwait( false );
		string rootName = tree?.Name ?? OdooDefaults.Instance.HpDirectoryRoot?.name ?? "root";
		if( a.Int( "directory_id" ) is int id )
		{
			string? path = tree is null ? null : FindPath( tree, id, rootName );
			return ( id, path ?? rootName );
		}
		string[] segments = SplitPath( a.String( "path" ) );
		if( tree is null )
			throw new AutomationException( AutomationErrorCodes.ServerError, "could not load the directory tree" );
		DirectoryNode node = segments.Length == 0 ? tree : tree.FindBySegments( segments )
			?? throw new AutomationException( AutomationErrorCodes.NotFound, $"folder '{a.String( "path" )}' not found" );
		string treePath = segments.Length == 0 ? rootName : rootName + "\\" + string.Join( '\\', segments );
		return ( node.DirectoryId == 0 ? null : node.DirectoryId, treePath );
	}

	private static string? FindPath( DirectoryNode node, int id, string path )
	{
		if( node.DirectoryId == id )
			return path;
		foreach( DirectoryNode child in node.Children )
		{
			if( FindPath( child, id, path + "\\" + child.Name ) is { } found )
				return found;
		}
		return null;
	}

	private static string[] SplitPath( string? path )
		=> string.IsNullOrWhiteSpace( path ) ? [] : path.Split( [ '/', '\\' ], StringSplitOptions.RemoveEmptyEntries );

	private static JsonObject TreeToJson( DirectoryNode node, string path, int depth )
	{
		JsonObject json = new()
		{
			[ "name" ] = node.Name,
			[ "path" ] = path,
			[ "directoryId" ] = node.DirectoryId,
			[ "existsLocally" ] = node.ExistsLocally,
			[ "childCount" ] = node.Children.Count,
		};
		if( depth > 0 && node.Children.Count > 0 )
			json[ "children" ] = new JsonArray( [ .. node.Children.Select( c => (JsonNode)TreeToJson( c, path.Length == 0 ? c.Name : path + "/" + c.Name, depth - 1 ) ) ] );
		return json;
	}

	private static string SniffImageType( byte[] b )
		=> b.Length >= 4 && b[ 0 ] == 0x89 && b[ 1 ] == 0x50 ? "image/png"
			: b.Length >= 3 && b[ 0 ] == 0xFF && b[ 1 ] == 0xD8 ? "image/jpeg"
			: b.Length >= 2 && b[ 0 ] == 0x42 && b[ 1 ] == 0x4D ? "image/bmp"
			: b.Length >= 3 && b[ 0 ] == 0x47 && b[ 1 ] == 0x49 ? "image/gif"
			: b.Length >= 12 && b[ 8 ] == 0x57 && b[ 9 ] == 0x45 ? "image/webp"
			: "application/octet-stream";

	// ------------------------------------------------------------------ search & graph

	private static void RegisterSearchAndGraph( AutomationRegistry r, CoreAutomationServices services )
	{
		r.Register(
			"search.entries",
			"Search the vault",
			"Searches vault entries by file name and/or property values, like the Search Vault panel. 'comparer' is an Odoo operator for the name "
				+ "(ilike = contains, =ilike = exact case-insensitive with % wildcards, = exact). Results give entry id, name and server directory.",
			s => s.String( "file_name", "Name or fragment; empty to match all", @default: "" )
				.String( "comparer", "Odoo operator for the name", @default: "ilike", @enum: [ "ilike", "=ilike", "like", "=like", "=", "not ilike" ] )
				.Boolean( "checked_out_to_me", "Only entries checked out to the signed-in user", @default: false )
				.Boolean( "deleted", "Only entries logically deleted on the server", @default: false )
				.Boolean( "local_only", "Only local files that are not on the server", @default: false )
				.Integer( "max_results", "Maximum results", @default: 200, minimum: 1, maximum: 100_000 )
				.Add( "properties", new JsonObject
				{
					[ "type" ] = "array",
					[ "description" ] = "Property filters: {property_id (hp.property id, see search.properties), operator (Equal, NotEqual, Like, ILike, GreaterThan, …), value}",
					[ "items" ] = new JsonObject
					{
						[ "type" ] = "object",
						[ "properties" ] = new JsonObject
						{
							[ "property_id" ] = new JsonObject { [ "type" ] = "integer" },
							[ "operator" ] = new JsonObject { [ "type" ] = "string", [ "enum" ] = new JsonArray( [ .. Enum.GetNames<Operators>().Select( n => (JsonNode)n ) ] ) },
							[ "value" ] = new JsonObject { [ "type" ] = "string" },
						},
						[ "required" ] = new JsonArray( "property_id", "value" ),
					},
				} ),
			OdooRead,
			async ( a, _, token ) =>
			{
				Dictionary<int, SearchPropertiesRow> known = services.Search.GetSearchableProperties().ToDictionary( p => p.ID );
				List<SearchPropertiesRow> props = [];
				if( a.TryGet( "properties", out JsonElement arr ) )
				{
					if( arr.ValueKind != JsonValueKind.Array )
						throw AutomationArgs.Invalid( "properties", "an array of property filters" );
					foreach( JsonElement p in arr.EnumerateArray() )
					{
						if( p.ValueKind != JsonValueKind.Object )
							throw AutomationArgs.Invalid( "properties", "an array of objects with property_id and value" );
						if( !p.TryGetProperty( "property_id", out JsonElement idEl ) || idEl.ValueKind != JsonValueKind.Number || !idEl.TryGetInt32( out int id ) )
							throw AutomationArgs.Invalid( "properties", "objects with an integer 'property_id'" );
						Operators op = Operators.ILike;
						if( p.TryGetProperty( "operator", out JsonElement o ) && o.ValueKind is not ( JsonValueKind.Null or JsonValueKind.Undefined ) )
						{
							if( o.ValueKind != JsonValueKind.String || !Enum.TryParse( o.GetString(), true, out op ) )
								throw AutomationArgs.Invalid( "properties", $"valid operator ({string.Join( ", ", Enum.GetNames<Operators>() )})" );
						}
						props.Add( new SearchPropertiesRow
						{
							ID = id,
							Name = known.GetValueOrDefault( id )?.Name,
							Comparer = op,
							Value = p.TryGetProperty( "value", out JsonElement v ) && v.ValueKind is not ( JsonValueKind.Null or JsonValueKind.Undefined )
								? ( v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText() )
								: null,
							IsTextOrDate = known.GetValueOrDefault( id )?.IsTextOrDate ?? true,
						} );
					}
				}
				EntrySearchQuery query = new(
					a.String( "file_name" ) ?? "",
					a.String( "comparer" ) ?? "ilike",
					a.Bool( "checked_out_to_me", false ),
					a.Bool( "deleted", false ),
					a.Bool( "local_only", false ),
					a.Int( "max_results", 200 ),
					props );
				List<SearchRow> rows = Unwrap( await services.Search.SearchWithStatusAsync( query, token ).ConfigureAwait( false ) );
				return rows.Select( row => new { id = row.Id, name = row.Name, directory = row.Directory, treeSegments = services.Search.TreeSegmentsBelowRoot( row ) } ).ToList();
			} );

		r.Register(
			"search.properties",
			"Searchable properties",
			"The properties that search.entries can filter on: id, name and whether the value is text/date.",
			null,
			Read | AutomationHints.RequiresLogin,
			( _, _ ) => services.Search.GetSearchableProperties().Select( p => new { id = p.ID, name = p.Name, p.IsTextOrDate } ).ToList() );

		r.Register(
			"graph.load",
			"Dependency graph",
			"Loads the dependency graph around the given entries: direction Children (what they use), Parents (where they are used) or Both. "
				+ "Returns nodes and links as the Dependency Graph page draws them.",
			s => s.IntegerArray( "entry_ids", "Root hp.entry ids", required: true, minItems: 1 )
				.String( "direction", "Children, Parents or Both", @default: "Children", @enum: Enum.GetNames<GraphDirection>() ),
			OdooRead,
			async ( a, _, token ) =>
			{
				GraphDirection dir = a.Enum<GraphDirection>( "direction" ) ?? GraphDirection.Children;
				Result<DependencyGraph> graph = await DependencyGraphLoader.LoadAsync( a.IntList( "entry_ids", required: true ), dir, token ).ConfigureAwait( false );
				return Unwrap( graph );
			} );
	}

	// ------------------------------------------------------------------ paths, settings, logs

	private static void RegisterPathsSettingsLogs( AutomationRegistry r, CoreAutomationServices services )
	{
		r.Register(
			"paths.convert",
			"Convert paths",
			"Converts between a server path (hp.directory complete_name / entry path, backslash-separated, starting with the root folder name) "
				+ "and the absolute local path in the vault. Give exactly one of server_path or local_path.",
			s => s.String( "server_path", "Server-side path" ).String( "local_path", "Absolute local path" ),
			Read,
			( a, _ ) =>
			{
				if( a.String( "server_path" ) is { Length: > 0 } server )
					return new { serverPath = server, localPath = PwaPaths.ToAbsolute( server ), relative = PwaPaths.ToRelative( server ) };
				string local = a.RequiredString( "local_path" );
				return new { serverPath = PwaPaths.ToServerName( local ), localPath = local, insideVault = PwaPaths.IsInside( local ), serverDirectory = PwaPaths.ToServerDirectory( local ) };
			} );

		r.Register(
			"config.get",
			"Client configuration",
			"Current client configuration: vault path, Odoo connection (no password), and HackPDM defaults.",
			null,
			Read,
			( _, _ ) =>
			{
				OdooDefaults odoo = OdooDefaults.Instance;
				return new
				{
					vault = PwaPaths.Vault,
					temporaryPath = PdmConstants.TemporaryPath,
					hack = HackDefaults.Instance,
					odoo = new
					{
						odoo.OdooAddress,
						odoo.OdooPort,
						odoo.OdooUrl,
						odoo.OdooUseHttps,
						odoo.OdooDb,
						odoo.OdooUser,
						hasPassword = !string.IsNullOrEmpty( odoo.OdooPass ),
						odoo.OdooCredentialTarget,
					},
					appDataPaths = new { config = AppDataPaths.Config, data = AppDataPaths.Data },
					logDirectory = HackLogger.LogDirectory,
				};
			} );

		if( services.Settings is { } settings )
		{
			r.Register(
				"settings.get",
				"Read a setting",
				"Reads one key from the app settings store (settings.json).",
				s => s.String( "key", "Setting key", required: true ),
				Read,
				( a, _ ) => new { key = a.RequiredString( "key" ), exists = settings.Contains( a.RequiredString( "key" ) ), value = settings.Get<JsonElement?>( a.RequiredString( "key" ) ) } );

			r.Register(
				"settings.set",
				"Write a setting",
				"Writes one key to the app settings store. Some settings only take effect after a restart or re-login.",
				s => s.String( "key", "Setting key", required: true ).Any( "value", "New value (any JSON)", required: true ),
				AutomationHints.Idempotent,
				( a, _ ) =>
				{
					string key = a.RequiredString( "key" );
					JsonElement value = a.Required( "value" );
					using IDisposable lease = services.Workflow().OperationLock.AcquireOrThrow( "Save Settings" );
					settings.Set( key, value );
					return new { key, written = true };
				} );
		}

		r.Register(
			"logs.tail",
			"Read the client log",
			"The last lines of today's client log file (diagnostics, RPC errors, warnings). Secrets are redacted by the logger.",
			s => s.Integer( "lines", "Number of lines", @default: 200, minimum: 1, maximum: 5000 )
				.String( "contains", "Only lines containing this (case-insensitive)" ),
			Read,
			async ( a, _, token ) =>
			{
				await HackLogger.FlushAsync( token ).ConfigureAwait( false );
				DirectoryInfo dir = new( HackLogger.LogDirectory );
				FileInfo? latest = dir.Exists
					? dir.GetFiles( "hackpdm-*.log" ).OrderByDescending( f => f.LastWriteTimeUtc ).FirstOrDefault()
					: null;
				if( latest is null )
					return new { file = (string?)null, lines = Array.Empty<string>() };
				List<string> lines = [];
				await using( FileStream fs = new( latest.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete ) )
				using( StreamReader reader = new( fs ) )
				{
					string? contains = a.String( "contains" );
					int keep = Math.Clamp( a.Int( "lines", 200 ), 1, 5000 );
					Queue<string> tail = new( keep );
					while( await reader.ReadLineAsync( token ).ConfigureAwait( false ) is { } line )
					{
						if( contains is not null && !line.Contains( contains, StringComparison.OrdinalIgnoreCase ) )
							continue;
						if( tail.Count == keep )
							tail.Dequeue();
						tail.Enqueue( line );
					}
					lines.AddRange( tail );
				}
				return new { file = latest.FullName, lines };
			} );
	}
}
