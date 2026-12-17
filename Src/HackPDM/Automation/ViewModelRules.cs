using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Reflection;

namespace HackPDM.Automation;

/// <summary>
/// Pure-C# view-model discovery rules: caches <c>ViewModel</c> property metadata and prunes heavy
/// virtualizing/leaf control subtrees so <see cref="ViewModelAutomation.Discover"/> stays fast.
/// </summary>
internal static class ViewModelRules
{
	public const string RedactedValue = "[REDACTED]";

	private static readonly ConcurrentDictionary<Type, PropertyInfo?> ViewModelProperties = new();

	private static readonly HashSet<string> s_sensitiveTokens = new( StringComparer.OrdinalIgnoreCase )
	{
		"pass",
		"password",
		"passwd",
		"pwd",
		"passphrase",
		"secret",
		"token",
		"apikey",
		"swdocmgrkey",
		"licensekey",
		"privatekey",
		"secretkey",
		"accesskey",
		"authkey",
		"signingkey",
		"encryptionkey",
		"masterkey",
		"sessionkey",
		"authorization",
		"cookie",
		"odoopass",
		"adminpasswd",
	};

	private static readonly HashSet<string> s_sensitiveKeyPrefixes = new( StringComparer.OrdinalIgnoreCase )
	{
		"api",
		"license",
		"sw",
		"doc",
		"mgr",
		"docmgr",
		"swdocmgr",
		"private",
		"secret",
		"access",
		"auth",
		"signing",
		"encrypt",
		"encryption",
		"master",
		"session",
		"client",
		"bearer",
		"token",
		"pass",
		"password",
		"credential",
		"odoo",
	};

	private static readonly HashSet<string> SkippedTypeNames = new( StringComparer.Ordinal )
	{
		"ItemsControl", "TabView", "NodeGraphView", "TextBlock", "RichTextBlock", "Image", "Shape",
		"ButtonBase", "TextBox", "PasswordBox", "NumberBox", "ToggleSwitch", "ProgressBar", "ProgressRing",
		"ScrollBar", "NavigationViewItemBase", "NavRailItem", "PaneSplitter", "FolderIcon", "TreeBranchGuides",
		"IconElement",
	};

	public static PropertyInfo? GetViewModelProperty( Type type )
		=> ViewModelProperties.GetOrAdd( type, static t =>
			t.GetProperty( "ViewModel", BindingFlags.Public | BindingFlags.Instance ) is { } prop
			&& prop.GetIndexParameters().Length == 0
			&& typeof( INotifyPropertyChanged ).IsAssignableFrom( prop.PropertyType )
				? prop
				: null );

	public static bool ShouldSkipSubtreeByTypeHierarchy( Type type )
	{
		for( Type? cur = type; cur is not null && cur != typeof( object ); cur = cur.BaseType ) {
			if( SkippedTypeNames.Contains( cur.Name ) ) {
				return true;
			}
		}
		return false;
	}

	public static bool IsSensitiveProperty( PropertyInfo property )
	{
		ArgumentNullException.ThrowIfNull( property );
		Type underlying = Nullable.GetUnderlyingType( property.PropertyType ) ?? property.PropertyType;
		return underlying != typeof( bool ) && IsSensitivePropertyName( property.Name );
	}

	public static bool IsSensitivePropertyName( string? propertyName )
	{
		if( string.IsNullOrWhiteSpace( propertyName ) ) {
			return false;
		}

		HashSet<string>.AlternateLookup<ReadOnlySpan<char>> tokenLookup =
			s_sensitiveTokens.GetAlternateLookup<ReadOnlySpan<char>>();
		HashSet<string>.AlternateLookup<ReadOnlySpan<char>> keyPrefixLookup =
			s_sensitiveKeyPrefixes.GetAlternateLookup<ReadOnlySpan<char>>();
		ReadOnlySpan<char> span = propertyName.AsSpan();
		ReadOnlySpan<char> prev = default;
		int index = 0;

		while( index < span.Length ) {
			while( index < span.Length && !char.IsLetterOrDigit( span[ index ] ) ) {
				index++;
			}
			if( index >= span.Length ) {
				break;
			}

			int start = index++;
			while( index < span.Length && char.IsLetterOrDigit( span[ index ] ) && !IsTokenBoundary( span, index ) ) {
				index++;
			}

			ReadOnlySpan<char> token = span[ start..index ];
			if( tokenLookup.Contains( token ) ) {
				return true;
			}
			if( token.Equals( "key", StringComparison.OrdinalIgnoreCase )
				&& !prev.IsEmpty
				&& keyPrefixLookup.Contains( prev ) ) {
				return true;
			}

			prev = token;
		}

		return false;
	}

	private static bool IsTokenBoundary( ReadOnlySpan<char> text, int index )
	{
		char prev = text[ index - 1 ];
		char curr = text[ index ];
		if( ( char.IsLower( prev ) && char.IsUpper( curr ) )
			|| ( char.IsDigit( prev ) && char.IsLetter( curr ) )
			|| ( char.IsLetter( prev ) && char.IsDigit( curr ) ) ) {
			return true;
		}
		return char.IsUpper( prev )
			&& char.IsUpper( curr )
			&& index + 1 < text.Length
			&& char.IsLower( text[ index + 1 ] );
	}
}