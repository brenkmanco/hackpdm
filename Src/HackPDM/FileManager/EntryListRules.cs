using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using HackPDM.Core.Configuration;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;

namespace HackPDM.FileManager;

internal sealed record EntryLabelsSnapshot(
	string EntriesLabel,
	string EntriesLabelLocal,
	string EntriesLabelRemote,
	string EntriesLabelModified,
	string LocalChangesHeader,
	string RemoteChangesHeader,
	string ChangesTabHeader );

internal sealed record PreparedEntriesPresentation(
	List<EntryRow> Rows,
	List<EntryRow> LocalPending,
	List<EntryRow> RemotePending,
	int ModifiedCount );

/// <summary>Pure-C# sorting, grouping, row formatting, change-bucket partitioning, label formatting, and selection-restoration rules.</summary>
internal static class EntryListRules
{
	public const string EmptyGroupLabel = "(None)";

	public static (bool GroupingEnabled, string GroupField) ResolveInitialGrouping(
		OdooEntryColumns? savedColumns,
		bool? sessionGroupingEnabled,
		string? sessionGroupField )
	{
		if( !string.IsNullOrWhiteSpace( sessionGroupField ) && EntryRowKeys.TryGetGroupKey( sessionGroupField, out _ ) ) {
			return (sessionGroupingEnabled ?? false, sessionGroupField);
		}

		bool enabled = savedColumns?.GroupingEnabled ?? false;
		string? configuredField = savedColumns?.GroupBy?.FieldName;
		string field = !string.IsNullOrWhiteSpace( configuredField ) && EntryRowKeys.TryGetGroupKey( configuredField, out _ )
			? configuredField
			: nameof( EntryRow.Status );
		return (enabled, field);
	}

	public static string FormatGroupFieldLabel( string? fieldName ) => fieldName switch {
		nameof( EntryRow.LocalDate ) => "Local Date",
		nameof( EntryRow.RemoteDate ) => "Remote Date",
		nameof( EntryRow.LatestId ) => "Latest Version",
		{ Length: > 0 } name => name,
		_ => nameof( EntryRow.Status ),
	};

	public static string FormatType( string? type )
	{
		if( string.IsNullOrWhiteSpace( type ) ) {
			return string.Empty;
		}
		ReadOnlySpan<char> trimmed = type.AsSpan().Trim().TrimStart( '.' );
		return trimmed.IsEmpty ? string.Empty : trimmed.ToString().ToLowerInvariant();
	}

	public static string FormatStatusCode( FileStatus status ) => status switch {
		FileStatus.NoVersions => "No Ver",
		_ => Enum.GetName( status ) ?? status.ToString(),
	};

	public static string DescribeStatus( FileStatus status ) => status switch {
		FileStatus.Lo => "Lo — Local Only",
		FileStatus.Ro => "Ro — Remote Only",
		FileStatus.Ok => "Ok — Latest (In Sync)",
		FileStatus.Nv => "Nv — Newer on Server",
		FileStatus.Lm => "Lm — Modified Locally",
		FileStatus.Dt => "Dt — Deleted on Server",
		FileStatus.Ds => "Ds — Destroyed",
		FileStatus.If => "If — Ignored by Filter",
		FileStatus.Ft => "Ft — Unregistered Type",
		FileStatus.Cm => "Cm — Checked Out (Me)",
		FileStatus.Co => "Co — Checked Out (Other)",
		FileStatus.NoVersions => "No Versions",
		_ => status.ToString(),
	};

	public static string FormatFileSize( long? bytes )
	{
		return bytes is long value and >= 0 ? ByteSize.Format( value, " " ) : string.Empty;
	}

	public static DateTime ToLocalDateTime( DateTime value ) => value.Kind switch {
		DateTimeKind.Local => value,
		DateTimeKind.Utc => value.ToLocalTime(),
		_ => DateTime.SpecifyKind( value, DateTimeKind.Utc ).ToLocalTime(),
	};

	public static string FormatLocalDate( DateTime? value, CultureInfo? culture = null )
	{
		if( value is not DateTime dt || dt.Year <= 1 ) {
			return string.Empty;
		}
		return ToLocalDateTime( dt ).ToString( "g", culture ?? CultureInfo.CurrentCulture );
	}

	public static Func<EntryRow, IComparable?>? ResolveSortKeySelector( string? fieldName )
	{
		if( string.Equals( fieldName, nameof( EntryRow.Type ), StringComparison.Ordinal ) ) {
			return static e => FormatType( e.Type );
		}
		return EntryRowKeys.TryGetSortKey( fieldName, out Func<EntryRow, IComparable?>? key ) ? key : null;
	}

	public static Func<EntryRow, IComparable?>? ResolveGroupKeySelector( string? fieldName )
	{
		if( string.Equals( fieldName, nameof( EntryRow.LocalDate ), StringComparison.Ordinal ) ) {
			return static e => e.LocalDate is DateTime dt && dt.Year > 1 ? ToLocalDateTime( dt ).Date : null;
		}
		if( string.Equals( fieldName, nameof( EntryRow.RemoteDate ), StringComparison.Ordinal ) ) {
			return static e => e.RemoteDate is DateTime dt && dt.Year > 1 ? ToLocalDateTime( dt ).Date : null;
		}
		if( string.Equals( fieldName, nameof( EntryRow.Type ), StringComparison.Ordinal ) ) {
			return static e => FormatType( e.Type );
		}
		return EntryRowKeys.TryGetGroupKey( fieldName, out Func<EntryRow, IComparable?>? key ) ? key : null;
	}

	public static string FormatGroupKey( object? value, string? groupField = null )
	{
		if( value is null ) {
			return EmptyGroupLabel;
		}
		if( value is FileStatus status ) {
			return DescribeStatus( status );
		}
		if( string.Equals( groupField, nameof( EntryRow.Status ), StringComparison.Ordinal )
			&& value is string statusName
			&& Enum.TryParse( statusName, ignoreCase: false, out FileStatus parsedStatus ) ) {
			return DescribeStatus( parsedStatus );
		}
		if( string.Equals( groupField, nameof( EntryRow.Size ), StringComparison.Ordinal ) ) {
			if( value is long sizeLong ) {
				return sizeLong >= 0 ? ByteSize.Format( sizeLong, " " ) : EmptyGroupLabel;
			}
			if( value is int sizeInt ) {
				return sizeInt >= 0 ? ByteSize.Format( sizeInt, " " ) : EmptyGroupLabel;
			}
		}
		if( string.Equals( groupField, nameof( EntryRow.Type ), StringComparison.Ordinal ) && value is string typeStr ) {
			string normalized = FormatType( typeStr );
			return normalized.Length > 0 ? normalized : EmptyGroupLabel;
		}
		return value switch {
			string s when string.IsNullOrWhiteSpace( s ) => EmptyGroupLabel,
			DateTime dt when dt.Year <= 1 => EmptyGroupLabel,
			DateTime dt => ToLocalDateTime( dt ).ToString( "yyyy-MM-dd", CultureInfo.InvariantCulture ),
			_ => value.ToString() is { Length: > 0 } text ? text : EmptyGroupLabel,
		};
	}

	public static PreparedEntriesPresentation PreparePresentation( EntryListResult result, (string Field, bool Descending)? sort )
	{
		ArgumentNullException.ThrowIfNull( result );
		List<EntryRow> rows = sort is (string field, bool descending)
			&& ResolveSortKeySelector( field ) is { } sortKey
			? SortRows( result.Rows, sortKey, descending )
			: result.Rows;

		(List<EntryRow> localPending, List<EntryRow> remotePending, int modifiedCount) = CollectChangeBuckets( rows );
		return new PreparedEntriesPresentation( rows, localPending, remotePending, modifiedCount );
	}

	public static (List<EntryRow> LocalPending, List<EntryRow> RemotePending, int ModifiedCount) CollectChangeBuckets(
		IReadOnlyList<EntryRow> rows )
	{
		List<EntryRow> localPending = [];
		List<EntryRow> remotePending = [];
		int modifiedCount = 0;

		for( int i = 0; i < rows.Count; i++ ) {
			EntryRow r = rows[ i ];
			switch( r.Status ) {
				case FileStatus.Lo:
				localPending.Add( r );
				break;
				case FileStatus.Lm or FileStatus.Cm:
				localPending.Add( r );
				modifiedCount++;
				break;
				case FileStatus.Ro or FileStatus.Nv or FileStatus.Co or FileStatus.Dt:
				remotePending.Add( r );
				break;
			}
		}
		return (localPending, remotePending, modifiedCount);
	}

	public static List<EntryRow> SortRows( IEnumerable<EntryRow> rows, Func<EntryRow, IComparable?> keySelector, bool descending )
		=> descending
			? [ .. rows.OrderByDescending( keySelector, SafeComparableComparer.Instance ) ]
			: [ .. rows.OrderBy( keySelector, SafeComparableComparer.Instance ) ];

	public static EntryLabelsSnapshot FormatLabels(
		EntryListResult result,
		int localPendingCount,
		int remotePendingCount,
		int modifiedCount )
	{
		int total = result.RemoteCount + result.LocalOnlyCount;
		int remoteOnly = Math.Max( 0, result.RemoteCount - result.LocalAndRemoteCount );
		int pendingCount = localPendingCount + remotePendingCount;

		return new EntryLabelsSnapshot(
			EntriesLabel: $"Entries: {total}",
			EntriesLabelLocal: $"Local Only: {result.LocalOnlyCount}",
			EntriesLabelRemote: $"Remote Only: {remoteOnly}",
			EntriesLabelModified: $"Modified / Checked Out: {modifiedCount}",
			LocalChangesHeader: $"Local Changes ({localPendingCount})",
			RemoteChangesHeader: $"Server Updates ({remotePendingCount})",
			ChangesTabHeader: pendingCount > 0 ? $"Changes ({pendingCount})" : "Changes" );
	}

	public static string FormatSelectionLabel( IReadOnlyList<EntryRow> selected )
	{
		if( selected.Count == 0 )
			return string.Empty;
		long totalBytes = 0;
		for( int i = 0; i < selected.Count; i++ )
			totalBytes += selected[ i ].Size ?? 0L;
		string sizeText = totalBytes > 0 ? $" ({ByteSize.Format( totalBytes, " " )})" : string.Empty;
		return selected.Count == 1
			? $"1 selected · {selected[ 0 ].Name}{sizeText}"
			: $"{selected.Count} selected{sizeText}";
	}

	public static IReadOnlyList<EntryRow> MatchSelectionToRestore(
		IReadOnlyList<string> names,
		string? selectionFolder,
		string? currentFolder,
		IReadOnlyList<EntryRow> entries )
	{
		if( names.Count == 0 || !PwaPaths.SameTreePath( currentFolder, selectionFolder ) )
			return [];
		HashSet<string> nameSet = new( names, PwaPaths.PathComparer );
		return [ .. entries.Where( e => e.Name is { } name && nameSet.Contains( name ) ) ];
	}

	public static bool AreRowsEquivalent( IReadOnlyList<EntryRow> current, IReadOnlyList<EntryRow> updated )
	{
		ArgumentNullException.ThrowIfNull( current );
		ArgumentNullException.ThrowIfNull( updated );
		if( ReferenceEquals( current, updated ) )
			return true;
		if( current.Count != updated.Count )
			return false;
		for( int i = 0; i < current.Count; i++ ) {
			if( !AreRowEquivalent( current[ i ], updated[ i ] ) )
				return false;
		}
		return true;
	}

	public static bool AreRowEquivalent( EntryRow left, EntryRow right )
	{
		ArgumentNullException.ThrowIfNull( left );
		ArgumentNullException.ThrowIfNull( right );
		if( ReferenceEquals( left, right ) )
			return true;
		return left.Id == right.Id
			&& left.Status == right.Status
			&& left.Size == right.Size
			&& left.LatestId == right.LatestId
			&& left.LatestReleaseId == right.LatestReleaseId
			&& left.ReprType == right.ReprType
			&& left.LocalDate == right.LocalDate
			&& left.RemoteDate == right.RemoteDate
			&& left.Checkout?.id == right.Checkout?.id
			&& left.Category?.id == right.Category?.id
			&& string.Equals( left.Name, right.Name, StringComparison.Ordinal )
			&& string.Equals( left.Type, right.Type, StringComparison.Ordinal )
			&& string.Equals( left.FullName, right.FullName, StringComparison.Ordinal )
			&& string.Equals( left.Checkout?.name, right.Checkout?.name, StringComparison.Ordinal )
			&& string.Equals( left.Category?.name, right.Category?.name, StringComparison.Ordinal );
	}

	public static Dictionary<EntryRow, EntryRow?> BuildRowReplacementMap(
		IReadOnlyList<EntryRow> previousSelection,
		IReadOnlyList<EntryRow> updatedRows )
	{
		ArgumentNullException.ThrowIfNull( previousSelection );
		ArgumentNullException.ThrowIfNull( updatedRows );
		Dictionary<EntryRow, EntryRow?> replacements = new( previousSelection.Count );
		if( previousSelection.Count == 0 )
			return replacements;

		Dictionary<int, EntryRow> byId = new( updatedRows.Count );
		Dictionary<string, EntryRow> byName = new( updatedRows.Count, PwaPaths.PathComparer );
		for( int i = 0; i < updatedRows.Count; i++ ) {
			EntryRow row = updatedRows[ i ];
			if( row.Id is int id and > 0 )
				byId.TryAdd( id, row );
			if( row.Name is { Length: > 0 } name )
				byName.TryAdd( name, row );
		}

		for( int i = 0; i < previousSelection.Count; i++ ) {
			EntryRow previous = previousSelection[ i ];
			EntryRow? match = null;
			if( previous.Id is int prevId and > 0 )
				byId.TryGetValue( prevId, out match );
			if( match is null && previous.Name is { Length: > 0 } prevName )
				byName.TryGetValue( prevName, out match );
			replacements[ previous ] = match;
		}
		return replacements;
	}

	public static bool AreSameSelection( IReadOnlyList<EntryRow> left, IReadOnlyList<EntryRow> right )
	{
		ArgumentNullException.ThrowIfNull( left );
		ArgumentNullException.ThrowIfNull( right );
		if( ReferenceEquals( left, right ) )
			return true;
		if( left.Count != right.Count )
			return false;
		for( int i = 0; i < left.Count; i++ ) {
			if( !ReferenceEquals( left[ i ], right[ i ] ) )
				return false;
		}
		return true;
	}
}

/// <summary>Null-safe, heterogeneous-type-safe comparer shared by sorting and grouping.</summary>
internal sealed class SafeComparableComparer : IComparer, IComparer<IComparable?>
{
	public static readonly SafeComparableComparer Instance = new();

	public int Compare( object? x, object? y )
	{
		if( ReferenceEquals( x, y ) )
			return 0;
		if( x is null )
			return -1;
		if( y is null )
			return 1;
		return x.GetType() == y.GetType() && x is IComparable cx
			? cx.CompareTo( y )
			: string.CompareOrdinal( x.ToString(), y.ToString() );
	}

	public int Compare( IComparable? x, IComparable? y ) => Compare( ( object? )x, ( object? )y );
}