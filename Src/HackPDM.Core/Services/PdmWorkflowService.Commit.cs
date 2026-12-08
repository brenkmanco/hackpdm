using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Ops;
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

	public Task CommitAsync( IEnumerable<HackFile> hackFiles, CancellationToken externalToken = default )
	{
		externalToken.ThrowIfCancellationRequested();
		List<HackFile> files = [ .. hackFiles ];
		if( !HasItemsOrThrowIfLocked( files, "Commit" ) )
			return Task.CompletedTask;

		TaskCompletionSource commitDone = new( TaskCreationOptions.RunContinuationsAsynchronously );
		lock( _stateGate )
		{
			_activeCommitCount++;
			_activeCommitTask = commitDone.Task;
		}

		return OpRunner.RunAsync(
			OpCommit.Workflow,
			new OpCommit.WorkflowRequest( files ),
			CreateOpContext(),
			new OpRunOptions(
				OperationName: "Commit",
				Caption: "Commit Files",
				CanPause: true,
				SuspendWatcher: true,
				OnPauseChanged: state =>
				{
					if( state == OperationPauseState.Paused )
						Log( StatusMessage.INFO, "Commit paused at a safe stopping point. Click Resume to continue (commits do not persist across app restarts)." );
					else if( state == OperationPauseState.Running )
						Log( StatusMessage.INFO, "Resuming commit..." );
				},
				OnCancelledAsync: ext => ext.IsCancellationRequested
					? Task.CompletedTask
					: reporter.NotifyAsync( "Cancelled Commit" ),
				FinallyAction: () =>
				{
					commitDone.TrySetResult();
					lock( _stateGate )
					{
						_activeCommitCount--;
						if( ReferenceEquals( _activeCommitTask, commitDone.Task ) )
							_activeCommitTask = null;
					}
				} ),
			externalToken );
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
