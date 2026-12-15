using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Odoo.Models;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.Core.SolidWorks;
using HackPDM.Core.SolidWorks.Format;

namespace HackPDM.Core.Ops;

/// <summary>Builds and stages entry, version, dependency relationship, and SolidWorks property records.</summary>
public static class OpCommitStaging
{
	internal const string UploadSource = "__upload_source";
	internal const string UploadChecksum = "__upload_sha1";

	public static HpEntry? NewEntry( HackFile hack, int dirId, HpPDMCommit? commit = null )
	{
		HpType? type = TypeOf( hack, out bool restricted );
		if( restricted )
			return null;

		return new HpEntry
		{
			commit_id = new Many2One { id = commit?.id },
			name = hack.Name,
			deleted = false,
			dir_id = dirId,
			LocalFile = hack,
			returnType = EntryReturnType.Staged,
			cat_id = type?.cat_id?.id,
			type_id = type?.id,
		};
	}

	public static async Task<HpEntry?> FindRemoteEntryAsync( HpEntry entry, CancellationToken token = default )
	{
		OdooDomain domain = OdooDomain
			.Where( nameof( HpEntry.name ), Operators.ILikeEqual, PwaPaths.EscapeLikeLiteral( entry.name ?? "" ) )
			.And( nameof( HpEntry.dir_id ), entry.dir_id?.id );
		Result<HpEntry[]> res = await Repository<HpEntry>.SearchReadAsync( domain, token: token ).ConfigureAwait( false );
		if( !res.Ok )
			throw new OdooException( $"Could not look up remote entry '{entry.name}': {res.Error}" );

		HpEntry? found = res.Value?.FirstOrDefault( static e => e.deleted is not true ) ?? res.Value?.FirstOrDefault();
		if( found?.deleted is true )
			throw new InvalidOperationException( $"Entry '{entry.name}' already exists on the server as deleted (Dt)." );
		if( found is { id: not 0 } )
			found.returnType = EntryReturnType.GotExisting;
		return found;
	}

	public static async Task<HpRecordStaged?> StageEntryAsync( HpEntry entry, CancellationToken token = default )
	{
		HpRecordStaged? staged = await entry.StageRecAsync( false, token: token ).ConfigureAwait( false );
		entry.returnType = staged?.id is null or 0 ? EntryReturnType.Failed : EntryReturnType.Staged;
		return staged;
	}

	internal static HpVersion? PrepareVersion(
		HackFile hack, HpEntry entry, int commitId, byte[]? preReadPreview = null, bool hasPreReadPreview = false )
		=> NewVersion( hack, entry.id, entry.dir_id, entry.windows_complete_name,
			(Many2One?)commitId, preReadPreview, hasPreReadPreview );

	internal static HpVersion? PrepareVersion(
		HackFile hack, HpRecordStaged stagedEntry, byte[]? preReadPreview = null, bool hasPreReadPreview = false )
		=> NewVersion(
			hack, stagedEntry.id,
			stagedEntry.payload?.GetValueOrDefault( nameof( HpEntry.dir_id ) ) as int?,
			stagedEntry.payload?.GetValueOrDefault( nameof( HpEntry.windows_complete_name ) ) as string,
			stagedEntry.commit_id, preReadPreview, hasPreReadPreview );

	internal static async Task<HpRecordStaged?> StageVersionAsync(
		HpVersion? version, bool existingEntry, Action<string>? reportError, Action<long>? onBytesUploaded,
		CancellationToken token = default, OperationPauseController? pause = null )
	{
		if( version is null )
			return null;
		await OperationPauseController.WaitIfPausedAsync( pause, token ).ConfigureAwait( false );
		token.ThrowIfCancellationRequested();
		if( existingEntry )
			version.HashedValues[ "__internal__existing" ] = true;

		int? uploadId = null;
		if( version.HashedValues.GetValueOrDefault( UploadSource ) is string path )
		{
			string? precomputedSha1 = version.HashedValues.GetValueOrDefault( UploadChecksum ) as string;
			Result<int> uploaded = await ContentTransfer
				.UploadFileAsync( path, token, onBytesUploaded, precomputedSha1, pause ).ConfigureAwait( false );
			if( !uploaded.Ok )
			{
				version.LastError = uploaded.Error;
				reportError?.Invoke( $"upload of {Path.GetFileName( path )} failed: {uploaded.Error}" );
				return null;
			}
			uploadId = uploaded.Value;
		}

		await OperationPauseController.WaitIfPausedAsync( pause, token ).ConfigureAwait( false );
		HpRecordStaged? staged = version.PreStageRec();
		int inlineBytes = version.file_contents?.Length ?? 0;
		version.file_contents = null;
		if( staged is null )
			return null;
		if( uploadId is { } id )
			staged.payload![ "upload_id" ] = id;

		staged.CreateTimeoutMs = ContentTransfer.TimeoutMs( inlineBytes );
		await OperationPauseController.RunScopedAsync( pause, () => staged.CreateAsync( token: token ), token )
			.ConfigureAwait( false );
		staged.payload?.Remove( nameof( HpVersion.file_contents ) );
		version.LastError = staged.LastError;
		if( staged.id is not null and not 0 )
		{
			if( uploadId is null && inlineBytes > 0 )
				onBytesUploaded?.Invoke( inlineBytes );
			return staged;
		}
		reportError?.Invoke( $"the server refused the version: {staged.LastError}" );
		return null;
	}

	internal static async Task<bool> StageMetadataAsync(
		HpRecordStaged version, List<string[]>? preReadDependencies, List<SwFileReader.SwProperty>? preReadProperties,
		SwReferenceResolver? sharedResolver = null, CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		if( SolidWorksFileOf( version ) is not { } file )
			return true;

		List<HpRecordStaged>? rels = BuildRelationshipRows( version, file, preReadDependencies, sharedResolver, token );
		if( rels is null )
			return false;
		List<HpRecordStaged>? props = BuildPropertyRows( version, file, preReadProperties );
		if( props is null )
			return false;

		if( rels.Count == 0 && props.Count == 0 )
			return true;
		List<HpRecordStaged> combined = rels.Count == 0 ? props : props.Count == 0 ? rels : [ .. rels, .. props ];
		if( await HpRecordStaged.MultiCreateAsync( combined, token: token ).ConfigureAwait( false ) is { Ok: false } failed )
		{
			HackLogger.Error( nameof( OpCommitStaging ), $"Unable to stage relationships/properties: {failed.Error}" );
			return false;
		}
		return true;
	}

	private static List<HpRecordStaged>? BuildRelationshipRows(
		HpRecordStaged version, string file, List<string[]>? preReadDependencies,
		SwReferenceResolver? sharedResolver, CancellationToken token )
	{
		try
		{
			SwReferenceResolver resolver = sharedResolver ?? new( HackDefaults.Instance?.PwaPathAbsolute );
			List<SwDependencies.Reference> references = preReadDependencies is not null
				? [ .. preReadDependencies.Select( dep =>
					new SwDependencies.Reference( dep[ 1 ], resolver.Resolve( dep[ 1 ], file, token ) ) ) ]
				: SwDependencies.Of( file, resolver, token );

			return [ .. references.Select( reference =>
			{
				string path = reference.Local ?? reference.Stored;
				return new HpRecordStaged
				{
					commit_id = version.commit_id,
					committing_id = version.commit_id,
					target_model = HpVersionRelationship.ModelName,
					payload = new Dictionary<string, object?>
					{
						[ "path" ] = path,
						[ nameof( HpVersion.windows_complete_name ) ] = PwaPaths.ToServerName( path ),
						[ "version" ] = new Dictionary<string, object?>
						{
							[ nameof( HpVersion.name ) ] = version.payload?.GetValueOrDefault( nameof( HpVersion.name ) ),
							[ nameof( HpVersion.entry_id ) ] = version.payload?.GetValueOrDefault( nameof( HpVersion.entry_id ) ),
							[ "version_staged_id" ] = version.id,
						},
					},
				};
			} ) ];
		}
		catch( OperationCanceledException )
		{
			throw;
		}
		catch( Exception e )
		{
			HackLogger.Error( nameof( OpCommitStaging ), $"Unable to create relationships: {e.Message}", e );
			return null;
		}
	}

	private static List<HpRecordStaged>? BuildPropertyRows(
		HpRecordStaged version, string file, List<SwFileReader.SwProperty>? preReadProperties )
	{
		List<HpRecordStaged> rows = [];
		try
		{
			int versionId = version.id is int id and not 0 ? id : throw new ArgumentException( "version id not defined" );
			IEnumerable<(string Config, string Name, string Type, object? Value)> source = preReadProperties is not null
				? preReadProperties.Select( static p => ( p.Configuration, p.Name, p.Type, (object?)p.Value ) )
				: ( SolidWorksUtil.DocMgr?.GetProperties( file ) ?? [] )
					.Select( static p => ( p.Item1, p.Item2, p.Item3, (object?)p.Item4 ) );

			foreach( var (config, name, type, value) in source )
			{
				if( HpVersionProperty.FromSwProperty( config, name, type, value, versionId, version.commit_id )
					?.PreStageRec( false ) is { } staged )
					rows.Add( staged );
			}
			return rows;
		}
		catch( Exception e )
		{
			HackLogger.Error( nameof( OpCommitStaging ),
				$"Unable to create properties for staged version {version.id}: {e.Message}", e );
			return null;
		}
	}

	private static HpVersion? NewVersion(
		HackFile hack, Many2One? entryId, Many2One? dirId, string? serverName,
		Many2One? commit, byte[]? preReadPreview, bool hasPreReadPreview )
	{
		TypeOf( hack, out bool restricted );
		if( restricted )
			return null;

		string? uploadFrom = hack.FileContents is null && LargeFileOnDisk( hack ) ? hack.FullPath : null;
		byte[]? contents = uploadFrom is null ? hack.FileContents ?? ReadContents( hack ) : null;
		if( contents is null && uploadFrom is null )
			return null;

		HpVersion version = new()
		{
			name = hack.Name,
			dir_id = dirId,
			entry_id = entryId,
			file_ext = hack.TypeExt is { Length: > 1 } ext ? ext[ 1.. ].ToLowerInvariant() : "",
			WinPathway = serverName,
			node_id = OdooDefaults.Instance.Lookups.MyNode?.id,
			file_contents = contents,
			preview_image = hasPreReadPreview ? preReadPreview : PreviewOf( hack ),
			commit_id = commit,
			HashedValues = { [ nameof( HpVersion.windows_complete_name ) ] = serverName },
		};
		if( uploadFrom is not null )
		{
			version.HashedValues[ UploadSource ] = uploadFrom;
			if( hack.Checksum is { Length: 40 } sha1 )
				version.HashedValues[ UploadChecksum ] = sha1;
		}
		return version;
	}

	private static bool LargeFileOnDisk( HackFile hack )
	{
		try
		{
			return hack.FullPath is { Length: > 0 } path
				&& new FileInfo( path ) is { Exists: true } info && ContentTransfer.IsLarge( info.Length );
		}
		catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException )
		{
			return false;
		}
	}

	private static byte[]? ReadContents( HackFile hack )
	{
		try {
			return File.ReadAllBytes( hack.FullPath ?? "" );
		} catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException ) {
			HackLogger.Error( nameof( OpCommitStaging ), $"Failed reading '{hack.FullPath}': {ex.Message}", ex );
			return null;
		}
	}

	private static byte[]? PreviewOf( HackFile hack )
	{
		if( hack.FullPath is not { } path || !SwDocumentTypes.IsSolidWorks( path ) )
			return null;
		try
		{
			return SolidWorksUtil.DocMgr?.GetPreviewPng( path );
		}
		catch( Exception ex )
		{
			HackLogger.Debug( nameof( OpCommitStaging ), $"No preview extracted for '{path}': {ex.Message}", ex );
			return null;
		}
	}

	private static HpType? TypeOf( HackFile hack, out bool restricted )
	{
		OdooLookupCache lookups = OdooDefaults.Instance.Lookups;
		HpType? type = null;
		bool known = hack.TypeExt is { Length: > 0 } ext && lookups.ExtToType.TryGetValue( ext, out type );
		restricted = lookups.RestrictTypes is true && !known;
		return type;
	}

	private static string? SolidWorksFileOf( HpRecordStaged? version )
	{
		string? ext = version?.payload?.GetValueOrDefault( nameof( HpVersion.file_ext ) )?.ToString();
		if( version is null || !SwDocumentTypes.IsSolidWorksExtension( ext ) )
			return null;
		string serverName = version.HashedValues.GetValueOrDefault( nameof( HpVersion.windows_complete_name ) ) as string
			?? throw new ArgumentException( $"staged version {version.id} has no path" );
		return PwaPaths.ToAbsolute( serverName );
	}
}
