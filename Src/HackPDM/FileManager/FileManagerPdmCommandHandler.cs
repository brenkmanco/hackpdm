using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Common;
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
	Func<Func<Task>, string?, Task> runOperationAsync,
	Func<Func<Task>, Task<bool>> runSerializedOperationAsync,
	Action<FileManagerRefresh> refresh,
	Func<IReadOnlyList<LocalFileChange>, Task> applyLocalChangesAsync,
	Action refreshResumableDownload,
	Action requestGraph )
{
	private static int[] RemoteIds( IEnumerable<EntryRow> rows )
		=> [ .. rows.Select( static r => r.Id ).OfType<int>().Where( static id => id != 0 ) ];

	private async Task<bool> RunTrackedSerializedAsync( Func<CancellationToken, Task> work, string? successMessage = null )
	{
		if( isDisposed() )
			return false;
		bool outcomeOk = false;
		await runSerializedOperationAsync( async () =>
		{
			CancellationToken token = pageCancellation.Token;
			StatusWindowReporter.OperationScope? scope = ( reporter as StatusWindowReporter )?.BeginTrackingScope();
			try
			{
				await runOperationAsync( () => work( token ), null );
				bool cancelled = scope?.WasCancelled ?? false;
				bool hasErrors = scope?.HasErrors ?? false;
				outcomeOk = !cancelled && !hasErrors;
				string? msg = FileManagerActionPolicy.BuildOperationOutcomeMessage( cancelled, hasErrors, successMessage ?? string.Empty );
				if( !string.IsNullOrEmpty( msg ) )
					await dialogs.ShowMessageAsync( msg, "Status", MessageBoxButtons.OK, MessageBoxIcon.Information );
			}
			finally
			{
				scope?.Dispose();
			}
		} );
		return outcomeOk;
	}

	private async Task<(bool Proceed, bool IncludeDependencies, bool RevertLocalChanges)> ConfirmCheckoutOptionsAsync(
		IReadOnlyList<int> ids,
		bool checkout,
		CancellationToken token )
	{
		CheckoutPlan plan = await workflow.PlanCheckoutAsync( ids, checkout, includeDependencies: true, token );
		bool includeDeps = false;
		if( FileManagerActionPolicy.BuildDependencyPrompt( plan, checkout ) is { } depPrompt )
		{
			DialogResult depAnswer = await dialogs.ShowMessageAsync(
				depPrompt.Message,
				depPrompt.Caption,
				MessageBoxButtons.YesNoCancel,
				MessageBoxIcon.Question );
			if( depAnswer is DialogResult.Cancel or DialogResult.None )
				return (false, false, false);
			includeDeps = depAnswer is DialogResult.Yes or DialogResult.OK;
		}

		bool revertLocal = false;
		if( !checkout )
		{
			if( !includeDeps && plan.DependencyEntryIds.Count > 0 )
				plan = await workflow.PlanCheckoutAsync( ids, checkout: false, includeDependencies: false, token );

			if( FileManagerActionPolicy.BuildUncheckoutRevertPrompt( plan ) is { } revertPrompt )
			{
				DialogResult revertAnswer = await dialogs.ShowMessageAsync(
					revertPrompt.Message,
					revertPrompt.Caption,
					MessageBoxButtons.YesNoCancel,
					MessageBoxIcon.Warning );
				if( revertAnswer is DialogResult.Cancel or DialogResult.None )
					return (false, false, false);
				revertLocal = revertAnswer is DialogResult.Yes or DialogResult.OK;
			}
		}

		return (true, includeDeps, revertLocal);
	}

	public Task RunOnDirectoryAsync(
		DirectoryRef? directory,
		string what,
		bool withSubdirectories,
		Func<IReadOnlyList<int>, CancellationToken, Task> operation,
		string? completedMessage = null )
	{
		if( directory is not { DirectoryId: > 0 } dir )
			return dialogs.ShowMessageAsync( "Current directory doesn't exist remotely." );

		return RunTrackedSerializedAsync( async token =>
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
			if( !isDisposed() )
				refresh( FileManagerRefresh.All );
		}, completedMessage );
	}

	public Task CheckoutDirectoryAsync( DirectoryRef? directory ) => guardAsync( "Checkout directory", async () =>
	{
		if( directory is not { DirectoryId: > 0 } dir )
		{
			await dialogs.ShowMessageAsync( "Current directory doesn't exist remotely." );
			return;
		}
		IReadOnlyList<int> entryIds = await workflow.GetDirectoryEntryIdsAsync( dir.DirectoryId, withSubdirectories: true, withDeleted: false, pageCancellation.Token );
		if( entryIds.Count == 0 )
		{
			await dialogs.ShowMessageAsync( $"No remote entries found in '{dir.Name}'." );
			return;
		}
		var (proceed, includeDeps, _) = await ConfirmCheckoutOptionsAsync( entryIds, checkout: true, pageCancellation.Token );
		if( !proceed )
			return;
		await RunTrackedSerializedAsync( async token =>
		{
			using( localFiles.Suspend() )
				await workflow.CheckoutLatestAsync( entryIds, includeDeps, token );
			if( !isDisposed() )
				refresh( FileManagerRefresh.All );
		} );
	} );

	public Task UndoCheckoutDirectoryAsync( DirectoryRef? directory ) => guardAsync( "Undo checkout directory", async () =>
	{
		if( directory is not { DirectoryId: > 0 } dir )
		{
			await dialogs.ShowMessageAsync( "Current directory doesn't exist remotely." );
			return;
		}
		IReadOnlyList<int> entryIds = await workflow.GetDirectoryEntryIdsAsync( dir.DirectoryId, withSubdirectories: true, withDeleted: false, pageCancellation.Token );
		if( entryIds.Count == 0 )
		{
			await dialogs.ShowMessageAsync( $"No remote entries found in '{dir.Name}'." );
			return;
		}
		var (proceed, includeDeps, revertLocal) = await ConfirmCheckoutOptionsAsync( entryIds, checkout: false, pageCancellation.Token );
		if( !proceed )
			return;
		await RunTrackedSerializedAsync( async token =>
		{
			using( localFiles.Suspend() )
				await workflow.UnCheckoutAsync( entryIds, includeDeps, revertLocal, token );
			if( !isDisposed() )
				refresh( FileManagerRefresh.All );
		} );
	} );

	public Task LogicalDeleteDirectoryAsync( DirectoryRef? directory ) => guardAsync( "Logical delete directory", async () =>
	{
		if( directory is not { DirectoryId: > 0 } dir )
		{
			await dialogs.ShowMessageAsync( "Current directory doesn't exist remotely." );
			return;
		}
		IReadOnlyList<int> entryIds = await workflow.GetDirectoryEntryIdsAsync( dir.DirectoryId, withSubdirectories: true, withDeleted: false, pageCancellation.Token );
		if( entryIds.Count == 0 )
		{
			await dialogs.ShowMessageAsync( $"No remote entries found in '{dir.Name}'." );
			return;
		}
		PromptSpec prompt = FileManagerActionPolicy.BuildLogicalDeleteDirectoryPrompt( dir.Name, entryIds.Count );
		if( !await dialogs.ConfirmAsync( prompt.Message, prompt.Caption, MessageBoxIcon.Warning ) )
			return;

		await RunTrackedSerializedAsync( async token =>
		{
			using( localFiles.Suspend() )
				await workflow.LogicalDeleteAsync( entryIds, token );
			if( !isDisposed() )
				refresh( FileManagerRefresh.All );
		}, "Completed!" );
	} );

	public Task RestoreDirectoryAsync( DirectoryRef? directory, bool withSubdirectories )
	{
		if( directory is not { DirectoryId: > 0 } dir )
			return dialogs.ShowMessageAsync( "Current directory doesn't exist remotely." );
		return RunTrackedSerializedAsync( async token =>
		{
			using( localFiles.Suspend() )
				await workflow.RestoreDeletedInDirectoryAsync( dir.DirectoryId, withSubdirectories, token );
			if( !isDisposed() )
				refresh( FileManagerRefresh.All );
		}, "Completed!" );
	}

	public Task CommitDirectoryAsync( DirectoryRef? directory, string? localDirectory )
	{
		if( directory is null || directory.IsRemoteOnly || string.IsNullOrWhiteSpace( localDirectory ) )
			return Task.CompletedTask;
		return RunTrackedSerializedAsync( async token =>
		{
			bool committed = false;
			using( localFiles.Suspend() )
			{
				if( await workflow.CollectFolderCommitFilesAsync( localDirectory, token ) is { Count: > 0 } commitFiles )
				{
					await workflow.CommitAsync( commitFiles, token );
					committed = true;
				}
			}
			if( committed && !isDisposed() )
				refresh( FileManagerRefresh.All );
		} );
	}

	public Task OpenDirectoryAsync( string? localDirectory )
		=> string.IsNullOrWhiteSpace( localDirectory )
			? Task.CompletedTask
			: guardAsync( "Open folder", () => Task.Run( () => files.OpenFolder( localDirectory ) ) );

	public Task LocalDeleteDirectoryAsync( DirectoryRef? directory, string? localDirectory ) => guardAsync( "Delete local folder", async () =>
	{
		if( directory is null || directory.IsRemoteOnly || string.IsNullOrWhiteSpace( localDirectory )
			|| !PwaPaths.IsInsideDirectory( localDirectory, PwaPaths.Vault, allowRoot: true ) )
			return;
		if( await Task.Run( () => files.CountFiles( localDirectory ) ) is not int count )
			return;
		if( !await dialogs.ConfirmAsync( $"Are you sure you want to delete this directory and ({count}) files inside?", "Delete Directory", MessageBoxIcon.Warning ) )
			return;

		using( localFiles.Suspend() )
			await Task.Run( () => files.DeleteDirectory( localDirectory ) );

		// S3-13: verify directory was actually removed before marking it deleted
		if( await Task.Run( () => Directory.Exists( localDirectory ) ) )
		{
			reporter.Log( StatusMessage.ERROR, $"Could not delete local folder '{localDirectory}'. Some files may be locked or lack permissions." );
			await dialogs.ShowMessageAsync(
				$"Could not completely delete '{localDirectory}'. One or more files may be open or read-only.",
				"Delete Failed",
				MessageBoxButtons.OK,
				MessageBoxIcon.Error );
			refresh( FileManagerRefresh.All );
			return;
		}
		await applyLocalChangesAsync( new LocalFileChange[] { new( localDirectory, LocalChangeKind.Deleted, IsDirectory: true ) } );
	} );

	public Task GetLatestSelectedAsync( IReadOnlyList<EntryRow> selected )
	{
		int[] ids = RemoteIds( selected );
		if( ids.Length == 0 )
			return Task.CompletedTask;
		return RunTrackedSerializedAsync( async token =>
		{
			using( localFiles.Suspend() )
				await workflow.GetLatestAsync( ids, token );
			if( !isDisposed() )
				refresh( FileManagerRefresh.All );
		} );
	}

	public Task CheckoutSelectedAsync( IReadOnlyList<EntryRow> selected ) => guardAsync( "Checkout selected", async () =>
	{
		int[] ids = RemoteIds( selected.Where( static e => e.Checkout is null ) );
		if( ids.Length == 0 )
			return;
		var (proceed, includeDeps, _) = await ConfirmCheckoutOptionsAsync( ids, checkout: true, pageCancellation.Token );
		if( !proceed )
			return;
		await RunTrackedSerializedAsync( async token =>
		{
			using( localFiles.Suspend() )
				await workflow.CheckoutLatestAsync( ids, includeDeps, token );
			if( !isDisposed() )
				refresh( FileManagerActionPolicy.RefreshScopeForSelectionAction() );
		} );
	} );

	public Task UndoCheckoutSelectedAsync( IReadOnlyList<EntryRow> selected ) => guardAsync( "Undo checkout selected", async () =>
	{
		int[] ids = RemoteIds( selected.Where( static e => e.Checkout is not null ) );
		if( ids.Length == 0 )
			return;
		var (proceed, includeDeps, revertLocal) = await ConfirmCheckoutOptionsAsync( ids, checkout: false, pageCancellation.Token );
		if( !proceed )
			return;
		await RunTrackedSerializedAsync( async token =>
		{
			using( localFiles.Suspend() )
				await workflow.UnCheckoutAsync( ids, includeDeps, revertLocal, token );
			if( !isDisposed() )
				refresh( FileManagerActionPolicy.RefreshScopeForSelectionAction() );
		} );
	} );

	public Task LogicalDeleteSelectedAsync( IReadOnlyList<EntryRow> selected ) => guardAsync( "Logical delete selected", async () =>
	{
		int[] ids = RemoteIds( selected );
		if( ids.Length == 0 )
			return;
		PromptSpec prompt = FileManagerActionPolicy.BuildLogicalDeleteSelectedPrompt( ids.Length );
		if( !await dialogs.ConfirmAsync( prompt.Message, prompt.Caption, MessageBoxIcon.Warning ) )
			return;

		await RunTrackedSerializedAsync( async token =>
		{
			using( localFiles.Suspend() )
				await workflow.LogicalDeleteAsync( ids, token );
			if( !isDisposed() )
				refresh( FileManagerRefresh.All );
		}, "Completed!" );
	} );

	public Task CommitSelectedAsync( IReadOnlyList<EntryRow> selected )
	{
		return RunTrackedSerializedAsync( async token =>
		{
			bool committed = false;
			using( localFiles.Suspend() )
			{
				HashSet<HackFile> commitFiles = await workflow.CollectCommitFilesAsync( selected, token );
				if( commitFiles.Count > 0 )
				{
					await workflow.CommitAsync( commitFiles, token );
					committed = true;
				}
			}
			if( committed && !isDisposed() )
				refresh( FileManagerActionPolicy.RefreshScopeForSelectionAction() );
		} );
	}

	public Task ResumeSavedDownloadAsync() => RunTrackedSerializedAsync( async token =>
	{
		await workflow.ResumeDownloadAsync( token );
		if( !isDisposed() )
		{
			refreshResumableDownload();
			refresh( FileManagerRefresh.All );
		}
	} );

	public Task ClearSavedDownloadAsync() => guardAsync( "Clear saved download", async () =>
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
		=> guardAsync( "Open containing folder", () => Task.Run( () => files.OpenContainingFolders( selected ) ) );

	public Task OpenSelectedAsync( IReadOnlyList<EntryRow> selected, EntryOpenMode mode ) => guardAsync( "Open", async () =>
	{
		IReadOnlyList<string> errors = await Task.Run( () => files.OpenEntriesAsync( selected, mode, pageCancellation.Token ), pageCancellation.Token );
		if( errors.Count > 0 )
			await dialogs.ShowMessageAsync( string.Join( Environment.NewLine, errors ) );
	} );

	public Task LocalDeleteSelectedAsync( string? localDirectory, IReadOnlyList<EntryRow> selected ) => guardAsync( "Delete local files", async () =>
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

		string[] targetPaths = [ .. foundFiles.Select( static f => f.FullName ) ];
		using( localFiles.Suspend() )
			await Task.Run( () => files.DeleteFiles( foundFiles ) );

		// S3-13: surface IO/permission failures when files remain on disk
		IReadOnlyList<string> remaining = await Task.Run( () => FileManagerActionPolicy.FindRemainingFiles( targetPaths ) );
		if( remaining.Count > 0 )
		{
			string preview = string.Join( Environment.NewLine, remaining.Take( 6 ) );
			string suffix = remaining.Count > 6 ? $"{Environment.NewLine}…and {remaining.Count - 6} more" : string.Empty;
			reporter.Log( StatusMessage.ERROR, $"Failed to delete {remaining.Count} local file(s): {preview}" );
			await dialogs.ShowMessageAsync(
				$"Could not delete {remaining.Count} file(s):\n{preview}{suffix}",
				"Delete Failed",
				MessageBoxButtons.OK,
				MessageBoxIcon.Error );
		}
		if( !isDisposed() )
			refresh( FileManagerRefresh.Entries );
	} );

	public Task PermanentDeleteSelectedAsync( IReadOnlyList<EntryRow> selected ) => guardAsync( "Permanent delete", async () =>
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
		bool cancelled = false;
		bool ran = await runSerializedOperationAsync( async () =>
		{
			StatusWindowReporter.OperationScope? scope = ( reporter as StatusWindowReporter )?.BeginTrackingScope();
			try
			{
				await runOperationAsync( async () => deleted = await workflow.PermanentDeleteAsync( ids, pageCancellation.Token ), null );
				cancelled = scope?.WasCancelled ?? false;
			}
			finally
			{
				scope?.Dispose();
			}
		} );
		if( !ran )
			return;

		if( FileManagerActionPolicy.BuildPermanentDeleteErrorMessage( cancelled, deleted ) is { } errMsg )
		{
			await dialogs.ShowMessageAsync( errMsg, "Error", MessageBoxButtons.OK, MessageBoxIcon.Error );
			return;
		}
		if( deleted )
		{
			await dialogs.ShowMessageAsync( "Completed!" );
			refresh( FileManagerRefresh.All );
		}
	} );

	public Task WithHistoryVersionAsync( HistoryRow? selectedHistory, Func<HpVersion, Task> act ) => guardAsync( "Version history", async () =>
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
			await RunHistoryOperationAsync( () => Task.Run( () => files.DownloadVersionAsync( version, toTemp: false ), pageCancellation.Token ), refreshEntries: true );
			return;
		}
		DialogResult answer = await dialogs.ShowMessageAsync(
			"File exists as a different version.\nRetry:\tDownload to Temporary Folder\nIgnore:\tOverwrite current version\nAbort:\tCancel",
			"File Version Conflict", MessageBoxButtons.AbortRetryIgnore, MessageBoxIcon.Warning );
		if( answer is DialogResult.Retry or DialogResult.Ignore )
		{
			bool toTemp = answer is DialogResult.Retry;
			await RunHistoryOperationAsync( () => Task.Run( () => files.DownloadVersionAsync( version, toTemp ), pageCancellation.Token ), refreshEntries: !toTemp );
		}
	}

	public Task DownloadHistoryToTempAsync( HpVersion version )
		=> RunHistoryOperationAsync( () => Task.Run( () => files.DownloadVersionAsync( version, toTemp: true ), pageCancellation.Token ), refreshEntries: false );

	public async Task DownloadHistoryOverwriteAsync( HpVersion version )
	{
		// S3-06: check conflict + confirm + suspend watcher + report status
		if( await files.HasConflictingLocalCopyAsync( version, pageCancellation.Token ) )
		{
			if( !await dialogs.ConfirmAsync(
				$"A different local copy of '{version.name}' exists. Overwrite it with version {version.id}?",
				"Overwrite Local File",
				MessageBoxIcon.Warning ) )
				return;
		}
		await RunHistoryOperationAsync( () => Task.Run( () => files.DownloadVersionAsync( version, toTemp: false ), pageCancellation.Token ), refreshEntries: true );
	}

	public Task OpenHistoryFromTempAsync( HpVersion version )
		=> OpenHistoryAsync( version, toTemp: true );

	public async Task OpenHistoryOverwriteAsync( HpVersion version )
	{
		// S3-06: check conflict + confirm + suspend watcher + report status
		if( await files.HasConflictingLocalCopyAsync( version, pageCancellation.Token ) )
		{
			if( !await dialogs.ConfirmAsync(
				$"A different local copy of '{version.name}' exists. Overwrite it with version {version.id} and open?",
				"Overwrite Local File",
				MessageBoxIcon.Warning ) )
				return;
		}
		await OpenHistoryAsync( version, toTemp: false );
	}

	private Task OpenHistoryAsync( HpVersion version, bool toTemp )
		=> RunHistoryOperationAsync( async () =>
		{
			string folder = await Task.Run( () => files.DownloadVersionAsync( version, toTemp ), pageCancellation.Token );
			string filePath = Path.Combine( folder, version.name ?? string.Empty );
			await Task.Run( () => files.OpenFile( filePath ), pageCancellation.Token );
		}, refreshEntries: !toTemp );

	public async Task MoveHistoryAsync( HpVersion version, bool toTemp )
	{
		var (plan, fromExists, toExists) = await Task.Run( () =>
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
		await RunHistoryOperationAsync( () => Task.Run( () => files.ExecuteMoveAsync( version, plan ), pageCancellation.Token ), refreshEntries: true );
	}

	private Task RunHistoryOperationAsync( Func<Task> work, bool refreshEntries )
		=> RunTrackedSerializedAsync( async _ =>
		{
			using( localFiles.Suspend() )
				await work();
			if( refreshEntries && !isDisposed() )
				refresh( FileManagerRefresh.Entries );
		} );

	public Task DownloadHistoryWithDependenciesAsync( HistoryRow? selectedHistory ) => guardAsync( "Download version with dependencies", async () =>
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
		await RunTrackedSerializedAsync( async token =>
		{
			using( localFiles.Suspend() )
				failed = await workflow.DownloadVersionsAsync( plan.VersionIds, token );
			if( !isDisposed() )
				refresh( FileManagerRefresh.All );
		} );
		if( failed.Count > 0 )
			await dialogs.ShowMessageAsync( $"Failed to download version IDs: {string.Join( ", ", failed )}" );
	} );
}
