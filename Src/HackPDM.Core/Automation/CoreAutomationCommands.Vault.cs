using System.Text.Json;
using System.Text.Json.Nodes;

using HackPDM.Core.Configuration;
using HackPDM.Core.Graph;
using HackPDM.Core.Odoo;
using HackPDM.Core.Odoo.Models;
using HackPDM.Core.Pdm;
using HackPDM.Core.Queries;
using HackPDM.Core.Services;
using HackPDM.Core.Telemetry;

namespace HackPDM.Core.Automation;

public static partial class CoreAutomationCommands
{
	private static readonly (string Key, Func<OdooDefaults, object?> Read)[] LookupTables =
	[
		("types", static o => o.HpTypes),
		("categories", static o => o.HpCategories),
		("properties", static o => o.HpProperties),
		("users", static o => o.HpUsers),
		("nodes", static o => o.HpNodes),
		("filters", static o => o.HpEntryNameFilters),
		("settings", static o => FilterLookupSettings( o.HpSettings )),
	];

	private static readonly (int MinLen, int Offset, byte B0, byte B1, string Mime)[] ImageSignatures =
	[
		(4, 0, 0x89, 0x50, "image/png"),
		(3, 0, 0xFF, 0xD8, "image/jpeg"),
		(2, 0, 0x42, 0x4D, "image/bmp"),
		(3, 0, 0x47, 0x49, "image/gif"),
		(12, 8, 0x57, 0x45, "image/webp"),
	];

	private static readonly HashSet<string> s_blockedSettingKeys = new( StringComparer.OrdinalIgnoreCase )
	{
		"OdooAddress",
		"OdooPort",
		"OdooUseHttps",
		"OdooDb",
		"OdooUrl",
		"OdooCredentialTarget",
		"OdooCredentialScope",
		"OdooUser",
		"OdooPass",
		nameof( SavedProfileData.PWAPathAbsolute ),
		nameof( PdmConstants.TemporaryPath ),
		"SavedProfiles",
		"SwLicenseKey",
		PdmConstants.SwKeyName,
	};

	private static readonly string[] s_blockedSettingTokens =
	[
		"password",
		"passwd",
		"passphrase",
		"secret",
		"token",
		"apikey",
		"api_key",
		"license_key",
		"licensekey",
		"private_key",
		"privatekey",
		"credential",
		"swdocmgr",
	];

	// ------------------------------------------------------------------ session

	private static void RegisterSession( AutomationRegistry r, CoreAutomationServices services )
	{
		CommandGroup session = r.Group( "session", Read );

		session.Add( "status", "Session status",
			"Whether the client is signed in to Odoo, as whom, against which server/database, the workstation node, the vault (local working folder) "
				+ "root, any client/server version mismatch, and the most recent profile/connection status messages. Never returns the password.",
			static s => s.Integer(
				"messages", "How many recent status messages to include", @default: 20, minimum: 0, maximum: 200 ),
			( a, _ ) => {
				OdooDefaults odoo = OdooDefaults.Instance;
				int messages = a.Int( "messages", 20 );
				return new {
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
					lookups = new {
						types = odoo.HpTypes?.Length ?? 0,
						categories = odoo.HpCategories?.Length ?? 0,
						properties = odoo.HpProperties?.Length ?? 0,
						users = odoo.HpUsers?.Length ?? 0,
						nodes = odoo.HpNodes?.Length ?? 0,
					},
					recentMessages = services.Session?.LastErrors.TakeLast( messages )
						.Select( static m => new {
							time = m.Timestamp,
							status = m.Status.ToString(),
							category = m.Category,
							message = m.Message,
						} )
						.ToList(),
				};
			} );

		session.Add( "lookups", "Server lookup tables",
			"The lookup tables loaded at sign-in: file types (hp.type), categories (hp.category), properties (hp.property), users, nodes (workstations), "
				+ "entry name filters and server settings. Use them to interpret ids in other results.",
			static s => s.StringArray( "tables", "Subset of: types, categories, properties, users, nodes, filters, settings (default all)" ),
			static ( a, _ ) => {
				OdooDefaults odoo = OdooDefaults.Instance;
				HashSet<string> want = new( a.StringList( "tables" ), StringComparer.OrdinalIgnoreCase );
				return LookupTables
					.Where( t => want.Count == 0 || want.Contains( t.Key ) )
					.ToDictionary( static t => t.Key, t => t.Read( odoo ) );
			}, Read | AutomationHints.RequiresLogin );
	}

	// ------------------------------------------------------------------ directories & entries

	private static void RegisterDirectoriesAndEntries( AutomationRegistry r, CoreAutomationServices services )
	{
		CommandGroup dirs = r.Group( "dirs", OdooRead );

		dirs.Add( "tree", "Directory tree",
			"The merged server + local folder tree of the vault: each node has name, directoryId (0 = local-only folder), existsLocally, path and children. "
				+ "Use 'path' (segments below the root joined with '/') to start lower and 'max_depth' to limit size.",
			static s => s.Path( "Start at this folder, relative to the vault root, '/'-separated" )
				.Integer( "max_depth", "Levels of children to include", @default: 3, minimum: 0, maximum: 64 ),
			async ( a, _, token ) => {
				(DirectoryNode _, DirectoryNode start, string[] segments) = await LoadTreeNodeAsync( a, services, token ).ConfigureAwait( false );
				return TreeToJson( start, string.Join( '/', segments ), a.Int( "max_depth", 3 ) );
			} );

		dirs.Add( "find", "Find a folder",
			"Searches hp.directory by (partial) name or full path and returns ids and full paths.",
			static s => s.String( "name", "Name or path fragment (case-insensitive)", required: true )
				.Limit( 50, "Maximum results", 1000 ),
			static async ( a, _, token ) => Unwrap( await OdooRpc.SearchReadAsync(
				HpDirectory.ModelName,
				OdooDomain.Where( "complete_name", "ilike", a.RequiredString( "name" ) ),
				[ "id", "name", "complete_name", "parent_id" ],
				a.Int( "limit", 50 ), OdooRpc.LongTimeout, token ).ConfigureAwait( false ) ) );

		CommandGroup entries = r.Group( "entries", OdooRead );

		entries.Add( "list", "List folder contents",
			"Lists the files of one vault folder merged with the local working folder: id, name, status (e.g. Ok, Lo=local only, Ro=remote only, Lm=locally modified, Nv=newer version on server, Co checked out …), "
				+ "checkout user, size, type, category, local/remote dates, latest version id and local full path. Give directory_id, or 'path' relative to the vault root.",
			static s => s.DirectoryId()
				.Path( "Folder path relative to the vault root, '/'-separated (alternative to directory_id)" )
				.Boolean( "include_deleted", "Include logically deleted entries", @default: false )
				.String( "name_filter", "Only names containing this (case-insensitive)" )
				.Limit( 500, "Maximum rows", 50_000 ),
			async ( a, _, token ) => {
				(int? dirId, string treePath) = await ResolveDirectoryAsync( a, services, token ).ConfigureAwait( false );
				EntryListResult result = await services.EntryList
					.LoadAsync( dirId, treePath, a.Bool( "include_deleted", false ), filterUnknownTypes: true, token )
					.ConfigureAwait( false );
				string? filter = a.String( "name_filter" );
				List<object> rows = result.Rows
					.Where( e => filter is null || ( e.Name?.Contains( filter, StringComparison.OrdinalIgnoreCase ) ?? false ) )
					.Take( a.Int( "limit", 500 ) )
					.Select( EntryToJson )
					.ToList();
				return new { directoryId = dirId, treePath, result.RemoteCount, result.LocalOnlyCount, result.LocalAndRemoteCount, returned = rows.Count, total = result.Rows.Count, rows };
			} );

		Action<SchemaBuilder> entrySchema = static s => s
			.Integer( "entry_id", "hp.entry id", required: true )
			.Integer( "latest_version_id", "Its latest hp.version id, if known (saves a lookup)" );

		void RegDetail<T>( string name, string title, string desc, Func<EntryRow, CancellationToken, Task<T>> fetch )
			=> entries.Add( name, title, desc, entrySchema, ( a, _, ct ) => fetch( EntryFor( a ), ct ) );

		RegDetail( "history", "Entry history", "All committed versions of an entry: version id, author, modified date, size.", services.EntryDetails.GetHistoryAsync );
		RegDetail( "parents", "Where used", "Versions that reference (use) the entry's latest version — the assemblies/drawings it is used in.", services.EntryDetails.GetParentsAsync );
		RegDetail( "children", "Dependencies", "Versions the entry's latest version references (its parts/sub-assemblies).", services.EntryDetails.GetChildrenAsync );
		RegDetail( "properties", "Entry properties", "Custom property values of the entry's versions (configuration, property name, value).", services.EntryDetails.GetPropertiesAsync );
		RegDetail( "versions", "Version info",
			"Detailed fields of the entry's versions.", services.EntryDetails.GetVersionInfoAsync );

		entries.Add( "preview", "Preview image",
			"The preview image stored for a version (or extracted from a local file), base64-encoded, or null when there is none.",
			static s => s.VersionId().String( "local_path", "Instead: an absolute local file path" ),
			async ( a, ctx, token ) => {
				byte[]? bytes;
				if( a.NonEmpty( "local_path" ) is { } local ) {
					string safeLocal = ValidateLocalPreviewPath( local );
					bytes = await services.EntryDetails
						.GetLocalPreviewImageAsync( safeLocal, token )
						.ConfigureAwait( false );
				} else {
					if( !ctx.Registry.IsLoggedIn() ) {
						throw AutomationException.NotLoggedIn( "not signed in to Odoo; call session.login first" );
					}
					bytes = await services.EntryDetails
						.GetPreviewImageAsync( a.RequiredInt( "version_id" ), token )
						.ConfigureAwait( false );
				}
				return bytes is null ? null : new { mimeType = SniffImageType( bytes ), size = bytes.Length, base64 = Convert.ToBase64String( bytes ) };
			}, Read | AutomationHints.OpenWorld );

		entries.Add( "upload_preview", "Upload preview image",
			"Replaces the preview image of a version with the given PNG/JPEG/BMP/GIF/WebP (base64 or a local file path).",
			static s => s.VersionId( required: true )
				.Strings( ("base64", "Image bytes, base64"), ("file", "Or: absolute path of an image file") ),
			async ( a, _, token ) => {
				LockWorkflow( services, "Upload Preview Image" );
				byte[] bytes = await ReadPreviewBytesAsync( a, token ).ConfigureAwait( false );
				Result<bool> uploaded = await services.EntryDetails
					.UploadPreviewImageAsync( a.RequiredInt( "version_id" ), bytes, token )
					.ConfigureAwait( false );
				return new { uploaded = Unwrap( uploaded ) };
			}, OdooWrite | AutomationHints.Destructive );

		entries.Add( "directory_entry_ids", "Entry ids in a folder",
			"All hp.entry ids in a directory, optionally including subfolders and deleted entries.",
			static s => s.DirectoryId( required: true ).Booleans(
				("recursive", "Include subfolders", false), ("include_deleted", "Include deleted entries", false) ),
			( a, _, token ) => WorkflowFor( services, token ).GetDirectoryEntryIdsAsync(
				a.RequiredInt( "directory_id" ), a.Bool( "recursive", false ), a.Bool( "include_deleted", false ), token ) );

		CommandGroup files = r.Group( "files", AutomationHints.OpenWorld );

		files.Add( "open", "Open a file",
			"Opens a local file inside the vault with the desktop's default application (e.g. SolidWorks for .sldprt), or the latest remote version of an entry. Executable and script extensions are refused.",
			static s => s.Path( "Absolute local file path inside the vault" ).Integer( "entry_id", "Instead: hp.entry id to open the latest remote version of" ),
			async ( a, ctx, token ) => {
				token.ThrowIfCancellationRequested();
				int? entryId = a.Int( "entry_id" );
				if( entryId is int id ) {
					if( !ctx.Registry.IsLoggedIn() ) {
						throw AutomationException.NotLoggedIn( "not signed in to Odoo; call session.login first" );
					}
					LockWorkflow( services, "Preview Latest Remote" );
					List<VersionRow> versions = await services.EntryDetails
						.GetVersionInfoAsync( new EntryRow { Id = id }, token )
						.ConfigureAwait( false );
					string? remoteName = versions.FirstOrDefault()?.Name;
					if( string.IsNullOrWhiteSpace( remoteName ) ) {
						throw AutomationException.NotFound( $"hp.entry {id} has no latest version to open" );
					}
					if( !LocalFileWriter.IsSingleSafeFileName( remoteName ) ) {
						throw AutomationException.Invalid( $"remote file name '{remoteName}' is not a safe file name" );
					}
					if( SafeOpenPolicy.IsBlockedExtension( remoteName ) ) {
						throw new AutomationException(
							AutomationErrorCodes.Disabled,
							$"opening executable or script file '{remoteName}' is not allowed via automation" );
					}
					Result<bool> res = await services.EntryFiles.OpenLatestRemoteAsync( id, token ).ConfigureAwait( false );
					return res.Ok && res.Value
						? ( object )new { opened = true, error = ( string? )null }
						: new { opened = false, error = ( string? )( res.Error ?? $"could not open entry {id}" ) };
				}
				string rawPath = a.RequiredString( "path" );
				string path = ValidateVaultPath( rawPath );
				if( SafeOpenPolicy.IsBlockedExtension( rawPath ) || SafeOpenPolicy.IsBlockedExtension( path ) ) {
					throw new AutomationException(
						AutomationErrorCodes.Disabled,
						$"opening executable or script file '{Path.GetFileName( path )}' is not allowed via automation" );
				}
				if( File.Exists( path ) && SafeOpenPolicy.HasDisallowedUnixExecuteBit( path ) ) {
					throw new AutomationException(
						AutomationErrorCodes.Disabled,
						$"opening file '{Path.GetFileName( path )}' with Unix execute permission is not allowed via automation" );
				}
				LockWorkflow( services, "Open File" );
				token.ThrowIfCancellationRequested();
				return ( object )new { opened = services.EntryFiles.OpenFile( path ) };
			}, AutomationHints.OpenWorld | AutomationHints.Destructive );

		files.Add( "open_folder", "Open a folder",
			"Opens a local folder inside the vault in the desktop's file manager.",
			static s => s.Path( "Absolute local folder path inside the vault", required: true ),
			( a, _ ) => {
				string path = ValidateVaultPath( a.RequiredString( "path" ) );
				LockWorkflow( services, "Open Folder" );
				return new { opened = services.EntryFiles.OpenFolder( path ) };
			}, AutomationHints.OpenWorld | AutomationHints.Destructive );

		files.Add( "list_local", "List local folder",
			"Files and subfolders physically present in a local folder inside the vault (no server call).",
			static s => s.Path( "Absolute local folder path inside the vault (default: vault root)" ).Limit( 1000, "Maximum items", max: 10_000, min: 1 ),
			static ( a, _ ) => {
				string path = ValidateVaultPath( a.NonEmpty( "path" ) ?? PwaPaths.Vault );
				DirectoryInfo dir = new( path );
				if( !dir.Exists ) {
					throw AutomationException.NotFound( $"'{path}' does not exist" );
				}
				int limit = Math.Clamp( a.Int( "limit", 1000 ), 1, 10_000 );
				return dir.EnumerateFileSystemInfos( "*", FileOps.ShallowEnumOptions )
					.Where( static i => !PwaPaths.IsReparsePointOrSymlink( i.FullName ) )
					.Take( limit )
					.Select( static i => new {
						name = i.Name,
						path = i.FullName,
						isDirectory = i is DirectoryInfo,
						size = ( i as FileInfo )?.Length,
						modified = i.LastWriteTime,
						serverPath = PwaPaths.ToServerName( i.FullName ),
					} )
					.ToList();
			}, Read );
	}

	// ------------------------------------------------------------------ search & graph

	private static void RegisterSearchAndGraph( AutomationRegistry r, CoreAutomationServices services )
	{
		CommandGroup search = r.Group( "search", OdooRead );

		search.Add( "entries", "Search the vault",
			"Searches vault entries by file name and/or property values, like the Search Vault panel. 'comparer' is an Odoo operator for the name "
				+ "(ilike = contains, =ilike = exact case-insensitive with % wildcards, = exact). Results give entry id, name and server directory.",
			static s => s.String( "file_name", "Name or fragment; empty to match all", @default: "" )
				.String( "comparer", "Odoo operator for the name", @default: "ilike", @enum: [ "ilike", "=ilike", "like", "=like", "=", "not ilike" ] )
				.Booleans(
					("checked_out_to_me", "Only entries checked out to the signed-in user", false),
					("deleted", "Only entries logically deleted on the server", false),
					("local_only", "Only local files that are not on the server", false) )
				.Integer( "max_results", "Maximum results", @default: 200, minimum: 1, maximum: 100_000 )
				.ObjectArray(
					"properties",
					"Property filters: {property_id (hp.property id, see search.properties), operator (Equal, NotEqual, Like, ILike, GreaterThan, …), value}",
					static item => item.Integer( "property_id", "", required: true )
						.Enum<Operators>( "operator", "" )
						.String( "value", "", required: true ) ),
			async ( a, _, token ) => {
				EntrySearchQuery query = new(
					a.String( "file_name" ) ?? "", a.String( "comparer" ) ?? "ilike",
					a.Bool( "checked_out_to_me", false ), a.Bool( "deleted", false ), a.Bool( "local_only", false ),
					a.Int( "max_results", 200 ), ParseSearchProperties( a, services ) );
				List<SearchRow> rows = Unwrap( await services.Search.SearchWithStatusAsync( query, token ).ConfigureAwait( false ) );
				return rows.Select( row => new { id = row.Id, name = row.Name, directory = row.Directory, treeSegments = services.Search.TreeSegmentsBelowRoot( row ) } ).ToList();
			} );

		search.Add( "properties", "Searchable properties",
			"The properties that search.entries can filter on: id, name and whether the value is text/date.",
			( _, _ ) => services.Search.GetSearchableProperties()
				.Select( static p => new { id = p.ID, name = p.Name, p.IsTextOrDate } )
				.ToList(),
			Read | AutomationHints.RequiresLogin );

		r.Group( "graph", OdooRead ).Add( "load", "Dependency graph",
			"Loads the dependency graph around the given entries: direction Children (what they use), Parents (where they are used) or Both. "
				+ "Returns nodes and links as the Dependency Graph page draws them.",
			static s => s.EntryIds( "Root hp.entry ids", required: true )
				.Enum<GraphDirection>( "direction", "Children, Parents or Both", @default: "Children" ),
			static async ( a, _, token ) => {
				GraphDirection dir = a.Enum<GraphDirection>( "direction" ) ?? GraphDirection.Children;
				return Unwrap( await DependencyGraphLoader
					.LoadAsync( a.IntList( "entry_ids", required: true ), dir, token )
					.ConfigureAwait( false ) );
			} );
	}

	// ------------------------------------------------------------------ paths, settings, logs

	private static void RegisterPathsSettingsLogs( AutomationRegistry r, CoreAutomationServices services )
	{
		r.Group( "paths", Read ).Add( "convert", "Convert paths",
			"Converts between a server path (hp.directory complete_name / entry path, backslash-separated, starting with the root folder name) "
				+ "and the absolute local path in the vault. Give exactly one of server_path or local_path.",
			static s => s.Strings( ("server_path", "Server-side path"), ("local_path", "Absolute local path") ),
			static ( a, _ ) => {
				if( a.NonEmpty( "server_path" ) is { } server )
					return new { serverPath = server, localPath = PwaPaths.ToAbsolute( server ), relative = PwaPaths.ToRelative( server ) };
				string local = a.RequiredString( "local_path" );
				return new { serverPath = PwaPaths.ToServerName( local ), localPath = local, insideVault = PwaPaths.IsInside( local ), serverDirectory = PwaPaths.ToServerDirectory( local ) };
			} );

		r.Group( "config", Read ).Add( "get", "Client configuration",
			"Current client configuration: vault path, Odoo connection (no password), and HackPDM defaults.",
			static ( _, _ ) => {
				OdooDefaults odoo = OdooDefaults.Instance;
				return new {
					vault = PwaPaths.Vault,
					temporaryPath = PdmConstants.TemporaryPath,
					hack = HackDefaults.Instance,
					odoo = new {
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

		if( services.Settings is { } settings ) {
			CommandGroup cfg = r.Group( "settings", Read );

			cfg.Add( "get", "Read a setting",
				"Reads one key from the app settings store (settings.json). Security-sensitive keys (Automation*, Odoo connection, vault/temp paths, profiles, secrets) cannot be read via automation.",
				static s => s.String( "key", "Setting key", required: true ),
				( a, _ ) => {
					string key = a.RequiredString( "key" );
					if( IsBlockedSettingKey( key ) ) {
						throw new AutomationException(
							AutomationErrorCodes.Disabled,
							$"setting '{key}' is security-sensitive and cannot be read via automation" );
					}
					return new { key, exists = settings.Contains( key ), value = settings.Get<JsonElement?>( key ) };
				} );

			cfg.Add( "set", "Write a setting",
				"Writes one key to the app settings store. Security-sensitive keys (Automation*, Odoo connection, vault/temp paths, profiles, secrets) cannot be modified via automation. Some settings only take effect after a restart or re-login.",
				static s => s.String( "key", "Setting key", required: true )
					.Any( "value", "New value (any JSON)", required: true ),
				( a, ctx ) => {
					string key = a.RequiredString( "key" );
					JsonElement value = a.Required( "value" );
					if( IsBlockedSettingKey( key ) ) {
						throw new AutomationException(
							AutomationErrorCodes.Disabled,
							$"setting '{key}' is security-sensitive and cannot be modified via automation" );
					}
					ctx.Registry.Policy.ThrowIfRefused( $"settings.set.{key}", isReadOnly: false, isDestructive: true, "settings.set" );
					using IDisposable lease = services.Workflow().OperationLock.AcquireOrThrow( "Save Settings" );
					settings.Set( key, value );
					return new { key, written = true };
				}, AutomationHints.Idempotent | AutomationHints.Destructive );
		}

		r.Group( "logs", Read ).Add( "tail", "Read the client log",
			"The last lines of today's client log file (diagnostics, RPC errors, warnings). Secrets are redacted by the logger.",
			static s => s.Integer( "lines", "Number of lines", @default: 200, minimum: 1, maximum: 5000 )
				.String( "contains", "Only lines containing this (case-insensitive)" ),
			static async ( a, _, token ) => {
				await HackLogger.FlushAsync( token ).ConfigureAwait( false );
				DirectoryInfo dir = new( HackLogger.LogDirectory );
				FileInfo? latest = dir.Exists
					? dir.GetFiles( "hackpdm-*.log" ).OrderByDescending( static f => f.LastWriteTimeUtc ).FirstOrDefault()
					: null;
				if( latest is null )
					return new { file = ( string? )null, lines = Array.Empty<string>() };
				string[] lines = await ReadTailLinesAsync(
					latest.FullName, Math.Clamp( a.Int( "lines", 200 ), 1, 5000 ), a.String( "contains" ), token )
					.ConfigureAwait( false );
				return new { file = ( string? )latest.FullName, lines };
			} );

		CommandGroup telemetry = r.Group( "telemetry", Read );

		telemetry.Add( "status", "Telemetry and logging status",
			"Reports local general logging opt-in state, effective error/crash telemetry policy, pending rollup/outbox counts, and delivery health.",
			( _, _ ) => {
				if( services.Telemetry is { } service ) {
					TelemetryRuntimeSnapshot snap = service.GetSnapshot();
					return (object)new {
						generalLoggingEnabled = HackLogger.IsGeneralLoggingEnabled,
						logLevel = HackLogger.MinimumLevel.ToString(),
						configured = true,
						serverMode = TelemetryPolicy.ToServerString( snap.ServerMode ),
						localPreference = snap.LocalPreference.ToString(),
						envDisabled = snap.EnvDisabled,
						effectiveMode = TelemetryPolicy.ToServerString( snap.EffectiveMode ),
						isAuthenticated = snap.IsAuthenticated,
						pendingRollupCount = snap.PendingRollupCount,
						pendingOutboxCount = snap.PendingOutboxCount,
						totalAccepted = snap.TotalAccepted,
						totalDropped = snap.TotalDropped,
						lastFlushUtc = snap.LastFlushUtc,
						lastError = snap.LastError,
						rateLimited = snap.RateLimited,
						diagnosticsUploadEnabled = snap.DiagnosticsUploadEnabled,
						maxBundleMb = snap.MaxBundleMb,
						retentionDays = snap.RetentionDays,
						summary = TelemetryPolicy.FormatPolicySummary( snap ),
					};
				}

				return new {
					generalLoggingEnabled = HackLogger.IsGeneralLoggingEnabled,
					logLevel = HackLogger.MinimumLevel.ToString(),
					configured = false,
					serverMode = TelemetryPolicy.ServerModeOff,
					localPreference = HackDefaults.Instance.TelemetryPreference.ToString(),
					envDisabled = TelemetryPolicy.IsEnvDisabled( Environment.GetEnvironmentVariable( TelemetryPolicy.TelemetryEnvVar ) ),
					effectiveMode = TelemetryPolicy.ServerModeOff,
					isAuthenticated = OdooDefaults.Instance.OdooId > 0,
					pendingRollupCount = 0,
					pendingOutboxCount = 0,
					totalAccepted = 0L,
					totalDropped = 0L,
					lastFlushUtc = (DateTimeOffset?)null,
					lastError = (string?)null,
					rateLimited = false,
					diagnosticsUploadEnabled = OdooDefaults.Instance.ClientDiagnosticsUploadEnabled,
					maxBundleMb = OdooDefaults.Instance.TelemetryMaxBundleMb,
					retentionDays = OdooDefaults.Instance.TelemetryRetentionDays,
					summary = "Telemetry service not configured.",
				};
			}, Read );

		telemetry.Add( "flush", "Flush pending telemetry",
			"Attempts to flush pending rolled-up errors and outbox crash reports to Odoo immediately.",
			async ( _, _, token ) => {
				if( services.Telemetry is not { } service ) {
					return (object)new { flushed = false, reason = "telemetry service not configured" };
				}

				bool flushed = await service.FlushAsync( token ).ConfigureAwait( false );
				TelemetryRuntimeSnapshot snap = service.GetSnapshot();
				return new {
					flushed,
					pendingRollupCount = snap.PendingRollupCount,
					pendingOutboxCount = snap.PendingOutboxCount,
					totalAccepted = snap.TotalAccepted,
					totalDropped = snap.TotalDropped,
					lastError = snap.LastError,
					rateLimited = snap.RateLimited,
				};
			}, OdooWrite );
	}

	// ------------------------------------------------------------------ helpers

	private static string ValidateVaultPath( string raw )
	{
		if( string.IsNullOrWhiteSpace( raw ) || !Path.IsPathFullyQualified( raw ) )
			throw AutomationException.Invalid( $"'{raw}' is not inside the vault '{PwaPaths.Vault}'" );

		string fullPath;
		try {
			fullPath = Path.GetFullPath( raw );
		} catch( Exception ex ) when( ex is ArgumentException or NotSupportedException or PathTooLongException ) {
			throw AutomationException.Invalid( $"'{raw}' is not a valid vault path: {ex.Message}" );
		}

		if( !PwaPaths.IsInside( raw ) || !PwaPaths.IsInside( fullPath ) )
			throw AutomationException.Invalid( $"'{raw}' is not inside the vault '{PwaPaths.Vault}'" );
		return fullPath;
	}

	private static string ValidateLocalPreviewPath( string raw )
	{
		if( string.IsNullOrWhiteSpace( raw )
			|| ShellLauncher.HasControlChars( raw )
			|| !Path.IsPathFullyQualified( raw ) ) {
			throw AutomationException.Invalid(
				$"'{raw}' must be a non-symlink file inside the vault or temporary directory" );
		}

		string fullPath;
		try {
			fullPath = Path.GetFullPath( raw );
		} catch( Exception ex ) when( ex is ArgumentException or NotSupportedException or PathTooLongException ) {
			throw AutomationException.Invalid( $"'{raw}' is not a valid local preview path: {ex.Message}" );
		}

		bool insideVault = PwaPaths.IsInsideDirectory( raw, PwaPaths.Vault, allowRoot: false )
			&& PwaPaths.IsInsideDirectory( fullPath, PwaPaths.Vault, allowRoot: false );
		bool insideTemp = PwaPaths.IsInsideDirectory( raw, PdmConstants.TemporaryPath, allowRoot: false )
			&& PwaPaths.IsInsideDirectory( fullPath, PdmConstants.TemporaryPath, allowRoot: false );
		if( ( !insideVault && !insideTemp )
			|| PwaPaths.IsReparsePointOrSymlink( raw )
			|| PwaPaths.IsReparsePointOrSymlink( fullPath ) ) {
			throw AutomationException.Invalid(
				$"'{raw}' must be a non-symlink file inside the vault or temporary directory" );
		}
		if( Directory.Exists( fullPath ) ) {
			throw AutomationException.Invalid( $"'{raw}' must be a regular file" );
		}
		return fullPath;
	}

	private static HpSetting[]? FilterLookupSettings( HpSetting[]? settings )
	{
		if( settings is null ) {
			return null;
		}
		return settings
			.Where( static s => !IsBlockedSettingKey( s.name ?? string.Empty ) )
			.ToArray();
	}

	internal static bool IsBlockedSettingKey( string key )
	{
		if( string.IsNullOrWhiteSpace( key ) ) {
			return true;
		}
		string trimmed = key.Trim();
		if( trimmed.StartsWith( "Automation", StringComparison.OrdinalIgnoreCase )
			|| s_blockedSettingKeys.Contains( trimmed ) ) {
			return true;
		}
		foreach( string token in s_blockedSettingTokens ) {
			if( trimmed.Contains( token, StringComparison.OrdinalIgnoreCase ) ) {
				return true;
			}
		}
		return false;
	}

	private static async Task<byte[]> ReadPreviewBytesAsync( AutomationArgs a, CancellationToken token )
	{
		if( a.NonEmpty( "file" ) is { } rawFile ) {
			string file = ValidateVaultPath( rawFile );
			if( PwaPaths.IsReparsePointOrSymlink( file ) ) {
				throw AutomationException.Invalid( $"'{rawFile}' must not be a symbolic link or reparse point" );
			}
			if( Directory.Exists( file ) ) {
				throw AutomationException.Invalid( $"'{rawFile}' must be a regular file" );
			}
			FileInfo info = new( file );
			if( !info.Exists ) {
				throw AutomationException.NotFound( $"'{file}' does not exist" );
			}
			FileAttributes attrs = info.Attributes;
			if( ( attrs & ( FileAttributes.Directory | FileAttributes.Device | FileAttributes.ReparsePoint ) ) != 0 ) {
				throw AutomationException.Invalid( $"'{rawFile}' must be a regular file" );
			}
			if( info.Length <= 0 ) {
				throw AutomationException.Invalid( $"'{rawFile}' is empty" );
			}
			if( info.Length > PreviewImageValidator.MaxBytes ) {
				throw AutomationException.Invalid(
					$"'{rawFile}' exceeds maximum preview size of {PreviewImageValidator.MaxBytes} bytes" );
			}
			return await ReadBoundedRegularFileAsync( file, PreviewImageValidator.MaxBytes, token ).ConfigureAwait( false );
		}

		string b64 = a.RequiredString( "base64" );
		int maxBase64Chars = ( ( PreviewImageValidator.MaxBytes + 2 ) / 3 * 4 ) + 4096;
		if( b64.Length > maxBase64Chars ) {
			throw AutomationException.Invalid(
				$"base64 preview payload exceeds maximum size of {PreviewImageValidator.MaxBytes} bytes" );
		}
		try {
			byte[] bytes = Convert.FromBase64String( b64 );
			if( bytes.Length > PreviewImageValidator.MaxBytes ) {
				throw AutomationException.Invalid(
					$"preview image exceeds maximum size of {PreviewImageValidator.MaxBytes} bytes" );
			}
			return bytes;
		} catch( FormatException ) {
			throw AutomationArgs.Invalid( "base64", "valid base64-encoded image bytes" );
		}
	}

	private static async Task<byte[]> ReadBoundedRegularFileAsync( string filePath, int maxBytes, CancellationToken token )
	{
		await using FileStream stream = new(
			filePath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 16 * 1024, useAsync: true );
		if( !stream.CanSeek ) {
			throw AutomationException.Invalid( $"'{filePath}' must be a regular seekable file" );
		}
		long length = stream.Length;
		if( length <= 0 || length > maxBytes ) {
			throw AutomationException.Invalid(
				$"'{filePath}' must be between 1 and {maxBytes} bytes" );
		}

		using MemoryStream buffer = new( (int)length );
		byte[] chunk = new byte[ Math.Min( 16 * 1024, maxBytes ) ];
		long totalRead = 0;
		while( true ) {
			int read = await stream.ReadAsync( chunk.AsMemory(), token ).ConfigureAwait( false );
			if( read == 0 ) {
				break;
			}
			totalRead += read;
			if( totalRead > maxBytes ) {
				throw AutomationException.Invalid(
					$"'{filePath}' exceeds maximum preview size of {maxBytes} bytes" );
			}
			buffer.Write( chunk, 0, read );
		}
		return buffer.ToArray();
	}

	private static async Task<string[]> ReadTailLinesAsync( string path, int keep, string? contains, CancellationToken token )
	{
		await using FileStream fs = new( path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete );
		using StreamReader reader = new( fs );
		Queue<string> tail = new( keep );
		while( await reader.ReadLineAsync( token ).ConfigureAwait( false ) is { } line ) {
			if( contains is not null && !line.Contains( contains, StringComparison.OrdinalIgnoreCase ) )
				continue;
			if( tail.Count == keep )
				tail.Dequeue();
			tail.Enqueue( line );
		}
		return [ .. tail ];
	}

	private static EntryRow EntryFor( AutomationArgs a )
		=> new() { Id = a.RequiredInt( "entry_id" ), LatestId = a.Int( "latest_version_id" ) };

	private static async Task<(DirectoryNode Tree, DirectoryNode Node, string[] Segments)> LoadTreeNodeAsync(
		AutomationArgs a, CoreAutomationServices services, CancellationToken token )
	{
		DirectoryNode tree = await services.DirectoryTree.LoadAsync( null, token ).ConfigureAwait( false )
			?? throw AutomationException.ServerError( "could not load the directory tree" );
		string[] segments = a.PathSegments();
		DirectoryNode node = segments.Length == 0 ? tree : tree.FindBySegments( segments )
			?? throw AutomationException.NotFound( $"folder '{a.String( "path" )}' not found" );
		return (tree, node, segments);
	}

	private static string RootName( DirectoryNode? tree )
		=> tree?.Name ?? OdooDefaults.Instance.HpDirectoryRoot?.name ?? "root";

	private static async Task<(int? DirectoryId, string TreePath)> ResolveDirectoryAsync(
		AutomationArgs a, CoreAutomationServices services, CancellationToken token )
	{
		if( a.Int( "directory_id" ) is int id ) {
			DirectoryNode? tree = await services.DirectoryTree.LoadAsync( null, token ).ConfigureAwait( false );
			string rootName = RootName( tree );
			return (id, ( tree is null ? null : FindPath( tree, id, rootName ) ) ?? rootName);
		}
		(DirectoryNode loadedTree, DirectoryNode node, string[] segments) = await LoadTreeNodeAsync( a, services, token ).ConfigureAwait( false );
		string root = RootName( loadedTree );
		string treePath = segments.Length == 0 ? root : root + "\\" + string.Join( '\\', segments );
		return (node.DirectoryId == 0 ? null : node.DirectoryId, treePath);
	}

	private static string? FindPath( DirectoryNode node, int id, string path )
		=> node.DirectoryId == id
			? path
			: node.Children.Select( c => FindPath( c, id, path + "\\" + c.Name ) ).FirstOrDefault( static f => f is not null );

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
		if( depth > 0 && node.Children.Count > 0 ) {
			json[ "children" ] = AutomationJson.ToJsonArray( node.Children.Select( c => ( JsonNode )TreeToJson(
				c, path.Length == 0 ? c.Name : path + "/" + c.Name, depth - 1 ) ) );
		}
		return json;
	}

	private static string SniffImageType( byte[] b )
		=> ImageSignatures.FirstOrDefault( s => b.Length >= s.MinLen && b[ s.Offset ] == s.B0 && b[ s.Offset + 1 ] == s.B1 ).Mime
			?? "application/octet-stream";

	private static List<SearchPropertiesRow> ParseSearchProperties( AutomationArgs a, CoreAutomationServices services )
	{
		if( !a.TryGet( "properties", out JsonElement arr ) )
			return [];
		if( arr.ValueKind != JsonValueKind.Array )
			throw AutomationArgs.Invalid( "properties", "an array of property filters" );

		Dictionary<int, SearchPropertiesRow> known = services.Search.GetSearchableProperties().ToDictionary( static p => p.ID );
		List<SearchPropertiesRow> props = [];
		foreach( JsonElement p in arr.EnumerateArray() ) {
			if( p.ValueKind != JsonValueKind.Object )
				throw AutomationArgs.Invalid( "properties", "an array of objects with property_id and value" );
			if( !p.TryGetProperty( "property_id", out JsonElement idEl ) || idEl.ValueKind != JsonValueKind.Number || !idEl.TryGetInt32( out int id ) )
				throw AutomationArgs.Invalid( "properties", "objects with an integer 'property_id'" );
			AutomationArgs item = new( p );
			Operators op = Operators.ILike;
			if( item.TryGet( "operator", out JsonElement o ) ) {
				string? rawOp = o.ValueKind == JsonValueKind.String ? o.GetString() : null;
				if( string.IsNullOrWhiteSpace( rawOp )
					|| !Enum.TryParse( rawOp, true, out op )
					|| !Enum.IsDefined( op )
					|| !string.Equals( Enum.GetName( op ), rawOp.Trim(), StringComparison.OrdinalIgnoreCase ) ) {
					throw AutomationArgs.Invalid(
						"properties",
						$"valid operator ({string.Join( ", ", Enum.GetNames<Operators>() )})" );
				}
			}
			SearchPropertiesRow? meta = known.GetValueOrDefault( id );
			props.Add( new SearchPropertiesRow {
				ID = id,
				Name = meta?.Name,
				Comparer = op,
				Value = item.String( "value" ),
				IsTextOrDate = meta?.IsTextOrDate ?? true,
			} );
		}
		return props;
	}
}