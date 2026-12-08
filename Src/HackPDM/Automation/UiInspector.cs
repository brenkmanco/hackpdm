using System;
using System.Collections.Generic;
using System.Globalization;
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
using Microsoft.UI.Xaml.Documents;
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
/// Reads and drives the live visual tree for automation: stable element ids, flat/nested snapshots,
/// selector search, and actions. All members must run on the UI thread unless noted otherwise.
/// </summary>
internal static partial class UiInspector
{
	private static readonly ConditionalWeakTable<DependencyObject, string> Ids = new();
	private static readonly Dictionary<string, WeakReference<DependencyObject>> ById = [];
	private static readonly Lock IdGate = new();
	private static int _nextId;
	private static readonly string[] LabelProperties = [ "Label", "Header", "PlaceholderText", "Title" ];

	// ------------------------------------------------------------------ ids & traversal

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
				foreach( string dead in ById.Where( static kv => !kv.Value.TryGetTarget( out _ ) ).Select( static kv => kv.Key ).ToList() )
					ById.Remove( dead );
			}
			return id;
		}
	}

	public static FrameworkElement Resolve( string id )
	{
		lock( IdGate )
		{
			if( ById.TryGetValue( id, out WeakReference<DependencyObject>? weak )
				&& weak.TryGetTarget( out DependencyObject? el )
				&& el is FrameworkElement fe )
				return fe;
		}
		throw NotFound( $"element '{id}' is gone or unknown; take a new ui.snapshot or use ui.find" );
	}

	public static IEnumerable<(int WindowId, Window Window, UIElement Root)> Roots( int? windowId )
		=> AutomationWindows.All
			.Where( w => ( windowId is null || windowId == w.Id ) && w.Window.Content is UIElement )
			.Select( static w => (w.Id, w.Window, (UIElement)w.Window.Content!) );

	internal static IEnumerable<DependencyObject> ChildrenOf( DependencyObject parent )
	{
		int count = SafeGet( () => VisualTreeHelper.GetChildrenCount( parent ) );
		for( int i = 0; i < count; i++ )
		{
			if( SafeGet( () => VisualTreeHelper.GetChild( parent, i ) ) is { } child )
				yield return child;
		}
	}

	private static IEnumerable<(int WindowId, Window Window, UIElement WindowRoot, IEnumerable<UIElement> Subtrees)>
		TargetWindows( UiQuery query )
	{
		foreach( var (windowId, window, root) in Roots( query.WindowId ) )
		{
			yield return (windowId, window, root, SubtreesOf( root, query.RootId ));
			if( query.RootId is not null )
				yield break;
		}

		static IEnumerable<UIElement> SubtreesOf( UIElement windowRoot, string? rootId )
		{
			if( rootId is not null )
			{
				yield return Resolve( rootId );
				yield break;
			}
			yield return windowRoot;
			IReadOnlyList<Popup>? popups = SafeGet(
				() => windowRoot.XamlRoot is { } xr ? VisualTreeHelper.GetOpenPopupsForXamlRoot( xr ) : null );
			foreach( Popup popup in popups ?? [] )
			{
				if( popup.Child is UIElement child )
					yield return child;
			}
		}
	}

	private static bool CanVisitNode( DependencyObject node, UiQuery q, int depth, int budget )
		=> budget > 0 && depth <= q.MaxDepth && ( q.IncludeHidden || node is not UIElement { Visibility: not Visibility.Visible } );

	private static bool IsCompositeControl( DependencyObject node )
		=> node is TextBox or PasswordBox or ComboBox or ButtonBase or ToggleSwitch or NumberBox or Slider or AutoSuggestBox;

	private static bool IsLandmark( FrameworkElement fe )
		=> fe is Page || ( fe.Name is { Length: > 0 } && fe is Panel or Border or ContentControl or UserControl or ScrollViewer );

	private static bool ShouldIncludeInSnapshot( FrameworkElement fe, UiQuery q, IReadOnlyList<string> actions )
		=> !q.InteractiveOnly || actions.Count > 0 || ( q.IncludeText && fe is TextBlock { Text.Length: > 0 } ) || IsLandmark( fe );

	// ------------------------------------------------------------------ snapshot & search

	public static JsonObject Snapshot( UiQuery query, bool nested )
	{
		JsonArray windows = [];
		int budget = query.MaxNodes;
		foreach( var (windowId, window, root, subtrees) in TargetWindows( query ) )
		{
			JsonObject win = DescribeWindow( windowId, window );
			JsonArray list = [];
			foreach( UIElement r in subtrees )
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
		}
		return new JsonObject { [ "windows" ] = windows, [ "truncated" ] = budget <= 0 };
	}

	public static List<FrameworkElement> Find( UiQuery query, int max = 50 )
	{
		List<FrameworkElement> found = [];
		foreach( var (_, _, _, subtrees) in TargetWindows( query ) )
		{
			foreach( FrameworkElement fe in subtrees.SelectMany( r => Descendants( r, query.IncludeHidden ) ) )
			{
				if( !Matches( fe, query ) )
					continue;
				found.Add( fe );
				if( found.Count >= max )
					return found;
			}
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
			if( !includeHidden && current is UIElement { Visibility: not Visibility.Visible } )
				continue;
			if( current is FrameworkElement fe )
				yield return fe;
			foreach( DependencyObject child in ChildrenOf( current ).Reverse() )
				stack.Push( child );
		}
	}

	private static bool Matches( FrameworkElement fe, UiQuery q )
		=> ( q.Name is null || string.Equals( fe.Name, q.Name, StringComparison.OrdinalIgnoreCase ) )
			&& ( q.AutomationId is null
				|| string.Equals( AutomationProperties.GetAutomationId( fe ), q.AutomationId, StringComparison.OrdinalIgnoreCase ) )
			&& ( q.Type is null || TypeMatches( fe.GetType(), q.Type ) )
			&& ( q.Text is null
				|| ( LabelOf( fe )?.Contains( q.Text, StringComparison.OrdinalIgnoreCase ) ?? false )
				|| ( TextOf( fe )?.Contains( q.Text, StringComparison.OrdinalIgnoreCase ) ?? false ) )
			&& ( !q.InteractiveOnly || ActionsOf( fe ).Count > 0 );

	private static bool TypeMatches( Type actual, string wanted )
	{
		for( Type? t = actual; t is not null && t != typeof( object ); t = t.BaseType )
		{
			if( string.Equals( t.Name, wanted, StringComparison.OrdinalIgnoreCase )
				|| string.Equals( t.FullName, wanted, StringComparison.OrdinalIgnoreCase ) )
				return true;
		}
		return false;
	}

	private static void Flatten(
		DependencyObject node,
		UIElement windowRoot,
		UiQuery q,
		int depth,
		List<string> path,
		JsonArray output,
		ref int budget )
	{
		if( !CanVisitNode( node, q, depth, budget ) )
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
		if( !CanVisitNode( node, q, depth, budget ) )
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

		IReadOnlyList<string>? actions = node is FrameworkElement fe ? ActionsOf( fe ) : null;
		if( node is not FrameworkElement element || !ShouldIncludeInSnapshot( element, q, actions! ) )
		{
			return children.Count switch
			{
				0 => null,
				1 => children[ 0 ]!.DeepClone() as JsonObject,
				_ => new JsonObject { [ "type" ] = node.GetType().Name, [ "children" ] = children },
			};
		}

		budget--;
		JsonObject json = Describe( element, windowRoot, actions );
		if( children.Count > 0 )
			json[ "children" ] = children;
		return json;
	}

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
		if( SafeGet( () => window.AppWindow?.Size ) is { } size )
			json[ "size" ] = new JsonObject { [ "width" ] = size.Width, [ "height" ] = size.Height };
		return json;
	}

	public static JsonObject Describe( FrameworkElement fe, UIElement? windowRoot = null, IReadOnlyList<string>? actions = null )
	{
		actions ??= ActionsOf( fe );
		JsonObject json = new() { [ "id" ] = IdOf( fe ), [ "type" ] = fe.GetType().Name };
		SetIfNotEmpty( json, "name", fe.Name );
		SetIfNotEmpty( json, "automationId", AutomationProperties.GetAutomationId( fe ) );
		SetIfNotEmpty( json, "label", LabelOf( fe ), maxLength: 300 );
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
			json[ "actions" ] = new JsonArray( [ .. actions.Select( static a => (JsonNode)a ) ] );
		if( windowRoot is not null && BoundsOf( fe, windowRoot ) is { } r )
		{
			json[ "bounds" ] = new JsonObject
			{
				[ "x" ] = Math.Round( r.X ),
				[ "y" ] = Math.Round( r.Y ),
				[ "w" ] = Math.Round( r.Width ),
				[ "h" ] = Math.Round( r.Height ),
			};
		}
		return json;
	}

	public static Rect? BoundsOf( FrameworkElement fe, UIElement windowRoot )
		=> SafeGet( () => fe.ActualWidth <= 0 && fe.ActualHeight <= 0
			? (Rect?)null
			: fe.TransformToVisual( windowRoot ).TransformBounds( new Rect( 0, 0, fe.ActualWidth, fe.ActualHeight ) ) );

	public static string? LabelOf( FrameworkElement fe )
	{
		if( SafeGet( () => AutomationProperties.GetName( fe ) ) is { Length: > 0 } automationName )
			return automationName;
		if( fe is ContentControl { Content: { } content } && ContentText( content ) is { Length: > 0 } contentLabel )
			return contentLabel;
		foreach( string prop in LabelProperties )
		{
			PropertyInfo? p = fe.GetType().GetProperty( prop, BindingFlags.Public | BindingFlags.Instance );
			if( p is not null && ( p.PropertyType == typeof( string ) || p.PropertyType == typeof( object ) )
				&& SafeGet( () => p.GetValue( fe ) ) is { } v && ContentText( v ) is { Length: > 0 } text )
				return text;
		}
		return SafeGet( () => ToolTipService.GetToolTip( fe ) ) is { } tip && ContentText( tip ) is { Length: > 0 } tipText
			? tipText
			: null;
	}

	public static string? TextOf( FrameworkElement fe ) => fe switch
	{
		PasswordBox => "••••",
		TextBox t => t.Text,
		AutoSuggestBox a => a.Text,
		NumberBox n => double.IsNaN( n.Value ) ? "" : n.Value.ToString( CultureInfo.InvariantCulture ),
		Slider s => s.Value.ToString( CultureInfo.InvariantCulture ),
		TextBlock tb => tb.Text,
		RichTextBlock rtb => string.Concat(
			rtb.Blocks.OfType<Paragraph>().SelectMany( static p => p.Inlines.OfType<Run>() ).Select( static r => r.Text ) ),
		ComboBox cb => cb.SelectedItem is { } item ? ItemText( item ) : null,
		ProgressBar pb => pb.IsIndeterminate ? "indeterminate" : $"{pb.Value}/{pb.Maximum}",
		_ => null,
	};

	public static string ItemText( object? item ) => item switch
	{
		null => "",
		string s => s,
		ContentControl { Content: { } c } => ContentText( c ) ?? c.ToString() ?? "",
		RowData row => row.Name ?? row.Text ?? row.ToString() ?? "",
		_ => item.ToString() ?? "",
	};

	public static IReadOnlyList<string> ActionsOf( FrameworkElement fe )
	{
		string[] actions = fe switch
		{
			ToggleButton => [ "toggle", "invoke" ],
			TreeViewItem => [ "invoke", "expand", "collapse" ],
			ButtonBase or ListViewItem or GridViewItem => [ "invoke" ],
			ToggleSwitch => [ "toggle" ],
			TextBox or AutoSuggestBox or PasswordBox => [ "set_text" ],
			NumberBox or Slider => [ "set_value" ],
			ComboBox => [ "select", "expand" ],
			Selector or TreeView => [ "select" ],
			Expander => [ "expand", "collapse" ],
			Control { IsTabStop: true } => [ "focus" ],
			_ => [],
		};
		return actions.Length > 0 && fe is Control { IsEnabled: false } ? [ "disabled" ] : actions;
	}

	// ------------------------------------------------------------------ capture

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
			throw InvalidArg( "captured element has empty bounds (0x0)" );
		return (bgra, width, height);
	}

	public static async Task<(byte[] Png, int Width, int Height)> CaptureAsync( UIElement element, CancellationToken token = default )
	{
		(byte[] bgra, int width, int height) = await CapturePixelsAsync( element );
		byte[] png = await Task.Run( () => PngEncoder.FromBgra( bgra, width, height ), token ).ConfigureAwait( false );
		return (png, width, height);
	}

	private static string? ContentText( object content ) => content switch
	{
		string s => s,
		TextBlock tb => tb.Text,
		ContentControl { Content: { } inner } => ContentText( inner ),
		Panel panel => string.Join(
			" ", panel.Children.OfType<TextBlock>().Select( static t => t.Text ).Where( static t => !string.IsNullOrWhiteSpace( t ) ) )
			is { Length: > 0 } joined
			? joined
			: null,
		FrameworkElement => null,
		_ => content.ToString(),
	};

	private static void SetIfNotEmpty( JsonObject json, string key, string? value, int? maxLength = null )
	{
		if( value is { Length: > 0 } )
			json[ key ] = maxLength is int max ? Truncate( value, max ) : value;
	}

	private static string Truncate( string s, int max ) => s.Length <= max ? s : s[ ..max ] + "…";

	internal static T? SafeGet<T>( Func<T> getter )
	{
		try
		{
			return getter();
		}
		catch
		{
			return default;
		}
	}
}
