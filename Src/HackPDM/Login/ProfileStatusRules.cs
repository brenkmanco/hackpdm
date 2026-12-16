using System;
using System.Collections.Generic;

using HackPDM.Core.Pdm;
using HackPDM.Core.Services;

namespace HackPDM.Login;

/// <summary>Client facade over <see cref="ProfileStatusPolicy"/> for status ring-buffer, filtering, formatting, and classification.</summary>
internal static class ProfileStatusRules
{
	public const int MaxStatusMessages = ProfileStatusPolicy.MaxStatusMessages;

	public static StatusCounts Increment( StatusCounts counts, StatusMessage status )
	{
		return ProfileStatusPolicy.Increment( counts, status );
	}

	public static StatusCounts Decrement( StatusCounts counts, StatusMessage status )
	{
		return ProfileStatusPolicy.Decrement( counts, status );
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
		ProfileStatusPolicy.AppendCapped(
			oStatus,
			filteredStatus,
			ref counts,
			entry,
			matchesFilter,
			selectedMessage,
			out clearSelected );
	}

	public static StatusCounts SyncCapped(
		IReadOnlyList<BasicStatusMessage> source,
		Action<IReadOnlyList<BasicStatusMessage>> replaceOStatus,
		Action<IReadOnlyList<BasicStatusMessage>> replaceFilteredStatus,
		Func<BasicStatusMessage, bool> matchesFilter,
		BasicStatusMessage? selectedMessage,
		out bool clearSelected )
	{
		return ProfileStatusPolicy.SyncCapped(
			source,
			replaceOStatus,
			replaceFilteredStatus,
			matchesFilter,
			selectedMessage,
			out clearSelected );
	}

	public static bool MatchesFilters(
		BasicStatusMessage item,
		int selectedCategoryFilterIndex,
		IReadOnlyList<string> categoryFilterOptions,
		int selectedLevelFilterIndex )
	{
		return ProfileStatusPolicy.MatchesFilters(
			item,
			selectedCategoryFilterIndex,
			categoryFilterOptions,
			selectedLevelFilterIndex );
	}

	public static string FormatCountsText( int totalCount, StatusCounts counts )
	{
		return ProfileStatusPolicy.FormatCountsText( totalCount, counts );
	}

	public static string ClassifyErrorCategory( string message )
	{
		return ProfileStatusPolicy.ClassifyErrorCategory( message );
	}

	public static string FormatConnectionTarget(
		string? rawAddress,
		string? rawPort,
		bool useHttps,
		string? existingUrl,
		string? rawUser,
		string? rawDb )
	{
		return ProfileStatusPolicy.FormatConnectionTarget( rawAddress, rawPort, useHttps, existingUrl, rawUser, rawDb );
	}
}