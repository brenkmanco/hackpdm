using System.Text.Json;
using System.Text.Json.Nodes;

using HackPDM.Core.Odoo;
using HackPDM.Core.Odoo.Models;

namespace HackPDM.Core.Automation;

public static partial class CoreAutomationCommands
{
	private sealed record OdooModelDoc( string model, string purpose );

	private static readonly OdooModelDoc[] KnownOdooModels =
	[
		new( HpDirectory.ModelName, "Vault folders (tree via parent_id; complete_name is the full path)" ),
		new( HpEntry.ModelName, "Files in the vault (one per path); checkout_user/checkout_node, deleted, latest_version_id" ),
		new( HpVersion.ModelName, "Committed versions of an entry; checksum, file_size, parent_ids/child_ids dependencies (stored via the hp_version_relationship M2M table)" ),
		new( HpVersionProperty.ModelName, "Property values (custom properties) per version" ),
		new( HpPDMCommit.ModelName, "Commits grouping versions" ),
		new( "hp.node", "Workstations" ),
		new( "hp.type", "File types by extension" ),
		new( "hp.category", "File categories" ),
		new( "hp.property", "Property definitions" ),
		new( "hp.entry.name.filter", "Ignored file name patterns" ),
		new( "hp.settings", "Server-side HackPDM settings" ),
		new( "hp.release", "Releases (built into hackpdm; no client UI yet)" ),
		new( "hp.release.review", "Release reviews (built into hackpdm; no client UI yet)" ),
		new( "hp.upload", "Chunked file uploads" ),
		new( "hp.record.staged", "Staged records during a commit" ),
		new( "res.users", "Odoo users" ),
		new( "ir.attachment", "Stored file contents and previews" ),
	];

	private static readonly string[] DefaultFieldAttributes =
		[ "string", "type", "relation", "required", "readonly", "selection", "help" ];

	private static void RegisterOdoo( AutomationRegistry r )
	{
		void Kw(
			string name, string title, string desc, Action<SchemaBuilder> schema, bool write,
			Func<AutomationArgs, (string Method, IReadOnlyList<JsonNode?> Args, JsonObject Kwargs)> build )
			=> r.Register(
				name, title, desc, schema,
				write ? OdooWrite | AutomationHints.Destructive : OdooRead,
				( a, _, token ) =>
				{
					(string method, IReadOnlyList<JsonNode?> args, JsonObject kwargs) = build( a );
					int timeout = write ? OdooRpc.BulkTimeout : OdooRpc.LongTimeout;
					return ExecuteKwAsync( a.RequiredString( "model" ), method, args, kwargs, timeout, token );
				} );

		r.Register( "odoo.models", "HackPDM Odoo models",
			"The Odoo models HackPDM uses, with their technical names. Any other installed model can also be queried with the odoo.* commands.",
			null, Read, ( _, _ ) => KnownOdooModels );

		r.Register( "odoo.version", "Odoo server version",
			"Calls common.version on the configured Odoo server (works without signing in) and returns its version info.",
			null, Read | AutomationHints.OpenWorld,
			async ( _, _, token ) => Unwrap( await OdooRpc.CallAsync( "common", "version", [], 5000, token ).ConfigureAwait( false ) ) );

		Kw( "odoo.search_read", "Search and read records",
			"Odoo search_read: records of 'model' matching 'domain' with the listed 'fields'. Domains use Odoo syntax, e.g. [[\"name\",\"ilike\",\"bracket\"],[\"deleted\",\"=\",false]]. "
				+ "Always pass 'fields' and a 'limit' to keep results small. Many2one fields come back as [id, display_name].",
			s => s.Model( "Technical model name, e.g. hp.entry" )
				.Domain( "Odoo domain (list of [field, operator, value] triples and '&','|','!' operators); default []" )
				.StringArray( "fields", "Fields to return (default: all — avoid, it can be large)" )
				.SearchPaging( 80, "Maximum records", "Sort, e.g. 'name asc, id desc'", 100_000 )
				.OdooContext( "Odoo context (e.g. {\"active_test\": false} to include archived records)" ),
			write: false,
			a =>
			{
				JsonObject kwargs = SearchKwargs( a, 80 );
				kwargs[ "domain" ] = DomainNode( a );
				kwargs[ "fields" ] = ToJsonArray( a.StringList( "fields" ) );
				return ("search_read", [], kwargs);
			} );

		Kw( "odoo.search", "Search record ids",
			"Odoo search: ids of 'model' records matching 'domain'.",
			s => s.Model().Domain().SearchPaging( 1000, "Maximum ids", "Sort, e.g. 'id desc'" ).OdooContext(),
			write: false,
			a => ("search", [ DomainNode( a ) ], SearchKwargs( a, 1000 )) );

		Kw( "odoo.search_count", "Count records",
			"Odoo search_count: how many 'model' records match 'domain'.",
			s => s.Model().Domain().OdooContext(),
			write: false,
			a => ("search_count", [ DomainNode( a ) ], ContextKwargs( a )) );

		Kw( "odoo.read", "Read records by id",
			"Odoo read: the given 'fields' of the records 'ids' of 'model'.",
			s => s.Model().Ids().StringArray( "fields", "Fields to return (default all)" ).OdooContext(),
			write: false,
			a =>
			{
				JsonObject kwargs = ContextKwargs( a );
				if( a.StringList( "fields" ) is { Count: > 0 } fields )
					kwargs[ "fields" ] = ToJsonArray( fields );
				return ("read", [ RequiredIds( a ) ], kwargs);
			} );

		Kw( "odoo.fields_get", "Describe a model's fields",
			"Odoo fields_get: field names, types, labels, relations and selection values of 'model'. Use it before building domains or writes.",
			s => s.Model().StringArray( "attributes", "Field attributes to return", minItems: 0 ),
			write: false,
			a =>
			{
				IReadOnlyList<string> attrs = a.StringList( "attributes" );
				JsonArray attrArray = ToJsonArray( attrs.Count > 0 ? attrs : DefaultFieldAttributes );
				return ("fields_get", [], new JsonObject { [ "attributes" ] = attrArray });
			} );

		Kw( "odoo.create", "Create records",
			"Odoo create: creates one record from 'values' (or several from 'values_list') in 'model' and returns the new id(s). "
				+ "Prefer the pdm.* commands for vault files; writing hp.* records directly bypasses the client's safeguards.",
			s => s.Model()
				.Object( "values", "Field values of one record" )
				.Array( "values_list", "Field values of several records" )
				.OdooContext(),
			write: true,
			a =>
			{
				JsonNode payload = a.Has( "values_list" )
					? ParseNode<JsonArray>( a, "values_list", JsonValueKind.Array, "a JSON array" )
					: ParseNode<JsonObject>( a, "values", JsonValueKind.Object, "a JSON object" );
				return ("create", [ payload ], ContextKwargs( a ));
			} );

		Kw( "odoo.write", "Update records",
			"Odoo write: sets 'values' on the records 'ids' of 'model'. Returns true on success.",
			s => s.Model().Ids().Object( "values", "Field values to set", required: true ).OdooContext(),
			write: true,
			a =>
			{
				JsonObject values = ParseNode<JsonObject>( a, "values", JsonValueKind.Object, "a JSON object" );
				return ("write", [ RequiredIds( a ), values ], ContextKwargs( a ));
			} );

		Kw( "odoo.unlink", "Delete records",
			"Odoo unlink: permanently deletes the records 'ids' of 'model'. Irreversible. For vault files use pdm.delete (logical, restorable) instead.",
			s => s.Model().Ids().OdooContext(),
			write: true,
			a => ("unlink", [ RequiredIds( a ) ], ContextKwargs( a )) );

		r.Register( "odoo.execute", "Call a model method",
			"Calls any public method of an Odoo model (execute_kw) with positional 'args' and keyword 'kwargs', e.g. model=hp.directory method=get_entries. "
				+ "This can change or delete data depending on the method.",
			s => s.Model()
				.String( "method", "Model method name", required: true )
				.Array( "args", "Positional arguments; default []" )
				.Object( "kwargs", "Keyword arguments; default {}" )
				.Integer( "timeout_ms", "RPC timeout", @default: OdooRpc.BulkTimeout, minimum: 1000, maximum: 600_000 ),
			OdooWrite | AutomationHints.Destructive,
			( a, _, token ) =>
			{
				JsonArray args = OptionalNode<JsonArray>( a, "args", JsonValueKind.Array ) ?? [];
				JsonObject kwargs = OptionalNode<JsonObject>( a, "kwargs", JsonValueKind.Object ) ?? [];
				return ExecuteKwAsync(
					a.RequiredString( "model" ), a.RequiredString( "method" ),
					[ .. args.Select( n => n?.DeepClone() ) ], kwargs, a.Int( "timeout_ms", OdooRpc.BulkTimeout ), token );
			} );

		r.Register( "odoo.call", "Raw JSON-RPC call",
			"Lowest-level escape hatch: POSTs a JSON-RPC call (service/method/args) to the Odoo server's /jsonrpc endpoint. "
				+ "For 'object' service calls the db/uid/password prefix is NOT added for you; use odoo.execute for model methods.",
			s => s.String( "service", "Odoo service: common, object, db", required: true )
				.String( "method", "Service method, e.g. version, execute_kw", required: true )
				.Array( "args", "Positional arguments" )
				.Integer( "timeout_ms", "RPC timeout", @default: OdooRpc.BulkTimeout ),
			AutomationHints.OpenWorld | AutomationHints.Destructive,
			async ( a, _, token ) => Unwrap( await OdooRpc.CallAsync(
				a.RequiredString( "service" ),
				a.RequiredString( "method" ),
				a.Plain( "args" ) as List<object?> ?? [],
				a.Int( "timeout_ms", OdooRpc.BulkTimeout ),
				token ).ConfigureAwait( false ) ) );
	}

	private static JsonArray ToJsonArray<T>( IEnumerable<T> values ) => [ .. values.Select( v => JsonValue.Create( v ) ) ];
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
		=> OptionalNode<JsonArray>( a, "domain", JsonValueKind.Array ) ?? [];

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
	public static async Task<JsonElement> ExecuteKwAsync(
		string model, string method, IReadOnlyList<JsonNode?> args, JsonObject kwargs, int timeoutMs, CancellationToken token )
	{
		OdooDefaults odoo = OdooDefaults.Instance;
		if( odoo.OdooId <= 0 )
			throw new AutomationException( AutomationErrorCodes.NotLoggedIn, "not signed in to Odoo" );
		JsonElement argsElement = JsonSerializer.SerializeToElement( new JsonArray( [ .. args.Select( n => n?.DeepClone() ) ] ), AutomationJson.Options );
		JsonElement kwargsElement = JsonSerializer.SerializeToElement( kwargs, AutomationJson.Options );
		return Unwrap( await OdooRpc.CallAsync(
			"object",
			"execute_kw",
			[ odoo.OdooDb, odoo.OdooId, odoo.OdooPass, model, method, argsElement, kwargsElement ],
			timeoutMs,
			token ).ConfigureAwait( false ) );
	}
}
