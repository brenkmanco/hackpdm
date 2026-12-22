using System.Text.Json;
using System.Text.Json.Nodes;

using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Odoo.Models;
using HackPDM.Core.Pdm;
using HackPDM.Core.Queries;
using HackPDM.Core.Services;
using HackPDM.Core.Telemetry;

namespace HackPDM.Core.Automation;

/// <summary>Outcome of a tracked PDM operation as reported by the host's operation reporter.</summary>
public sealed record OperationOutcome( bool CompletedWithoutErrors, bool HadErrors, bool WasCancelled );

/// <summary>The services the UI-independent commands run against. The desktop app passes its composition-root instances.</summary>
public sealed class CoreAutomationServices
{
	public required Func<IPdmWorkflowService> Workflow { get; init; }
	public IQueryEntryDetails EntryDetails { get; init; } = new QueryEntryDetails();
	public IQuerySearch Search { get; init; } = new QuerySearch();
	public IQueryTree DirectoryTree { get; init; } = new QueryTree();
	public IQueryEntryList EntryList { get; init; } = new QueryEntryList();
	public IEntryFileService EntryFiles { get; init; } = new EntryFileService();
	public ISettingsProvider? Settings { get; init; }
	public LoginSession? Session { get; init; }
	public IErrorTelemetryService? Telemetry { get; init; }

	/// <summary>
	/// Runs a workflow call inside the host's operation tracking (status window, error/cancel capture).
	/// Default: runs it and reports success unless it throws.
	/// </summary>
	public Func<Func<Task>, Task<OperationOutcome>> TrackOperation { get; init; } = static async op =>
	{
		await op().ConfigureAwait( false );
		return new OperationOutcome( true, false, false );
	};

	/// <summary>Cancels the currently tracked PDM operation without raising confirmation UI (used when an automation token cancels).</summary>
	public Action? CancelOperation { get; init; }

	/// <summary>Called after an operation that changed server or vault state, so open views can refresh.</summary>
	public Action? AfterStateChange { get; init; }
}

/// <summary>
/// Registers the commands that need no UI: raw Odoo access, PDM workflows, entries, search, dependency graph,
/// paths, settings and logs.
/// </summary>
public static partial class CoreAutomationCommands
{
	private const AutomationHints Read = AutomationHints.ReadOnly | AutomationHints.Idempotent;
	private const AutomationHints OdooRead = Read | AutomationHints.OpenWorld | AutomationHints.RequiresLogin;
	private const AutomationHints OdooWrite = AutomationHints.OpenWorld | AutomationHints.RequiresLogin;

	private const string DialogsArgDescription =
		"How dialogs raised by the operation are handled: 'auto_ok' (default; OK-only notices are answered, questions are shown and must be answered with dialogs.respond), "
		+ "'auto_accept' (answer Yes/OK to everything), 'auto_decline' (answer No/Cancel to everything), 'show' (show all; answer each with dialogs.respond).";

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
		new( "hp.error.group", "Grouped client error telemetry rollups (admin CRUD; viewer ingest_batch)" ),
		new( "hp.error.event", "Sampled client error telemetry events (admin only)" ),
		new( "hp.diagnostics.bundle", "Chunked diagnostics bundle uploads (admin CRUD; viewer upload RPCs)" ),
		new( "res.users", "Odoo users" ),
		new( "ir.attachment", "Stored file contents and previews" ),
	];

	private static readonly string[] DefaultFieldAttributes =
		[ "string", "type", "relation", "required", "readonly", "selection", "help" ];

	public static void Register( AutomationRegistry registry, CoreAutomationServices services )
	{
		RegisterSession( registry, services );
		RegisterOdoo( registry );
		RegisterPdm( registry, services );
		RegisterDirectoriesAndEntries( registry, services );
		RegisterSearchAndGraph( registry, services );
		RegisterPathsSettingsLogs( registry, services );
	}

	/// <summary>
	/// Runs a workflow call with the requested dialog policy and the host's operation tracking, and returns the outcome
	/// together with the status log lines and dialogs it produced.
	/// </summary>
	public static async Task<object> RunOperationAsync(
		AutomationArgs a, AutomationContext ctx, CoreAutomationServices services,
		Func<Task> operation, object? subject, CancellationToken token = default, string? operationName = null )
	{
		if( AutomationPolicy.IsAutoAcceptDialogs( a ) ) {
			ctx.Registry.Policy.ThrowIfRefused( "dialogs.auto_accept", isReadOnly: false, isDestructive: true );
		}
		token.ThrowIfCancellationRequested();
		IDisposable operationLease = services.Workflow().OperationLock.AcquireOrThrow( operationName ?? "PDM operation" );
		OperationOutcome outcome = new( false, false, false );
		string? error = null;
		bool cancelledByToken = false;
		int cancelInvoked = 0;

		void TriggerCancel()
		{
			if( Interlocked.Exchange( ref cancelInvoked, 1 ) == 0 ) {
				services.CancelOperation?.Invoke();
			}
		}

		try {
			DialogCaptureRun capture = new( a, ctx.Registry.Events, maxLog: 500 );
			ctx.Emit( "operation.started", subject );
			using( capture.Begin() ) {
				try {
					using CancellationTokenRegistration cancelReg = token.Register( static cb => ( (Action)cb! )(), (Action)TriggerCancel );
					outcome = await services.TrackOperation( operation ).ConfigureAwait( false );
					if( token.IsCancellationRequested ) {
						TriggerCancel();
						cancelledByToken = true;
						outcome = new OperationOutcome( false, false, true );
						token.ThrowIfCancellationRequested();
					}
				} catch( OperationCanceledException ) when( token.IsCancellationRequested ) {
					TriggerCancel();
					cancelledByToken = true;
					outcome = new OperationOutcome( false, false, true );
					throw;
				} catch( OperationCanceledException ) {
					outcome = new OperationOutcome( false, false, true );
				} catch( PdmOperationInProgressException ) {
					throw;
				} catch( Exception e ) {
					error = e.Message;
					outcome = new OperationOutcome( false, true, false );
				}
			}
			AutomationSafe.RunQuiet( services.AfterStateChange );
			return new
			{
				completedWithoutErrors = outcome.CompletedWithoutErrors && error is null,
				hadErrors = outcome.HadErrors || error is not null,
				cancelled = outcome.WasCancelled,
				error,
				subject,
				dialogs = capture.DialogSummaries(),
				log = capture.StatusLog(),
			};
		} finally {
			operationLease.Dispose();
			ctx.Emit( "operation.completed", new
			{
				completedWithoutErrors = !cancelledByToken && outcome.CompletedWithoutErrors && error is null,
				WasCancelled = cancelledByToken || outcome.WasCancelled,
				error,
			} );
		}
	}

	public static object EntryToJson( EntryRow e ) => new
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

	/// <summary>execute_kw with the signed-in credentials. Arguments are JSON nodes and are sent verbatim.</summary>
	public static async Task<JsonElement> ExecuteKwAsync(
		string model, string method, IReadOnlyList<JsonNode?> args, JsonObject kwargs, int timeoutMs, CancellationToken token )
	{
		OdooDefaults odoo = OdooDefaults.Instance;
		if( odoo.OdooId <= 0 )
			throw AutomationException.NotLoggedIn( "not signed in to Odoo" );
		JsonElement argsElement = JsonSerializer.SerializeToElement(
			AutomationJson.ToJsonArray( args.Select( static n => n?.DeepClone() ) ), AutomationJson.Options );
		JsonElement kwargsElement = JsonSerializer.SerializeToElement( kwargs, AutomationJson.Options );
		return Unwrap( await OdooRpc.CallAsync(
			"object", "execute_kw",
			[ odoo.OdooDb, odoo.OdooId, odoo.OdooPass, model, method, argsElement, kwargsElement ],
			timeoutMs, token ).ConfigureAwait( false ) );
	}

	// ------------------------------------------------------------------ odoo

	private static void RegisterOdoo( AutomationRegistry r )
	{
		CommandGroup odoo = r.Group( "odoo", OdooRead );

		void Kw(
			string name, string title, string desc, Action<SchemaBuilder> schema,
			Func<AutomationArgs, (string Method, IReadOnlyList<JsonNode?> Args, JsonObject Kwargs)> build, bool write = false )
			=> odoo.Add( name, title, desc, schema,
				( a, _, token ) =>
				{
					(string method, IReadOnlyList<JsonNode?> args, JsonObject kwargs) = build( a );
					return ExecuteKwAsync(
						a.RequiredString( "model" ), method, args, kwargs,
						write ? OdooRpc.BulkTimeout : OdooRpc.LongTimeout, token );
				},
				write ? OdooWrite | AutomationHints.Destructive : OdooRead );

		odoo.Add( "models", "HackPDM Odoo models",
			"The Odoo models HackPDM uses, with their technical names. Any other installed model can also be queried with the odoo.* commands.",
			static ( _, _ ) => KnownOdooModels, Read );

		odoo.Add( "version", "Odoo server version",
			"Calls common.version on the configured Odoo server (works without signing in) and returns its version info.",
			static async ( _, _, token ) => Unwrap(
				await OdooRpc.CallAsync( "common", "version", [], 5000, token ).ConfigureAwait( false ) ),
			Read | AutomationHints.OpenWorld );

		Kw( "search_read", "Search and read records",
			"Odoo search_read: records of 'model' matching 'domain' with the listed 'fields'. Domains use Odoo syntax, e.g. [[\"name\",\"ilike\",\"bracket\"],[\"deleted\",\"=\",false]]. "
				+ "Always pass 'fields' and a 'limit' to keep results small. Many2one fields come back as [id, display_name].",
			static s => s.Model( "Technical model name, e.g. hp.entry" )
				.Domain( "Odoo domain (list of [field, operator, value] triples and '&','|','!' operators); default []" )
				.StringArray( "fields", "Fields to return (default: all — avoid, it can be large)" )
				.SearchPaging( 80, "Maximum records", "Sort, e.g. 'name asc, id desc'", 100_000 )
				.OdooContext( "Odoo context (e.g. {\"active_test\": false} to include archived records)" ),
			static a => (
				"search_read",
				[],
				Kwargs(
					a, defaultLimit: 80, domain: DomainNode( a ),
					fields: a.StringList( "fields" ), includeEmptyFields: true )) );

		Kw( "search", "Search record ids",
			"Odoo search: ids of 'model' records matching 'domain'.",
			static s => s.Model().Domain().SearchPaging( 1000, "Maximum ids", "Sort, e.g. 'id desc'" ).OdooContext(),
			static a => ("search", [ DomainNode( a ) ], Kwargs( a, 1000 )) );

		Kw( "search_count", "Count records",
			"Odoo search_count: how many 'model' records match 'domain'.",
			static s => s.Model().Domain().OdooContext(),
			static a => ("search_count", [ DomainNode( a ) ], Kwargs( a )) );

		Kw( "read", "Read records by id",
			"Odoo read: the given 'fields' of the records 'ids' of 'model'.",
			static s => s.Model().Ids().StringArray( "fields", "Fields to return (default all)" ).OdooContext(),
			static a => ("read", [ RequiredIds( a ) ], Kwargs( a, fields: a.StringList( "fields" ) )) );

		Kw( "fields_get", "Describe a model's fields",
			"Odoo fields_get: field names, types, labels, relations and selection values of 'model'. Use it before building domains or writes.",
			static s => s.Model().StringArray( "attributes", "Field attributes to return", minItems: 0 ),
			static a => ("fields_get", [], new JsonObject
			{
				[ "attributes" ] = AutomationJson.ToValueArray(
					a.StringList( "attributes" ) is { Count: > 0 } attrs ? attrs : DefaultFieldAttributes ),
			}) );

		Kw( "create", "Create records",
			"Odoo create: creates one record from 'values' (or several from 'values_list') in 'model' and returns the new id(s). "
				+ "Prefer the pdm.* commands for vault files; writing hp.* records directly bypasses the client's safeguards.",
			static s => s.Model()
				.Object( "values", "Field values of one record" )
				.Array( "values_list", "Field values of several records" )
				.OdooContext(),
			static a => ("create", [ a.Has( "values_list" )
				? a.RequiredNode<JsonArray>( "values_list", JsonValueKind.Array, "a JSON array" )
				: a.RequiredNode<JsonObject>( "values", JsonValueKind.Object, "a JSON object" ) ], Kwargs( a )), write: true );

		Kw( "write", "Update records",
			"Odoo write: sets 'values' on the records 'ids' of 'model'. Returns true on success.",
			static s => s.Model().Ids().Object( "values", "Field values to set", required: true ).OdooContext(),
			static a => (
				"write",
				[ RequiredIds( a ), a.RequiredNode<JsonObject>( "values", JsonValueKind.Object, "a JSON object" ) ],
				Kwargs( a )),
			write: true );

		Kw( "unlink", "Delete records",
			"Odoo unlink: permanently deletes the records 'ids' of 'model'. Irreversible. For vault files use pdm.delete (logical, restorable) instead.",
			static s => s.Model().Ids().OdooContext(),
			static a => ("unlink", [ RequiredIds( a ) ], Kwargs( a )),
			write: true );

		odoo.Add( "execute", "Call a model method",
			"Calls any public method of an Odoo model (execute_kw) with positional 'args' and keyword 'kwargs', e.g. model=hp.directory method=get_entries. "
				+ "This can change or delete data depending on the method.",
			static s => s.Model().String( "method", "Model method name", required: true )
				.Array( "args", "Positional arguments; default []" ).Object( "kwargs", "Keyword arguments; default {}" )
				.TimeoutMs( OdooRpc.BulkTimeout, "RPC timeout", 1000, 600_000 ),
			static ( a, _, token ) =>
			{
				JsonArray args = a.OptionalNode<JsonArray>( "args", JsonValueKind.Array ) ?? [];
				JsonObject kwargs = a.OptionalNode<JsonObject>( "kwargs", JsonValueKind.Object ) ?? [];
				return ExecuteKwAsync(
					a.RequiredString( "model" ), a.RequiredString( "method" ),
					[ .. args.Select( static n => n?.DeepClone() ) ], kwargs, a.Int( "timeout_ms", OdooRpc.BulkTimeout ), token );
			}, OdooWrite | AutomationHints.Destructive );

		odoo.Add( "call", "Raw JSON-RPC call",
			"Lowest-level escape hatch: POSTs a JSON-RPC call (service/method/args) to the Odoo server's /jsonrpc endpoint. "
				+ "For 'object' service calls the db/uid/password prefix is NOT added for you; use odoo.execute for model methods.",
			static s => s.String( "service", "Odoo service: common, object, db", required: true )
				.String( "method", "Service method, e.g. version, execute_kw", required: true )
				.Array( "args", "Positional arguments" )
				.TimeoutMs( OdooRpc.BulkTimeout, "RPC timeout", min: null ),
			static async ( a, _, token ) => Unwrap( await OdooRpc.CallAsync(
				a.RequiredString( "service" ), a.RequiredString( "method" ),
				a.Plain( "args" ) as List<object?> ?? [],
				a.Int( "timeout_ms", OdooRpc.BulkTimeout ), token ).ConfigureAwait( false ) ),
			AutomationHints.OpenWorld | AutomationHints.Destructive );
	}

	private static JsonArray RequiredIds( AutomationArgs a ) => AutomationJson.ToValueArray( a.IntList( "ids", required: true ) );
	private static JsonNode DomainNode( AutomationArgs a ) => a.OptionalNode<JsonArray>( "domain", JsonValueKind.Array ) ?? [];

	private static JsonObject Kwargs(
		AutomationArgs a, int? defaultLimit = null, JsonNode? domain = null,
		IReadOnlyList<string>? fields = null, bool includeEmptyFields = false )
	{
		JsonObject kwargs = [];
		if( a.OptionalNode<JsonObject>( "context", JsonValueKind.Object ) is { } ctx )
			kwargs[ "context" ] = ctx;
		if( defaultLimit is int lim )
		{
			kwargs[ "limit" ] = a.Int( "limit", lim );
			kwargs[ "offset" ] = a.Int( "offset", 0 );
			if( a.NonEmpty( "order" ) is { } order )
				kwargs[ "order" ] = order;
		}
		if( domain is not null )
			kwargs[ "domain" ] = domain;
		if( fields is not null && ( includeEmptyFields || fields.Count > 0 ) )
			kwargs[ "fields" ] = AutomationJson.ToValueArray( fields );
		return kwargs;
	}

	// ------------------------------------------------------------------ pdm workflows

	private static void RegisterPdm( AutomationRegistry r, CoreAutomationServices services )
	{
		const AutomationHints Op = AutomationHints.OpenWorld | AutomationHints.RequiresLogin;
		CommandGroup pdm = r.Group( "pdm", Op );

		void EntryOp(
			string name, string title, string description, string verb, string lockName,
			Func<IPdmWorkflowService, AutomationArgs, IReadOnlyList<int>, CancellationToken, Task> op,
			Action<SchemaBuilder>? extraSchema = null, AutomationHints? hints = null,
			Action<AutomationArgs, AutomationContext>? validate = null )
			=> pdm.Add( name, title, description,
				s =>
				{
					s.EntryIds( $"hp.entry ids to {verb}" )
						.DirectoryId( $"Instead of entry_ids: {verb} every entry in this hp.directory" )
						.Boolean( "recursive", "With directory_id: include subfolders", @default: true )
						.CoreDialogs();
					extraSchema?.Invoke( s );
				},
				async ( a, ctx, token ) =>
				{
					validate?.Invoke( a, ctx );
					IPdmWorkflowService wf = LockWorkflow( services, lockName );
					IReadOnlyList<int> ids = await ResolveEntryIdsAsync( a, services, false, token ).ConfigureAwait( false );
					return await RunOperationAsync(
						a, ctx, services, () => op( wf, a, ids, token ),
						new { entryCount = ids.Count }, token, lockName ).ConfigureAwait( false );
				}, hints );

		EntryOp( "get_latest", "Get latest",
			"Downloads the latest committed version of the given entries (and the files they depend on) into the vault. "
				+ "Local files with uncommitted changes are kept. Returns the operation outcome, the status log lines and any dialogs.",
			"download", "Get Latest", static ( wf, _, ids, token ) => wf.GetLatestAsync( ids, token ) );

		EntryOp( "checkout", "Check out",
			"Checks out the given entries to this user and workstation (locks them for editing). With latest=true (default) the latest version is downloaded first.",
			"check out", "Checkout",
			static ( wf, a, ids, token ) => a.Bool( "latest", true )
				? wf.CheckoutLatestAsync( ids, a.Bool( "include_dependencies", false ), token )
				: wf.CheckoutAsync( ids, a.Bool( "include_dependencies", false ), token ),
			static s => s.Booleans(
				("latest", "Get the latest version before checking out", true),
				("include_dependencies", "Also check out referenced dependency entries", false) ) );

		EntryOp( "undo_checkout", "Undo check out",
			"Releases this user's checkout of the given entries without committing.",
			"release", "Undo Checkout",
			static ( wf, a, ids, token ) => wf.UnCheckoutAsync(
				ids, a.Bool( "include_dependencies", false ), a.Bool( "revert_local_changes", false ), token ),
			static s => s.Booleans(
				("include_dependencies", "Also release referenced dependency entries", false),
				("revert_local_changes", "Overwrite uncommitted local changes with the server version", false) ),
			validate: static ( a, ctx ) =>
			{
				if( a.Bool( "revert_local_changes", false ) )
				{
					ctx.Registry.Policy.ThrowIfRefused(
						"pdm.undo_checkout.revert_local_changes",
						isReadOnly: false,
						isDestructive: true,
						"pdm.undo_checkout" );
				}
			} );

		pdm.Add( "commit", "Commit (check in)",
			"Commits local files to the server as new versions. 'paths' are absolute local paths inside the vault; a folder commits every changed file in it. "
				+ "SolidWorks dependencies are scanned and included. Use pdm.commit_preview first to see what would be committed.",
			static s => s.VaultPaths().CoreDialogs(),
			async ( a, ctx, token ) =>
			{
				IPdmWorkflowService wf = LockWorkflow( services, "Commit" );
				List<HackFile> files = await CollectCommitFilesAsync( a, services, token ).ConfigureAwait( false );
				return files.Count == 0
					? new { committed = false, reason = "nothing to commit (no new or changed files at those paths)" }
					: await RunOperationAsync(
						a, ctx, services, () => wf.CommitAsync( files, token ),
						new { fileCount = files.Count, files = files.Select( static f => f.FullPath ).ToList() },
						token, "Commit" ).ConfigureAwait( false );
			}, Op | AutomationHints.Destructive );

		pdm.Add( "commit_preview", "Preview a commit",
			"Lists the files pdm.commit would send for 'paths' (including scanned dependencies) without committing anything.",
			static s => s.VaultPaths(),
			async ( a, _, token ) =>
			{
				List<HackFile> files = await CollectCommitFilesAsync( a, services, token ).ConfigureAwait( false );
				return new
				{
					count = files.Count,
					files = files.Select( static f => new { f.FullPath, f.Name, f.FileSize, f.Checksum } ).ToList(),
				};
			}, OdooRead & ~AutomationHints.Idempotent );

		EntryOp( "delete", "Delete (logical)",
			"Marks the given entries deleted on the server (restorable with pdm.restore). Local copies are left alone.",
			"delete", "Delete", static ( wf, _, ids, token ) => wf.LogicalDeleteAsync( ids, token ),
			hints: Op | AutomationHints.Destructive );

		pdm.Add( "restore", "Restore deleted entries",
			"Restores logically deleted entries in a directory (optionally including subfolders).",
			static s => s.DirectoryId( required: true )
				.Boolean( "recursive", "Include subfolders", @default: false )
				.CoreDialogs( withEnum: false ),
			( a, ctx, token ) => RunLockedAsync( a, ctx, services, "Restore",
				wf => wf.RestoreDeletedInDirectoryAsync(
					a.RequiredInt( "directory_id" ), a.Bool( "recursive", false ), token ), null, token ) );

		pdm.Add( "permanent_delete", "Delete permanently",
			"Permanently removes the given entries and all their versions from the server. Irreversible; PDM administrators only (see pdm.is_admin).",
			static s => s.EntryIds( "hp.entry ids", required: true ).CoreDialogs( withEnum: false ),
			( a, ctx, token ) =>
			{
				IReadOnlyList<int> ids = a.IntList( "entry_ids", required: true );
				return RunLockedResultAsync( a, ctx, services, "Permanent Delete", "deleted",
					wf => wf.PermanentDeleteAsync( ids, token ), new { entryCount = ids.Count }, token );
			}, Op | AutomationHints.Destructive );

		pdm.Add( "is_admin", "Is PDM admin",
			"Whether the signed-in user is a HackPDM administrator (allowed to delete permanently, manage file types, …).",
			async ( _, _, token ) => new
			{
				isAdmin = await WorkflowFor( services, token ).IsCurrentUserPdmAdminAsync( token ).ConfigureAwait( false ),
			}, OdooRead );

		pdm.Add( "plan_version_download", "Plan a version download",
			"For a version id: the version record, whether it is the latest, and every version id (with dependencies) a download would fetch.",
			static s => s.VersionId( required: true ),
			( a, _, token ) => WorkflowFor( services, token ).PlanVersionDownloadAsync( a.RequiredInt( "version_id" ), token ),
			OdooRead );

		pdm.Add( "download_versions", "Download specific versions",
			"Downloads the given hp.version ids into the vault (overwriting the local copies). Returns the versions actually downloaded.",
			static s => s.IntegerArray( "version_ids", "hp.version ids", required: true, minItems: 1 ).CoreDialogs(),
			( a, ctx, token ) =>
			{
				IReadOnlyList<int> ids = a.IntList( "version_ids", required: true );
				return RunLockedResultAsync( a, ctx, services, "Download Versions", "downloaded",
					wf => wf.DownloadVersionsAsync( ids, token ), null, token );
			}, Op | AutomationHints.Destructive );

		pdm.Add( "resumable_download", "Interrupted download",
			"The saved state of an interrupted Get Latest that can be resumed, or null.",
			( _, _ ) => services.Workflow().GetResumableDownload(), Read );

		pdm.Add( "resume_download", "Resume interrupted download",
			"Resumes the interrupted Get Latest saved in pdm.resumable_download.",
			static s => s.CoreDialogs( withEnum: false ),
			( a, ctx, token ) => RunLockedResultAsync( a, ctx, services, "Resume Download", "resumed",
				wf => wf.ResumeDownloadAsync( token ), null, token ) );

		pdm.Add( "clear_resumable_download", "Forget interrupted download",
			"Discards the saved interrupted-download state.",
			( _, _ ) =>
			{
				LockWorkflow( services, "Clear Saved Download" ).ClearResumableDownload();
				return new { cleared = true };
			}, AutomationHints.Idempotent | AutomationHints.Destructive );

		pdm.Add( "has_active_commit", "Commit in progress?",
			"Whether a commit is running or paused right now.",
			( _, _ ) => new { active = services.Workflow().HasActiveCommit }, Read );
	}

	private static async Task<IReadOnlyList<int>> ResolveEntryIdsAsync(
		AutomationArgs a, CoreAutomationServices services, bool includeDeleted, CancellationToken token )
	{
		token.ThrowIfCancellationRequested();
		if( a.IntList( "entry_ids" ) is { Count: > 0 } ids )
			return ids;
		if( a.Int( "directory_id" ) is int dir )
		{
			return await services.Workflow()
				.GetDirectoryEntryIdsAsync( dir, a.Bool( "recursive", true ), includeDeleted, token )
				.ConfigureAwait( false );
		}
		throw AutomationException.Invalid( "pass 'entry_ids' or 'directory_id'" );
	}

	private static async Task<List<HackFile>> CollectCommitFilesAsync(
		AutomationArgs a, CoreAutomationServices services, CancellationToken token )
	{
		HashSet<string> seen = new( PwaPaths.PathComparer );
		List<HackFile> files = [];
		List<EntryRow> rows = [];
		IPdmWorkflowService wf = services.Workflow();
		void AddUnique( IEnumerable<HackFile> batch )
			=> files.AddRange( batch.Where( f => f.FullPath is { } n && seen.Add( n ) ) );

		foreach( string raw in a.StringList( "paths", required: true ) )
		{
			token.ThrowIfCancellationRequested();
			if( string.IsNullOrWhiteSpace( raw ) || !Path.IsPathFullyQualified( raw ) || !PwaPaths.IsInside( raw ) )
				throw AutomationException.Invalid( $"'{raw}' is not inside the vault '{PwaPaths.Vault}'" );
			string path;
			try
			{
				path = Path.GetFullPath( raw );
			}
			catch( Exception ex ) when( ex is ArgumentException or NotSupportedException or PathTooLongException )
			{
				throw AutomationException.Invalid( $"'{raw}' is not a valid vault path: {ex.Message}" );
			}
			if( !PwaPaths.IsInside( path ) )
				throw AutomationException.Invalid( $"'{raw}' is not inside the vault '{PwaPaths.Vault}'" );
			if( Directory.Exists( path ) )
				AddUnique( await wf.CollectFolderCommitFilesAsync( path, token ).ConfigureAwait( false ) );
			else if( File.Exists( path ) )
			{
				EntryRow row = await services.EntryList
					.RefreshRowAsync( null, path, filterUnknownTypes: true, token ).ConfigureAwait( false )
					?? throw AutomationException.Invalid( $"'{raw}' cannot be committed (filtered or unknown file type)" );
				rows.Add( row );
			}
			else
				throw AutomationException.NotFound( $"'{raw}' does not exist" );
		}
		if( rows.Count > 0 )
			AddUnique( await wf.CollectCommitFilesAsync( rows, token ).ConfigureAwait( false ) );
		return files;
	}

	private static IPdmWorkflowService WorkflowFor( CoreAutomationServices services, CancellationToken token )
	{
		token.ThrowIfCancellationRequested();
		return services.Workflow();
	}

	private static IPdmWorkflowService LockWorkflow( CoreAutomationServices services, string operationName )
	{
		IPdmWorkflowService wf = services.Workflow();
		wf.OperationLock.ThrowIfLockedByOther( operationName );
		return wf;
	}

	private static Task<object> RunLockedAsync(
		AutomationArgs a, AutomationContext ctx, CoreAutomationServices services,
		string operationName, Func<IPdmWorkflowService, Task> operation, object? subject, CancellationToken token )
	{
		IPdmWorkflowService wf = LockWorkflow( services, operationName );
		return RunOperationAsync( a, ctx, services, () => operation( wf ), subject, token, operationName );
	}

	private static async Task<JsonObject> RunLockedResultAsync<T>(
		AutomationArgs a, AutomationContext ctx, CoreAutomationServices services,
		string operationName, string resultKey, Func<IPdmWorkflowService, Task<T>> operation,
		object? subject, CancellationToken token )
	{
		IPdmWorkflowService wf = LockWorkflow( services, operationName );
		T result = default!;
		object outcome = await RunOperationAsync(
			a, ctx, services, async () => result = await operation( wf ).ConfigureAwait( false ),
			subject, token, operationName ).ConfigureAwait( false );
		return new JsonObject
		{
			[ resultKey ] = AutomationJson.ToNode( result ),
			[ "outcome" ] = AutomationJson.ToNode( outcome ),
		};
	}

	private static T Unwrap<T>( Result<T> result )
		=> result.Ok ? result.Value! : throw AutomationException.ServerError( result.Error );

	private static SchemaBuilder CoreDialogs( this SchemaBuilder s, bool withEnum = true )
		=> s.Dialogs( DialogsArgDescription, withEnum );
}