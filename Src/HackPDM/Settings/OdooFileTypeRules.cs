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
			DefaultsInstance: defaults,
			OdooId: defaults.OdooId,
			Url: defaults.OdooUrl,
			Db: defaults.OdooDb,
			User: defaults.OdooUser,
			LookupsSnapshot: defaults.Lookups,
			IsLoggedIn: session?.IsLoggedIn ?? true,
			Account: session?.Account );

	public static bool IsStillValid( OdooSessionEpoch before, OdooDefaults current, LoginSession? session )
	{
		if( !ReferenceEquals( before.DefaultsInstance, current ) )
			return false;
		if( before.OdooId == 0 || current.OdooId != before.OdooId )
			return false;
		if( !string.Equals( current.OdooUrl, before.Url, StringComparison.OrdinalIgnoreCase ) )
			return false;
		if( !string.Equals( current.OdooDb, before.Db, StringComparison.Ordinal ) )
			return false;
		if( !string.Equals( current.OdooUser, before.User, StringComparison.Ordinal ) )
			return false;
		if( !ReferenceEquals( current.Lookups, before.LookupsSnapshot ) )
			return false;
		if( session is not null )
		{
			if( !session.IsLoggedIn )
				return false;
			if( !string.Equals( session.Account, before.Account, StringComparison.OrdinalIgnoreCase ) )
				return false;
		}
		return true;
	}

	public static bool IsCompleteLookupCache( OdooLookupCache? cache )
		=> cache is not null
			&& cache.HpSettings is not null
			&& cache.HpTypes is not null
			&& cache.HpCategories is not null
			&& cache.HpEntryNameFilters is not null;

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

		static bool Matches( string? text, string q )
			=> !string.IsNullOrEmpty( text ) && text.Contains( q, StringComparison.OrdinalIgnoreCase );

		List<FileTypeRow> types =
		[
			.. allTypes.Where( t => Matches( t.Extension, query )
				|| Matches( t.Category, query )
				|| Matches( t.RegEx, query )
				|| Matches( t.Description, query ) )
		];
		List<FileTypeEntryFilterRow> filters =
		[
			.. allFilters.Where( f => Matches( f.Proto, query )
				|| Matches( f.RegEx, query )
				|| Matches( f.Description, query ) )
		];
		return (types, filters);
	}
}
