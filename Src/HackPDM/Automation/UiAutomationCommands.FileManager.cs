using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;

using HackPDM.Core.Automation;
using HackPDM.Core.Odoo;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.FileManager;
using HackPDM.Shell;

namespace HackPDM.Automation;

internal static partial class UiAutomationCommands
{
	private static HackFileManagerView RequireFileManager()
		=> HackApp.HomePage?.ContentFrame.Content as HackFileManagerView
			?? throw new AutomationException( AutomationErrorCodes.NotFound, "the file manager is not open; call nav.go {page: HackFileManager} (requires login)" );

	private static readonly string[] FileManagerActions = typeof( HackFileManagerViewModel )
		.GetProperties( BindingFlags.Public | BindingFlags.Instance )
		.Where( p => typeof( ICommand ).IsAssignableFrom( p.PropertyType ) )
		.Select( p => p.Name.EndsWith( "Command", StringComparison.Ordinal ) ? p.Name[ ..^"Command".Length ] : p.Name )
		.OrderBy( n => n, StringComparer.Ordinal )
		.ToArray();

	private static void RegisterFileManager( AutomationRegistry r )
	{
		r.Register(
			"file_manager.state",
			"File manager state",
			"What the file manager shows: selected folder, loading flags, counts, the selected entries, the open detail tab, grouping/sort, and the first rows of the entry list.",
			s => s.Integer( "rows", "How many entry rows to include", @default: 50, minimum: 0, maximum: 5000 ),
			UiRead,
			( a, _, token ) => UiThread.RunAsync<object?>( () =>
			{
				HackFileManagerViewModel vm = RequireFileManager().ViewModel;
				int rows = a.Int( "rows", 50 );
				return (object)new
				{
					selectedDirectory = vm.SelectedDirectory,
					vm.IsTreeLoaded,
					vm.IsTreeLoading,
					vm.IsListLoaded,
					vm.IsEntriesLoading,
					vm.EntriesLoadingStatus,
					vm.IsEmptyDirectory,
					labels = new[] { vm.EntriesLabel, vm.EntriesLabelLocal, vm.EntriesLabelRemote, vm.EntriesLabelModified },
					vm.SelectionLabel,
					vm.ShowInactive,
					vm.IsGroupingEnabled,
					vm.GroupField,
					sort = vm.EntrySort is { } sort ? new { sort.Field, sort.Descending } : null,
					vm.SelectedDetailTab,
					vm.HasResumableDownload,
					vm.IsOperationBusy,
					vm.ActiveOperationName,
					selectedEntries = vm.SelectedEntries.Select( CoreAutomationCommands.EntryToJson ).ToList(),
					entryCount = vm.Entries.Count,
					entries = vm.Entries.Take( rows ).Select( CoreAutomationCommands.EntryToJson ).ToList(),
					localChanges = vm.LocalChangesCount,
					remoteChanges = vm.RemoteChangesCount,
				};
			}, token ) );

		r.Register(
			"file_manager.open_folder",
			"Open a folder in the file manager",
			"Navigates to the file manager and selects a folder (and optionally a file in it), like Locate in File Manager. "
				+ "Give 'path' relative to the vault root ('/'-separated, without the root folder name), or 'directory_id'. Waits until the list has loaded.",
			s => s.String( "path", "Folder path below the vault root, e.g. 'Projects/Bracket'" )
				.Integer( "directory_id", "hp.directory id (alternative to path)" )
				.String( "file_name", "Also select this file in the folder" )
				.Integer( "timeout_ms", "Maximum wait for the list", @default: 60_000, minimum: 0, maximum: 600_000 ),
			UiChange | AutomationHints.RequiresLogin,
			async ( a, _, token ) =>
			{
				TimeSpan timeout = TimeSpan.FromMilliseconds( a.Int( "timeout_ms", 60_000 ) );
				long startTick = Environment.TickCount64;
				TimeSpan Remaining()
				{
					long remaining = (long)timeout.TotalMilliseconds - ( Environment.TickCount64 - startTick );
					return remaining > 0 ? TimeSpan.FromMilliseconds( remaining ) : TimeSpan.Zero;
				}

				IReadOnlyList<string> segments = a.Int( "directory_id" ) is int dirId
					? await SegmentsOfDirectoryAsync( dirId, token )
					: ( a.String( "path" ) ?? "" ).Split( [ '/', '\\' ], StringSplitOptions.RemoveEmptyEntries );
				string? fileName = a.String( "file_name" );
				string expectedTreePath = PwaPaths.ToServerName( segments );

				// Navigate to HackFileManager and wait until the view and folder tree are loaded
				// so ViewModel.LocateRequested is subscribed and AppComposition.LocateInFileManagerAsync returns the real task.
				bool onFileManager = await UiThread.RunAsync( () => HackApp.HomePage?.ContentFrame.Content is HackFileManagerView, token );
				if( !onFileManager )
					await UiThread.RunAsync( () => AppComposition.Navigation.NavigateTo( NavigatePageMenu.HackFileManager ), token );

				bool treeReady = await UiThread.WaitUntilAsync( () =>
				{
					object? content = HackApp.HomePage?.ContentFrame.Content;
					if( content is NotLoggedInView )
						throw new AutomationException( AutomationErrorCodes.NotLoggedIn, "not signed in to Odoo; call session.login first" );
					return content is HackFileManagerView view && view.ViewModel.IsTreeLoaded && !view.ViewModel.IsTreeLoading;
				}, Remaining(), token );
				if( !treeReady )
					throw new TimeoutException( $"timed out waiting for file manager tree to load ({timeout.TotalMilliseconds:0} ms)" );

				Task located = await UiThread.RunAsync( () =>
				{
					using IDisposable _ = AutomationDialogScope.Begin( AutomationDialogMode.AutoOk );
					return AppComposition.LocateInFileManagerAsync( segments, fileName, notifyOnFailure: false );
				}, token );
				await located.WaitAsync( Remaining(), token );

				bool loaded = await UiThread.WaitUntilAsync( () =>
				{
					object? content = HackApp.HomePage?.ContentFrame.Content;
					if( content is NotLoggedInView )
						throw new AutomationException( AutomationErrorCodes.NotLoggedIn, "not signed in to Odoo; call session.login first" );
					if( content is not HackFileManagerView view )
						return false;
					if( view.TreeSelectionTask is { IsCompleted: false } )
						return false;
					return view.ViewModel.IsListLoaded && !view.ViewModel.IsEntriesLoading;
				}, Remaining(), token );
				if( !loaded )
					throw new TimeoutException( $"timed out waiting for folder '{expectedTreePath}' entries to load ({timeout.TotalMilliseconds:0} ms)" );

				return await UiThread.RunAsync( async () =>
				{
					using IDisposable _ = AutomationDialogScope.Begin( AutomationDialogMode.AutoOk );
					HackFileManagerView view = RequireFileManager();
					HackFileManagerViewModel vm = view.ViewModel;
					if( vm.SelectedDirectory is not { } dir || !PwaPaths.SameTreePath( dir.TreePath, expectedTreePath ) )
					{
						throw new AutomationException(
							AutomationErrorCodes.NotFound,
							$"folder '{string.Join( '/', segments )}' was not found (selected: '{vm.SelectedDirectory?.TreePath ?? "<none>"}')" );
					}
					if( fileName is { Length: > 0 } )
					{
						if( !vm.SelectedEntries.Any( e => string.Equals( e.Name, fileName, StringComparison.OrdinalIgnoreCase ) ) )
						{
							EntryRow? match = vm.Entries.FirstOrDefault( e => string.Equals( e.Name, fileName, StringComparison.OrdinalIgnoreCase ) )
								?? throw new AutomationException( AutomationErrorCodes.NotFound, $"file '{fileName}' was not found in '{dir.TreePath}'" );
							await view.SelectEntriesForAutomationAsync( [ match ] );
						}
					}
					return (object)new
					{
						loaded = true,
						selectedDirectory = vm.SelectedDirectory,
						entryCount = vm.Entries.Count,
						selectedEntries = vm.SelectedEntries.Select( CoreAutomationCommands.EntryToJson ).ToList(),
					};
				}, token );
			} );

		r.Register(
			"file_manager.select_entries",
			"Select files",
			"Selects rows of the current folder's entry list by entry id and/or file name (replacing the selection), as if clicked, so file_manager.action and "
				+ "the selection-based commands act on them. Pass empty lists to clear the selection.",
			s => s.IntegerArray( "ids", "hp.entry ids" ).StringArray( "names", "File names (case-insensitive)" ),
			UiChange,
			async ( a, _, token ) =>
			{
				IReadOnlyList<int> ids = a.IntList( "ids" );
				HashSet<string> names = new( a.StringList( "names" ), StringComparer.OrdinalIgnoreCase );
				Task? pendingSelection = await UiThread.RunAsync( () => RequireFileManager().TreeSelectionTask, token );
				if( pendingSelection is { IsCompleted: false } )
					await pendingSelection.WaitAsync( TimeSpan.FromSeconds( 10 ), token );
				await UiThread.WaitUntilAsync( () =>
				{
					HackFileManagerView view = RequireFileManager();
					return view.TreeSelectionTask is not { IsCompleted: false }
						&& view.ViewModel.IsListLoaded
						&& !view.ViewModel.IsEntriesLoading;
				}, TimeSpan.FromSeconds( 10 ), token, pollMs: 25 );

				return await UiThread.RunAsync( async () =>
				{
					HackFileManagerView view = RequireFileManager();
					List<EntryRow> rows = view.ViewModel.Entries.Where( e => ( e.Id is int id && ids.Contains( id ) ) || ( e.Name is { } n && names.Contains( n ) ) ).ToList();
					List<string> missing = [ .. names.Where( n => !rows.Any( e => string.Equals( e.Name, n, StringComparison.OrdinalIgnoreCase ) ) ),
						.. ids.Where( i => !rows.Any( e => e.Id == i ) ).Select( i => $"#{i}" ) ];
					await view.SelectEntriesForAutomationAsync( rows );
					return (object)new { selected = rows.Select( CoreAutomationCommands.EntryToJson ).ToList(), missing };
				}, token );
			} );

		r.Register(
			"file_manager.action",
			"Run a file manager action",
			"Runs one of the file manager's commands (toolbar, folder and file context menus) on the current folder/selection, through the same code path as the UI. "
				+ "Actions ending in 'Selected' act on the selected rows (see file_manager.select_entries); 'Directory' ones on the selected folder; 'History' ones on the selected history row. "
				+ "Returns the outcome with status log lines and dialogs.",
			s => s.String( "action", "Command name", required: true, @enum: FileManagerActions )
				.Any( "parameter", "Command parameter, if it takes one" )
				.String( "dialogs", DialogsArgDescription, @default: "auto_ok", @enum: [ "auto_ok", "auto_accept", "auto_decline", "show" ] ),
			UiAct | AutomationHints.RequiresLogin | AutomationHints.OpenWorld,
			( a, ctx, token ) => RunInUiScopeAsync( a, ctx, token, () =>
			{
				RequireFileManager();
				JsonElement parameter = a.TryGet( "parameter", out JsonElement p ) ? p : default;
				return ViewModelAutomation.InvokeCommandAsync( ViewModelAutomation.Get( nameof( HackFileManagerViewModel ) ), a.RequiredString( "action" ), parameter, wait: true );
			} ) );

		r.Register(
			"file_manager.refresh",
			"Refresh the file manager",
			"Reloads the folder tree and the current folder's list from the server (the Refresh button).",
			null,
			UiChange | AutomationHints.OpenWorld,
			( _, _, token ) => UiThread.RunAsync( () =>
			{
				RequireFileManager().ViewModel.RefreshFromServer();
				return new { refreshing = true };
			}, token ) );
	}

	private static async Task<IReadOnlyList<string>> SegmentsOfDirectoryAsync( int directoryId, CancellationToken token )
	{
		Result<IReadOnlyList<OdooRow>> rows = await OdooRpc.ReadAsync( Core.Odoo.Models.HpDirectory.ModelName, [ directoryId ], [ "complete_name" ], token: token );
		string? complete = rows.Ok && rows.Value is [ var row, .. ] ? OdooValues.ReadString( row.GetValueOrDefault( "complete_name" ) ) : null;
		if( complete is null )
			throw new AutomationException( AutomationErrorCodes.NotFound, $"hp.directory {directoryId} not found{( rows.Ok ? "" : $": {rows.Error}" )}" );
		return PwaPaths.SegmentsBelowRoot( complete );
	}
}
