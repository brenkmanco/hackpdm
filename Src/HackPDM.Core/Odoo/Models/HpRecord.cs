using System.Collections;
using System.Collections.Frozen;
using System.ComponentModel;
using System.Globalization;
using System.Text.Json;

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
public abstract class MultiRecord : IList<HpModel?>
{
	private readonly List<HpModel?> _items = [];

	protected MultiRecord() { }
	protected MultiRecord( IEnumerable<int> ids )
	{
		if( ids is ICollection<int> col )
			_items.EnsureCapacity( col.Count );
		foreach( int id in ids )
			_items.Add( new HpModel { id = id } );
	}

	public int[] IdValues
	{
		get
		{
			if( _items.Count == 0 )
				return [];
			List<int> ids = new( _items.Count );
			for( int i = 0; i < _items.Count; i++ )
			{
				if( _items[ i ]?.id is int id )
					ids.Add( id );
			}
			return [ .. ids ];
		}
	}
	public static implicit operator int[]( MultiRecord? multi ) => multi?.IdValues ?? [];

	public HpModel? this[ int index ] { get => _items[ index ]; set => _items[ index ] = value; }
	public int Count => _items.Count;
	public bool IsReadOnly => false;
	public void Add( HpModel? item ) => _items.Add( item );
	public void Clear() => _items.Clear();
	public bool Contains( HpModel? item ) => _items.Contains( item );
	public void CopyTo( HpModel?[] array, int arrayIndex ) => _items.CopyTo( array, arrayIndex );
	public IEnumerator<HpModel?> GetEnumerator() => _items.GetEnumerator();
	public int IndexOf( HpModel? item ) => _items.IndexOf( item );
	public void Insert( int index, HpModel? item ) => _items.Insert( index, item );
	public bool Remove( HpModel? item ) => _items.Remove( item );
	public void RemoveAt( int index ) => _items.RemoveAt( index );
	IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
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

	public static OdooField<T> String( string name, Action<T, string?> set, Func<T, string?> get )
		=> new( name, ( r, v ) => set( r, OdooValues.ReadString( v ) ), r => get( r ) );

	public static OdooField<T> Bool( string name, Action<T, bool?> set, Func<T, bool?> get )
		=> new( name, ( r, v ) => set( r, OdooValues.ReadBool( v ) ), r => OdooValues.OutBool( get( r ) ) );

	public static OdooField<T> Int( string name, Action<T, int?> set, Func<T, int?> get )
		=> new( name, ( r, v ) => set( r, OdooValues.ReadInt( v ) ), r => get( r ) );

	public static OdooField<T> Float( string name, Action<T, float?> set, Func<T, float?> get )
		=> new( name, ( r, v ) => set( r, OdooValues.ReadFloat( v ) ), r => OdooValues.OutFloat( get( r ) ) );

	public static OdooField<T> DateTime( string name, Action<T, DateTime?> set, Func<T, DateTime?> get )
		=> new( name, ( r, v ) => set( r, OdooValues.ReadDateTime( v ) ), r => OdooValues.OutDateTime( get( r ) ) );

	public static OdooField<T> Many2One( string name, Action<T, Many2One?> set, Func<T, Many2One?> get )
		=> new( name, ( r, v ) => set( r, OdooValues.ReadMany2One( v ) ), r => get( r )?.id );

	public static OdooField<T> One2Many( string name, Action<T, One2Many?> set, Func<T, One2Many?> get )
		=> new( name, ( r, v ) => set( r, OdooValues.ReadOne2Many( v ) ), r => OdooValues.OutX2Many( get( r ) ) );

	public static OdooField<T> Many2Many( string name, Action<T, Many2Many?> set, Func<T, Many2Many?> get )
		=> new( name, ( r, v ) => set( r, OdooValues.ReadMany2Many( v ) ), r => OdooValues.OutX2Many( get( r ) ) );

	public static OdooField<T> Bytes( string name, Action<T, byte[]?> set, Func<T, byte[]?> get )
		=> new( name, ( r, v ) => set( r, OdooValues.ReadBytes( v ) ), r => OdooValues.OutBytes( get( r ) ) );

	public static OdooField<T> JsonObject( string name, Action<T, Dictionary<string, object?>?> set, Func<T, Dictionary<string, object?>?> get )
		=> new( name, ( r, v ) => set( r, OdooValues.ReadJsonObject( v ) ), r => get( r ) );
}

/// <summary>Zero-reflection field table driving <see cref="HpRecord{T}.TrySetField"/>, <see cref="HpRecord{T}.ToOdoo()"/>, and <see cref="HpRecord{T}.AllFields"/>.</summary>
public sealed class OdooFieldMap<T>
{
	private readonly OdooField<T>[] _fields;
	private readonly FrozenDictionary<string, Action<T, object?>> _setters;

	public OdooFieldMap( params OdooField<T>[] fields )
		: this( null, fields )
	{
	}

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
	public static string[]? UsualExcludedFields { get; set; }
	public static string[] AllFields => T.FieldMap.AllFields;

	public override string HpModel => T.ModelName;

	public override bool TrySetField( string field, object? value )
		=> T.FieldMap.TrySet( (T)this, field, value );

	public override Dictionary<string, object?> ToOdoo()
		=> T.FieldMap.ToOdoo( (T)this );

	protected override Dictionary<string, object?> ToOdoo( string[]? excludedFields )
		=> T.FieldMap.ToOdoo( (T)this, excludedFields );

	public static string[] GetFields(
		string[]? excluded = null,
		string[]? included = null,
		string[]? insert = null )
	{
		if( excluded is null && included is null && insert is null )
			return T.AllFields;

		HashSet<string>? excludedSet = excluded is { Length: > 4 } ? new HashSet<string>( excluded ) : null;
		HashSet<string>? includedSet = included is { Length: > 4 } ? new HashSet<string>( included ) : null;

		List<string> result = new( T.AllFields.Length + ( insert?.Length ?? 0 ) );
		foreach( string field in T.AllFields )
		{
			if( excluded is not null && ( excludedSet is not null ? excludedSet.Contains( field ) : Array.IndexOf( excluded, field ) >= 0 ) )
				continue;
			if( included is not null && ( includedSet is not null ? !includedSet.Contains( field ) : Array.IndexOf( included, field ) < 0 ) )
				continue;
			result.Add( field );
		}

		if( insert is not null )
		{
			foreach( string extra in insert )
			{
				if( !result.Contains( extra ) )
					result.Add( extra );
			}
		}
		return [ .. result ];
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
			if( outbound.TryGetValue( field, out object? value ) )
			{
				if( includeEmpty || value is not null )
					values[ field ] = value;
			}
			else if( insertFields is not null && Array.IndexOf( insertFields, field ) >= 0 )
			{
				object? inserted = HashedValues.GetValueOrDefault( field );
				if( includeEmpty || inserted is not null )
					values[ field ] = inserted;
			}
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

	public static ValueTask<T?> GetRecordByIdAsync(
		int recordId,
		string[]? excludedFields = null,
		string[]? includedFields = null,
		string[]? insertFields = null,
		CancellationToken token = default )
		=> recordId == 0
			? ValueTask.FromResult<T?>( default )
			: GetSingleByIdAsync( recordId, excludedFields, includedFields, insertFields, token );

	private static async ValueTask<T?> GetSingleByIdAsync(
		int recordId,
		string[]? excludedFields,
		string[]? includedFields,
		string[]? insertFields,
		CancellationToken token )
		=> ( await GetRecordsByIdsAsync( [ recordId ], excludedFields: excludedFields, includedFields: includedFields, insertFields: insertFields, token: token ).ConfigureAwait( false ) )?.FirstOrDefault();

	public static ValueTask<T[]?> GetRecordsByIdsAsync(
		IReadOnlyList<int>? recordIds,
		OdooDomain? searchFilters = null,
		string[]? excludedFields = null,
		string[]? includedFields = null,
		string[]? insertFields = null,
		int timeoutMs = 90000,
		CancellationToken token = default )
	{
		if( recordIds is { Count: 0 } )
			return ValueTask.FromResult<T[]?>( null );
		return GetRecordsByIdsSlowAsync( recordIds, searchFilters, excludedFields, includedFields, insertFields, timeoutMs, token );
	}

	private static async ValueTask<T[]?> GetRecordsByIdsSlowAsync(
		IReadOnlyList<int>? recordIds,
		OdooDomain? searchFilters,
		string[]? excludedFields,
		string[]? includedFields,
		string[]? insertFields,
		int timeoutMs,
		CancellationToken token )
	{
		FieldSelection fields = new( excludedFields, includedFields, insertFields );
		return NullIfEmpty( searchFilters is null
			? await Repository<T>.ReadAsync( recordIds ?? [], fields, timeoutMs, token ).ConfigureAwait( false )
			: await Repository<T>.SearchReadAsync(
				recordIds is not null ? searchFilters.And( nameof( id ), "in", recordIds ) : searchFilters,
				fields,
				timeoutMs: timeoutMs,
				token: token ).ConfigureAwait( false ) );
	}

	public static ValueTask<TOther[]?> GetRelatedRecordByIdsAsync<TOther>(
		IReadOnlyList<int> recordIds,
		string relatedFieldName,
		string[]? excludedFields = null,
		string[]? includedFields = null,
		string[]? insertFields = null,
		CancellationToken token = default )
		where TOther : HpRecord<TOther>, IOdooModel<TOther>, new()
	{
		if( recordIds.Count == 0 )
			return ValueTask.FromResult<TOther[]?>( null );
		return GetRelatedRecordByIdsSlowAsync<TOther>( recordIds, relatedFieldName, excludedFields, includedFields, insertFields, token );
	}

	private static async ValueTask<TOther[]?> GetRelatedRecordByIdsSlowAsync<TOther>(
		IReadOnlyList<int> recordIds,
		string relatedFieldName,
		string[]? excludedFields,
		string[]? includedFields,
		string[]? insertFields,
		CancellationToken token )
		where TOther : HpRecord<TOther>, IOdooModel<TOther>, new()
	{
		Result<TOther[]> related = await Repository<T>.RelatedAsync<TOther>(
			recordIds,
			relatedFieldName,
			new( excludedFields, includedFields, insertFields ),
			token: token ).ConfigureAwait( false );
		return NullIfEmpty( related );
	}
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
			: new ValueTask<Result<T[]>>( FetchAsync( OdooRpc.ExecuteAsync<JsonElement>( Model, "read", [ ids, fields.For<T>() ], timeoutMs, token ) ) );

	public static Task<Result<T[]>> SearchReadAsync(
		OdooDomain? domain = null,
		FieldSelection fields = default,
		int? limit = null,
		int timeoutMs = OdooRpc.LongTimeout,
		CancellationToken token = default )
		=> FetchAsync(
			OdooRpc.ExecuteAsync<JsonElement>(
				Model,
				"search_read",
				limit is null
					? [ domain ?? OdooDomain.All, fields.For<T>() ]
					: [ domain ?? OdooDomain.All, fields.For<T>(), 0, limit ],
				timeoutMs,
				token ) );

	public static Task<Result<TOther[]>> RelatedAsync<TOther>(
		IReadOnlyList<int> ids,
		string relatedField,
		FieldSelection fields = default,
		int timeoutMs = 120_000,
		CancellationToken token = default )
		where TOther : HpRecord<TOther>, IOdooModel<TOther>, new()
		=> Repository<TOther>.FetchAsync(
			OdooRpc.ExecuteAsync<JsonElement>( Model, "related_browse", [ ids, relatedField, fields.For<TOther>() ], timeoutMs, token ) );

	internal static async Task<Result<T[]>> FetchAsync( Task<Result<JsonElement>> fetch )
	{
		Result<JsonElement> raw = await fetch.ConfigureAwait( false );
		return raw.Ok
			? Result<T[]>.Success( PopulateFromJson( raw.Value ) )
			: Result<T[]>.Fail( raw.Error );
	}

	internal static T[] PopulateFromJson( JsonElement json )
	{
		if( json.ValueKind != JsonValueKind.Array )
			return [];
		int count = json.GetArrayLength();
		if( count == 0 )
			return [];

		List<T> records = new( count );
		foreach( JsonElement item in json.EnumerateArray() )
		{
			if( item.ValueKind != JsonValueKind.Object )
				continue;
			T record = new();
			AssignFromJson( record, item );
			record.IsRecord = true;
			record.CompleteConstruction();
			records.Add( record );
		}
		return [ .. records ];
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

	private static T PopulateOne( IReadOnlyDictionary<string, object?> row )
	{
		T record = new();
		Assign( record, row );
		record.IsRecord = true;
		record.CompleteConstruction();
		return record;
	}

	public static T[] Populate( IEnumerable<IReadOnlyDictionary<string, object?>> rows )
	{
		if( rows is IReadOnlyCollection<IReadOnlyDictionary<string, object?>> col )
		{
			if( col.Count == 0 )
				return [];
			T[] array = new T[ col.Count ];
			int i = 0;
			foreach( IReadOnlyDictionary<string, object?> row in col )
				array[ i++ ] = PopulateOne( row );
			return array;
		}

		List<T> list = [];
		foreach( IReadOnlyDictionary<string, object?> row in rows )
			list.Add( PopulateOne( row ) );
		return [ .. list ];
	}

	public static void Assign( T record, IReadOnlyDictionary<string, object?> row )
	{
		if( OdooValues.AsInt( row.GetValueOrDefault( nameof( HpRecordBase.id ) ) ) is int id )
			record.id = id;
		foreach( var (field, value) in row )
		{
			if( field == nameof( HpRecordBase.id ) )
				continue;
			if( !record.TrySetField( field, value ) )
				record.HashedValues[ field ] = value;
		}
	}
}

/// <summary>DTOs returned by hp.directory custom RPC methods.</summary>
[Bindable( true )]
public sealed record RemoteEntryDto(
	string Name,
	int Id,
	string? Type,
	int? CheckoutUserId,
	string? Category,
	string? FullName,
	long Size,
	int? LatestVersionId,
	int? LatestReleaseId,
	string? LatestChecksum,
	DateTime? LatestDate,
	bool Deleted )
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
	{
		if( map is null || map.Count == 0 )
			return [];
		List<RemoteEntryDto> list = new( map.Count );
		foreach( var (key, value) in map )
		{
			if( value is IReadOnlyDictionary<string, object?> row )
				list.Add( FromRow( key, row ) );
		}
		return list;
	}
}

[Bindable( true )]
public sealed record SubdirectoryDto(
	int Id,
	string Name,
	IReadOnlyList<SubdirectoryDto> Directories,
	IReadOnlyList<RemoteEntryDto> Entries )
{
	internal static SubdirectoryDto FromRow( IReadOnlyDictionary<string, object?> row )
	{
		IReadOnlyDictionary<string, object?>? dirsObj = row.Object( "directories" );
		IReadOnlyList<SubdirectoryDto> dirs;
		if( dirsObj is null || dirsObj.Count == 0 )
		{
			dirs = [];
		}
		else
		{
			List<SubdirectoryDto> list = new( dirsObj.Count );
			foreach( object? value in dirsObj.Values )
			{
				if( value is IReadOnlyDictionary<string, object?> subRow )
					list.Add( FromRow( subRow ) );
			}
			dirs = list;
		}
		return new(
			Id: row.Int( "id" ) ?? 0,
			Name: row.Text( "name" ) ?? "",
			Directories: dirs,
			Entries: RemoteEntryDto.ListFrom( row.Object( "entries" ) ) );
	}
}

public readonly record struct LastAvailableDirectory( int Index, int DirectoryId );
