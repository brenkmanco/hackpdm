using System;
using System.Collections.Generic;
using System.Linq;

using HackPDM.Core.Odoo;
using HackPDM.Core.Odoo.Models;
using HackPDM.Core.Services;

namespace HackPDM.Settings;

internal sealed record OdooSessionEpoch(
	object DefaultsInstance,
	int OdooId,
	string? Url,
	string? Db,
	string? User,
	OdooLookupCache LookupsSnapshot,
	bool IsLoggedIn,
	string? Account );

/// <summary>Pure WinUI-free lookup cache validation, session epoch guarding, row building, and filtering rules.</summary>
internal static class OdooFileTypeRules
{
	public static OdooSessionEpoch CaptureEpoch( OdooDefaults defaults, LoginSession? session )
		=> new(
			defaults,
			defaults.OdooId,
			defaults.OdooUrl,
			defaults.OdooDb,
			defaults.OdooUser,
			defaults.Lookups,
			session?.IsLoggedIn ?? true,
			session?.Account );

	public static bool IsStillValid( OdooSessionEpoch before, OdooDefaults current, LoginSession? session )
		=> ReferenceEquals( before.DefaultsInstance, current )
			&& before.OdooId != 0
			&& current.OdooId == before.OdooId
			&& string.Equals( current.OdooUrl, before.Url, StringComparison.OrdinalIgnoreCase )
			&& string.Equals( current.OdooDb, before.Db, StringComparison.Ordinal )
			&& string.Equals( current.OdooUser, before.User, StringComparison.Ordinal )
			&& ReferenceEquals( current.Lookups, before.LookupsSnapshot )
			&& ( session is null
				|| ( session.IsLoggedIn && string.Equals( session.Account, before.Account, StringComparison.OrdinalIgnoreCase ) ) );

	public static bool IsCompleteLookupCache( OdooLookupCache? cache )
		=> cache is { HpSettings: not null, HpTypes: not null, HpCategories: not null, HpEntryNameFilters: not null };

	public static (List<FileTypeRow> Types, List<FileTypeEntryFilterRow> Filters, string PolicySummary) BuildRows( OdooLookupCache cache )
	{
		Dictionary<int, string> categoryById = [];
		foreach( HpCategory c in cache.HpCategories ?? [] )
		{
			if( c.id is int cid )
				categoryById[ cid ] = c.name ?? string.Empty;
		}

		List<FileTypeRow> types =
		[
			.. ( cache.HpTypes ?? [] )
				.OrderBy( t => t.file_ext, StringComparer.OrdinalIgnoreCase )
				.Select( t => new FileTypeRow
				{
					Extension = string.IsNullOrWhiteSpace( t.file_ext ) ? "" : $".{t.file_ext.TrimStart( '.' ).ToLowerInvariant()}",
					Category = t.cat_id?.id is int cid && categoryById.TryGetValue( cid, out string? cname ) && cname.Length > 0
						? cname
						: t.cat_id?.name ?? "",
					RegEx = t.type_regex ?? "",
					Description = t.description ?? "",
				} )
		];

		List<FileTypeEntryFilterRow> filters =
		[
			.. ( cache.HpEntryNameFilters ?? [] )
				.OrderBy( f => f.name_proto, StringComparer.OrdinalIgnoreCase )
				.Select( f => new FileTypeEntryFilterRow
				{
					Id = f.id ?? 0,
					Proto = f.name_proto ?? "",
					RegEx = f.name_regex ?? "",
					Description = f.description ?? "",
				} )
		];

		string restrictTypes = cache.RestrictTypes switch
		{
			true => "Unknown extensions: Restricted to registered types",
			false => "Unknown extensions: Allowed",
			null => "Server policy not loaded (sign in to view live server rules)",
		};
		string restrictProps = cache.RestrictProperties switch
		{
			true => " · Custom properties: Restricted",
			false => " · Custom properties: Unrestricted",
			null => "",
		};
		return (types, filters, restrictTypes + restrictProps);
	}

	public static (List<FileTypeRow> Types, List<FileTypeEntryFilterRow> Filters) FilterRows(
		IReadOnlyList<FileTypeRow> allTypes,
		IReadOnlyList<FileTypeEntryFilterRow> allFilters,
		string? rawQuery )
	{
		string query = ( rawQuery ?? string.Empty ).Trim();
		if( query.Length == 0 )
			return ([ .. allTypes ], [ .. allFilters ]);

		List<FileTypeRow> types = [ .. allTypes.Where( t => MatchesAny( query, t.Extension, t.Category, t.RegEx, t.Description ) ) ];
		List<FileTypeEntryFilterRow> filters = [ .. allFilters.Where( f => MatchesAny( query, f.Proto, f.RegEx, f.Description ) ) ];
		return (types, filters);
	}

	private static bool MatchesAny( string query, params string?[] fields )
	{
		foreach( string? text in fields )
		{
			if( !string.IsNullOrEmpty( text ) && text.Contains( query, StringComparison.OrdinalIgnoreCase ) )
				return true;
		}
		return false;
	}
}
