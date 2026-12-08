using System.Text.Json.Nodes;

using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Pdm;
using HackPDM.Core.Queries;
using HackPDM.Core.Services;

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
	internal static readonly string[] DialogModeNames = [ "auto_ok", "auto_accept", "auto_decline", "show" ];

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
		AutomationArgs a,
		AutomationContext ctx,
		CoreAutomationServices services,
		Func<Task> operation,
		object? subject,
		CancellationToken token = default,
		string? operationName = null )
	{
		token.ThrowIfCancellationRequested();
		using IDisposable operationLease = services.Workflow().OperationLock.AcquireOrThrow( operationName ?? "PDM operation" );
		AutomationDialogMode mode = AutomationDialogScope.TryParseMode( a.String( "dialogs" ), out AutomationDialogMode parsed ) ? parsed : AutomationDialogMode.AutoOk;
		List<CapturedDialog> dialogs = [];
		long startSeq = ctx.Registry.Events.LastSequence;
		ctx.Emit( "operation.started", subject );
		OperationOutcome outcome = new( false, false, false );
		string? error = null;
		bool cancelledByToken = false;
		int cancelInvoked = 0;
		void TriggerCancel()
		{
			if( Interlocked.Exchange( ref cancelInvoked, 1 ) == 0 )
				services.CancelOperation?.Invoke();
		}
		try
		{
			using( AutomationDialogScope.Begin( mode, dialogs ) )
			{
				try
				{
					using CancellationTokenRegistration cancelReg = token.Register( static cb => ( (Action)cb! )(), (Action)TriggerCancel );
					outcome = await services.TrackOperation( operation ).WaitAsync( token ).ConfigureAwait( false );
				}
				catch( OperationCanceledException ) when( token.IsCancellationRequested )
				{
					TriggerCancel();
					cancelledByToken = true;
					outcome = new OperationOutcome( false, false, true );
					throw;
				}
				catch( OperationCanceledException )
				{
					outcome = new OperationOutcome( false, false, true );
				}
				catch( PdmOperationInProgressException )
				{
					throw;
				}
				catch( Exception e )
				{
					error = e.Message;
					outcome = new OperationOutcome( false, true, false );
				}
			}
			try
			{
				services.AfterStateChange?.Invoke();
			}
			catch
			{
			}
			List<JsonNode?> log = ctx.Registry.Events.Since( startSeq, 500, "status.log" ).Select( e => e.Payload ).ToList();
			return new
			{
				completedWithoutErrors = outcome.CompletedWithoutErrors && error is null,
				hadErrors = outcome.HadErrors || error is not null,
				cancelled = outcome.WasCancelled,
				error,
				subject,
				dialogs = dialogs.Select( d => new { d.Caption, d.Message, buttons = d.Buttons.ToString(), autoAnswer = d.AutoAnswer?.ToString() } ).ToList(),
				log,
			};
		}
		finally
		{
			ctx.Emit( "operation.completed", new
			{
				completedWithoutErrors = !cancelledByToken && outcome.CompletedWithoutErrors && error is null,
				WasCancelled = cancelledByToken || outcome.WasCancelled,
				error,
			} );
		}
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

	private static IPdmWorkflowService LockWorkflow( CoreAutomationServices services, string operationName )
	{
		IPdmWorkflowService wf = services.Workflow();
		wf.OperationLock.ThrowIfLockedByOther( operationName );
		return wf;
	}

	private static async Task<object?> RunLockedAsync(
		AutomationArgs a, AutomationContext ctx, CoreAutomationServices services,
		string operationName, Func<IPdmWorkflowService, Task> operation, object? subject, CancellationToken token )
	{
		IPdmWorkflowService wf = LockWorkflow( services, operationName );
		return await RunOperationAsync( a, ctx, services, () => operation( wf ), subject, token, operationName ).ConfigureAwait( false );
	}

	private static async Task<(T Result, object Outcome)> RunLockedAsync<T>(
		AutomationArgs a, AutomationContext ctx, CoreAutomationServices services,
		string operationName, Func<IPdmWorkflowService, Task<T>> operation, object? subject, CancellationToken token )
	{
		IPdmWorkflowService wf = LockWorkflow( services, operationName );
		T result = default!;
		object outcome = await RunOperationAsync(
			a, ctx, services, async () => result = await operation( wf ).ConfigureAwait( false ),
			subject, token, operationName ).ConfigureAwait( false );
		return ( result, outcome );
	}

	private static T Unwrap<T>( Result<T> result )
		=> result.Ok ? result.Value! : throw new AutomationException( AutomationErrorCodes.ServerError, result.Error );

	internal static SchemaBuilder Dialogs( this SchemaBuilder s, bool withEnum = true )
		=> s.String( "dialogs", DialogsArgDescription, @default: "auto_ok", @enum: withEnum ? DialogModeNames : null );
	internal static SchemaBuilder EntryIds( this SchemaBuilder s, string description, bool required = false )
		=> s.IntegerArray( "entry_ids", description, required: required, minItems: 1 );
	internal static SchemaBuilder VaultPath( this SchemaBuilder s, string description, bool required = false )
		=> s.String( "path", description, required: required );
	internal static SchemaBuilder VaultPaths( this SchemaBuilder s )
		=> s.StringArray( "paths", "Absolute local file or folder paths inside the vault", required: true, minItems: 1 );
	internal static SchemaBuilder Limit( this SchemaBuilder s, int @default, string description, int? max = null )
		=> s.Integer( "limit", description, @default: @default, minimum: 1, maximum: max );
	internal static SchemaBuilder Model( this SchemaBuilder s, string description = "Technical model name" )
		=> s.String( "model", description, required: true );
	internal static SchemaBuilder OdooContext( this SchemaBuilder s, string description = "Odoo context" )
		=> s.Object( "context", description );
	internal static SchemaBuilder Domain( this SchemaBuilder s, string description = "Odoo domain; default []" )
		=> s.Array( "domain", description );
	internal static SchemaBuilder Ids( this SchemaBuilder s )
		=> s.IntegerArray( "ids", "Record ids", required: true, minItems: 1 );
	internal static SchemaBuilder SearchPaging(
		this SchemaBuilder s, int defaultLimit, string limitDesc, string orderDesc, int? maxLimit = null )
		=> s.Limit( defaultLimit, limitDesc, maxLimit )
			.Integer( "offset", "Records to skip", @default: 0, minimum: 0 )
			.String( "order", orderDesc );
}
