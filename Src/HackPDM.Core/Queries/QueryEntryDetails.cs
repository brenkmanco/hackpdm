using HackPDM.Core.Odoo;
using HackPDM.Core.Odoo.Models;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.Core.SolidWorks;

namespace HackPDM.Core.Queries;

/// <summary>Loads detail tabs (history, parents, children, properties, version info) and preview images (LoadAsync -> Shape).</summary>
public interface IQueryEntryDetails
{
	Task<List<HistoryRow>> GetHistoryAsync( EntryRow entry, CancellationToken token = default );
	Task<List<ParentRow>> GetParentsAsync( EntryRow entry, CancellationToken token = default );
	Task<List<ChildrenRow>> GetChildrenAsync( EntryRow entry, CancellationToken token = default );
	Task<List<PropertiesRow>> GetPropertiesAsync( EntryRow entry, CancellationToken token = default );
	Task<List<VersionRow>> GetVersionInfoAsync( EntryRow entry, CancellationToken token = default );
	ValueTask<byte[]?> GetPreviewImageAsync( int? versionId, CancellationToken token = default );
	ValueTask<byte[]?> GetLocalPreviewImageAsync( string? filePath, CancellationToken token = default );
	Task<Result<bool>> UploadPreviewImageAsync( int versionId, byte[] imageBytes, CancellationToken token = default );
}

public sealed class QueryEntryDetails( IPdmOperationLock? operationLock = null ) : IQueryEntryDetails
{
	private static readonly string[] HistoryIncludedFields =
	[
		nameof( HpVersion.file_modify_stamp ),
		nameof( HpVersion.file_size ),
	];
	private static readonly string[] HistoryInsertFields = [ "create_uid" ];
	private static readonly string[] RelationIncludedFields = [ nameof( HpVersion.name ) ];
	private static readonly string[] RelationInsertFields = [ "directory_complete_name" ];
	private static readonly string[] PropertyExcludedFields = [ nameof( HpVersionProperty.entry_id ) ];
	private static readonly string[] VersionInfoIncludedFields =
	[
		nameof( HpVersion.name ), nameof( HpVersion.checksum ), nameof( HpVersion.file_size ),
		nameof( HpVersion.dir_id ), nameof( HpVersion.node_id ), nameof( HpVersion.entry_id ),
		nameof( HpVersion.attachment_id ), nameof( HpVersion.file_modify_stamp ),
	];

	public async Task<List<HistoryRow>> GetHistoryAsync( EntryRow entry, CancellationToken token = default )
	{
		if( entry.Id is not int id )
			return [];
		HpVersion[] versions = await HpEntry.GetRelatedRecordByIdsAsync<HpVersion>(
			[ id ], "version_ids", includedFields: HistoryIncludedFields, insertFields: HistoryInsertFields,
			token: token ).ConfigureAwait( false ) ?? [];
		return ShapeHistory( versions, OdooDefaults.Instance.Lookups.IdToUser );
	}

	public async Task<List<ParentRow>> GetParentsAsync( EntryRow entry, CancellationToken token = default )
		=> ShapeRelatedRows(
			await LoadRelatedVersionsAsync( entry, nameof( HpVersion.parent_ids ), token ).ConfigureAwait( false ),
			static v => new ParentRow { Version = v.id ?? 0, Name = v.name, BasePath = v.WinPathway },
			static r => r.Version );

	public async Task<List<ChildrenRow>> GetChildrenAsync( EntryRow entry, CancellationToken token = default )
		=> entry.Id is null
			? []
			: ShapeRelatedRows(
				await LoadRelatedVersionsAsync( entry, nameof( HpVersion.child_ids ), token ).ConfigureAwait( false ),
				static v => new ChildrenRow { Version = v.id ?? 0, Name = v.name, BasePath = v.WinPathway ?? "" },
				static r => r.Version );

	public async Task<List<PropertiesRow>> GetPropertiesAsync( EntryRow entry, CancellationToken token = default )
	{
		if( entry.Id is not int id )
			return [];
		HpVersionProperty[] props = await HpEntry.GetRelatedRecordByIdsAsync<HpVersionProperty>(
			[ id ], "version_ids.version_property_ids", excludedFields: PropertyExcludedFields, token: token )
			.ConfigureAwait( false ) ?? [];
		return ShapeProperties( props );
	}

	public async Task<List<VersionRow>> GetVersionInfoAsync( EntryRow entry, CancellationToken token = default )
	{
		if( entry.Id is null )
			return [];
		HpVersion? version = entry.LatestId is null
			? ( await HpEntry.GetRelatedRecordByIdsAsync<HpVersion>(
				[ entry.Id.Value ], nameof( HpEntry.latest_version_id ),
				includedFields: VersionInfoIncludedFields, token: token )
				.ConfigureAwait( false ) )?.FirstOrDefault()
			: await HpVersion.GetRecordByIdAsync(
				entry.LatestId.Value, includedFields: VersionInfoIncludedFields, token: token )
				.ConfigureAwait( false );
		return ShapeVersionInfo( version );
	}

	public async ValueTask<byte[]?> GetPreviewImageAsync( int? versionId, CancellationToken token = default )
	{
		if( token.IsCancellationRequested || versionId is not int id || id == 0 )
			return null;
		HpVersion? version = ( await HpVersion.GetRecordsByIdsAsync(
			[ id ], includedFields: [ nameof( HpVersion.preview_image ) ], token: token )
			.ConfigureAwait( false ) )?.FirstOrDefault();
		return !token.IsCancellationRequested && version?.preview_image is { Length: > 0 } bytes ? bytes : null;
	}

	public async ValueTask<byte[]?> GetLocalPreviewImageAsync( string? filePath, CancellationToken token = default )
	{
		if( token.IsCancellationRequested
			|| filePath is null
			|| ShellLauncher.HasControlChars( filePath )
			|| !Path.IsPathFullyQualified( filePath )
			|| !( PwaPaths.IsInsideDirectory( filePath, PwaPaths.Vault, allowRoot: false )
				|| PwaPaths.IsInsideDirectory( filePath, PdmConstants.TemporaryPath, allowRoot: false ) )
			|| !SwDocumentTypes.IsSolidWorks( filePath )
			|| SolidWorksUtil.DocMgr is not { } reader )
			return null;
		string fullPath = Path.GetFullPath( filePath );
		return await Task.Run( () => token.IsCancellationRequested ? null : reader.GetPreviewPng( fullPath ) ).ConfigureAwait( false );
	}

	public async Task<Result<bool>> UploadPreviewImageAsync( int versionId, byte[] imageBytes, CancellationToken token = default )
	{
		if( versionId <= 0 )
		{
			operationLock?.ThrowIfLockedByOther( "Upload Preview Image" );
			return Result<bool>.Fail( "Select a committed file version before uploading a preview image." );
		}
		token.ThrowIfCancellationRequested();
		using IDisposable? operationLease = operationLock?.AcquireOrThrow( "Upload Preview Image" );

		(string? validationError, string? base64) = await Task.Run( () =>
		{
			token.ThrowIfCancellationRequested();
			return PreviewImageValidator.Validate( imageBytes ) is { } err
				? ( err, (string?)null ) : ( (string?)null, Convert.ToBase64String( imageBytes ) );
		}, token ).ConfigureAwait( false );
		if( validationError is not null )
			return Result<bool>.Fail( validationError );

		Dictionary<string, object?> values = new() { [ nameof( HpVersion.preview_image ) ] = base64 };
		return await OdooRpc.WriteAsync( HpVersion.ModelName, [ versionId ], values, token: token ).ConfigureAwait( false );
	}

	private static async Task<HpVersion[]> LoadRelatedVersionsAsync( EntryRow entry, string relation, CancellationToken token )
		=> ( entry switch
		{
			{ LatestId: not ( null or 0 ) } => await HpVersion.GetRelatedRecordByIdsAsync<HpVersion>(
				[ entry.LatestId.Value ], relation, includedFields: RelationIncludedFields,
				insertFields: RelationInsertFields, token: token ).ConfigureAwait( false ),
			{ Id: not ( null or 0 ) } => await HpEntry.GetRelatedRecordByIdsAsync<HpVersion>(
				[ entry.Id.Value ], $"{nameof( HpEntry.latest_version_id )}.{relation}",
				includedFields: RelationIncludedFields, insertFields: RelationInsertFields, token: token )
				.ConfigureAwait( false ),
			_ => null,
		} ) ?? [];

	internal static List<HistoryRow> ShapeHistory( HpVersion[] versions, IReadOnlyDictionary<int, HpUser> idToUser )
		=> [ .. versions.Select( version =>
		{
			int? modUser = OdooValues.Many2OneId( version.HashedValues.GetValueOrDefault( "create_uid" ) );
			return new HistoryRow
			{
				Version = version.id ?? 0,
				ModUser = modUser is int u ? idToUser.GetValueOrDefault( u ) : null,
				ModDate = version.file_modify_stamp,
				Size = version.file_size,
				RelDate = null,
			};
		} ).OrderByDescending( static r => r.Version ) ];

	internal static List<TRow> ShapeRelatedRows<TRow>(
		HpVersion[] versions, Func<HpVersion, TRow> map, Func<TRow, int> orderKey )
		=> [ .. versions.Select( map ).OrderByDescending( orderKey ) ];

	internal static List<PropertiesRow> ShapeProperties( HpVersionProperty[] props )
		=> [ .. props.Where( static p => p.id is not ( null or 0 ) ).Select( static p =>
		{
			PropertyType type = p.GetValueType();
			return new PropertiesRow
			{
				Version = p.version_id?.id ?? 0,
				Configuration = p.sw_config_name,
				Name = p.prop_name,
				Property = p.prop_id,
				Type = type,
				ValueData = type switch
				{
					PropertyType.Yesno => p.yesno_value,
					PropertyType.Number => p.number_value,
					PropertyType.Text => p.text_value,
					PropertyType.Date => p.date_value,
					_ => null,
				},
			};
		} ).OrderByDescending( static r => r.Version ) ];

	internal static List<VersionRow> ShapeVersionInfo( HpVersion? version )
		=> version is null
			? []
			:
			[
				new VersionRow
				{
					Id = version.id ?? 0, Name = version.name, Checksum = version.checksum,
					FileSize = version.file_size, DirectoryId = version.dir_id, NodeId = version.node_id,
					EntryId = version.entry_id, AttachmentId = version.attachment_id,
					ModifyDate = version.file_modify_stamp, OdooCompletePath = version.dir_id?.name,
				},
			];
}
