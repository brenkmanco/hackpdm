using System.Globalization;

using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Odoo.Models;
using HackPDM.Core.Pdm;

namespace HackPDM.Core.Services;

public sealed record EntrySearchQuery(
	string FileName,
	string NameComparer,
	bool CheckedOutToMe,
	bool DeletedRemotely,
	bool LocalOnly,
	int MaxResults,
	IReadOnlyList<SearchPropertiesRow> Properties );

/// <summary>Searches Odoo entries and the local workspace folder.</summary>
public interface IEntrySearchService
{
	Task<List<SearchRow>> SearchAsync( EntrySearchQuery query, CancellationToken token = default );
	IEnumerable<SearchPropertiesRow> GetSearchableProperties();
	IReadOnlyList<string> TreeSegmentsBelowRoot( SearchRow row );
}

public sealed class EntrySearchService : IEntrySearchService
{
	private static readonly string[] ResultFields = [ nameof( HpEntry.id ), nameof( HpEntry.name ), "directory_complete_name" ];
	private static readonly EnumerationOptions LocalSearchOptions = new()
	{
		RecurseSubdirectories = true,
		IgnoreInaccessible = true,
		ReturnSpecialDirectories = false,
	};

	public async Task<List<SearchRow>> SearchAsync( EntrySearchQuery query, CancellationToken token = default )
	{
		int maxResults = query.MaxResults > 0 ? query.MaxResults : int.MaxValue;
		List<SearchRow> rows = query.LocalOnly || query.DeletedRemotely
			? await SearchLocalAgainstServerAsync( query, maxResults, token ).ConfigureAwait( false )
			: await SearchServerAsync( query, maxResults, token ).ConfigureAwait( false );
		rows.Sort( static ( a, b ) => string.CompareOrdinal( a.Name, b.Name ) );
		return rows;
	}

	private static async Task<List<SearchRow>> SearchServerAsync( EntrySearchQuery query, int maxResults, CancellationToken token )
	{
		var (domain, impossible) = await BuildDomainWithStatusAsync( query, token ).ConfigureAwait( false );
		if( impossible )
			return [];
		int? rpcLimit = query.MaxResults > 0 ? query.MaxResults : null;
		Result<IReadOnlyList<OdooRow>> found = await OdooRpc.SearchReadAsync(
			HpEntry.ModelName, domain, ResultFields, limit: rpcLimit, timeoutMs: OdooRpc.LongTimeout, token: token ).ConfigureAwait( false );
		if( !found.Ok )
			HackLogger.Error( "EntrySearch", $"Entry search failed: {found.Error}" );
		IReadOnlyList<OdooRow> results = found.ValueOr( [] );
		int count = Math.Min( results.Count, maxResults );
		List<SearchRow> rows = new( count );
		for( int i = 0; i < count; i++ )
			rows.Add( ToRow( results[ i ] ) );
		return rows;
	}

	/// <summary>Names per server lookup when matching local files against the vault.</summary>
	internal const int LocalNameChunk = 100;

	/// <summary>
	/// "Local only" and "Deleted remotely" (audit S4-01): scan the working folder first, then ask the server
	/// about exactly those file names, case-insensitively. The server lookup then covers every local match
	/// whatever name comparer is selected, and an empty name no longer reads every entry in the vault. A
	/// failed server read is reported, since it would otherwise mark every local file as local-only.
	/// </summary>
	private static async Task<List<SearchRow>> SearchLocalAgainstServerAsync( EntrySearchQuery query, int maxResults, CancellationToken token )
	{
		List<(FileInfo File, string ServerDirectory)> local = await Task.Run( () => ScanLocalFiles( query.FileName, token ), token ).ConfigureAwait( false );
		if( local.Count == 0 )
			return [];

		var (baseDomain, impossible) = await BuildDomainWithStatusAsync( query with { FileName = string.Empty }, token ).ConfigureAwait( false );
		Dictionary<string, HashSet<string>> remotePathsByName = new( StringComparer.OrdinalIgnoreCase );
		if( !impossible )
		{
			string[] names = [ .. local.Select( l => l.File.Name ).Distinct( StringComparer.OrdinalIgnoreCase ) ];
			for( int start = 0; start < names.Length; start += LocalNameChunk )
			{
				OdooDomain nameFilter = OdooDomain.All;
				foreach( string name in names.Skip( start ).Take( LocalNameChunk ) )
				{
					OdooDomain term = OdooDomain.Where( nameof( HpEntry.name ), Operators.ILikeEqual, CommitOperations.EscapeLikeLiteral( name ) );
					nameFilter = nameFilter.IsEmpty ? term : nameFilter | term;
				}
				Result<IReadOnlyList<OdooRow>> found = await OdooRpc.SearchReadAsync(
					HpEntry.ModelName, baseDomain & nameFilter, ResultFields, timeoutMs: OdooRpc.LongTimeout, token: token ).ConfigureAwait( false );
				if( !found.Ok )
					throw new InvalidOperationException( $"the server lookup failed: {found.Error}" );
				foreach( OdooRow entry in found.ValueOr( [] ) )
				{
					if( entry.Text( nameof( HpEntry.name ) ) is not string name || entry.Text( "directory_complete_name" ) is not string path )
						continue;
					if( !remotePathsByName.TryGetValue( name, out HashSet<string>? paths ) )
						remotePathsByName[ name ] = paths = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
					paths.Add( path );
				}
			}
		}

		bool wantRemote = !query.LocalOnly;
		List<SearchRow> rows = [];
		foreach( (FileInfo file, string serverDirectory) in local )
		{
			if( rows.Count >= maxResults )
				break;
			bool isRemote = remotePathsByName.TryGetValue( file.Name, out HashSet<string>? paths ) && paths.Contains( serverDirectory );
			if( isRemote == wantRemote )
				rows.Add( new SearchRow { Id = null, Name = file.Name, Directory = file.DirectoryName } );
		}
		return rows;
	}

	public IEnumerable<SearchPropertiesRow> GetSearchableProperties()
		=> OdooDefaults.Instance.IdToProp.Select( pair => new SearchPropertiesRow
		{
			Name = pair.Value.name,
			ID = pair.Key,
			IsTextOrDate = pair.Value.prop_type is "text" or "date",
		} );

	public IReadOnlyList<string> TreeSegmentsBelowRoot( SearchRow row )
	{
		if( string.IsNullOrEmpty( row.Directory ) )
			return [];
		if( row.Id is not null )
			return [ .. row.Directory.Split( " / " ).Skip( 1 ) ];
		return PwaPaths.LocalSegments( row.Directory ) ?? [];
	}

	internal static ValueTask<(OdooDomain Domain, bool Impossible)> BuildDomainWithStatusAsync( EntrySearchQuery query, CancellationToken token = default )
	{
		OdooDomain domain = OdooDomain.All;
		if( query.FileName.Length > 0 )
			domain = domain.And( nameof( HpEntry.name ), query.NameComparer, query.FileName );

		if( query.LocalOnly )
			return ValueTask.FromResult( ( domain, false ) );

		if( query.CheckedOutToMe )
			domain = domain.And( nameof( HpEntry.checkout_user ), OdooDefaults.Instance.OdooId );
		if( query.DeletedRemotely )
			domain = domain.And( nameof( HpEntry.deleted ), true );
		if( query.Properties.Count == 0 )
			return ValueTask.FromResult( ( domain, false ) );
		return BuildDomainWithPropertiesAsync( domain, query.Properties, token );
	}

	private static async ValueTask<(OdooDomain Domain, bool Impossible)> BuildDomainWithPropertiesAsync(
		OdooDomain domain,
		IReadOnlyList<SearchPropertiesRow> properties,
		CancellationToken token )
	{
		int[] matchedIds = [ .. await EntriesMatchingAllPropertiesAsync( properties, token ).ConfigureAwait( false ) ];
		domain = domain.And( nameof( HpEntry.id ), "in", matchedIds );
		return ( domain, matchedIds.Length == 0 );
	}

	private static (string Field, object? Value) PropertyFilterTerm( SearchPropertiesRow property )
	{
		string? propType = OdooDefaults.Instance.IdToProp.GetValueOrDefault( property.ID )?.prop_type;
		return propType switch
		{
			"number" when double.TryParse( property.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double num )
				=> ( nameof( HpVersionProperty.number_value ), num ),
			"yesno" when bool.TryParse( property.Value, out bool flag )
				=> ( nameof( HpVersionProperty.yesno_value ), flag ),
			"date" => ( nameof( HpVersionProperty.date_value ), property.Value ),
			_ => ( nameof( HpVersionProperty.text_value ), property.Value ),
		};
	}

	private static async Task<HashSet<int>> EntriesMatchingAllPropertiesAsync( IReadOnlyList<SearchPropertiesRow> properties, CancellationToken token )
	{
		Task<Result<IReadOnlyList<OdooRow>>>[] queries = new Task<Result<IReadOnlyList<OdooRow>>>[ properties.Count ];
		for( int i = 0; i < properties.Count; i++ )
		{
			SearchPropertiesRow property = properties[ i ];
			var (field, value) = PropertyFilterTerm( property );
			OdooDomain filter = OdooDomain.Where( nameof( HpVersionProperty.prop_id ), property.ID ).And( field, property.Comparer, value );
			queries[ i ] = OdooRpc.SearchReadAsync(
				HpVersionProperty.ModelName, filter, [ nameof( HpVersionProperty.entry_id ) ], timeoutMs: OdooRpc.LongTimeout, token: token );
		}

		Result<IReadOnlyList<OdooRow>>[] allMatches = await Task.WhenAll( queries ).ConfigureAwait( false );
		HashSet<int>? candidates = null;
		for( int q = 0; q < allMatches.Length; q++ )
		{
			IReadOnlyList<OdooRow> rows = allMatches[ q ].ValueOr( [] );
			if( candidates is null )
			{
				candidates = new HashSet<int>( rows.Count );
				for( int i = 0; i < rows.Count; i++ )
				{
					if( rows[ i ].RefId( nameof( HpVersionProperty.entry_id ) ) is int id and not 0 )
						candidates.Add( id );
				}
			}
			else
			{
				HashSet<int> next = new( rows.Count );
				for( int i = 0; i < rows.Count; i++ )
				{
					if( rows[ i ].RefId( nameof( HpVersionProperty.entry_id ) ) is int id and not 0 && candidates.Contains( id ) )
						next.Add( id );
				}
				candidates = next;
			}
			if( candidates.Count == 0 )
				break;
		}
		return candidates ?? [];
	}

	private static SearchRow ToRow( OdooRow entry ) => new()
	{
		Id = entry.Int( nameof( HpEntry.id ) ),
		Name = entry.Text( nameof( HpEntry.name ) ),
		Directory = entry.Text( "directory_complete_name" ),
	};

	private static List<(FileInfo File, string ServerDirectory)> ScanLocalFiles( string fileName, CancellationToken token )
	{
		token.ThrowIfCancellationRequested();
		string pwaPath = HackDefaults.Instance.PwaPathAbsolute;
		if( string.IsNullOrWhiteSpace( pwaPath ) )
			return [];
		DirectoryInfo pwa = new( pwaPath );
		if( !pwa.Exists )
			return [];

		List<(FileInfo, string)> files = [];
		foreach( FileInfo file in pwa.EnumerateFiles( $"*{fileName}*", LocalSearchOptions ) )
		{
			token.ThrowIfCancellationRequested();
			files.Add( ( file, PwaPaths.ToServerDirectory( file.DirectoryName ) ?? "" ) );
		}
		return files;
	}
}
