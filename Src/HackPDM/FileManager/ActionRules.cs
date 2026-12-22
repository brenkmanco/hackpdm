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
		=> EntryActionRules.CanRunRemoteDirectoryOp( dir, isOperationBusy );

	public static bool CanCommitDirectory( DirectoryRef? dir, bool isOperationBusy = false )
		=> EntryActionRules.CanRunLocalDirectoryOp( dir, isOperationBusy );

	public static bool CanOpenDirectory( DirectoryRef? dir, bool isOperationBusy = false )
		=> EntryActionRules.CanRunLocalDirectoryOp( dir, isOperationBusy );

	public static bool CanLocalDeleteDirectory( DirectoryRef? dir, bool isOperationBusy = false )
		=> EntryActionRules.CanRunLocalDirectoryOp( dir, isOperationBusy )
			&& !IsVaultRootDirectory( dir );

	public static bool CanDeleteDirectorySubmenu( DirectoryRef? dir, bool isOperationBusy = false )
		=> CanLocalDeleteDirectory( dir, isOperationBusy ) || CanRunRemoteDirectoryOp( dir, isOperationBusy );

	private static bool IsVaultRootDirectory( DirectoryRef? dir )
		=> dir is null || PwaPaths.Segments( dir.TreePath ).Length == 0;

	public static bool CanGetLatestSelected( IReadOnlyList<EntryRow> selected, bool isOperationBusy = false )
		=> EntryActionRules.CanGetLatest( selected, isOperationBusy );

	public static bool CanCheckoutSelected( IReadOnlyList<EntryRow> selected, bool isOperationBusy = false )
		=> EntryActionRules.CanCheckout( selected, isOperationBusy );

	public static bool CanUndoCheckoutSelected(
		IReadOnlyList<EntryRow> selected,
		int? currentUserId = null,
		bool isOperationBusy = false )
		=> EntryActionRules.CanUndoCheckout( selected, currentUserId, isOperationBusy );

	public static bool CanCommitSelected(
		IReadOnlyList<EntryRow> selected,
		int? currentUserId = null,
		bool isOperationBusy = false )
		=> EntryActionRules.CanCommit( selected, currentUserId, isOperationBusy );

	public static bool CanLogicalDeleteSelected( IReadOnlyList<EntryRow> selected, bool isOperationBusy = false )
		=> EntryActionRules.CanLogicalDelete( selected, isOperationBusy );

	public static bool CanPermanentDeleteSelected( IReadOnlyList<EntryRow> selected, bool isOperationBusy = false )
		=> EntryActionRules.CanPermanentDelete( selected, isOperationBusy );

	public static bool CanLocalDeleteSelected( IReadOnlyList<EntryRow> selected, bool isOperationBusy = false )
		=> EntryActionRules.CanLocalDelete( selected, isOperationBusy );

	public static bool CanDeleteOptionsSubmenu( IReadOnlyList<EntryRow> selected, bool isOperationBusy = false )
		=> EntryActionRules.CanDeleteOptionsSubmenu( selected, isOperationBusy );

	public static bool CanOpenSelected( IReadOnlyList<EntryRow> selected, bool isOperationBusy = false )
		=> EntryActionRules.CanOpen( selected, isOperationBusy );

	public static bool CanOpenSelectedLatestLocal( IReadOnlyList<EntryRow> selected, bool isOperationBusy = false )
		=> EntryActionRules.CanOpenLatestLocal( selected, isOperationBusy );

	public static bool CanOpenSelectedLatestRemote( IReadOnlyList<EntryRow> selected, bool isOperationBusy = false )
		=> EntryActionRules.CanOpenLatestRemote( selected, isOperationBusy );

	public static bool CanOpenSelectedFolders( IReadOnlyList<EntryRow> selected, bool isOperationBusy = false )
		=> EntryActionRules.CanOpenContainingFolders( selected, isOperationBusy );

	public static bool CanOpenOptionsSubmenu( IReadOnlyList<EntryRow> selected, bool isOperationBusy = false )
		=> EntryActionRules.CanOpenOptionsSubmenu( selected, isOperationBusy );

	public static bool CanShowInGraph( IReadOnlyList<EntryRow> selected, bool isOperationBusy = false )
		=> EntryActionRules.CanShowInGraph( selected, isOperationBusy );

	public static bool CanCopySelectedRelativePath(
		IReadOnlyList<EntryRow> selected,
		string? currentFolderTreePath = null,
		bool isOperationBusy = false )
		=> !isOperationBusy && PathCopyRules.CanCopyEntryPaths( selected, absolute: false, currentFolderTreePath );

	public static bool CanCopySelectedAbsolutePath(
		IReadOnlyList<EntryRow> selected,
		string? currentFolderTreePath = null,
		bool isOperationBusy = false )
		=> !isOperationBusy && PathCopyRules.CanCopyEntryPaths( selected, absolute: true, currentFolderTreePath );

	public static bool CanUploadPreview(
		IReadOnlyList<EntryRow> selected,
		int? selectedHistoryVersionId = null,
		bool isOperationBusy = false )
		=> EntryActionRules.CanUploadPreview( selected, selectedHistoryVersionId, isOperationBusy );

	public static bool CanRunHistoryAction( HistoryRow? selectedHistory, bool isOperationBusy = false )
		=> EntryActionRules.CanRunHistoryAction( selectedHistory, isOperationBusy );

	public static bool CanResumeSavedDownload( bool hasResumableDownload, bool isOperationBusy = false )
		=> !isOperationBusy && hasResumableDownload;

	public static bool CanClearSavedDownload( bool hasResumableDownload, bool isOperationBusy = false )
		=> !isOperationBusy && hasResumableDownload;
}