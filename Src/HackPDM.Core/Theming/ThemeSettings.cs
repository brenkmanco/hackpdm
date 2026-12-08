using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HackPDM.Core.Theming;

/// <summary>
/// Zero-reflection JSON converter for enums that validates <see cref="Enum.IsDefined{TEnum}(TEnum)"/>
/// on both names and numeric values, falling back cleanly when a saved value is out of range or unknown.
/// </summary>
public class SafeEnumJsonConverter<TEnum>( TEnum fallback = default ) : JsonConverter<TEnum>
	where TEnum : struct, Enum
{
	public SafeEnumJsonConverter() : this( default ) { }

	internal static bool TryRead( ref Utf8JsonReader reader, out TEnum value )
	{
		value = default;
		if( reader.TokenType == JsonTokenType.String )
			return EnumPresets.TryParseName( reader.GetString(), ignoreCase: true, out value );
		if( reader.TokenType == JsonTokenType.Number )
			return reader.TryGetInt64( out long num )
				&& Enum.TryParse( num.ToString( CultureInfo.InvariantCulture ), out value )
				&& Enum.IsDefined( value );
		reader.Skip();
		return false;
	}

	public override TEnum Read( ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options )
		=> TryRead( ref reader, out TEnum parsed ) ? parsed : fallback;

	public override void Write( Utf8JsonWriter writer, TEnum value, JsonSerializerOptions options )
		=> writer.WriteStringValue( Enum.GetName( value ) ?? Enum.GetName( fallback ) );
}

internal sealed class FormNameJsonConverter() : SafeEnumJsonConverter<FormName>( FormName.Default );

internal sealed class NullableSafeEnumJsonConverter<TEnum> : JsonConverter<TEnum?>
	where TEnum : struct, Enum
{
	public override TEnum? Read( ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options )
		=> reader.TokenType != JsonTokenType.Null && SafeEnumJsonConverter<TEnum>.TryRead( ref reader, out TEnum parsed ) ? parsed : null;

	public override void Write( Utf8JsonWriter writer, TEnum? value, JsonSerializerOptions options )
	{
		if( value is { } defined && Enum.IsDefined( defined ) )
			writer.WriteStringValue( Enum.GetName( defined ) );
		else
			writer.WriteNullValue();
	}
}

/// <summary>Contract for presets keyed by an enum value so lookup and parsing share one zero-reflection generic helper.</summary>
public interface INamedPreset<out TEnum> where TEnum : struct, Enum
{
	TEnum Name { get; }
}

/// <summary>Shared O(1) enum-indexed preset lookup and strict enum name parsing.</summary>
public static class EnumPresets
{
	/// <summary>Looks up a preset by its enum key in O(1) when ordered by enum value, falling back to a linear scan.</summary>
	public static TItem Find<TEnum, TItem>( IReadOnlyList<TItem> items, TEnum key, string kind )
		where TEnum : struct, Enum
		where TItem : INamedPreset<TEnum>
	{
		int idx = Unsafe.SizeOf<TEnum>() == sizeof( int ) ? Unsafe.As<TEnum, int>( ref key ) : -1;
		if( (uint)idx < (uint)items.Count && EqualityComparer<TEnum>.Default.Equals( items[ idx ].Name, key ) )
			return items[ idx ];
		for( int i = 0; i < items.Count; i++ )
		{
			if( EqualityComparer<TEnum>.Default.Equals( items[ i ].Name, key ) )
				return items[ i ];
		}
		throw new InvalidOperationException( $"Unknown {kind} '{key}'." );
	}

	/// <summary>Looks up a preset by its enum key, falling back to <paramref name="fallback"/> when undefined.</summary>
	public static TItem FindOrDefault<TEnum, TItem>( IReadOnlyList<TItem> items, TEnum key, TEnum fallback, string kind )
		where TEnum : struct, Enum
		where TItem : INamedPreset<TEnum>
		=> Find( items, ValidOr( key, fallback ), kind );

	/// <summary>Returns <paramref name="value"/> when defined in <typeparamref name="TEnum"/>, else <paramref name="fallback"/>.</summary>
	public static TEnum ValidOr<TEnum>( TEnum value, TEnum fallback ) where TEnum : struct, Enum
		=> Enum.IsDefined( value ) ? value : fallback;

	/// <summary>Parses a non-numeric enum name into a defined value.</summary>
	internal static bool TryParseName<TEnum>( string? text, bool ignoreCase, out TEnum value ) where TEnum : struct, Enum
	{
		value = default;
		return !string.IsNullOrWhiteSpace( text )
			&& !long.TryParse( text, NumberStyles.Integer, CultureInfo.InvariantCulture, out _ )
			&& Enum.TryParse( text, ignoreCase, out value )
			&& Enum.IsDefined( value );
	}

	/// <summary>Parses a saved enum name strictly (rejecting numeric values); unknown or missing names give <paramref name="fallback"/>.</summary>
	public static TEnum Parse<TEnum>( string? text, TEnum fallback ) where TEnum : struct, Enum
		=> TryParseName( text, ignoreCase: false, out TEnum value ) ? value : fallback;
}

/// <summary>Which base theme the app uses.</summary>
[JsonConverter( typeof( SafeEnumJsonConverter<AppThemeMode> ) )]
public enum AppThemeMode
{
	/// <summary>Follow the operating system's light/dark setting.</summary>
	System,
	Light,
	Dark,
}

/// <summary>
/// The saved theme: the base mode plus per-color overrides for each base theme. Stored in
/// AppConfig.json under "Theme" and applied at startup.
/// </summary>
public sealed class ThemeSettings
{
	/// <summary>
	/// The base light/dark theme. With no <see cref="Palette"/>, <see cref="AppThemeMode.System"/> (the default) follows
	/// the operating system's light/dark setting; Light and Dark come from settings saved before the presets.
	/// </summary>
	public AppThemeMode Mode
	{
		get;
		set => field = EnumPresets.ValidOr( value, AppThemeMode.System );
	} = AppThemeMode.System;

	/// <summary>The color preset the user chose; null to follow <see cref="Mode"/> (by default the system setting).</summary>
	[JsonConverter( typeof( NullableSafeEnumJsonConverter<PaletteName> ) )]
	public PaletteName? Palette
	{
		get;
		set => field = value is { } p && Enum.IsDefined( p ) ? p : null;
	}

	/// <summary>The shape preset.</summary>
	[JsonConverter( typeof( FormNameJsonConverter ) )]
	public FormName Form
	{
		get;
		set => field = EnumPresets.ValidOr( value, FormName.Default );
	} = FormName.Default;

	/// <summary>Whether folder trees draw branching guide lines connecting parent and child folders.</summary>
	public bool ShowTreeBranchLines { get; set; } = true;

	/// <summary>True when no preset is chosen and the theme follows the system's light/dark setting.</summary>
	[JsonIgnore]
	public bool FollowsSystem => Palette is null && Mode == AppThemeMode.System;

	/// <summary>
	/// The color preset in use: <see cref="Palette"/> when one is chosen; otherwise Light or Dark from <see cref="Mode"/>,
	/// and for <see cref="AppThemeMode.System"/> the one matching the system setting.
	/// </summary>
	/// <param name="systemIsDark">Whether the operating system is in dark mode.</param>
	public PaletteName ResolvePalette( bool systemIsDark ) => Palette is { } p && Enum.IsDefined( p )
		? p
		: Mode switch
		{
			AppThemeMode.Light => PaletteName.Light,
			AppThemeMode.Dark => PaletteName.Dark,
			_ => systemIsDark ? PaletteName.Dark : PaletteName.Light,
		};

	/// <summary>Material color role → color as "#AARRGGBB", used while the light theme is active.</summary>
	public Dictionary<string, string> Light { get; set => field = value ?? []; } = [];

	/// <summary>Material color role → color as "#AARRGGBB", used while the dark theme is active.</summary>
	public Dictionary<string, string> Dark { get; set => field = value ?? []; } = [];

	/// <summary>Picks the color overrides for one base theme.</summary>
	/// <param name="dark">Whether the dark theme is active.</param>
	/// <returns>The live <see cref="Dark"/> or <see cref="Light"/> dictionary (not a copy), so changes to it are saved with the settings.</returns>
	public Dictionary<string, string> OverridesFor( bool dark ) => dark ? Dark : Light;
}

/// <summary>An ARGB color without any UI dependency, with "#AARRGGBB" / "#RRGGBB" parsing.</summary>
public readonly record struct ArgbColor( byte A, byte R, byte G, byte B )
{
	public static ArgbColor FromPacked( uint argb )
		=> new( (byte)( argb >> 24 ), (byte)( argb >> 16 ), (byte)( argb >> 8 ), (byte)argb );

	public override string ToString() => $"#{A:X2}{R:X2}{G:X2}{B:X2}";

	/// <summary>Parses a hex color such as "#AARRGGBB" or "#RRGGBB"; one leading "#" and surrounding spaces are optional.</summary>
	/// <param name="text">The text to parse.</param>
	/// <param name="color">The parsed color, fully opaque when no alpha was given; <see langword="default"/> when parsing fails.</param>
	/// <returns><see langword="true"/> when <paramref name="text"/> held 6 or 8 hex digits.</returns>
	public static bool TryParse( [NotNullWhen( true )] string? text, out ArgbColor color )
	{
		color = default;
		if( string.IsNullOrWhiteSpace( text ) )
			return false;
		ReadOnlySpan<char> hex = text.AsSpan().Trim();
		if( hex.Length > 0 && hex[ 0 ] == '#' )
			hex = hex[ 1.. ];
		if( hex.Length is not ( 6 or 8 ) || !uint.TryParse( hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint value ) )
			return false;
		if( hex.Length == 6 )
			value |= 0xFF000000;
		color = FromPacked( value );
		return true;
	}
}

/// <summary>One theme color the user can change.</summary>
/// <param name="Key">The Material color role (<see cref="MaterialRoles"/>), e.g. "Primary" or "SurfaceContainerLow".</param>
/// <param name="Label">Name shown in the editor.</param>
/// <param name="Group">Section in the editor.</param>
/// <param name="Description">What the color is used for.</param>
[Bindable( true )]
public sealed record ThemeColorKey( string Key, string Label, string Group, string Description );

/// <summary>
/// The theme colors exposed in the editor: the Material color roles. Changing one recolors every control that uses it,
/// and the Windows (Fluent) brushes derived from it (<see cref="MaterialRoles.FluentBrushes"/>).
/// </summary>
public static class ThemeColorCatalog
{
	public static IReadOnlyList<ThemeColorKey> All => MaterialRoles.All;
}
