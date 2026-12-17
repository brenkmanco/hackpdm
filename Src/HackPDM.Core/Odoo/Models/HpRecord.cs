using System.Collections.Frozen;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Text.Json;

using HackPDM.Core.Services;

namespace HackPDM.Core.Odoo.Models;

/// <summary>Minimal reference to an Odoo record by id (used by Many2One / x2many fields).</summary>
[Bindable( true )]
public class HpModel
{
	public int? id { get; set; }

	public static implicit operator int?( HpModel? model ) => model?.id;
	public static implicit operator HpModel?( int? id ) => id is null ? null : new() { id = id };
}

/// <summary>Odoo many2one reference: [id, "display_name"].</summary>
[Bindable( true )]
public sealed class Many2One : HpModel
{
	public string? name { get; set; }

	public static implicit operator int?( Many2One? model ) => model?.id;
	public static implicit operator Many2One?( int? id ) => id is null ? null : new() { id = id };
	public static implicit operator string?( Many2One? model ) => model?.name;
	public static implicit operator Many2One?( string? name ) => name is null ? null : new() { name = name };
}

/// <summary>Base collection for Odoo one2many and many2many id lists.</summary>
public abstract class MultiRecord : Collection<HpModel?>
{
	protected MultiRecord() { }
	protected MultiRecord( IEnumerable<int> ids )
	{
		foreach( int id in ids )
			Items.Add( new HpModel { id = id } );
	}

	public int[] IdValues
		=> Items.Count == 0 ? [] : [ .. Items.Select( static m => m?.id ).OfType<int>() ];

	public static implicit operator int[]( MultiRecord? multi ) => multi?.IdValues ?? [];
}

public sealed class Many2Many : MultiRecord
{
	public Many2Many() { }
	public Many2Many( IEnumerable<int> ids ) : base( ids ) { }
	public static implicit operator Many2Many( int[] ids ) => new( ids );
}

public sealed class One2Many : MultiRecord
{
	public One2Many() { }
	public One2Many( IEnumerable<int> ids ) : base( ids ) { }
	public static implicit operator One2Many( int[] ids ) => new( ids );
}

/// <summary>Zero-reflection descriptor for a single Odoo model field.</summary>
public readonly struct OdooField<T>( string name, Action<T, object?> read, Func<T, object?> write )
{
	public string Name { get; } = name;
	public Action<T, object?> Read { get; } = read;
	public Func<T, object?> Write { get; } = write;

	private static OdooField<T> Map<TVal>(
		string name,
		Func<object?, TVal> read,
		Action<T, TVal> set,
		Func<T, TVal> get,
		Func<TVal, object?>? write = null )
		=> new( name, ( r, v ) => set( r, read( v ) ), write is null ? r => get( r ) : r => write( get( r ) ) );

	public static OdooField<T> String( string name, Action<T, string?> set, Func<T, string?> get )
		=> Map( name, OdooValues.ReadString, set, get );
	public static OdooField<T> Bool( string name, Action<T, bool?> set, Func<T, bool?> get )
		=> Map( name, OdooValues.ReadBool, set, get, OdooValues.OutBool );
	public static OdooField<T> Int( string name, Action<T, int?> set, Func<T, int?> get )
		=> Map( name, OdooValues.ReadInt, set, get );
	public static OdooField<T> Long( string name, Action<T, long?> set, Func<T, long?> get )
		=> Map( name, OdooValues.ReadLong, set, get );
	public static OdooField<T> Float( string name, Action<T, float?> set, Func<T, float?> get )
		=> Map( name, OdooValues.ReadFloat, set, get, OdooValues.OutFloat );
	public static OdooField<T> DateTime( string name, Action<T, DateTime?> set, Func<T, DateTime?> get )
		=> Map( name, OdooValues.ReadDateTime, set, get, OdooValues.OutDateTime );
	public static OdooField<T> Many2One( string name, Action<T, Many2One?> set, Func<T, Many2One?> get )
		=> Map( name, OdooValues.ReadMany2One, set, get, static m => m?.id );
	public static OdooField<T> One2Many( string name, Action<T, One2Many?> set, Func<T, One2Many?> get )
		=> Map( name, OdooValues.ReadOne2Many, set, get, OdooValues.OutX2Many );
	public static OdooField<T> Many2Many( string name, Action<T, Many2Many?> set, Func<T, Many2Many?> get )
		=> Map( name, OdooValues.ReadMany2Many, set, get, OdooValues.OutX2Many );
	public static OdooField<T> Bytes( string name, Action<T, byte[]?> set, Func<T, byte[]?> get )
		=> Map( name, OdooValues.ReadBytes, set, get, OdooValues.OutBytes );
	public static OdooField<T> JsonObject( string name, Action<T, Dictionary<string, object?>?> set, Func<T, Dictionary<string, object?>?> get )
		=> Map( name, OdooValues.ReadJsonObject, set, get );
}

/// <summary>Zero-reflection field table driving <see cref="HpRecord{T}.TrySetField"/>, <see cref="HpRecord{T}.ToOdoo()"/>, and <see cref="HpRecord{T}.AllFields"/>.</summary>
public sealed class OdooFieldMap<T>
{
	private readonly OdooField<T>[] _fields;
	private readonly FrozenDictionary<string, Action<T, object?>> _setters;

	public OdooFieldMap( params OdooField<T>[] fields ) : this( null, fields ) { }

	public OdooFieldMap( string[]? allFields, params OdooField<T>[] fields )
	{
		_fields = fields;
		AllFields = allFields ?? [ .. fields.Select( static f => f.Name ) ];
		_setters = fields.ToFrozenDictionary( static f => f.Name, static f => f.Read, StringComparer.Ordinal );
	}

	public string[] AllFields { get; }

	public bool TrySet( T record, string field, object? value )
	{
		if( _setters.TryGetValue( field, out Action<T, object?>? setter ) )
		{
			setter( record, value );
			return true;
		}
		return false;
	}

	public Dictionary<string, object?> ToOdoo( T record, string[]? excludedFields = null )
	{
		Dictionary<string, object?> values = new( _fields.Length );
		for( int i = 0; i < _fields.Length; i++ )
		{
			OdooField<T> field = _fields[ i ];
			if( excludedFields is { Length: > 0 } && Array.IndexOf( excludedFields, field.Name ) >= 0 )
				continue;
			values[ field.Name ] = field.Write( record );
		}
		return values;
	}
}

/// <summary>Static schema contract implemented by every Odoo model (zero reflection).</summary>
public interface IOdooModel<TSelf> where TSelf : HpRecord<TSelf>, IOdooModel<TSelf>, new()
{
	static abstract string ModelName { get; }
	static abstract OdooFieldMap<TSelf> FieldMap { get; }
	static virtual string[] AllFields => TSelf.FieldMap.AllFields;
	static virtual string[]? UsualExcludedFields => null;
}

/// <summary>Common non-generic base for all Odoo model records.</summary>
[Bindable( true )]
public abstract class HpRecordBase
{
	public int? id { get; set; }
	public Many2One? commit_id { get; set; }
	public bool IsRecord { get; set; }
	public Dictionary<string, object?> HashedValues { get; set; } = [];
	public string? LastError { get; protected internal set; }
	internal int? CreateTimeoutMs { get; set; }

	public abstract string HpModel { get; }
	public abstract bool TrySetField( string field, object? value );
	public abstract Dictionary<string, object?> ToOdoo();
	protected virtual Dictionary<string, object?> ToOdoo( string[]? excludedFields ) => ToOdoo();
	public virtual void CompleteConstruction() { }

	public override string ToString() => $"{id}";
}

/// <summary>Strongly-typed base for every Odoo model: reads, creates, stages, and writes without reflection.</summary>
public abstract class HpRecord<T> : HpRecordBase where T : HpRecord<T>, IOdooModel<T>, new()
{
	public static string[]? UsualExcludedFields => T.UsualExcludedFields;
	public static string[] AllFields => T.FieldMap.AllFields;

	public override string HpModel => T.ModelName;

	public override bool TrySetField( string field, object? value )
		=> T.FieldMap.TrySet( (T)this, field, value );

	public override Dictionary<string, object?> ToOdoo()
		=> T.FieldMap.ToOdoo( (T)this );

	protected override Dictionary<string, object?> ToOdoo( string[]? excludedFields )
		=> T.FieldMap.ToOdoo( (T)this, excludedFields );

	public static string[] GetFields( string[]? excluded = null, string[]? included = null, string[]? insert = null )
	{
		if( excluded is null && included is null && insert is null )
			return T.AllFields;
		IEnumerable<string> fields = T.AllFields;
		if( excluded is not null )
			fields = fields.Where( f => Array.IndexOf( excluded, f ) < 0 );
		if( included is not null )
			fields = fields.Where( f => Array.IndexOf( included, f ) >= 0 );
		return insert is null ? [ .. fields ] : [ .. fields.Concat( insert ).Distinct() ];
	}

	public Dictionary<string, object?> ComputeValues(
		bool includeEmpty,
		string[]? excludedFields = null,
		string[]? includedFields = null,
		string[]? insertFields = null )
	{
		string[] fields = GetFields( excludedFields, includedFields, insertFields );
		Dictionary<string, object?> outbound = ToOdoo( excludedFields );
		Dictionary<string, object?> values = new( fields.Length + 2 );

		foreach( string field in fields )
		{
			if( !outbound.TryGetValue( field, out object? value ) )
			{
				if( insertFields is null || Array.IndexOf( insertFields, field ) < 0 )
					continue;
				value = HashedValues.GetValueOrDefault( field );
			}
			if( includeEmpty || value is not null )
				values[ field ] = value;
		}

		if( id is not null and not 0 )
			values[ nameof( id ) ] = id;
		if( commit_id?.id is int commitId and not 0 )
			values[ nameof( commit_id ) ] = commitId;
		return values;
	}

	public async Task<int> CreateCommitAsync( CancellationToken token = default )
	{
		Result<int> created = await OdooRpc.CreateCommitAsync( token: token ).ConfigureAwait( false );
		LastError = created.Error;
		return ( id = created.Unwrap() ) ?? 0;
	}

	public async Task<int> CreateAsync( bool withEmpty = false, string[]? excludedFields = null, CancellationToken token = default )
	{
		Result<int> created = await OdooRpc.CreateAsync(
			HpModel,
			ComputeValues( withEmpty, excludedFields ),
			CreateTimeoutMs ?? OdooRpc.LongTimeout,
			token ).ConfigureAwait( false );
		LastError = created.Error;
		id = created.ValueOr( 0 );
		IsRecord = id != 0;
		return id ?? 0;
	}

	public async Task<HpRecordStaged?> StageRecAsync( bool withEmpty = false, string[]? excludedFields = null, CancellationToken token = default )
	{
		HpRecordStaged? rec = PreStageRec( withEmpty, excludedFields );
		if( rec is not null )
		{
			await rec.CreateAsync( token: token ).ConfigureAwait( false );
			LastError = rec.LastError;
		}
		return rec;
	}

	public HpRecordStaged? PreStageRec( bool withEmpty = false, string[]? excludedFields = null )
	{
		if( commit_id?.id is null or 0 )
			return null;
		if( this is HpRecordStaged stagedSelf )
			return stagedSelf;

		Dictionary<string, object?> values = ComputeValues( withEmpty, excludedFields );
		if( HpModel == HpVersion.ModelName && HashedValues.ContainsKey( "__internal__existing" ) )
			values[ "__internal__existing" ] = true;

		return new HpRecordStaged
		{
			target_model = HpModel,
			commit_id = commit_id,
			committing_id = commit_id,
			payload = values,
			HashedValues = { [ nameof( HpEntry.windows_complete_name ) ] = HashedValues.GetValueOrDefault( nameof( HpEntry.windows_complete_name ) ) },
		};
	}

	public static Task<Result<IReadOnlyList<int>>> MultiCreateAsync(
		IEnumerable<HpRecord<T>> records,
		bool withEmpty = false,
		CancellationToken token = default )
		=> OdooRpc.CreateManyAsync( T.ModelName, records.Select( r => r.ComputeValues( withEmpty ) ), OdooRpc.BulkTimeout, token );

	public static Task<Result<IReadOnlyList<int>>> MultiStageAsync(
		IEnumerable<HpRecord<T>> records,
		bool withEmpty = false,
		CancellationToken token = default )
		=> OdooRpc.CreateManyAsync(
			HpRecordStaged.ModelName,
			records.Select( r => r.PreStageRec( withEmpty )?.ComputeValues( false ) ).OfType<Dictionary<string, object?>>(),
			OdooRpc.BulkTimeout,
			token );

	private static TResult[]? NullIfEmpty<TResult>( Result<TResult[]> result )
		=> result.Value is { Length: > 0 } records ? records : null;

	public static async ValueTask<T?> GetRecordByIdAsync(
		int recordId, string[]? excludedFields = null, string[]? includedFields = null,
		string[]? insertFields = null, CancellationToken token = default )
		=> recordId == 0
			? default
			: ( await GetRecordsByIdsAsync(
				[ recordId ], excludedFields: excludedFields, includedFields: includedFields,
				insertFields: insertFields, token: token ).ConfigureAwait( false ) )?.FirstOrDefault();

	public static async ValueTask<T[]?> GetRecordsByIdsAsync(
		IReadOnlyList<int>? recordIds, OdooDomain? searchFilters = null, string[]? excludedFields = null,
		string[]? includedFields = null, string[]? insertFields = null, int timeoutMs = 90000, CancellationToken token = default )
	{
		if( recordIds is { Count: 0 } )
			return null;
		FieldSelection fields = new( excludedFields, includedFields, insertFields );
		return NullIfEmpty( searchFilters is null
			? await Repository<T>.ReadAsync( recordIds ?? [], fields, timeoutMs, token ).ConfigureAwait( false )
			: await Repository<T>.SearchReadAsync(
				recordIds is not null ? searchFilters.And( nameof( id ), "in", recordIds ) : searchFilters,
				fields, timeoutMs: timeoutMs, token: token ).ConfigureAwait( false ) );
	}

	public static async ValueTask<TOther[]?> GetRelatedRecordByIdsAsync<TOther>(
		IReadOnlyList<int> recordIds, string relatedFieldName, string[]? excludedFields = null,
		string[]? includedFields = null, string[]? insertFields = null, CancellationToken token = default )
		where TOther : HpRecord<TOther>, IOdooModel<TOther>, new()
		=> recordIds.Count == 0
			? null
			: NullIfEmpty( await Repository<T>.RelatedAsync<TOther>(
				recordIds, relatedFieldName, new( excludedFields, includedFields, insertFields ), token: token ).ConfigureAwait( false ) );
}

public static class RecordIds
{
	public static int[] Ids( this IEnumerable<HpRecordBase> models )
		=> [ .. models.Select( m => m.id ).OfType<int>().Where( id => id != 0 ) ];
}

/// <summary>Selects which Odoo fields to request in a read call.</summary>
public readonly record struct FieldSelection( string[]? Excluded = null, string[]? Included = null, string[]? Insert = null )
{
	public static FieldSelection Only( params string[] fields ) => new( Included: fields );

	internal string[] For<T>() where T : HpRecord<T>, IOdooModel<T>, new()
		=> HpRecord<T>.GetFields( Excluded, Included, Insert );
}

/// <summary>Typed fetch and populate layer over OdooRpc for any IOdooModel.</summary>
public static class Repository<T> where T : HpRecord<T>, IOdooModel<T>, new()
{
	public static string Model => T.ModelName;

	public static ValueTask<Result<T[]>> ReadAsync(
		IReadOnlyList<int> ids,
		FieldSelection fields = default,
		int timeoutMs = OdooRpc.LongTimeout,
		CancellationToken token = default )
		=> ids.Count == 0
			? ValueTask.FromResult( Result<T[]>.Success( [] ) )
			: new ValueTask<Result<T[]>>( OdooRpc.ExecuteAndParseAsync(
				Model, "read", [ ids, fields.For<T>() ], ParseRecords, timeoutMs, token ) );

	public static Task<Result<T[]>> SearchReadAsync(
		OdooDomain? domain = null,
		FieldSelection fields = default,
		int? limit = null,
		int timeoutMs = OdooRpc.LongTimeout,
		CancellationToken token = default )
		=> OdooRpc.ExecuteAndParseAsync(
			Model,
			"search_read",
			limit is null
				? [ domain ?? OdooDomain.All, fields.For<T>() ]
				: [ domain ?? OdooDomain.All, fields.For<T>(), 0, limit ],
			ParseRecords,
			timeoutMs,
			token );

	public static Task<Result<TOther[]>> RelatedAsync<TOther>(
		IReadOnlyList<int> ids,
		string relatedField,
		FieldSelection fields = default,
		int timeoutMs = 120_000,
		CancellationToken token = default )
		where TOther : HpRecord<TOther>, IOdooModel<TOther>, new()
		=> OdooRpc.ExecuteAndParseAsync(
			Model, "related_browse", [ ids, relatedField, fields.For<TOther>() ],
			Repository<TOther>.ParseRecords, timeoutMs, token );

	internal static Task<T[]> SearchReadChunksOrThrowAsync<TItem>(
		IReadOnlyList<TItem> items, int chunkSize, Func<IReadOnlyList<TItem>, OdooDomain> buildDomain,
		FieldSelection fields, string errorPrefix, int timeoutMs = OdooRpc.LongTimeout,
		OperationPauseController? pause = null, int? parallelism = null,
		Action<int, string>? onChunkError = null, CancellationToken token = default )
		=> OdooRpc.FetchFlatChunksAsync( items, chunkSize, pause, async ( chunk, ct ) =>
		{
			Result<T[]> batch = await SearchReadAsync( buildDomain( chunk ), fields, timeoutMs: timeoutMs, token: ct )
				.ConfigureAwait( false );
			if( batch.Ok && batch.Value is not null )
				return batch.Value;
			string reason = batch.Error ?? "no data returned";
			onChunkError?.Invoke( chunk.Count, reason );
			throw new OdooException( $"{errorPrefix}: {reason}" );
		}, token, parallelism );

	internal static Result<T[]> ParseRecords( JsonElement raw )
		=> Result<T[]>.Success( PopulateFromJson( raw ) );

	internal static T[] PopulateFromJson( JsonElement json )
		=> json.ValueKind != JsonValueKind.Array || json.GetArrayLength() == 0
			? []
			: [ .. json.EnumerateArray()
				.Where( static item => item.ValueKind == JsonValueKind.Object )
				.Select( static item => FinalizeRecord( item, AssignFromJson ) ) ];

	private static T FinalizeRecord<TSource>( TSource source, Action<T, TSource> assign )
	{
		T record = new();
		assign( record, source );
		record.IsRecord = true;
		record.CompleteConstruction();
		return record;
	}

	private static void AssignFromJson( T record, JsonElement row )
	{
		foreach( JsonProperty prop in row.EnumerateObject() )
		{
			string field = prop.Name;
			JsonElement elem = prop.Value;
			if( field == nameof( HpRecordBase.id ) )
			{
				if( elem.ValueKind == JsonValueKind.Number && elem.TryGetInt32( out int id ) )
					record.id = id;
				continue;
			}
			object? value = field is nameof( HpVersion.file_contents ) or nameof( HpVersion.preview_image )
				&& elem.ValueKind == JsonValueKind.String
				&& elem.TryGetBytesFromBase64( out byte[]? decoded )
					? ( decoded.Length > 0 ? decoded : null )
					: OdooValues.FromJson( elem );
			if( !record.TrySetField( field, value ) )
				record.HashedValues[ field ] = value;
		}
	}

	public static T[] Populate( IEnumerable<IReadOnlyDictionary<string, object?>> rows )
		=> [ .. rows.Select( static row => FinalizeRecord( row, Assign ) ) ];

	public static void Assign( T record, IReadOnlyDictionary<string, object?> row )
	{
		if( OdooValues.AsInt( row.GetValueOrDefault( nameof( HpRecordBase.id ) ) ) is int id )
			record.id = id;
		foreach( var (field, value) in row )
		{
			if( field != nameof( HpRecordBase.id ) && !record.TrySetField( field, value ) )
				record.HashedValues[ field ] = value;
		}
	}
}

/// <summary>DTOs returned by hp.directory custom RPC methods.</summary>
[Bindable( true )]
public sealed record RemoteEntryDto(
	string Name, int Id, string? Type, int? CheckoutUserId, string? Category, string? FullName,
	long Size, int? LatestVersionId, int? LatestReleaseId, string? LatestChecksum, DateTime? LatestDate, bool Deleted )
{
	internal static RemoteEntryDto FromRow( string name, IReadOnlyDictionary<string, object?> row ) => new(
		Name: name,
		Id: row.Int( "id" ) ?? 0,
		Type: row.Text( "type" ),
		CheckoutUserId: row.Int( "checkout" ) is int user and not 0 ? user : null,
		Category: row.Text( "category" ),
		FullName: row.Text( "fullname" ),
		Size: row.Long( "size" ),
		LatestVersionId: row.Int( "latest" ),
		LatestReleaseId: row.Int( "release" ),
		LatestChecksum: row.Text( "latest_checksum" ),
		LatestDate: DateTime.TryParse( row.Text( "latest_date" ), CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime date ) ? date : null,
		Deleted: row.Bool( "deleted" ) );

	internal static IReadOnlyList<RemoteEntryDto> ListFrom( IReadOnlyDictionary<string, object?>? map )
		=> map is not { Count: > 0 }
			? []
			: [ .. map.Where( static kv => kv.Value is IReadOnlyDictionary<string, object?> )
				.Select( static kv => FromRow( kv.Key, (IReadOnlyDictionary<string, object?>)kv.Value! ) ) ];
}

[Bindable( true )]
public sealed record SubdirectoryDto(
	int Id,
	string Name,
	IReadOnlyList<SubdirectoryDto> Directories,
	IReadOnlyList<RemoteEntryDto> Entries )
{
	internal static SubdirectoryDto FromRow( IReadOnlyDictionary<string, object?> row )
		=> new(
			Id: row.Int( "id" ) ?? 0,
			Name: row.Text( "name" ) ?? "",
			Directories: row.Object( "directories" ) is { Count: > 0 } dirsObj
				? [ .. dirsObj.Values.OfType<IReadOnlyDictionary<string, object?>>().Select( FromRow ) ]
				: [],
			Entries: RemoteEntryDto.ListFrom( row.Object( "entries" ) ) );
}

public readonly record struct LastAvailableDirectory( int Index, int DirectoryId );