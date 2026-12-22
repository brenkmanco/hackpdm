using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using CommunityToolkit.Mvvm.Input;

using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Odoo.Models;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.Dialogs;
using HackPDM.Infrastructure;
using HackPDM.Status;

namespace HackPDM.FileManager;

public sealed partial class HackFileManagerViewModel
{
	private static int[] RemoteIds( IEnumerable<EntryRow> rows )
		=> RemoteIds( rows.Select( static r => r.Id ) );

	private static void NotifyAll( params IRelayCommand[] commands )
	{
		for( int i = 0; i < commands.Length; i++ )
			commands[ i ].NotifyCanExecuteChanged();
	}

	internal void RefreshDirectoryContextMenuState() => NotifyDirectoryCommandsChanged();
	internal void RefreshEntryContextMenuState()
	{
		NotifySelectionCommandsChanged();
		GroupByCommand.NotifyCanExecuteChanged();
	}
	internal void RefreshHistoryContextMenuState() => NotifyHistoryCommandsChanged();

	private void NotifyDirectoryCommandsChanged()
	{
		NotifyAll(
			GetLatestDirectoryCommand, GetLatestDirectoryTopCommand, CheckoutDirectoryCommand,
			UndoCheckoutDirectoryCommand, LogicalDeleteDirectoryCommand, RestoreDirectoryCommand,
			RestoreDirectoryRecursiveCommand, CommitDirectoryCommand, OpenDirectoryCommand, LocalDeleteDirectoryCommand );
		OnPropertyChanged( nameof( CanRunRemoteDirectorySubmenu ) );
		OnPropertyChanged( nameof( CanDeleteDirectorySubmenu ) );
	}

	private void NotifySelectionCommandsChanged()
	{
		NotifyAll(
			GetLatestSelectedCommand, CheckoutSelectedCommand, UndoCheckoutSelectedCommand, LogicalDeleteSelectedCommand,
			CommitSelectedCommand, OpenSelectedCommand, OpenSelectedLatestRemoteCommand, OpenSelectedLatestLocalCommand,
			ShowSelectedInGraphCommand, CopySelectedRelativePathCommand, CopySelectedAbsolutePathCommand,
			OpenSelectedFoldersCommand, LocalDeleteSelectedCommand, PermanentDeleteSelectedCommand, UploadPreviewImageCommand );
		OnPropertyChanged( nameof( CanOpenOptionsSubmenu ) );
		OnPropertyChanged( nameof( CanDeleteOptionsSubmenu ) );
		OnPropertyChanged( nameof( CanCopySelectedPath ) );
	}

	private void NotifyDownloadCommandsChanged() => NotifyAll( ResumeSavedDownloadCommand, ClearSavedDownloadCommand );

	private void NotifyHistoryCommandsChanged()
	{
		NotifyAll(
			DownloadHistoryCommand, DownloadHistoryToTempCommand, DownloadHistoryOverwriteCommand,
			OpenHistoryFromTempCommand, OpenHistoryOverwriteCommand, MoveHistoryToTempCommand,
			MoveHistoryToWorkingCommand, DownloadHistoryWithDependenciesCommand );
		OnPropertyChanged( nameof( CanRunHistorySubmenu ) );
	}

	private void NotifyBusyCommandsChanged()
	{
		NotifyDirectoryCommandsChanged();
		NotifySelectionCommandsChanged();
		NotifyDownloadCommandsChanged();
		NotifyHistoryCommandsChanged();
		GroupByCommand.NotifyCanExecuteChanged();
	}

	private bool CanRunRemoteDirectoryOp() => ActionRules.CanRunRemoteDirectoryOp( this.SelectedDirectory, this.IsOperationBusy );
	private bool CanRunLocalDirectoryOp() => ActionRules.CanCommitDirectory( this.SelectedDirectory, this.IsOperationBusy );
	private bool CanLocalDeleteDirectory() => ActionRules.CanLocalDeleteDirectory( this.SelectedDirectory, this.IsOperationBusy );
	public bool CanRunRemoteDirectorySubmenu => this.CanRunRemoteDirectoryOp();
	public bool CanDeleteDirectorySubmenu => ActionRules.CanDeleteDirectorySubmenu( this.SelectedDirectory, this.IsOperationBusy );

	private bool CanGetLatestSelected() => ActionRules.CanGetLatestSelected( SelectedEntries, IsOperationBusy );
	private bool CanCheckoutSelected() => ActionRules.CanCheckoutSelected( SelectedEntries, IsOperationBusy );
	private bool CanUndoCheckoutSelected()
		=> ActionRules.CanUndoCheckoutSelected( SelectedEntries, OdooDefaults.Instance.OdooId, IsOperationBusy );
	private bool CanCommitSelected()
		=> ActionRules.CanCommitSelected( SelectedEntries, OdooDefaults.Instance.OdooId, IsOperationBusy );
	private bool CanLogicalDeleteSelected() => ActionRules.CanLogicalDeleteSelected( SelectedEntries, IsOperationBusy );
	private bool CanPermanentDeleteSelected() => ActionRules.CanPermanentDeleteSelected( SelectedEntries, IsOperationBusy );
	private bool CanLocalDeleteSelected() => ActionRules.CanLocalDeleteSelected( SelectedEntries, IsOperationBusy );
	public bool CanDeleteOptionsSubmenu => ActionRules.CanDeleteOptionsSubmenu( SelectedEntries, IsOperationBusy );

	private bool CanOpenSelected() => ActionRules.CanOpenSelected( SelectedEntries, IsOperationBusy );
	private bool CanOpenSelectedLatestRemote() => ActionRules.CanOpenSelectedLatestRemote( SelectedEntries, IsOperationBusy );
	private bool CanOpenSelectedLatestLocal() => ActionRules.CanOpenSelectedLatestLocal( SelectedEntries, IsOperationBusy );
	private bool CanOpenSelectedFolders() => ActionRules.CanOpenSelectedFolders( SelectedEntries, IsOperationBusy );
	public bool CanOpenOptionsSubmenu => ActionRules.CanOpenOptionsSubmenu( SelectedEntries, IsOperationBusy );

	private bool CanShowInGraph() => ActionRules.CanShowInGraph( SelectedEntries, IsOperationBusy );
	private bool CanCopySelectedRelativePath() => ActionRules.CanCopySelectedRelativePath( SelectedEntries, LastSelectedNodePath, IsOperationBusy );
	private bool CanCopySelectedAbsolutePath() => ActionRules.CanCopySelectedAbsolutePath( SelectedEntries, LastSelectedNodePath, IsOperationBusy );
	public bool CanCopySelectedPath => CanCopySelectedRelativePath() || CanCopySelectedAbsolutePath();

	internal void RefreshCopyPathCommandState()
	{
		OnPropertyChanged( nameof( CanCopySelectedPath ) );
		NotifyAll( CopySelectedRelativePathCommand, CopySelectedAbsolutePathCommand );
	}
	private bool CanUploadPreview() => ActionRules.CanUploadPreview( this.SelectedEntries, this.ActiveHistoryVersionIdForUpload, this.IsOperationBusy );
	private bool CanUseSavedDownload() => ActionRules.CanResumeSavedDownload( HasResumableDownload, IsOperationBusy );
	private bool CanRunHistoryAction() => ActionRules.CanRunHistoryAction( SelectedHistory, IsOperationBusy );
	public bool CanRunHistorySubmenu => CanRunHistoryAction();

	private async Task<bool> RunSerializedOperationAsync( string operationName, Func<Task> work )
		=> !IsDisposed && await RunWithLockAsync( operationName, () => {
			SyncOperationLockState();
			return work();
		} );

	private void RefreshOrMarkStale( FileManagerRefresh scope )
	{
		if( scope == FileManagerRefresh.None )
			return;
		if( !IsDisposed )
			RequestRefresh( scope );
		else
			_state.MarkStale( scope );
	}

	private async Task<bool> RunTrackedSerializedAsync(
		string operationName,
		Func<CancellationToken, Task> work,
		bool suspendWatcher = false,
		FileManagerRefresh refresh = FileManagerRefresh.None,
		string? successMessage = null,
		Func<bool, bool, (string Message, string? Caption, MessageBoxIcon Icon)?>? buildOutcome = null )
	{
		if( IsDisposed )
			return false;
		bool cancelled = false;
		bool hasErrors = false;
		(string Message, string? Caption, MessageBoxIcon Icon)? errorDialog = null;

		bool ran = await RunSerializedOperationAsync( operationName, async () =>
		{
			using StatusWindowReporter.OperationScope? scope = ( Reporter as StatusWindowReporter )?.BeginTrackingScope();
			Reporter.ShowWindow();
			try
			{
				using( suspendWatcher ? _localFiles.Suspend() : null )
					await work( CancellationToken.None );
				RefreshOrMarkStale( refresh );
			}
			catch( PdmOperationInProgressException ex )
			{
				HackLogger.Info( "Operation", ex.Message );
				Reporter.Log( StatusMessage.INFO, ex.Message );
				errorDialog = (ex.Message, "Operation In Progress", MessageBoxIcon.Information);
			}
			catch( OperationCanceledException )
			{
				HackLogger.Info( "Operation", "Cancelled." );
				Reporter.Log( StatusMessage.INFO, "Operation: cancelled." );
			}
			catch( ObjectDisposedException ) when( IsDisposed ) { }
			catch( Exception ex )
			{
				HackLogger.Error( "Operation", $"Operation failed: {ex.Message}", ex );
				Reporter.Log( StatusMessage.ERROR, $"Operation failed: {ex.Message}" );
				errorDialog = ($"Operation failed: {ex.Message}", "Error", MessageBoxIcon.Error);
			}
			cancelled = scope?.WasCancelled ?? false;
			hasErrors = scope?.HasErrors ?? false;
		} );
		if( !ran )
			return false;

		(string Message, string? Caption, MessageBoxIcon Icon)? outcome = errorDialog
			?? ( buildOutcome is not null
				? buildOutcome( cancelled, hasErrors )
				: ActionRules.BuildOperationOutcomeMessage( cancelled, hasErrors, successMessage ?? string.Empty ) is { Length: > 0 } msg
					? (msg, "Status", MessageBoxIcon.Information)
					: null );
		if( outcome is { } dialog )
			await ShowSafelyAsync( dialog.Message, dialog.Caption, dialog.Icon );
		return errorDialog is null && !cancelled && !hasErrors;
	}

	private Task CommitCoreAsync<TFiles>( Func<CancellationToken, Task<TFiles>> collectFiles, FileManagerRefresh refreshScope )
		where TFiles : IReadOnlyCollection<HackFile>
		=> RunTrackedSerializedAsync( "Commit", async token => {
			bool committed = false;
			using( _localFiles.Suspend() ) {
				if( await collectFiles( token ) is { Count: > 0 } commitFiles ) {
					await _workflow.CommitAsync( commitFiles, token );
					committed = true;
				}
			}
			if( committed )
				RefreshOrMarkStale( refreshScope );
		} );

	private async Task<DirectoryRef?> TryGetRemoteDirectoryAsync()
	{
		if( SelectedDirectory is { DirectoryId: > 0 } dir )
			return dir;
		await Dialogs.ShowMessageAsync( "Current directory doesn't exist remotely." );
		return null;
	}

	private async Task<(DirectoryRef Dir, IReadOnlyList<int> EntryIds)?> TryGetRemoteDirectoryEntryIdsAsync()
	{
		if( await TryGetRemoteDirectoryAsync() is not { } dir )
			return null;
		IReadOnlyList<int> entryIds = await _workflow.GetDirectoryEntryIdsAsync(
			dir.DirectoryId, withSubdirectories: true, withDeleted: false, _pageCancellation.Token );
		if( entryIds.Count == 0 ) {
			await Dialogs.ShowMessageAsync( $"No remote entries found in '{dir.Name}'." );
			return null;
		}
		return (dir, entryIds);
	}

	private async Task ConfirmLogicalDeleteAsync( IReadOnlyList<int> ids, PromptSpec prompt )
	{
		if( await Dialogs.ConfirmAsync( prompt.Message, prompt.Caption, MessageBoxIcon.Warning ) )
			await RunTrackedSerializedAsync( "Logical Delete", token => _workflow.LogicalDeleteAsync( ids, token ),
				suspendWatcher: true, refresh: FileManagerRefresh.All, successMessage: "Completed!" );
	}

	private async Task ExecuteCheckoutAsync( IReadOnlyList<int> ids, bool checkout, FileManagerRefresh refreshScope )
	{
		async Task<bool?> AskYesNoCancelAsync( PromptSpec? prompt, MessageBoxIcon icon )
		{
			if( prompt is null )
				return false;
			DialogResult answer = await Dialogs.ShowMessageAsync( prompt.Message, prompt.Caption, MessageBoxButtons.YesNoCancel, icon );
			return answer is DialogResult.Cancel or DialogResult.None ? null : answer is DialogResult.Yes or DialogResult.OK;
		}

		CancellationToken token = _pageCancellation.Token;
		CheckoutPlan plan = await _workflow.PlanCheckoutAsync( ids, checkout, includeDependencies: true, token );
		PromptSpec? depPrompt = ActionRules.BuildDependencyPrompt( plan, checkout );
		if( await AskYesNoCancelAsync( depPrompt, MessageBoxIcon.Question ) is not bool includeDeps )
			return;

		bool revertLocal = false;
		if( !checkout ) {
			if( !includeDeps && plan.DependencyEntryIds.Count > 0 )
				plan = await _workflow.PlanCheckoutAsync( ids, checkout: false, includeDependencies: false, token );
			if( await AskYesNoCancelAsync( ActionRules.BuildUncheckoutRevertPrompt( plan ), MessageBoxIcon.Warning ) is not bool revertChoice )
				return;
			revertLocal = revertChoice;
		}

		await RunTrackedSerializedAsync(
			checkout ? "Checkout" : "Undo Checkout",
			ct => checkout
				? _workflow.CheckoutLatestAsync( ids, includeDeps, ct )
				: _workflow.UnCheckoutAsync( ids, includeDeps, revertLocal, ct ),
			suspendWatcher: true,
			refresh: refreshScope );
	}

	private Task RunGetLatestOnDirectoryAsync( bool withSubdirectories )
		=> GuardAsync( "Get Latest", () => RunSerializedOperationAsync( "Get Latest", async () => {
			if( await TryGetRemoteDirectoryAsync() is not { } dir )
				return;
			await RunTrackedSerializedAsync( "Get Latest", async token => {
				Reporter.Log( StatusMessage.PROCESSING, $"Getting the latest of all entries within directory ({dir.Name}, id: {dir.DirectoryId})" );
				using( _localFiles.Suspend() ) {
					IReadOnlyList<int> entryIds = await _workflow.GetDirectoryEntryIdsAsync(
						dir.DirectoryId, withSubdirectories, ActionRules.GetLatestDirectoryWithDeleted(), token );
					if( entryIds.Count == 0 ) {
						Reporter.Log( StatusMessage.INFO, $"No remote entries found in directory ({dir.Name}, id: {dir.DirectoryId})." );
						return;
					}
					await _workflow.GetLatestAsync( entryIds, token );
				}
				RefreshOrMarkStale( FileManagerRefresh.All );
			} );
		} ) );

	private Task CheckoutDirectoryCoreAsync( bool checkout )
	{
		string opName = checkout ? "Checkout" : "Undo Checkout";
		return GuardAsync( checkout ? "Checkout directory" : "Undo checkout directory", () => RunSerializedOperationAsync( opName, async () => {
			if( await TryGetRemoteDirectoryEntryIdsAsync() is { } target )
				await ExecuteCheckoutAsync( target.EntryIds, checkout, FileManagerRefresh.All );
		} ) );
	}

	private Task CheckoutSelectedCoreAsync( bool checkout )
	{
		string opName = checkout ? "Checkout" : "Undo Checkout";
		return GuardAsync( checkout ? "Checkout selected" : "Undo checkout selected", () => RunSerializedOperationAsync( opName, async () => {
			int currentUserId = OdooDefaults.Instance.OdooId;
			int[] ids = RemoteIds( SelectedEntries.Where( e => checkout
				? EntryActionRules.IsCheckoutEligible( e )
				: EntryActionRules.IsUndoCheckoutEligible( e, currentUserId ) ) );
			if( ids.Length > 0 )
				await ExecuteCheckoutAsync( ids, checkout, ActionRules.RefreshScopeForSelectionAction() );
		} ) );
	}

	private Task RestoreDirectoryCoreAsync( bool withSubdirectories )
		=> GuardAsync( "Restore", () => RunSerializedOperationAsync( "Restore", async () => {
			if( await TryGetRemoteDirectoryAsync() is { } dir ) {
				await RunTrackedSerializedAsync(
					"Restore",
					token => _workflow.RestoreDeletedInDirectoryAsync( dir.DirectoryId, withSubdirectories, token ),
					suspendWatcher: true,
					refresh: FileManagerRefresh.All,
					successMessage: "Completed!" );
			}
		} ) );

	private Task OpenSelectedCoreAsync( EntryOpenMode mode )
	{
		EntryRow[] targets = [ .. SelectedEntries.Where( e => mode switch
		{
			EntryOpenMode.LatestRemote => EntryActionRules.IsOpenLatestRemoteEligible( e ),
			EntryOpenMode.LatestLocal => EntryActionRules.IsOpenLatestLocalEligible( e ),
			_ => EntryActionRules.IsOpenEligible( e ),
		} ) ];
		if( targets.Length == 0 )
			return Task.CompletedTask;

		string opName = mode == EntryOpenMode.LatestRemote ? "Preview Latest Remote" : "Open";
		return GuardAsync( "Open", () => RunSerializedOperationAsync( opName, async () => {
			IReadOnlyList<string> errors = await Task.Run(
				() => _files.OpenEntriesAsync( targets, mode, _pageCancellation.Token ),
				_pageCancellation.Token );
			if( errors.Count > 0 )
				await Dialogs.ShowMessageAsync( string.Join( Environment.NewLine, errors ) );
		} ) );
	}

	[RelayCommand( CanExecute = nameof( CanRunRemoteDirectoryOp ) )]
	private Task GetLatestDirectoryAsync() => RunGetLatestOnDirectoryAsync( withSubdirectories: true );

	[RelayCommand( CanExecute = nameof( CanRunRemoteDirectoryOp ) )]
	private Task GetLatestDirectoryTopAsync() => RunGetLatestOnDirectoryAsync( withSubdirectories: false );

	[RelayCommand( CanExecute = nameof( CanRunRemoteDirectoryOp ) )]
	private Task CheckoutDirectoryAsync() => CheckoutDirectoryCoreAsync( checkout: true );

	[RelayCommand( CanExecute = nameof( CanRunRemoteDirectoryOp ) )]
	private Task UndoCheckoutDirectoryAsync() => CheckoutDirectoryCoreAsync( checkout: false );

	[RelayCommand( CanExecute = nameof( CanRunRemoteDirectoryOp ) )]
	private Task LogicalDeleteDirectoryAsync() => GuardAsync( "Logical delete directory", () => RunSerializedOperationAsync( "Logical Delete", async () => {
		if( await TryGetRemoteDirectoryEntryIdsAsync() is { } target ) {
			PromptSpec prompt = ActionRules.BuildLogicalDeleteDirectoryPrompt( target.Dir.Name, target.EntryIds.Count );
			await ConfirmLogicalDeleteAsync( target.EntryIds, prompt );
		}
	} ) );

	[RelayCommand( CanExecute = nameof( CanRunRemoteDirectoryOp ) )]
	private Task RestoreDirectoryAsync() => RestoreDirectoryCoreAsync( withSubdirectories: false );

	[RelayCommand( CanExecute = nameof( CanRunRemoteDirectoryOp ) )]
	private Task RestoreDirectoryRecursiveAsync() => RestoreDirectoryCoreAsync( withSubdirectories: true );

	[RelayCommand( CanExecute = nameof( CanRunLocalDirectoryOp ) )]
	private Task CommitDirectoryAsync()
		=> SelectedDirectory is null || SelectedDirectory.IsRemoteOnly || string.IsNullOrWhiteSpace( SelectedLocalDirectory )
			? Task.CompletedTask
			: CommitCoreAsync( token => _workflow.CollectFolderCommitFilesAsync( SelectedLocalDirectory!, token ), FileManagerRefresh.All );

	[RelayCommand( CanExecute = nameof( CanRunLocalDirectoryOp ) )]
	private Task OpenDirectoryAsync()
	{
		string? localDirectory = SelectedLocalDirectory;
		return string.IsNullOrWhiteSpace( localDirectory )
			? Task.CompletedTask
			: GuardAsync( "Open folder", () => RunSerializedOperationAsync(
				"Open Directory",
				async () => {
					if( !await Task.Run( () => _files.OpenFolder( localDirectory ) ) ) {
						string message = $"Could not open folder '{localDirectory}'.";
						Reporter.Log( StatusMessage.ERROR, message );
						await Dialogs.ShowMessageAsync( message, "Open Failed", MessageBoxButtons.OK, MessageBoxIcon.Error );
					}
				} ) );
	}

	[RelayCommand( CanExecute = nameof( CanLocalDeleteDirectory ) )]
	private Task LocalDeleteDirectoryAsync() => this.GuardAsync( "Delete local folder", () => this.RunSerializedOperationAsync( "Delete Local Directory", async () => {
		string? localDirectory = this.SelectedLocalDirectory;
		if( this.SelectedDirectory is null || this.SelectedDirectory.IsRemoteOnly || string.IsNullOrWhiteSpace( localDirectory )
			|| !PwaPaths.IsInsideDirectory( localDirectory, PwaPaths.Vault, allowRoot: false ) ) {
			return;
		}
		if( await Task.Run( () => _files.CountFiles( localDirectory ) ) is not int count )
			return;
		bool confirmed = await Dialogs.ConfirmAsync(
			$"Are you sure you want to delete this directory and ({count}) files inside?",
			"Delete Directory",
			MessageBoxIcon.Warning );
		if( !confirmed )
			return;

		using( _localFiles.Suspend() )
			await Task.Run( () => _files.DeleteDirectory( localDirectory ) );

		if( await Task.Run( () => Directory.Exists( localDirectory ) ) ) {
			Reporter.Log(
				StatusMessage.ERROR,
				$"Could not delete local folder '{localDirectory}'. Some files may be locked or lack permissions." );
			RefreshOrMarkStale( FileManagerRefresh.All );
			await Dialogs.ShowMessageAsync(
				$"Could not completely delete '{localDirectory}'. One or more files may be open or read-only.",
				"Delete Failed", MessageBoxButtons.OK, MessageBoxIcon.Error );
			return;
		}
		if( !IsDisposed )
			await ApplyLocalChangesAsync( [ new( localDirectory, LocalChangeKind.Deleted, IsDirectory: true ) ] );
		else
			_state.MarkStale( FileManagerRefresh.All );
	} ) );

	[RelayCommand( CanExecute = nameof( CanGetLatestSelected ) )]
	private Task GetLatestSelectedAsync()
		=> RemoteIds( SelectedEntries.Where( EntryActionRules.IsDownloadEligible ) ) is { Length: > 0 } ids
			? RunTrackedSerializedAsync(
				"Get Latest",
				token => _workflow.GetLatestAsync( ids, token ),
				suspendWatcher: true,
				refresh: FileManagerRefresh.All )
			: Task.CompletedTask;

	[RelayCommand( CanExecute = nameof( CanCheckoutSelected ) )]
	private Task CheckoutSelectedAsync() => CheckoutSelectedCoreAsync( checkout: true );

	[RelayCommand( CanExecute = nameof( CanUndoCheckoutSelected ) )]
	private Task UndoCheckoutSelectedAsync() => CheckoutSelectedCoreAsync( checkout: false );

	[RelayCommand( CanExecute = nameof( CanLogicalDeleteSelected ) )]
	private Task LogicalDeleteSelectedAsync() => GuardAsync( "Logical delete selected", () => RunSerializedOperationAsync( "Logical Delete", async () => {
		if( RemoteIds( SelectedEntries.Where( EntryActionRules.IsLogicalDeleteEligible ) ) is { Length: > 0 } ids )
			await ConfirmLogicalDeleteAsync( ids, ActionRules.BuildLogicalDeleteSelectedPrompt( ids.Length ) );
	} ) );

	[RelayCommand( CanExecute = nameof( CanCommitSelected ) )]
	private Task CommitSelectedAsync()
	{
		int currentUserId = OdooDefaults.Instance.OdooId;
		EntryRow[] eligible = [ .. SelectedEntries.Where( e => EntryActionRules.IsCommitEligible( e, currentUserId ) ) ];
		return eligible.Length == 0
			? Task.CompletedTask
			: CommitCoreAsync(
				token => _workflow.CollectCommitFilesAsync( eligible, token ),
				ActionRules.RefreshScopeForSelectionAction() );
	}

	[RelayCommand( CanExecute = nameof( CanUseSavedDownload ) )]
	private Task ResumeSavedDownloadAsync() => RunTrackedSerializedAsync( "Resume Download", async token => {
		await _workflow.ResumeDownloadAsync( token );
		if( !IsDisposed )
			RefreshResumableDownload();
	}, refresh: FileManagerRefresh.All );

	[RelayCommand( CanExecute = nameof( CanUseSavedDownload ) )]
	private Task ClearSavedDownloadAsync() => GuardAsync( "Clear saved download", () => RunSerializedOperationAsync( "Clear Saved Download", async () => {
		await Task.Run( _workflow.ClearResumableDownload );
		if( !IsDisposed )
			RefreshResumableDownload();
	} ) );

	[RelayCommand( CanExecute = nameof( CanOpenSelected ) )]
	private Task OpenSelectedAsync() => OpenSelectedCoreAsync( EntryOpenMode.Open );

	[RelayCommand( CanExecute = nameof( CanOpenSelectedLatestRemote ) )]
	private Task OpenSelectedLatestRemoteAsync() => OpenSelectedCoreAsync( EntryOpenMode.LatestRemote );

	[RelayCommand( CanExecute = nameof( CanOpenSelectedLatestLocal ) )]
	private Task OpenSelectedLatestLocalAsync() => OpenSelectedCoreAsync( EntryOpenMode.LatestLocal );

	[RelayCommand( CanExecute = nameof( CanShowInGraph ) )]
	private Task ShowSelectedInGraphAsync() => GuardAsync( "Show in Dependency Graph", async () => {
		if( !await EnsureNotLockedAsync( "Show in Dependency Graph" ) )
			return;
		int[] ids = RemoteIds( SelectedEntries.Where( EntryActionRules.IsShowInGraphEligible ) );
		if( ids.Length == 0 ) {
			await Dialogs.ShowMessageAsync( "Only files on the server have a dependency graph. Commit the selected files first." );
			return;
		}
		_state.PendingGraphRoots = ids;
		GraphRequested?.Invoke();
	} );

	[RelayCommand( CanExecute = nameof( CanCopySelectedRelativePath ) )]
	private void CopySelectedRelativePath() => CopySelectedEntryPaths( absolute: false );

	[RelayCommand( CanExecute = nameof( CanCopySelectedAbsolutePath ) )]
	private void CopySelectedAbsolutePath() => CopySelectedEntryPaths( absolute: true );

	private void CopySelectedEntryPaths( bool absolute )
	{
		if( IsOperationBusy )
			return;
		string? text = PathCopyRules.FormatEntryPaths( SelectedEntries, absolute, LastSelectedNodePath );
		if( !string.IsNullOrWhiteSpace( text ) )
			ClipboardHelper.TrySetText( text, "FileManager" );
	}

	[RelayCommand( CanExecute = nameof( CanOpenSelectedFolders ) )]
	private Task OpenSelectedFoldersAsync()
	{
		EntryRow[] targets = [ .. SelectedEntries.Where( EntryActionRules.IsOpenContainingFolderEligible ) ];
		return targets.Length == 0
			? Task.CompletedTask
			: GuardAsync( "Open containing folder", () => RunSerializedOperationAsync(
				"Open Containing Folder",
				async () => {
					IReadOnlyList<string> errors = await Task.Run( () => _files.OpenContainingFolders( targets ) );
					if( errors.Count > 0 ) {
						string message = string.Join( Environment.NewLine, errors );
						Reporter.Log( StatusMessage.ERROR, message );
						await Dialogs.ShowMessageAsync( message, "Open Failed", MessageBoxButtons.OK, MessageBoxIcon.Error );
					}
				} ) );
	}

	[RelayCommand( CanExecute = nameof( CanLocalDeleteSelected ) )]
	private Task LocalDeleteSelectedAsync() => GuardAsync( "Delete local files", () => RunSerializedOperationAsync( "Delete Local Files", async () => {
		string? localDirectory = SelectedLocalDirectory;
		EntryRow[] targets = [ .. SelectedEntries.Where( EntryActionRules.IsLocalDeleteEligible ) ];
		if( string.IsNullOrWhiteSpace( localDirectory )
			|| !PwaPaths.IsInsideDirectory( localDirectory, PwaPaths.Vault, allowRoot: true )
			|| targets.Length == 0 )
			return;
		List<FileInfo> foundFiles = await Task.Run( () => _files.FindLocalFiles( localDirectory, targets ) );
		if( foundFiles.Count == 0 )
			return;

		string message = foundFiles.Count > 10
			? $"Are you sure you want to delete ({foundFiles.Count}) files?"
			: "Are you sure you want to delete these files?\n"
				+ string.Join( Environment.NewLine, foundFiles.Select( static f => f.FullName ) );
		if( !await Dialogs.ConfirmAsync( message, "Delete Files", MessageBoxIcon.Warning ) )
			return;

		string[] targetPaths = [ .. foundFiles.Select( static f => f.FullName ) ];
		using( _localFiles.Suspend() )
			await Task.Run( () => _files.DeleteFiles( foundFiles ) );

		IReadOnlyList<string> remaining = await Task.Run( () => ActionRules.FindRemainingFiles( targetPaths ) );
		if( remaining.Count > 0 ) {
			string failedList = string.Join( Environment.NewLine, remaining.Take( 6 ) );
			Reporter.Log( StatusMessage.ERROR, $"Failed to delete {remaining.Count} local file(s): {failedList}" );
		}
		RefreshOrMarkStale( FileManagerRefresh.Entries );
		if( remaining.Count > 0 ) {
			string preview = string.Join( Environment.NewLine, remaining.Take( 6 ) );
			string suffix = remaining.Count > 6 ? $"{Environment.NewLine}…and {remaining.Count - 6} more" : string.Empty;
			await Dialogs.ShowMessageAsync(
				$"Could not delete {remaining.Count} file(s):\n{preview}{suffix}",
				"Delete Failed",
				MessageBoxButtons.OK,
				MessageBoxIcon.Error );
		}
	} ) );

	[RelayCommand( CanExecute = nameof( CanPermanentDeleteSelected ) )]
	private Task PermanentDeleteSelectedAsync() => GuardAsync( "Permanent delete", () => RunSerializedOperationAsync( "Permanent Delete", async () => {
		if( !await _workflow.IsCurrentUserPdmAdminAsync( _pageCancellation.Token ) ) {
			await Dialogs.ShowMessageAsync(
				"Permanent delete requires PDM Administrator permissions.",
				"Permission Denied",
				MessageBoxButtons.OK,
				MessageBoxIcon.Warning );
			return;
		}
		IReadOnlyList<int> ids = RemoteIds( SelectedEntries.Where( EntryActionRules.IsPermanentDeleteEligible ) );
		if( ids.Count == 0 ) {
			await Dialogs.ShowMessageAsync( "No entries to delete." );
			return;
		}
		bool confirmed = await Dialogs.ConfirmAsync(
			$"Permanently delete {ids.Count} entries from the database?\n"
			+ "This will permanently delete all versions, properties, and relationships.",
			"Permanent Delete",
			MessageBoxIcon.Warning );
		if( !confirmed )
			return;

		bool deleted = false;
		await RunTrackedSerializedAsync(
			"Permanent Delete",
			async token => {
				deleted = await _workflow.PermanentDeleteAsync( ids, token );
				if( deleted )
					RefreshOrMarkStale( FileManagerRefresh.All );
			},
			buildOutcome: ( cancelled, _ ) =>
				ActionRules.BuildPermanentDeleteErrorMessage( cancelled, deleted ) is { } errMsg
					? (errMsg, "Error", MessageBoxIcon.Error)
					: deleted
						? ("Completed!", null, MessageBoxIcon.Information)
						: null );
	} ) );

	[RelayCommand( CanExecute = nameof( CanUploadPreview ) )]
	private Task UploadPreviewImageAsync() => GuardAsync( "Upload preview image", UploadPreviewImageCoreAsync );

	private Task WithHistoryVersionAsync( string operationName, Func<HpVersion, Task> act )
		=> GuardAsync( "Version history", () => RunSerializedOperationAsync( operationName, async () => {
			if( SelectedHistory?.Version is not > 0 )
				return;
			if( await _files.GetVersionAsync( SelectedHistory.Version ) is { } version ) {
				await act( version );
			} else {
				string message = $"Could not load version {SelectedHistory.Version}.";
				Reporter.Log( StatusMessage.ERROR, message );
				await Dialogs.ShowMessageAsync( message, "Version Unavailable", MessageBoxButtons.OK, MessageBoxIcon.Error );
			}
		} ) );

	private Task RunHistoryActionAsync( HpVersion version, bool toTemp, bool open )
	{
		string? failure = null;
		return RunTrackedSerializedAsync(
			open ? "Open Version" : "Download Version",
			async token => {
				Result<string> download = await Task.Run( () => _files.DownloadVersionAsync( version, toTemp, token ), token );
				if( !download.Ok || string.IsNullOrWhiteSpace( download.Value ) ) {
					failure = download.Error ?? $"Could not download version '{version.name}'.";
					Reporter.Log( StatusMessage.ERROR, failure );
					return;
				}
				if( open ) {
					string allowedRoot = toTemp ? PdmConstants.TemporaryPath : PwaPaths.Vault;
					string folder = download.Value;
					string? targetPath = LocalFileWriter.IsSingleSafeFileName( version.name )
						&& Path.IsPathFullyQualified( folder )
						&& PwaPaths.IsInsideDirectory( folder, allowedRoot, allowRoot: true )
						&& PwaPaths.ResolveInsideRoot( folder, version.name, allowRoot: false ) is { } resolved
						&& PwaPaths.IsInsideDirectory( resolved, allowedRoot, allowRoot: false )
						? resolved
						: null;
					if( targetPath is null ) {
						failure = $"Refused opening '{version.name}' outside allowed directory.";
						Reporter.Log( StatusMessage.ERROR, failure );
						return;
					}
					if( !await Task.Run( () => _files.OpenFile( targetPath ), token ) ) {
						failure = $"Could not open '{version.name}'.";
						Reporter.Log( StatusMessage.ERROR, failure );
					}
				}
			},
			suspendWatcher: true,
			refresh: toTemp ? FileManagerRefresh.None : FileManagerRefresh.Entries,
			buildOutcome: ( cancelled, hasErrors ) =>
				failure is not null
					? (failure, open ? "Open Failed" : "Download Failed", MessageBoxIcon.Error)
					: ActionRules.BuildOperationOutcomeMessage( cancelled, hasErrors, string.Empty ) is { Length: > 0 } msg
						? (msg, "Status", MessageBoxIcon.Information)
						: null );
	}

	private async Task RunHistoryOverwriteAsync( HpVersion version, bool open )
	{
		bool conflict = await _files.HasConflictingLocalCopyAsync( version, _pageCancellation.Token );
		string actionSuffix = open ? " and open" : string.Empty;
		if( conflict && !await Dialogs.ConfirmAsync(
			$"A different local copy of '{version.name}' exists. Overwrite it with version {version.id}{actionSuffix}?",
			"Overwrite Local File", MessageBoxIcon.Warning ) )
			return;
		await RunHistoryActionAsync( version, toTemp: false, open );
	}

	private async Task MoveHistoryCoreAsync( HpVersion version, bool toTemp )
	{
		Result<VersionMovePlan> moveResult = await Task.Run( () => _files.PlanMove( version, toTemp ), _pageCancellation.Token );
		if( !moveResult.Ok || moveResult.Value is not { } plan ) {
			string err = moveResult.Error ?? $"Could not plan move for '{version.name}'.";
			Reporter.Log( StatusMessage.ERROR, err );
			await Dialogs.ShowMessageAsync( err, "Move Failed", MessageBoxButtons.OK, MessageBoxIcon.Error );
			return;
		}
		(bool fromExists, bool toExists) = await Task.Run(
			() => (plan.From.Exists, plan.To.Exists), _pageCancellation.Token );

		string target = toTemp ? "temporary" : "current";
		string prefix = fromExists ? string.Empty : $"File doesn't exist in {plan.From.DirectoryName}.\n";
		string verb = fromExists ? "move" : "download";
		string overwriteNote = toExists ? " and overwrite that version" : string.Empty;
		string message = $"{prefix}Would you like to {verb} this version to {target}{overwriteNote}?";
		string caption = ( fromExists ? "Move" : "Download" ) + ( toExists ? " & Overwrite" : string.Empty );

		if( await Dialogs.ConfirmAsync( message, caption, toExists ? MessageBoxIcon.Warning : MessageBoxIcon.Question ) ) {
			string? failure = null;
			await RunTrackedSerializedAsync(
				"Move Version",
				async token => {
					Result<bool> res = await Task.Run( () => _files.ExecuteMoveAsync( version, plan, token ), token );
					if( !res.Ok || !res.Value ) {
						failure = res.Error ?? $"Could not move '{version.name}'.";
						Reporter.Log( StatusMessage.ERROR, failure );
					}
				},
				suspendWatcher: true,
				refresh: FileManagerRefresh.Entries,
				buildOutcome: ( cancelled, hasErrors ) =>
					failure is not null
						? (failure, "Move Failed", MessageBoxIcon.Error)
						: ActionRules.BuildOperationOutcomeMessage( cancelled, hasErrors, string.Empty ) is { Length: > 0 } msg
							? (msg, "Status", MessageBoxIcon.Information)
							: null );
		}
	}

	[RelayCommand( CanExecute = nameof( CanRunHistoryAction ) )]
	private Task DownloadHistoryAsync() => WithHistoryVersionAsync( "Download Version", async version => {
		if( !await _files.HasConflictingLocalCopyAsync( version, _pageCancellation.Token ) ) {
			await RunHistoryActionAsync( version, toTemp: false, open: false );
			return;
		}
		DialogResult answer = await Dialogs.ShowMessageAsync(
			"File exists as a different version.\nRetry:\tDownload to Temporary Folder\nIgnore:\tOverwrite current version\nAbort:\tCancel",
			"File Version Conflict", MessageBoxButtons.AbortRetryIgnore, MessageBoxIcon.Warning );
		if( answer is DialogResult.Retry or DialogResult.Ignore )
			await RunHistoryActionAsync( version, toTemp: answer is DialogResult.Retry, open: false );
	} );

	[RelayCommand( CanExecute = nameof( CanRunHistoryAction ) )]
	private Task DownloadHistoryToTempAsync() => WithHistoryVersionAsync( "Download Version", v => RunHistoryActionAsync( v, toTemp: true, open: false ) );

	[RelayCommand( CanExecute = nameof( CanRunHistoryAction ) )]
	private Task DownloadHistoryOverwriteAsync() => WithHistoryVersionAsync( "Download Version", v => RunHistoryOverwriteAsync( v, open: false ) );

	[RelayCommand( CanExecute = nameof( CanRunHistoryAction ) )]
	private Task OpenHistoryFromTempAsync() => WithHistoryVersionAsync( "Open Version", v => RunHistoryActionAsync( v, toTemp: true, open: true ) );

	[RelayCommand( CanExecute = nameof( CanRunHistoryAction ) )]
	private Task OpenHistoryOverwriteAsync() => WithHistoryVersionAsync( "Open Version", v => RunHistoryOverwriteAsync( v, open: true ) );

	[RelayCommand( CanExecute = nameof( CanRunHistoryAction ) )]
	private Task MoveHistoryToTempAsync() => WithHistoryVersionAsync( "Move Version", v => MoveHistoryCoreAsync( v, toTemp: true ) );

	[RelayCommand( CanExecute = nameof( CanRunHistoryAction ) )]
	private Task MoveHistoryToWorkingAsync() => WithHistoryVersionAsync( "Move Version", v => MoveHistoryCoreAsync( v, toTemp: false ) );

	[RelayCommand( CanExecute = nameof( CanRunHistoryAction ) )]
	private Task DownloadHistoryWithDependenciesAsync()
		=> GuardAsync( "Download version with dependencies", () => RunSerializedOperationAsync( "Download Version", async () => {
			if( SelectedHistory is not { Version: > 0 } row )
				return;
			if( await _workflow.PlanVersionDownloadAsync( row.Version, _pageCancellation.Token ) is not { } plan )
				return;

			HpVersion v = plan.Version;
			string intro = plan.IsLatest
				? "You are trying to download the latest version and dependencies. Continue?"
				: "You are trying to download a previous version and dependencies. Continue?";
			string message = $"{intro}\nVersion IDs: {string.Join( ", ", plan.VersionIds )}\nversion:\n"
				+ $"\tName = {v.name}\n\tID = {v.id}\n\tSize = {v.file_size}\n\tChecksum = {v.checksum}\n"
				+ $"\tMod Date = {v.file_modify_stamp}\n\tWin DL Path = {v.WinPathway}";

			DialogResult choice = await Dialogs.ShowMessageAsync( message, "Version Download", MessageBoxButtons.YesNoCancel );
			if( choice != DialogResult.Yes )
				return;

			IReadOnlyList<int> failed = [];
			await RunTrackedSerializedAsync(
				"Download Version",
				async token => failed = await _workflow.DownloadVersionsAsync( plan.VersionIds, token ),
				suspendWatcher: true,
				refresh: FileManagerRefresh.All );
			if( failed.Count > 0 )
				await Dialogs.ShowMessageAsync( $"Failed to download version IDs: {string.Join( ", ", failed )}" );
		} ) );
}