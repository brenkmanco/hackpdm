using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Odoo.Models;
using HackPDM.Core.Pdm;
using HackPDM.Core.SolidWorks;

namespace HackPDM.Core.Services;

public sealed partial class PdmWorkflowService
{
	public async Task WaitActiveCommitCleanupAsync( TimeSpan timeout )
	{
		Task? task;
		lock( _stateGate )
			task = _activeCommitTask;
		if( task is null || task.IsCompleted )
			return;
		try
		{
			await task.WaitAsync( timeout ).ConfigureAwait( false );
		}
		catch
		{
		}
	}

	public Task CommitAsync( IEnumerable<HackFile> hackFiles )
		=> CommitAsync( hackFiles, CancellationToken.None );

	public async Task CommitAsync( IEnumerable<HackFile> hackFiles, CancellationToken externalToken )
	{
		externalToken.ThrowIfCancellationRequested();
		List<HackFile> files = [ .. hackFiles ];
		if( files.Count == 0 )
		{
			_operationLock.ThrowIfLockedByOther( "Commit" );
			return;
		}
		using IDisposable operationLease = AcquireOperationLock( "Commit" );

		TaskCompletionSource commitDone = new( TaskCreationOptions.RunContinuationsAsynchronously );
		lock( _stateGate )
		{
			_activeCommitCount++;
			_activeCommitTask = commitDone.Task;
		}

		CancellationTokenSource cancellation = reporter.BeginOperation( canPause: true );
		using CancellationTokenRegistration extReg = LinkExternalCancellation( externalToken, cancellation );
		OperationPauseController? pause = reporter.PauseController;
		using IDisposable? watcherPause = localFiles?.Suspend();

		void OnPauseStateChanged( OperationPauseState state )
		{
			if( state == OperationPauseState.Paused )
				Log( StatusMessage.INFO, "Commit paused at a safe stopping point. Click Resume to continue (commits do not persist across app restarts)." );
			else if( state == OperationPauseState.Running )
				Log( StatusMessage.INFO, "Resuming commit..." );
		}

		if( pause is not null )
			pause.StateChanged += OnPauseStateChanged;

		try
		{
			bool completed = await AsyncHelper.AsyncRunner(
				() => CommitFilesAsync( files, cancellation.Token, pause ),
				"Commit Files",
				cancellation ).ConfigureAwait( false );
			if( !completed )
			{
				if( !externalToken.IsCancellationRequested )
					await reporter.NotifyAsync( "Cancelled Commit" ).ConfigureAwait( false );
				externalToken.ThrowIfCancellationRequested();
			}
		}
		catch( OperationCanceledException )
		{
			if( !externalToken.IsCancellationRequested )
				await reporter.NotifyAsync( "Cancelled Commit" ).ConfigureAwait( false );
			externalToken.ThrowIfCancellationRequested();
		}
		finally
		{
			if( pause is not null )
				pause.StateChanged -= OnPauseStateChanged;
			commitDone.TrySetResult();
			lock( _stateGate )
			{
				_activeCommitCount--;
				if( ReferenceEquals( _activeCommitTask, commitDone.Task ) )
					_activeCommitTask = null;
			}
			reporter.Complete();
		}
	}

	private async Task CommitFilesAsync( List<HackFile> files, CancellationToken token, OperationPauseController? pause )
	{
		try
		{
			await OperationPauseController.WaitIfPausedAsync( pause, token ).ConfigureAwait( false );

			var (localOnly, remoteExisting, unchanged, remoteByServerName) =
				await CommitOperations.FilterAndSegmentCommitFilesAsync( files, Log, token, pause ).ConfigureAwait( false );
			if( localOnly.Length == 0 && remoteExisting.Length == 0 )
			{
				if( unchanged.Length > 0 )
				{
					await OperationPauseController.WaitIfPausedAsync( pause, token ).ConfigureAwait( false );
					await CheckInUnchangedAsync( unchanged, token ).ConfigureAwait( false );
					reporter.Complete();
					await reporter.NotifyAsync( "Completed!" ).ConfigureAwait( false );
					return;
				}
				Log( StatusMessage.ERROR, "--- No entries to commit ---" );
				await reporter.NotifyAsync( "No eligible entries to commit (see the status log).", "Commit Files" ).ConfigureAwait( false );
				return;
			}

			await OperationPauseController.WaitIfPausedAsync( pause, token ).ConfigureAwait( false );

			HpPDMCommit commit = new() { node_by = OdooDefaults.Instance.MyNode?.id };
			using( OperationPauseController.EnterScope( pause ) )
				await commit.CreateCommitAsync( token ).ConfigureAwait( false );

			reporter.SetTotal( localOnly.Length + remoteExisting.Length );
			Log( StatusMessage.PROCESSING, "--- Preparing to stage records ---" );

			Dictionary<string, HpDirectory> directoryCache = new( StringComparer.OrdinalIgnoreCase );
			await CommitOperations.PreResolveDirectoriesAsync( localOnly, directoryCache, token, pause ).ConfigureAwait( false );

			(HackFile File, bool InOdoo)[] staged = new (HackFile, bool)[ localOnly.Length + remoteExisting.Length ];
			for( int i = 0; i < localOnly.Length; i++ )
				staged[ i ] = ( localOnly[ i ], false );
			for( int i = 0; i < remoteExisting.Length; i++ )
				staged[ localOnly.Length + i ] = ( remoteExisting[ i ], true );

			string? lastStageError = null;
			void LogWithStageError( StatusMessage status, string message )
			{
				if( status == StatusMessage.ERROR )
					Volatile.Write( ref lastStageError, message );
				Log( status, message );
			}

			reporter.BeginUploadTransfer();
			int stageFailed = 0;
			try
			{
				using CancellationTokenSource batchCts = CancellationTokenSource.CreateLinkedTokenSource( token );
				try
				{
					if( staged.Length == 1 )
					{
						await OperationPauseController.WaitIfPausedAsync( pause, batchCts.Token ).ConfigureAwait( false );
						if( !await CommitOperations.CommitRecordInternalAsync(
							staged[ 0 ].File,
							commit,
							staged[ 0 ].InOdoo,
							LogWithStageError,
							() => reporter.Advance( 1 ),
							bytes => reporter.AddUploadedBytes( bytes ),
							directoryCache,
							remoteByServerName,
							clearOnFailure: false,
							batchCts.Token,
							pause ).ConfigureAwait( false ) )
						{
							stageFailed = 1;
						}
					}
					else
					{
						await Parallel.ForEachAsync(
							staged,
							new ParallelOptions { MaxDegreeOfParallelism = OdooRpc.ChunkParallelism, CancellationToken = batchCts.Token },
							async ( item, ct ) =>
							{
								await OperationPauseController.WaitIfPausedAsync( pause, ct ).ConfigureAwait( false );
								if( !await CommitOperations.CommitRecordInternalAsync(
									item.File,
									commit,
									item.InOdoo,
									LogWithStageError,
									() => reporter.Advance( 1 ),
									bytes => reporter.AddUploadedBytes( bytes ),
									directoryCache,
									remoteByServerName,
									clearOnFailure: false,
									ct,
									pause ).ConfigureAwait( false ) )
								{
									Interlocked.Exchange( ref stageFailed, 1 );
									batchCts.Cancel();
								}
							} ).ConfigureAwait( false );
					}
				}
				catch( OperationCanceledException ) when( !token.IsCancellationRequested && Volatile.Read( ref stageFailed ) != 0 )
				{
				}
				catch( OperationCanceledException )
				{
					await commit.ServerClear().ConfigureAwait( false );
					throw;
				}

				if( Volatile.Read( ref stageFailed ) != 0 )
				{
					await commit.ServerClear( token ).ConfigureAwait( false );
					await reporter.NotifyAsync(
						$"Commit failed: {Volatile.Read( ref lastStageError ) ?? "staging failed; changes rolled back."}",
						"Commit Files" ).ConfigureAwait( false );
					return;
				}
			}
			finally
			{
				reporter.EndUploadTransfer();
			}

			try
			{
				await OperationPauseController.WaitIfPausedAsync( pause, token ).ConfigureAwait( false );
			}
			catch( OperationCanceledException )
			{
				await commit.ServerClear().ConfigureAwait( false );
				throw;
			}

			(bool committed, string? error) serverCommitResult;
			using( OperationPauseController.EnterScope( pause ) )
				serverCommitResult = await commit.ServerCommit( token ).ConfigureAwait( false );
			if( !serverCommitResult.committed )
			{
				Log( StatusMessage.ERROR, $"Commit failed on the server: {serverCommitResult.error}" );
				await reporter.NotifyAsync( $"Commit failed: {serverCommitResult.error}", "Commit Files" ).ConfigureAwait( false );
				return;
			}

			// S1-05 / S6-04: Committed files are checked in on the server and should be read-only locally.
			for( int i = 0; i < staged.Length; i++ )
			{
				HackFile committedFile = staged[ i ].File;
				if( committedFile.FullPath is { Length: > 0 } localPath )
				{
					CheckoutOperations.SetLocalReadOnly( localPath, true );
					committedFile.Info = null;
				}
			}

			await OperationPauseController.WaitIfPausedAsync( pause, token ).ConfigureAwait( false );
			await CheckInUnchangedAsync( unchanged, token ).ConfigureAwait( false );
			reporter.Complete();
			await reporter.NotifyAsync( "Completed!" ).ConfigureAwait( false );
		}
		catch( OdooException ex )
		{
			Log( StatusMessage.ERROR, $"Commit failed: {ex.Message}" );
			await reporter.NotifyAsync( $"Commit failed: {ex.Message}", "Commit Files" ).ConfigureAwait( false );
		}
		catch( Exception ex ) when( ex is not OperationCanceledException )
		{
			Log( StatusMessage.ERROR, $"Commit failed: {ex.Message}" );
			await reporter.NotifyAsync( $"Commit failed: {ex.Message}", "Commit Files" ).ConfigureAwait( false );
		}
	}

	private async Task CheckInUnchangedAsync( HpEntry[] unchanged, CancellationToken token = default )
	{
		if( unchanged.Length == 0 )
			return;
		Log( StatusMessage.INFO, $"{unchanged.Length} unchanged file(s): checked in without a new version" );
		await CheckoutOperations.UnCheckOutEntriesDetailedAsync(
			unchanged,
			OdooDefaults.Instance.OdooId,
			Log,
			verifyLocalChanges: false,
			revertLocalChanges: false,
			token: token ).ConfigureAwait( false );
	}

	public async Task<HashSet<HackFile>> CollectCommitFilesAsync( IEnumerable<EntryRow> entries, CancellationToken token = default )
	{
		Log( StatusMessage.PROCESSING, "checking entries and dependencies" );
		EntryRow[] snapshot = entries as EntryRow[] ?? [ .. entries ];
		bool restrictTypes = OdooDefaults.Instance.RestrictTypes is true;
		var (hackFiles, brokenDeps) = await Task.Run( () =>
		{
			HashSet<HackFile> collected = [];
			SwReferenceResolver? sharedResolver = null;
			for( int i = 0; i < snapshot.Length; i++ )
			{
				token.ThrowIfCancellationRequested();
				EntryRow item = snapshot[ i ];
				if( string.IsNullOrEmpty( item.FullName ) )
					continue;
				if( restrictTypes && string.IsNullOrEmpty( item.Type ) )
					continue;

				if( SwDocumentTypes.IsSolidWorksExtension( item.Type ) )
				{
					sharedResolver ??= new SwReferenceResolver( HackDefaults.Instance.PwaPathAbsolute );
					var (success, files, broken) = DependencyScanner.ScanSingle( new HackFile( item ), sharedResolver, token );
					if( success )
					{
						foreach( HackFile f in files )
							collected.Add( f );
						continue;
					}
					return ( collected, broken );
				}

				string? localPath = item.ReprType is EntryReprType.Local
					? item.FullName
					: PwaPaths.ToAbsolute( item.FullName );
				if( HackFile.GetFromPath( localPath ) is { Exists: true } hack )
					collected.Add( hack );
			}
			return ( collected, (List<BrokenDependency>?)null );
		}, token ).ConfigureAwait( false );

		if( brokenDeps is { Count: > 0 } )
		{
			foreach( BrokenDependency b in brokenDeps )
				Log( StatusMessage.ERROR, $"({b.Reason}) file: {b.FullPath}" );
			Log( StatusMessage.ERROR, "Commit Terminated" );
			return [];
		}

		if( hackFiles.Count == 0 )
			Log( StatusMessage.INFO, "no valid entries to process" );
		return hackFiles;
	}

	public async Task<List<HackFile>> CollectFolderCommitFilesAsync( string folderPath, CancellationToken token = default )
	{
		var (files, broken) = await DependencyScanner.GetFolderWithDependenciesAsync( folderPath, token ).ConfigureAwait( false );
		if( broken.Count > 0 )
		{
			foreach( BrokenDependency b in broken )
				Log( StatusMessage.ERROR, $"({b.Reason}) file: {b.FullPath}" );
			Log( StatusMessage.WARNING, "SolidWorks files with missing references were left out of the commit" );
		}
		return files;
	}
}
