using HackPDM.Core.Pdm;
using HackPDM.Core.Services;

namespace HackPDM.Core.Automation;

public static partial class CoreAutomationCommands
{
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
				IPdmWorkflowService wf = services.Workflow();
				wf.OperationLock.ThrowIfLockedByOther( "Get Latest" );
				IReadOnlyList<int> ids = await ResolveEntryIdsAsync( a, services, includeDeleted: false, token ).ConfigureAwait( false );
				return await RunOperationAsync( a, ctx, services, () => wf.GetLatestAsync( ids, token ), new { entryCount = ids.Count }, token, "Get Latest" ).ConfigureAwait( false );
			} );

		r.Register(
			"pdm.checkout",
			"Check out",
			"Checks out the given entries to this user and workstation (locks them for editing). With latest=true (default) the latest version is downloaded first.",
			s =>
			{
				EntryIdsSchema( "check out" )( s );
				s.Boolean( "latest", "Get the latest version before checking out", @default: true );
				s.Boolean( "include_dependencies", "Also check out referenced dependency entries", @default: false );
			},
			Op,
			async ( a, ctx, token ) =>
			{
				IPdmWorkflowService wf = services.Workflow();
				wf.OperationLock.ThrowIfLockedByOther( "Checkout" );
				IReadOnlyList<int> ids = await ResolveEntryIdsAsync( a, services, includeDeleted: false, token ).ConfigureAwait( false );
				bool includeDeps = a.Bool( "include_dependencies", false );
				return await RunOperationAsync(
					a,
					ctx,
					services,
					() => a.Bool( "latest", true )
						? wf.CheckoutLatestAsync( ids, includeDeps, token )
						: wf.CheckoutAsync( ids, includeDeps, token ),
					new { entryCount = ids.Count },
					token,
					"Checkout" ).ConfigureAwait( false );
			} );

		r.Register(
			"pdm.undo_checkout",
			"Undo check out",
			"Releases this user's checkout of the given entries without committing.",
			s =>
			{
				EntryIdsSchema( "release" )( s );
				s.Boolean( "include_dependencies", "Also release referenced dependency entries", @default: false );
				s.Boolean( "revert_local_changes", "Overwrite uncommitted local changes with the server version", @default: false );
			},
			Op,
			async ( a, ctx, token ) =>
			{
				IPdmWorkflowService wf = services.Workflow();
				wf.OperationLock.ThrowIfLockedByOther( "Undo Checkout" );
				IReadOnlyList<int> ids = await ResolveEntryIdsAsync( a, services, includeDeleted: false, token ).ConfigureAwait( false );
				bool includeDeps = a.Bool( "include_dependencies", false );
				bool revert = a.Bool( "revert_local_changes", false );
				return await RunOperationAsync( a, ctx, services, () => wf.UnCheckoutAsync( ids, includeDeps, revert, token ), new { entryCount = ids.Count }, token, "Undo Checkout" ).ConfigureAwait( false );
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
				IPdmWorkflowService wf = services.Workflow();
				wf.OperationLock.ThrowIfLockedByOther( "Commit" );
				List<HackFile> files = await CollectCommitFilesAsync( a, services, token ).ConfigureAwait( false );
				if( files.Count == 0 )
					return new { committed = false, reason = "nothing to commit (no new or changed files at those paths)" };
				return await RunOperationAsync( a, ctx, services, () => wf.CommitAsync( files, token ), new { fileCount = files.Count, files = files.Select( f => f.FullPath ).ToList() }, token, "Commit" ).ConfigureAwait( false );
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
				IPdmWorkflowService wf = services.Workflow();
				wf.OperationLock.ThrowIfLockedByOther( "Delete" );
				IReadOnlyList<int> ids = await ResolveEntryIdsAsync( a, services, includeDeleted: false, token ).ConfigureAwait( false );
				return await RunOperationAsync( a, ctx, services, () => wf.LogicalDeleteAsync( ids, token ), new { entryCount = ids.Count }, token, "Delete" ).ConfigureAwait( false );
			} );

		r.Register(
			"pdm.restore",
			"Restore deleted entries",
			"Restores logically deleted entries in a directory (optionally including subfolders).",
			s => s.Integer( "directory_id", "hp.directory id", required: true )
				.Boolean( "recursive", "Include subfolders", @default: false )
				.String( "dialogs", DialogsArgDescription, @default: "auto_ok" ),
			Op,
			async ( a, ctx, token ) =>
			{
				IPdmWorkflowService wf = services.Workflow();
				wf.OperationLock.ThrowIfLockedByOther( "Restore" );
				return await RunOperationAsync( a, ctx, services, () => wf.RestoreDeletedInDirectoryAsync( a.RequiredInt( "directory_id" ), a.Bool( "recursive", false ), token ), null, token, "Restore" ).ConfigureAwait( false );
			} );

		r.Register(
			"pdm.permanent_delete",
			"Delete permanently",
			"Permanently removes the given entries and all their versions from the server. Irreversible; PDM administrators only (see pdm.is_admin).",
			s => s.IntegerArray( "entry_ids", "hp.entry ids", required: true, minItems: 1 )
				.String( "dialogs", DialogsArgDescription, @default: "auto_ok" ),
			Op | AutomationHints.Destructive,
			async ( a, ctx, token ) =>
			{
				IPdmWorkflowService wf = services.Workflow();
				wf.OperationLock.ThrowIfLockedByOther( "Permanent Delete" );
				IReadOnlyList<int> ids = a.IntList( "entry_ids", required: true );
				bool deleted = false;
				object outcome = await RunOperationAsync( a, ctx, services, async () => deleted = await wf.PermanentDeleteAsync( ids, token ).ConfigureAwait( false ), new { entryCount = ids.Count }, token, "Permanent Delete" ).ConfigureAwait( false );
				return new { deleted, outcome };
			} );

		r.Register(
			"pdm.is_admin",
			"Is PDM admin",
			"Whether the signed-in user is a HackPDM administrator (allowed to delete permanently, manage file types, …).",
			null,
			OdooRead,
			async ( _, _, token ) =>
			{
				token.ThrowIfCancellationRequested();
				return new { isAdmin = await services.Workflow().IsCurrentUserPdmAdminAsync( token ).ConfigureAwait( false ) };
			} );

		r.Register(
			"pdm.plan_version_download",
			"Plan a version download",
			"For a version id: the version record, whether it is the latest, and every version id (with dependencies) a download would fetch.",
			s => s.Integer( "version_id", "hp.version id", required: true ),
			OdooRead,
			async ( a, _, token ) =>
			{
				token.ThrowIfCancellationRequested();
				return await services.Workflow().PlanVersionDownloadAsync( a.RequiredInt( "version_id" ), token ).ConfigureAwait( false );
			} );

		r.Register(
			"pdm.download_versions",
			"Download specific versions",
			"Downloads the given hp.version ids into the vault (overwriting the local copies). Returns the versions actually downloaded.",
			s => s.IntegerArray( "version_ids", "hp.version ids", required: true, minItems: 1 )
				.String( "dialogs", DialogsArgDescription, @default: "auto_ok" ),
			Op | AutomationHints.Destructive,
			async ( a, ctx, token ) =>
			{
				IPdmWorkflowService wf = services.Workflow();
				wf.OperationLock.ThrowIfLockedByOther( "Download Versions" );
				IReadOnlyList<int> ids = a.IntList( "version_ids", required: true );
				IReadOnlyList<int> done = [];
				object outcome = await RunOperationAsync( a, ctx, services, async () => done = await wf.DownloadVersionsAsync( ids, token ).ConfigureAwait( false ), null, token, "Download Versions" ).ConfigureAwait( false );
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
				IPdmWorkflowService wf = services.Workflow();
				wf.OperationLock.ThrowIfLockedByOther( "Resume Download" );
				bool resumed = false;
				object outcome = await RunOperationAsync( a, ctx, services, async () => resumed = await wf.ResumeDownloadAsync( token ).ConfigureAwait( false ), null, token, "Resume Download" ).ConfigureAwait( false );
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
				IPdmWorkflowService wf = services.Workflow();
				wf.OperationLock.ThrowIfLockedByOther( "Clear Saved Download" );
				wf.ClearResumableDownload();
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

	private static async Task<IReadOnlyList<int>> ResolveEntryIdsAsync( AutomationArgs a, CoreAutomationServices services, bool includeDeleted, CancellationToken token )
	{
		token.ThrowIfCancellationRequested();
		IReadOnlyList<int> ids = a.IntList( "entry_ids" );
		if( ids.Count > 0 )
			return ids;
		if( a.Int( "directory_id" ) is int dir )
			return await services.Workflow().GetDirectoryEntryIdsAsync( dir, a.Bool( "recursive", true ), includeDeleted, token ).ConfigureAwait( false );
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
			token.ThrowIfCancellationRequested();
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
				if( await services.EntryList.RefreshRowAsync( null, path, filterUnknownTypes: true, token ).ConfigureAwait( false ) is { } row )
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
}
