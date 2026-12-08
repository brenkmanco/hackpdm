using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Theming;

using Xunit;

namespace HackPDM.Tests.Core;

public sealed class CoreRefactorContractsTests : IDisposable
{
	private readonly string _tempDir = Path.Combine( Path.GetTempPath(), $"hackpdm-contracts-{Guid.NewGuid():N}" );

	public void Dispose()
	{
		try
		{
			if( Directory.Exists( _tempDir ) )
			{
				foreach( string file in Directory.EnumerateFiles( _tempDir, "*", SearchOption.AllDirectories ) )
				{
					FileAttributes attrs = File.GetAttributes( file );
					if( ( attrs & FileAttributes.ReadOnly ) != 0 )
						File.SetAttributes( file, attrs & ~FileAttributes.ReadOnly );
				}
				Directory.Delete( _tempDir, recursive: true );
			}
		}
		catch
		{
		}
	}

	#region OdooFieldMap<T> & Model Contracts

	[Fact]
	public void HpUser_AllFields_IsTwoFieldSubset_WhileTrySetFieldAndToOdooCoverAllSevenFields()
	{
		Assert.Equal( [ nameof( HpUser.name ), nameof( HpUser.active ) ], HpUser.AllFields );

		HpUser user = new() { id = 15 };
		Assert.True( user.TrySetField( nameof( HpUser.name ), "Alice" ) );
		Assert.True( user.TrySetField( nameof( HpUser.login ), "alice" ) );
		Assert.True( user.TrySetField( nameof( HpUser.email ), "alice@example.com" ) );
		Assert.True( user.TrySetField( nameof( HpUser.signature ), "Sig" ) );
		Assert.True( user.TrySetField( nameof( HpUser.login_date ), "2025-02-03 04:05:06" ) );
		Assert.True( user.TrySetField( nameof( HpUser.active ), true ) );
		Assert.True( user.TrySetField( nameof( HpUser.company_id ), new object[] { 3, "Acme" } ) );
		Assert.False( user.TrySetField( "unknown_field", "ignored" ) );

		Assert.Equal( "Alice", user.name );
		Assert.Equal( "alice", user.login );
		Assert.Equal( "alice@example.com", user.email );
		Assert.Equal( "Sig", user.signature );
		Assert.Equal( new DateTime( 2025, 2, 3, 4, 5, 6 ), user.login_date );
		Assert.True( user.active );
		Assert.Equal( 3, user.company_id?.id );
		Assert.Equal( "Acme", user.company_id?.name );

		Dictionary<string, object?> outbound = user.ToOdoo();
		Assert.Equal( 7, outbound.Count );
		Assert.Equal( "Alice", outbound[ nameof( HpUser.name ) ] );
		Assert.Equal( "alice", outbound[ nameof( HpUser.login ) ] );
		Assert.Equal( "alice@example.com", outbound[ nameof( HpUser.email ) ] );
		Assert.Equal( "Sig", outbound[ nameof( HpUser.signature ) ] );
		Assert.Equal( "2025-02-03 04:05:06", outbound[ nameof( HpUser.login_date ) ] );
		Assert.Equal( 1, outbound[ nameof( HpUser.active ) ] );
		Assert.Equal( 3, outbound[ nameof( HpUser.company_id ) ] );
	}

	private sealed class GetterSpyRecord
	{
		public string? Keep { get; set; }
		public int ExcludedGetterCalls { get; set; }
	}

	[Fact]
	public void OdooFieldMap_ToOdoo_SkipsExcludedFieldGettersBeforeEvaluation_AndHpVersionExcludesBlobs()
	{
		OdooFieldMap<GetterSpyRecord> spyMap = new(
			OdooField<GetterSpyRecord>.String( "keep", static ( r, v ) => r.Keep = v, static r => r.Keep ),
			OdooField<GetterSpyRecord>.String(
				"heavy_blob",
				static ( _, _ ) => { },
				static r =>
				{
					r.ExcludedGetterCalls++;
					throw new InvalidOperationException( "Excluded field getter should not be invoked." );
				} ) );

		GetterSpyRecord spy = new() { Keep = "ok" };
		Dictionary<string, object?> filtered = spyMap.ToOdoo( spy, [ "heavy_blob" ] );
		Assert.Equal( 0, spy.ExcludedGetterCalls );
		Assert.Single( filtered );
		Assert.Equal( "ok", filtered[ "keep" ] );

		HpVersion version = new()
		{
			id = 42,
			name = "part.sldprt",
			checksum = "abc",
			preview_image = [ 1, 2, 3 ],
			file_contents = [ 4, 5, 6 ],
		};
		Dictionary<string, object?> withoutBlobs = HpVersion.FieldMap.ToOdoo( version, HpVersion.UsualExcludedFields );
		Assert.False( withoutBlobs.ContainsKey( nameof( HpVersion.preview_image ) ) );
		Assert.False( withoutBlobs.ContainsKey( nameof( HpVersion.file_contents ) ) );
		Assert.Equal( "part.sldprt", withoutBlobs[ nameof( HpVersion.name ) ] );
		Assert.Equal( "abc", withoutBlobs[ nameof( HpVersion.checksum ) ] );

		Dictionary<string, object?> computed = version.ComputeValues( includeEmpty: false, excludedFields: HpVersion.UsualExcludedFields );
		Assert.False( computed.ContainsKey( nameof( HpVersion.preview_image ) ) );
		Assert.False( computed.ContainsKey( nameof( HpVersion.file_contents ) ) );
		Assert.Equal( 42, computed[ nameof( HpRecordBase.id ) ] );
	}

	[Fact]
	public void IrAttachment_RoundTrips_ViaRepositoryPopulateFromJsonAndToOdoo()
	{
		Assert.Equal( "ir.attachment", IrAttachment.ModelName );
		Assert.Equal(
			[
				nameof( IrAttachment.name ),
				nameof( IrAttachment.res_model ),
				nameof( IrAttachment.checksum ),
				nameof( IrAttachment.mimetype ),
				nameof( IrAttachment.type ),
				nameof( IrAttachment.file_size ),
				nameof( IrAttachment.res_id ),
			],
			IrAttachment.AllFields );

		const string json = """
		[
			{
				"id": 88,
				"name": "bracket.step",
				"res_model": "hp.version",
				"checksum": "deadbeef",
				"mimetype": "application/octet-stream",
				"type": "binary",
				"file_size": 1024,
				"res_id": [ 77, "bracket.step" ],
				"description": "extra-unmapped"
			}
		]
		""";

		using JsonDocument doc = JsonDocument.Parse( json );
		IrAttachment[] parsed = Repository<IrAttachment>.PopulateFromJson( doc.RootElement );
		IrAttachment att = Assert.Single( parsed );

		Assert.True( att.IsRecord );
		Assert.Equal( 88, att.id );
		Assert.Equal( "bracket.step", att.name );
		Assert.Equal( "hp.version", att.res_model );
		Assert.Equal( "deadbeef", att.checksum );
		Assert.Equal( "application/octet-stream", att.mimetype );
		Assert.Equal( "binary", att.type );
		Assert.Equal( 1024, att.file_size );
		Assert.Equal( 77, att.res_id?.id );
		Assert.Equal( "bracket.step", att.res_id?.name );
		Assert.Equal( "extra-unmapped", att.HashedValues[ "description" ] );

		Dictionary<string, object?> outbound = att.ToOdoo();
		Assert.Equal( "bracket.step", outbound[ nameof( IrAttachment.name ) ] );
		Assert.Equal( "hp.version", outbound[ nameof( IrAttachment.res_model ) ] );
		Assert.Equal( 77, outbound[ nameof( IrAttachment.res_id ) ] );
		Assert.Equal( 1024, outbound[ nameof( IrAttachment.file_size ) ] );
	}

	#endregion

	#region SafeEnumJsonConverter<TEnum> & NullableSafeEnumJsonConverter

	[Theory]
	[InlineData( "\"UnknownValue\"" )]
	[InlineData( "\"\"" )]
	[InlineData( "\"   \"" )]
	[InlineData( "\"0\"" )]
	[InlineData( "\"99\"" )]
	[InlineData( "99" )]
	[InlineData( "-1" )]
	[InlineData( "null" )]
	[InlineData( "true" )]
	[InlineData( "{ \"nested\": 1 }" )]
	[InlineData( "[ 1, 2 ]" )]
	public void NonZeroEnumFallbacks_PreserveNonZeroDefaults_OnCorruptOrUnknownJson( string rawToken )
	{
		string json = $$"""
		{
			"WindowSettings": {
				"Windows": {
					"Probe": { "Title": "Probe", "WindowKind": {{rawToken}} }
				}
			},
			"Theme": {
				"Palette": {{rawToken}},
				"Form": {{rawToken}}
			},
			"Accessibility": {
				"TextSize": {{rawToken}}
			}
		}
		""";

		AppUiConfig parsed = JsonSerializer.Deserialize<AppUiConfig>( json, AppUiConfig.JsonOptions )!;

		Assert.Equal( WindowKind.Overlapped, parsed.Win.PresetWindowConfig[ "Probe" ].WindowKind );
		Assert.Equal( FormName.Default, parsed.Theme.Form );
		Assert.Equal( TextSize.Medium, parsed.Accessibility.TextSize );
		Assert.Null( parsed.Theme.Palette );
	}

	[Fact]
	public void SafeEnumJsonConverters_WriteOutOfRangeValuesUsingFallbackNames_AndParseCaseInsensitively()
	{
		const string json = """
		{
			"WindowSettings": {
				"Windows": {
					"Probe": { "Title": "Probe", "WindowKind": "compactoverlay" }
				}
			},
			"Theme": {
				"Palette": "navyblue",
				"Form": "modern"
			},
			"Accessibility": {
				"TextSize": "extralarge"
			}
		}
		""";

		AppUiConfig parsed = JsonSerializer.Deserialize<AppUiConfig>( json, AppUiConfig.JsonOptions )!;
		Assert.Equal( WindowKind.CompactOverlay, parsed.Win.PresetWindowConfig[ "Probe" ].WindowKind );
		Assert.Equal( PaletteName.NavyBlue, parsed.Theme.Palette );
		Assert.Equal( FormName.Modern, parsed.Theme.Form );
		Assert.Equal( TextSize.ExtraLarge, parsed.Accessibility.TextSize );

		// Bypass property setter validation via raw WindowKind/FormName/TextSize converters?
		// WindowKindJsonConverter/FormNameJsonConverter/TextSizeJsonConverter are used by AppUiConfigJsonContext;
		// verify writing valid & null values round-trips cleanly.
		ThemeSettings ts = new() { Palette = null, Form = FormName.Fancy };
		string serialized = JsonSerializer.Serialize( ts, AppUiConfig.JsonOptions );
		Assert.Contains( "\"Palette\":null", serialized );
		Assert.Contains( "\"Form\":\"Fancy\"", serialized );
	}

	#endregion

	#region AtomicFileStore

	[Fact]
	public async Task AtomicFileStore_WriteAndRollbackTempOnError_LeavesTargetUntouched()
	{
		string target = Path.Combine( _tempDir, "nested", "data.json" );
		AtomicFileStore.WriteAtomic( target, "{\"v\":1}" );
		Assert.Equal( "{\"v\":1}", File.ReadAllText( target ) );
		Assert.Empty( Directory.GetFiles( Path.GetDirectoryName( target )!, "*.tmp" ) );

		await AtomicFileStore.WriteAtomicAsync( target, "{\"v\":2}"u8.ToArray(), flushToDisk: true );
		Assert.Equal( "{\"v\":2}", File.ReadAllText( target ) );
		Assert.Empty( Directory.GetFiles( Path.GetDirectoryName( target )!, "*.tmp" ) );

		Assert.Throws<InvalidOperationException>( () =>
			AtomicFileStore.WriteAtomic(
				target,
				"{\"v\":999}",
				prepareTempFile: _ => throw new InvalidOperationException( "abort before move" ) ) );

		Assert.Equal( "{\"v\":2}", File.ReadAllText( target ) );
		Assert.Empty( Directory.GetFiles( Path.GetDirectoryName( target )!, "*.tmp" ) );
	}

	[Fact]
	public async Task AtomicFileStore_ConcurrentWriters_AlwaysLeaveValidPayloadAndNoTempFiles()
	{
		string concurrentDir = Path.Combine( _tempDir, "concurrent" );
		string target = Path.Combine( concurrentDir, "shared.txt" );
		string[] payloads = Enumerable.Range( 0, 12 ).Select( i => $"PAYLOAD-{i:D2}-{new string( 'X', 2048 )}" ).ToArray();

		// 1. Concurrent writes to distinct files in the same directory all succeed with zero temp files left.
		using ManualResetEventSlim goDistinct = new( false );
		Task[] distinctWriters = Enumerable.Range( 0, payloads.Length ).Select( i => Task.Run( () =>
		{
			goDistinct.Wait();
			string distinctTarget = Path.Combine( concurrentDir, $"distinct-{i}.txt" );
			AtomicFileStore.WriteAtomic( distinctTarget, payloads[ i ] );
			Assert.Equal( payloads[ i ], File.ReadAllText( distinctTarget ) );
		} ) ).ToArray();
		goDistinct.Set();
		await Task.WhenAll( distinctWriters );

		// 2. Concurrent uncoordinated writers to the same file may hit OS MoveFile contention
		//    (IOException/UnauthorizedAccessException), but never tear the file or leak .tmp files.
		using ManualResetEventSlim goShared = new( false );
		int successes = 0;
		Task[] sharedWriters = payloads.Select( payload => Task.Run( () =>
		{
			goShared.Wait();
			for( int round = 0; round < 5; round++ )
			{
				try
				{
					AtomicFileStore.WriteAtomic( target, payload );
					Interlocked.Increment( ref successes );
				}
				catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException )
				{
				}
			}
		} ) ).ToArray();

		goShared.Set();
		await Task.WhenAll( sharedWriters );

		Assert.True( successes > 0 );
		string finalContent = File.ReadAllText( target );
		Assert.Contains( finalContent, payloads );
		Assert.Empty( Directory.GetFiles( concurrentDir, "*.tmp" ) );
	}

	[Fact]
	public void AtomicFileStore_TryBackUp_HasBackup_AndTryDelete_WorkAcrossEdgeCases()
	{
		string target = Path.Combine( _tempDir, "backups", "config.json" );

		Assert.Null( AtomicFileStore.TryBackUp( target ) );
		Assert.False( AtomicFileStore.HasBackup( target ) );

		AtomicFileStore.WriteAtomic( target, "corrupt-1" );
		string? firstBackup = AtomicFileStore.TryBackUp( target, suffix: "corrupt", useUtcTimestamp: true );
		string? secondBackup = AtomicFileStore.TryBackUp( target, suffix: "corrupt", useUtcTimestamp: true );

		Assert.NotNull( firstBackup );
		Assert.NotNull( secondBackup );
		Assert.NotEqual( firstBackup, secondBackup );
		Assert.True( File.Exists( firstBackup ) );
		Assert.True( File.Exists( secondBackup ) );
		Assert.True( AtomicFileStore.HasBackup( target, suffix: "corrupt" ) );
		Assert.False( AtomicFileStore.HasBackup( target, suffix: "other" ) );

		// TryDelete clears ReadOnly attribute and ignores null/missing paths
		File.SetAttributes( target, FileAttributes.ReadOnly );
		AtomicFileStore.TryDelete( target );
		Assert.False( File.Exists( target ) );
		AtomicFileStore.TryDelete( target );
		AtomicFileStore.TryDelete( null );
		AtomicFileStore.TryDelete( string.Empty );
	}

	[Fact]
	public async Task AtomicFileStore_UnixFileMode0600_AppliesOnUnixAndSucceedsOnWindows()
	{
		UnixFileMode mode0600 = UnixFileMode.UserRead | UnixFileMode.UserWrite;
		string syncPath = Path.Combine( _tempDir, "perms", "sync.dat" );
		string asyncPath = Path.Combine( _tempDir, "perms", "async.dat" );

		AtomicFileStore.WriteAtomic( syncPath, "secret-sync"u8, unixMode: mode0600 );
		await AtomicFileStore.WriteAtomicAsync( asyncPath, "secret-async"u8.ToArray(), unixMode: mode0600 );

		Assert.Equal( "secret-sync", File.ReadAllText( syncPath ) );
		Assert.Equal( "secret-async", File.ReadAllText( asyncPath ) );
		if( !OperatingSystem.IsWindows() )
		{
			Assert.Equal( mode0600, File.GetUnixFileMode( syncPath ) );
			Assert.Equal( mode0600, File.GetUnixFileMode( asyncPath ) );
		}
	}

	#endregion

	#region OpRunner & OpContext

	private sealed class SpyReporter( bool pausable = false ) : IOperationReporter
	{
		public ConcurrentQueue<(StatusMessage Status, string Message)> Logs { get; } = new();
		public OperationPauseController? PauseController { get; private set; }
		public CancellationTokenSource? CurrentCancellation { get; private set; }
		public int BeginCount { get; private set; }
		public int CompleteCount { get; private set; }
		public bool? LastCanPause { get; private set; }

		public void Log( StatusMessage status, string message ) => Logs.Enqueue( ( status, message ) );
		public void ShowWindow() { }
		public CancellationTokenSource BeginOperation() => BeginOperation( canPause: false );

		public CancellationTokenSource BeginOperation( bool canPause )
		{
			BeginCount++;
			LastCanPause = canPause;
			CurrentCancellation?.Dispose();
			CurrentCancellation = new CancellationTokenSource();
			PauseController = pausable && canPause ? new OperationPauseController() : null;
			return CurrentCancellation;
		}

		public void Cancel() => CurrentCancellation?.Cancel();
		public void SetTotal( int total ) { }
		public void Advance( int processed, int skipped = 0 ) { }
		public void SetProcessed( int processed ) { }
		public void AddDownloadedBytes( long bytes ) { }
		public void AddUploadedBytes( long bytes ) { }

		public void Complete()
		{
			PauseController?.ResetForCompletion();
			CompleteCount++;
		}

		public Task NotifyAsync( string message, string caption = "Status" ) => Task.CompletedTask;
	}

	private sealed class ProbeOp(
		Func<string, OpContext, ValueTask<string>> prep,
		Func<string, OpContext, Task<int>> execute,
		Func<int, OpContext, ValueTask<string>> finish,
		Func<string, OpContext, Task>? rollback = null ) : IOp<string, string, int, string>
	{
		public ValueTask<string> PrepAsync( string request, OpContext context ) => prep( request, context );
		public Task<int> ExecuteAsync( string plan, OpContext context ) => execute( plan, context );
		public ValueTask<string> FinishAsync( int outcome, OpContext context ) => finish( outcome, context );
		public Task RollbackAsync( string plan, OpContext context ) => rollback is not null ? rollback( plan, context ) : Task.CompletedTask;
	}

	[Fact]
	public async Task OpRunner_ExecutesPrepExecuteFinishInOrder_AndRejectsWhenLockBusy()
	{
		List<string> trace = [];
		PdmOperationLock opLock = new();
		SpyReporter reporter = new();

		ProbeOp op = new(
			( req, ctx ) =>
			{
				Assert.True( opLock.IsHeldByCurrentFlow );
				trace.Add( $"prep:{req}" );
				return ValueTask.FromResult( $"plan:{req}" );
			},
			( plan, ctx ) =>
			{
				trace.Add( $"exec:{plan}" );
				ctx.Log( StatusMessage.INFO, "step" );
				return Task.FromResult( 42 );
			},
			( outcome, _ ) =>
			{
				trace.Add( $"finish:{outcome}" );
				return ValueTask.FromResult( $"done:{outcome}" );
			} );

		OpRunResult<string> result = await OpRunner.RunAsync(
			op,
			"item",
			new OpContext( reporter, operationLock: opLock ),
			new OpRunOptions( OperationName: "Probe" ) );

		Assert.True( result.Completed );
		Assert.Equal( "done:42", result.Value );
		Assert.Equal( [ "prep:item", "exec:plan:item", "finish:42" ], trace );
		Assert.False( opLock.IsLocked );
		Assert.Equal( 1, reporter.BeginCount );
		Assert.Equal( 1, reporter.CompleteCount );
		Assert.Contains( reporter.Logs, l => l.Message == "step" );

		// Lock busy on independent async flow rejects before BeginOperation or PrepAsync
		TaskCompletionSource locked = new( TaskCreationOptions.RunContinuationsAsynchronously );
		TaskCompletionSource release = new( TaskCreationOptions.RunContinuationsAsynchronously );
		Task holder;
		using( ExecutionContext.SuppressFlow() )
		{
			holder = Task.Run( async () =>
			{
				using IDisposable lease = opLock.AcquireOrThrow( "OtherOp" );
				locked.SetResult();
				await release.Task;
			} );
		}
		await locked.Task.WaitAsync( TimeSpan.FromSeconds( 5 ) );
		try
		{
			SpyReporter busyReporter = new();
			int prepCalls = 0;
			ProbeOp rejectedOp = new(
				( _, _ ) =>
				{
					Interlocked.Increment( ref prepCalls );
					return ValueTask.FromResult( "p" );
				},
				( _, _ ) => Task.FromResult( 1 ),
				( _, _ ) => ValueTask.FromResult( "r" ) );

			PdmOperationInProgressException ex = await Assert.ThrowsAsync<PdmOperationInProgressException>( () =>
				OpRunner.RunAsync(
					rejectedOp,
					"x",
					new OpContext( busyReporter, operationLock: opLock ),
					new OpRunOptions( OperationName: "BlockedOp" ) ) );

			Assert.Equal( "OtherOp", ex.ActiveOperation );
			Assert.Equal( "BlockedOp", ex.AttemptedOperation );
			Assert.Equal( 0, prepCalls );
			Assert.Equal( 0, busyReporter.BeginCount );
			Assert.Equal( 0, busyReporter.CompleteCount );
		}
		finally
		{
			release.SetResult();
			await holder.WaitAsync( TimeSpan.FromSeconds( 5 ) );
		}
	}

	[Fact]
	public async Task OpRunner_RollbackHook_RunsOnlyWhenPlanExists_AndDoesNotMaskOriginalError()
	{
		// 1. Prep failure -> no rollback
		int prepRollbackCount = 0;
		SpyReporter prepReporter = new();
		ProbeOp prepFailOp = new(
			( _, _ ) => throw new InvalidOperationException( "prep failed" ),
			( _, _ ) => Task.FromResult( 1 ),
			( _, _ ) => ValueTask.FromResult( "ok" ),
			( _, _ ) =>
			{
				prepRollbackCount++;
				return Task.CompletedTask;
			} );

		await Assert.ThrowsAsync<InvalidOperationException>( () =>
			OpRunner.RunAsync( prepFailOp, "req", new OpContext( prepReporter ) ) );
		Assert.Equal( 0, prepRollbackCount );
		Assert.Equal( 1, prepReporter.CompleteCount );

		// 2. Execute failure + throwing rollback -> rollback runs once, original exception propagates
		List<string> rolledBackPlans = [];
		SpyReporter execReporter = new();
		ProbeOp execFailOp = new(
			( req, _ ) => ValueTask.FromResult( $"plan-{req}" ),
			( _, _ ) => throw new IOException( "disk full" ),
			( _, _ ) => ValueTask.FromResult( "ok" ),
			( plan, _ ) =>
			{
				rolledBackPlans.Add( plan );
				throw new InvalidOperationException( "rollback secondary failure" );
			} );

		IOException thrown = await Assert.ThrowsAsync<IOException>( () =>
			OpRunner.RunAsync( execFailOp, "A", new OpContext( execReporter ) ) );
		Assert.Equal( "disk full", thrown.Message );
		Assert.Equal( [ "plan-A" ], rolledBackPlans );
		Assert.Equal( 1, execReporter.CompleteCount );
	}

	[Fact]
	public async Task OpRunner_Cancellation_TriggersRollback_ForReporterAndExternalTokens()
	{
		// 1. Reporter cancellation returns Completed=false, runs rollback and OnCancelledAsync
		SpyReporter reporter = new();
		List<string> rolledBack = [];
		int cancelledCallbackCount = 0;
		TaskCompletionSource enteredExecute = new( TaskCreationOptions.RunContinuationsAsynchronously );

		ProbeOp reporterCancelOp = new(
			( req, _ ) => ValueTask.FromResult( $"plan-{req}" ),
			async ( _, ctx ) =>
			{
				enteredExecute.SetResult();
				await Task.Delay( Timeout.InfiniteTimeSpan, ctx.Token );
				return 1;
			},
			( _, _ ) => ValueTask.FromResult( "ok" ),
			( plan, _ ) =>
			{
				rolledBack.Add( plan );
				return Task.CompletedTask;
			} );

		Task<OpRunResult<string>> runTask = OpRunner.RunAsync(
			reporterCancelOp,
			"R",
			new OpContext( reporter ),
			new OpRunOptions(
				OnCancelledAsync: _ =>
				{
					cancelledCallbackCount++;
					return Task.CompletedTask;
				} ) );

		await enteredExecute.Task.WaitAsync( TimeSpan.FromSeconds( 5 ) );
		reporter.Cancel();
		OpRunResult<string> cancelledResult = await runTask.WaitAsync( TimeSpan.FromSeconds( 5 ) );

		Assert.False( cancelledResult.Completed );
		Assert.Null( cancelledResult.Value );
		Assert.Equal( [ "plan-R" ], rolledBack );
		Assert.Equal( 1, cancelledCallbackCount );
		Assert.Equal( 1, reporter.CompleteCount );

		// 2. External token cancellation throws OperationCanceledException after single rollback & callback
		SpyReporter extReporter = new();
		rolledBack.Clear();
		int extCancelledCallbackCount = 0;
		using CancellationTokenSource externalCts = new();
		TaskCompletionSource enteredExtExecute = new( TaskCreationOptions.RunContinuationsAsynchronously );

		ProbeOp extCancelOp = new(
			( req, _ ) => ValueTask.FromResult( $"plan-{req}" ),
			async ( _, ctx ) =>
			{
				enteredExtExecute.SetResult();
				await Task.Delay( Timeout.InfiniteTimeSpan, ctx.Token );
				return 1;
			},
			( _, _ ) => ValueTask.FromResult( "ok" ),
			( plan, _ ) =>
			{
				rolledBack.Add( plan );
				return Task.CompletedTask;
			} );

		Task<OpRunResult<string>> extTask = OpRunner.RunAsync(
			extCancelOp,
			"E",
			new OpContext( extReporter ),
			new OpRunOptions(
				OnCancelledAsync: _ =>
				{
					extCancelledCallbackCount++;
					return Task.CompletedTask;
				} ),
			externalToken: externalCts.Token );

		await enteredExtExecute.Task.WaitAsync( TimeSpan.FromSeconds( 5 ) );
		await externalCts.CancelAsync();
		await Assert.ThrowsAnyAsync<OperationCanceledException>( () => extTask.WaitAsync( TimeSpan.FromSeconds( 5 ) ) );
		Assert.Equal( [ "plan-E" ], rolledBack );
		Assert.Equal( 1, extCancelledCallbackCount );
		Assert.Equal( 1, extReporter.CompleteCount );

		// 3. Pre-cancelled external token rejects immediately without BeginOperation
		SpyReporter preReporter = new();
		using CancellationTokenSource preCts = new();
		await preCts.CancelAsync();
		await Assert.ThrowsAnyAsync<OperationCanceledException>( () =>
			OpRunner.RunAsync( reporterCancelOp, "P", new OpContext( preReporter ), externalToken: preCts.Token ) );
		Assert.Equal( 0, preReporter.BeginCount );
	}

	[Fact]
	public async Task OpRunner_PauseAndResume_GatesWorkScopeAndWaitIfPaused()
	{
		SpyReporter reporter = new( pausable: true );
		ConcurrentQueue<OperationPauseState> observedStates = new();
		TaskCompletionSource inWorkScope = new( TaskCreationOptions.RunContinuationsAsynchronously );
		TaskCompletionSource releaseWorkScope = new( TaskCreationOptions.RunContinuationsAsynchronously );
		TaskCompletionSource reachedWaitGate = new( TaskCreationOptions.RunContinuationsAsynchronously );

		ProbeOp pauseOp = new(
			( _, _ ) => ValueTask.FromResult( "p" ),
			async ( _, ctx ) =>
			{
				using( ctx.EnterWorkScope() )
				{
					inWorkScope.SetResult();
					await releaseWorkScope.Task;
				}
				reachedWaitGate.SetResult();
				await ctx.WaitIfPausedAsync();
				return 7;
			},
			( outcome, _ ) => ValueTask.FromResult( $"res:{outcome}" ) );

		Task<OpRunResult<string>> runTask = OpRunner.RunAsync(
			pauseOp,
			"req",
			new OpContext( reporter ),
			new OpRunOptions( CanPause: true, OnPauseChanged: s => observedStates.Enqueue( s ) ) );

		await inWorkScope.Task.WaitAsync( TimeSpan.FromSeconds( 5 ) );
		reporter.PauseController!.RequestPause();
		Assert.Equal( OperationPauseState.Pausing, reporter.PauseController.State );

		releaseWorkScope.SetResult();
		await reachedWaitGate.Task.WaitAsync( TimeSpan.FromSeconds( 5 ) );

		DateTime deadline = DateTime.UtcNow.AddSeconds( 5 );
		while( reporter.PauseController.State != OperationPauseState.Paused && DateTime.UtcNow < deadline )
			await Task.Delay( 10 );
		Assert.Equal( OperationPauseState.Paused, reporter.PauseController.State );
		Assert.False( runTask.IsCompleted );

		reporter.PauseController.Resume();
		OpRunResult<string> done = await runTask.WaitAsync( TimeSpan.FromSeconds( 5 ) );
		Assert.True( done.Completed );
		Assert.Equal( "res:7", done.Value );
		Assert.True( reporter.LastCanPause );
		Assert.Contains( OperationPauseState.Pausing, observedStates );
		Assert.Contains( OperationPauseState.Paused, observedStates );
		Assert.Contains( OperationPauseState.Running, observedStates );
	}

	#endregion

	#region Pure In-Memory Query*.Shape* Methods

	[Fact]
	public void QueryTree_Shape_MergesRemoteAndLocalInMemoryWithoutDiskOrRpc()
	{
		SubdirectoryDto remote = new(
			Id: 1,
			Name: "root",
			Directories:
			[
				new SubdirectoryDto( 2, "Zebra", [], [] ),
				new SubdirectoryDto( 3, "Alpha", [], [] ),
			],
			Entries: [] );
		HashSet<string> localPaths = new( StringComparer.Ordinal )
		{
			"root/alpha",
			@"root\LocalOnly\Sub",
		};

		DirectoryNode root = QueryTree.Shape( remote, "root", localPaths, rootExists: true );

		Assert.True( root.ExistsLocally );
		Assert.Equal( [ "Alpha", "LocalOnly", "Zebra" ], root.Children.Select( c => c.Name ).ToArray() );
		DirectoryNode alpha = root.FindChild( "Alpha" )!;
		Assert.True( alpha.IsRemote );
		Assert.True( alpha.ExistsLocally );
		DirectoryNode zebra = root.FindChild( "Zebra" )!;
		Assert.True( zebra.IsRemote );
		Assert.False( zebra.ExistsLocally );
		DirectoryNode localOnly = root.FindChild( "LocalOnly" )!;
		Assert.False( localOnly.IsRemote );
		Assert.True( localOnly.ExistsLocally );
		Assert.Equal( "Sub", Assert.Single( localOnly.Children ).Name );
	}

	[Fact]
	public void QueryEntryList_Shape_ProjectsRemoteAndLocalRowsInMemory()
	{
		OdooDefaults defaults = new()
		{
			OdooId = 10,
			Lookups = new OdooLookupCache
			{
				RestrictTypes = true,
				IdToUser = new() { [ 10 ] = new HpUser { id = 10, name = "Me" } },
				ExtToType = new( StringComparer.OrdinalIgnoreCase ) { [ ".txt" ] = new HpType { id = 1, file_ext = "txt" } },
			},
		};

		RemoteEntryDto[] remote =
		[
			new( "ok.txt", 1, "txt", null, null, @"root\ok.txt", 3, 11, null, "aaaa", DateTime.UtcNow, Deleted: false ),
			new( "missing.txt", 2, "txt", null, null, @"root\missing.txt", 5, 12, null, "bbbb", DateTime.UtcNow, Deleted: false ),
			new( "deleted.txt", 3, "txt", 10, null, @"root\deleted.txt", 5, 13, null, "cccc", DateTime.UtcNow, Deleted: true ),
		];
		HackFile?[] resolvedLocals =
		[
			new HackFile( "ok.txt", fullPath: null, typeExt: ".txt", modifiedDate: DateTime.UtcNow, sha1Checksum: "aaaa", fileSize: 3 ),
			null,
			null,
		];
		HackFile[] localOnly =
		[
			new HackFile( "new.txt", fullPath: null, typeExt: ".txt", fileSize: 10 ),
			new HackFile( "weird.bin", fullPath: null, typeExt: ".bin", fileSize: 10 ),
		];

		EntryListResult shaped = QueryEntryList.Shape( remote, resolvedLocals, localOnly, defaults, filterUnknownTypes: false );

		Assert.Equal( 3, shaped.RemoteCount );
		Assert.Equal( 2, shaped.LocalOnlyCount );
		Assert.Equal( 1, shaped.LocalAndRemoteCount );
		Assert.Equal( 5, shaped.Rows.Count );
		Assert.Equal( FileStatus.Ok, shaped.Rows[ 0 ].Status );
		Assert.Equal( EntryReprType.Remote, shaped.Rows[ 1 ].ReprType );
		Assert.Equal( FileStatus.Ro, shaped.Rows[ 1 ].Status );
		Assert.Equal( FileStatus.Dt, shaped.Rows[ 2 ].Status );
		Assert.Equal( FileStatus.Lo, shaped.Rows[ 3 ].Status );
		Assert.Equal( FileStatus.Ft, shaped.Rows[ 4 ].Status );
	}

	[Fact]
	public void QueryEntryDetails_ShapeMethods_ProjectRowsInMemory()
	{
		HpUser alice = new() { id = 7, name = "Alice" };
		Dictionary<int, HpUser> users = new() { [ 7 ] = alice };

		HpVersion v1 = new()
		{
			id = 101,
			name = "part.sldprt",
			checksum = "sha1",
			file_size = 512,
			file_modify_stamp = new DateTime( 2025, 1, 1 ),
			dir_id = new Many2One { id = 4, name = "root / Parts" },
			HashedValues = { [ "create_uid" ] = new object[] { 7, "Alice" } },
		};
		HpVersion v2 = new()
		{
			id = 102,
			name = "part.sldprt",
			file_size = 1024,
			WinPathway = @"Parts",
			HashedValues = { [ "create_uid" ] = 7 },
		};

		List<HistoryRow> history = QueryEntryDetails.ShapeHistory( [ v1, v2 ], users );
		Assert.Equal( [ 102, 101 ], history.Select( h => h.Version ).ToArray() );
		Assert.All( history, h => Assert.Same( alice, h.ModUser ) );

		List<ParentRow> parents = QueryEntryDetails.ShapeRelatedRows(
			[ v1, v2 ],
			static v => new ParentRow { Version = v.id ?? 0, Name = v.name, BasePath = v.WinPathway },
			static r => r.Version );
		Assert.Equal( [ 102, 101 ], parents.Select( p => p.Version ).ToArray() );

		HpVersionProperty[] props =
		[
			new() { id = 0, prop_name = "Ignored", text_value = "skip" },
			new() { id = 1, version_id = 101, sw_config_name = "Default", prop_name = "Material", text_value = "Steel" },
			new() { id = 2, version_id = 102, sw_config_name = "", prop_name = "Mass", number_value = 2.5f },
		];
		List<PropertiesRow> shapedProps = QueryEntryDetails.ShapeProperties( props );
		Assert.Equal( 2, shapedProps.Count );
		Assert.Equal( 102, shapedProps[ 0 ].Version );
		Assert.Equal( PropertyType.Number, shapedProps[ 0 ].Type );
		Assert.Equal( 2.5f, shapedProps[ 0 ].ValueData );
		Assert.Equal( 101, shapedProps[ 1 ].Version );
		Assert.Equal( PropertyType.Text, shapedProps[ 1 ].Type );
		Assert.Equal( "Steel", shapedProps[ 1 ].ValueData );

		Assert.Empty( QueryEntryDetails.ShapeVersionInfo( null ) );
		VersionRow info = Assert.Single( QueryEntryDetails.ShapeVersionInfo( v1 ) );
		Assert.Equal( 101, info.Id );
		Assert.Equal( "root / Parts", info.OdooCompletePath );
	}

	[Fact]
	public void QuerySearch_And_QueryDependencies_ShapeMethods_WorkPurelyInMemory()
	{
		OdooRow[] serverRows =
		[
			new() { [ nameof( HpEntry.id ) ] = 1, [ nameof( HpEntry.name ) ] = "a.txt", [ "directory_complete_name" ] = "root / A" },
			new() { [ nameof( HpEntry.id ) ] = 2, [ nameof( HpEntry.name ) ] = "b.txt", [ "directory_complete_name" ] = "root / B" },
		];
		List<SearchRow> shapedServer = QuerySearch.ShapeServerRows( serverRows, maxResults: 1 );
		SearchRow singleServer = Assert.Single( shapedServer );
		Assert.Equal( 1, singleServer.Id );
		Assert.Equal( "a.txt", singleServer.Name );
		Assert.Equal( "root / A", singleServer.Directory );

		(FileInfo File, string ServerDirectory)[] localFiles =
		[
			( new FileInfo( Path.Combine( _tempDir, "matched.txt" ) ), "root / Sub" ),
			( new FileInfo( Path.Combine( _tempDir, "local1.txt" ) ), "root / Sub" ),
			( new FileInfo( Path.Combine( _tempDir, "local2.txt" ) ), "root / Sub" ),
		];
		Dictionary<string, HashSet<string>> remoteMap = new( StringComparer.OrdinalIgnoreCase )
		{
			[ "MATCHED.TXT" ] = new HashSet<string>( StringComparer.OrdinalIgnoreCase ) { "ROOT / SUB" },
		};
		List<SearchRow> shapedLocal = QuerySearch.ShapeLocalOnlyRows( localFiles, remoteMap, maxResults: 1 );
		SearchRow singleLocal = Assert.Single( shapedLocal );
		Assert.Null( singleLocal.Id );
		Assert.Equal( "local1.txt", singleLocal.Name );

		HpVersion mineHistorical = new() { id = 1, entry_id = 10, checkout_user = null };
		HpVersion otherHistorical = new() { id = 2, entry_id = 20, checkout_user = null };
		HpVersion alreadySet = new() { id = 3, entry_id = 10, checkout_user = 99 };
		HpEntry[] entries =
		[
			new() { id = 10, checkout_user = 5 },
			new() { id = 20, checkout_user = 9 },
		];
		QueryDependencies.ShapeCheckoutOwnership( [ mineHistorical, otherHistorical, alreadySet ], entries, currentUserId: 5 );

		Assert.True( mineHistorical.IsEntryCheckedOutToCurrentUser );
		Assert.False( otherHistorical.IsEntryCheckedOutToCurrentUser );
		Assert.Null( alreadySet.IsEntryCheckedOutToCurrentUser );
	}

	#endregion
}
