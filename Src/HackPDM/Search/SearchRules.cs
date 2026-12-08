using System;
using System.Collections.Generic;
using System.Globalization;

using HackPDM.Core.Odoo;
using HackPDM.Core.Queries;
using HackPDM.Core.Services;

namespace HackPDM.Search;

/// <summary>
/// Pure WinUI-free query building, property filter validation (<c>S4-05</c>), and status formatting (<c>S4-02</c>)
/// rules for <see cref="SearchOdooViewModel"/>.
/// </summary>
internal static class SearchRules
{
	public static bool TryParseMaxResults( string? raw, out int maxResults )
		=> int.TryParse( raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out maxResults ) && maxResults > 0;

	public static (bool IsValid, string? ErrorMessage) ValidatePropertyFilter(
		SearchPropertiesRow? property,
		OperatorsRow? op,
		string? rawValue,
		string? propType )
	{
		if( property is null || op is null )
			return (false, "Select both a Property and a Comparer before adding a filter.");

		string propName = !string.IsNullOrWhiteSpace( property.Name ) ? property.Name : $"#{property.ID}";
		switch( propType )
		{
			case "number":
				if( !double.TryParse( rawValue?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double num )
					|| !double.IsFinite( num ) )
				{
					return (false, $"Property '{propName}' requires a valid number.");
				}
				return (true, null);

			case "yesno":
				if( !TryParseYesNo( rawValue ) )
					return (false, $"Property '{propName}' requires true/false (or yes/no, 1/0).");
				return (true, null);

			case "date":
				if( string.IsNullOrWhiteSpace( rawValue )
					|| !DateTime.TryParse( rawValue.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out _ ) )
				{
					return (false, $"Property '{propName}' requires a valid date.");
				}
				return (true, null);

			default:
				return (true, null);
		}
	}

	public static EntrySearchQuery BuildQuery(
		string? fileName,
		string? comparerRepr,
		bool checkedOutMe,
		bool deletedRemotely,
		bool localOnly,
		int maxResults,
		IReadOnlyList<SearchPropertiesRow> activeProperties )
		=> new(
			fileName ?? string.Empty,
			comparerRepr ?? "=",
			checkedOutMe,
			deletedRemotely,
			localOnly,
			maxResults,
			localOnly ? Array.Empty<SearchPropertiesRow>() : new List<SearchPropertiesRow>( activeProperties ) );

	public static string FormatSearchStatusText( Result<List<SearchRow>> result )
	{
		if( !result.Ok )
			return $"Search failed: {result.Error ?? "unknown error"}";

		int count = result.Value?.Count ?? 0;
		return count switch
		{
			0 => "No matching files found.",
			1 => "1 file found",
			_ => $"{count} files found",
		};
	}

	public static bool HasSessionOrLookupsChanged(
		string? previousAccountKey,
		string currentAccountKey,
		object? previousLookups,
		object currentLookups )
	{
		bool accountChanged = previousAccountKey is not null
			&& !string.Equals( previousAccountKey, currentAccountKey, StringComparison.OrdinalIgnoreCase );
		bool lookupsChanged = !ReferenceEquals( previousLookups, currentLookups );
		return accountChanged || lookupsChanged;
	}

	private static bool TryParseYesNo( string? raw )
	{
		if( raw is null )
			return false;
		string trimmed = raw.Trim();
		return trimmed.Equals( "true", StringComparison.OrdinalIgnoreCase )
			|| trimmed.Equals( "yes", StringComparison.OrdinalIgnoreCase )
			|| trimmed.Equals( "1", StringComparison.Ordinal )
			|| trimmed.Equals( "false", StringComparison.OrdinalIgnoreCase )
			|| trimmed.Equals( "no", StringComparison.OrdinalIgnoreCase )
			|| trimmed.Equals( "0", StringComparison.Ordinal );
	}
}
