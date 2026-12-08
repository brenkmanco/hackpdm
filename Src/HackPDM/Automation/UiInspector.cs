using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Automation;
using HackPDM.Core.Services;
using HackPDM.Infrastructure;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

using Windows.Foundation;
using Windows.Storage.Streams;

namespace HackPDM.Automation;

/// <summary>Which elements a snapshot or search covers.</summary>
internal sealed record UiQuery(
	int? WindowId = null,
	string? RootId = null,
	bool InteractiveOnly = true,
	bool IncludeHidden = false,
	bool IncludeText = true,
	int MaxDepth = 64,
	int MaxNodes = 1500,
	string? Name = null,
	string? Type = null,
	string? Text = null,
	string? AutomationId = null );

/// <summary>
/// Reads and drives the live visual tree for automation: stable element ids, flat or nested snapshots, selector
/// search, and actions (invoke, toggle, set text/value, select, expand, focus, scroll into view) through automation
/// peers where possible. All members must run on the UI thread unless noted otherwise.
/// </summary>
internal static partial class UiInspector
{
	private static readonly ConditionalWeakTable<DependencyObject, string> Ids = new();
	private static readonly Dictionary<string, WeakReference<DependencyObject>> ById = [];
	private static readonly Lock IdGate = new();
	private static int _nextId;

	private static readonly string[] LabelProperties = [ "Label", "Header", "PlaceholderText", "Title" ];

	// ------------------------------------------------------------------ ids

	public static string IdOf( DependencyObject element )
	{
		lock( IdGate )
		{
			if( Ids.TryGetValue( element, out string? existing ) )
				return existing;
			string id = $"e{++_nextId}";
			Ids.Add( element, id );
			ById[ id ] = new WeakReference<DependencyObject>( element );
			if( ById.Count > 50_000 )
			{
				foreach( string dead in ById.Where( kv => !kv.Value.TryGetTarget( out _ ) ).Select( kv => kv.Key ).ToList() )
					ById.Remove( dead );
			}
			return id;
		}
	}

	public static FrameworkElement Resolve( string id )
	{
		lock( IdGate )
		{
			if( ById.TryGetValue( id, out WeakReference<DependencyObject>? weak ) && weak.TryGetTarget( out DependencyObject? element ) && element is FrameworkElement fe )
				return fe;
		}
		throw new AutomationException( AutomationErrorCodes.NotFound, $"element '{id}' is gone or unknown; take a new ui.snapshot or use ui.find" );
	}

	// ------------------------------------------------------------------ roots

	public static IEnumerable<(int WindowId, Window Window, UIElement Root)> Roots( int? windowId )
	{
		foreach( var (id, window) in AutomationWindows.All )
		{
			if( windowId is int w && w != id )
				continue;
			if( window.Content is UIElement root )
				yield return ( id, window, root );
		}
	}

	private static IEnumerable<DependencyObject> ChildrenOf( DependencyObject parent )
	{
		int count;
		try { count = VisualTreeHelper.GetChildrenCount( parent ); }
		catch { yield break; }
		for( int i = 0; i < count; i++ )
		{
			DependencyObject? child = null;
			try { child = VisualTreeHelper.GetChild( parent, i ); }
			catch { }
			if( child is not null )
				yield return child;
		}
	}

	/// <summary>Root plus the open popups (flyouts, context menus, combo box drop-downs) of its XamlRoot.</summary>
	private static IEnumerable<UIElement> RootsWithPopups( UIElement root )
	{
		yield return root;
		IReadOnlyList<Popup> popups = [];
		try
		{
			if( root.XamlRoot is { } xamlRoot )
				popups = VisualTreeHelper.GetOpenPopupsForXamlRoot( xamlRoot );
		}
		catch { }
		foreach( Popup popup in popups )
		{
			if( popup.Child is UIElement child )
				yield return child;
		}
	}

	private static IEnumerable<UIElement> TargetSubtrees( UIElement windowRoot, string? rootId )
	{
		UIElement start = rootId is { } id ? Resolve( id ) : windowRoot;
		return rootId is null ? RootsWithPopups( start ) : [ start ];
	}

	private static bool IsCompositeControl( DependencyObject node )
		=> node is TextBox or PasswordBox or ComboBox or ButtonBase or ToggleSwitch or NumberBox or Slider or AutoSuggestBox;

	private static bool ShouldIncludeInSnapshot( FrameworkElement fe, UiQuery q, IReadOnlyList<string> actions )
		=> !q.InteractiveOnly || actions.Count > 0 || ( q.IncludeText && fe is TextBlock { Text.Length: > 0 } ) || IsLandmark( fe );

	private static JsonObject? CollapseWrapper( string typeName, JsonArray children )
		=> children.Count switch
		{
			0 => null,
			1 => children[ 0 ]!.DeepClone() as JsonObject,
			_ => new JsonObject { [ "type" ] = typeName, [ "children" ] = children },
		};

	// ------------------------------------------------------------------ snapshot / find

	public static JsonObject Snapshot( UiQuery query, bool nested )
	{
		JsonArray windows = [];
		int budget = query.MaxNodes;
		foreach( var (windowId, window, root) in Roots( query.WindowId ) )
		{
			JsonObject win = DescribeWindow( windowId, window );
			JsonArray list = [];
			foreach( UIElement r in TargetSubtrees( root, query.RootId ) )
			{
				if( nested )
				{
					if( Nest( r, root, query, 0, ref budget ) is { } node )
						list.Add( node );
				}
				else
				{
					Flatten( r, root, query, 0, [], list, ref budget );
				}
			}
			win[ nested ? "tree" : "elements" ] = list;
			windows.Add( win );
			if( query.RootId is not null )
				break;
		}
		return new JsonObject { [ "windows" ] = windows, [ "truncated" ] = budget <= 0 };
	}

	public static List<FrameworkElement> Find( UiQuery query, int max = 50 )
	{
		List<FrameworkElement> found = [];
		foreach( var (_, _, root) in Roots( query.WindowId ) )
		{
			foreach( UIElement r in TargetSubtrees( root, query.RootId ) )
			{
				foreach( FrameworkElement fe in Descendants( r, query.IncludeHidden ) )
				{
					if( Matches( fe, query ) )
					{
						found.Add( fe );
						if( found.Count >= max )
							return found;
					}
				}
			}
			if( query.RootId is not null )
				break;
		}
		return found;
	}

	public static IEnumerable<FrameworkElement> Descendants( DependencyObject root, bool includeHidden )
	{
		Stack<DependencyObject> stack = new();
		stack.Push( root );
		while( stack.Count > 0 )
		{
			DependencyObject current = stack.Pop();
			if( current is UIElement ui && !includeHidden && ui.Visibility != Visibility.Visible )
				continue;
			if( current is FrameworkElement fe )
				yield return fe;
			foreach( DependencyObject child in ChildrenOf( current ).Reverse() )
				stack.Push( child );
		}
	}

	private static bool Matches( FrameworkElement fe, UiQuery q )
	{
		if( q.Name is { } name && !string.Equals( fe.Name, name, StringComparison.OrdinalIgnoreCase ) )
			return false;
		if( q.AutomationId is { } aid && !string.Equals( AutomationProperties.GetAutomationId( fe ), aid, StringComparison.OrdinalIgnoreCase ) )
			return false;
		if( q.Type is { } type && !TypeMatches( fe.GetType(), type ) )
			return false;
		if( q.Text is { } text )
		{
			string? label = LabelOf( fe );
			string? value = TextOf( fe );
			if( !( label?.Contains( text, StringComparison.OrdinalIgnoreCase ) ?? false ) && !( value?.Contains( text, StringComparison.OrdinalIgnoreCase ) ?? false ) )
				return false;
		}
		if( q.InteractiveOnly && ActionsOf( fe ).Count == 0 )
			return false;
		return true;
	}

	private static bool TypeMatches( Type actual, string wanted )
	{
		for( Type? t = actual; t is not null && t != typeof( object ); t = t.BaseType )
		{
			if( string.Equals( t.Name, wanted, StringComparison.OrdinalIgnoreCase ) || string.Equals( t.FullName, wanted, StringComparison.OrdinalIgnoreCase ) )
				return true;
		}
		return false;
	}

	private static void Flatten( DependencyObject node, UIElement windowRoot, UiQuery q, int depth, List<string> path, JsonArray output, ref int budget )
	{
		if( budget <= 0 || depth > q.MaxDepth )
			return;
		if( node is UIElement ui && !q.IncludeHidden && ui.Visibility != Visibility.Visible )
			return;

		bool pushed = false;
		if( node is FrameworkElement fe )
		{
			IReadOnlyList<string> actions = ActionsOf( fe );
			if( ShouldIncludeInSnapshot( fe, q, actions ) )
			{
				JsonObject json = Describe( fe, windowRoot, actions );
				json[ "depth" ] = depth;
				if( path.Count > 0 )
					json[ "path" ] = string.Join( " > ", path );
				output.Add( json );
				budget--;
			}
			if( IsLandmark( fe ) && fe.Name is { Length: > 0 } landmark )
			{
				path.Add( landmark );
				pushed = true;
			}
		}

		// do not descend into the parts of controls that are already described as a whole
		if( !IsCompositeControl( node ) )
		{
			foreach( DependencyObject child in ChildrenOf( node ) )
				Flatten( child, windowRoot, q, depth + 1, path, output, ref budget );
		}
		if( pushed )
			path.RemoveAt( path.Count - 1 );
	}

	private static JsonObject? Nest( DependencyObject node, UIElement windowRoot, UiQuery q, int depth, ref int budget )
	{
		if( budget <= 0 || depth > q.MaxDepth )
			return null;
		if( node is UIElement ui && !q.IncludeHidden && ui.Visibility != Visibility.Visible )
			return null;
		JsonArray children = [];
		if( !IsCompositeControl( node ) )
		{
			foreach( DependencyObject child in ChildrenOf( node ) )
			{
				if( Nest( child, windowRoot, q, depth + 1, ref budget ) is { } c )
					children.Add( c );
			}
		}
		if( node is not FrameworkElement fe )
			return CollapseWrapper( node.GetType().Name, children );

		IReadOnlyList<string> actions = ActionsOf( fe );
		if( !ShouldIncludeInSnapshot( fe, q, actions ) )
			return CollapseWrapper( fe.GetType().Name, children );
		budget--;
		JsonObject json = Describe( fe, windowRoot, actions );
		if( children.Count > 0 )
			json[ "children" ] = children;
		return json;
	}

	/// <summary>Named containers and pages act as landmarks in paths and nested snapshots.</summary>
	private static bool IsLandmark( FrameworkElement fe )
		=> fe is Page || ( fe.Name is { Length: > 0 } && fe is Panel or Border or ContentControl or UserControl or ScrollViewer );

	// ------------------------------------------------------------------ describe

	public static JsonObject DescribeWindow( int id, Window window )
	{
		JsonObject json = new()
		{
			[ "windowId" ] = id,
			[ "title" ] = SafeGet( () => window.Title ),
			[ "isMain" ] = ReferenceEquals( window, HackApp.Window ),
			[ "content" ] = ( window.Content as Frame )?.Content?.GetType().Name ?? window.Content?.GetType().Name,
		};
		try
		{
			if( window.AppWindow is { } appWindow )
				json[ "size" ] = new JsonObject { [ "width" ] = appWindow.Size.Width, [ "height" ] = appWindow.Size.Height };
		}
		catch { }
		return json;
	}

	public static JsonObject Describe( FrameworkElement fe, UIElement? windowRoot = null, IReadOnlyList<string>? actions = null )
	{
		actions ??= ActionsOf( fe );
		JsonObject json = new()
		{
			[ "id" ] = IdOf( fe ),
			[ "type" ] = fe.GetType().Name,
		};
		if( fe.Name is { Length: > 0 } name )
			json[ "name" ] = name;
		if( AutomationProperties.GetAutomationId( fe ) is { Length: > 0 } aid )
			json[ "automationId" ] = aid;
		if( LabelOf( fe ) is { Length: > 0 } label )
			json[ "label" ] = Truncate( label, 300 );
		if( TextOf( fe ) is { } text )
			json[ "value" ] = Truncate( text, 2000 );
		if( fe is ToggleButton tb )
			json[ "checked" ] = tb.IsChecked;
		if( fe is ToggleSwitch ts )
			json[ "isOn" ] = ts.IsOn;
		if( fe is Selector selector )
		{
			json[ "selectedIndex" ] = selector.SelectedIndex;
			json[ "itemCount" ] = SafeGet( () => selector.Items.Count );
		}
		if( fe is ListViewBase lv )
			json[ "selectedCount" ] = SafeGet( () => lv.SelectedItems.Count );
		if( fe is Expander ex )
			json[ "expanded" ] = ex.IsExpanded;
		if( fe is Control control )
			json[ "enabled" ] = control.IsEnabled;
		if( actions.Count > 0 )
			json[ "actions" ] = new JsonArray( [ .. actions.Select( a => (JsonNode)a ) ] );
		if( windowRoot is not null && BoundsOf( fe, windowRoot ) is { } r )
			json[ "bounds" ] = new JsonObject { [ "x" ] = Math.Round( r.X ), [ "y" ] = Math.Round( r.Y ), [ "w" ] = Math.Round( r.Width ), [ "h" ] = Math.Round( r.Height ) };
		return json;
	}

	public static Rect? BoundsOf( FrameworkElement fe, UIElement windowRoot )
	{
		try
		{
			if( fe.ActualWidth <= 0 && fe.ActualHeight <= 0 )
				return null;
			return fe.TransformToVisual( windowRoot ).TransformBounds( new Rect( 0, 0, fe.ActualWidth, fe.ActualHeight ) );
		}
		catch
		{
			return null;
		}
	}

	/// <summary>The human label of an element: automation name, content, header, tooltip.</summary>
	public static string? LabelOf( FrameworkElement fe )
	{
		string? automationName = SafeGet( () => AutomationProperties.GetName( fe ) );
		if( automationName is { Length: > 0 } )
			return automationName;
		if( fe is ContentControl { Content: { } content } && ContentText( content ) is { Length: > 0 } c )
			return c;
		foreach( string prop in LabelProperties )
		{
			PropertyInfo? p = fe.GetType().GetProperty( prop, BindingFlags.Public | BindingFlags.Instance );
			if( p is not null && ( p.PropertyType == typeof( string ) || p.PropertyType == typeof( object ) )
				&& SafeGet( () => p.GetValue( fe ) ) is { } v && ContentText( v ) is { Length: > 0 } s )
				return s;
		}
		if( SafeGet( () => ToolTipService.GetToolTip( fe ) ) is { } tip && ContentText( tip ) is { Length: > 0 } t )
			return t;
		return null;
	}

	/// <summary>The current value/text of an element (text box text, text block text, selected item …).</summary>
	public static string? TextOf( FrameworkElement fe ) => fe switch
	{
		PasswordBox => "••••",
		TextBox t => t.Text,
		AutoSuggestBox a => a.Text,
		NumberBox n => double.IsNaN( n.Value ) ? "" : n.Value.ToString( System.Globalization.CultureInfo.InvariantCulture ),
		Slider s => s.Value.ToString( System.Globalization.CultureInfo.InvariantCulture ),
		TextBlock tb => tb.Text,
		RichTextBlock rtb => string.Concat( rtb.Blocks.OfType<Microsoft.UI.Xaml.Documents.Paragraph>().SelectMany( p => p.Inlines.OfType<Microsoft.UI.Xaml.Documents.Run>() ).Select( r => r.Text ) ),
		ComboBox cb => cb.SelectedItem is { } item ? ItemText( item ) : null,
		ProgressBar pb => pb.IsIndeterminate ? "indeterminate" : $"{pb.Value}/{pb.Maximum}",
		_ => null,
	};

	private static string? ContentText( object content ) => content switch
	{
		string s => s,
		TextBlock tb => tb.Text,
		ContentControl { Content: { } inner } => ContentText( inner ),
		Panel panel => string.Join( " ", panel.Children.OfType<FrameworkElement>().Select( c => c is TextBlock t ? t.Text : null ).Where( t => !string.IsNullOrWhiteSpace( t ) ) ) is { Length: > 0 } joined ? joined : null,
		FrameworkElement => null,
		_ => content.ToString(),
	};

	public static string ItemText( object? item ) => item switch
	{
		null => "",
		string s => s,
		ContentControl { Content: { } c } => ContentText( c ) ?? c.ToString() ?? "",
		RowData row => row.Name ?? row.Text ?? row.ToString() ?? "",
		_ => item.ToString() ?? "",
	};

	/// <summary>The actions <see cref="PerformAsync"/> supports on this element.</summary>
	public static IReadOnlyList<string> ActionsOf( FrameworkElement fe )
	{
		List<string> actions = [];
		bool enabled = fe is not Control c || c.IsEnabled;
		switch( fe )
		{
			case ToggleButton:
				actions.Add( "toggle" );
				actions.Add( "invoke" );
				break;
			case ButtonBase:
				actions.Add( "invoke" );
				break;
			case ToggleSwitch:
				actions.Add( "toggle" );
				break;
			case TextBox or AutoSuggestBox or PasswordBox:
				actions.Add( "set_text" );
				break;
			case NumberBox or Slider:
				actions.Add( "set_value" );
				break;
			case ComboBox:
				actions.Add( "select" );
				actions.Add( "expand" );
				break;
			case Selector or TreeView:
				actions.Add( "select" );
				break;
			case Expander:
				actions.Add( "expand" );
				actions.Add( "collapse" );
				break;
			case TreeViewItem:
				actions.Add( "invoke" );
				actions.Add( "expand" );
				actions.Add( "collapse" );
				break;
			case ListViewItem or GridViewItem:
				actions.Add( "invoke" );
				break;
		}
		if( actions.Count == 0 && fe is Control { IsTabStop: true } )
			actions.Add( "focus" );
		if( !enabled && actions.Count > 0 )
			return [ "disabled" ];
		return actions;
	}

	// ------------------------------------------------------------------ capture

	/// <summary>Captures premultiplied BGRA pixel data for <paramref name="element"/> on the UI thread.</summary>
	public static async Task<(byte[] Bgra, int Width, int Height)> CapturePixelsAsync( UIElement element )
	{
		await UiDispatcher.YieldSliceAsync();
		RenderTargetBitmap bitmap = new();
		await bitmap.RenderAsync( element );
		await UiDispatcher.YieldSliceAsync();
		IBuffer pixels = await bitmap.GetPixelsAsync();
		await UiDispatcher.YieldSliceAsync();
		byte[] bgra = WindowsRuntimeBufferExtensions.ToArray( pixels );
		int width = bitmap.PixelWidth;
		int height = bitmap.PixelHeight;
		if( width <= 0 || height <= 0 || bgra.Length < (long)width * height * 4 )
			throw new AutomationException( AutomationErrorCodes.InvalidArguments, "captured element has empty bounds (0x0)" );
		return (bgra, width, height);
	}

	/// <summary>Renders <paramref name="element"/> on the UI thread and encodes PNG bytes on a background thread.</summary>
	public static async Task<(byte[] Png, int Width, int Height)> CaptureAsync( UIElement element, CancellationToken token = default )
	{
		(byte[] bgra, int width, int height) = await CapturePixelsAsync( element );
		byte[] png = await Task.Run( () => Core.Automation.PngEncoder.FromBgra( bgra, width, height ), token ).ConfigureAwait( false );
		return (png, width, height);
	}

	private static string Truncate( string s, int max ) => s.Length <= max ? s : s[ ..max ] + "…";

	private static T? SafeGet<T>( Func<T> getter )
	{
		try { return getter(); }
		catch { return default; }
	}
}
