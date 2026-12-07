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
			s => AddContextArg(
				AddLimitArg(
					AddDomainArg(
						AddModelArg( s, "Technical model name, e.g. hp.entry" ),
						"Odoo domain (list of [field, operator, value] triples and '&','|','!' operators); default []" )
					.StringArray( "fields", "Fields to return (default: all — avoid, it can be large)" ),
					80, "Maximum records", 100_000 )
				.Integer( "offset", "Records to skip", @default: 0, minimum: 0 )
				.String( "order", "Sort, e.g. 'name asc, id desc'" ),
				"Odoo context (e.g. {\"active_test\": false} to include archived records)" ),
			OdooRead,
			( a, _, token ) =>
			{
				JsonObject kwargs = SearchKwargs( a, 80 );
				kwargs[ "domain" ] = DomainNode( a );
				kwargs[ "fields" ] = ToJsonArray( a.StringList( "fields" ) );
				return ExecuteKwAsync( a.RequiredString( "model" ), "search_read", [], kwargs, OdooRpc.LongTimeout, token );
			} );

		r.Register(
			"odoo.search",
			"Search record ids",
			"Odoo search: ids of 'model' records matching 'domain'.",
			s => AddContextArg(
				AddLimitArg( AddDomainArg( AddModelArg( s ) ), 1000, "Maximum ids" )
					.Integer( "offset", "Ids to skip", @default: 0, minimum: 0 )
					.String( "order", "Sort, e.g. 'id desc'" ) ),
			OdooRead,
			( a, _, token ) => ExecuteKwAsync( a.RequiredString( "model" ), "search", [ DomainNode( a ) ], SearchKwargs( a, 1000 ), OdooRpc.LongTimeout, token ) );

		r.Register(
			"odoo.search_count",
			"Count records",
			"Odoo search_count: how many 'model' records match 'domain'.",
			s => AddContextArg( AddDomainArg( AddModelArg( s ) ) ),
			OdooRead,
			( a, _, token ) => ExecuteKwAsync( a.RequiredString( "model" ), "search_count", [ DomainNode( a ) ], ContextKwargs( a ), OdooRpc.LongTimeout, token ) );

		r.Register(
			"odoo.read",
			"Read records by id",
			"Odoo read: the given 'fields' of the records 'ids' of 'model'.",
			s => AddContextArg( AddIdsArg( AddModelArg( s ) ).StringArray( "fields", "Fields to return (default all)" ) ),
			OdooRead,
			( a, _, token ) =>
			{
				JsonObject kwargs = ContextKwargs( a );
				if( a.StringList( "fields" ) is { Count: > 0 } fields )
					kwargs[ "fields" ] = ToJsonArray( fields );
				return ExecuteKwAsync( a.RequiredString( "model" ), "read", [ RequiredIds( a ) ], kwargs, OdooRpc.LongTimeout, token );
			} );

		r.Register(
			"odoo.fields_get",
			"Describe a model's fields",
			"Odoo fields_get: field names, types, labels, relations and selection values of 'model'. Use it before building domains or writes.",
			s => AddModelArg( s ).StringArray( "attributes", "Field attributes to return", minItems: 0 ),
			OdooRead,
			( a, _, token ) =>
			{
				IReadOnlyList<string> attrs = a.StringList( "attributes" );
				JsonObject kwargs = new()
				{
					[ "attributes" ] = ToJsonArray( attrs.Count > 0 ? attrs : [ "string", "type", "relation", "required", "readonly", "selection", "help" ] ),
				};
				return ExecuteKwAsync( a.RequiredString( "model" ), "fields_get", [], kwargs, OdooRpc.LongTimeout, token );
			} );

		r.Register(
			"odoo.create",
			"Create records",
			"Odoo create: creates one record from 'values' (or several from 'values_list') in 'model' and returns the new id(s). "
				+ "Prefer the pdm.* commands for vault files; writing hp.* records directly bypasses the client's safeguards.",
			s => AddContextArg( AddModelArg( s ).Object( "values", "Field values of one record" ).Array( "values_list", "Field values of several records" ) ),
			OdooWrite | AutomationHints.Destructive,
			( a, _, token ) =>
			{
				JsonNode payload = a.Has( "values_list" )
					? ParseNode<JsonArray>( a, "values_list", JsonValueKind.Array, "a JSON array" )
					: ParseNode<JsonObject>( a, "values", JsonValueKind.Object, "a JSON object" );
				return ExecuteKwAsync( a.RequiredString( "model" ), "create", [ payload ], ContextKwargs( a ), OdooRpc.BulkTimeout, token );
			} );

		r.Register(
			"odoo.write",
			"Update records",
			"Odoo write: sets 'values' on the records 'ids' of 'model'. Returns true on success.",
			s => AddContextArg( AddIdsArg( AddModelArg( s ) ).Object( "values", "Field values to set", required: true ) ),
			OdooWrite | AutomationHints.Destructive,
			( a, _, token ) => ExecuteKwAsync(
				a.RequiredString( "model" ),
				"write",
				[ RequiredIds( a ), ParseNode<JsonObject>( a, "values", JsonValueKind.Object, "a JSON object" ) ],
				ContextKwargs( a ),
				OdooRpc.BulkTimeout,
				token ) );

		r.Register(
			"odoo.unlink",
			"Delete records",
			"Odoo unlink: permanently deletes the records 'ids' of 'model'. Irreversible. For vault files use pdm.delete (logical, restorable) instead.",
			s => AddContextArg( AddIdsArg( AddModelArg( s ) ) ),
			OdooWrite | AutomationHints.Destructive,
			( a, _, token ) => ExecuteKwAsync( a.RequiredString( "model" ), "unlink", [ RequiredIds( a ) ], ContextKwargs( a ), OdooRpc.BulkTimeout, token ) );

		r.Register(
			"odoo.execute",
			"Call a model method",
			"Calls any public method of an Odoo model (execute_kw) with positional 'args' and keyword 'kwargs', e.g. model=hp.directory method=get_entries. "
				+ "This can change or delete data depending on the method.",
			s => AddModelArg( s )
				.String( "method", "Model method name", required: true )
				.Array( "args", "Positional arguments; default []" )
				.Object( "kwargs", "Keyword arguments; default {}" )
				.Integer( "timeout_ms", "RPC timeout", @default: OdooRpc.BulkTimeout, minimum: 1000, maximum: 600_000 ),
			OdooWrite | AutomationHints.Destructive,
			( a, _, token ) =>
			{
				JsonArray args = OptionalNode<JsonArray>( a, "args", JsonValueKind.Array ) ?? new JsonArray();
				JsonObject kwargs = OptionalNode<JsonObject>( a, "kwargs", JsonValueKind.Object ) ?? new JsonObject();
				return ExecuteKwAsync( a.RequiredString( "model" ), a.RequiredString( "method" ), [ .. args.Select( n => n?.DeepClone() ) ], kwargs, a.Int( "timeout_ms", OdooRpc.BulkTimeout ), token );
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

	private static JsonArray ToJsonArray( IEnumerable<int> values ) => [ .. values.Select( v => (JsonNode)v ) ];
	private static JsonArray ToJsonArray( IEnumerable<string> values ) => [ .. values.Select( v => (JsonNode)v ) ];
	private static JsonArray RequiredIds( AutomationArgs a ) => ToJsonArray( a.IntList( "ids", required: true ) );

	private static TNode ParseNode<TNode>( AutomationArgs a, string name, JsonValueKind expectedKind, string expected ) where TNode : JsonNode
	{
		JsonElement el = a.Required( name );
		if( el.ValueKind != expectedKind )
			throw AutomationArgs.Invalid( name, expected );
		return (TNode)JsonNode.Parse( el.GetRawText() )!;
	}

	private static TNode? OptionalNode<TNode>( AutomationArgs a, string name, JsonValueKind expectedKind ) where TNode : JsonNode
		=> a.TryGet( name, out JsonElement el ) && el.ValueKind == expectedKind ? (TNode)JsonNode.Parse( el.GetRawText() )! : null;

	private static JsonNode DomainNode( AutomationArgs a )
		=> OptionalNode<JsonArray>( a, "domain", JsonValueKind.Array ) ?? new JsonArray();

	private static JsonObject ContextKwargs( AutomationArgs a )
	{
		JsonObject kwargs = [];
		if( OptionalNode<JsonObject>( a, "context", JsonValueKind.Object ) is { } ctx )
			kwargs[ "context" ] = ctx;
		return kwargs;
	}

	private static JsonObject SearchKwargs( AutomationArgs a, int defaultLimit )
	{
		JsonObject kwargs = ContextKwargs( a );
		kwargs[ "limit" ] = a.Int( "limit", defaultLimit );
		kwargs[ "offset" ] = a.Int( "offset", 0 );
		if( a.String( "order" ) is { Length: > 0 } order )
			kwargs[ "order" ] = order;
		return kwargs;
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
