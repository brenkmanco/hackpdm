using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Common;
using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo.Models;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.Status;

namespace HackPDM.FileManager;

/// <summary>
/// Executes File Manager PDM workflows (directory, selected entries, history actions, local deletes)
/// with operation serialization (<c>S3-20</c>), checkout dependency/revert planning (<c>S3-04</c>),
/// confirmation &amp; outcome checks (<c>S3-02</c>, <c>S3-06</c>, <c>S3-13</c>, <c>S3-16</c>).
/// </summary>
internal sealed class FileManagerPdmCommandHandler(
	FileManagerState state,
	IPdmWorkflowService workflow,
	IEntryFileService files,
	ILocalFileWatcher localFiles,
	IDialogService dialogs,
	IOperationReporter reporter,
	CancellationTokenSource pageCancellation,
	Func<bool> isDisposed,
	Func<string, Func<Task>, Task> guardAsync,
	Func<string, Func<Task>, Task<bool>> runSerializedOperationAsync,
	Action<FileManagerRefresh> refresh,
	Func<IReadOnlyList<LocalFileChange>, Task> applyLocalChangesAsync,
	Action refreshResumableDownload,
	Action requestGraph )
{
	private static int[] RemoteIds( IEnumerable<EntryRow> rows )
		=> [ .. rows.Select( static r => r.Id ).OfType<int>().Where( static id => id != 0 ) ];

	private async Task<bool> EnsureNotLockedAsync( string attemptedOperation )
	{
		if( !workflow.OperationLock.IsLocked || workflow.OperationLock.IsHeldByCurrentFlow )
			return true;
		await dialogs.ShowMessageAsync(
			workflow.OperationLock.FormatBusyMessage( attemptedOperation ),
			"Operation In Progress",
			MessageBoxButtons.OK,
			MessageBoxIcon.Information );
		return false;
	}

	private void RefreshOrMarkStale( FileManagerRefresh scope )
	{
		if( !isDisposed() )
			refresh( scope );
		else
			state.MarkStale( scope );
	}

	private async Task<(string Message, string Caption, MessageBoxIcon Icon)?> ExecuteTrackedWorkAsync( Func<Task> work )
	{
		reporter.ShowWindow();
		try
		{
			await work();
			return null;
		}
		catch( PdmOperationInProgressException ex )
		{
			HackLogger.Info( "Operation", ex.Message );
			reporter.Log( StatusMessage.INFO, ex.Message );
			return (ex.Message, "Operation In Progress", MessageBoxIcon.Information);
		}
		catch( OperationCanceledException )
		{
			HackLogger.Info( "Operation", "Cancelled." );
			reporter.Log( StatusMessage.INFO, "Operation: cancelled." );
			return null;
		}
		catch( ObjectDisposedException ) when( isDisposed() )
		{
			return null;
		}
		catch( Exception ex )
		{
			HackLogger.Error( "Operation", $"Operation failed: {ex.Message}", ex );
			reporter.Log( StatusMessage.ERROR, $"Operation failed: {ex.Message}" );
			return ($"Operation failed: {ex.Message}", "Error", MessageBoxIcon.Error);
		}
	}

	private async Task ShowDialogSafelyAsync( string message, string? caption = null, MessageBoxIcon icon = MessageBoxIcon.Information )
	{
		try
		{
			await dialogs.ShowMessageAsync( message, caption, MessageBoxButtons.OK, icon );
		}
		catch( Exception ex )
		{
			HackLogger.Warn( "Dialogs", $"Could not show message '{message}': {ex.Message}", ex );
		}
	}

	private async Task<(bool Ran, bool Cancelled, bool HasErrors, (string Message, string Caption, MessageBoxIcon Icon)? ErrorDialog)> RunScopedSerializedAsync(
		string operationName,
		Func<CancellationToken, Task> work )
	{
		if( isDisposed() )
			return (false, false, false, null);
		bool cancelled = false;
		bool hasErrors = false;
		(string Message, string Caption, MessageBoxIcon Icon)? errorDialog = null;
		bool ran = await runSerializedOperationAsync( operationName, async () =>
		{
			StatusWindowReporter.OperationScope? scope = ( reporter as StatusWindowReporter )?.BeginTrackingScope();
			try
			{
				errorDialog = await ExecuteTrackedWorkAsync( () => work( CancellationToken.None ) );
				cancelled = scope?.WasCancelled ?? false;
				hasErrors = scope?.HasErrors ?? false;
			}
			finally
			{
				scope?.Dispose();
			}
		} );
		return (ran, cancelled, hasErrors, errorDialog);
	}

	private async Task<bool> RunTrackedSerializedAsync( string operationName, Func<CancellationToken, Task> work, string? successMessage = null )
	{
		(bool ran, bool cancelled, bool hasErrors, (string Message, string Caption, MessageBoxIcon Icon)? errorDialog) = await RunScopedSerializedAsync( operationName, work );
		if( !ran )
			return false;
		if( errorDialog is { } err )
		{
			await ShowDialogSafelyAsync( err.Message, err.Caption, err.Icon );
			return false;
		}
		if( FileManagerActionPolicy.BuildOperationOutcomeMessage( cancelled, hasErrors, successMessage ?? string.Empty ) is { Length: > 0 } outcomeMessage )
			await ShowDialogSafelyAsync( outcomeMessage, "Status", MessageBoxIcon.Information );
		return !cancelled && !hasErrors;
	}

	private Task GuardUnlockedAsync( string actionName, string lockName, Func<Task> body )
		=> guardAsync( actionName, async () =>
		{
			if( await EnsureNotLockedAsync( lockName ) )
				await body();
		} );

	private Task RunSuspendedAsync(
		string operationName,
		FileManagerRefresh refreshScope,
		Func<CancellationToken, Task> work,
		string? successMessage = null )
		=> RunTrackedSerializedAsync( operationName, async token =>
		{
			using( localFiles.Suspend() )
				await work( token );
			RefreshOrMarkStale( refreshScope );
		}, successMessage );

	private Task CommitCoreAsync( Func<CancellationToken, Task<HashSet<HackFile>>> collectFiles, FileManagerRefresh refreshScope )
		=> RunTrackedSerializedAsync( "Commit", async token =>
		{
			bool committed = false;
			using( localFiles.Suspend() )
			{
				if( await collectFiles( token ) is { Count: > 0 } commitFiles )
				{
					await workflow.CommitAsync( commitFiles, token );
					committed = true;
				}
			}
			if( committed )
				RefreshOrMarkStale( refreshScope );
		} );

	private async Task<(bool Proceed, bool IncludeDependencies, bool RevertLocalChanges)> ConfirmCheckoutOptionsAsync(
		IReadOnlyList<int> ids,
		bool checkout,
		CancellationToken token )
	{
		async Task<bool?> AskYesNoCancelAsync( PromptSpec? prompt, MessageBoxIcon icon )
		{
			if( prompt is null )
				return false;
			DialogResult answer = await dialogs.ShowMessageAsync( prompt.Message, prompt.Caption, MessageBoxButtons.YesNoCancel, icon );
			return answer is DialogResult.Cancel or DialogResult.None ? null : answer is DialogResult.Yes or DialogResult.OK;
		}

		CheckoutPlan plan = await workflow.PlanCheckoutAsync( ids, checkout, includeDependencies: true, token );
		if( await AskYesNoCancelAsync( FileManagerActionPolicy.BuildDependencyPrompt( plan, checkout ), MessageBoxIcon.Question ) is not bool includeDeps )
			return (false, false, false);

		bool revertLocal = false;
		if( !checkout )
		{
			if( !includeDeps && plan.DependencyEntryIds.Count > 0 )
				plan = await workflow.PlanCheckoutAsync( ids, checkout: false, includeDependencies: false, token );

			if( await AskYesNoCancelAsync( FileManagerActionPolicy.BuildUncheckoutRevertPrompt( plan ), MessageBoxIcon.Warning ) is not bool revertChoice )
				return (false, false, false);
			revertLocal = revertChoice;
		}

		return (true, includeDeps, revertLocal);
	}

	private async Task<(DirectoryRef Dir, IReadOnlyList<int> EntryIds)?> TryGetRemoteDirectoryEntryIdsAsync(
		DirectoryRef? directory,
		string operationName )
	{
		if( !await EnsureNotLockedAsync( operationName ) )
			return null;
		if( directory is not { DirectoryId: > 0 } dir )
		{
			await dialogs.ShowMessageAsync( "Current directory doesn't exist remotely." );
			return null;
		}
		IReadOnlyList<int> entryIds = await workflow.GetDirectoryEntryIdsAsync( dir.DirectoryId, withSubdirectories: true, withDeleted: false, pageCancellation.Token );
		if( entryIds.Count == 0 )
		{
			await dialogs.ShowMessageAsync( $"No remote entries found in '{dir.Name}'." );
			return null;
		}
		return (dir, entryIds);
	}

	private async Task ExecuteCheckoutAsync( IReadOnlyList<int> ids, bool checkout, FileManagerRefresh refreshScope )
	{
		(bool proceed, bool includeDeps, bool revertLocal) = await ConfirmCheckoutOptionsAsync( ids, checkout, pageCancellation.Token );
		if( !proceed )
			return;
		await RunSuspendedAsync(
			checkout ? "Checkout" : "Undo Checkout",
			refreshScope,
			token => checkout
				? workflow.CheckoutLatestAsync( ids, includeDeps, token )
				: workflow.UnCheckoutAsync( ids, includeDeps, revertLocal, token ) );
	}

	public Task RunOnDirectoryAsync(
		DirectoryRef? directory,
		string what,
		bool withSubdirectories,
		Func<IReadOnlyList<int>, CancellationToken, Task> operation )
	{
		if( directory is not { DirectoryId: > 0 } dir )
			return dialogs.ShowMessageAsync( "Current directory doesn't exist remotely." );

		return RunTrackedSerializedAsync( "Get Latest", async token =>
		{
			reporter.Log( StatusMessage.PROCESSING, $"{what} all entries within directory ({dir.Name}, id: {dir.DirectoryId})" );
			using( localFiles.Suspend() )
			{
				IReadOnlyList<int> entryIds = await workflow.GetDirectoryEntryIdsAsync(
					dir.DirectoryId,
					withSubdirectories,
					FileManagerActionPolicy.GetLatestDirectoryWithDeleted(),
					token );
				if( entryIds.Count == 0 )
				{
					reporter.Log( StatusMessage.INFO, $"No remote entries found in directory ({dir.Name}, id: {dir.DirectoryId})." );
					return;
				}
				await operation( entryIds, token );
			}
			RefreshOrMarkStale( FileManagerRefresh.All );
		} );
	}

	public Task CheckoutDirectoryAsync( DirectoryRef? directory ) => guardAsync( "Checkout directory", async () =>
	{
		if( await TryGetRemoteDirectoryEntryIdsAsync( directory, "Checkout" ) is { } target )
			await ExecuteCheckoutAsync( target.EntryIds, checkout: true, FileManagerRefresh.All );
	} );

	public Task UndoCheckoutDirectoryAsync( DirectoryRef? directory ) => guardAsync( "Undo checkout directory", async () =>
	{
		if( await TryGetRemoteDirectoryEntryIdsAsync( directory, "Undo Checkout" ) is { } target )
			await ExecuteCheckoutAsync( target.EntryIds, checkout: false, FileManagerRefresh.All );
	} );

	public Task LogicalDeleteDirectoryAsync( DirectoryRef? directory ) => guardAsync( "Logical delete directory", async () =>
	{
		if( await TryGetRemoteDirectoryEntryIdsAsync( directory, "Logical Delete" ) is not { } target )
			return;
		PromptSpec prompt = FileManagerActionPolicy.BuildLogicalDeleteDirectoryPrompt( target.Dir.Name, target.EntryIds.Count );
		if( await dialogs.ConfirmAsync( prompt.Message, prompt.Caption, MessageBoxIcon.Warning ) )
			await RunSuspendedAsync( "Logical Delete", FileManagerRefresh.All, token => workflow.LogicalDeleteAsync( target.EntryIds, token ), "Completed!" );
	} );

	public Task RestoreDirectoryAsync( DirectoryRef? directory, bool withSubdirectories )
		=> directory is not { DirectoryId: > 0 } dir
			? dialogs.ShowMessageAsync( "Current directory doesn't exist remotely." )
			: RunSuspendedAsync( "Restore", FileManagerRefresh.All, token => workflow.RestoreDeletedInDirectoryAsync( dir.DirectoryId, withSubdirectories, token ), "Completed!" );

	public Task CommitDirectoryAsync( DirectoryRef? directory, string? localDirectory )
		=> directory is null || directory.IsRemoteOnly || string.IsNullOrWhiteSpace( localDirectory )
			? Task.CompletedTask
			: CommitCoreAsync( token => workflow.CollectFolderCommitFilesAsync( localDirectory, token ), FileManagerRefresh.All );

	public Task OpenDirectoryAsync( string? localDirectory )
		=> string.IsNullOrWhiteSpace( localDirectory )
			? Task.CompletedTask
			: GuardUnlockedAsync( "Open folder", "Open Directory", () => Task.Run( () => files.OpenFolder( localDirectory ) ) );

	public Task LocalDeleteDirectoryAsync( DirectoryRef? directory, string? localDirectory ) => GuardUnlockedAsync( "Delete local folder", "Delete Local Directory", async () =>
	{
		if( directory is null || directory.IsRemoteOnly || string.IsNullOrWhiteSpace( localDirectory )
			|| !PwaPaths.IsInsideDirectory( localDirectory, PwaPaths.Vault, allowRoot: true ) )
			return;
		if( await Task.Run( () => files.CountFiles( localDirectory ) ) is not int count )
			return;
		if( !await dialogs.ConfirmAsync( $"Are you sure you want to delete this directory and ({count}) files inside?", "Delete Directory", MessageBoxIcon.Warning ) )
			return;

		bool deleteFailed = false;
		await runSerializedOperationAsync( "Delete Local Directory", async () =>
		{
			using( localFiles.Suspend() )
				await Task.Run( () => files.DeleteDirectory( localDirectory ) );

			// S3-13: verify directory was actually removed before marking it deleted
			if( await Task.Run( () => Directory.Exists( localDirectory ) ) )
			{
				reporter.Log( StatusMessage.ERROR, $"Could not delete local folder '{localDirectory}'. Some files may be locked or lack permissions." );
				deleteFailed = true;
				RefreshOrMarkStale( FileManagerRefresh.All );
				return;
			}
			if( !isDisposed() )
				await applyLocalChangesAsync( new LocalFileChange[] { new( localDirectory, LocalChangeKind.Deleted, IsDirectory: true ) } );
			else
				state.MarkStale( FileManagerRefresh.All );
		} );
		if( deleteFailed )
		{
			await dialogs.ShowMessageAsync(
				$"Could not completely delete '{localDirectory}'. One or more files may be open or read-only.",
				"Delete Failed",
				MessageBoxButtons.OK,
				MessageBoxIcon.Error );
		}
	} );

	public Task GetLatestSelectedAsync( IReadOnlyList<EntryRow> selected )
	{
		int[] ids = RemoteIds( selected );
		return ids.Length == 0
			? Task.CompletedTask
			: RunSuspendedAsync( "Get Latest", FileManagerRefresh.All, token => workflow.GetLatestAsync( ids, token ) );
	}

	public Task CheckoutSelectedAsync( IReadOnlyList<EntryRow> selected ) => GuardUnlockedAsync( "Checkout selected", "Checkout", async () =>
	{
		int[] ids = RemoteIds( selected.Where( static e => e.Checkout is null ) );
		if( ids.Length > 0 )
			await ExecuteCheckoutAsync( ids, checkout: true, FileManagerActionPolicy.RefreshScopeForSelectionAction() );
	} );

	public Task UndoCheckoutSelectedAsync( IReadOnlyList<EntryRow> selected ) => GuardUnlockedAsync( "Undo checkout selected", "Undo Checkout", async () =>
	{
		int[] ids = RemoteIds( selected.Where( static e => e.Checkout is not null ) );
		if( ids.Length > 0 )
			await ExecuteCheckoutAsync( ids, checkout: false, FileManagerActionPolicy.RefreshScopeForSelectionAction() );
	} );

	public Task LogicalDeleteSelectedAsync( IReadOnlyList<EntryRow> selected ) => GuardUnlockedAsync( "Logical delete selected", "Logical Delete", async () =>
	{
		int[] ids = RemoteIds( selected );
		if( ids.Length == 0 )
			return;
		PromptSpec prompt = FileManagerActionPolicy.BuildLogicalDeleteSelectedPrompt( ids.Length );
		if( await dialogs.ConfirmAsync( prompt.Message, prompt.Caption, MessageBoxIcon.Warning ) )
			await RunSuspendedAsync( "Logical Delete", FileManagerRefresh.All, token => workflow.LogicalDeleteAsync( ids, token ), "Completed!" );
	} );

	public Task CommitSelectedAsync( IReadOnlyList<EntryRow> selected )
		=> CommitCoreAsync( token => workflow.CollectCommitFilesAsync( selected, token ), FileManagerActionPolicy.RefreshScopeForSelectionAction() );

	public Task ResumeSavedDownloadAsync() => RunTrackedSerializedAsync( "Resume Download", async token =>
	{
		await workflow.ResumeDownloadAsync( token );
		if( !isDisposed() )
			refreshResumableDownload();
		RefreshOrMarkStale( FileManagerRefresh.All );
	} );

	public Task ClearSavedDownloadAsync() => GuardUnlockedAsync( "Clear saved download", "Clear Saved Download", async () =>
	{
		await Task.Run( workflow.ClearResumableDownload );
		if( !isDisposed() )
			refreshResumableDownload();
	} );

	public Task ShowSelectedInGraphAsync( IReadOnlyList<EntryRow> selected ) => guardAsync( "Show in Dependency Graph", async () =>
	{
		int[] ids = RemoteIds( selected );
		if( ids.Length == 0 )
		{
			await dialogs.ShowMessageAsync( "Only files on the server have a dependency graph. Commit the selected files first." );
			return;
		}
		state.PendingGraphRoots = ids;
		requestGraph();
	} );

	public Task OpenSelectedFoldersAsync( IReadOnlyList<EntryRow> selected )
		=> GuardUnlockedAsync( "Open containing folder", "Open Containing Folder", () => Task.Run( () => files.OpenContainingFolders( selected ) ) );

	public Task OpenSelectedAsync( IReadOnlyList<EntryRow> selected, EntryOpenMode mode )
		=> GuardUnlockedAsync( "Open", mode == EntryOpenMode.LatestRemote ? "Preview Latest Remote" : "Open", async () =>
		{
			IReadOnlyList<string> errors = await Task.Run( () => files.OpenEntriesAsync( selected, mode, pageCancellation.Token ), pageCancellation.Token );
			if( errors.Count > 0 )
				await dialogs.ShowMessageAsync( string.Join( Environment.NewLine, errors ) );
		} );

	public Task LocalDeleteSelectedAsync( string? localDirectory, IReadOnlyList<EntryRow> selected ) => GuardUnlockedAsync( "Delete local files", "Delete Local Files", async () =>
	{
		if( string.IsNullOrWhiteSpace( localDirectory ) )
			return;
		List<FileInfo> foundFiles = await Task.Run( () => files.FindLocalFiles( localDirectory, selected ) );
		if( foundFiles.Count == 0 )
			return;
		string message = foundFiles.Count > 10
			? $"Are you sure you want to delete ({foundFiles.Count}) files?"
			: $"Are you sure you want to delete these files?\n{string.Join( Environment.NewLine, foundFiles.Select( static f => f.FullName ) )}";
		if( !await dialogs.ConfirmAsync( message, "Delete Files", MessageBoxIcon.Warning ) )
			return;

		IReadOnlyList<string> remaining = [];
		await runSerializedOperationAsync( "Delete Local Files", async () =>
		{
			string[] targetPaths = [ .. foundFiles.Select( static f => f.FullName ) ];
			using( localFiles.Suspend() )
				await Task.Run( () => files.DeleteFiles( foundFiles ) );

			// S3-13: surface IO/permission failures when files remain on disk
			remaining = await Task.Run( () => FileManagerActionPolicy.FindRemainingFiles( targetPaths ) );
			if( remaining.Count > 0 )
			{
				string preview = string.Join( Environment.NewLine, remaining.Take( 6 ) );
				reporter.Log( StatusMessage.ERROR, $"Failed to delete {remaining.Count} local file(s): {preview}" );
			}
			RefreshOrMarkStale( FileManagerRefresh.Entries );
		} );
		if( remaining.Count > 0 )
		{
			string preview = string.Join( Environment.NewLine, remaining.Take( 6 ) );
			string suffix = remaining.Count > 6 ? $"{Environment.NewLine}…and {remaining.Count - 6} more" : string.Empty;
			await dialogs.ShowMessageAsync(
				$"Could not delete {remaining.Count} file(s):\n{preview}{suffix}",
				"Delete Failed",
				MessageBoxButtons.OK,
				MessageBoxIcon.Error );
		}
	} );

	public Task PermanentDeleteSelectedAsync( IReadOnlyList<EntryRow> selected ) => GuardUnlockedAsync( "Permanent delete", "Permanent Delete", async () =>
	{
		if( !await workflow.IsCurrentUserPdmAdminAsync( pageCancellation.Token ) )
		{
			await dialogs.ShowMessageAsync( "Permanent delete requires PDM Administrator permissions.", "Permission Denied", MessageBoxButtons.OK, MessageBoxIcon.Warning );
			return;
		}
		IReadOnlyList<int> ids = RemoteIds( selected );
		if( ids.Count == 0 )
		{
			await dialogs.ShowMessageAsync( "No entries to delete." );
			return;
		}
		if( !await dialogs.ConfirmAsync(
			$"Permanently delete {ids.Count} entries from the database?\nThis will permanently delete all versions, properties, and relationships.",
			"Permanent Delete", MessageBoxIcon.Warning ) )
			return;

		bool deleted = false;
		(bool ran, bool cancelled, bool _, (string Message, string Caption, MessageBoxIcon Icon)? errorDialog) = await RunScopedSerializedAsync(
			"Permanent Delete",
			async _ =>
			{
				deleted = await workflow.PermanentDeleteAsync( ids, CancellationToken.None );
				if( deleted )
					RefreshOrMarkStale( FileManagerRefresh.All );
			} );
		if( !ran )
			return;
		if( errorDialog is { } err )
		{
			await ShowDialogSafelyAsync( err.Message, err.Caption, err.Icon );
			return;
		}

		if( FileManagerActionPolicy.BuildPermanentDeleteErrorMessage( cancelled, deleted ) is { } errMsg )
		{
			await ShowDialogSafelyAsync( errMsg, "Error", MessageBoxIcon.Error );
			return;
		}
		if( deleted )
			await ShowDialogSafelyAsync( "Completed!", null, MessageBoxIcon.Information );
	} );

	public Task WithHistoryVersionAsync( HistoryRow? selectedHistory, Func<HpVersion, Task> act ) => GuardUnlockedAsync( "Version history", "Version History Action", async () =>
	{
		int versionId = selectedHistory?.Version ?? 0;
		if( versionId <= 0 )
			return;
		if( await Task.Run( () => files.GetVersionAsync( versionId ), pageCancellation.Token ) is { } version )
			await act( version );
	} );

	public async Task DownloadHistoryAsync( HpVersion version )
	{
		bool hasConflict = await files.HasConflictingLocalCopyAsync( version, pageCancellation.Token );
		if( !hasConflict )
		{
			await RunHistoryOperationAsync( "Download Version", () => Task.Run( () => files.DownloadVersionAsync( version, toTemp: false ) ), refreshEntries: true );
			return;
		}
		DialogResult answer = await dialogs.ShowMessageAsync(
			"File exists as a different version.\nRetry:\tDownload to Temporary Folder\nIgnore:\tOverwrite current version\nAbort:\tCancel",
			"File Version Conflict", MessageBoxButtons.AbortRetryIgnore, MessageBoxIcon.Warning );
		if( answer is DialogResult.Retry or DialogResult.Ignore )
		{
			bool toTemp = answer is DialogResult.Retry;
			await RunHistoryOperationAsync( "Download Version", () => Task.Run( () => files.DownloadVersionAsync( version, toTemp ) ), refreshEntries: !toTemp );
		}
	}

	public Task DownloadHistoryToTempAsync( HpVersion version )
		=> RunHistoryOperationAsync( "Download Version", () => Task.Run( () => files.DownloadVersionAsync( version, toTemp: true ) ), refreshEntries: false );

	public async Task DownloadHistoryOverwriteAsync( HpVersion version )
	{
		// S3-06: check conflict + confirm + suspend watcher + report status
		if( !await ConfirmOverwriteIfConflictingAsync( version, string.Empty ) )
			return;
		await RunHistoryOperationAsync( "Download Version", () => Task.Run( () => files.DownloadVersionAsync( version, toTemp: false ) ), refreshEntries: true );
	}

	public Task OpenHistoryFromTempAsync( HpVersion version )
		=> OpenHistoryAsync( version, toTemp: true );

	public async Task OpenHistoryOverwriteAsync( HpVersion version )
	{
		// S3-06: check conflict + confirm + suspend watcher + report status
		if( !await ConfirmOverwriteIfConflictingAsync( version, " and open" ) )
			return;
		await OpenHistoryAsync( version, toTemp: false );
	}

	private async Task<bool> ConfirmOverwriteIfConflictingAsync( HpVersion version, string verbSuffix )
		=> !await files.HasConflictingLocalCopyAsync( version, pageCancellation.Token )
			|| await dialogs.ConfirmAsync(
				$"A different local copy of '{version.name}' exists. Overwrite it with version {version.id}{verbSuffix}?",
				"Overwrite Local File",
				MessageBoxIcon.Warning );

	private Task OpenHistoryAsync( HpVersion version, bool toTemp )
		=> RunHistoryOperationAsync( "Open Version", async () =>
		{
			string folder = await Task.Run( () => files.DownloadVersionAsync( version, toTemp ) );
			string filePath = Path.Combine( folder, version.name ?? string.Empty );
			await Task.Run( () => files.OpenFile( filePath ) );
		}, refreshEntries: !toTemp );

	public async Task MoveHistoryAsync( HpVersion version, bool toTemp )
	{
		(VersionMovePlan plan, bool fromExists, bool toExists) = await Task.Run( () =>
		{
			VersionMovePlan movePlan = files.PlanMove( version, toTemp );
			return (movePlan, movePlan.From.Exists, movePlan.To.Exists);
		}, pageCancellation.Token );

		string target = toTemp ? "temporary" : "current";
		string prefix = fromExists ? string.Empty : $"File doesn't exist in {plan.From.DirectoryName}.\n";
		string verb = fromExists ? "move" : "download";
		string message = toExists
			? $"{prefix}Would you like to {verb} this version to {target} and overwrite that version?"
			: $"{prefix}Would you like to {verb} this version to {target}?";
		string caption = ( fromExists ? "Move" : "Download" ) + ( toExists ? " & Overwrite" : string.Empty );

		if( !await dialogs.ConfirmAsync( message, caption, toExists ? MessageBoxIcon.Warning : MessageBoxIcon.Question ) )
			return;
		await RunHistoryOperationAsync( "Move Version", () => Task.Run( () => files.ExecuteMoveAsync( version, plan ) ), refreshEntries: true );
	}

	private Task RunHistoryOperationAsync( string operationName, Func<Task> work, bool refreshEntries )
		=> RunTrackedSerializedAsync( operationName, async _ =>
		{
			using( localFiles.Suspend() )
				await work();
			if( refreshEntries )
				RefreshOrMarkStale( FileManagerRefresh.Entries );
		} );

	public Task DownloadHistoryWithDependenciesAsync( HistoryRow? selectedHistory ) => GuardUnlockedAsync( "Download version with dependencies", "Download Version", async () =>
	{
		if( selectedHistory is not { Version: not 0 } row || await workflow.PlanVersionDownloadAsync( row.Version, pageCancellation.Token ) is not { } plan )
			return;

		HpVersion v = plan.Version;
		string intro = plan.IsLatest
			? "You are trying to download the latest version and dependencies. Continue?"
			: "You are trying to download a previous version and dependencies. Continue?";
		StringBuilder details = new StringBuilder()
			.AppendLine( "version:" )
			.AppendLine( $"\tName = {v.name}" )
			.AppendLine( $"\tID = {v.id}" )
			.AppendLine( $"\tSize = {v.file_size}" )
			.AppendLine( $"\tChecksum = {v.checksum}" )
			.AppendLine( $"\tMod Date = {v.file_modify_stamp}" )
			.Append( $"\tWin DL Path = {v.WinPathway}" );

		string ids = string.Join( ", ", plan.VersionIds );
		if( await dialogs.ShowMessageAsync( $"{intro}\nVersion IDs: {ids}\n{details}", "Version Download", MessageBoxButtons.YesNoCancel ) != DialogResult.Yes )
			return;

		IReadOnlyList<int> failed = [];
		await RunSuspendedAsync( "Download Version", FileManagerRefresh.All, async token => failed = await workflow.DownloadVersionsAsync( plan.VersionIds, token ) );
		if( failed.Count > 0 )
			await dialogs.ShowMessageAsync( $"Failed to download version IDs: {string.Join( ", ", failed )}" );
	} );
}
