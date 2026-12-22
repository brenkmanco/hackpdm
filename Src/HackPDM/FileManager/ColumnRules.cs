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

/// <summary>Pure-C# column width, order, and persistence rules for the entry table.</summary>
internal static class ColumnRules
{
	private const double MinSavedWidth = 48;
	private const double MinMeasuredWidth = 40;
	private const double DefaultAutoMinWidth = 180;
	private const double DefaultFixedWidth = 100;
	private const double DefaultDateWidth = 180;

	public static double MinVisibleWidth( string property ) => property switch
	{
		nameof( EntryRow.Type ) => 74,
		nameof( EntryRow.Size ) => 90,
		nameof( EntryRow.Status ) => 70,
		nameof( EntryRow.Checkout ) => 106,
		nameof( EntryRow.LocalDate ) or nameof( EntryRow.RemoteDate ) => DefaultDateWidth,
		_ => 0,
	};

	public static bool MigrateLegacyColumns( Dictionary<string, OdooEntryColumnID?> savedColumns )
	{
		ArgumentNullException.ThrowIfNull( savedColumns );
		if( !savedColumns.Remove( nameof( EntryRow.FullName ) ) )
			return false;

		bool anyAutoSize = false;
		List<OdooEntryColumn> remaining = [];
		foreach( OdooEntryColumnID? entry in savedColumns.Values )
		{
			if( entry?.Column is not { } col )
				continue;
			if( col.AutoSize )
				anyAutoSize = true;
			remaining.Add( col );
		}

		if( !anyAutoSize
			&& savedColumns.TryGetValue( nameof( EntryRow.Name ), out OdooEntryColumnID? nameEntry )
			&& nameEntry?.Column is { } nameCol )
		{
			nameCol.AutoSize = true;
		}

		remaining.Sort( static ( a, b ) => a.DisplayIndex.CompareTo( b.DisplayIndex ) );
		int nextIndex = 0;
		foreach( OdooEntryColumn col in remaining )
		{
			if( col.DisplayIndex >= 0 )
				col.DisplayIndex = nextIndex++;
		}

		return true;
	}

	public static ResolvedColumnSpec ResolveColumn( string property, OdooEntryColumnID? savedEntry, OdooEntryColumnID? defaultEntry )
	{
		OdooEntryColumn? cfg = ( savedEntry ?? defaultEntry )?.Column;
		string header = cfg?.Header is { Length: > 0 } h ? h : property;
		int displayIndex = cfg?.DisplayIndex ?? -1;

		if( cfg is { AutoSize: true } )
		{
			double minWidth = cfg.Width >= MinSavedWidth ? cfg.Width : DefaultAutoMinWidth;
			return new ResolvedColumnSpec( header, displayIndex, AutoSize: true, Width: minWidth, MinWidth: minWidth );
		}

		double width = cfg is { Width: >= MinSavedWidth } ? cfg.Width : DefaultFixedWidth;
		double minVisible = MinVisibleWidth( property );
		if( width < minVisible )
			width = minVisible;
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
		colCfg.DisplayIndex = order is >= 0 ? order.Value : fallbackIndex;

		double measuredWidth = isAbsolute && widthValue >= MinMeasuredWidth ? widthValue : actualWidth;
		if( !isStar && measuredWidth >= MinMeasuredWidth )
		{
			colCfg.AutoSize = false;
			colCfg.Width = Math.Round( isAbsolute ? toNormalWidth( measuredWidth ) : measuredWidth );
		}
		else if( isStar )
		{
			colCfg.AutoSize = true;
			if( colCfg.Width < MinSavedWidth )
				colCfg.Width = Math.Max( DefaultAutoMinWidth, minWidth ?? DefaultAutoMinWidth );
		}
	}
}
