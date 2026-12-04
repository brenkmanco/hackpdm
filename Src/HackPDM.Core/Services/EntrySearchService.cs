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
	Task<Result<List<SearchRow>>> SearchWithStatusAsync( EntrySearchQuery query, CancellationToken token = default )
		=> SearchViaLegacyAsync( query, token );
	IEnumerable<SearchPropertiesRow> GetSearchableProperties();
	IReadOnlyList<string> TreeSegmentsBelowRoot( SearchRow row );

	private async Task<Result<List<SearchRow>>> SearchViaLegacyAsync( EntrySearchQuery query, CancellationToken token )
	{
		try
		{
			return Result<List<SearchRow>>.Success( await SearchAsync( query, token ).ConfigureAwait( false ) );
		}
		catch( Exception ex ) when( ex is not OperationCanceledException )
		{
			return Result<List<SearchRow>>.Fail( ex.Message );
		}
	}
}

public sealed class EntrySearchService : IEntrySearchService
{
	private static readonly string[] ResultFields = [ nameof( HpEntry.id ), nameof( HpEntry.name ), "directory_complete_name" ];
	private static readonly string[] PropertyResultFields = [ nameof( HpVersionProperty.version_id ), nameof( HpVersionProperty.entry_id ) ];
	private static readonly EnumerationOptions LocalSearchOptions = new()
	{
		RecurseSubdirectories = true,
		IgnoreInaccessible = true,
		ReturnSpecialDirectories = false,
		MatchCasing = MatchCasing.CaseInsensitive,
		MatchType = MatchType.Simple,
		AttributesToSkip = FileAttributes.ReparsePoint,
	};

	public async Task<List<SearchRow>> SearchAsync( EntrySearchQuery query, CancellationToken token = default )
	{
		Result<List<SearchRow>> result = await SearchWithStatusAsync( query, token ).ConfigureAwait( false );
		if( !result.Ok )
			throw new InvalidOperationException( result.Error ?? "Entry search failed." );
		return result.Value ?? [];
	}

	public async Task<Result<List<SearchRow>>> SearchWithStatusAsync( EntrySearchQuery query, CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		int maxResults = query.MaxResults > 0 ? query.MaxResults : int.MaxValue;
		Result<List<SearchRow>> result = query.LocalOnly
			? await SearchLocalAgainstServerAsync( query, maxResults, token ).ConfigureAwait( false )
			: await SearchServerAsync( query, maxResults, token ).ConfigureAwait( false );
		if( result.Ok && result.Value is { } rows )
			rows.Sort( static ( a, b ) => string.CompareOrdinal( a.Name, b.Name ) );
		return result;
	}

	private static async Task<Result<List<SearchRow>>> SearchServerAsync( EntrySearchQuery query, int maxResults, CancellationToken token )
	{
		var (domain, impossible, error) = await BuildDomainWithStatusCoreAsync( query, token ).ConfigureAwait( false );
		if( error is not null )
			return Result<List<SearchRow>>.Fail( error );
		if( impossible )
			return Result<List<SearchRow>>.Success( [] );

		int? rpcLimit = query.MaxResults > 0 ? query.MaxResults : null;
		Result<IReadOnlyList<OdooRow>> found = await OdooRpc.SearchReadAsync(
			HpEntry.ModelName, domain, ResultFields, limit: rpcLimit, timeoutMs: OdooRpc.LongTimeout, token: token ).ConfigureAwait( false );
		if( !found.Ok )
		{
			HackLogger.Error( "EntrySearch", $"Entry search failed: {found.Error}" );
			return Result<List<SearchRow>>.Fail( found.Error ?? "entry search failed" );
		}

		IReadOnlyList<OdooRow> results = found.ValueOr( [] );
		int count = Math.Min( results.Count, maxResults );
		List<SearchRow> rows = new( count );
		for( int i = 0; i < count; i++ )
			rows.Add( ToRow( results[ i ] ) );
		return Result<List<SearchRow>>.Success( rows );
	}

	/// <summary>Names per server lookup when matching local files against the vault.</summary>
	internal const int LocalNameChunk = 100;

	/// <summary>
	/// "Local only" (audit S4-01): scan the working folder first, then ask the server about exactly those
	/// file names, case-insensitively. The server lookup then covers every local match whatever name comparer
	/// is selected, and an empty name no longer reads every entry in the vault. A failed server read is
	/// reported, since it would otherwise mark every local file as local-only.
	/// </summary>
	private static async Task<Result<List<SearchRow>>> SearchLocalAgainstServerAsync( EntrySearchQuery query, int maxResults, CancellationToken token )
	{
		List<(FileInfo File, string ServerDirectory)> local = await Task.Run( () => ScanLocalFiles( query.FileName, token ), token ).ConfigureAwait( false );
		if( local.Count == 0 )
			return Result<List<SearchRow>>.Success( [] );

		var (baseDomain, impossible, domainError) = await BuildDomainWithStatusCoreAsync( query with { FileName = string.Empty }, token ).ConfigureAwait( false );
		if( domainError is not null )
			return Result<List<SearchRow>>.Fail( domainError );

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
				{
					HackLogger.Error( "EntrySearch", $"Entry search failed: {found.Error}" );
					return Result<List<SearchRow>>.Fail( $"the server lookup failed: {found.Error}" );
				}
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

		List<SearchRow> rows = [];
		foreach( (FileInfo file, string serverDirectory) in local )
		{
			if( rows.Count >= maxResults )
				break;
			bool isRemote = remotePathsByName.TryGetValue( file.Name, out HashSet<string>? paths ) && paths.Contains( serverDirectory );
			if( !isRemote )
				rows.Add( new SearchRow { Id = null, Name = file.Name, Directory = file.DirectoryName } );
		}
		return Result<List<SearchRow>>.Success( rows );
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
			return PwaPaths.SegmentsBelowRoot( row.Directory );
		return PwaPaths.LocalSegments( row.Directory ) ?? [];
	}

	internal static async ValueTask<(OdooDomain Domain, bool Impossible)> BuildDomainWithStatusAsync( EntrySearchQuery query, CancellationToken token = default )
	{
		var (domain, impossible, error) = await BuildDomainWithStatusCoreAsync( query, token ).ConfigureAwait( false );
		if( error is not null )
			throw new InvalidOperationException( error );
		return ( domain, impossible );
	}

	private static ValueTask<(OdooDomain Domain, bool Impossible, string? Error)> BuildDomainWithStatusCoreAsync( EntrySearchQuery query, CancellationToken token = default )
	{
		OdooDomain domain = OdooDomain.All;
		if( query.FileName.Length > 0 )
			domain = domain.And( nameof( HpEntry.name ), query.NameComparer, query.FileName );

		if( query.LocalOnly )
			return ValueTask.FromResult<(OdooDomain, bool, string?)>( ( domain, false, null ) );

		if( query.CheckedOutToMe )
			domain = domain.And( nameof( HpEntry.checkout_user ), OdooDefaults.Instance.OdooId );
		if( query.DeletedRemotely )
			domain = domain.And( nameof( HpEntry.deleted ), true );
		else
			domain = domain
				.And( nameof( HpEntry.deleted ), false )
				.And( $"{nameof( HpEntry.dir_id )}.{nameof( HpDirectory.deleted )}", false );
		if( query.Properties.Count == 0 )
			return ValueTask.FromResult<(OdooDomain, bool, string?)>( ( domain, false, null ) );
		return BuildDomainWithPropertiesCoreAsync( domain, query.Properties, token );
	}

	private static async ValueTask<(OdooDomain Domain, bool Impossible, string? Error)> BuildDomainWithPropertiesCoreAsync(
		OdooDomain domain,
		IReadOnlyList<SearchPropertiesRow> properties,
		CancellationToken token )
	{
		Result<HashSet<int>> matched = await VersionsMatchingAllPropertiesAsync( properties, token ).ConfigureAwait( false );
		if( !matched.Ok )
			return ( domain, true, matched.Error );
		int[] matchedVersionIds = [ .. matched.Value! ];
		domain = domain.And( nameof( HpEntry.latest_version_id ), Operators.In, matchedVersionIds );
		return ( domain, matchedVersionIds.Length == 0, null );
	}

	internal static bool TryBuildPropertyFilterTerm(
		SearchPropertiesRow property,
		out string field,
		out object? value,
		out string? error )
	{
		string propName = property.Name
			?? OdooDefaults.Instance.IdToProp.GetValueOrDefault( property.ID )?.name
			?? $"#{property.ID}";
		string? propType = OdooDefaults.Instance.IdToProp.GetValueOrDefault( property.ID )?.prop_type;
		string? raw = property.Value;

		switch( propType )
		{
			case "number":
				if( double.TryParse( raw?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double num )
					&& double.IsFinite( num ) )
				{
					field = nameof( HpVersionProperty.number_value );
					value = num;
					error = null;
					return true;
				}
				field = string.Empty;
				value = null;
				error = $"Property '{propName}' requires a valid number.";
				return false;

			case "yesno":
				if( TryParseYesNo( raw, out bool flag ) )
				{
					field = nameof( HpVersionProperty.yesno_value );
					value = flag;
					error = null;
					return true;
				}
				field = string.Empty;
				value = null;
				error = $"Property '{propName}' requires true/false (or yes/no, 1/0).";
				return false;

			case "date":
				if( !string.IsNullOrWhiteSpace( raw )
					&& DateTime.TryParse( raw.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out DateTime parsedDate ) )
				{
					field = nameof( HpVersionProperty.date_value );
					value = parsedDate.ToString( "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture );
					error = null;
					return true;
				}
				field = string.Empty;
				value = null;
				error = $"Property '{propName}' requires a valid date.";
				return false;

			default:
				field = nameof( HpVersionProperty.text_value );
				value = raw ?? string.Empty;
				error = null;
				return true;
		}
	}

	private static bool TryParseYesNo( string? raw, out bool value )
	{
		if( raw is null )
		{
			value = false;
			return false;
		}
		string trimmed = raw.Trim();
		if( trimmed.Equals( "true", StringComparison.OrdinalIgnoreCase )
			|| trimmed.Equals( "yes", StringComparison.OrdinalIgnoreCase )
			|| trimmed.Equals( "1", StringComparison.Ordinal ) )
		{
			value = true;
			return true;
		}
		if( trimmed.Equals( "false", StringComparison.OrdinalIgnoreCase )
			|| trimmed.Equals( "no", StringComparison.OrdinalIgnoreCase )
			|| trimmed.Equals( "0", StringComparison.Ordinal ) )
		{
			value = false;
			return true;
		}
		value = false;
		return false;
	}

	private static async Task<Result<HashSet<int>>> VersionsMatchingAllPropertiesAsync( IReadOnlyList<SearchPropertiesRow> properties, CancellationToken token )
	{
		(string Field, object? Value)[] terms = new (string, object?)[ properties.Count ];
		for( int i = 0; i < properties.Count; i++ )
		{
			if( !TryBuildPropertyFilterTerm( properties[ i ], out string field, out object? value, out string? error ) )
				return Result<HashSet<int>>.Fail( error ?? "Invalid property filter." );
			terms[ i ] = ( field, value );
		}

		Task<Result<IReadOnlyList<OdooRow>>>[] queries = new Task<Result<IReadOnlyList<OdooRow>>>[ properties.Count ];
		for( int i = 0; i < properties.Count; i++ )
		{
			SearchPropertiesRow property = properties[ i ];
			var (field, value) = terms[ i ];
			OdooDomain filter = OdooDomain.Where( nameof( HpVersionProperty.prop_id ), property.ID ).And( field, property.Comparer, value );
			queries[ i ] = OdooRpc.SearchReadAsync(
				HpVersionProperty.ModelName, filter, PropertyResultFields, timeoutMs: OdooRpc.LongTimeout, token: token );
		}

		Result<IReadOnlyList<OdooRow>>[] allMatches = await Task.WhenAll( queries ).ConfigureAwait( false );
		HashSet<int>? candidates = null;
		for( int q = 0; q < allMatches.Length; q++ )
		{
			if( !allMatches[ q ].Ok )
			{
				string err = allMatches[ q ].Error ?? "property search failed";
				HackLogger.Error( "EntrySearch", $"Property search failed: {err}" );
				return Result<HashSet<int>>.Fail( err );
			}
			IReadOnlyList<OdooRow> rows = allMatches[ q ].ValueOr( [] );
			if( candidates is null )
			{
				candidates = new HashSet<int>( rows.Count );
				for( int i = 0; i < rows.Count; i++ )
				{
					if( rows[ i ].RefId( nameof( HpVersionProperty.version_id ) ) is int id and not 0 )
						candidates.Add( id );
				}
			}
			else
			{
				HashSet<int> next = new( rows.Count );
				for( int i = 0; i < rows.Count; i++ )
				{
					if( rows[ i ].RefId( nameof( HpVersionProperty.version_id ) ) is int id and not 0 && candidates.Contains( id ) )
						next.Add( id );
				}
				candidates = next;
			}
			if( candidates.Count == 0 )
				break;
		}
		return Result<HashSet<int>>.Success( candidates ?? [] );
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

		bool hasFilter = !string.IsNullOrEmpty( fileName );
		List<(FileInfo, string)> files = [];
		foreach( FileInfo file in pwa.EnumerateFiles( "*", LocalSearchOptions ) )
		{
			token.ThrowIfCancellationRequested();
			if( hasFilter && !file.Name.Contains( fileName, StringComparison.OrdinalIgnoreCase ) )
				continue;
			files.Add( ( file, PwaPaths.ToServerDirectory( file.DirectoryName ) ?? "" ) );
		}
		return files;
	}
}
