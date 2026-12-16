using System;
using System.Collections.Generic;
using System.Globalization;

using HackPDM.Core.Odoo;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;

namespace HackPDM.Core.Queries;

/// <summary>Pure WinUI-free query building, property filter validation, and status formatting rules for search.</summary>
public static class SearchPolicy
{
	public static bool TryParseMaxResults( string? raw, out int maxResults )
	{
		return int.TryParse( raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out maxResults ) && maxResults > 0;
	}

	public static (bool IsValid, string? ErrorMessage) ValidatePropertyFilter(
		SearchPropertiesRow? property,
		OperatorsRow? op,
		string? rawValue,
		string? propType )
	{
		if( property is null || op is null ) {
			return (false, "Select both a Property and a Comparer before adding a filter.");
		}

		string propName = !string.IsNullOrWhiteSpace( property.Name ) ? property.Name : $"#{property.ID}";
		string trimmed = rawValue?.Trim() ?? string.Empty;
		return propType switch {
			"number" when !double.TryParse( trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out double num ) || !double.IsFinite( num )
				=> (false, $"Property '{propName}' requires a valid number."),
			"yesno" when !TryParseYesNo( trimmed )
				=> (false, $"Property '{propName}' requires true/false (or yes/no, 1/0)."),
			"date" when trimmed.Length == 0 || !DateTime.TryParse( trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out _ )
				=> (false, $"Property '{propName}' requires a valid date."),
			_ => (true, null),
		};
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
		ArgumentOutOfRangeException.ThrowIfNegativeOrZero( maxResults );
		ArgumentNullException.ThrowIfNull( activeProperties );

		return new EntrySearchQuery(
			fileName ?? string.Empty,
			comparerRepr ?? "=",
			checkedOutMe,
			deletedRemotely,
			localOnly,
			maxResults,
			localOnly ? Array.Empty<SearchPropertiesRow>() : new List<SearchPropertiesRow>( activeProperties ) );
	}

	public static string FormatSearchStatusText( Result<List<SearchRow>> result )
	{
		if( !result.Ok ) {
			return $"Search failed: {result.Error ?? "unknown error"}";
		}
		return ( result.Value?.Count ?? 0 ) switch {
			0 => "No matching files found.",
			1 => "1 file found",
			int count => $"{count} files found",
		};
	}

	public static bool HasSessionOrLookupsChanged<TLookups>(
		string? previousAccountKey,
		string? currentAccountKey,
		TLookups? previousLookups,
		TLookups currentLookups )
		where TLookups : class
	{
		ArgumentNullException.ThrowIfNull( currentLookups );
		return !ReferenceEquals( previousLookups, currentLookups )
			|| ( previousAccountKey is not null && !string.Equals( previousAccountKey, currentAccountKey, StringComparison.OrdinalIgnoreCase ) );
	}

	public static bool CanLocateSelected( IReadOnlyList<SearchRow> selected, bool isOperationLocked )
	{
		return EntryActionRules.CanLocateSearchResult( selected, isOperationLocked );
	}

	public static bool CanCheckout(
		IReadOnlyList<SearchRow> selected,
		bool resultsAreLocalOnly,
		bool resultsAreDeletedRemotely,
		bool resultsAreCheckedOutMe,
		bool isOperationLocked )
	{
		return EntryActionRules.CanSearchCheckout(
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
		return EntryActionRules.CanSearchUndoCheckout(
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
		return EntryActionRules.CanSearchOpen( selected, resultsAreDeletedRemotely, isOperationLocked );
	}

	public static bool CanCheckoutSubmenu(
		IReadOnlyList<SearchRow> selected,
		bool resultsAreLocalOnly,
		bool resultsAreDeletedRemotely,
		bool resultsAreCheckedOutMe,
		bool isOperationLocked )
	{
		return EntryActionRules.CanSearchCheckoutSubmenu(
			selected,
			resultsAreLocalOnly,
			resultsAreDeletedRemotely,
			resultsAreCheckedOutMe,
			isOperationLocked );
	}

	private static bool TryParseYesNo( string trimmed )
	{
		return trimmed.ToLowerInvariant() is "true" or "yes" or "1" or "false" or "no" or "0";
	}
}