using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Ops;
using HackPDM.Core.Pdm;
using HackPDM.Core.Queries;
using HackPDM.Core.Services;
using HackPDM.Core.Telemetry;
using HackPDM.Dialogs;
using HackPDM.FileManager;
using HackPDM.Infrastructure;
using HackPDM.Login;
using HackPDM.Search;
using HackPDM.Settings;
using HackPDM.Shell;
using HackPDM.Status;
using HackPDM.Storage;
using HackPDM.Themes;

using Microsoft.UI.Dispatching;

namespace HackPDM;

/// <summary>Composition root wiring concrete core services, theme service, session state, and view models.</summary>
public static class AppComposition
{
	private static readonly Lock WorkflowLock = new();
	private static readonly Lock LocalFilesLock = new();
	private static readonly Lock TelemetryLock = new();
	private static LocalFileWatcher? _localFiles;
	private static PdmWorkflowService? _workflow;
	private static ErrorTelemetryService? _telemetry;

	public static JsonFileSettingsProvider Settings => AppSettingsStore.GetOrOpen();
	public static IDialogService Dialogs => field ??= new DialogService();
	public static IFilePickerService FilePickers => field ??= new FilePickerService();
	public static NavigationService Navigation => field ??= new();
	public static ThemeService Theme => field ??= new();
	public static StatusWindowReporter Reporter => field ??= new( Dialogs, () => StatusLog );
	public static IPdmOperationLock OperationLock => field ??= new PdmOperationLock();
	public static IPdmWorkflowService Workflow => GetOrCreate( ref _workflow, WorkflowLock, CreateWorkflow );
	public static IEntryFileService EntryFiles => field ??= new EntryFileService( OperationLock );
	public static IQueryEntryDetails EntryDetails => field ??= new QueryEntryDetails( OperationLock );
	public static IErrorTelemetryService Telemetry => GetOrCreate( ref _telemetry, TelemetryLock, CreateTelemetry );
	public static IDiagnosticsBundleUploader DiagnosticsUploader => field ??= new DiagnosticsBundleUploader();
	public static LoginSession Session => field ??= CreateSession();
	public static FileManagerState FileManagerState => field ??= new();
	public static LocalFileWatcher LocalFiles => GetOrCreate( ref _localFiles, LocalFilesLock, CreateLocalFileWatcher );
	public static StatusDialogViewModel StatusLog => field ??= CreateStatusLog();

	public static SearchOdooViewModel SearchOdoo => field ??= new(
		new QuerySearch(), Workflow, EntryFiles, Dialogs, Reporter, LocateInFileManagerAsync, RunTrackedOperationAsync );

	public static bool TryGetWorkflow( out IPdmWorkflowService? workflow )
		=> ( workflow = Volatile.Read( ref _workflow ) ) is not null;

	public static bool TryGetLocalFiles( [NotNullWhen( true )] out LocalFileWatcher? localFiles )
		=> ( localFiles = Volatile.Read( ref _localFiles ) ) is not null;

	public static void DisposeLocalFilesIfCreated()
	{
		LocalFileWatcher? watcher;
		lock( LocalFilesLock )
		{
			watcher = _localFiles;
			_localFiles = null;
		}
		watcher?.Dispose();
	}

	public static async Task DisposeTelemetryIfCreatedAsync( CancellationToken ct = default )
	{
		ErrorTelemetryService? telemetry;
		lock( TelemetryLock ) {
			telemetry = _telemetry;
			_telemetry = null;
		}
		if( telemetry is null ) {
			return;
		}
		HackLogger.SetTelemetrySink( null );
		try {
			await telemetry.FlushAsync( ct ).ConfigureAwait( false );
		} catch( Exception ex ) when( ex is not OperationCanceledException ) {
			HackLogger.Warn( "Telemetry", $"Telemetry flush during shutdown failed: {ex.Message}" );
		} finally {
			await telemetry.DisposeAsync().ConfigureAwait( false );
		}
	}

	public static void Initialize( DispatcherQueue queue )
		=> UiDispatcher.Current = new DispatcherQueueUiDispatcher( queue );

	public static void InitializeDefaults()
	{
		_ = new HackDefaults( Settings );
		_ = new OdooDefaults( Settings );
		HackLogger.ApplyGeneralLoggingOptIn( HackDefaults.Instance.GeneralLoggingEnabled );
		HackLogger.SetTelemetrySink( Telemetry );
		if( Settings.Get<string>( nameof( PdmConstants.TemporaryPath ) ) is { Length: > 0 } tempPath )
			PdmConstants.TemporaryPath = tempPath;
	}

	public static Task OnVaultPathChangedAsync()
	{
		UiDispatcher.RunOrPost( () =>
		{
			EntryIcons.ClearServerCache();
			StatusLog.RefreshResumableDownloadState();
		} );
		FileManagerState.Reset();
		string vault = PwaPaths.Vault;
		return Task.Run( () => LocalFiles.Watch( vault ) );
	}

	public static ProfileManagerViewModel CreateProfileManager() => new(
		Session, Dialogs, FilePickers, Navigation, OnVaultPathChangedAsync,
		InspectSettingsStatus, SearchOdoo, RefreshResumableDownload, OperationLock, Reporter, Telemetry );

	public static HackFileManagerViewModel CreateFileManager() => new(
		FileManagerState, Workflow, EntryFiles, EntryDetails, Dialogs, Reporter,
		new QueryTree(), new QueryEntryList(), LocalFiles, FilePickers );

	public static HackSettingsViewModel CreateHackSettings()
		=> new( Dialogs, FilePickers, Session, OnVaultPathChangedAsync, OperationLock );

	public static OdooSettingsViewModel CreateOdooSettings()
		=> new( Dialogs, Session, FileManagerState, SearchOdoo, onAuthStateChanged: RefreshResumableDownload, operationLock: OperationLock );

	public static StatusSettingsViewModel CreateStatusSettings()
		=> new( StatusLog, Dialogs, Session, Workflow, OperationLock );

	public static AboutUpdatesViewModel CreateAboutUpdates()
		=> new( OperationLock, FilePickers, Dialogs, Session, Telemetry, DiagnosticsUploader );

	public static ThemeEditorViewModel CreateThemeEditor() => new( Theme, Session );

	internal static Task LocateInFileManagerAsync( IReadOnlyList<string> segments, string? fileName )
		=> LocateInFileManagerAsync( segments, fileName, notifyOnFailure: true );

	internal static Task LocateInFileManagerAsync(
		IReadOnlyList<string> segments,
		string? fileName,
		bool notifyOnFailure )
		=> UiDispatcher.RunAsync( () =>
		{
			Task located = FileManagerState.RequestLocateAsync( segments, fileName, notifyOnFailure );
			Navigation.NavigateTo( NavigatePageMenu.HackFileManager );
			return located;
		} );

	private static T GetOrCreate<T>( ref T? slot, Lock gate, Func<T> factory ) where T : class
	{
		if( Volatile.Read( ref slot ) is { } existing )
			return existing;
		lock( gate )
			return slot ??= factory();
	}

	private static async Task<bool> RunTrackedOperationAsync( Func<Task> operation )
	{
		using StatusWindowReporter.OperationScope scope = Reporter.BeginTrackingScope();
		await operation();
		FileManagerState.MarkStale( FileManagerRefresh.All );
		return scope.CompletedWithoutErrors;
	}

	private static ErrorTelemetryService CreateTelemetry()
		=> new( operationLock: OperationLock );

	private static PdmWorkflowService CreateWorkflow()
	{
		PdmWorkflowService workflow = new( Reporter, LocalFiles, operationLock: OperationLock );
		workflow.ResumableDownloadChanged += RefreshResumableDownload;
		return workflow;
	}

	private static async Task ResumeSavedDownloadFromStatusAsync()
	{
		using IDisposable operationLease = OperationLock.AcquireOrThrow( "Resume Download" );
		Reporter.ShowWindow();
		await Workflow.ResumeDownloadAsync();
		FileManagerState.MarkStale( FileManagerRefresh.All );
	}

	private static StatusDialogViewModel CreateStatusLog()
	{
		StatusDialogViewModel vm = new(
			Dialogs,
			() => Reporter.Cancel(),
			() => Reporter.CancelSilent(),
			() => Reporter.TogglePause(),
			ResumeSavedDownloadFromStatusAsync,
			() =>
			{
				if( _workflow is { } wf )
					wf.ClearResumableDownload();
				else
					OpDownloadResume.Default.Clear();
			},
			() => _workflow is { } wf ? wf.GetResumableDownload() : PdmWorkflowService.GetStoredResumableDownload(),
			OperationLock );
		UiDispatcher.Post( vm.RefreshResumableDownloadState );
		return vm;
	}

	private static void RefreshResumableDownload()
		=> UiDispatcher.RunOrPost( () => StatusLog.RefreshResumableDownloadState() );

	private static LoginSession CreateSession()
	{
		LoginSession session = new();
		foreach( string error in Settings.Errors )
			session.LogError( ProfileStatusCategory.Settings, error );
		Settings.ErrorOccurred += error => session.LogError( ProfileStatusCategory.Settings, error );
		return session;
	}

	private static LocalFileWatcher CreateLocalFileWatcher()
	{
		LocalFileWatcher watcher = new();
		watcher.Changed += batch => UiDispatcher.Post( () => FileManagerState.LocalFilesChanged( batch ) );
		watcher.Overflowed += () => UiDispatcher.Post(
			() => FileManagerState.LocalFilesChanged( (IReadOnlyList<LocalFileChange>?)null ) );
		return watcher;
	}

	private static IReadOnlyList<(StatusMessage Status, string Category, string Message)> InspectSettingsStatus()
	{
		if( Settings.Errors.Count > 0 )
			return [ .. Settings.Errors.Select( err => ( StatusMessage.ERROR, ProfileStatusCategory.Settings, err ) ) ];
		string source = Settings.Existed ? AppSettingsStore.FilePath : "defaults (not yet saved)";
		return [ ( StatusMessage.INFO, ProfileStatusCategory.Settings, $"App settings active from {source}." ) ];
	}
}