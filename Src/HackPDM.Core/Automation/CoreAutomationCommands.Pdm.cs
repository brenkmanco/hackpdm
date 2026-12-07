using HackPDM.Core.Pdm;
using HackPDM.Core.Services;

namespace HackPDM.Core.Automation;

public static partial class CoreAutomationCommands
{
	private static void RegisterPdm( AutomationRegistry r, CoreAutomationServices services )
	{
		const AutomationHints Op = AutomationHints.OpenWorld | AutomationHints.RequiresLogin;

		void RegisterEntryOp(
			string name,
			string title,
			string description,
			string verb,
			string lockName,
			AutomationHints hints,
			Action<SchemaBuilder>? extraSchema,
			Func<IPdmWorkflowService, AutomationArgs, IReadOnlyList<int>, CancellationToken, Task> op )
		{
			r.Register(
				name,
				title,
				description,
				s =>
				{
					AddEntryIdsArg( s, $"hp.entry ids to {verb}" )
						.Integer( "directory_id", $"Instead of entry_ids: {verb} every entry in this hp.directory" )
						.Boolean( "recursive", "With directory_id: include subfolders", @default: true );
					AddDialogsArg( s );
					extraSchema?.Invoke( s );
				},
				hints,
				async ( a, ctx, token ) =>
				{
					IPdmWorkflowService wf = services.Workflow();
					wf.OperationLock.ThrowIfLockedByOther( lockName );
					IReadOnlyList<int> ids = await ResolveEntryIdsAsync( a, services, includeDeleted: false, token ).ConfigureAwait( false );
					return await RunOperationAsync( a, ctx, services, () => op( wf, a, ids, token ), new { entryCount = ids.Count }, token, lockName ).ConfigureAwait( false );
				} );
		}

		RegisterEntryOp( "pdm.get_latest", "Get latest",
			"Downloads the latest committed version of the given entries (and the files they depend on) into the vault. "
				+ "Local files with uncommitted changes are kept. Returns the operation outcome, the status log lines and any dialogs.",
			"download", "Get Latest", Op, null,
			static ( wf, _, ids, token ) => wf.GetLatestAsync( ids, token ) );

		RegisterEntryOp( "pdm.checkout", "Check out",
			"Checks out the given entries to this user and workstation (locks them for editing). With latest=true (default) the latest version is downloaded first.",
			"check out", "Checkout", Op,
			static s => s.Boolean( "latest", "Get the latest version before checking out", @default: true )
				.Boolean( "include_dependencies", "Also check out referenced dependency entries", @default: false ),
			static ( wf, a, ids, token ) => a.Bool( "latest", true )
				? wf.CheckoutLatestAsync( ids, a.Bool( "include_dependencies", false ), token )
				: wf.CheckoutAsync( ids, a.Bool( "include_dependencies", false ), token ) );

		RegisterEntryOp( "pdm.undo_checkout", "Undo check out",
			"Releases this user's checkout of the given entries without committing.",
			"release", "Undo Checkout", Op,
			static s => s.Boolean( "include_dependencies", "Also release referenced dependency entries", @default: false )
				.Boolean( "revert_local_changes", "Overwrite uncommitted local changes with the server version", @default: false ),
			static ( wf, a, ids, token ) => wf.UnCheckoutAsync( ids, a.Bool( "include_dependencies", false ), a.Bool( "revert_local_changes", false ), token ) );

		r.Register(
			"pdm.commit",
			"Commit (check in)",
			"Commits local files to the server as new versions. 'paths' are absolute local paths inside the vault; a folder commits every changed file in it. "
				+ "SolidWorks dependencies are scanned and included. Use pdm.commit_preview first to see what would be committed.",
			s => AddDialogsArg( s.StringArray( "paths", "Absolute local file or folder paths inside the vault", required: true, minItems: 1 ) ),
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

		RegisterEntryOp( "pdm.delete", "Delete (logical)",
			"Marks the given entries deleted on the server (restorable with pdm.restore). Local copies are left alone.",
			"delete", "Delete", Op | AutomationHints.Destructive, null,
			static ( wf, _, ids, token ) => wf.LogicalDeleteAsync( ids, token ) );

		r.Register(
			"pdm.restore",
			"Restore deleted entries",
			"Restores logically deleted entries in a directory (optionally including subfolders).",
			s => AddDialogsArg( s.Integer( "directory_id", "hp.directory id", required: true ).Boolean( "recursive", "Include subfolders", @default: false ), withEnum: false ),
			Op,
			( a, ctx, token ) => RunLockedAsync( a, ctx, services, "Restore",
				wf => wf.RestoreDeletedInDirectoryAsync( a.RequiredInt( "directory_id" ), a.Bool( "recursive", false ), token ), null, token ) );

		r.Register(
			"pdm.permanent_delete",
			"Delete permanently",
			"Permanently removes the given entries and all their versions from the server. Irreversible; PDM administrators only (see pdm.is_admin).",
			s => AddDialogsArg( AddEntryIdsArg( s, "hp.entry ids", required: true ), withEnum: false ),
			Op | AutomationHints.Destructive,
			async ( a, ctx, token ) =>
			{
				IReadOnlyList<int> ids = a.IntList( "entry_ids", required: true );
				(bool deleted, object outcome) = await RunLockedAsync( a, ctx, services, "Permanent Delete",
					wf => wf.PermanentDeleteAsync( ids, token ), new { entryCount = ids.Count }, token ).ConfigureAwait( false );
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
			( a, _, token ) =>
			{
				token.ThrowIfCancellationRequested();
				return services.Workflow().PlanVersionDownloadAsync( a.RequiredInt( "version_id" ), token );
			} );

		r.Register(
			"pdm.download_versions",
			"Download specific versions",
			"Downloads the given hp.version ids into the vault (overwriting the local copies). Returns the versions actually downloaded.",
			s => AddDialogsArg( s.IntegerArray( "version_ids", "hp.version ids", required: true, minItems: 1 ) ),
			Op | AutomationHints.Destructive,
			async ( a, ctx, token ) =>
			{
				IReadOnlyList<int> ids = a.IntList( "version_ids", required: true );
				(IReadOnlyList<int> done, object outcome) = await RunLockedAsync( a, ctx, services, "Download Versions",
					wf => wf.DownloadVersionsAsync( ids, token ), null, token ).ConfigureAwait( false );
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
			s => AddDialogsArg( s, withEnum: false ),
			Op,
			async ( a, ctx, token ) =>
			{
				(bool resumed, object outcome) = await RunLockedAsync( a, ctx, services, "Resume Download",
					wf => wf.ResumeDownloadAsync( token ), null, token ).ConfigureAwait( false );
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
		void AddUnique( IEnumerable<HackFile> batch )
		{
			foreach( HackFile f in batch )
			{
				if( f.FullPath is { } n && seen.Add( n ) )
					files.Add( f );
			}
		}
		foreach( string raw in a.StringList( "paths", required: true ) )
		{
			token.ThrowIfCancellationRequested();
			string path = Path.GetFullPath( raw );
			if( !PwaPaths.IsInside( path ) )
				throw new AutomationException( AutomationErrorCodes.InvalidArguments, $"'{raw}' is not inside the vault '{PwaPaths.Vault}'" );
			if( Directory.Exists( path ) )
				AddUnique( await wf.CollectFolderCommitFilesAsync( path, token ).ConfigureAwait( false ) );
			else if( File.Exists( path ) )
			{
				if( await services.EntryList.RefreshRowAsync( null, path, filterUnknownTypes: true, token ).ConfigureAwait( false ) is { } row )
					rows.Add( row );
				else
					throw new AutomationException( AutomationErrorCodes.InvalidArguments, $"'{raw}' cannot be committed (filtered or unknown file type)" );
			}
			else
				throw new AutomationException( AutomationErrorCodes.NotFound, $"'{raw}' does not exist" );
		}
		if( rows.Count > 0 )
			AddUnique( await wf.CollectCommitFilesAsync( rows, token ).ConfigureAwait( false ) );
		return files;
	}
}
