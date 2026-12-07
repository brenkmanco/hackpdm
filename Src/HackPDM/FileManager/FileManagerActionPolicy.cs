using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using HackPDM.Core.Pdm;
using HackPDM.Core.Services;

namespace HackPDM.FileManager;

internal sealed record PromptSpec( string Message, string Caption );

/// <summary>
/// Pure-C# confirmation prompts, completion outcome messages, command enablement (<c>S3-10</c>),
/// checkout-plan decisions (<c>S3-04</c>), and post-delete verification (<c>S3-13</c>) for File Manager actions.
/// </summary>
internal static class FileManagerActionPolicy
{
	public static bool GetLatestDirectoryWithDeleted() => false; // S3-16: ShowInactive view chip must not alter GetLatest

	public static FileManagerRefresh RefreshScopeForSelectionAction() => FileManagerRefresh.All; // S3-05

	public static PromptSpec? BuildDependencyPrompt( CheckoutPlan plan, bool checkout )
	{
		if( plan.DependencyEntryIds.Count == 0 )
			return null;

		string verb = checkout ? "check out" : "undo check out of";
		return new PromptSpec(
			$"The selected file(s) reference {plan.DependencyEntryIds.Count} additional dependency file(s).\nInclude referenced dependencies when you {verb}?",
			checkout ? "Include Dependencies on Checkout?" : "Include Dependencies on Undo Checkout?" );
	}

	public static PromptSpec? BuildUncheckoutRevertPrompt( CheckoutPlan plan )
	{
		if( plan.ModifiedLocalPaths.Count == 0 )
			return null;

		int count = plan.ModifiedLocalPaths.Count;
		string preview = string.Join( Environment.NewLine, plan.ModifiedLocalPaths.Take( 6 ).Select( Path.GetFileName ) );
		string suffix = count > 6 ? $"{Environment.NewLine}…and {count - 6} more" : string.Empty;
		return new PromptSpec(
			$"{count} checked-out file(s) have uncommitted local modifications:\n{preview}{suffix}\n\nRevert local changes back to the server version? (Choosing No keeps your local edits writable.)",
			"Revert Uncommitted Local Changes?" );
	}

	public static PromptSpec BuildLogicalDeleteDirectoryPrompt( string directoryName, int count )
		=> new(
			$"Mark {count} remote entry/entries in '{directoryName}' (and subdirectories) as deleted?",
			"Logical Delete Directory" );

	public static PromptSpec BuildLogicalDeleteSelectedPrompt( int count )
		=> new(
			$"Mark {count} selected remote entry/entries as deleted?",
			"Logical Delete" );

	public static string? BuildOperationOutcomeMessage( bool wasCancelled, bool hasErrors, string successMessage = "Completed!" )
		=> wasCancelled || hasErrors ? null : successMessage;

	public static string? BuildPermanentDeleteErrorMessage( bool wasCancelled, bool deleted )
		=> wasCancelled || deleted ? null : "Was unable to delete entries.";

	public static IReadOnlyList<string> FindRemainingFiles( IEnumerable<string> paths, Func<string, bool>? fileExists = null )
	{
		fileExists ??= File.Exists;
		List<string> remaining = [];
		foreach( string path in paths )
		{
			if( !string.IsNullOrEmpty( path ) && fileExists( path ) )
				remaining.Add( path );
		}
		return remaining;
	}

	public static bool CanRunRemoteDirectoryOp( DirectoryRef? dir, bool isOperationBusy = false )
		=> !isOperationBusy && dir is { DirectoryId: > 0 };

	public static bool CanCommitDirectory( DirectoryRef? dir, bool isOperationBusy = false )
		=> !isOperationBusy && dir is not null && !dir.IsRemoteOnly;

	public static bool CanOpenDirectory( DirectoryRef? dir, bool isOperationBusy = false )
		=> !isOperationBusy && dir is not null && !dir.IsRemoteOnly;

	public static bool CanLocalDeleteDirectory( DirectoryRef? dir, bool isOperationBusy = false )
		=> !isOperationBusy && dir is not null && !dir.IsRemoteOnly;

	public static bool CanGetLatestSelected( IReadOnlyList<EntryRow> selected, bool isOperationBusy = false )
		=> !isOperationBusy && Any( selected, static e => e.Id is > 0 );

	public static bool CanCheckoutSelected( IReadOnlyList<EntryRow> selected, bool isOperationBusy = false )
		=> !isOperationBusy && Any( selected, static e => e.Id is > 0 && e.Checkout is null );

	public static bool CanUndoCheckoutSelected( IReadOnlyList<EntryRow> selected, int? currentUserId = null, bool isOperationBusy = false )
		=> !isOperationBusy && Any( selected, e =>
			e.Id is > 0
			&& e.Checkout is not null
			&& e.Status != FileStatus.Co
			&& ( currentUserId is null or <= 0 || e.Checkout.id is null or <= 0 || e.Checkout.id == currentUserId ) );

	public static bool CanCommitSelected( IReadOnlyList<EntryRow> selected, bool isOperationBusy = false )
		=> !isOperationBusy && Any( selected, static e => e.Status is FileStatus.Lo or FileStatus.Lm or FileStatus.Cm );

	public static bool CanLogicalDeleteSelected( IReadOnlyList<EntryRow> selected, bool isOperationBusy = false )
		=> !isOperationBusy && Any( selected, static e => e.Id is > 0 && e.Status != FileStatus.Dt );

	public static bool CanPermanentDeleteSelected( IReadOnlyList<EntryRow> selected, bool isOperationBusy = false )
		=> !isOperationBusy && Any( selected, static e => e.Id is > 0 );

	public static bool CanLocalDeleteSelected( IReadOnlyList<EntryRow> selected, bool isOperationBusy = false )
		=> !isOperationBusy && Any( selected, static e => e.ReprType is EntryReprType.Local or EntryReprType.Both || e.Status is not FileStatus.Ro and not FileStatus.Dt );

	public static bool CanOpenSelected( IReadOnlyList<EntryRow> selected, bool isOperationBusy = false )
		=> !isOperationBusy && selected.Count > 0;

	public static bool CanOpenSelectedLatestLocal( IReadOnlyList<EntryRow> selected, bool isOperationBusy = false )
		=> !isOperationBusy && Any( selected, static e => e.ReprType is EntryReprType.Local or EntryReprType.Both );

	public static bool CanOpenSelectedLatestRemote( IReadOnlyList<EntryRow> selected, bool isOperationBusy = false )
		=> !isOperationBusy && Any( selected, static e => e.Id is > 0 );

	public static bool CanOpenSelectedFolders( IReadOnlyList<EntryRow> selected, bool isOperationBusy = false )
		=> !isOperationBusy && Any( selected, static e => e.ReprType is EntryReprType.Local or EntryReprType.Both );

	public static bool CanShowInGraph( IReadOnlyList<EntryRow> selected )
		=> Any( selected, static e => e.Id is > 0 );

	public static bool CanUploadPreview( IReadOnlyList<EntryRow> selected, int? selectedHistoryVersionId = null, bool isOperationBusy = false )
		=> !isOperationBusy && selected.Count == 1 && ( selected[ 0 ].LatestId is > 0 || selectedHistoryVersionId is > 0 );

	public static bool CanRunHistoryAction( bool isOperationBusy = false )
		=> !isOperationBusy;

	public static bool CanResumeSavedDownload( bool hasResumableDownload, bool isOperationBusy = false )
		=> !isOperationBusy && hasResumableDownload;

	public static bool CanClearSavedDownload( bool hasResumableDownload, bool isOperationBusy = false )
		=> !isOperationBusy && hasResumableDownload;

	private static bool Any( IReadOnlyList<EntryRow> rows, Func<EntryRow, bool> predicate )
	{
		for( int i = 0; i < rows.Count; i++ )
		{
			if( predicate( rows[ i ] ) )
				return true;
		}
		return false;
	}
}
