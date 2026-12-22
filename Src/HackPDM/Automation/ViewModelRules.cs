using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Reflection;

using HackPDM.Core.Automation;

namespace HackPDM.Automation;

/// <summary>
/// Pure-C# view-model discovery rules: caches <c>ViewModel</c> property metadata and prunes heavy
/// virtualizing/leaf control subtrees so <see cref="ViewModelAutomation.Discover"/> stays fast.
/// </summary>
internal static class ViewModelRules
{
	public const string RedactedValue = AutomationJson.RedactedValue;

	private static readonly ConcurrentDictionary<Type, PropertyInfo?> ViewModelProperties = new();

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
		=> AutomationJson.IsSensitive( property );

	public static bool IsSensitivePropertyName( string? propertyName )
		=> AutomationJson.IsSensitivePropertyName( propertyName );
}