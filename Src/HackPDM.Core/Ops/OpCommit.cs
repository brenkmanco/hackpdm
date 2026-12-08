using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Odoo.Models;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.Core.SolidWorks;
using HackPDM.Core.SolidWorks.Format;

namespace HackPDM.Core.Ops;

/// <summary>Filters commit candidates, ensures server directories exist, stages records, and commits atomically (Prep -> Execute -> Finish).</summary>
public static class OpCommit
{
	private const int LookupChunkSize = 50;
	private const int VersionChunkSize = 200;
	private static readonly string[] EntryLookupFields =
	[
		nameof( HpEntry.id ),
		nameof( HpEntry.name ),
		nameof( HpEntry.dir_id ),
		nameof( HpEntry.deleted ),
		nameof( HpEntry.checkout_user ),
		nameof( HpEntry.latest_version_id ),
		nameof( HpEntry.windows_complete_name ),
	];
	private static readonly string[] ChecksumOnlyFields = [ nameof( HpVersion.checksum ), nameof( HpVersion.file_size ) ];

	public static WorkflowOp Workflow { get; } = new();

	public readonly record struct WorkflowRequest( IReadOnlyList<HackFile> Files );

	public readonly record struct WorkflowPlan(
		HackFile[] LocalOnly,
		HackFile[] RemoteExisting,
		HpEntry[] UnchangedCheckedOut,
		Dictionary<string, HpEntry> RemoteByServerName );

	public readonly record struct WorkflowOutcome(
		bool Succeeded,
		bool NoEligibleEntries,
		string? ErrorMessage,
		(HackFile File, bool InOdoo)[] StagedFiles,
		HpEntry[] UnchangedCheckedOut );

	public sealed class WorkflowOp : IOp<WorkflowRequest, WorkflowPlan, WorkflowOutcome, bool>
	{
		public async ValueTask<WorkflowPlan> PrepAsync( WorkflowRequest request, OpContext context )
		{
			await context.WaitIfPausedAsync().ConfigureAwait( false );
			var (localOnly, remoteExisting, unchanged, remoteByServerName) =
				await FilterAndSegmentCommitFilesAsync( request.Files, context.Log, context.Token, context.Pause ).ConfigureAwait( false );
			return new WorkflowPlan( localOnly, remoteExisting, unchanged, remoteByServerName );
		}

		public async Task<WorkflowOutcome> ExecuteAsync( WorkflowPlan plan, OpContext context )
		{
			if( plan.LocalOnly.Length == 0 && plan.RemoteExisting.Length == 0 )
			{
				return new WorkflowOutcome(
					Succeeded: plan.UnchangedCheckedOut.Length > 0,
					NoEligibleEntries: plan.UnchangedCheckedOut.Length == 0,
					ErrorMessage: null,
					StagedFiles: [],
					plan.UnchangedCheckedOut );
			}

			try
			{
				await context.WaitIfPausedAsync().ConfigureAwait( false );

				HpPDMCommit commit = new() { node_by = OdooDefaults.Instance.MyNode?.id };
				using( context.EnterWorkScope() )
					await commit.CreateCommitAsync( context.Token ).ConfigureAwait( false );

				context.Reporter.SetTotal( plan.LocalOnly.Length + plan.RemoteExisting.Length );
				context.Log( StatusMessage.PROCESSING, "--- Preparing to stage records ---" );

				Dictionary<string, HpDirectory> directoryCache = new( StringComparer.OrdinalIgnoreCase );
				await PreResolveDirectoriesAsync( plan.LocalOnly, directoryCache, context.Token, context.Pause ).ConfigureAwait( false );

				(HackFile File, bool InOdoo)[] staged = new (HackFile, bool)[ plan.LocalOnly.Length + plan.RemoteExisting.Length ];
				for( int i = 0; i < plan.LocalOnly.Length; i++ )
					staged[ i ] = ( plan.LocalOnly[ i ], false );
				for( int i = 0; i < plan.RemoteExisting.Length; i++ )
					staged[ plan.LocalOnly.Length + i ] = ( plan.RemoteExisting[ i ], true );

				string? lastStageError = null;
				void LogWithStageError( StatusMessage status, string message )
				{
					if( status == StatusMessage.ERROR )
						Volatile.Write( ref lastStageError, message );
					context.Log( status, message );
				}

				context.Reporter.BeginUploadTransfer();
				int stageFailed = 0;
				try
				{
					using CancellationTokenSource batchCts = CancellationTokenSource.CreateLinkedTokenSource( context.Token );
					async Task<bool> StageItemAsync( (HackFile File, bool InOdoo) item, CancellationToken ct )
					{
						await OperationPauseController.WaitIfPausedAsync( context.Pause, ct ).ConfigureAwait( false );
						return await CommitRecordInternalAsync(
							item.File,
							commit,
							item.InOdoo,
							LogWithStageError,
							() => context.Reporter.Advance( 1 ),
							bytes => context.Reporter.AddUploadedBytes( bytes ),
							directoryCache,
							plan.RemoteByServerName,
							clearOnFailure: false,
							ct,
							context.Pause ).ConfigureAwait( false );
					}

					try
					{
						if( staged.Length == 1 )
						{
							if( !await StageItemAsync( staged[ 0 ], batchCts.Token ).ConfigureAwait( false ) )
								stageFailed = 1;
						}
						else
						{
							await Parallel.ForEachAsync(
								staged,
								new ParallelOptions { MaxDegreeOfParallelism = OdooRpc.ChunkParallelism, CancellationToken = batchCts.Token },
								async ( item, ct ) =>
								{
									if( !await StageItemAsync( item, ct ).ConfigureAwait( false ) )
									{
										Interlocked.Exchange( ref stageFailed, 1 );
										batchCts.Cancel();
									}
								} ).ConfigureAwait( false );
						}
					}
					catch( OperationCanceledException ) when( !context.Token.IsCancellationRequested && Volatile.Read( ref stageFailed ) != 0 )
					{
					}
					catch( OperationCanceledException )
					{
						await commit.ServerClear().ConfigureAwait( false );
						throw;
					}

					if( Volatile.Read( ref stageFailed ) != 0 )
					{
						await commit.ServerClear( context.Token ).ConfigureAwait( false );
						return new WorkflowOutcome(
							Succeeded: false,
							NoEligibleEntries: false,
							ErrorMessage: $"Commit failed: {Volatile.Read( ref lastStageError ) ?? "staging failed; changes rolled back."}",
							StagedFiles: [],
							UnchangedCheckedOut: [] );
					}
				}
				finally
				{
					context.Reporter.EndUploadTransfer();
				}

				try
				{
					await context.WaitIfPausedAsync().ConfigureAwait( false );
				}
				catch( OperationCanceledException )
				{
					await commit.ServerClear().ConfigureAwait( false );
					throw;
				}

				(bool committed, string? error) serverCommitResult;
				using( context.EnterWorkScope() )
					serverCommitResult = await commit.ServerCommit( context.Token ).ConfigureAwait( false );
				if( !serverCommitResult.committed )
				{
					context.Log( StatusMessage.ERROR, $"Commit failed on the server: {serverCommitResult.error}" );
					return new WorkflowOutcome(
						Succeeded: false,
						NoEligibleEntries: false,
						ErrorMessage: $"Commit failed: {serverCommitResult.error}",
						StagedFiles: [],
						UnchangedCheckedOut: [] );
				}

				return new WorkflowOutcome(
					Succeeded: true,
					NoEligibleEntries: false,
					ErrorMessage: null,
					staged,
					plan.UnchangedCheckedOut );
			}
			catch( Exception ex ) when( ex is not OperationCanceledException )
			{
				context.Log( StatusMessage.ERROR, $"Commit failed: {ex.Message}" );
				return new WorkflowOutcome(
					Succeeded: false,
					NoEligibleEntries: false,
					ErrorMessage: $"Commit failed: {ex.Message}",
					StagedFiles: [],
					UnchangedCheckedOut: [] );
			}
		}

		public async ValueTask<bool> FinishAsync( WorkflowOutcome outcome, OpContext context )
		{
			if( outcome.NoEligibleEntries )
			{
				context.Log( StatusMessage.ERROR, "--- No entries to commit ---" );
				await context.Reporter.NotifyAsync( "No eligible entries to commit (see the status log).", "Commit Files" ).ConfigureAwait( false );
				return false;
			}

			if( !outcome.Succeeded )
			{
				if( outcome.ErrorMessage is { Length: > 0 } err )
					await context.Reporter.NotifyAsync( err, "Commit Files" ).ConfigureAwait( false );
				return false;
			}

			// S1-05 / S6-04: Committed files are checked in on the server and should be read-only locally.
			for( int i = 0; i < outcome.StagedFiles.Length; i++ )
			{
				HackFile committedFile = outcome.StagedFiles[ i ].File;
				if( committedFile.FullPath is { Length: > 0 } localPath )
				{
					FileOps.SetReadOnly( localPath, true );
					committedFile.Info = null;
				}
			}

			if( outcome.UnchangedCheckedOut.Length > 0 )
			{
				await context.WaitIfPausedAsync().ConfigureAwait( false );
				context.Log( StatusMessage.INFO, $"{outcome.UnchangedCheckedOut.Length} unchanged file(s): checked in without a new version" );
				await VersionFileService.ReleaseCheckoutsAsync(
					outcome.UnchangedCheckedOut,
					OdooDefaults.Instance.OdooId,
					context.Log,
					progress: null,
					verifyLocalChanges: false,
					revertLocalChanges: false,
					context.Token ).ConfigureAwait( false );
			}

			context.Reporter.Complete();
			await context.Reporter.NotifyAsync( "Completed!" ).ConfigureAwait( false );
			return true;
		}
	}

	public static string[] DirectorySegments( HackFile hack )
		=> PwaPaths.DirectorySegments( hack );

	public static bool IsFilteredName( string? name )
		=> EntryStatusResolver.IsFilteredName( name );

	public static async Task<HpDirectory?> CreateDirectoriesAsync( HackFile? hack, CancellationToken token = default )
	{
		if( hack is null )
			return null;
		return ( await HpDirectory.CreateNew( PwaPaths.DirectorySegments( hack ), token ).ConfigureAwait( false ) )?.LastOrDefault()
			?? throw new InvalidOperationException( $"{HpDirectory.ModelName} didn't create any records" );
	}

	internal static Task<(HackFile[] LocalOnly, HackFile[] RemoteExisting, HpEntry[] UnchangedCheckedOut, Dictionary<string, HpEntry> RemoteByServerName)> FilterAndSegmentCommitFilesAsync(
		IEnumerable<HackFile> hackFiles,
		Action<StatusMessage, string>? log = null,
		CancellationToken token = default,
		OperationPauseController? pause = null )
		=> SegmentCommitFilesAsync(
			hackFiles.Where( static h => !EntryStatusResolver.IsFilteredName( h.Name ) ),
			log,
			token,
			pause );

	internal static async Task<(HackFile[] LocalOnly, HackFile[] RemoteExisting, HpEntry[] UnchangedCheckedOut, Dictionary<string, HpEntry> RemoteByServerName)> SegmentCommitFilesAsync(
		IEnumerable<HackFile> hackFiles,
		Action<StatusMessage, string>? log = null,
		CancellationToken token = default,
		OperationPauseController? pause = null )
	{
		List<(HackFile Hack, string FilePath, string ServerName)> allowed = [];
		OdooDefaults defaults = OdooDefaults.Instance;
		bool restrictTypes = defaults.RestrictTypes is true;

		foreach( HackFile hack in hackFiles )
		{
			token.ThrowIfCancellationRequested();
			if( restrictTypes && ( hack.TypeExt is not { Length: > 0 } ext || !defaults.ExtToType.ContainsKey( ext ) ) )
			{
				log?.Invoke( StatusMessage.SKIP, $"not a file type the vault accepts, not committed: {hack.Name}" );
				continue;
			}
			string filePath = PwaPaths.ToServerDirectory( hack.DirectoryName ) ?? hack.DirectoryName ?? "";
			allowed.Add( ( hack, filePath, PwaPaths.ServerWindowsName( hack ) ) );
		}

		if( allowed.Count == 0 )
			return ( [], [], [], new( StringComparer.OrdinalIgnoreCase ) );

		// Batch-query all remote entries by windows_complete_name instead of 1 RPC per file
		Dictionary<string, HpEntry> entryByServerName = new( StringComparer.OrdinalIgnoreCase );
		List<string> distinctServerNames = new( allowed.Count );
		HashSet<string> seenNames = new( StringComparer.OrdinalIgnoreCase );
		for( int i = 0; i < allowed.Count; i++ )
		{
			if( seenNames.Add( allowed[ i ].ServerName ) )
				distinctServerNames.Add( allowed[ i ].ServerName );
		}

		int parallelism = Math.Clamp( defaults.ConcurrencySize, 2, 4 );
		HpEntry[]?[] entryPages = await OdooRpc.FetchChunksAsync(
			distinctServerNames,
			LookupChunkSize,
			pause,
			async ( chunk, ct ) =>
			{
				OdooDomain filter = OdooDomain.Where( nameof( HpEntry.windows_complete_name ), Operators.ILikeEqual, PwaPaths.EscapeLikeLiteral( chunk[ 0 ] ) );
				for( int i = 1; i < chunk.Count; i++ )
					filter |= OdooDomain.Where( nameof( HpEntry.windows_complete_name ), Operators.ILikeEqual, PwaPaths.EscapeLikeLiteral( chunk[ i ] ) );

				Result<HpEntry[]> batchResult = await Repository<HpEntry>.SearchReadAsync(
					filter,
					FieldSelection.Only( EntryLookupFields ),
					token: ct ).ConfigureAwait( false );
				if( !batchResult.Ok )
					throw new OdooException( $"Could not look up existing remote entries: {batchResult.Error}" );
				return batchResult.Value;
			},
			token,
			parallelism ).ConfigureAwait( false );

		for( int p = 0; p < entryPages.Length; p++ )
		{
			if( entryPages[ p ] is not { Length: > 0 } batch )
				continue;
			foreach( HpEntry found in batch )
			{
				if( found.id is not null and not 0 && found.windows_complete_name is { Length: > 0 } wcn )
				{
					if( !entryByServerName.TryGetValue( wcn, out HpEntry? existing )
						|| ( existing.deleted is true && found.deleted is not true ) )
					{
						entryByServerName[ wcn ] = found;
					}
				}
			}
		}

		// Batch-query latest version checksums for all matched remote entries
		Dictionary<int, HpVersion> versionsById = [];
		if( entryByServerName.Count > 0 )
		{
			HashSet<int> versionIds = [];
			foreach( HpEntry found in entryByServerName.Values )
			{
				if( found.deleted is not true && found.latest_version_id?.id is int vid and not 0 )
					versionIds.Add( vid );
			}
			if( versionIds.Count > 0 )
			{
				HpVersion[]?[] versionPages = await OdooRpc.FetchChunksAsync(
					[ .. versionIds ],
					VersionChunkSize,
					pause,
					async ( chunk, ct ) =>
					{
						Result<HpVersion[]> versionsResult = await Repository<HpVersion>.ReadAsync(
							chunk,
							FieldSelection.Only( ChecksumOnlyFields ),
							token: ct ).ConfigureAwait( false );
						if( !versionsResult.Ok )
							throw new OdooException( $"Could not look up latest version checksums: {versionsResult.Error}" );
						return versionsResult.Value;
					},
					token,
					parallelism ).ConfigureAwait( false );

				for( int p = 0; p < versionPages.Length; p++ )
				{
					foreach( HpVersion v in versionPages[ p ] ?? [] )
					{
						if( v.id is int vid )
							versionsById[ vid ] = v;
					}
				}
			}
		}

		List<HackFile> localOnly = [];
		List<HackFile> remoteExisting = [];
		List<HpEntry> unchanged = [];
		int myId = defaults.OdooId;

		foreach( var (hack, filePath, serverName) in allowed )
		{
			if( entryByServerName.TryGetValue( serverName, out HpEntry? entry )
				&& string.Equals( entry.name, hack.Name, StringComparison.OrdinalIgnoreCase ) )
			{
				if( entry.deleted is true )
				{
					log?.Invoke( StatusMessage.ERROR, $"entry '{filePath}' already exists on the server as deleted (Dt); restore or permanently delete it before committing" );
					continue;
				}
				bool mine = entry.checkout_user?.id == myId;
				string? latest = entry.latest_version_id?.id is int vid and not 0 && versionsById.TryGetValue( vid, out HpVersion? ver )
					? VersionFileService.ExpectedChecksum( ver )
					: null;
				if( latest is { Length: > 0 }
					&& string.Equals( latest, hack.GetChecksum(), StringComparison.OrdinalIgnoreCase ) )
				{
					log?.Invoke( StatusMessage.SKIP, mine
						? $"unchanged since the latest version, checked in without a new version: {filePath}"
						: $"unchanged since the latest version, nothing to commit: {filePath}" );
					if( mine )
						unchanged.Add( entry );
					continue;
				}
				if( mine )
				{
					log?.Invoke( StatusMessage.FOUND, $"entry found remotely for: {filePath}" );
					remoteExisting.Add( hack );
					continue;
				}
				log?.Invoke( StatusMessage.ERROR, $"entry found remotely but is not checked out to current user: {filePath}" );
				continue;
			}

			log?.Invoke( StatusMessage.INFO, $"Queued commit for {hack.Name} (Checksum: {hack.GetChecksum()}) for: {filePath}" );
			localOnly.Add( hack );
		}
		return ( [ .. localOnly ], [ .. remoteExisting ], [ .. unchanged ], entryByServerName );
	}

	internal static async Task<bool> CommitRecordInternalAsync(
		HackFile? hack,
		HpPDMCommit commit,
		bool inOdoo,
		Action<StatusMessage, string>? log,
		Action? onRecordStaged,
		Action<long>? onBytesUploaded,
		Dictionary<string, HpDirectory>? directoryCache,
		IReadOnlyDictionary<string, HpEntry>? remoteEntryCache,
		bool clearOnFailure,
		CancellationToken token,
		OperationPauseController? pause = null )
	{
		if( hack is null )
			return false;
		if( hack.FullPath is null || !File.Exists( hack.FullPath ) )
		{
			log?.Invoke( StatusMessage.ERROR, $"{hack.Name}: the file is no longer there ({hack.FullPath}); nothing was committed" );
			if( clearOnFailure )
				await commit.ServerClear().ConfigureAwait( false );
			return false;
		}

		await OperationPauseController.WaitIfPausedAsync( pause, token ).ConfigureAwait( false );

		// Extract preview, references, and properties up front so SwStreamStore (full file byte[]) can be GC'd before upload RPCs.
		ReadSwCommitMetadata(
			hack,
			out byte[]? preReadPreview,
			out bool hasPreReadPreview,
			out List<string[]>? preReadDeps,
			out List<SwFileReader.SwProperty>? preReadProperties,
			out string? swMetaError );

		try
		{
			token.ThrowIfCancellationRequested();

			HpEntry? entry;
			HpRecordStaged? entryStaged = null;
			using( OperationPauseController.EnterScope( pause ) )
			{
				if( inOdoo )
				{
					string serverName = PwaPaths.ServerWindowsName( hack );
					if( remoteEntryCache is not null && remoteEntryCache.TryGetValue( serverName, out HpEntry? cached ) && cached.id is not null and not 0 )
					{
						cached.returnType = EntryReturnType.GotExisting;
						cached.commit_id = new Many2One { id = commit.id };
						cached.LocalFile = hack;
						entry = cached;
					}
					else
					{
						HpDirectory? dir = await ResolveDirectoryCachedAsync( hack, directoryCache, token ).ConfigureAwait( false );
						HpEntry probe = OpCommitStaging.NewEntry( hack, dir?.id ?? 0, commit ) ?? new();
						entry = await OpCommitStaging.FindRemoteEntryAsync( probe, token ).ConfigureAwait( false );
					}
					if( entry is null )
						throw new InvalidOperationException( $"Could not find existing remote entry for {hack.Name}; aborting commit to prevent duplicate records." );
				}
				else
				{
					HpDirectory? dir = await ResolveDirectoryCachedAsync( hack, directoryCache, token ).ConfigureAwait( false );
					entry = OpCommitStaging.NewEntry( hack, dir?.id ?? 0, commit )
						?? throw new InvalidOperationException( $"Could not create entry metadata for {hack.Name} (restricted file type)." );
				}

				if( entry.returnType is EntryReturnType.Staged )
					entryStaged = await OpCommitStaging.StageEntryAsync( entry, token ).ConfigureAwait( false );
			}

			HpRecordStaged? versionStaged = null;
			string? stageError = null;
			log?.Invoke( StatusMessage.PROCESSING, $"Staging {hack.Name}..." );
			if( entry.returnType is EntryReturnType.GotExisting )
			{
				versionStaged = await OpCommitStaging.StageVersionAsync(
					hack, entry, commit.id ?? 0, e => stageError = e, onBytesUploaded,
					hasPreReadPreview ? preReadPreview : null, hasPreReadPreview, token, pause ).ConfigureAwait( false );
			}
			else if( entry.returnType is EntryReturnType.Staged && entryStaged is not null )
			{
				versionStaged = await OpCommitStaging.StageVersionAsync(
					hack, entryStaged, e => stageError = e, onBytesUploaded,
					hasPreReadPreview ? preReadPreview : null, hasPreReadPreview, token, pause ).ConfigureAwait( false );
			}
			preReadPreview = null;
			if( entry.returnType is EntryReturnType.Failed )
			{
				if( clearOnFailure )
					await commit.ServerClear().ConfigureAwait( false );
				log?.Invoke( StatusMessage.ERROR, $"Error creating entry {entry.name}. Rolling back records..." );
				return false;
			}

			if( versionStaged is not { id: not 0 } )
				throw new ArgumentException( $"Could not stage {hack.Name}: {stageError ?? "the version was not created"}" );

			if( swMetaError is not null )
			{
				log?.Invoke( StatusMessage.WARNING, $"{hack.Name}: references and properties can't be read ({swMetaError}); committing the file without them" );
				onRecordStaged?.Invoke();
				return true;
			}

			if( !TryResolveReferences( hack, preReadDeps, log, out List<string[]>? dependencies ) )
			{
				onRecordStaged?.Invoke();
				return true;
			}

			await OperationPauseController.WaitIfPausedAsync( pause, token ).ConfigureAwait( false );

			using( OperationPauseController.EnterScope( pause ) )
			{
				if( !await OpCommitStaging.StageRelationshipsAsync( versionStaged, dependencies, token ).ConfigureAwait( false ) )
					throw new ArgumentException( $"Failed to stage version relationships for {versionStaged.payload?.GetValueOrDefault( nameof( HpVersion.name ) )}" );

				if( !await OpCommitStaging.StagePropertiesAsync( versionStaged, preReadProperties, token ).ConfigureAwait( false ) )
					throw new ArgumentException( $"Failed to stage version properties for {versionStaged.payload?.GetValueOrDefault( nameof( HpVersion.name ) )}" );
			}

			onRecordStaged?.Invoke();
		}
		catch( Exception e )
		{
			if( clearOnFailure )
				await commit.ServerClear().ConfigureAwait( false );
			if( e is OperationCanceledException )
				throw;
			HackLogger.Error( "PdmCommit", $"Staging failed for commit {commit.id}: {e.Message}", e );
			log?.Invoke( StatusMessage.ERROR, e.Message );
			return false;
		}
		return true;
	}

	internal static async Task PreResolveDirectoriesAsync(
		IEnumerable<HackFile> files,
		Dictionary<string, HpDirectory> directoryCache,
		CancellationToken token,
		OperationPauseController? pause = null )
	{
		List<(string Key, HackFile Representative)> missing = [];
		HashSet<string> seen = new( StringComparer.OrdinalIgnoreCase );
		foreach( HackFile hack in files )
		{
			token.ThrowIfCancellationRequested();
			if( hack.FullPath is null || !File.Exists( hack.FullPath ) )
				continue;
			string key = string.Join( PwaPaths.NameSeparator, PwaPaths.DirectorySegments( hack ) );
			if( !seen.Add( key ) )
				continue;
			lock( directoryCache )
			{
				if( directoryCache.ContainsKey( key ) )
					continue;
			}
			missing.Add( ( key, hack ) );
		}

		for( int i = 0; i < missing.Count; i++ )
		{
			await OperationPauseController.WaitIfPausedAsync( pause, token ).ConfigureAwait( false );
			token.ThrowIfCancellationRequested();
			using OperationPauseController.WorkScope _ = OperationPauseController.EnterScope( pause );
			await ResolveDirectoryCachedAsync( missing[ i ].Representative, directoryCache, token ).ConfigureAwait( false );
		}
	}

	private static ValueTask<HpDirectory?> ResolveDirectoryCachedAsync( HackFile hack, Dictionary<string, HpDirectory>? cache, CancellationToken token )
	{
		if( cache is null )
			return new ValueTask<HpDirectory?>( CreateDirectoriesAsync( hack, token ) );
		string key = string.Join( PwaPaths.NameSeparator, PwaPaths.DirectorySegments( hack ) );
		lock( cache )
		{
			if( cache.TryGetValue( key, out HpDirectory? existing ) )
				return ValueTask.FromResult<HpDirectory?>( existing );
		}
		return ResolveDirectorySlowAsync( hack, key, cache, token );
	}

	private static async ValueTask<HpDirectory?> ResolveDirectorySlowAsync(
		HackFile hack,
		string key,
		Dictionary<string, HpDirectory> cache,
		CancellationToken token )
	{
		HpDirectory? created = await CreateDirectoriesAsync( hack, token ).ConfigureAwait( false );
		if( created is not null )
		{
			lock( cache )
				cache[ key ] = created;
		}
		return created;
	}

	private static void ReadSwCommitMetadata(
		HackFile hack,
		out byte[]? preReadPreview,
		out bool hasPreReadPreview,
		out List<string[]>? preReadDeps,
		out List<SwFileReader.SwProperty>? preReadProperties,
		out string? swMetaError )
	{
		preReadPreview = null;
		hasPreReadPreview = false;
		preReadDeps = null;
		preReadProperties = null;
		swMetaError = null;

		if( hack.FullPath is null || !SwDocumentTypes.IsSolidWorks( hack.FullPath ) || SolidWorksUtil.DocMgr is not SwFileReader )
			return;

		SwStreamStore? opened;
		try
		{
			opened = SwStreamStore.Open( hack.FullPath );
			if( opened.Format == SwStreamStore.ContainerFormat.Unknown )
				return;
		}
		catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException or InvalidDataException )
		{
			HackLogger.Debug( "PdmCommit", $"Could not pre-open SolidWorks store for '{hack.FullPath}': {ex.Message}", ex );
			return;
		}

		try
		{
			preReadPreview = SwFileReader.GetPreviewPng( opened );
			hasPreReadPreview = true;
			List<string> refs = SwFileReader.GetReferences( opened, Path.GetFileName( hack.FullPath ) );
			preReadDeps = new List<string[]>( refs.Count );
			for( int i = 0; i < refs.Count; i++ )
			{
				string path = refs[ i ];
				preReadDeps.Add( [ SwReferenceResolver.FileName( path ), path ] );
			}
			preReadProperties = SwFileReader.ReadProperties( opened );
		}
		catch( Exception ex )
		{
			preReadDeps = null;
			preReadProperties = null;
			swMetaError = ex.Message;
		}
	}

	private static bool TryResolveReferences(
		HackFile hack,
		List<string[]>? preReadDeps,
		Action<StatusMessage, string>? log,
		out List<string[]>? dependencies )
	{
		dependencies = preReadDeps;
		if( dependencies is not null || !SwDocumentTypes.IsSolidWorksExtension( hack.TypeExt ) || hack.FullPath is null )
			return true;
		try
		{
			dependencies = SolidWorksUtil.DocMgr?.GetDependencies( hack.FullPath );
			return true;
		}
		catch( Exception e )
		{
			log?.Invoke( StatusMessage.WARNING, $"{hack.Name}: references and properties can't be read ({e.Message}); committing the file without them" );
			return false;
		}
	}
}
