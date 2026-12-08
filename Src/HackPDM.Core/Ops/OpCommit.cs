using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Odoo.Models;
using HackPDM.Core.Pdm;
using HackPDM.Core.Queries;
using HackPDM.Core.Services;
using HackPDM.Core.SolidWorks;
using HackPDM.Core.SolidWorks.Format;

namespace HackPDM.Core.Ops;

/// <summary>Filters commit candidates, ensures server directories exist, stages records, and commits atomically.</summary>
public static class OpCommit
{
	private const int LookupChunkSize = 50;
	private const int VersionChunkSize = 200;
	private static readonly string[] EntryLookupFields =
	[
		nameof( HpEntry.id ), nameof( HpEntry.name ), nameof( HpEntry.dir_id ), nameof( HpEntry.deleted ),
		nameof( HpEntry.checkout_user ), nameof( HpEntry.latest_version_id ), nameof( HpEntry.windows_complete_name ),
	];
	private static readonly string[] ChecksumOnlyFields = [ nameof( HpVersion.checksum ), nameof( HpVersion.file_size ) ];

	private readonly record struct SwCommitMetadata(
		byte[]? Preview, bool HasPreview, List<string[]>? Deps,
		List<SwFileReader.SwProperty>? Properties, string? Error );

	public static string[] DirectorySegments( HackFile hack ) => PwaPaths.DirectorySegments( hack );
	public static bool IsFilteredName( string? name ) => EntryStatusResolver.IsFilteredName( name );

	public static async Task<HpDirectory?> CreateDirectoriesAsync( HackFile? hack, CancellationToken token = default )
	{
		if( hack is null )
			return null;
		HpDirectory[]? dirs = await HpDirectory.CreateNew( PwaPaths.DirectorySegments( hack ), token ).ConfigureAwait( false );
		return dirs?.LastOrDefault()
			?? throw new InvalidOperationException( $"{HpDirectory.ModelName} didn't create any records" );
	}

	internal static async Task<bool> RunWorkflowAsync( IReadOnlyList<HackFile> files, OpContext context )
	{
		async Task<bool> FailAsync( string notifyMessage, string? logMessage = null )
		{
			if( logMessage is not null )
				context.Log( StatusMessage.ERROR, logMessage );
			await context.Reporter.NotifyAsync( notifyMessage, "Commit Files" ).ConfigureAwait( false );
			return false;
		}

		await context.WaitIfPausedAsync().ConfigureAwait( false );
		var (localOnly, remoteExisting, unchanged, remoteByServerName) = await SegmentCommitFilesAsync(
			files.Where( static h => !EntryStatusResolver.IsFilteredName( h.Name ) ),
			context.Log, context.Token, context.Pause ).ConfigureAwait( false );

		if( localOnly.Length == 0 && remoteExisting.Length == 0 )
		{
			if( unchanged.Length == 0 )
				return await FailAsync(
					"No eligible entries to commit (see the status log).", "--- No entries to commit ---" )
					.ConfigureAwait( false );
			await FinalizeCommittedFilesAsync( [], unchanged, context ).ConfigureAwait( false );
			return true;
		}

		(HackFile File, bool InOdoo)[] staged =
			[ .. localOnly.Select( static f => ( f, false ) ), .. remoteExisting.Select( static f => ( f, true ) ) ];
		try
		{
			HpPDMCommit commit = new() { node_by = OdooDefaults.Instance.MyNode?.id };
			await context.RunScopedAsync( () => commit.CreateCommitAsync( context.Token ) ).ConfigureAwait( false );

			context.Reporter.SetTotal( staged.Length );
			context.Log( StatusMessage.PROCESSING, "--- Preparing to stage records ---" );
			Dictionary<string, HpDirectory> directoryCache = new( StringComparer.OrdinalIgnoreCase );
			await PreResolveDirectoriesAsync( localOnly, directoryCache, context.Token, context.Pause ).ConfigureAwait( false );

			if( await StageBatchAsync( staged, commit, directoryCache, remoteByServerName, context )
				.ConfigureAwait( false ) is { } stageError )
				return await FailAsync( stageError ).ConfigureAwait( false );

			try
			{
				await context.WaitIfPausedAsync().ConfigureAwait( false );
			}
			catch( OperationCanceledException )
			{
				await commit.ServerClear().ConfigureAwait( false );
				throw;
			}

			(bool committed, string? error) serverCommit = await context
				.RunScopedAsync( () => commit.ServerCommit( context.Token ) ).ConfigureAwait( false );
			if( !serverCommit.committed )
				return await FailAsync(
					$"Commit failed: {serverCommit.error}", $"Commit failed on the server: {serverCommit.error}" )
					.ConfigureAwait( false );
		}
		catch( Exception ex ) when( ex is not OperationCanceledException )
		{
			return await FailAsync( $"Commit failed: {ex.Message}", $"Commit failed: {ex.Message}" ).ConfigureAwait( false );
		}

		await FinalizeCommittedFilesAsync( staged, unchanged, context ).ConfigureAwait( false );
		return true;
	}

	internal static async Task<(
		HackFile[] LocalOnly, HackFile[] RemoteExisting, HpEntry[] UnchangedCheckedOut,
		Dictionary<string, HpEntry> RemoteByServerName)> SegmentCommitFilesAsync(
		IEnumerable<HackFile> hackFiles, Action<StatusMessage, string>? log = null,
		CancellationToken token = default, OperationPauseController? pause = null )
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
			string dirPath = PwaPaths.ToServerDirectory( hack.DirectoryName ) ?? hack.DirectoryName ?? "";
			allowed.Add( ( hack, dirPath, PwaPaths.ServerWindowsName( hack ) ) );
		}
		if( allowed.Count == 0 )
			return ( [], [], [], new( StringComparer.OrdinalIgnoreCase ) );

		Dictionary<string, HpEntry> entryByServerName = await FetchRemoteEntriesByNameAsync( allowed, pause, token )
			.ConfigureAwait( false );
		int[] latestIds = [ .. entryByServerName.Values
			.Where( static e => e.deleted is not true && e.latest_version_id?.id is not ( null or 0 ) )
			.Select( static e => e.latest_version_id!.id!.Value )
			.Distinct() ];
		Dictionary<int, HpVersion> versionsById = await QueryDependencies.FetchVersionsMapAsync(
			latestIds, ChecksumOnlyFields, VersionChunkSize, pause, VersionFileService.RpcParallelism,
			"Could not look up latest version checksums", token ).ConfigureAwait( false );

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
					log?.Invoke( StatusMessage.ERROR,
						$"entry '{filePath}' already exists on the server as deleted (Dt); restore or permanently delete it before committing" );
					continue;
				}
				bool mine = entry.checkout_user?.id == myId;
				string? latest = entry.latest_version_id?.id is int vid and not 0
					&& versionsById.TryGetValue( vid, out HpVersion? ver )
					? VersionFileService.ExpectedChecksum( ver ) : null;
				if( latest is { Length: > 0 } && string.Equals( latest, hack.GetChecksum(), StringComparison.OrdinalIgnoreCase ) )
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
				}
				else
				{
					log?.Invoke( StatusMessage.ERROR,
						$"entry found remotely but is not checked out to current user: {filePath}" );
				}
				continue;
			}

			log?.Invoke( StatusMessage.INFO,
				$"Queued commit for {hack.Name} (Checksum: {hack.GetChecksum()}) for: {filePath}" );
			localOnly.Add( hack );
		}
		return ( [ .. localOnly ], [ .. remoteExisting ], [ .. unchanged ], entryByServerName );
	}

	internal static async Task<bool> CommitRecordInternalAsync(
		HackFile? hack, HpPDMCommit commit, bool inOdoo, Action<StatusMessage, string>? log,
		Action? onRecordStaged, Action<long>? onBytesUploaded,
		Dictionary<string, HpDirectory>? directoryCache, IReadOnlyDictionary<string, HpEntry>? remoteEntryCache,
		bool clearOnFailure, CancellationToken token, OperationPauseController? pause = null )
	{
		if( hack is null )
			return false;
		if( hack.FullPath is null || !File.Exists( hack.FullPath ) )
		{
			log?.Invoke( StatusMessage.ERROR,
				$"{hack.Name}: the file is no longer there ({hack.FullPath}); nothing was committed" );
			if( clearOnFailure )
				await commit.ServerClear().ConfigureAwait( false );
			return false;
		}

		await OperationPauseController.WaitIfPausedAsync( pause, token ).ConfigureAwait( false );
		SwCommitMetadata swMeta = ReadSwCommitMetadata( hack );

		try
		{
			token.ThrowIfCancellationRequested();
			var (entry, entryStaged) = await ResolveAndStageEntryAsync(
				hack, commit, inOdoo, directoryCache, remoteEntryCache, token, pause ).ConfigureAwait( false );
			if( entry.returnType is EntryReturnType.Failed )
			{
				if( clearOnFailure )
					await commit.ServerClear().ConfigureAwait( false );
				log?.Invoke( StatusMessage.ERROR, $"Error creating entry {entry.name}. Rolling back records..." );
				return false;
			}

			log?.Invoke( StatusMessage.PROCESSING, $"Staging {hack.Name}..." );
			string? stageError = null;
			byte[]? preview = swMeta.HasPreview ? swMeta.Preview : null;
			HpVersion? prepared = entry.returnType is EntryReturnType.GotExisting
				? OpCommitStaging.PrepareVersion( hack, entry, commit.id ?? 0, preview, swMeta.HasPreview )
				: entry.returnType is EntryReturnType.Staged && entryStaged is not null
					? OpCommitStaging.PrepareVersion( hack, entryStaged, preview, swMeta.HasPreview ) : null;
			HpRecordStaged? versionStaged = await OpCommitStaging.StageVersionAsync(
				prepared, entry.returnType is EntryReturnType.GotExisting,
				e => stageError = e, onBytesUploaded, token, pause ).ConfigureAwait( false );
			swMeta = swMeta with { Preview = null };

			if( versionStaged is not { id: not 0 } )
				throw new ArgumentException(
					$"Could not stage {hack.Name}: {stageError ?? "the version was not created"}" );
			if( !TryResolveReferences( hack, swMeta.Deps, swMeta.Error, out List<string[]>? dependencies, out string? refError ) )
			{
				log?.Invoke( StatusMessage.WARNING,
					$"{hack.Name}: references and properties can't be read ({refError}); committing the file without them" );
				onRecordStaged?.Invoke();
				return true;
			}

			await OperationPauseController.RunScopedAsync( pause, async () =>
			{
				object? stagedName = versionStaged.payload?.GetValueOrDefault( nameof( HpVersion.name ) );
				if( !await OpCommitStaging.StageRelationshipsAsync( versionStaged, dependencies, token )
					.ConfigureAwait( false ) )
					throw new ArgumentException( $"Failed to stage version relationships for {stagedName}" );
				if( !await OpCommitStaging.StagePropertiesAsync( versionStaged, swMeta.Properties, token )
					.ConfigureAwait( false ) )
					throw new ArgumentException( $"Failed to stage version properties for {stagedName}" );
			}, token ).ConfigureAwait( false );
			onRecordStaged?.Invoke();
			return true;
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
	}

	private static async Task PreResolveDirectoriesAsync(
		IEnumerable<HackFile> files, Dictionary<string, HpDirectory> directoryCache,
		CancellationToken token, OperationPauseController? pause )
	{
		foreach( HackFile hack in files )
		{
			token.ThrowIfCancellationRequested();
			if( hack.FullPath is not null && File.Exists( hack.FullPath ) )
				await ResolveDirectoryCachedAsync( hack, directoryCache, token, pause ).ConfigureAwait( false );
		}
	}

	private static async Task<string?> StageBatchAsync(
		(HackFile File, bool InOdoo)[] staged, HpPDMCommit commit,
		Dictionary<string, HpDirectory> directoryCache, IReadOnlyDictionary<string, HpEntry> remoteByServerName,
		OpContext context )
	{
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
			try
			{
				ParallelOptions parallelOptions = new()
				{
					MaxDegreeOfParallelism = staged.Length == 1 ? 1 : OdooRpc.ChunkParallelism,
					CancellationToken = batchCts.Token,
				};
				await Parallel.ForEachAsync( staged, parallelOptions, async ( item, ct ) =>
				{
					await OperationPauseController.WaitIfPausedAsync( context.Pause, ct ).ConfigureAwait( false );
					bool ok = await CommitRecordInternalAsync(
						item.File, commit, item.InOdoo, LogWithStageError,
						() => context.Reporter.Advance( 1 ), bytes => context.Reporter.AddUploadedBytes( bytes ),
						directoryCache, remoteByServerName, clearOnFailure: false, ct, context.Pause )
						.ConfigureAwait( false );
					if( !ok )
					{
						Interlocked.Exchange( ref stageFailed, 1 );
						batchCts.Cancel();
					}
				} ).ConfigureAwait( false );
			}
			catch( OperationCanceledException ) when(
				!context.Token.IsCancellationRequested && Volatile.Read( ref stageFailed ) != 0 )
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
				return $"Commit failed: {Volatile.Read( ref lastStageError ) ?? "staging failed; changes rolled back."}";
			}
			return null;
		}
		finally
		{
			context.Reporter.EndUploadTransfer();
		}
	}

	private static async Task FinalizeCommittedFilesAsync(
		(HackFile File, bool InOdoo)[] stagedFiles, HpEntry[] unchangedCheckedOut, OpContext context )
	{
		foreach( var (committedFile, _) in stagedFiles )
		{
			if( committedFile.FullPath is { Length: > 0 } localPath )
			{
				FileOps.SetReadOnly( localPath, true );
				committedFile.Info = null;
			}
		}

		if( unchangedCheckedOut.Length > 0 )
		{
			await context.WaitIfPausedAsync().ConfigureAwait( false );
			context.Log( StatusMessage.INFO,
				$"{unchangedCheckedOut.Length} unchanged file(s): checked in without a new version" );
			await VersionFileService.ReleaseCheckoutsAsync(
				unchangedCheckedOut, OdooDefaults.Instance.OdooId, context.Log,
				progress: null, verifyLocalChanges: false, revertLocalChanges: false, context.Token )
				.ConfigureAwait( false );
		}

		context.Reporter.Complete();
		await context.Reporter.NotifyAsync( "Completed!" ).ConfigureAwait( false );
	}

	private static async Task<Dictionary<string, HpEntry>> FetchRemoteEntriesByNameAsync(
		List<(HackFile Hack, string FilePath, string ServerName)> allowed,
		OperationPauseController? pause, CancellationToken token )
	{
		List<string> distinctNames =
			[ .. allowed.Select( static a => a.ServerName ).Distinct( StringComparer.OrdinalIgnoreCase ) ];
		HpEntry[]?[] pages = await OdooRpc.FetchChunksAsync(
			distinctNames, LookupChunkSize, pause,
			async ( chunk, ct ) =>
			{
				Result<HpEntry[]> batch = await Repository<HpEntry>.SearchReadAsync(
					QueryDependencies.BuildILikeOrDomain( nameof( HpEntry.windows_complete_name ), chunk ),
					FieldSelection.Only( EntryLookupFields ), token: ct ).ConfigureAwait( false );
				return batch.Ok ? batch.Value
					: throw new OdooException( $"Could not look up existing remote entries: {batch.Error}" );
			}, token, VersionFileService.RpcParallelism ).ConfigureAwait( false );

		Dictionary<string, HpEntry> map = new( StringComparer.OrdinalIgnoreCase );
		foreach( HpEntry found in OdooRpc.Flatten( pages ) )
		{
			if( found.id is not null and not 0 && found.windows_complete_name is { Length: > 0 } wcn
				&& ( !map.TryGetValue( wcn, out HpEntry? existing )
					|| ( existing.deleted is true && found.deleted is not true ) ) )
				map[ wcn ] = found;
		}
		return map;
	}

	private static async Task<(HpEntry Entry, HpRecordStaged? Staged)> ResolveAndStageEntryAsync(
		HackFile hack, HpPDMCommit commit, bool inOdoo, Dictionary<string, HpDirectory>? directoryCache,
		IReadOnlyDictionary<string, HpEntry>? remoteEntryCache, CancellationToken token, OperationPauseController? pause )
	{
		using OperationPauseController.WorkScope _ = OperationPauseController.EnterScope( pause );
		HpEntry? entry;
		if( inOdoo )
		{
			string serverName = PwaPaths.ServerWindowsName( hack );
			if( remoteEntryCache is not null && remoteEntryCache.TryGetValue( serverName, out HpEntry? cached )
				&& cached.id is not null and not 0 )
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
				throw new InvalidOperationException(
					$"Could not find existing remote entry for {hack.Name}; aborting commit to prevent duplicate records." );
		}
		else
		{
			HpDirectory? dir = await ResolveDirectoryCachedAsync( hack, directoryCache, token ).ConfigureAwait( false );
			entry = OpCommitStaging.NewEntry( hack, dir?.id ?? 0, commit )
				?? throw new InvalidOperationException(
					$"Could not create entry metadata for {hack.Name} (restricted file type)." );
		}

		HpRecordStaged? staged = entry.returnType is EntryReturnType.Staged
			? await OpCommitStaging.StageEntryAsync( entry, token ).ConfigureAwait( false ) : null;
		return ( entry, staged );
	}

	private static async ValueTask<HpDirectory?> ResolveDirectoryCachedAsync(
		HackFile hack, Dictionary<string, HpDirectory>? cache, CancellationToken token,
		OperationPauseController? pause = null )
	{
		if( cache is null )
			return await CreateDirectoriesAsync( hack, token ).ConfigureAwait( false );
		string key = string.Join( PwaPaths.NameSeparator, PwaPaths.DirectorySegments( hack ) );
		lock( cache )
		{
			if( cache.TryGetValue( key, out HpDirectory? existing ) )
				return existing;
		}
		HpDirectory? created = await OperationPauseController.RunScopedAsync(
			pause, () => CreateDirectoriesAsync( hack, token ), token ).ConfigureAwait( false );
		if( created is not null )
		{
			lock( cache )
				cache[ key ] = created;
		}
		return created;
	}

	private static SwCommitMetadata ReadSwCommitMetadata( HackFile hack )
	{
		if( hack.FullPath is null || !SwDocumentTypes.IsSolidWorks( hack.FullPath ) || SolidWorksUtil.DocMgr is not SwFileReader )
			return default;

		SwStreamStore opened;
		try
		{
			opened = SwStreamStore.Open( hack.FullPath );
			if( opened.Format == SwStreamStore.ContainerFormat.Unknown )
				return default;
		}
		catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException or InvalidDataException )
		{
			HackLogger.Debug( "PdmCommit", $"Could not pre-open SolidWorks store for '{hack.FullPath}': {ex.Message}", ex );
			return default;
		}

		try
		{
			List<string[]> deps = [ .. SwFileReader.GetReferences( opened, Path.GetFileName( hack.FullPath ) )
				.Select( static p => new[] { SwReferenceResolver.FileName( p ), p } ) ];
			return new SwCommitMetadata(
				SwFileReader.GetPreviewPng( opened ), HasPreview: true, deps,
				SwFileReader.ReadProperties( opened ), Error: null );
		}
		catch( Exception ex )
		{
			return new SwCommitMetadata( null, HasPreview: false, null, null, ex.Message );
		}
	}

	private static bool TryResolveReferences(
		HackFile hack, List<string[]>? preReadDeps, string? preReadError,
		out List<string[]>? dependencies, out string? error )
	{
		dependencies = preReadDeps;
		error = preReadError;
		if( error is not null )
			return false;
		if( dependencies is not null || !SwDocumentTypes.IsSolidWorksExtension( hack.TypeExt ) || hack.FullPath is null )
			return true;
		try
		{
			dependencies = SolidWorksUtil.DocMgr?.GetDependencies( hack.FullPath );
			return true;
		}
		catch( Exception e )
		{
			error = e.Message;
			return false;
		}
	}
}
