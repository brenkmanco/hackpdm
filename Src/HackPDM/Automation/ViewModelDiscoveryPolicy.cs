using System;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Reflection;

namespace HackPDM.Automation;

/// <summary>
/// Pure-C# view-model discovery helpers: caches <c>ViewModel</c> property metadata and prunes heavy
/// virtualizing/leaf control subtrees so <see cref="ViewModelAutomation.Discover"/> never reflects
/// over thousands of list/table/tree cells on the UI thread.
/// </summary>
internal static class ViewModelDiscoveryPolicy
{
	private static readonly ConcurrentDictionary<Type, PropertyInfo?> ViewModelProperties = new();

	public static PropertyInfo? GetViewModelProperty( Type type )
		=> ViewModelProperties.GetOrAdd( type, static t =>
		{
			if( t.GetProperty( "ViewModel", BindingFlags.Public | BindingFlags.Instance ) is { } prop
				&& prop.GetIndexParameters().Length == 0
				&& typeof( INotifyPropertyChanged ).IsAssignableFrom( prop.PropertyType ) )
				return prop;
			return null;
		} );

	public static bool ShouldSkipSubtreeByTypeHierarchy( Type type )
	{
		for( Type? cur = type; cur is not null && cur != typeof( object ); cur = cur.BaseType )
		{
			string name = cur.Name;
			if( name is "ItemsControl"
				or "TabView"
				or "NodeGraphView"
				or "TextBlock"
				or "RichTextBlock"
				or "Image"
				or "Shape"
				or "ButtonBase"
				or "TextBox"
				or "PasswordBox"
				or "NumberBox"
				or "ToggleSwitch"
				or "ProgressBar"
				or "ProgressRing"
				or "ScrollBar"
				or "NavigationViewItemBase"
				or "NavRailItem"
				or "PaneSplitter"
				or "FolderIcon"
				or "TreeBranchGuides"
				or "IconElement" )
				return true;
		}
		return false;
	}
}
