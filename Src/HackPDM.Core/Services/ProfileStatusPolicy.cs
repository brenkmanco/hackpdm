using System;
using System.Collections.Generic;
using System.Linq;

using HackPDM.Core.Odoo;
using HackPDM.Core.Pdm;

namespace HackPDM.Core.Services;

public readonly record struct StatusCounts( int Error, int Warning, int Info );

/// <summary>Pure WinUI-free profile status ring-buffer, filtering, formatting, and classification rules.</summary>
public static class ProfileStatusPolicy
{
	public const int MaxStatusMessages = 200;

	private static readonly string[] s_configKeywords =
		[ "must be set", "database", "address is not set", "not a valid server" ];

	private static readonly string[] s_connectionKeywords =
		[ "unencrypted", "timeout", "timed out", "refused", "unreachable", "ssl", "tls", "connect" ];

	public static StatusCounts Increment( StatusCounts counts, StatusMessage status )
	{
		return Adjust( counts, status, 1 );
	}

	public static StatusCounts Decrement( StatusCounts counts, StatusMessage status )
	{
		return Adjust( counts, status, -1 );
	}

	public static void AppendCapped(
		IList<BasicStatusMessage> oStatus,
		IList<BasicStatusMessage> filteredStatus,
		ref StatusCounts counts,
		BasicStatusMessage entry,
		Func<BasicStatusMessage, bool> matchesFilter,
		BasicStatusMessage? selectedMessage,
		out bool clearSelected )
	{
		ArgumentNullException.ThrowIfNull( oStatus );
		ArgumentNullException.ThrowIfNull( filteredStatus );
		ArgumentNullException.ThrowIfNull( entry );
		ArgumentNullException.ThrowIfNull( matchesFilter );

		clearSelected = false;
		while( oStatus.Count >= MaxStatusMessages ) {
			BasicStatusMessage evicted = oStatus[ 0 ];
			oStatus.RemoveAt( 0 );
			counts = Decrement( counts, evicted.Status );
			filteredStatus.Remove( evicted );
			if( ReferenceEquals( evicted, selectedMessage ) ) {
				clearSelected = true;
			}
		}
		oStatus.Add( entry );
		counts = Increment( counts, entry.Status );
		if( matchesFilter( entry ) ) {
			filteredStatus.Insert( 0, entry );
		}
	}

	public static StatusCounts SyncCapped(
		IReadOnlyList<BasicStatusMessage> source,
		Action<IReadOnlyList<BasicStatusMessage>> replaceOStatus,
		Action<IReadOnlyList<BasicStatusMessage>> replaceFilteredStatus,
		Func<BasicStatusMessage, bool> matchesFilter,
		BasicStatusMessage? selectedMessage,
		out bool clearSelected )
	{
		ArgumentNullException.ThrowIfNull( source );
		ArgumentNullException.ThrowIfNull( replaceOStatus );
		ArgumentNullException.ThrowIfNull( replaceFilteredStatus );
		ArgumentNullException.ThrowIfNull( matchesFilter );

		int start = Math.Max( 0, source.Count - MaxStatusMessages );
		int count = source.Count - start;
		List<BasicStatusMessage> capped = new( count );
		List<BasicStatusMessage> filtered = new( count );
		StatusCounts counts = default;

		for( int i = start; i < source.Count; i++ ) {
			BasicStatusMessage item = source[ i ];
			capped.Add( item );
			counts = Increment( counts, item.Status );
		}
		for( int i = capped.Count - 1; i >= 0; i-- ) {
			if( matchesFilter( capped[ i ] ) ) {
				filtered.Add( capped[ i ] );
			}
		}

		replaceOStatus( capped );
		replaceFilteredStatus( filtered );
		clearSelected = selectedMessage is not null && !filtered.Contains( selectedMessage );
		return counts;
	}

	public static bool MatchesFilters(
		BasicStatusMessage item,
		int selectedCategoryFilterIndex,
		IReadOnlyList<string> categoryFilterOptions,
		int selectedLevelFilterIndex )
	{
		ArgumentNullException.ThrowIfNull( item );
		ArgumentNullException.ThrowIfNull( categoryFilterOptions );

		if( selectedCategoryFilterIndex > 0 && selectedCategoryFilterIndex < categoryFilterOptions.Count
			&& !string.Equals( item.Category, categoryFilterOptions[ selectedCategoryFilterIndex ], StringComparison.OrdinalIgnoreCase ) ) {
			return false;
		}

		return selectedLevelFilterIndex switch {
			1 => item.Status is StatusMessage.ERROR or StatusMessage.WARNING,
			2 => item.Status is StatusMessage.ERROR,
			3 => item.Status is StatusMessage.INFO or StatusMessage.SUCCESS or StatusMessage.FOUND,
			_ => true,
		};
	}

	public static string FormatCountsText( int totalCount, StatusCounts counts )
	{
		ArgumentOutOfRangeException.ThrowIfNegative( totalCount );
		if( totalCount == 0 ) {
			return "No status messages";
		}
		List<string> parts = new( 3 );
		if( counts.Error > 0 ) {
			parts.Add( counts.Error == 1 ? "1 error" : $"{counts.Error} errors" );
		}
		if( counts.Warning > 0 ) {
			parts.Add( counts.Warning == 1 ? "1 warning" : $"{counts.Warning} warnings" );
		}
		if( counts.Info > 0 ) {
			parts.Add( $"{counts.Info} info" );
		}
		return string.Join( " · ", parts );
	}

	public static string ClassifyErrorCategory( string? message )
	{
		if( string.IsNullOrWhiteSpace( message ) ) {
			return ProfileStatusCategory.Login;
		}
		return ContainsAny( message, s_configKeywords ) ? ProfileStatusCategory.Configuration
			: ContainsAny( message, s_connectionKeywords ) ? ProfileStatusCategory.Connection
			: ProfileStatusCategory.Login;
	}

	public static string FormatConnectionTarget(
		string? rawAddress,
		string? rawPort,
		bool useHttps,
		string? existingUrl,
		string? rawUser,
		string? rawDb )
	{
		string host = rawAddress?.Trim() ?? string.Empty;
		if( host.Length == 0 ) {
			return "No Odoo server configured yet";
		}
		string url = existingUrl is { Length: > 0 } u ? u : OdooEndpoint.BuildUrl( host, rawPort, useHttps );
		string user = rawUser is { Length: > 0 } usr ? usr : "(no user)";
		string db = rawDb is { Length: > 0 } d ? d : "(no db)";
		return $"{user} @ {db} — {url}";
	}

	private static StatusCounts Adjust( StatusCounts counts, StatusMessage status, int delta )
	{
		return status switch {
			StatusMessage.ERROR => counts with { Error = Math.Max( 0, counts.Error + delta ) },
			StatusMessage.WARNING => counts with { Warning = Math.Max( 0, counts.Warning + delta ) },
			_ => counts with { Info = Math.Max( 0, counts.Info + delta ) },
		};
	}

	private static bool ContainsAny( string text, string[] keywords )
	{
		return keywords.Any( k => text.Contains( k, StringComparison.OrdinalIgnoreCase ) );
	}
}