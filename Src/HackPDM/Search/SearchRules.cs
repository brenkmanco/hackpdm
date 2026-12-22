using System.Collections.Generic;

using HackPDM.Core.Odoo;
using HackPDM.Core.Queries;
using HackPDM.Core.Services;

namespace HackPDM.Search;

/// <summary>Client facade over <see cref="SearchPolicy"/> for query building, property filter validation, and search actions.</summary>
internal static class SearchRules
{
	public static bool TryParseMaxResults( string? raw, out int maxResults )
	{
		return SearchPolicy.TryParseMaxResults( raw, out maxResults );
	}

	public static (bool IsValid, string? ErrorMessage) ValidatePropertyFilter(
		SearchPropertiesRow? property,
		OperatorsRow? op,
		string? rawValue,
		string? propType )
	{
		return SearchPolicy.ValidatePropertyFilter( property, op, rawValue, propType );
	}

	public static EntrySearchQuery BuildQuery(
		string? fileName,
		string? comparerRepr,
		bool checkedOutMe,
		bool deletedRemotely,
		bool localOnly,
		int maxResults,
		IReadOnlyList<SearchPropertiesRow> activeProperties )
	{
		return SearchPolicy.BuildQuery(
			fileName,
			comparerRepr,
			checkedOutMe,
			deletedRemotely,
			localOnly,
			maxResults,
			activeProperties );
	}

	public static string FormatSearchStatusText( Result<List<SearchRow>> result )
	{
		return SearchPolicy.FormatSearchStatusText( result );
	}

	public static bool HasSessionOrLookupsChanged<TLookups>(
		string? previousAccountKey,
		string currentAccountKey,
		TLookups? previousLookups,
		TLookups currentLookups )
		where TLookups : class
	{
		return SearchPolicy.HasSessionOrLookupsChanged(
			previousAccountKey,
			currentAccountKey,
			previousLookups,
			currentLookups );
	}

	public static bool CanLocateSelected( IReadOnlyList<SearchRow> selected, bool isOperationLocked )
	{
		return SearchPolicy.CanLocateSelected( selected, isOperationLocked );
	}

	public static bool CanCheckout(
		IReadOnlyList<SearchRow> selected,
		bool resultsAreLocalOnly,
		bool resultsAreDeletedRemotely,
		bool resultsAreCheckedOutMe,
		bool isOperationLocked )
	{
		return SearchPolicy.CanCheckout(
			selected,
			resultsAreLocalOnly,
			resultsAreDeletedRemotely,
			resultsAreCheckedOutMe,
			isOperationLocked );
	}

	public static bool CanUndoCheckout(
		IReadOnlyList<SearchRow> selected,
		bool resultsAreLocalOnly,
		bool resultsAreDeletedRemotely,
		bool isOperationLocked )
	{
		return SearchPolicy.CanUndoCheckout(
			selected,
			resultsAreLocalOnly,
			resultsAreDeletedRemotely,
			isOperationLocked );
	}

	public static bool CanOpen(
		IReadOnlyList<SearchRow> selected,
		bool resultsAreDeletedRemotely,
		bool isOperationLocked )
	{
		return SearchPolicy.CanOpen( selected, resultsAreDeletedRemotely, isOperationLocked );
	}

	public static bool CanCheckoutSubmenu(
		IReadOnlyList<SearchRow> selected,
		bool resultsAreLocalOnly,
		bool resultsAreDeletedRemotely,
		bool resultsAreCheckedOutMe,
		bool isOperationLocked )
	{
		return SearchPolicy.CanCheckoutSubmenu(
			selected,
			resultsAreLocalOnly,
			resultsAreDeletedRemotely,
			resultsAreCheckedOutMe,
			isOperationLocked );
	}
}