using System.Text.Json;
using System.Text.Json.Nodes;

using HackPDM.Core.Odoo;
using HackPDM.Core.Odoo.Models;

namespace HackPDM.Core.Automation;

public static partial class CoreAutomationCommands
{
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
				new { model = HpVersion.ModelName, purpose = "Committed versions of an entry; checksum, file_size, parent_ids/child_ids dependencies (stored via the hp_version_relationship M2M table)" },
				new { model = HpVersionProperty.ModelName, purpose = "Property values (custom properties) per version" },
				new { model = HpPDMCommit.ModelName, purpose = "Commits grouping versions" },
				new { model = "hp.node", purpose = "Workstations" },
				new { model = "hp.type", purpose = "File types by extension" },
				new { model = "hp.category", purpose = "File categories" },
				new { model = "hp.property", purpose = "Property definitions" },
				new { model = "hp.entry.name.filter", purpose = "Ignored file name patterns" },
				new { model = "hp.settings", purpose = "Server-side HackPDM settings" },
				new { model = "hp.release", purpose = "Releases (built into hackpdm; no client UI yet)" },
				new { model = "hp.release.review", purpose = "Release reviews (built into hackpdm; no client UI yet)" },
				new { model = "hp.upload", purpose = "Chunked file uploads" },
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
			OdooWrite | AutomationHints.Destructive,
			async ( a, _, token ) =>
			{
				JsonNode payload;
				if( a.Has( "values_list" ) )
				{
					JsonElement listEl = a.Required( "values_list" );
					if( listEl.ValueKind != JsonValueKind.Array )
						throw AutomationArgs.Invalid( "values_list", "a JSON array" );
					payload = JsonNode.Parse( listEl.GetRawText() )!;
				}
				else
				{
					JsonElement valEl = a.Required( "values" );
					if( valEl.ValueKind != JsonValueKind.Object )
						throw AutomationArgs.Invalid( "values", "a JSON object" );
					payload = JsonNode.Parse( valEl.GetRawText() )!;
				}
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
			OdooWrite | AutomationHints.Destructive,
			async ( a, _, token ) =>
			{
				JsonElement valEl = a.Required( "values" );
				if( valEl.ValueKind != JsonValueKind.Object )
					throw AutomationArgs.Invalid( "values", "a JSON object" );
				JsonArray ids = [ .. a.IntList( "ids", required: true ).Select( i => (JsonNode)i ) ];
				JsonObject kwargs = [];
				AddContext( a, kwargs );
				return await ExecuteKwAsync( a.RequiredString( "model" ), "write", [ ids, JsonNode.Parse( valEl.GetRawText() )! ], kwargs, OdooRpc.BulkTimeout, token ).ConfigureAwait( false );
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
			"Calls any public method of an Odoo model (execute_kw) with positional 'args' and keyword 'kwargs', e.g. model=hp.directory method=get_entries. "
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
}
