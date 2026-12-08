using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using HackPDM.Core.Pdm;
using HackPDM.Core.Services;

namespace HackPDM.FileManager;

internal sealed record PromptSpec( string Message, string Caption );

/// <summary>
/// Pure-C# confirmation prompts, completion outcome messages, command enablement,
/// checkout-plan decisions, and post-delete verification for File Manager actions.
/// </summary>
internal static class ActionRules
{
	private static readonly Func<EntryRow, bool> IsRemoteEntry = static e => e.Id is > 0;
	private static readonly Func<EntryRow, bool> HasLocalCopy = static e => e.ReprType is EntryReprType.Local or EntryReprType.Both;

	public static bool GetLatestDirectoryWithDeleted() => false;
	public static FileManagerRefresh RefreshScopeForSelectionAction() => FileManagerRefresh.All;

	public static PromptSpec? BuildDependencyPrompt( CheckoutPlan plan, bool checkout )
		=> plan.DependencyEntryIds.Count == 0
			? null
			: new PromptSpec(
				$"The selected file(s) reference {plan.DependencyEntryIds.Count} additional dependency file(s).\n"
				+ $"Include referenced dependencies when you {( checkout ? "check out" : "undo check out of" )}?",
				checkout ? "Include Dependencies on Checkout?" : "Include Dependencies on Undo Checkout?" );

	public static PromptSpec? BuildUncheckoutRevertPrompt( CheckoutPlan plan )
	{
		if( plan.ModifiedLocalPaths.Count == 0 )
			return null;

		int count = plan.ModifiedLocalPaths.Count;
		string preview = string.Join( Environment.NewLine, plan.ModifiedLocalPaths.Take( 6 ).Select( Path.GetFileName ) );
		string suffix = count > 6 ? $"{Environment.NewLine}…and {count - 6} more" : string.Empty;
		return new PromptSpec(
			$"{count} checked-out file(s) have uncommitted local modifications:\n{preview}{suffix}\n\n"
			+ "Revert local changes back to the server version? (Choosing No keeps your local edits writable.)",
			"Revert Uncommitted Local Changes?" );
	}

	public static PromptSpec BuildLogicalDeleteDirectoryPrompt( string directoryName, int count )
		=> new( $"Mark {count} remote entry/entries in '{directoryName}' (and subdirectories) as deleted?", "Logical Delete Directory" );

	public static PromptSpec BuildLogicalDeleteSelectedPrompt( int count )
		=> new( $"Mark {count} selected remote entry/entries as deleted?", "Logical Delete" );

	public static string? BuildOperationOutcomeMessage( bool wasCancelled, bool hasErrors, string successMessage = "Completed!" )
		=> wasCancelled || hasErrors ? null : successMessage;

	public static string? BuildPermanentDeleteErrorMessage( bool wasCancelled, bool deleted )
		=> wasCancelled || deleted ? null : "Was unable to delete entries.";

	public static IReadOnlyList<string> FindRemainingFiles( IEnumerable<string> paths, Func<string, bool>? fileExists = null )
	{
		Func<string, bool> exists = fileExists ?? File.Exists;
		return [ .. paths.Where( p => !string.IsNullOrEmpty( p ) && exists( p ) ) ];
	}

	public static bool CanRunRemoteDirectoryOp( DirectoryRef? dir, bool isOperationBusy = false )
		=> !isOperationBusy && dir is { DirectoryId: > 0 };

	public static bool CanCommitDirectory( DirectoryRef? dir, bool isOperationBusy = false )
		=> IsLocalDirectoryIdle( dir, isOperationBusy );

	public static bool CanOpenDirectory( DirectoryRef? dir, bool isOperationBusy = false )
		=> IsLocalDirectoryIdle( dir, isOperationBusy );

	public static bool CanLocalDeleteDirectory( DirectoryRef? dir, bool isOperationBusy = false )
		=> IsLocalDirectoryIdle( dir, isOperationBusy );

	public static bool CanGetLatestSelected( IReadOnlyList<EntryRow> selected, bool isOperationBusy = false )
		=> AnyIdle( selected, isOperationBusy, IsRemoteEntry );

	public static bool CanCheckoutSelected( IReadOnlyList<EntryRow> selected, bool isOperationBusy = false )
		=> AnyIdle( selected, isOperationBusy, static e => e.Id is > 0 && e.Checkout is null );

	public static bool CanUndoCheckoutSelected(
		IReadOnlyList<EntryRow> selected,
		int? currentUserId = null,
		bool isOperationBusy = false )
		=> AnyIdle( selected, isOperationBusy, e =>
			e.Id is > 0
			&& e.Checkout is not null
			&& e.Status != FileStatus.Co
			&& ( currentUserId is null or <= 0 || e.Checkout.id is null or <= 0 || e.Checkout.id == currentUserId ) );

	public static bool CanCommitSelected( IReadOnlyList<EntryRow> selected, bool isOperationBusy = false )
		=> AnyIdle( selected, isOperationBusy, static e => e.Status is FileStatus.Lo or FileStatus.Lm or FileStatus.Cm );

	public static bool CanLogicalDeleteSelected( IReadOnlyList<EntryRow> selected, bool isOperationBusy = false )
		=> AnyIdle( selected, isOperationBusy, static e => e.Id is > 0 && e.Status != FileStatus.Dt );

	public static bool CanPermanentDeleteSelected( IReadOnlyList<EntryRow> selected, bool isOperationBusy = false )
		=> AnyIdle( selected, isOperationBusy, IsRemoteEntry );

	public static bool CanLocalDeleteSelected( IReadOnlyList<EntryRow> selected, bool isOperationBusy = false )
		=> AnyIdle( selected, isOperationBusy, static e => HasLocalCopy( e ) || e.Status is not FileStatus.Ro and not FileStatus.Dt );

	public static bool CanOpenSelected( IReadOnlyList<EntryRow> selected, bool isOperationBusy = false )
		=> !isOperationBusy && selected.Count > 0;

	public static bool CanOpenSelectedLatestLocal( IReadOnlyList<EntryRow> selected, bool isOperationBusy = false )
		=> AnyIdle( selected, isOperationBusy, HasLocalCopy );

	public static bool CanOpenSelectedLatestRemote( IReadOnlyList<EntryRow> selected, bool isOperationBusy = false )
		=> AnyIdle( selected, isOperationBusy, IsRemoteEntry );

	public static bool CanOpenSelectedFolders( IReadOnlyList<EntryRow> selected, bool isOperationBusy = false )
		=> AnyIdle( selected, isOperationBusy, HasLocalCopy );

	public static bool CanShowInGraph( IReadOnlyList<EntryRow> selected )
		=> AnyIdle( selected, isOperationBusy: false, IsRemoteEntry );

	public static bool CanUploadPreview(
		IReadOnlyList<EntryRow> selected,
		int? selectedHistoryVersionId = null,
		bool isOperationBusy = false )
		=> !isOperationBusy && selected.Count == 1 && ( selected[ 0 ].LatestId is > 0 || selectedHistoryVersionId is > 0 );

	public static bool CanRunHistoryAction( bool isOperationBusy = false ) => !isOperationBusy;

	public static bool CanResumeSavedDownload( bool hasResumableDownload, bool isOperationBusy = false )
		=> !isOperationBusy && hasResumableDownload;

	public static bool CanClearSavedDownload( bool hasResumableDownload, bool isOperationBusy = false )
		=> !isOperationBusy && hasResumableDownload;

	private static bool IsLocalDirectoryIdle( DirectoryRef? dir, bool isOperationBusy )
		=> !isOperationBusy && dir is { IsRemoteOnly: false };

	private static bool AnyIdle( IReadOnlyList<EntryRow> rows, bool isOperationBusy, Func<EntryRow, bool> predicate )
	{
		if( isOperationBusy )
			return false;
		for( int i = 0; i < rows.Count; i++ )
		{
			if( predicate( rows[ i ] ) )
				return true;
		}
		return false;
	}
}
