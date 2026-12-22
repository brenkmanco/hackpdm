using System.Reflection;

using HackPDM.Automation;
using HackPDM.Core.Automation;

namespace HackPDM.Tests.Core;

[Collection( SharedStateCollection.Name )]
public sealed class AuditAutomationFixTests
{
	// ------------------------------------------------------------------ H-05

	[Fact]
	public async Task RunOperationAsync_OnCancellation_AwaitsRollbackBeforeReleasingLockOrEmittingCompleted()
	{
		PdmOperationLock opLock = new();
		TaskCompletionSource entered = TestKit.Tcs();
		TaskCompletionSource rollbackStarted = TestKit.Tcs();
		TaskCompletionSource releaseRollback = TestKit.Tcs();
		int rollbackCompleted = 0;
		int cancelHookInvoked = 0;

		LockedFakeWorkflowService workflow = new( opLock );
		AutomationRegistry registry = AutomationTestKit.CreateCoreRegistry(
			new CoreAutomationServices
			{
				Workflow = () => workflow,
				CancelOperation = () => Interlocked.Increment( ref cancelHookInvoked ),
			} );

		List<AutomationEvent> completedEvents = [];
		using IDisposable sub = registry.Events.Subscribe( e => {
			if( e.Kind == "operation.completed" ) {
				completedEvents.Add( e );
			}
		} );

		using CancellationTokenSource cts = new();
		AutomationContext ctx = new() { Registry = registry, Caller = "test" };

		Task<object> runTask = CoreAutomationCommands.RunOperationAsync(
			AutomationArgs.Empty,
			ctx,
			new CoreAutomationServices
			{
				Workflow = () => workflow,
				CancelOperation = () => Interlocked.Increment( ref cancelHookInvoked ),
			},
			async () => {
				entered.TrySetResult();
				try {
					await Task.Delay( Timeout.InfiniteTimeSpan, cts.Token );
				} catch( OperationCanceledException ) {
					rollbackStarted.TrySetResult();
					await releaseRollback.Task;
					Volatile.Write( ref rollbackCompleted, 1 );
					throw;
				}
			},
			subject: new { test = true },
			token: cts.Token,
			operationName: "Test Rollback Op" );

		await entered.Task.Wait5s();
		Assert.True( opLock.IsLocked );

		cts.Cancel();
		await rollbackStarted.Task.Wait5s();

		Assert.Equal( 1, Volatile.Read( ref cancelHookInvoked ) );
		Assert.False( runTask.IsCompleted );
		Assert.True( opLock.IsLocked );
		Assert.Empty( completedEvents );

		releaseRollback.TrySetResult();
		await Assert.ThrowsAnyAsync<OperationCanceledException>( () => runTask.Wait5s() );

		Assert.Equal( 1, Volatile.Read( ref rollbackCompleted ) );
		Assert.False( opLock.IsLocked );
		Assert.Single( completedEvents );
		Assert.True( completedEvents[ 0 ].Payload?[ "wasCancelled" ]?.GetValue<bool>()
			?? completedEvents[ 0 ].Payload?[ "WasCancelled" ]?.GetValue<bool>() );
		Assert.False( completedEvents[ 0 ].Payload?[ "completedWithoutErrors" ]?.GetValue<bool>() ?? true );
	}

	[Fact]
	public async Task DialogCaptureRun_ConcurrentRecordAndDialogSummaries_IsThreadSafe()
	{
		AutomationEventHub events = new();
		DialogCaptureRun capture = new( AutomationArgs.From( new { dialogs = "auto_ok" } ), events, maxLog: 50 );
		Task writerTask;
		Task readerTask;

		using( capture.Begin() ) {
			writerTask = Task.Run( () => {
				for( int i = 0; i < 400; i++ ) {
					_ = AutomationDialogScope.TryAutoAnswer( $"msg {i}", "Notice", MessageBoxButtons.OK, out _ );
				}
			} );
			readerTask = Task.Run( () => {
				for( int i = 0; i < 400; i++ ) {
					List<object> snapshot = capture.DialogSummaries();
					Assert.NotNull( snapshot );
				}
			} );
		}

		await Task.WhenAll( writerTask, readerTask ).Wait5s();
		Assert.Equal( 400, capture.DialogSummaries().Count );
	}

	// ------------------------------------------------------------------ H-06

	[Theory]
	[InlineData( "AutomationBridgeEnabled" )]
	[InlineData( "AutomationReadOnly" )]
	[InlineData( "AutomationNoDestructive" )]
	[InlineData( "automation_custom_flag" )]
	[InlineData( "OdooAddress" )]
	[InlineData( "OdooPort" )]
	[InlineData( "OdooUseHttps" )]
	[InlineData( "OdooDb" )]
	[InlineData( "OdooUrl" )]
	[InlineData( "OdooCredentialTarget" )]
	[InlineData( "OdooUser" )]
	[InlineData( "OdooPass" )]
	[InlineData( "PWAPathAbsolute" )]
	[InlineData( "TemporaryPath" )]
	[InlineData( "SavedProfiles" )]
	[InlineData( "SwLicenseKey" )]
	[InlineData( "swdocmgr_key" )]
	[InlineData( "ApiKey" )]
	[InlineData( "AuthToken" )]
	[InlineData( "ClientSecret" )]
	public async Task SettingsSet_BlocksSecurityCriticalKeys_EvenWhenAllowDestructiveTrue( string key )
	{
		InMemorySettingsProvider settings = new();
		AutomationRegistry registry = AutomationTestKit.CreateCoreRegistry(
			new CoreAutomationServices
			{
				Workflow = static () => new FakeWorkflowService(),
				Settings = settings,
			},
			allowDestructive: true );

		await registry.InvokeErrorAsync(
			"settings.set",
			JsonSerializer.Serialize( new { key, value = "tampered" } ),
			AutomationErrorCodes.Disabled );
		Assert.False( settings.Contains( key ) );
	}

	[Fact]
	public async Task SettingsSet_RequiresAllowDestructive_AndAllowsBenignKeyWhenAllowed()
	{
		InMemorySettingsProvider settings = new();
		AutomationRegistry blocked = AutomationTestKit.CreateCoreRegistry(
			new CoreAutomationServices
			{
				Workflow = static () => new FakeWorkflowService(),
				Settings = settings,
			},
			allowDestructive: false );

		Assert.True( blocked.TryGet( "settings.set", out IAutomationCommand settingsSetCmd ) );
		Assert.True( settingsSetCmd.Info.IsDestructive );

		await blocked.InvokeErrorAsync(
			"settings.set",
			"""{"key":"SampleBenignKey","value":"v1"}""",
			AutomationErrorCodes.Disabled );
		Assert.False( settings.Contains( "SampleBenignKey" ) );

		AutomationRegistry allowed = AutomationTestKit.CreateCoreRegistry(
			new CoreAutomationServices
			{
				Workflow = static () => new FakeWorkflowService(),
				Settings = settings,
			},
			allowDestructive: true );

		JsonNode ok = await allowed.InvokeOkAsync(
			"settings.set",
			"""{"key":"SampleBenignKey","value":"v2"}""" );
		Assert.True( ok[ "written" ]!.GetValue<bool>() );
		Assert.True( settings.Contains( "SampleBenignKey" ) );
	}

	[Theory]
	[InlineData( "payload.exe" )]
	[InlineData( "script.bat" )]
	[InlineData( "script.cmd" )]
	[InlineData( "run.ps1" )]
	[InlineData( "shortcut.lnk" )]
	[InlineData( "installer.msi" )]
	[InlineData( "shell.sh" )]
	[InlineData( "macro.vbs" )]
	[InlineData( "launch.js" )]
	public async Task FilesOpen_RequiresAllowDestructive_AndRejectsExecutableExtensions( string fileName )
	{
		using SymlinkVaultScope scope = new( "auto-open-sec" );
		string vaultExec = scope.WriteVault( fileName, "stub" );
		string vaultCad = scope.WriteVault( "bracket.sldprt", "cad" );
		RecordingEntryFileService entryFiles = new();

		AutomationRegistry restricted = AutomationTestKit.CreateCoreRegistry(
			new CoreAutomationServices
			{
				Workflow = static () => new FakeWorkflowService(),
				EntryFiles = entryFiles,
			},
			allowDestructive: false );

		Assert.True( restricted.TryGet( "files.open", out IAutomationCommand openCmd ) );
		Assert.True( openCmd.Info.IsDestructive );

		await restricted.InvokeErrorAsync(
			"files.open",
			JsonSerializer.Serialize( new { path = vaultCad } ),
			AutomationErrorCodes.Disabled );
		await restricted.InvokeErrorAsync(
			"files.open",
			"""{"entry_id":42}""",
			AutomationErrorCodes.Disabled );

		AutomationRegistry allowed = AutomationTestKit.CreateCoreRegistry(
			new CoreAutomationServices
			{
				Workflow = static () => new FakeWorkflowService(),
				EntryFiles = entryFiles,
			},
			allowDestructive: true );

		await allowed.InvokeErrorAsync(
			"files.open",
			JsonSerializer.Serialize( new { path = vaultExec } ),
			AutomationErrorCodes.Disabled );
		Assert.Empty( entryFiles.OpenedFiles );

		JsonNode opened = await allowed.InvokeOkAsync(
			"files.open",
			JsonSerializer.Serialize( new { path = vaultCad } ) );
		Assert.True( opened[ "opened" ]!.GetValue<bool>() );
		Assert.Single( entryFiles.OpenedFiles );
	}

	[Fact]
	public async Task FilesOpen_RemoteEntryId_BlocksExecutableExtension_AndAllowsSafeExtension()
	{
		RecordingEntryFileService entryFiles = new();
		RecordingEntryDetails details = new();
		details.VersionNamesByEntryId[ 101 ] = "malicious.exe";
		details.VersionNamesByEntryId[ 102 ] = "helper.ps1";
		details.VersionNamesByEntryId[ 103 ] = "bracket.sldprt";

		AutomationRegistry registry = AutomationTestKit.CreateCoreRegistry(
			new CoreAutomationServices
			{
				Workflow = static () => new FakeWorkflowService(),
				EntryFiles = entryFiles,
				EntryDetails = details,
			},
			allowDestructive: true );

		await registry.InvokeErrorAsync(
			"files.open",
			"""{"entry_id":101}""",
			AutomationErrorCodes.Disabled );
		await registry.InvokeErrorAsync(
			"files.open",
			"""{"entry_id":102}""",
			AutomationErrorCodes.Disabled );
		await registry.InvokeErrorAsync(
			"files.open",
			"""{"entry_id":999}""",
			AutomationErrorCodes.NotFound );
		Assert.Empty( entryFiles.OpenedRemoteEntryIds );

		JsonNode ok = await registry.InvokeOkAsync( "files.open", """{"entry_id":103}""" );
		Assert.True( ok[ "opened" ]!.GetValue<bool>() );
		Assert.Equal( [ 103 ], entryFiles.OpenedRemoteEntryIds );

		entryFiles.NextRemoteResult = Result<bool>.Fail( "download failed" );
		JsonNode failed = await registry.InvokeOkAsync( "files.open", """{"entry_id":103}""" );
		Assert.False( failed[ "opened" ]!.GetValue<bool>() );
		Assert.Equal( "download failed", failed[ "error" ]!.GetValue<string>() );
	}

	// ------------------------------------------------------------------ H-07

	[Theory]
	[InlineData( "Password", true )]
	[InlineData( "OdooPass", true )]
	[InlineData( "OdooPassword", true )]
	[InlineData( "AdminPasswd", true )]
	[InlineData( "UserPwd", true )]
	[InlineData( "ApiKey", true )]
	[InlineData( "api_key", true )]
	[InlineData( "SwDocMgrKey", true )]
	[InlineData( "swdocmgr_key", true )]
	[InlineData( "SwLicenseKey", true )]
	[InlineData( "ClientSecret", true )]
	[InlineData( "AuthToken", true )]
	[InlineData( "AccessToken", true )]
	[InlineData( "PrivateKey", true )]
	[InlineData( "SessionKey", true )]
	[InlineData( "Passphrase", true )]
	[InlineData( "Key", false )]
	[InlineData( "KeyGesture", false )]
	[InlineData( "IsKeyringDegraded", false )]
	[InlineData( "KeyringWarningTitle", false )]
	[InlineData( "KeyringWarningMessage", false )]
	[InlineData( "SortKey", false )]
	[InlineData( "GroupKey", false )]
	[InlineData( "OdooAddress", false )]
	[InlineData( "OdooUser", false )]
	[InlineData( "OdooPort", false )]
	[InlineData( "BypassCache", false )]
	public void ViewModelRules_IsSensitivePropertyName_RedactsSecretsAndPreservesHarmlessNames(
		string propertyName, bool expectedSensitive )
	{
		Assert.Equal( expectedSensitive, ViewModelRules.IsSensitivePropertyName( propertyName ) );
	}

	[Fact]
	public void ViewModelRules_IsSensitiveProperty_SkipsBooleanIndicatorsAndRedactsSecretValues()
	{
		Type type = typeof( SampleVmForRedaction );
		Assert.True( ViewModelRules.IsSensitiveProperty( type.GetProperty( nameof( SampleVmForRedaction.OdooPass ) )! ) );
		Assert.True( ViewModelRules.IsSensitiveProperty( type.GetProperty( nameof( SampleVmForRedaction.ApiKey ) )! ) );
		Assert.True( ViewModelRules.IsSensitiveProperty( type.GetProperty( nameof( SampleVmForRedaction.CustomSecret ) )! ) );
		Assert.False( ViewModelRules.IsSensitiveProperty( type.GetProperty( nameof( SampleVmForRedaction.HasPassword ) )! ) );
		Assert.False( ViewModelRules.IsSensitiveProperty( type.GetProperty( nameof( SampleVmForRedaction.KeyGesture ) )! ) );

		SampleVmForRedaction vm = new();
		JsonObject obj = Assert.IsType<JsonObject>( AutomationJson.ToNode( vm ) );
		Assert.Equal( AutomationJson.RedactedValue, obj[ nameof( SampleVmForRedaction.OdooPass ) ]?.GetValue<string>() );
		Assert.Equal( AutomationJson.RedactedValue, obj[ nameof( SampleVmForRedaction.ApiKey ) ]?.GetValue<string>() );
		Assert.Equal( AutomationJson.RedactedValue, obj[ nameof( SampleVmForRedaction.CustomSecret ) ]?.GetValue<string>() );
		Assert.Equal( 0, vm.CustomSecretGetterCalls );
		Assert.True( obj[ nameof( SampleVmForRedaction.HasPassword ) ]?.GetValue<bool>() );
		Assert.Equal( "Ctrl+S", obj[ nameof( SampleVmForRedaction.KeyGesture ) ]?.GetValue<string>() );
	}

	// ------------------------------------------------------------------ H-08

	[Theory]
	[InlineData( "Permanent Delete", "Delete 3 entries permanently?", DialogResult.Yes, true )]
	[InlineData( "Confirm Overwrite", "Overwrite local edits?", DialogResult.OK, true )]
	[InlineData( "Undo Checkout", "Revert local changes?", DialogResult.Retry, true )]
	[InlineData( "Update Available", "Install update now?", DialogResult.Continue, true )]
	[InlineData( "Permanent Delete", "Delete 3 entries permanently?", DialogResult.No, false )]
	[InlineData( "Confirm Overwrite", "Overwrite local edits?", DialogResult.Cancel, false )]
	[InlineData( "Information", "Operation completed successfully.", DialogResult.OK, false )]
	public void DialogResponsePolicy_RefusesAffirmativeOnDestructiveDialogsWhenAllowDestructiveFalse(
		string caption, string message, DialogResult result, bool expectedRefused )
	{
		AutomationPolicy noDestructive = new() { ReadOnly = false, AllowDestructive = false };
		if( expectedRefused ) {
			AutomationException ex = Assert.Throws<AutomationException>( () =>
				noDestructive.ThrowIfDialogResponseRefused( caption, message, result ) );
			Assert.Equal( AutomationErrorCodes.Disabled, ex.Code );
		} else {
			noDestructive.ThrowIfDialogResponseRefused( caption, message, result );
		}

		AutomationPolicy allowDestructive = new() { ReadOnly = false, AllowDestructive = true };
		allowDestructive.ThrowIfDialogResponseRefused( caption, message, result );

		AutomationPolicy readOnly = new() { ReadOnly = true, AllowDestructive = true };
		AutomationException roEx = Assert.Throws<AutomationException>( () =>
			readOnly.ThrowIfDialogResponseRefused( caption, message, result ) );
		Assert.Equal( AutomationErrorCodes.Disabled, roEx.Code );
	}

	[Theory]
	[InlineData( true, false )]
	[InlineData( true, true )]
	[InlineData( false, false )]
	[InlineData( false, true )]
	public void DialogResponsePolicy_BlocksAffirmativeOnRealUpdateHandoffPolicyPrompts(
		bool isWindows, bool isMandatory )
	{
		UpdateInfo update = new(
			"2.0.0",
			isWindows ? "https://example.invalid/HackPDM-2.0.0-win-x64-setup.exe" : "https://example.invalid/HackPDM-2.0.0-linux-x64.tar.gz",
			new string( 'a', 64 ),
			"https://example.invalid/releases/v2.0.0",
			"server",
			isMandatory );
		string caption = isMandatory ? "Version Mismatch — Update Required" : "HackPDM Update Available";
		string message = isMandatory
			? UpdateHandoffPolicy.FormatMandatoryUpdatePrompt( update, "Client version 1.0.0 is below minimum 2.0.0.", isWindows )
			: UpdateHandoffPolicy.FormatRecommendedUpdatePrompt( update, "1.0.0", isWindows );

		Assert.True( AutomationPolicy.IsDestructiveDialogResponse( caption, message, DialogResult.Yes ) );
		Assert.False( AutomationPolicy.IsDestructiveDialogResponse( caption, message, DialogResult.No ) );

		AutomationPolicy noDestructive = new() { ReadOnly = false, AllowDestructive = false };
		AutomationException ex = Assert.Throws<AutomationException>( () =>
			noDestructive.ThrowIfDialogResponseRefused( caption, message, DialogResult.Yes ) );
		Assert.Equal( AutomationErrorCodes.Disabled, ex.Code );

		noDestructive.ThrowIfDialogResponseRefused( caption, message, DialogResult.No );
	}

	// ------------------------------------------------------------------ H-09

	[Fact]
	public async Task Policy_AutoAcceptDialogsAndSessionLogout_AreEnforcedAcrossCoreAndSessionTargets()
	{
		AutomationPolicy noDestructive = new() { ReadOnly = false, AllowDestructive = false };
		Assert.NotNull( noDestructive.RefusalForVmMember(
			"session.login", "ProfileManagerViewModel", "Login", isAutoAccept: true, "session.login", "dialogs.auto_accept" ) );
		Assert.Null( noDestructive.RefusalForVmMember(
			"session.login", "ProfileManagerViewModel", "Login", isAutoAccept: false, "session.login" ) );
		Assert.NotNull( noDestructive.RefusalForVmMember(
			"session.logout", "ProfileManagerViewModel", "Logout", isAutoAccept: false, "session.logout" ) );

		AutomationRegistry restricted = AutomationTestKit.CreateCoreRegistry( allowDestructive: false );
		await restricted.InvokeErrorAsync(
			"pdm.get_latest",
			"""{"entry_ids":[1],"dialogs":"auto_accept"}""",
			AutomationErrorCodes.Disabled );
		JsonNode safeOk = await restricted.InvokeOkAsync(
			"pdm.get_latest",
			"""{"entry_ids":[1],"dialogs":"auto_ok"}""" );
		Assert.True( safeOk[ "completedWithoutErrors" ]!.GetValue<bool>() );

		AutomationRegistry deniedAutoAccept = AutomationTestKit.CreateCoreRegistry( allowDestructive: true );
		deniedAutoAccept.Policy = new AutomationPolicy
		{
			AllowDestructive = true,
			Denied = new HashSet<string>( [ "dialogs.auto_accept" ], StringComparer.OrdinalIgnoreCase ),
		};
		await deniedAutoAccept.InvokeErrorAsync(
			"pdm.get_latest",
			"""{"entry_ids":[1],"dialogs":"auto_accept"}""",
			AutomationErrorCodes.Disabled );
	}

	// ------------------------------------------------------------------ M-13

	[Fact]
	public async Task FilesListLocal_EnforcesVaultContainment()
	{
		using SymlinkVaultScope scope = new( "auto-list-local" );
		string subDir = Path.Combine( scope.Vault, "sub" );
		Directory.CreateDirectory( subDir );
		_ = scope.WriteVault( "sub/part.sldprt", "cad" );
		_ = scope.WriteOutside( "secret.txt", "secret" );

		AutomationRegistry registry = AutomationTestKit.CreateCoreRegistry();

		await registry.InvokeErrorAsync(
			"files.list_local",
			JsonSerializer.Serialize( new { path = scope.Outside } ),
			AutomationErrorCodes.InvalidArguments );
		await registry.InvokeErrorAsync(
			"files.list_local",
			JsonSerializer.Serialize( new { path = Path.Combine( scope.Vault, "..", "outside" ) } ),
			AutomationErrorCodes.InvalidArguments );
		await registry.InvokeErrorAsync(
			"files.list_local",
			"""{"path":"relative_dir"}""",
			AutomationErrorCodes.InvalidArguments );

		JsonNode subResult = await registry.InvokeOkAsync(
			"files.list_local",
			JsonSerializer.Serialize( new { path = subDir } ) );
		JsonArray items = subResult.AsArray();
		Assert.Single( items );
		Assert.Equal( "part.sldprt", items[ 0 ]![ "name" ]!.GetValue<string>() );

		JsonNode defaultRoot = await registry.InvokeOkAsync( "files.list_local", "{}" );
		Assert.Contains( defaultRoot.AsArray(), static n => n?[ "name" ]?.GetValue<string>() == "sub" );
	}

	[Fact]
	public async Task UploadPreview_RejectsOffVaultDirectoryEmptyAndOversizedFiles_AllowsValidVaultImage()
	{
		using SymlinkVaultScope scope = new( "auto-preview-sec" );
		string outsidePng = Path.Combine( scope.Outside, "outside.png" );
		await File.WriteAllBytesAsync( outsidePng, TestKit.MinimalPng );

		string vaultSubDir = Path.Combine( scope.Vault, "folder" );
		Directory.CreateDirectory( vaultSubDir );
		string emptyFile = Path.Combine( scope.Vault, "empty.png" );
		await File.WriteAllBytesAsync( emptyFile, [] );

		string oversizedFile = Path.Combine( scope.Vault, "huge.png" );
		await using( FileStream fs = new( oversizedFile, FileMode.Create, FileAccess.Write, FileShare.None ) ) {
			fs.SetLength( PreviewImageValidator.MaxBytes + 1 );
		}

		string validVaultPng = Path.Combine( scope.Vault, "valid.png" );
		await File.WriteAllBytesAsync( validVaultPng, TestKit.MinimalPng );

		RecordingEntryDetails details = new();
		AutomationRegistry registry = AutomationTestKit.CreateCoreRegistry(
			new CoreAutomationServices
			{
				Workflow = static () => new FakeWorkflowService(),
				EntryDetails = details,
			} );

		await registry.InvokeErrorAsync(
			"entries.upload_preview",
			JsonSerializer.Serialize( new { version_id = 10, file = outsidePng } ),
			AutomationErrorCodes.InvalidArguments );
		await registry.InvokeErrorAsync(
			"entries.upload_preview",
			JsonSerializer.Serialize( new { version_id = 10, file = vaultSubDir } ),
			AutomationErrorCodes.InvalidArguments );
		await registry.InvokeErrorAsync(
			"entries.upload_preview",
			JsonSerializer.Serialize( new { version_id = 10, file = emptyFile } ),
			AutomationErrorCodes.InvalidArguments );
		await registry.InvokeErrorAsync(
			"entries.upload_preview",
			JsonSerializer.Serialize( new { version_id = 10, file = oversizedFile } ),
			AutomationErrorCodes.InvalidArguments );
		Assert.Empty( details.UploadedPreviews );

		JsonNode ok = await registry.InvokeOkAsync(
			"entries.upload_preview",
			JsonSerializer.Serialize( new { version_id = 10, file = validVaultPng } ) );
		Assert.True( ok[ "uploaded" ]!.GetValue<bool>() );
		Assert.Single( details.UploadedPreviews );
		Assert.Equal( TestKit.MinimalPng, details.UploadedPreviews[ 0 ].Bytes );
	}

	[SymlinkFact]
	public async Task UploadPreview_RejectsSymlinkInsideVault()
	{
		using SymlinkVaultScope scope = new( "auto-preview-sym" );
		string outsidePng = Path.Combine( scope.Outside, "target.png" );
		await File.WriteAllBytesAsync( outsidePng, TestKit.MinimalPng );
		string linkPath = Path.Combine( scope.Vault, "linked.png" );
		scope.RequireLinkFile( "linked.png", outsidePng );

		RecordingEntryDetails details = new();
		AutomationRegistry registry = AutomationTestKit.CreateCoreRegistry(
			new CoreAutomationServices
			{
				Workflow = static () => new FakeWorkflowService(),
				EntryDetails = details,
			} );

		await registry.InvokeErrorAsync(
			"entries.upload_preview",
			JsonSerializer.Serialize( new { version_id = 11, file = linkPath } ),
			AutomationErrorCodes.InvalidArguments );
		Assert.Empty( details.UploadedPreviews );
	}

	// ------------------------------------------------------------------ M-14

	[Theory]
	[InlineData( -1 )]
	[InlineData( -2 )]
	[InlineData( -500 )]
	[InlineData( 600_001 )]
	public async Task EventsWait_RejectsOutOfRangeTimeoutMs( int timeoutMs )
	{
		AutomationRegistry registry = new();
		await registry.InvokeErrorAsync(
			"events.wait",
			JsonSerializer.Serialize( new { kind_prefix = "status.", timeout_ms = timeoutMs } ),
			AutomationErrorCodes.InvalidArguments );
	}

	[Fact]
	public async Task EventsWait_ZeroTimeout_ReturnsImmediately_AndWaitForAsyncThrowsOnNegativeTimeSpan()
	{
		AutomationRegistry registry = new();
		JsonNode notFound = await registry.InvokeOkAsync(
			"events.wait",
			"""{"kind_prefix":"status.","timeout_ms":0}""" );
		Assert.False( notFound[ "found" ]!.GetValue<bool>() );

		registry.Events.Publish( "status.log", new { message = "hi" } );
		JsonNode found = await registry.InvokeOkAsync(
			"events.wait",
			"""{"kind_prefix":"status.","after":0,"timeout_ms":0}""" );
		Assert.True( found[ "found" ]!.GetValue<bool>() );

		await Assert.ThrowsAsync<ArgumentOutOfRangeException>( () =>
			registry.Events.WaitForAsync( 0, static _ => true, Timeout.InfiniteTimeSpan ) );
		await Assert.ThrowsAsync<ArgumentOutOfRangeException>( () =>
			registry.Events.WaitForAsync( 0, static _ => true, TimeSpan.FromMilliseconds( -5 ) ) );
	}

	// ------------------------------------------------------------------ M-19

	[Fact]
	public async Task ScreenshotSavePath_EnforcesAllowedDirPngExtensionAndAllowDestructiveForNewAndExistingFiles()
	{
		using TempDir dir = new( "auto-shot" );
		using TempDir outsideDir = new( "auto-shot-outside" );
		string? prevDir = Environment.GetEnvironmentVariable( AutomationOptions.ScreenshotDirVariable );
		Environment.SetEnvironmentVariable( AutomationOptions.ScreenshotDirVariable, dir.Path );
		try {
			string newFile = dir.Combine( "new-shot.png" );
			string existingFile = dir.Combine( "existing-shot.png" );
			string outsideFile = outsideDir.Combine( "escape.png" );
			string nonPngFile = dir.Combine( "shot.txt" );
			byte[] original = "original-bytes"u8.ToArray();
			await File.WriteAllBytesAsync( existingFile, original );

			AutomationPolicy readOnly = new() { ReadOnly = true, AllowDestructive = true };
			AutomationException roEx = Assert.Throws<AutomationException>( () =>
				AutomationPathGuard.EnforceScreenshotSavePolicy( readOnly, newFile ) );
			Assert.Equal( AutomationErrorCodes.Disabled, roEx.Code );

			AutomationPolicy noDestructive = new() { ReadOnly = false, AllowDestructive = false };
			AutomationException newBlockedEx = Assert.Throws<AutomationException>( () =>
				AutomationPathGuard.EnforceScreenshotSavePolicy( noDestructive, newFile ) );
			Assert.Equal( AutomationErrorCodes.Disabled, newBlockedEx.Code );

			AutomationException writeBlockedEx = await Assert.ThrowsAsync<AutomationException>( () =>
				AutomationPathGuard.WriteScreenshotFileAsync( newFile, TestKit.MinimalPng, noDestructive, CancellationToken.None ) );
			Assert.Equal( AutomationErrorCodes.Disabled, writeBlockedEx.Code );
			Assert.False( File.Exists( newFile ) );

			AutomationException overwriteEx = Assert.Throws<AutomationException>( () =>
				AutomationPathGuard.EnforceScreenshotSavePolicy( noDestructive, existingFile ) );
			Assert.Equal( AutomationErrorCodes.Disabled, overwriteEx.Code );
			Assert.Equal( original, await File.ReadAllBytesAsync( existingFile ) );

			AutomationPolicy allowDestructive = new() { ReadOnly = false, AllowDestructive = true };
			Assert.Equal( AutomationErrorCodes.InvalidArguments, Assert.Throws<AutomationException>( () =>
				AutomationPathGuard.EnforceScreenshotSavePolicy( allowDestructive, outsideFile ) ).Code );
			Assert.Equal( AutomationErrorCodes.InvalidArguments, Assert.Throws<AutomationException>( () =>
				AutomationPathGuard.EnforceScreenshotSavePolicy( allowDestructive, nonPngFile ) ).Code );
			Assert.Equal( AutomationErrorCodes.InvalidArguments, Assert.Throws<AutomationException>( () =>
				AutomationPathGuard.EnforceScreenshotSavePolicy( allowDestructive, dir.Combine( "bad\n.png" ) ) ).Code );

			string validatedNew = AutomationPathGuard.EnforceScreenshotSavePolicy( allowDestructive, newFile );
			await AutomationPathGuard.WriteScreenshotFileAsync( validatedNew, TestKit.MinimalPng, allowDestructive, CancellationToken.None );
			Assert.Equal( TestKit.MinimalPng, await File.ReadAllBytesAsync( validatedNew ) );
			if( !OperatingSystem.IsWindows() ) {
				Assert.Equal( UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode( validatedNew ) );
			}

			string validatedExisting = AutomationPathGuard.EnforceScreenshotSavePolicy( allowDestructive, existingFile );
			await AutomationPathGuard.WriteScreenshotFileAsync( validatedExisting, TestKit.MinimalPng, allowDestructive, CancellationToken.None );
			Assert.Equal( TestKit.MinimalPng, await File.ReadAllBytesAsync( validatedExisting ) );
		} finally {
			Environment.SetEnvironmentVariable( AutomationOptions.ScreenshotDirVariable, prevDir );
		}
	}

	[SymlinkFact]
	public void ScreenshotSavePath_RejectsFileAndAncestorDirectorySymlinks()
	{
		using TempDir dir = new( "auto-shot-sym" );
		string? prevDir = Environment.GetEnvironmentVariable( AutomationOptions.ScreenshotDirVariable );
		Environment.SetEnvironmentVariable( AutomationOptions.ScreenshotDirVariable, dir.Path );
		try {
			string targetDir = dir.SubDir( "target-dir" );
			string targetFile = dir.WriteText( "target.png", "target" );
			string linkedFile = dir.Combine( "link.png" );
			string linkedDir = dir.Combine( "link-dir" );
			File.CreateSymbolicLink( linkedFile, targetFile );
			Directory.CreateSymbolicLink( linkedDir, targetDir );

			AutomationPolicy policy = AutomationPolicy.Default;
			AutomationException fileSymEx = Assert.Throws<AutomationException>( () =>
				AutomationPathGuard.EnforceScreenshotSavePolicy( policy, linkedFile ) );
			Assert.Equal( AutomationErrorCodes.InvalidArguments, fileSymEx.Code );

			AutomationException dirSymEx = Assert.Throws<AutomationException>( () =>
				AutomationPathGuard.EnforceScreenshotSavePolicy( policy, Path.Combine( linkedDir, "nested", "shot.png" ) ) );
			Assert.Equal( AutomationErrorCodes.InvalidArguments, dirSymEx.Code );
		} finally {
			Environment.SetEnvironmentVariable( AutomationOptions.ScreenshotDirVariable, prevDir );
		}
	}

	// ------------------------------------------------------------------ M-21

	[Fact]
	public void VmSetPolicy_EnforcesReadOnlyDeniedAndDestructiveRules()
	{
		AutomationPolicy readOnly = new() { ReadOnly = true, AllowDestructive = true };
		AutomationException roEx = Assert.Throws<AutomationException>( () =>
			readOnly.ThrowIfVmMemberRefused( "vm.set", "HackFileManagerViewModel", "ShowInactive" ) );
		Assert.Equal( AutomationErrorCodes.Disabled, roEx.Code );

		AutomationPolicy denied = new()
		{
			ReadOnly = false,
			AllowDestructive = true,
			Denied = new HashSet<string>( [ "ProfileManagerViewModel.*" ], StringComparer.OrdinalIgnoreCase ),
		};
		AutomationException denyEx = Assert.Throws<AutomationException>( () =>
			denied.ThrowIfVmMemberRefused( "vm.set", "ProfileManager", "IsLoggedIn" ) );
		Assert.Equal( AutomationErrorCodes.Disabled, denyEx.Code );

		AutomationPolicy noDestructive = new() { ReadOnly = false, AllowDestructive = false };
		AutomationException destEx = Assert.Throws<AutomationException>( () =>
			noDestructive.ThrowIfVmMemberRefused( "vm.set", "HackFileManagerViewModel", "DeleteFilter" ) );
		Assert.Equal( AutomationErrorCodes.Disabled, destEx.Code );
	}

	// ------------------------------------------------------------------ helpers

	private sealed class SampleVmForRedaction
	{
		public int CustomSecretGetterCalls { get; private set; }
		public string OdooPass { get; set; } = "top-secret";
		public string ApiKey { get; set; } = "api-secret";
		[AutomationSensitive]
		public string CustomSecret
		{
			get
			{
				CustomSecretGetterCalls++;
				return "never-read";
			}
		}
		public bool HasPassword { get; set; } = true;
		public string KeyGesture { get; set; } = "Ctrl+S";
	}

	private sealed class LockedFakeWorkflowService( IPdmOperationLock operationLock ) : IPdmWorkflowService
	{
		public IPdmOperationLock OperationLock { get; } = operationLock;
		public event Action? ResumableDownloadChanged { add { } remove { } }
		public bool HasActiveCommit => false;

		public Task<IReadOnlyList<int>> GetDirectoryEntryIdsAsync( int dirId, bool withSubs, bool withDel = false )
			=> Task.FromResult<IReadOnlyList<int>>( [] );
		public Task<IReadOnlyList<int>> GetDirectoryEntryIdsAsync( int dirId, bool withSubs, bool withDel, CancellationToken ct )
			=> Task.FromResult<IReadOnlyList<int>>( [] );
		public Task GetLatestAsync( IReadOnlyList<int> entryIds ) => Task.CompletedTask;
		public Task GetLatestAsync( IReadOnlyList<int> entryIds, CancellationToken ct ) => Task.CompletedTask;
		public Task CheckoutAsync( IReadOnlyList<int> entryIds ) => Task.CompletedTask;
		public Task CheckoutAsync( IReadOnlyList<int> entryIds, CancellationToken ct ) => Task.CompletedTask;
		public Task CheckoutAsync( IReadOnlyList<int> entryIds, bool deps, CancellationToken ct = default ) => Task.CompletedTask;
		public Task CheckoutLatestAsync( IReadOnlyList<int> entryIds ) => Task.CompletedTask;
		public Task CheckoutLatestAsync( IReadOnlyList<int> entryIds, CancellationToken ct ) => Task.CompletedTask;
		public Task CheckoutLatestAsync( IReadOnlyList<int> entryIds, bool deps, CancellationToken ct = default ) => Task.CompletedTask;
		public Task UnCheckoutAsync( IReadOnlyList<int> entryIds ) => Task.CompletedTask;
		public Task UnCheckoutAsync( IReadOnlyList<int> entryIds, CancellationToken ct ) => Task.CompletedTask;
		public Task UnCheckoutAsync( IReadOnlyList<int> entryIds, bool deps, bool revert = false, CancellationToken ct = default )
			=> Task.CompletedTask;
		public Task<CheckoutPlan> PlanCheckoutAsync( IReadOnlyList<int> entryIds, bool co, bool deps = false, CancellationToken ct = default )
			=> Task.FromResult( new CheckoutPlan( entryIds, [], [] ) );
		public Task CommitAsync( IEnumerable<HackFile> hackFiles ) => Task.CompletedTask;
		public Task CommitAsync( IEnumerable<HackFile> hackFiles, CancellationToken ct ) => Task.CompletedTask;
		public Task<HashSet<HackFile>> CollectCommitFilesAsync( IEnumerable<EntryRow> entries, CancellationToken ct = default )
			=> Task.FromResult<HashSet<HackFile>>( [] );
		public Task<List<HackFile>> CollectFolderCommitFilesAsync( string folderPath, CancellationToken ct = default )
			=> Task.FromResult<List<HackFile>>( [] );
		public Task LogicalDeleteAsync( IReadOnlyList<int> entryIds ) => Task.CompletedTask;
		public Task LogicalDeleteAsync( IReadOnlyList<int> entryIds, CancellationToken ct ) => Task.CompletedTask;
		public Task RestoreDeletedInDirectoryAsync( int dirId, bool withSubs = false ) => Task.CompletedTask;
		public Task RestoreDeletedInDirectoryAsync( int dirId, bool withSubs, CancellationToken ct ) => Task.CompletedTask;
		public Task<bool> IsCurrentUserPdmAdminAsync() => Task.FromResult( false );
		public Task<bool> IsCurrentUserPdmAdminAsync( CancellationToken ct ) => Task.FromResult( false );
		public Task<bool> PermanentDeleteAsync( IReadOnlyList<int> entryIds ) => Task.FromResult( false );
		public Task<bool> PermanentDeleteAsync( IReadOnlyList<int> entryIds, CancellationToken ct ) => Task.FromResult( false );
		public Task<VersionDownloadPlan?> PlanVersionDownloadAsync( int versionId ) => Task.FromResult<VersionDownloadPlan?>( null );
		public Task<VersionDownloadPlan?> PlanVersionDownloadAsync( int versionId, CancellationToken ct ) => Task.FromResult<VersionDownloadPlan?>( null );
		public Task<IReadOnlyList<int>> DownloadVersionsAsync( IReadOnlyList<int> ids ) => Task.FromResult<IReadOnlyList<int>>( [] );
		public Task<IReadOnlyList<int>> DownloadVersionsAsync( IReadOnlyList<int> ids, CancellationToken ct ) => Task.FromResult<IReadOnlyList<int>>( [] );
		public DownloadResumeState? GetResumableDownload() => null;
		public Task<bool> ResumeDownloadAsync() => Task.FromResult( false );
		public Task<bool> ResumeDownloadAsync( CancellationToken ct ) => Task.FromResult( false );
		public void ClearResumableDownload() { }
		public bool PrepareForShutdown() => true;
		public Task WaitActiveCommitCleanupAsync( TimeSpan timeout ) => Task.CompletedTask;
	}

	private sealed class RecordingEntryFileService : IEntryFileService
	{
		public List<string> OpenedFiles { get; } = [];
		public List<int> OpenedRemoteEntryIds { get; } = [];
		public Result<bool> NextRemoteResult { get; set; } = Result<bool>.Success( true );

		public string? ResolveLocalDirectory( string? nodePath ) => PwaPaths.ToAbsolute( nodePath );
		public Task<IReadOnlyList<string>> OpenEntriesAsync(
			IEnumerable<EntryRow> entries, EntryOpenMode mode, CancellationToken token = default )
			=> Task.FromResult<IReadOnlyList<string>>( [] );
		public IReadOnlyList<string> OpenContainingFolders( IEnumerable<EntryRow> entries ) => [];
		public bool OpenFolder( string path ) => true;
		public bool OpenFile( string path )
		{
			this.OpenedFiles.Add( path );
			return true;
		}
		public Task<Result<bool>> OpenLatestRemoteAsync( int entryId, CancellationToken token = default )
		{
			this.OpenedRemoteEntryIds.Add( entryId );
			return Task.FromResult( this.NextRemoteResult );
		}
		public List<FileInfo> FindLocalFiles( string directory, IEnumerable<EntryRow> entries ) => [];
		public void DeleteFiles( IEnumerable<FileInfo> files ) { }
		public int? CountFiles( string directory ) => 0;
		public void DeleteDirectory( string directory ) { }
		public Task<HpVersion?> GetVersionAsync( int versionId ) => Task.FromResult<HpVersion?>( null );
		public bool HasConflictingLocalCopy( HpVersion version ) => false;
		public Task<Result<string>> DownloadVersionAsync( HpVersion version, bool toTemp, CancellationToken token = default )
			=> Task.FromResult( Result<string>.Fail( "stub" ) );
		public Result<VersionMovePlan> PlanMove( HpVersion version, bool toTemp )
			=> Result<VersionMovePlan>.Fail( "stub" );
		public Task<Result<bool>> ExecuteMoveAsync( HpVersion version, VersionMovePlan plan, CancellationToken token = default )
			=> Task.FromResult( Result<bool>.Success( true ) );
	}

	private sealed class RecordingEntryDetails : IQueryEntryDetails
	{
		public List<(int VersionId, byte[] Bytes)> UploadedPreviews { get; } = [];
		public Dictionary<int, string> VersionNamesByEntryId { get; } = [];

		public Task<List<HistoryRow>> GetHistoryAsync( EntryRow entry, CancellationToken token = default )
			=> Task.FromResult<List<HistoryRow>>( [] );
		public Task<List<ParentRow>> GetParentsAsync( EntryRow entry, CancellationToken token = default )
			=> Task.FromResult<List<ParentRow>>( [] );
		public Task<List<ChildrenRow>> GetChildrenAsync( EntryRow entry, CancellationToken token = default )
			=> Task.FromResult<List<ChildrenRow>>( [] );
		public Task<List<PropertiesRow>> GetPropertiesAsync( EntryRow entry, CancellationToken token = default )
			=> Task.FromResult<List<PropertiesRow>>( [] );
		public Task<List<VersionRow>> GetVersionInfoAsync( EntryRow entry, CancellationToken token = default )
		{
			if( entry.Id is int id && this.VersionNamesByEntryId.TryGetValue( id, out string? name ) ) {
				return Task.FromResult<List<VersionRow>>( [ new VersionRow { Id = id * 10, Name = name } ] );
			}
			return Task.FromResult<List<VersionRow>>( [] );
		}
		public ValueTask<byte[]?> GetPreviewImageAsync( int? versionId, CancellationToken token = default )
			=> ValueTask.FromResult<byte[]?>( null );
		public ValueTask<byte[]?> GetLocalPreviewImageAsync( string? filePath, CancellationToken token = default )
			=> ValueTask.FromResult<byte[]?>( null );
		public Task<Result<bool>> UploadPreviewImageAsync( int versionId, byte[] imageBytes, CancellationToken token = default )
		{
			this.UploadedPreviews.Add( ( versionId, imageBytes ) );
			return Task.FromResult( Result<bool>.Success( true ) );
		}
	}
}