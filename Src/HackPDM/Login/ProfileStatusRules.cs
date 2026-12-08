using System;
using System.Collections.Generic;
using System.Text;

using HackPDM.Core.Odoo;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;

namespace HackPDM.Login;

internal readonly record struct StatusCounts( int Error, int Warning, int Info );

/// <summary>Pure WinUI-free profile status ring-buffer, filtering, formatting, and classification rules.</summary>
internal static class ProfileStatusRules
{
	public const int MaxStatusMessages = 200;

	public static StatusCounts Increment( StatusCounts counts, StatusMessage status )
		=> status switch
		{
			StatusMessage.ERROR => counts with { Error = counts.Error + 1 },
			StatusMessage.WARNING => counts with { Warning = counts.Warning + 1 },
			_ => counts with { Info = counts.Info + 1 },
		};

	public static StatusCounts Decrement( StatusCounts counts, StatusMessage status )
		=> status switch
		{
			StatusMessage.ERROR => counts with { Error = Math.Max( 0, counts.Error - 1 ) },
			StatusMessage.WARNING => counts with { Warning = Math.Max( 0, counts.Warning - 1 ) },
			_ => counts with { Info = Math.Max( 0, counts.Info - 1 ) },
		};

	public static void AppendCapped(
		IList<BasicStatusMessage> oStatus,
		IList<BasicStatusMessage> filteredStatus,
		ref StatusCounts counts,
		BasicStatusMessage entry,
		Func<BasicStatusMessage, bool> matchesFilter,
		BasicStatusMessage? selectedMessage,
		out bool clearSelected )
	{
		clearSelected = false;
		while( oStatus.Count >= MaxStatusMessages )
		{
			BasicStatusMessage evicted = oStatus[ 0 ];
			oStatus.RemoveAt( 0 );
			counts = Decrement( counts, evicted.Status );
			filteredStatus.Remove( evicted );
			if( ReferenceEquals( evicted, selectedMessage ) )
				clearSelected = true;
		}

		oStatus.Add( entry );
		counts = Increment( counts, entry.Status );
		if( matchesFilter( entry ) )
			filteredStatus.Insert( 0, entry );
	}

	public static StatusCounts SyncCapped(
		IReadOnlyList<BasicStatusMessage> source,
		Action<IReadOnlyList<BasicStatusMessage>> replaceOStatus,
		Action<IReadOnlyList<BasicStatusMessage>> replaceFilteredStatus,
		Func<BasicStatusMessage, bool> matchesFilter,
		BasicStatusMessage? selectedMessage,
		out bool clearSelected )
	{
		int start = Math.Max( 0, source.Count - MaxStatusMessages );
		int count = source.Count - start;
		List<BasicStatusMessage> capped = new( count );
		List<BasicStatusMessage> filtered = new( count );
		StatusCounts counts = default;

		for( int i = start; i < source.Count; i++ )
		{
			BasicStatusMessage item = source[ i ];
			capped.Add( item );
			counts = Increment( counts, item.Status );
		}

		for( int i = capped.Count - 1; i >= 0; i-- )
		{
			BasicStatusMessage item = capped[ i ];
			if( matchesFilter( item ) )
				filtered.Add( item );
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
		if( selectedCategoryFilterIndex > 0 && selectedCategoryFilterIndex < categoryFilterOptions.Count )
		{
			if( !string.Equals( item.Category, categoryFilterOptions[ selectedCategoryFilterIndex ], StringComparison.OrdinalIgnoreCase ) )
				return false;
		}

		return selectedLevelFilterIndex switch
		{
			1 => item.Status is StatusMessage.ERROR or StatusMessage.WARNING,
			2 => item.Status is StatusMessage.ERROR,
			3 => item.Status is StatusMessage.INFO or StatusMessage.SUCCESS or StatusMessage.FOUND,
			_ => true,
		};
	}

	public static string FormatCountsText( int totalCount, StatusCounts counts )
	{
		if( totalCount == 0 )
			return "No status messages";

		StringBuilder sb = new( 32 );
		if( counts.Error > 0 )
			sb.Append( counts.Error ).Append( counts.Error == 1 ? " error" : " errors" );
		if( counts.Warning > 0 )
		{
			if( sb.Length > 0 )
				sb.Append( " · " );
			sb.Append( counts.Warning ).Append( counts.Warning == 1 ? " warning" : " warnings" );
		}
		if( counts.Info > 0 )
		{
			if( sb.Length > 0 )
				sb.Append( " · " );
			sb.Append( counts.Info ).Append( " info" );
		}
		return sb.ToString();
	}

	public static string ClassifyErrorCategory( string message )
	{
		if( message.Contains( "must be set", StringComparison.OrdinalIgnoreCase )
			|| message.Contains( "database", StringComparison.OrdinalIgnoreCase )
			|| message.Contains( "address is not set", StringComparison.OrdinalIgnoreCase )
			|| message.Contains( "not a valid server", StringComparison.OrdinalIgnoreCase ) )
			return ProfileStatusCategory.Configuration;

		if( message.Contains( "unencrypted", StringComparison.OrdinalIgnoreCase )
			|| message.Contains( "timeout", StringComparison.OrdinalIgnoreCase )
			|| message.Contains( "timed out", StringComparison.OrdinalIgnoreCase )
			|| message.Contains( "refused", StringComparison.OrdinalIgnoreCase )
			|| message.Contains( "unreachable", StringComparison.OrdinalIgnoreCase )
			|| message.Contains( "ssl", StringComparison.OrdinalIgnoreCase )
			|| message.Contains( "tls", StringComparison.OrdinalIgnoreCase )
			|| message.Contains( "connect", StringComparison.OrdinalIgnoreCase ) )
			return ProfileStatusCategory.Connection;

		return ProfileStatusCategory.Login;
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
		if( host.Length == 0 )
			return "No Odoo server configured yet";
		string url = existingUrl is { Length: > 0 } u ? u : OdooEndpoint.BuildUrl( host, rawPort, useHttps );
		string user = rawUser is { Length: > 0 } usr ? usr : "(no user)";
		string db = rawDb is { Length: > 0 } d ? d : "(no db)";
		return $"{user} @ {db} — {url}";
	}
}
