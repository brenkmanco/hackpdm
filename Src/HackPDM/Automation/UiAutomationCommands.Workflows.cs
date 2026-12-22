using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Automation;
using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.FileManager;
using HackPDM.Login;
using HackPDM.Shell;

namespace HackPDM.Automation;

internal static partial class UiAutomationCommands
{
	private const string ProfileBusyMessage = "ProfileManagerViewModel is busy (login or connection test already in progress)";
	private const long MaxProfileBytes = 64 * 1024;
	private static readonly SemaphoreSlim s_sessionGate = new( 1, 1 );

	private static readonly Dictionary<string, string[]> FileManagerActionPolicyMap = new( StringComparer.OrdinalIgnoreCase )
	{
		[ "RetryLoad" ] = [],
		[ "GroupBy" ] = [],
		[ "ShowSelectedInGraph" ] = [],
		[ "CopySelectedRelativePath" ] = [],
		[ "CopySelectedAbsolutePath" ] = [],
		[ "GetLatestDirectory" ] = [ "pdm.get_latest" ],
		[ "GetLatestDirectoryTop" ] = [ "pdm.get_latest" ],
		[ "GetLatestSelected" ] = [ "pdm.get_latest" ],
		[ "CheckoutDirectory" ] = [ "pdm.checkout" ],
		[ "CheckoutSelected" ] = [ "pdm.checkout" ],
		[ "UndoCheckoutDirectory" ] = [ "pdm.undo_checkout" ],
		[ "UndoCheckoutSelected" ] = [ "pdm.undo_checkout" ],
		[ "LogicalDeleteDirectory" ] = [ "pdm.delete" ],
		[ "LogicalDeleteSelected" ] = [ "pdm.delete" ],
		[ "LocalDeleteDirectory" ] = [ "pdm.delete", "files.delete" ],
		[ "LocalDeleteSelected" ] = [ "pdm.delete", "files.delete" ],
		[ "PermanentDeleteSelected" ] = [ "pdm.permanent_delete" ],
		[ "RestoreDirectory" ] = [ "pdm.restore" ],
		[ "RestoreDirectoryRecursive" ] = [ "pdm.restore" ],
		[ "CommitDirectory" ] = [ "pdm.commit" ],
		[ "CommitSelected" ] = [ "pdm.commit" ],
		[ "OpenDirectory" ] = [ "files.open_folder" ],
		[ "OpenSelectedFolders" ] = [ "files.open_folder" ],
		[ "OpenSelected" ] = [ "files.open" ],
		[ "OpenSelectedLatestRemote" ] = [ "files.open" ],
		[ "OpenSelectedLatestLocal" ] = [ "files.open" ],
		[ "ResumeSavedDownload" ] = [ "pdm.resume_download" ],
		[ "ClearSavedDownload" ] = [ "pdm.clear_resumable_download" ],
		[ "UploadPreviewImage" ] = [ "entries.upload_preview" ],
		[ "DownloadHistory" ] = [ "pdm.download_versions" ],
		[ "DownloadHistoryToTemp" ] = [ "pdm.download_versions" ],
		[ "DownloadHistoryOverwrite" ] = [ "pdm.download_versions" ],
		[ "DownloadHistoryWithDependencies" ] = [ "pdm.download_versions" ],
		[ "OpenHistoryFromTemp" ] = [ "pdm.download_versions", "files.open" ],
		[ "OpenHistoryOverwrite" ] = [ "pdm.download_versions", "files.open" ],
		[ "MoveHistoryToTemp" ] = [ "pdm.download_versions" ],
		[ "MoveHistoryToWorking" ] = [ "pdm.download_versions" ],
	};

	private static void CheckFileManagerActionPolicy( AutomationContext ctx, string action )
	{
		string normalized = NormalizeCommandName( action );
		if( !FileManagerActionPolicyMap.TryGetValue( normalized, out string[]? canonicalCommands ) )
			throw new AutomationException(
				AutomationErrorCodes.Disabled,
				$"file manager action '{action}' is not in the automation policy map" );
		if( IsDestructiveVmCommand( normalized ) ) {
			ctx.Registry.Policy.ThrowIfRefused(
				$"{nameof( HackFileManagerViewModel )}.{normalized}",
				isReadOnly: false,
				isDestructive: true,
				normalized );
		}
		CheckSemanticPolicy( ctx, canonicalCommands );
	}

	private static readonly string[] s_fileManagerActions = ViewModelAutomation
		.CommandProperties( typeof( HackFileManagerViewModel ) )
		.Select( static p => ViewModelAutomation.TrimCommandSuffix( p.Name ) )
		.ToArray();

	// ------------------------------------------------------------------ file manager

	private static HackFileManagerView RequireFileManager()
		=> HackApp.HomePage?.ContentFrame.Content as HackFileManagerView
			?? throw AutomationException.NotFound( "the file manager is not open; call nav.go {page: HackFileManager} (requires login)" );

	private static bool IsEntriesReady( HackFileManagerView view )
		=> view.TreeSelectionTask is not { IsCompleted: false }
			&& view.ViewModel.IsListLoaded
			&& !view.ViewModel.IsEntriesLoading;

	private static List<object> EntriesToJson( IEnumerable<EntryRow> rows )
		=> rows.Select( CoreAutomationCommands.EntryToJson ).ToList();

	private static void RegisterFileManager( AutomationRegistry r )
	{
		CommandGroup fm = r.Group( "file_manager", UiChange );

		fm.AddUi( "state", "File manager state",
			"What the file manager shows: selected folder, loading flags, counts, the selected entries, the open detail tab, grouping/sort, and the first rows of the entry list.",
			static s => s.Integer( "rows", "How many entry rows to include", @default: 50, minimum: 0, maximum: 5000 ),
			static ( a, _ ) =>
			{
				HackFileManagerViewModel vm = RequireFileManager().ViewModel;
				return new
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
					selectedEntries = EntriesToJson( vm.SelectedEntries ),
					entryCount = vm.Entries.Count,
					entries = EntriesToJson( vm.Entries.Take( a.Int( "rows", 50 ) ) ),
					localChanges = vm.LocalChangesCount,
					remoteChanges = vm.RemoteChangesCount,
				};
			}, UiRead );

		fm.Add( "open_folder", "Open a folder in the file manager",
			"Navigates to the file manager and selects a folder (and optionally a file in it), like Locate in File Manager. Give 'path' relative to the vault root ('/'-separated, without the root folder name), or 'directory_id'. Waits until the list has loaded.",
			static s => s.Path( "Folder path below the vault root, e.g. 'Projects/Bracket'" )
				.DirectoryId( "hp.directory id (alternative to path)" )
				.String( "file_name", "Also select this file in the folder" )
				.TimeoutMs( 60_000, "Maximum wait for the list", 0, 600_000 ),
			OpenFolderAsync, UiChange | AutomationHints.RequiresLogin );

		fm.Add( "select_entries", "Select files",
			"Selects rows of the current folder's entry list by entry id and/or file name (replacing the selection), as if clicked, so file_manager.action and the selection-based commands act on them. Pass empty lists to clear the selection.",
			static s => s.IntegerArray( "ids", "hp.entry ids" ).StringArray( "names", "File names (case-insensitive)" ),
			SelectEntriesAsync );

		fm.Add( "action", "Run a file manager action",
			"Runs one of the file manager's commands (toolbar, folder and file context menus) on the current folder/selection, through the same code path as the UI. Actions ending in 'Selected' act on the selected rows (see file_manager.select_entries); 'Directory' ones on the selected folder; 'History' ones on the selected history row. Returns the outcome with status log lines and dialogs.",
			static s => s.String( "action", "Command name", required: true, @enum: s_fileManagerActions )
				.Any( "parameter", "Command parameter, if it takes one" )
				.UiDialogs(),
			static ( a, ctx, token ) => {
				string action = a.RequiredString( "action" );
				CheckFileManagerActionPolicy( ctx, action );
				return RunVmMemberInScopeAsync( a, ctx, token, "file_manager.action", nameof( HackFileManagerViewModel ), action,
					vm => {
						RequireFileManager();
						return ViewModelAutomation.InvokeCommandAsync(
							vm, action, a.OptionalJson( "parameter" ), wait: true,
							ctx.Registry.Policy, a, "file_manager.action" );
					} );
			}, UiAct | AutomationHints.RequiresLogin | AutomationHints.OpenWorld );

		fm.AddUi( "refresh", "Refresh the file manager",
			"Reloads the folder tree and the current folder's list from the server (the Refresh button).",
			static ( _, _ ) =>
			{
				RequireFileManager().ViewModel.RefreshFromServer();
				return new { refreshing = true };
			}, UiChange | AutomationHints.OpenWorld );
	}

	private static async Task<object?> OpenFolderAsync( AutomationArgs a, AutomationContext _, CancellationToken token )
	{
		TimeSpan timeout = a.TimeSpanMs( "timeout_ms", 60_000 );
		long deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
		TimeSpan Remaining() => TimeSpan.FromMilliseconds( Math.Max( 0, deadline - Environment.TickCount64 ) );

		IReadOnlyList<string> segments = a.Int( "directory_id" ) is int dirId
			? await SegmentsOfDirectoryAsync( dirId, token )
			: a.PathSegments();
		string? fileName = a.String( "file_name" );
		string expectedTreePath = PwaPaths.ToServerName( segments );

		await EnsurePageAsync<HackFileManagerView>( NavigatePageMenu.HackFileManager, token );
		await WaitFileManagerOrThrowAsync(
			static v => v.ViewModel.IsTreeLoaded && !v.ViewModel.IsTreeLoading, Remaining(),
			$"timed out waiting for file manager tree to load ({timeout.TotalMilliseconds:0} ms)", token );

		await UiThread.RunAsync( async () =>
		{
			using IDisposable _ = AutomationDialogScope.Begin( AutomationDialogMode.AutoOk );
			await AppComposition.LocateInFileManagerAsync( segments, fileName, notifyOnFailure: false )
				.WaitAsync( Remaining(), token );
		}, token );

		await WaitFileManagerOrThrowAsync(
			IsEntriesReady, Remaining(),
			$"timed out waiting for folder '{expectedTreePath}' entries to load ({timeout.TotalMilliseconds:0} ms)", token );

		return await UiThread.RunAsync( async () =>
		{
			using IDisposable _ = AutomationDialogScope.Begin( AutomationDialogMode.AutoOk );
			HackFileManagerView view = RequireFileManager();
			HackFileManagerViewModel vm = view.ViewModel;
			if( vm.SelectedDirectory is not { } dir || !PwaPaths.SameTreePath( dir.TreePath, expectedTreePath ) )
			{
				throw AutomationException.NotFound(
					$"folder '{string.Join( '/', segments )}' was not found (selected: '{vm.SelectedDirectory?.TreePath ?? "<none>"}')" );
			}

			if( fileName is { Length: > 0 }
				&& !vm.SelectedEntries.Any( e => string.Equals( e.Name, fileName, StringComparison.OrdinalIgnoreCase ) ) )
			{
				EntryRow match = vm.Entries
					.FirstOrDefault( e => string.Equals( e.Name, fileName, StringComparison.OrdinalIgnoreCase ) )
					?? throw AutomationException.NotFound( $"file '{fileName}' was not found in '{dir.TreePath}'" );
				await view.SelectEntriesForAutomationAsync( [ match ] );
			}
			return (object)new
			{
				loaded = true,
				selectedDirectory = vm.SelectedDirectory,
				entryCount = vm.Entries.Count,
				selectedEntries = EntriesToJson( vm.SelectedEntries ),
			};
		}, token );
	}

	private static async Task<object?> SelectEntriesAsync( AutomationArgs a, AutomationContext _, CancellationToken token )
	{
		IReadOnlyList<int> ids = a.IntList( "ids" );
		HashSet<string> names = new( a.StringList( "names" ), StringComparer.OrdinalIgnoreCase );
		Task? pendingSelection = await UiThread.RunAsync<Task?>( () => RequireFileManager().TreeSelectionTask, token );
		if( pendingSelection is { IsCompleted: false } )
			await pendingSelection.WaitAsync( TimeSpan.FromSeconds( 10 ), token );
		await UiThread.WaitUntilAsync(
			() => IsEntriesReady( RequireFileManager() ), TimeSpan.FromSeconds( 10 ), token, pollMs: 25 );

		return await UiThread.RunAsync( async () =>
		{
			HackFileManagerView view = RequireFileManager();
			List<EntryRow> rows =
			[
				.. view.ViewModel.Entries.Where(
					e => ( e.Id is int id && ids.Contains( id ) ) || ( e.Name is { } n && names.Contains( n ) ) )
			];
			List<string> missing =
			[
				.. names.Where( n => !rows.Any( e => string.Equals( e.Name, n, StringComparison.OrdinalIgnoreCase ) ) ),
				.. ids.Where( i => !rows.Any( e => e.Id == i ) ).Select( static i => $"#{i}" ),
			];
			await view.SelectEntriesForAutomationAsync( rows );
			return (object)new { selected = EntriesToJson( rows ), missing };
		}, token );
	}

	private static async Task WaitFileManagerOrThrowAsync(
		Func<HackFileManagerView, bool> predicate, TimeSpan timeout, string timeoutMessage, CancellationToken token )
	{
		bool met = await UiThread.WaitUntilAsync( () =>
		{
			object? content = HackApp.HomePage?.ContentFrame.Content;
			if( content is NotLoggedInView )
				throw AutomationException.NotLoggedIn( "not signed in to Odoo; call session.login first" );
			return content is HackFileManagerView view && predicate( view );
		}, timeout, token );
		if( !met )
			throw new TimeoutException( timeoutMessage );
	}

	private static async Task<IReadOnlyList<string>> SegmentsOfDirectoryAsync( int directoryId, CancellationToken token )
	{
		Result<IReadOnlyList<OdooRow>> rows = await OdooRpc.ReadAsync(
			Core.Odoo.Models.HpDirectory.ModelName, [ directoryId ], [ "complete_name" ], token: token );
		string? complete = rows.Ok && rows.Value is [ OdooRow row, .. ]
			? OdooValues.ReadString( row.GetValueOrDefault( "complete_name" ) )
			: null;
		return complete is not null
			? PwaPaths.SegmentsBelowRoot( complete )
			: throw AutomationException.NotFound( $"hp.directory {directoryId} not found{( rows.Ok ? "" : $": {rows.Error}" )}" );
	}

	// ------------------------------------------------------------------ session

	private static void RegisterSession( AutomationRegistry r )
	{
		CommandGroup session = r.Group( "session", AutomationHints.RequiresUi );

		session.Add( "login", "Sign in to Odoo",
			"Signs in like the Profile Manager's 'Odoo Login' button (server check, metadata sync, client compatibility check). Connection fields that are passed replace the current ones for this run; omitted ones keep the saved profile values. Returns whether it succeeded and the login status messages.",
			static s => s.Strings( ("address", "Server host name or IP"), ("port", "Server port") )
				.Boolean( "https", "Use HTTPS" )
				.Strings(
					("database", "Odoo database"),
					("user", "Odoo login"),
					("password", "Odoo password or API key"),
					("vault_path", "Absolute local working folder") )
				.TimeoutMs( 120_000, "Maximum wait", 1000, 600_000 )
				.UiDialogs( withEnum: true ),
			static ( a, ctx, token ) =>
			{
				EnforceSessionVmPolicy( ctx.Registry.Policy, a, "session.login", "Login" );
				return LoginSessionWithGateAsync( a, ctx, token );
			},
			AutomationHints.RequiresUi | AutomationHints.OpenWorld );

		session.Add( "logout", "Sign out",
			"Signs out of the Odoo session (Profile Manager's Sign out).",
			static s => s.UiDialogs(),
			static ( a, ctx, token ) =>
			{
				EnforceSessionVmPolicy( ctx.Registry.Policy, a, "session.logout", "Logout" );
				return RunWithSessionGateAsync( "Sign Out", token, async () =>
				{
					await EnsureProfileManagerIdleAsync( navigate: true, "ProfileManagerViewModel is busy", token );
					object? outcome = await InvokeVmCommandInScopeAsync(
						a, ctx, token, "session.logout", nameof( ProfileManagerViewModel ), "Logout" );
					ctx.Emit( "session.changed", new { loggedIn = AppComposition.Session.IsLoggedIn } );
					return (object)new { loggedIn = AppComposition.Session.IsLoggedIn, outcome };
				} );
			}, UiChange | AutomationHints.Destructive );

		session.Add( "apply_profile", "Load a connection profile",
			"Applies a saved HackPDM profile JSON file from the allowed profile directory (server, database, user, vault path, optionally password) like Profile Manager's Load. Call session.login afterwards.",
			static s => s.Path( "Absolute path of the profile .json inside the allowed profile directory", required: true ),
			static ( a, _, token ) => RunWithSessionGateAsync(
				"Load Profile", token, () => ApplyProfileAsync( a.RequiredString( "path" ), token ) ),
			AutomationHints.RequiresUi | AutomationHints.Destructive );
	}

	private static void EnforceSessionVmPolicy(
		AutomationPolicy policy, AutomationArgs a, string outerCommand, string member )
	{
		bool isAutoAccept = AutomationPolicy.IsAutoAcceptDialogs( a );
		policy.ThrowIfVmMemberRefused(
			outerCommand, nameof( ProfileManagerViewModel ), member, isAutoAccept,
			outerCommand, isAutoAccept ? "dialogs.auto_accept" : null );
	}

	private static async Task<object?> LoginSessionWithGateAsync( AutomationArgs a, AutomationContext ctx, CancellationToken token )
	{
		AppComposition.OperationLock.ThrowIfLockedByOther( "Sign In" );
		await s_sessionGate.WaitAsync( token );
		bool releaseInFinally = true;
		bool stateMutated = false;
		bool loggedIn = false;
		bool vaultChanged = false;
		Task<object?>? loginTask = null;
		List<KeyValuePair<string, object?>> persistBatch = new( 5 );
		string? prevAddress = null, prevPort = null, prevDb = null, prevUrl = null, prevUser = null, prevPass = null;
		bool prevUseHttps = true;
		string prevVault = "";
		string? effectiveVault = null;

		async Task RestoreIfNotLoggedInAsync()
		{
			bool nowLoggedIn = AppComposition.Session.IsLoggedIn && OdooDefaults.Instance.OdooId > 0;
			if( nowLoggedIn || !stateMutated )
				return;
			await Task.Run( () =>
			{
				OdooDefaults odoo = OdooDefaults.Instance;
				odoo.Connection.ApplyConnectionAndCredentials(
					prevAddress ?? "",
					prevPort ?? "",
					prevDb ?? "",
					prevUseHttps,
					credentialTarget: null,
					hasExplicitDedicatedTarget: false,
					username: prevUser,
					password: prevPass,
					persistBatch: null );
				if( string.IsNullOrEmpty( prevUser ) )
					odoo.OdooUser = prevUser;
				if( string.IsNullOrEmpty( prevPass ) )
					odoo.OdooPass = prevPass;
				odoo.OdooUrl = prevUrl;
				if( vaultChanged )
					HackDefaults.Instance.SetPwaPathCached( prevVault );
			} );
			if( vaultChanged )
				await AppComposition.OnVaultPathChangedAsync();
		}

		try
		{
			AppComposition.OperationLock.ThrowIfLockedByOther( "Sign In" );
			EnforceSessionVmPolicy( ctx.Registry.Policy, a, "session.login", "Login" );

			string? address = a.String( "address" );
			string? port = a.String( "port" );
			bool? https = a.Bool( "https" );
			string? db = a.String( "database" );
			string? user = a.String( "user" );
			string? pass = a.String( "password" );
			string? vault = a.String( "vault_path" );
			bool hasEndpoint = a.Has( "address" ) || a.Has( "port" ) || a.Has( "https" );
			bool hasDb = a.Has( "database" );
			bool hasUser = a.Has( "user" );
			bool hasPass = a.Has( "password" );
			bool hasVault = a.Has( "vault_path" );
			bool hasAnyOverride = hasEndpoint || hasDb || hasUser || hasPass || hasVault;

			if( ( hasEndpoint || hasDb || hasVault ) && !ctx.Registry.Policy.AllowDestructive ) {
				throw new AutomationException(
					AutomationErrorCodes.Disabled,
					"overriding address, port, https, database, or vault_path in session.login is disabled when destructive commands are disabled" );
			}

			EndpointValidationResult? validatedEndpoint = null;
			await Task.Run( () =>
			{
				OdooDefaults odoo = OdooDefaults.Instance;
				prevAddress = odoo.OdooAddress;
				prevPort = odoo.OdooPort;
				prevDb = odoo.OdooDb;
				prevUseHttps = odoo.OdooUseHttps;
				prevUrl = odoo.OdooUrl;
				prevUser = odoo.OdooUser;
				prevPass = odoo.OdooPass;
				prevVault = HackDefaults.Instance.PwaPathAbsolute;

				if( hasEndpoint ) {
					string effAddress = address ?? prevAddress ?? "";
					string effPort = port ?? prevPort ?? "";
					bool effHttps = https ?? prevUseHttps;
					validatedEndpoint = OdooSettingsPolicy.ValidateAndNormalizeEndpoint( effAddress, effPort, effHttps );
					if( !validatedEndpoint.IsValid ) {
						throw AutomationException.Invalid(
							$"{validatedEndpoint.ErrorTitle}: {validatedEndpoint.ErrorMessage}" );
					}
				}

				string? nextUrl = validatedEndpoint?.BuiltUrl ?? prevUrl;
				string nextDb = hasDb ? db?.Trim() ?? "" : prevDb ?? "";
				string nextUser = hasUser ? user ?? "" : prevUser ?? "";
				bool identityChanged = !string.Equals( prevUrl, nextUrl, StringComparison.OrdinalIgnoreCase )
					|| !string.Equals( prevDb ?? "", nextDb, StringComparison.Ordinal )
					|| !string.Equals( prevUser ?? "", nextUser, StringComparison.Ordinal );
				if( identityChanged && string.IsNullOrEmpty( pass ) ) {
					throw AutomationException.Invalid(
						"changing server, database, or user in session.login requires 'password'" );
				}

				if( hasVault ) {
					if( string.IsNullOrWhiteSpace( vault )
						|| ShellLauncher.HasControlChars( vault )
						|| !HackSettingsPolicy.IsValidDirectoryPath( vault ) ) {
						throw AutomationException.Invalid( "invalid vault_path directory path" );
					}
					if( File.Exists( vault ) || PwaPaths.IsReparsePointOrSymlink( vault ) ) {
						throw AutomationException.Invalid( "vault_path cannot be a file, symlink, or reparse point" );
					}
					if( HackSettingsPolicy.ArePathsOverlapping( vault, PdmConstants.TemporaryPath ) ) {
						throw AutomationException.Invalid( "vault_path cannot overlap with TemporaryPath" );
					}
					if( HackSettingsPolicy.ArePathsOverlapping( vault, AppDataPaths.Config ) ) {
						throw AutomationException.Invalid( "vault_path cannot overlap with config directory" );
					}
					if( HackSettingsPolicy.ArePathsOverlapping( vault, AppDataPaths.Data ) ) {
						throw AutomationException.Invalid( "vault_path cannot overlap with data directory" );
					}
					effectiveVault = Path.GetFullPath( vault );
				}
			}, token );

			await EnsureProfileManagerIdleAsync( navigate: true, ProfileBusyMessage, token );
			using( AppComposition.OperationLock.AcquireOrThrow( "Sign In" ) ) {
				vaultChanged = await Task.Run( () =>
				{
					OdooDefaults odoo = OdooDefaults.Instance;
					if( hasAnyOverride ) {
						stateMutated = true;
						string? nextAddr = validatedEndpoint?.NormalizedAddress;
						string? nextPort = validatedEndpoint?.EffectivePort;
						bool? nextHttps = validatedEndpoint?.EffectiveUseHttps;
						string? nextDb = hasDb ? db?.Trim() ?? "" : null;

						if( nextAddr is not null )
							persistBatch.Add( new( nameof( OdooDefaults.OdooAddress ), nextAddr ) );
						if( nextPort is not null )
							persistBatch.Add( new( nameof( OdooDefaults.OdooPort ), nextPort ) );
						if( nextHttps is bool h )
							persistBatch.Add( new( nameof( OdooDefaults.OdooUseHttps ), h ) );
						if( nextDb is not null )
							persistBatch.Add( new( nameof( OdooDefaults.OdooDb ), nextDb ) );

						odoo.Connection.ApplyConnectionAndCredentials(
							nextAddr,
							nextPort,
							nextDb,
							nextHttps,
							credentialTarget: null,
							hasExplicitDedicatedTarget: false,
							username: user,
							password: pass,
							persistBatch: null );
						if( validatedEndpoint is not null )
							odoo.OdooUrl = validatedEndpoint.BuiltUrl;
					}

					bool changed = false;
					if( effectiveVault is not null ) {
						Directory.CreateDirectory( effectiveVault );
						if( PwaPaths.IsReparsePointOrSymlink( effectiveVault ) ) {
							throw AutomationException.Invalid( "vault_path cannot be a symlink or reparse point" );
						}
						changed = !string.Equals( prevVault, effectiveVault, PwaPaths.PathComparison );
						if( changed ) {
							stateMutated = true;
							HackDefaults.Instance.SetPwaPathCached( effectiveVault );
						}
					}

					odoo.OdooId = 0;
					odoo.Lookups = OdooLookupCache.Empty;
					return changed;
				}, token );

				await ResetSessionUiStateAsync( clearSearch: false, token );
				if( vaultChanged )
					await AppComposition.OnVaultPathChangedAsync().WaitAsync( token );
			}

			token.ThrowIfCancellationRequested();
			TimeSpan timeout = a.TimeSpanMs( "timeout_ms", 120_000 );
			loginTask = InvokeVmCommandInScopeAsync(
				a, ctx, CancellationToken.None, "session.login", nameof( ProfileManagerViewModel ), "Login" );
			object? outcome;
			try {
				outcome = await loginTask.WaitAsync( timeout, token );
			} catch when( !loginTask.IsCompleted ) {
				releaseInFinally = false;
				_ = ObserveTimedOutLoginAsync( loginTask, RestoreIfNotLoggedInAsync, s_sessionGate );
				throw;
			}

			loggedIn = AppComposition.Session.IsLoggedIn && OdooDefaults.Instance.OdooId > 0;
			if( loggedIn ) {
				await Task.Run( () =>
				{
					OdooDefaults odoo = OdooDefaults.Instance;
					ISettingsProvider? odooSettings = odoo.Settings;
					ISettingsProvider? hackSettings = HackDefaults.Instance.SettingsProvider;
					if( vaultChanged && effectiveVault is not null ) {
						if( ReferenceEquals( odooSettings, hackSettings ) )
							persistBatch.Add( new( nameof( SavedProfileData.PWAPathAbsolute ), effectiveVault ) );
						else
							hackSettings?.Set( nameof( SavedProfileData.PWAPathAbsolute ), effectiveVault );
					}
					if( persistBatch.Count > 0 )
						odooSettings?.SetMany( persistBatch );
				}, token );

				await UiThread.WaitUntilAsync(
					() => HackApp.HomePage?.ContentFrame.Content is HackFileManagerView { IsLoaded: true } fm
						&& fm.ViewModel.IsTreeLoaded
						&& !fm.ViewModel.IsEntriesLoading
						&& fm.TreeSelectionTask is not { IsCompleted: false },
					TimeSpan.FromSeconds( 15 ), token, pollMs: 25 );
			}
			ctx.Emit( "session.changed", new { loggedIn } );
			return new
			{
				loggedIn,
				loginError = OdooDefaults.Instance.LoginError,
				versionMismatch = AppComposition.Session.VersionMismatchMessage,
				messages = AppComposition.Session.LastErrors.TakeLast( 15 )
					.Select( static m => new { status = m.Status.ToString(), m.Category, m.Message } )
					.ToList(),
				outcome,
			};
		}
		finally {
			if( releaseInFinally ) {
				try {
					if( !loggedIn && stateMutated )
						await RestoreIfNotLoggedInAsync();
				} finally {
					s_sessionGate.Release();
				}
			}
		}
	}

	private static async Task ObserveTimedOutLoginAsync(
		Task<object?> loginTask, Func<Task> restoreAsync, SemaphoreSlim gate )
	{
		try {
			await loginTask;
		} catch {
		} finally {
			try {
				await restoreAsync();
			} catch {
			} finally {
				gate.Release();
			}
		}
	}

	private static async Task<object?> ApplyProfileAsync( string path, CancellationToken token )
	{
		string allowedDir = AutomationOptions.ProfileDir;
		if( ShellLauncher.HasControlChars( path )
			|| !Path.IsPathFullyQualified( path )
			|| Path.EndsInDirectorySeparator( path )
			|| !string.Equals( Path.GetExtension( path ), ".json", StringComparison.OrdinalIgnoreCase )
			|| !PwaPaths.IsInsideDirectory( path, allowedDir, allowRoot: false ) ) {
			throw AutomationException.Invalid(
				$"'path' must be a .json file inside the allowed profile directory '{allowedDir}' and must not traverse symlinks" );
		}
		string fullPath = Path.GetFullPath( path );
		if( PwaPaths.IsReparsePointOrSymlink( fullPath ) ) {
			throw AutomationException.Invalid( "'path' cannot be a symlink or reparse point" );
		}
		if( !File.Exists( fullPath ) )
			throw AutomationException.NotFound( $"profile file '{Path.GetFileName( fullPath )}' does not exist" );
		SavedProfileData profile;
		try
		{
			profile = await ReadProfileCappedAsync( fullPath, token );
		}
		catch( Exception ex ) when( ex is FileNotFoundException or DirectoryNotFoundException )
		{
			throw AutomationException.NotFound( ex.Message );
		}
		catch( JsonException ex )
		{
			throw AutomationException.Invalid( $"invalid profile JSON: {ex.Message}" );
		}
		catch( AutomationException )
		{
			throw;
		}
		catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException )
		{
			throw AutomationException.Invalid( $"unable to read profile '{Path.GetFileName( fullPath )}': {ex.Message}" );
		}

		await EnsureProfileManagerIdleAsync( navigate: false, ProfileBusyMessage, token );
		using( AppComposition.OperationLock.AcquireOrThrow( "Load Profile" ) )
		{
			await ProfileStore.ApplyAsync( profile, token );
			await ResetSessionUiStateAsync( clearSearch: true, token );
			await AppComposition.OnVaultPathChangedAsync().WaitAsync( token );
		}
		OdooDefaults odoo = OdooDefaults.Instance;
		return new
		{
			applied = true,
			odoo.OdooUrl,
			odoo.OdooDb,
			odoo.OdooUser,
			vault = PwaPaths.Vault,
			hasPassword = !string.IsNullOrEmpty( odoo.OdooPass ),
		};
	}

	private static async Task<SavedProfileData> ReadProfileCappedAsync( string fullPath, CancellationToken token )
	{
		FileStream stream = new( fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true );
		await using( stream.ConfigureAwait( false ) ) {
			if( PwaPaths.IsReparsePointOrSymlink( fullPath ) ) {
				throw AutomationException.Invalid( "'path' cannot be a symlink or reparse point" );
			}
			if( stream.Length > MaxProfileBytes ) {
				throw AutomationException.Invalid( $"profile file exceeds {MaxProfileBytes / 1024} KiB limit" );
			}
			using MemoryStream buffer = new( (int)Math.Min( stream.Length, MaxProfileBytes ) );
			byte[] chunk = new byte[ 4096 ];
			long total = 0;
			while( true ) {
				int read = await stream.ReadAsync( chunk, token ).ConfigureAwait( false );
				if( read == 0 )
					break;
				total += read;
				if( total > MaxProfileBytes ) {
					throw AutomationException.Invalid( $"profile file exceeds {MaxProfileBytes / 1024} KiB limit" );
				}
				buffer.Write( chunk, 0, read );
			}
			return JsonSerializer.Deserialize(
				buffer.GetBuffer().AsSpan( 0, (int)buffer.Length ),
				ProfileJsonContext.Default.SavedProfileData )
				?? throw AutomationException.Invalid( "the file is not a HackPDM profile" );
		}
	}

	private static async Task<object?> RunWithSessionGateAsync(
		string operationName, CancellationToken token, Func<Task<object?>> action )
	{
		AppComposition.OperationLock.ThrowIfLockedByOther( operationName );
		await s_sessionGate.WaitAsync( token );
		try {
			AppComposition.OperationLock.ThrowIfLockedByOther( operationName );
			return await action();
		} finally {
			s_sessionGate.Release();
		}
	}

	private static async Task EnsureProfileManagerIdleAsync( bool navigate, string busyMessage, CancellationToken token )
	{
		if( navigate )
		{
			await EnsurePageAsync<ProfileManagerView>( NavigatePageMenu.ProfileManager, token );
			if( !await UiThread.WaitUntilAsync(
				() => HackApp.HomePage?.ContentFrame.Content is ProfileManagerView, TimeSpan.FromSeconds( 10 ), token ) )
				throw AutomationException.Timeout( "ProfileManagerView did not become active within 10 s" );
		}
		if( !await UiThread.WaitUntilAsync(
			() => HackApp.HomePage?.ContentFrame.Content is not ProfileManagerView view || !view.ViewModel.IsBusy,
			TimeSpan.FromSeconds( 10 ), token ) )
			throw AutomationException.Busy( busyMessage );
	}

	private static Task ResetSessionUiStateAsync( bool clearSearch, CancellationToken token )
		=> UiThread.RunAsync( () =>
		{
			AppComposition.Session.IsLoggedIn = false;
			AppComposition.Session.VersionMismatchMessage = null;
			if( clearSearch )
				AppComposition.SearchOdoo.ResetForSessionChange();
		}, token );
}