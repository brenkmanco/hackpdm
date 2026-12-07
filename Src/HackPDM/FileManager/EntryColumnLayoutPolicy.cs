using System;
using System.Collections.Generic;

using HackPDM.Core.Configuration;
using HackPDM.Core.Services;

namespace HackPDM.FileManager;

internal readonly record struct ResolvedColumnSpec(
	string Header,
	int DisplayIndex,
	bool AutoSize,
	double Width,
	double MinWidth );

/// <summary>
/// Pure-C# column width, order, and persistence resolution logic for the entry table.
/// </summary>
internal static class EntryColumnLayoutPolicy
{
	public static ResolvedColumnSpec ResolveColumn( string property, OdooEntryColumnID? savedEntry, OdooEntryColumnID? defaultEntry )
	{
		OdooEntryColumn? cfg = ( savedEntry ?? defaultEntry )?.Column;
		string header = cfg?.Header is { Length: > 0 } h ? h : property;
		int displayIndex = cfg?.DisplayIndex ?? -1;
		if( cfg is { AutoSize: true } )
		{
			double minWidth = cfg.Width >= 48 ? cfg.Width : 180;
			return new ResolvedColumnSpec( header, displayIndex, AutoSize: true, Width: minWidth, MinWidth: minWidth );
		}

		double width = cfg is { Width: >= 48 } ? cfg.Width : 100;
		if( property is nameof( EntryRow.LocalDate ) or nameof( EntryRow.RemoteDate ) && width <= 100 )
			width = 155;
		return new ResolvedColumnSpec( header, displayIndex, AutoSize: false, Width: width, MinWidth: 0 );
	}

	public static void SaveColumnState(
		Dictionary<string, OdooEntryColumnID?> map,
		string property,
		string? header,
		int fallbackIndex,
		int? order,
		bool isStar,
		bool isAbsolute,
		double widthValue,
		double actualWidth,
		double? minWidth,
		Func<double, double> toNormalWidth )
	{
		ArgumentNullException.ThrowIfNull( map );
		ArgumentNullException.ThrowIfNull( toNormalWidth );
		if( string.IsNullOrEmpty( property ) )
			return;

		if( !map.TryGetValue( property, out OdooEntryColumnID? entry ) || entry is null )
		{
			entry = new OdooEntryColumnID
			{
				BindingPath = property,
				Column = new OdooEntryColumn { Header = !string.IsNullOrEmpty( header ) ? header : property },
			};
			map[ property ] = entry;
		}

		OdooEntryColumn colCfg = entry.Column;
		colCfg.DisplayIndex = order is int o && o >= 0 ? o : fallbackIndex;

		double measuredWidth = isAbsolute && widthValue >= 40 ? widthValue : actualWidth;
		if( !isStar && measuredWidth >= 40 )
		{
			colCfg.AutoSize = false;
			colCfg.Width = Math.Round( isAbsolute ? toNormalWidth( measuredWidth ) : measuredWidth );
		}
		else if( isStar )
		{
			colCfg.AutoSize = true;
			if( colCfg.Width < 48 )
				colCfg.Width = Math.Max( 180.0, minWidth ?? 180.0 );
		}
	}
}
