using System.Text.Json;
using System.Text.Json.Nodes;

using HackPDM.Core.Configuration;
using HackPDM.Core.Graph;
using HackPDM.Core.Odoo;
using HackPDM.Core.Odoo.Models;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;

namespace HackPDM.Core.Automation;

/// <summary>Outcome of a tracked PDM operation as reported by the host's operation reporter.</summary>
public sealed record OperationOutcome( bool CompletedWithoutErrors, bool HadErrors, bool WasCancelled );

/// <summary>The services the UI-independent commands run against. The desktop app passes its composition-root instances.</summary>
public sealed class CoreAutomationServices
{
	public required Func<IPdmWorkflowService> Workflow { get; init; }
	public IEntryDetailsService EntryDetails { get; init; } = new EntryDetailsService();
	public IEntrySearchService Search { get; init; } = new EntrySearchService();
	public IDirectoryTreeService DirectoryTree { get; init; } = new DirectoryTreeService();
	public IEntryListService EntryList { get; init; } = new EntryListService();
	public IEntryFileService EntryFiles { get; init; } = new EntryFileService();
	public ISettingsProvider? Settings { get; init; }
	public LoginSession? Session { get; init; }

	/// <summary>
	/// Runs a workflow call inside the host's operation tracking (status window, error/cancel capture).
	/// Default: runs it and reports success unless it throws.
	/// </summary>
	public Func<Func<Task>, Task<OperationOutcome>> TrackOperation { get; init; } = static async op =>
	{
		await op().ConfigureAwait( false );
		return new OperationOutcome( true, false, false );
	};

	/// <summary>Called after an operation that changed server or vault state, so open views can refresh.</summary>
	public Action? AfterStateChange { get; init; }
}

/// <summary>
/// Registers the commands that need no UI: raw Odoo access, PDM workflows, entries, search, dependency graph,
/// paths, settings and logs.
/// </summary>
public static class CoreAutomationCommands
{
	private const AutomationHints Read = AutomationHints.ReadOnly | AutomationHints.Idempotent;
	private const AutomationHints OdooRead = Read | AutomationHints.OpenWorld | AutomationHints.RequiresLogin;
	private const AutomationHints OdooWrite = AutomationHints.OpenWorld | AutomationHints.RequiresLogin;

	private const string DialogsArgDescription =
		"How dialogs raised by the operation are handled: 'auto_ok' (default; OK-only notices are answered, questions are shown and must be answered with dialogs.respond), "
		+ "'auto_accept' (answer Yes/OK to everything), 'auto_decline' (answer No/Cancel to everything), 'show' (show all; answer each with dialogs.respond).";

	public static void Register( AutomationRegistry registry, CoreAutomationServices services )
	{
		RegisterSession( registry, services );
		RegisterOdoo( registry );
		RegisterPdm( registry, services );
		RegisterDirectoriesAndEntries( registry, services );
		RegisterSearchAndGraph( registry, services );
		RegisterPathsSettingsLogs( registry, services );
	}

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

	// ------------------------------------------------------------------ odoo

	private static void RegisterOdoo( AutomationRegistry r )
	{
		r.Register(
			"odoo.models",
			"HackPDM Odoo models",
			"The Odoo models HackPDM uses, with their technical names. Any other installed model can also be queried with the odoo.* commands.",
			null,
			Read,
			( _, _ ) => new[]
			{
				new { model = HpDirectory.ModelName, purpose = "Vault folders (tree via parent_id; complete_name is the full path)" },
				new { model = HpEntry.ModelName, purpose = "Files in the vault (one per path); checkout_user/checkout_node, deleted, latest_version_id" },
				new { model = HpVersion.ModelName, purpose = "Committed versions of an entry; checksum, file_size, parent_ids/child_ids dependencies" },
				new { model = HpVersionProperty.ModelName, purpose = "Property values (custom properties) per version" },
				new { model = "hp.version.relationship", purpose = "Parent/child dependency links between versions" },
				new { model = HpPDMCommit.ModelName, purpose = "Commits grouping versions" },
				new { model = "hp.node", purpose = "Workstations" },
				new { model = "hp.type", purpose = "File types by extension" },
				new { model = "hp.category", purpose = "File categories" },
				new { model = "hp.property", purpose = "Property definitions" },
				new { model = "hp.entry.name.filter", purpose = "Ignored file name patterns" },
				new { model = "hp.settings", purpose = "Server-side HackPDM settings" },
				new { model = "hp.release", purpose = "Releases (if the release module is installed)" },
				new { model = "hp.record.staged", purpose = "Staged records during a commit" },
				new { model = "res.users", purpose = "Odoo users" },
				new { model = "ir.attachment", purpose = "Stored file contents and previews" },
			} );

		r.Register(
			"odoo.version",
			"Odoo server version",
			"Calls common.version on the configured Odoo server (works without signing in) and returns its version info.",
			null,
			Read | AutomationHints.OpenWorld,
			async ( _, _, token ) => Unwrap( await OdooRpc.CallAsync( "common", "version", [], 5000, token ).ConfigureAwait( false ) ) );

		r.Register(
			"odoo.search_read",
			"Search and read records",
			"Odoo search_read: records of 'model' matching 'domain' with the listed 'fields'. Domains use Odoo syntax, e.g. [[\"name\",\"ilike\",\"bracket\"],[\"deleted\",\"=\",false]]. "
				+ "Always pass 'fields' and a 'limit' to keep results small. Many2one fields come back as [id, display_name].",
			s => s.String( "model", "Technical model name, e.g. hp.entry", required: true )
				.Array( "domain", "Odoo domain (list of [field, operator, value] triples and '&','|','!' operators); default []" )
				.StringArray( "fields", "Fields to return (default: all — avoid, it can be large)" )
				.Integer( "limit", "Maximum records", @default: 80, minimum: 1, maximum: 100_000 )
				.Integer( "offset", "Records to skip", @default: 0, minimum: 0 )
				.String( "order", "Sort, e.g. 'name asc, id desc'" )
				.Object( "context", "Odoo context (e.g. {\"active_test\": false} to include archived records)" ),
			OdooRead,
			async ( a, _, token ) =>
			{
				JsonObject kwargs = new()
				{
					[ "domain" ] = DomainNode( a ),
					[ "fields" ] = new JsonArray( [ .. a.StringList( "fields" ).Select( f => (JsonNode)f ) ] ),
					[ "limit" ] = a.Int( "limit", 80 ),
					[ "offset" ] = a.Int( "offset", 0 ),
				};
				if( a.String( "order" ) is { Length: > 0 } order )
					kwargs[ "order" ] = order;
				AddContext( a, kwargs );
				return await ExecuteKwAsync( a.RequiredString( "model" ), "search_read", [], kwargs, OdooRpc.LongTimeout, token ).ConfigureAwait( false );
			} );

		r.Register(
			"odoo.search",
			"Search record ids",
			"Odoo search: ids of 'model' records matching 'domain'.",
			s => s.String( "model", "Technical model name", required: true )
				.Array( "domain", "Odoo domain; default []" )
				.Integer( "limit", "Maximum ids", @default: 1000, minimum: 1 )
				.Integer( "offset", "Ids to skip", @default: 0, minimum: 0 )
				.String( "order", "Sort, e.g. 'id desc'" )
				.Object( "context", "Odoo context" ),
			OdooRead,
			async ( a, _, token ) =>
			{
				JsonObject kwargs = new() { [ "limit" ] = a.Int( "limit", 1000 ), [ "offset" ] = a.Int( "offset", 0 ) };
				if( a.String( "order" ) is { Length: > 0 } order )
					kwargs[ "order" ] = order;
				AddContext( a, kwargs );
				return await ExecuteKwAsync( a.RequiredString( "model" ), "search", [ DomainNode( a ) ], kwargs, OdooRpc.LongTimeout, token ).ConfigureAwait( false );
			} );

		r.Register(
			"odoo.search_count",
			"Count records",
			"Odoo search_count: how many 'model' records match 'domain'.",
			s => s.String( "model", "Technical model name", required: true ).Array( "domain", "Odoo domain; default []" ).Object( "context", "Odoo context" ),
			OdooRead,
			async ( a, _, token ) =>
			{
				JsonObject kwargs = [];
				AddContext( a, kwargs );
				return await ExecuteKwAsync( a.RequiredString( "model" ), "search_count", [ DomainNode( a ) ], kwargs, OdooRpc.LongTimeout, token ).ConfigureAwait( false );
			} );

		r.Register(
			"odoo.read",
			"Read records by id",
			"Odoo read: the given 'fields' of the records 'ids' of 'model'.",
			s => s.String( "model", "Technical model name", required: true )
				.IntegerArray( "ids", "Record ids", required: true, minItems: 1 )
				.StringArray( "fields", "Fields to return (default all)" )
				.Object( "context", "Odoo context" ),
			OdooRead,
			async ( a, _, token ) =>
			{
				JsonObject kwargs = [];
				if( a.StringList( "fields" ) is { Count: > 0 } fields )
					kwargs[ "fields" ] = new JsonArray( [ .. fields.Select( f => (JsonNode)f ) ] );
				AddContext( a, kwargs );
				JsonArray ids = [ .. a.IntList( "ids", required: true ).Select( i => (JsonNode)i ) ];
				return await ExecuteKwAsync( a.RequiredString( "model" ), "read", [ ids ], kwargs, OdooRpc.LongTimeout, token ).ConfigureAwait( false );
			} );

		r.Register(
			"odoo.fields_get",
			"Describe a model's fields",
			"Odoo fields_get: field names, types, labels, relations and selection values of 'model'. Use it before building domains or writes.",
			s => s.String( "model", "Technical model name", required: true )
				.StringArray( "attributes", "Field attributes to return", minItems: 0 ),
			OdooRead,
			async ( a, _, token ) =>
			{
				IReadOnlyList<string> attrs = a.StringList( "attributes" );
				JsonObject kwargs = new()
				{
					[ "attributes" ] = new JsonArray( [ .. ( attrs.Count > 0 ? attrs : [ "string", "type", "relation", "required", "readonly", "selection", "help" ] ).Select( x => (JsonNode)x ) ] ),
				};
				return await ExecuteKwAsync( a.RequiredString( "model" ), "fields_get", [], kwargs, OdooRpc.LongTimeout, token ).ConfigureAwait( false );
			} );

		r.Register(
			"odoo.create",
			"Create records",
			"Odoo create: creates one record from 'values' (or several from 'values_list') in 'model' and returns the new id(s). "
				+ "Prefer the pdm.* commands for vault files; writing hp.* records directly bypasses the client's safeguards.",
			s => s.String( "model", "Technical model name", required: true )
				.Object( "values", "Field values of one record" )
				.Array( "values_list", "Field values of several records" )
				.Object( "context", "Odoo context" ),
			OdooWrite,
			async ( a, _, token ) =>
			{
				JsonNode payload = a.Has( "values_list" )
					? JsonNode.Parse( a.Required( "values_list" ).GetRawText() )!
					: JsonNode.Parse( a.Required( "values" ).GetRawText() )!;
				JsonObject kwargs = [];
				AddContext( a, kwargs );
				return await ExecuteKwAsync( a.RequiredString( "model" ), "create", [ payload ], kwargs, OdooRpc.BulkTimeout, token ).ConfigureAwait( false );
			} );

		r.Register(
			"odoo.write",
			"Update records",
			"Odoo write: sets 'values' on the records 'ids' of 'model'. Returns true on success.",
			s => s.String( "model", "Technical model name", required: true )
				.IntegerArray( "ids", "Record ids", required: true, minItems: 1 )
				.Object( "values", "Field values to set", required: true )
				.Object( "context", "Odoo context" ),
			OdooWrite,
			async ( a, _, token ) =>
			{
				JsonArray ids = [ .. a.IntList( "ids", required: true ).Select( i => (JsonNode)i ) ];
				JsonObject kwargs = [];
				AddContext( a, kwargs );
				return await ExecuteKwAsync( a.RequiredString( "model" ), "write", [ ids, JsonNode.Parse( a.Required( "values" ).GetRawText() )! ], kwargs, OdooRpc.BulkTimeout, token ).ConfigureAwait( false );
			} );

		r.Register(
			"odoo.unlink",
			"Delete records",
			"Odoo unlink: permanently deletes the records 'ids' of 'model'. Irreversible. For vault files use pdm.delete (logical, restorable) instead.",
			s => s.String( "model", "Technical model name", required: true )
				.IntegerArray( "ids", "Record ids", required: true, minItems: 1 )
				.Object( "context", "Odoo context" ),
			OdooWrite | AutomationHints.Destructive,
			async ( a, _, token ) =>
			{
				JsonArray ids = [ .. a.IntList( "ids", required: true ).Select( i => (JsonNode)i ) ];
				JsonObject kwargs = [];
				AddContext( a, kwargs );
				return await ExecuteKwAsync( a.RequiredString( "model" ), "unlink", [ ids ], kwargs, OdooRpc.BulkTimeout, token ).ConfigureAwait( false );
			} );

		r.Register(
			"odoo.execute",
			"Call a model method",
			"Calls any public method of an Odoo model (execute_kw) with positional 'args' and keyword 'kwargs', e.g. model=hp.entry method=get_entries. "
				+ "This can change or delete data depending on the method.",
			s => s.String( "model", "Technical model name", required: true )
				.String( "method", "Model method name", required: true )
				.Array( "args", "Positional arguments; default []" )
				.Object( "kwargs", "Keyword arguments; default {}" )
				.Integer( "timeout_ms", "RPC timeout", @default: OdooRpc.BulkTimeout, minimum: 1000, maximum: 600_000 ),
			OdooWrite | AutomationHints.Destructive,
			async ( a, _, token ) =>
			{
				JsonArray args = a.TryGet( "args", out JsonElement raw ) && raw.ValueKind == JsonValueKind.Array
					? (JsonArray)JsonNode.Parse( raw.GetRawText() )!
					: [];
				JsonObject kwargs = a.TryGet( "kwargs", out JsonElement kw ) && kw.ValueKind == JsonValueKind.Object
					? (JsonObject)JsonNode.Parse( kw.GetRawText() )!
					: [];
				return await ExecuteKwAsync( a.RequiredString( "model" ), a.RequiredString( "method" ), [ .. args.Select( n => n?.DeepClone() ) ], kwargs, a.Int( "timeout_ms", OdooRpc.BulkTimeout ), token ).ConfigureAwait( false );
			} );

		r.Register(
			"odoo.call",
			"Raw JSON-RPC call",
			"Lowest-level escape hatch: POSTs a JSON-RPC call (service/method/args) to the Odoo server's /jsonrpc endpoint. "
				+ "For 'object' service calls the db/uid/password prefix is NOT added for you; use odoo.execute for model methods.",
			s => s.String( "service", "Odoo service: common, object, db", required: true )
				.String( "method", "Service method, e.g. version, execute_kw", required: true )
				.Array( "args", "Positional arguments" )
				.Integer( "timeout_ms", "RPC timeout", @default: OdooRpc.BulkTimeout ),
			AutomationHints.OpenWorld | AutomationHints.Destructive,
			async ( a, _, token ) =>
			{
				List<object?> args = a.Plain( "args" ) as List<object?> ?? [];
				return Unwrap( await OdooRpc.CallAsync( a.RequiredString( "service" ), a.RequiredString( "method" ), args, a.Int( "timeout_ms", OdooRpc.BulkTimeout ), token ).ConfigureAwait( false ) );
			} );
	}

	private static JsonNode DomainNode( AutomationArgs a )
		=> a.TryGet( "domain", out JsonElement d ) && d.ValueKind == JsonValueKind.Array ? JsonNode.Parse( d.GetRawText() )! : new JsonArray();

	private static void AddContext( AutomationArgs a, JsonObject kwargs )
	{
		if( a.TryGet( "context", out JsonElement ctx ) && ctx.ValueKind == JsonValueKind.Object )
			kwargs[ "context" ] = JsonNode.Parse( ctx.GetRawText() );
	}

	/// <summary>execute_kw with the signed-in credentials. Arguments are JSON nodes and are sent verbatim.</summary>
	public static async Task<JsonElement> ExecuteKwAsync( string model, string method, IReadOnlyList<JsonNode?> args, JsonObject kwargs, int timeoutMs, CancellationToken token )
	{
		OdooDefaults odoo = OdooDefaults.Instance;
		if( odoo.OdooId <= 0 )
			throw new AutomationException( AutomationErrorCodes.NotLoggedIn, "not signed in to Odoo" );
		JsonElement argsElement = JsonSerializer.SerializeToElement( new JsonArray( [ .. args.Select( n => n?.DeepClone() ) ] ), AutomationJson.Options );
		JsonElement kwargsElement = JsonSerializer.SerializeToElement( kwargs, AutomationJson.Options );
		Result<JsonElement> result = await OdooRpc.CallAsync(
			"object",
			"execute_kw",
			[ odoo.OdooDb, odoo.OdooId, odoo.OdooPass, model, method, argsElement, kwargsElement ],
			timeoutMs,
			token ).ConfigureAwait( false );
		return Unwrap( result );
	}

	private static T Unwrap<T>( Result<T> result )
		=> result.Ok ? result.Value! : throw new AutomationException( AutomationErrorCodes.ServerError, result.Error );

	// ------------------------------------------------------------------ pdm workflows

	private static void RegisterPdm( AutomationRegistry r, CoreAutomationServices services )
	{
		const AutomationHints Op = AutomationHints.OpenWorld | AutomationHints.RequiresLogin;

		Action<SchemaBuilder> EntryIdsSchema( string what ) => s => s
			.IntegerArray( "entry_ids", $"hp.entry ids to {what}", minItems: 1 )
			.Integer( "directory_id", $"Instead of entry_ids: {what} every entry in this hp.directory" )
			.Boolean( "recursive", "With directory_id: include subfolders", @default: true )
			.String( "dialogs", DialogsArgDescription, @default: "auto_ok", @enum: [ "auto_ok", "auto_accept", "auto_decline", "show" ] );

		r.Register(
			"pdm.get_latest",
			"Get latest",
			"Downloads the latest committed version of the given entries (and the files they depend on) into the vault. "
				+ "Local files with uncommitted changes are kept. Returns the operation outcome, the status log lines and any dialogs.",
			EntryIdsSchema( "download" ),
			Op,
			async ( a, ctx, token ) =>
			{
				IReadOnlyList<int> ids = await ResolveEntryIdsAsync( a, services, includeDeleted: false ).ConfigureAwait( false );
				return await RunOperationAsync( a, ctx, services, () => services.Workflow().GetLatestAsync( ids ), new { entryCount = ids.Count } ).ConfigureAwait( false );
			} );

		r.Register(
			"pdm.checkout",
			"Check out",
			"Checks out the given entries to this user and workstation (locks them for editing). With latest=true (default) the latest version is downloaded first.",
			s => { EntryIdsSchema( "check out" )( s ); s.Boolean( "latest", "Get the latest version before checking out", @default: true ); },
			Op,
			async ( a, ctx, token ) =>
			{
				IReadOnlyList<int> ids = await ResolveEntryIdsAsync( a, services, includeDeleted: false ).ConfigureAwait( false );
				IPdmWorkflowService wf = services.Workflow();
				return await RunOperationAsync( a, ctx, services, () => a.Bool( "latest", true ) ? wf.CheckoutLatestAsync( ids ) : wf.CheckoutAsync( ids ), new { entryCount = ids.Count } ).ConfigureAwait( false );
			} );

		r.Register(
			"pdm.undo_checkout",
			"Undo check out",
			"Releases this user's checkout of the given entries without committing.",
			EntryIdsSchema( "release" ),
			Op,
			async ( a, ctx, token ) =>
			{
				IReadOnlyList<int> ids = await ResolveEntryIdsAsync( a, services, includeDeleted: false ).ConfigureAwait( false );
				return await RunOperationAsync( a, ctx, services, () => services.Workflow().UnCheckoutAsync( ids ), new { entryCount = ids.Count } ).ConfigureAwait( false );
			} );

		r.Register(
			"pdm.commit",
			"Commit (check in)",
			"Commits local files to the server as new versions. 'paths' are absolute local paths inside the vault; a folder commits every changed file in it. "
				+ "SolidWorks dependencies are scanned and included. Use pdm.commit_preview first to see what would be committed.",
			s => s.StringArray( "paths", "Absolute local file or folder paths inside the vault", required: true, minItems: 1 )
				.String( "dialogs", DialogsArgDescription, @default: "auto_ok", @enum: [ "auto_ok", "auto_accept", "auto_decline", "show" ] ),
			Op,
			async ( a, ctx, token ) =>
			{
				List<HackFile> files = await CollectCommitFilesAsync( a, services, token ).ConfigureAwait( false );
				if( files.Count == 0 )
					return new { committed = false, reason = "nothing to commit (no new or changed files at those paths)" };
				return await RunOperationAsync( a, ctx, services, () => services.Workflow().CommitAsync( files ), new { fileCount = files.Count, files = files.Select( f => f.FullPath ).ToList() } ).ConfigureAwait( false );
			} );

		r.Register(
			"pdm.commit_preview",
			"Preview a commit",
			"Lists the files pdm.commit would send for 'paths' (including scanned dependencies) without committing anything.",
			s => s.StringArray( "paths", "Absolute local file or folder paths inside the vault", required: true, minItems: 1 ),
			AutomationHints.ReadOnly | AutomationHints.OpenWorld | AutomationHints.RequiresLogin,
			async ( a, _, token ) =>
			{
				List<HackFile> files = await CollectCommitFilesAsync( a, services, token ).ConfigureAwait( false );
				return new { count = files.Count, files = files.Select( f => new { f.FullPath, f.Name, f.FileSize, f.Checksum } ).ToList() };
			} );

		r.Register(
			"pdm.delete",
			"Delete (logical)",
			"Marks the given entries deleted on the server (restorable with pdm.restore). Local copies are left alone.",
			EntryIdsSchema( "delete" ),
			Op | AutomationHints.Destructive,
			async ( a, ctx, token ) =>
			{
				IReadOnlyList<int> ids = await ResolveEntryIdsAsync( a, services, includeDeleted: false ).ConfigureAwait( false );
				return await RunOperationAsync( a, ctx, services, () => services.Workflow().LogicalDeleteAsync( ids ), new { entryCount = ids.Count } ).ConfigureAwait( false );
			} );

		r.Register(
			"pdm.restore",
			"Restore deleted entries",
			"Restores logically deleted entries in a directory (optionally including subfolders).",
			s => s.Integer( "directory_id", "hp.directory id", required: true )
				.Boolean( "recursive", "Include subfolders", @default: false )
				.String( "dialogs", DialogsArgDescription, @default: "auto_ok" ),
			Op,
			async ( a, ctx, token ) => await RunOperationAsync( a, ctx, services, () => services.Workflow().RestoreDeletedInDirectoryAsync( a.RequiredInt( "directory_id" ), a.Bool( "recursive", false ) ), null ) );

		r.Register(
			"pdm.permanent_delete",
			"Delete permanently",
			"Permanently removes the given entries and all their versions from the server. Irreversible; PDM administrators only (see pdm.is_admin).",
			s => s.IntegerArray( "entry_ids", "hp.entry ids", required: true, minItems: 1 )
				.String( "dialogs", DialogsArgDescription, @default: "auto_ok" ),
			Op | AutomationHints.Destructive,
			async ( a, ctx, token ) =>
			{
				IReadOnlyList<int> ids = a.IntList( "entry_ids", required: true );
				bool deleted = false;
				object outcome = await RunOperationAsync( a, ctx, services, async () => deleted = await services.Workflow().PermanentDeleteAsync( ids ).ConfigureAwait( false ), new { entryCount = ids.Count } ).ConfigureAwait( false );
				return new { deleted, outcome };
			} );

		r.Register(
			"pdm.is_admin",
			"Is PDM admin",
			"Whether the signed-in user is a HackPDM administrator (allowed to delete permanently, manage file types, …).",
			null,
			OdooRead,
			async ( _, _, _ ) => new { isAdmin = await services.Workflow().IsCurrentUserPdmAdminAsync().ConfigureAwait( false ) } );

		r.Register(
			"pdm.plan_version_download",
			"Plan a version download",
			"For a version id: the version record, whether it is the latest, and every version id (with dependencies) a download would fetch.",
			s => s.Integer( "version_id", "hp.version id", required: true ),
			OdooRead,
			async ( a, _, _ ) => await services.Workflow().PlanVersionDownloadAsync( a.RequiredInt( "version_id" ) ).ConfigureAwait( false ) );

		r.Register(
			"pdm.download_versions",
			"Download specific versions",
			"Downloads the given hp.version ids into the vault (overwriting the local copies). Returns the versions actually downloaded.",
			s => s.IntegerArray( "version_ids", "hp.version ids", required: true, minItems: 1 )
				.String( "dialogs", DialogsArgDescription, @default: "auto_ok" ),
			Op | AutomationHints.Destructive,
			async ( a, ctx, token ) =>
			{
				IReadOnlyList<int> ids = a.IntList( "version_ids", required: true );
				IReadOnlyList<int> done = [];
				object outcome = await RunOperationAsync( a, ctx, services, async () => done = await services.Workflow().DownloadVersionsAsync( ids ).ConfigureAwait( false ), null ).ConfigureAwait( false );
				return new { downloaded = done, outcome };
			} );

		r.Register(
			"pdm.resumable_download",
			"Interrupted download",
			"The saved state of an interrupted Get Latest that can be resumed, or null.",
			null,
			Read,
			( _, _ ) => services.Workflow().GetResumableDownload() );

		r.Register(
			"pdm.resume_download",
			"Resume interrupted download",
			"Resumes the interrupted Get Latest saved in pdm.resumable_download.",
			s => s.String( "dialogs", DialogsArgDescription, @default: "auto_ok" ),
			Op,
			async ( a, ctx, token ) =>
			{
				bool resumed = false;
				object outcome = await RunOperationAsync( a, ctx, services, async () => resumed = await services.Workflow().ResumeDownloadAsync().ConfigureAwait( false ), null ).ConfigureAwait( false );
				return new { resumed, outcome };
			} );

		r.Register(
			"pdm.clear_resumable_download",
			"Forget interrupted download",
			"Discards the saved interrupted-download state.",
			null,
			AutomationHints.Idempotent,
			( _, _ ) =>
			{
				services.Workflow().ClearResumableDownload();
				return new { cleared = true };
			} );

		r.Register(
			"pdm.has_active_commit",
			"Commit in progress?",
			"Whether a commit is running or paused right now.",
			null,
			Read,
			( _, _ ) => new { active = services.Workflow().HasActiveCommit } );
	}

	private static async Task<IReadOnlyList<int>> ResolveEntryIdsAsync( AutomationArgs a, CoreAutomationServices services, bool includeDeleted )
	{
		IReadOnlyList<int> ids = a.IntList( "entry_ids" );
		if( ids.Count > 0 )
			return ids;
		if( a.Int( "directory_id" ) is int dir )
			return await services.Workflow().GetDirectoryEntryIdsAsync( dir, a.Bool( "recursive", true ), includeDeleted ).ConfigureAwait( false );
		throw new AutomationException( AutomationErrorCodes.InvalidArguments, "pass 'entry_ids' or 'directory_id'" );
	}

	private static async Task<List<HackFile>> CollectCommitFilesAsync( AutomationArgs a, CoreAutomationServices services, CancellationToken token )
	{
		HashSet<string> seen = new( PwaPaths.PathComparer );
		List<HackFile> files = [];
		List<EntryRow> rows = [];
		IPdmWorkflowService wf = services.Workflow();
		foreach( string raw in a.StringList( "paths", required: true ) )
		{
			string path = Path.GetFullPath( raw );
			if( !PwaPaths.IsInside( path ) )
				throw new AutomationException( AutomationErrorCodes.InvalidArguments, $"'{raw}' is not inside the vault '{PwaPaths.Vault}'" );
			if( Directory.Exists( path ) )
			{
				foreach( HackFile f in await wf.CollectFolderCommitFilesAsync( path, token ).ConfigureAwait( false ) )
				{
					if( f.FullPath is { } n && seen.Add( n ) )
						files.Add( f );
				}
			}
			else if( File.Exists( path ) )
			{
				if( await services.EntryList.RefreshRowAsync( null, path, filterUnknownTypes: true ).ConfigureAwait( false ) is { } row )
					rows.Add( row );
				else
					throw new AutomationException( AutomationErrorCodes.InvalidArguments, $"'{raw}' cannot be committed (filtered or unknown file type)" );
			}
			else
			{
				throw new AutomationException( AutomationErrorCodes.NotFound, $"'{raw}' does not exist" );
			}
		}
		if( rows.Count > 0 )
		{
			foreach( HackFile f in await wf.CollectCommitFilesAsync( rows, token ).ConfigureAwait( false ) )
			{
				if( f.FullPath is { } n && seen.Add( n ) )
					files.Add( f );
			}
		}
		return files;
	}

	/// <summary>
	/// Runs a workflow call with the requested dialog policy and the host's operation tracking, and returns the outcome
	/// together with the status log lines and dialogs it produced.
	/// </summary>
	public static async Task<object> RunOperationAsync( AutomationArgs a, AutomationContext ctx, CoreAutomationServices services, Func<Task> operation, object? subject )
	{
		AutomationDialogMode mode = AutomationDialogScope.TryParseMode( a.String( "dialogs" ), out AutomationDialogMode parsed ) ? parsed : AutomationDialogMode.AutoOk;
		List<CapturedDialog> dialogs = [];
		long startSeq = ctx.Registry.Events.LastSequence;
		ctx.Emit( "operation.started", subject );
		OperationOutcome outcome;
		string? error = null;
		using( AutomationDialogScope.Begin( mode, dialogs ) )
		{
			try
			{
				outcome = await services.TrackOperation( operation ).ConfigureAwait( false );
			}
			catch( OperationCanceledException )
			{
				outcome = new OperationOutcome( false, false, true );
			}
			catch( Exception e )
			{
				error = e.Message;
				outcome = new OperationOutcome( false, true, false );
			}
		}
		try { services.AfterStateChange?.Invoke(); }
		catch { }
		var log = ctx.Registry.Events.Since( startSeq, 500, "status.log" ).Select( e => e.Payload ).ToList();
		object result = new
		{
			completedWithoutErrors = outcome.CompletedWithoutErrors && error is null,
			hadErrors = outcome.HadErrors || error is not null,
			cancelled = outcome.WasCancelled,
			error,
			subject,
			dialogs = dialogs.Select( d => new { d.Caption, d.Message, buttons = d.Buttons.ToString(), autoAnswer = d.AutoAnswer?.ToString() } ).ToList(),
			log,
		};
		ctx.Emit( "operation.completed", new { completedWithoutErrors = outcome.CompletedWithoutErrors && error is null, outcome.WasCancelled, error } );
		return result;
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
			OdooWrite,
			async ( a, _, token ) =>
			{
				byte[] bytes = a.String( "file" ) is { Length: > 0 } file
					? await File.ReadAllBytesAsync( file, token ).ConfigureAwait( false )
					: Convert.FromBase64String( a.RequiredString( "base64" ) );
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
			async ( a, _, _ ) => await services.Workflow().GetDirectoryEntryIdsAsync( a.RequiredInt( "directory_id" ), a.Bool( "recursive", false ), a.Bool( "include_deleted", false ) ).ConfigureAwait( false ) );

		r.Register(
			"files.open",
			"Open a file",
			"Opens a local file with the desktop's default application (e.g. SolidWorks for .sldprt), or the latest remote version of an entry.",
			s => s.String( "path", "Absolute local file path" ).Integer( "entry_id", "Instead: hp.entry id to open the latest remote version of" ),
			AutomationHints.OpenWorld,
			async ( a, _, _ ) =>
			{
				if( a.Int( "entry_id" ) is int entryId )
				{
					await services.EntryFiles.OpenLatestRemoteAsync( entryId ).ConfigureAwait( false );
					return new { opened = true };
				}
				return new { opened = services.EntryFiles.OpenFile( a.RequiredString( "path" ) ) };
			} );

		r.Register(
			"files.open_folder",
			"Open a folder",
			"Opens a local folder in the desktop's file manager.",
			s => s.String( "path", "Absolute local folder path", required: true ),
			AutomationHints.OpenWorld,
			( a, _ ) => new { opened = services.EntryFiles.OpenFolder( a.RequiredString( "path" ) ) } );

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

	public static object EntryToJson( EntryRow e )
		=> new
		{
			id = e.Id,
			name = e.Name,
			status = e.StatusText,
			checkout = e.Checkout?.name,
			size = e.Size,
			type = e.Type,
			category = e.Category?.name,
			localDate = e.LocalDate,
			remoteDate = e.RemoteDate,
			latestVersionId = e.LatestId,
			fullName = e.FullName,
		};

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
				.Boolean( "deleted", "Only local files whose entry was deleted on the server", @default: false )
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
				if( a.TryGet( "properties", out JsonElement arr ) && arr.ValueKind == JsonValueKind.Array )
				{
					foreach( JsonElement p in arr.EnumerateArray() )
					{
						int id = p.GetProperty( "property_id" ).GetInt32();
						Operators op = p.TryGetProperty( "operator", out JsonElement o ) && Enum.TryParse( o.GetString(), true, out Operators parsed ) ? parsed : Operators.ILike;
						props.Add( new SearchPropertiesRow
						{
							ID = id,
							Name = known.GetValueOrDefault( id )?.Name,
							Comparer = op,
							Value = p.TryGetProperty( "value", out JsonElement v ) ? ( v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText() ) : null,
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
				List<SearchRow> rows = await services.Search.SearchAsync( query, token ).ConfigureAwait( false );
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
						odoo.OdooAreaFactor,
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
					settings.Set( a.RequiredString( "key" ), a.Required( "value" ) );
					return new { key = a.RequiredString( "key" ), written = true };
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
					int keep = a.Int( "lines", 200 );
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
