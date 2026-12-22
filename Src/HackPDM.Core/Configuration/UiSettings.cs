using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.Core.Theming;

namespace HackPDM.Core.Configuration;

/// <summary>Four-component vector (e.g., window bounds as x, y, width, height).</summary>
public struct Vector4<T>( T x, T y, T z, T w )
{
	public T x { get; set; } = x;
	public T y { get; set; } = y;
	public T z { get; set; } = z;
	public T w { get; set; } = w;
	public readonly int Length => 4;

	public T this[ int index ]
	{
		readonly get => index switch
		{
			0 => x,
			1 => y,
			2 => z,
			3 => w,
			_ => throw new IndexOutOfRangeException(),
		};
		set => _ = index switch
		{
			0 => x = value,
			1 => y = value,
			2 => z = value,
			3 => w = value,
			_ => throw new IndexOutOfRangeException(),
		};
	}

	public static implicit operator Vector4<T>( (T, T, T, T) v ) => new( v.Item1, v.Item2, v.Item3, v.Item4 );
	public override readonly string ToString() => $"({x}, {y}, {z}, {w})";
}

/// <summary>JSON converter reading/writing <see cref="Vector4{Int32}"/> as "[x,y,z,w]" or object.</summary>
public sealed class Vector4IntJsonConverter : JsonConverter<Vector4<int>>
{
	public override Vector4<int> Read( ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options )
	{
		if( reader.TokenType == JsonTokenType.String )
		{
			if( reader.GetString() is { Length: > 0 } raw )
			{
				ReadOnlySpan<char> span = raw.AsSpan().Trim( "()[] " );
				Span<int> coords = stackalloc int[ 4 ];
				int count = 0;
				foreach( Range part in span.Split( ',' ) )
				{
					ReadOnlySpan<char> partSpan = span[ part ].Trim();
					if( count >= 4 || !int.TryParse( partSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out coords[ count++ ] ) )
					{
						count = 0;
						break;
					}
				}
				if( count == 4 )
					return new( coords[ 0 ], coords[ 1 ], coords[ 2 ], coords[ 3 ] );
			}
			return default;
		}

		if( reader.TokenType == JsonTokenType.StartObject )
		{
			int x = 0, y = 0, z = 0, w = 0;
			while( TryReadIntProperty( ref reader, out string? prop, out int val ) )
			{
				switch( prop?.ToLowerInvariant() )
				{
					case "x": x = val; break;
					case "y": y = val; break;
					case "z": z = val; break;
					case "w": w = val; break;
				}
			}
			return new( x, y, z, w );
		}

		reader.Skip();
		return default;
	}

	internal static bool TryReadIntProperty( ref Utf8JsonReader reader, out string? name, out int value )
	{
		value = 0;
		while( reader.Read() && reader.TokenType != JsonTokenType.EndObject )
		{
			if( reader.TokenType != JsonTokenType.PropertyName )
				continue;
			name = reader.GetString();
			if( !reader.Read() )
				break;
			if( reader.TokenType == JsonTokenType.Number )
				reader.TryGetInt32( out value );
			else
				reader.Skip();
			return true;
		}
		name = null;
		return false;
	}

	public override void Write( Utf8JsonWriter writer, Vector4<int> value, JsonSerializerOptions options )
		=> writer.WriteStringValue( $"({value.x}, {value.y}, {value.z}, {value.w})" );
}

/// <summary>JSON converter reading/writing <see cref="ArgbColor"/> from "#AARRGGBB", named colors, or legacy {A,R,G,B} objects.</summary>
public sealed class ArgbColorJsonConverter : JsonConverter<ArgbColor>
{
	public override ArgbColor Read( ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options )
	{
		if( reader.TokenType == JsonTokenType.String )
		{
			string? raw = reader.GetString();
			return ArgbColor.TryParse( raw, out ArgbColor parsed ) ? parsed
				: ColorNames.TryParse( raw, out uint argb ) ? ArgbColor.FromPacked( argb ) : default;
		}

		if( reader.TokenType == JsonTokenType.StartObject )
		{
			byte a = 255, r = 0, g = 0, b = 0;
			while( Vector4IntJsonConverter.TryReadIntProperty( ref reader, out string? prop, out int rawVal ) )
			{
				byte val = (uint)rawVal <= byte.MaxValue ? (byte)rawVal : (byte)0;
				switch( prop )
				{
					case "A" or "a": a = val; break;
					case "R" or "r": r = val; break;
					case "G" or "g": g = val; break;
					case "B" or "b": b = val; break;
				}
			}
			return new( a, r, g, b );
		}

		reader.Skip();
		return default;
	}

	public override void Write( Utf8JsonWriter writer, ArgbColor value, JsonSerializerOptions options )
		=> writer.WriteStringValue( value.ToString() );
}

internal sealed class WindowKindJsonConverter() : SafeEnumJsonConverter<WindowKind>( WindowKind.Overlapped );

[JsonConverter( typeof( SafeEnumJsonConverter<EntrySortDirection> ) )]
public enum EntrySortDirection
{
	Ascending,
	Descending,
}

[JsonConverter( typeof( WindowKindJsonConverter ) )]
public enum WindowKind
{
	Default = 0,
	CompactOverlay = 1,
	FullScreen = 2,
	Overlapped = 3,
}

[JsonConverter( typeof( SafeEnumJsonConverter<FolderDockSide> ) )]
public enum FolderDockSide { Left, Right }

[JsonConverter( typeof( SafeEnumJsonConverter<DetailsDockPosition> ) )]
public enum DetailsDockPosition { Bottom, Right }

[JsonConverter( typeof( SafeEnumJsonConverter<PreviewDockPlacement> ) )]
public enum PreviewDockPlacement { AfterDetails, BeforeDetails }

[JsonConverter( typeof( SafeEnumJsonConverter<WorkspaceLayoutPreset> ) )]
public enum WorkspaceLayoutPreset { Balanced, RightInspector, RightSidebar, FocusEntries }

/// <summary>Canonical keys for <see cref="WindowSettingsData.PresetWindowConfig"/>.</summary>
public static class WindowPresetKeys
{
	public const string MainWindow = nameof( MainWindow );
	public const string ProfileManager = nameof( NavigatePageMenu.ProfileManager );
	public const string HackFileManager = nameof( NavigatePageMenu.HackFileManager );
	public const string DependencyGraph = nameof( NavigatePageMenu.DependencyGraph );
	public const string OdooSettings = nameof( OdooSettings );
	public const string HackSettings = nameof( HackSettings );
	public const string OdooSettingsView = nameof( OdooSettingsView );
	public const string HackSettingsView = nameof( HackSettingsView );
	public const string ConfigSettings = nameof( ConfigSettings );
	public const string NotLoggedIn = nameof( NotLoggedIn );
	public const string MessageBox = nameof( MessageBox );
	public const string StatusDialogView = nameof( StatusDialogView );
	public const string StatusDialogViewMinimal = nameof( StatusDialogViewMinimal );
	public const string SearchOdooView = nameof( SearchOdooView );
	public const string SearchOdooViewMinimal = nameof( SearchOdooViewMinimal );
	public const string OdooFileTypeManagerView = nameof( OdooFileTypeManagerView );
	public const string ApplicationSettingsView = nameof( ApplicationSettingsView );
	public const string AppSettings = nameof( AppSettings );
	public const string PipWindow = nameof( PipWindow );
}

[Bindable( true )]
public sealed class GroupByField
{
	public string FieldName { get; set => field = value ?? string.Empty; } = string.Empty;
	public EntrySortDirection SortDirection
	{
		get;
		set => field = EnumPresets.ValidOr( value, EntrySortDirection.Ascending );
	} = EntrySortDirection.Ascending;
}

[Bindable( true )]
public sealed class OdooEntryColumn
{
	public int DisplayIndex { get; set; } = -1;
	public string Header { get; set => field = value ?? string.Empty; } = string.Empty;
	public double Width { get; set; } = 100;
	public bool AutoSize { get; set; }
}

[Bindable( true )]
public sealed class OdooEntryColumnID
{
	public string BindingPath { get; set => field = value ?? string.Empty; } = string.Empty;
	public OdooEntryColumn Column { get; set => field = value ?? new(); } = new();
}

[Bindable( true )]
public sealed class OdooEntryColumns
{
	/// <summary>Entry list row height (36px, 14px text).</summary>
	public double RowHeight { get; set; } = 36;
	public double FontSize { get; set; } = 14;
	public bool GroupingEnabled { get; set; } = true;
	public bool GroupCollapsed { get; set; }
	public GroupByField GroupBy { get; set => field = value ?? DefaultGroupBy(); } = DefaultGroupBy();

	public Dictionary<string, OdooEntryColumnID?> Columns { get; set => field = value ?? DefaultColumns(); } = DefaultColumns();

	private static GroupByField DefaultGroupBy()
		=> new() { FieldName = nameof( EntryRow.Status ), SortDirection = EntrySortDirection.Ascending };

	private static Dictionary<string, OdooEntryColumnID?> DefaultColumns() => new()
	{
		[ nameof( EntryRow.Name ) ] = Column( nameof( EntryRow.Name ), 0, "Name", 200, autoSize: true ),
		[ nameof( EntryRow.Type ) ] = Column( nameof( EntryRow.Type ), 1, "Type", 74 ),
		[ nameof( EntryRow.Size ) ] = Column( nameof( EntryRow.Size ), 2, "Size", 90 ),
		[ nameof( EntryRow.Status ) ] = Column( nameof( EntryRow.Status ), 3, "Status", 70 ),
		[ nameof( EntryRow.Checkout ) ] = Column( nameof( EntryRow.Checkout ), 4, "Checkout", 106 ),
		[ nameof( EntryRow.LocalDate ) ] = Column( nameof( EntryRow.LocalDate ), 5, "Local Date", 180 ),
		[ nameof( EntryRow.RemoteDate ) ] = Column( nameof( EntryRow.RemoteDate ), 6, "Remote Date", 180 ),
	};

	private static OdooEntryColumnID Column( string path, int index, string header, double width = 100, bool autoSize = false )
		=> new() { BindingPath = path, Column = new() { DisplayIndex = index, Header = header, Width = width, AutoSize = autoSize } };
}

public sealed class ColorSettingsData
{
	public ArgbColor White { get; set; } = new( 255, 255, 255, 255 );
	public ArgbColor Black { get; set; } = new( 255, 0, 0, 0 );
	public ArgbColor LightGray { get; set; } = new( 255, 211, 211, 211 );
	public ArgbColor Gray { get; set; } = new( 255, 128, 128, 128 );
	public ArgbColor MustardYellow { get; set; } = new( 255, 150, 150, 0 );
	public ArgbColor DarkGray { get; set; } = new( 255, 64, 64, 64 );
	public ArgbColor DarkRed { get; set; } = new( 255, 139, 0, 0 );
	public ArgbColor DarkBlue { get; set; } = new( 255, 0, 0, 139 );
	public ArgbColor DarkOliveGreen { get; set; } = new( 255, 85, 107, 47 );
	public ArgbColor OrangeEntry { get; set; } = ArgbColor.FromPacked( ColorNames.OrangeBlast );
	public ArgbColor BlueEntry { get; set; } = ArgbColor.FromPacked( ColorNames.BluishWater );
}

public sealed class WindowConfigData
{
	public string Title { get; set => field = value ?? "Window"; } = "Window";
	public Vector4<int> PositionAndSize { get; set; } = ( 0, 0, 900, 620 );
	public bool HasSavedPosition { get; set; }
	public bool HasSavedSize { get; set; }
	public bool IsMaximized { get; set; }
	public WindowKind WindowKind
	{
		get;
		set => field = EnumPresets.ValidOr( value, WindowKind.Overlapped );
	} = WindowKind.Overlapped;
}

public sealed class WindowSettingsData
{
	[JsonPropertyName( "Windows" )]
	public Dictionary<string, WindowConfigData> PresetWindowConfig
	{
		get;
		set => field = SanitizePresets( value );
	} = DefaultPresets();

	private static Dictionary<string, WindowConfigData> SanitizePresets( Dictionary<string, WindowConfigData>? value )
	{
		Dictionary<string, WindowConfigData> defaults = DefaultPresets();
		if( value is null )
			return defaults;

		foreach( string key in value.Where( static kv => kv.Value is null ).Select( static kv => kv.Key ).ToArray() )
			value.Remove( key );
		foreach( var (key, def) in defaults )
			value.TryAdd( key, def );

		foreach( var (key, cfg) in value )
		{
			defaults.TryGetValue( key, out WindowConfigData? fallback );
			if( cfg.PositionAndSize.z <= 0 || cfg.PositionAndSize.w <= 0 )
			{
				int repairedW = cfg.PositionAndSize.z > 0 ? cfg.PositionAndSize.z : ( fallback?.PositionAndSize.z ?? 900 );
				int repairedH = cfg.PositionAndSize.w > 0 ? cfg.PositionAndSize.w : ( fallback?.PositionAndSize.w ?? 620 );
				cfg.PositionAndSize = ( cfg.PositionAndSize.x, cfg.PositionAndSize.y, repairedW, repairedH );
				cfg.HasSavedSize = false;
				cfg.HasSavedPosition = false;
				cfg.IsMaximized = false;
				if( fallback is not null )
					cfg.WindowKind = fallback.WindowKind;
			}
			if( string.IsNullOrWhiteSpace( cfg.Title ) && fallback is not null )
				cfg.Title = fallback.Title;
		}
		return value;
	}

	private static WindowConfigData Preset( string title, int width, int height, bool maximized = false )
		=> new() { Title = title, PositionAndSize = ( 0, 0, width, height ), IsMaximized = maximized };

	private static Dictionary<string, WindowConfigData> DefaultPresets() => new()
	{
		[ WindowPresetKeys.MainWindow ] = Preset( "HackPDM", 1280, 820 ),
		[ WindowPresetKeys.ProfileManager ] = Preset( "Profile Manager", 1000, 600 ),
		[ WindowPresetKeys.OdooSettings ] = Preset( "Odoo Settings", 660, 560 ),
		[ WindowPresetKeys.OdooSettingsView ] = Preset( "Odoo Settings", 660, 560 ),
		[ WindowPresetKeys.HackSettings ] = Preset( "Hack Settings", 620, 340 ),
		[ WindowPresetKeys.HackSettingsView ] = Preset( "Hack Settings", 620, 340 ),
		[ WindowPresetKeys.ConfigSettings ] = Preset( "Configuration Settings", 1000, 900 ),
		[ WindowPresetKeys.HackFileManager ] = Preset( "Hack File Manager", 1480, 880, maximized: true ),
		[ WindowPresetKeys.DependencyGraph ] = Preset( "Dependency Graph", 1480, 880, maximized: true ),
		[ WindowPresetKeys.NotLoggedIn ] = Preset( "Not Logged In", 900, 560 ),
		[ WindowPresetKeys.MessageBox ] = Preset( "Info", 520, 280 ),
		[ WindowPresetKeys.StatusDialogView ] = Preset( "Status", 1180, 700 ),
		[ WindowPresetKeys.StatusDialogViewMinimal ] = Preset( "Status", 920, 170 ),
		[ WindowPresetKeys.SearchOdooView ] = Preset( "Search Files", 1160, 760 ),
		[ WindowPresetKeys.SearchOdooViewMinimal ] = Preset( "Search Files", 980, 320 ),
		[ WindowPresetKeys.OdooFileTypeManagerView ] = Preset( "File Types & Filters", 960, 660 ),
		[ WindowPresetKeys.ApplicationSettingsView ] = Preset( "Settings", 1280, 820 ),
		[ WindowPresetKeys.AppSettings ] = Preset( "Settings", 1280, 820 ),
		[ WindowPresetKeys.PipWindow ] = Preset( "Preview", 420, 320 ),
	};
}

/// <summary>Saved docking and pane sizing configuration for file manager and graph workspaces.</summary>
public sealed class WorkspaceLayoutSettings
{
	public bool ShowFoldersPane { get; set; } = true;
	public FolderDockSide FoldersDock
	{
		get;
		set => field = EnumPresets.ValidOr( value, FolderDockSide.Left );
	} = FolderDockSide.Left;
	public double FoldersPaneWidth { get; set; } = 278;

	public bool ShowDetailsPane { get; set; } = true;
	public DetailsDockPosition DetailsDock
	{
		get;
		set => field = EnumPresets.ValidOr( value, DetailsDockPosition.Bottom );
	} = DetailsDockPosition.Bottom;
	public double DetailsPaneHeight { get; set; } = 250;
	public double DetailsRightWidth { get; set; } = 460;

	public bool ShowPreviewPane { get; set; } = true;
	public PreviewDockPlacement PreviewPlacement
	{
		get;
		set => field = EnumPresets.ValidOr( value, PreviewDockPlacement.AfterDetails );
	} = PreviewDockPlacement.AfterDetails;
	public double PreviewPaneSize { get; set; } = 264;

	public bool ShowGraphFoldersPane { get; set; } = true;
	public bool ShowGraphFilesPane { get; set; } = true;
	public double GraphFoldersWidth { get; set; } = 264;
	public double GraphFilesWidth { get; set; } = 260;
	/// <summary>Dependency graph cutoffs (0 = no limit): steps from the selected files, files under each file, and side-branch length off the main trunk.</summary>
	public int GraphMaxDepth { get; set => field = Math.Clamp( value, 0, 99 ); }
	public int GraphMaxBreadth { get; set => field = Math.Clamp( value, 0, 999 ); }
	public int GraphMaxBranchDepth { get; set => field = Math.Clamp( value, 0, 99 ); }

	public FolderDockSide SearchDock
	{
		get;
		set => field = EnumPresets.ValidOr( value, FolderDockSide.Right );
	} = FolderDockSide.Right;
	public double SearchDrawerWidth { get; set; } = 460;
	public double StatusDrawerHeight { get; set; } = 280;
	public double StatusTopSplitRatio
	{
		get;
		set => field = ClampSplitRatio( value, 0.6 );
	} = 0.6;
	public double StatusLeftSplitRatio
	{
		get;
		set => field = ClampSplitRatio( value, 0.5 );
	} = 0.5;
	public bool SearchMinimalMode { get; set; }
	public bool StatusMinimalMode { get; set; }

	private static double ClampSplitRatio( double value, double fallback )
		=> double.IsFinite( value ) ? Math.Clamp( value, 0.2, 0.8 ) : fallback;

	public void ApplyPreset( WorkspaceLayoutPreset preset )
	{
		switch( preset )
		{
			case WorkspaceLayoutPreset.Balanced or WorkspaceLayoutPreset.RightSidebar:
				ShowFoldersPane = true;
				FoldersDock = preset == WorkspaceLayoutPreset.RightSidebar ? FolderDockSide.Right : FolderDockSide.Left;
				FoldersPaneWidth = 278;
				ShowDetailsPane = true;
				DetailsDock = DetailsDockPosition.Bottom;
				DetailsPaneHeight = 250;
				ShowPreviewPane = true;
				PreviewPlacement = PreviewDockPlacement.AfterDetails;
				PreviewPaneSize = 264;
				break;
			case WorkspaceLayoutPreset.RightInspector:
				( ShowFoldersPane, FoldersDock, FoldersPaneWidth ) = ( true, FolderDockSide.Left, 256 );
				( ShowDetailsPane, DetailsDock, DetailsRightWidth ) = ( true, DetailsDockPosition.Right, 460 );
				( ShowPreviewPane, PreviewPlacement, PreviewPaneSize ) = ( true, PreviewDockPlacement.BeforeDetails, 220 );
				break;
			case WorkspaceLayoutPreset.FocusEntries:
				ShowFoldersPane = false;
				( ShowDetailsPane, DetailsDock, DetailsPaneHeight ) = ( true, DetailsDockPosition.Bottom, 220 );
				ShowPreviewPane = false;
				break;
		}
	}
}

/// <summary>Settings → Accessibility → Text size presets spanning ExtraSmall (slider minimums) to ExtraLarge (slider maximums).</summary>
[JsonConverter( typeof( TextSizeJsonConverter ) )]
public enum TextSize { ExtraSmall, Small, Medium, Large, ExtraLarge }

internal sealed class TextSizeJsonConverter() : SafeEnumJsonConverter<TextSize>( TextSize.Medium );

/// <summary>Selectable UI typefaces (Inter is the default).</summary>
[JsonConverter( typeof( UiFontFamilyJsonConverter ) )]
public enum UiFontFamily { Inter, Barlow, OpenSans, SegoeUi, IbmPlexSans }

internal sealed class UiFontFamilyJsonConverter() : SafeEnumJsonConverter<UiFontFamily>( UiFontFamily.Inter );

/// <summary>Preset values for the six typography and density sliders.</summary>
public readonly record struct TypographyPreset(
	double ListFont, double ChromeFont, double RowHeight, double TreeRowHeight, double CellPadX, double Tracking );

/// <summary>Reading aids and typography controls from Settings → Accessibility; all apply live.</summary>
public sealed class AccessibilitySettings
{
	public const double DefaultListFont = 14;
	public const double DefaultChromeFont = 14;
	public const double DefaultRowHeight = 36;
	public const double DefaultTreeRowHeight = 32;
	public const double MinListFont = 9, MaxListFont = 18;
	public const double MinChromeFont = 10, MaxChromeFont = 18;
	public const double MinRowHeight = 18, MaxRowHeight = 50;
	public const double MinTreeRowHeight = 18, MaxTreeRowHeight = 45;
	public const double MinCellPadX = 2, MaxCellPadX = 12;
	public const double MinTracking = -0.02, MaxTracking = 0.05;

	/// <summary>Pixels a row grows by with <see cref="ComfortableRowSpacing"/> on.</summary>
	public const double ComfortableRowExtra = 8;

	public static readonly (UiFontFamily Value, string DisplayName)[] FontChoices =
	[
		( UiFontFamily.Inter, "Inter" ),
		( UiFontFamily.Barlow, "Barlow" ),
		( UiFontFamily.OpenSans, "Open Sans" ),
		( UiFontFamily.SegoeUi, "Segoe UI" ),
		( UiFontFamily.IbmPlexSans, "IBM Plex Sans" ),
	];

	/// <summary>Secondary text, icons and outlines drawn in stronger colors (sizes and layout unchanged).</summary>
	public bool HighContrastText { get; set; }

	/// <summary>Taller rows in the folder tree, entry lists and tables (<see cref="ComfortableRowExtra"/> more each).</summary>
	public bool ComfortableRowSpacing { get; set; }

	public UiFontFamily FontFamily
	{
		get;
		set => field = EnumPresets.ValidOr( value, UiFontFamily.Inter );
	} = UiFontFamily.Inter;

	public TextSize TextSize
	{
		get;
		set => field = EnumPresets.ValidOr( value, TextSize.Medium );
	} = TextSize.Medium;

	public double? ListFontSize { get; set => field = ClampOpt( value, MinListFont, MaxListFont ); }
	public double? ChromeFontSize { get; set => field = ClampOpt( value, MinChromeFont, MaxChromeFont ); }
	public double? RowHeightOverride { get; set => field = ClampOpt( value, MinRowHeight, MaxRowHeight ); }
	public double? TreeRowHeight { get; set => field = ClampOpt( value, MinTreeRowHeight, MaxTreeRowHeight ); }
	public double? CellPadX { get; set => field = ClampOpt( value, MinCellPadX, MaxCellPadX ); }
	public double? Tracking { get; set => field = ClampOpt( value, MinTracking, MaxTracking ); }

	public static TypographyPreset PresetFor( TextSize size ) => size switch
	{
		TextSize.ExtraSmall => new( MinListFont, MinChromeFont, MinRowHeight, MinTreeRowHeight, MinCellPadX, 0.015 ),
		TextSize.Small      => new( 11.0, 11.5, 24, 22, 4, 0.005 ),
		TextSize.Large      => new( 16.0, 16.0, 43, 38, 9, 0.0 ),
		TextSize.ExtraLarge => new( MaxListFont, MaxChromeFont, MaxRowHeight, MaxTreeRowHeight, MaxCellPadX, 0.0 ),
		_                   => new( DefaultListFont, DefaultChromeFont, DefaultRowHeight, DefaultTreeRowHeight, 6, 0.0 ),
	};

	public static double TextScaleFor( TextSize size ) => size switch
	{
		TextSize.Large => 1.25,
		TextSize.ExtraLarge => 1.5,
		_ => 1.0,
	};

	public static double ListFontDeltaFor( TextSize size ) => PresetFor( size ).ListFont - DefaultListFont;

	public static double RowScaleFor( TextSize size ) => PresetFor( size ).RowHeight / DefaultRowHeight;

	public void ApplyPreset( TextSize size )
	{
		TextSize = size;
		ListFontSize = ChromeFontSize = RowHeightOverride = TreeRowHeight = CellPadX = Tracking = null;
	}

	[JsonIgnore] public double TextScale => TextScaleFor( TextSize );
	[JsonIgnore] public double ListFontDelta => EffectiveListFontSize - DefaultListFont;
	[JsonIgnore] public double EffectiveListFontSize => ListFontSize ?? PresetFor( TextSize ).ListFont;
	[JsonIgnore] public double EffectiveChromeFontSize => ChromeFontSize ?? PresetFor( TextSize ).ChromeFont;
	[JsonIgnore] public double EffectiveRowHeight => RowHeightOverride ?? PresetFor( TextSize ).RowHeight;
	[JsonIgnore] public double EffectiveTreeRowHeight => TreeRowHeight ?? PresetFor( TextSize ).TreeRowHeight;
	[JsonIgnore] public double EffectiveCellPadX => CellPadX ?? PresetFor( TextSize ).CellPadX;
	[JsonIgnore] public double EffectiveTracking => Tracking ?? PresetFor( TextSize ).Tracking;
	[JsonIgnore] public int CharacterSpacing => (int)Math.Round( EffectiveTracking * 1000.0 );
	[JsonIgnore] public double ColumnScale => Math.Clamp( EffectiveListFontSize / DefaultListFont, 0.72, 1.35 );
	[JsonIgnore] public bool HasCustomOverrides
		=> ListFontSize is not null || ChromeFontSize is not null || RowHeightOverride is not null
		|| TreeRowHeight is not null || CellPadX is not null || Tracking is not null;

	/// <summary>A table or list row's height for its normal (Medium, not comfortable) base height under current settings.</summary>
	public double RowHeight( double baseHeight )
		=> Math.Round( baseHeight * ( EffectiveRowHeight / DefaultRowHeight ) ) + ( ComfortableRowSpacing ? ComfortableRowExtra : 0 );

	/// <summary>Effective folder tree row height including optional comfortable spacing.</summary>
	public double EffectiveTreeHeight()
		=> Math.Round( EffectiveTreeRowHeight ) + ( ComfortableRowSpacing ? ComfortableRowExtra : 0 );

	private static double? ClampOpt( double? value, double min, double max )
		=> value is double v && double.IsFinite( v ) ? Math.Clamp( v, min, max ) : null;
}

[JsonSourceGenerationOptions(
	PropertyNameCaseInsensitive = true,
	Converters = [ typeof( ArgbColorJsonConverter ), typeof( Vector4IntJsonConverter ) ] )]
[JsonSerializable( typeof( AppUiConfig ) )]
[JsonSerializable( typeof( WindowSettingsData ) )]
[JsonSerializable( typeof( WindowConfigData ) )]
[JsonSerializable( typeof( ColorSettingsData ) )]
[JsonSerializable( typeof( OdooEntryColumns ) )]
[JsonSerializable( typeof( OdooEntryColumnID ) )]
[JsonSerializable( typeof( OdooEntryColumn ) )]
[JsonSerializable( typeof( GroupByField ) )]
[JsonSerializable( typeof( ThemeSettings ) )]
[JsonSerializable( typeof( WorkspaceLayoutSettings ) )]
[JsonSerializable( typeof( AccessibilitySettings ) )]
internal sealed partial class AppUiConfigJsonContext : JsonSerializerContext;

/// <summary>Unified UI settings section persisted inside <c>settings.json</c> under <c>UiConfig</c>.</summary>
public sealed class AppUiConfig
{
	public static JsonSerializerOptions JsonOptions => AppUiConfigJsonContext.Default.Options;

	[JsonIgnore]
	public bool IsLoadedFromFile { get; set; }

	[JsonPropertyName( "WindowSettings" )]
	public WindowSettingsData Win { get; set => field = value ?? new(); } = new();

	[JsonPropertyName( "OdooEntryColors" )]
	public ColorSettingsData EColors { get; set => field = value ?? new(); } = new();

	[JsonPropertyName( "ColumnSettings" )]
	public OdooEntryColumns ColumnsSettings { get; set => field = value ?? new(); } = new();

	[JsonPropertyName( nameof( Theme ) )]
	public ThemeSettings Theme { get; set => field = value ?? new(); } = new();

	[JsonPropertyName( nameof( WorkspaceLayout ) )]
	public WorkspaceLayoutSettings WorkspaceLayout { get; set => field = value ?? new(); } = new();

	[JsonPropertyName( nameof( Accessibility ) )]
	public AccessibilitySettings Accessibility { get; set => field = value ?? new(); } = new();
}
