using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Windows.Input;

using HackPDM.Core.Automation;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace HackPDM.Automation;

internal static partial class UiInspector
{
	internal static AutomationException NotFound( string message ) => new( AutomationErrorCodes.NotFound, message );
	internal static AutomationException InvalidArg( string message ) => new( AutomationErrorCodes.InvalidArguments, message );
	internal static AutomationException BusyError( string message ) => new( AutomationErrorCodes.Busy, message );
	internal static AutomationException UiUnavailable( string message ) => new( AutomationErrorCodes.UiUnavailable, message );

	private static AutomationPeer? GetPeer( FrameworkElement fe )
		=> SafeGet( () => FrameworkElementAutomationPeer.FromElement( fe ) ?? FrameworkElementAutomationPeer.CreatePeerForElement( fe ) );

	private static TPattern? GetPattern<TPattern>( FrameworkElement fe, PatternInterface kind ) where TPattern : class
		=> GetPeer( fe )?.GetPattern( kind ) as TPattern;

	/// <summary>Performs <paramref name="action"/> on <paramref name="fe"/> and returns the updated element snapshot.</summary>
	public static async Task<JsonObject> PerformAsync( FrameworkElement fe, string action, JsonElement value )
	{
		if( fe is Control { IsEnabled: false } )
			throw InvalidArg( $"element {IdOf( fe )} ({fe.GetType().Name}) is disabled" );

		string? note = action.ToLowerInvariant() switch
		{
			"invoke" or "click" => Invoke( fe ),
			"toggle" => Toggle( fe, value ),
			"set_text" => SetText( fe, AsString( value ) ),
			"set_value" => SetValue( fe, value ),
			"select" => Select( fe, value ),
			"expand" or "collapse" => Expand( fe, action.Equals( "expand", StringComparison.OrdinalIgnoreCase ) ),
			"focus" => fe is Control control && control.Focus( FocusState.Programmatic ) ? "focused" : "could not focus",
			"scroll_into_view" => BringIntoView( fe ),
			_ => throw InvalidArg(
				$"unknown action '{action}'; supported: invoke, toggle, set_text, set_value, select, expand, collapse, focus, scroll_into_view" ),
		};
		await Task.Yield();
		return new JsonObject { [ "action" ] = action, [ "note" ] = note, [ "element" ] = Describe( fe ) };

		static string BringIntoView( FrameworkElement target )
		{
			target.StartBringIntoView();
			return "brought into view";
		}
	}

	private static string Invoke( FrameworkElement fe )
	{
		AutomationPeer? peer = GetPeer( fe );
		if( peer?.GetPattern( PatternInterface.Invoke ) is IInvokeProvider invoker )
		{
			invoker.Invoke();
			return "invoked via automation peer";
		}
		if( peer?.GetPattern( PatternInterface.Toggle ) is IToggleProvider toggler )
		{
			toggler.Toggle();
			return "toggled via automation peer";
		}
		if( peer?.GetPattern( PatternInterface.SelectionItem ) is ISelectionItemProvider selItem )
		{
			selItem.Select();
			return "selected via automation peer";
		}
		if( fe is ButtonBase button )
		{
			if( typeof( ButtonBase ).GetMethod( "OnClick", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public ) is { } onClick )
			{
				onClick.Invoke( button, null );
				return "clicked";
			}
			if( button.Command is ICommand command && command.CanExecute( button.CommandParameter ) )
			{
				command.Execute( button.CommandParameter );
				return "executed the button's command";
			}
		}
		if( fe is TreeViewItem tvi )
		{
			tvi.IsSelected = true;
			return "selected tree item";
		}
		if( fe is SelectorItem si )
		{
			si.IsSelected = true;
			return "selected item";
		}
		throw InvalidArg( $"{fe.GetType().Name} cannot be invoked" );
	}

	private static string Toggle( FrameworkElement fe, JsonElement value )
	{
		bool? wanted = value.ValueKind switch
		{
			JsonValueKind.True => true,
			JsonValueKind.False => false,
			JsonValueKind.Undefined or JsonValueKind.Null => null,
			_ => throw InvalidArg( "'value' must be a boolean or omitted" ),
		};

		IToggleProvider? toggler = GetPattern<IToggleProvider>( fe, PatternInterface.Toggle );
		if( fe is ToggleSwitch ts )
		{
			ApplyToggle( toggler, wanted, () => ts.IsOn, v => ts.IsOn = v, maxPeerToggles: 1 );
			return $"isOn={ts.IsOn}";
		}
		if( fe is ToggleButton tb )
		{
			ApplyToggle( toggler, wanted, () => tb.IsChecked, v => tb.IsChecked = v, maxPeerToggles: 2 );
			return $"checked={tb.IsChecked}";
		}
		throw InvalidArg( $"{fe.GetType().Name} cannot be toggled" );
	}

	private static void ApplyToggle(
		IToggleProvider? toggler,
		bool? wanted,
		Func<bool?> readState,
		Action<bool> writeState,
		int maxPeerToggles )
	{
		if( wanted is null )
		{
			if( toggler is not null )
				toggler.Toggle();
			else
				writeState( !( readState() ?? false ) );
			return;
		}
		for( int i = 0; toggler is not null && i < maxPeerToggles && readState() != wanted; i++ )
			toggler.Toggle();
		if( readState() != wanted )
			writeState( wanted.Value );
	}

	private static string SetText( FrameworkElement fe, string text )
	{
		switch( fe )
		{
			case PasswordBox pb:
				pb.Password = text;
				return "password set";
			case TextBox tb:
				tb.Focus( FocusState.Programmatic );
				tb.Text = text;
				tb.SelectionStart = text.Length;
				return $"text set ({text.Length} chars)";
			case AutoSuggestBox asb:
				asb.Text = text;
				return $"text set ({text.Length} chars)";
			default:
				throw InvalidArg( $"{fe.GetType().Name} does not take text" );
		}
	}

	private static string SetValue( FrameworkElement fe, JsonElement value )
	{
		double number = value.ValueKind == JsonValueKind.Number && value.TryGetDouble( out double direct )
			? direct
			: value.ValueKind == JsonValueKind.String
				&& double.TryParse( value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed )
				? parsed
				: throw InvalidArg( "'value' must be a number" );
		if( !double.IsFinite( number ) )
			throw InvalidArg( "'value' must be a finite number" );

		switch( fe )
		{
			case NumberBox nb:
				nb.Value = number;
				return $"value={nb.Value}";
			case RangeBase rb:
				rb.Value = number;
				return $"value={rb.Value}";
			default:
				throw InvalidArg( $"{fe.GetType().Name} does not take a numeric value" );
		}
	}

	private static string Select( FrameworkElement fe, JsonElement value )
	{
		if( fe is TreeView tree )
		{
			if( value.ValueKind != JsonValueKind.String )
				throw InvalidArg( "tree selection 'value' must be a string" );
			string wanted = value.GetString() ?? "";
			tree.SelectedNode = FindTreeNode( tree.RootNodes, wanted ) ?? throw NotFound( $"no tree node '{wanted}'" );
			return $"selected tree node '{wanted}'";
		}
		if( fe is not Selector selector )
			throw InvalidArg( $"{fe.GetType().Name} has no items to select" );

		IList<object> items = selector.Items;
		if( value.ValueKind == JsonValueKind.Array )
		{
			if( fe is not ListViewBase lv )
				throw InvalidArg( "multiple selection needs a list view" );
			int count = value.GetArrayLength();
			if( lv.SelectionMode == ListViewSelectionMode.None && count > 0 )
				throw InvalidArg( "list view has SelectionMode None" );
			if( lv.SelectionMode == ListViewSelectionMode.Single && count > 1 )
				throw InvalidArg( "cannot select multiple items when SelectionMode is Single" );

			List<object> resolved = [ .. value.EnumerateArray().Select( v => items[ ResolveSelectionIndex( items, v ) ] ) ];
			lv.SelectedItems.Clear();
			foreach( object item in resolved )
				lv.SelectedItems.Add( item );
			return $"selected {lv.SelectedItems.Count} items";
		}

		int index = ResolveSelectionIndex( items, value );
		selector.SelectedIndex = index;
		return $"selected index {index} ('{ItemText( items[ index ] )}')";
	}

	private static int ResolveSelectionIndex( IList<object> items, JsonElement v )
	{
		if( v.ValueKind == JsonValueKind.Number )
		{
			if( !v.TryGetInt32( out int idx ) )
				throw InvalidArg( "'value' index must be a 32-bit integer" );
			if( idx < 0 || idx >= items.Count )
				throw InvalidArg( $"index {idx} is out of range (0..{items.Count - 1})" );
			return idx;
		}
		if( v.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null )
			throw InvalidArg( "'value' must be an item index or string" );

		string text = AsString( v );
		int partial = -1;
		for( int i = 0; i < items.Count; i++ )
		{
			string label = ItemText( items[ i ] );
			if( string.Equals( label, text, StringComparison.OrdinalIgnoreCase ) )
				return i;
			if( partial < 0 && label.Contains( text, StringComparison.OrdinalIgnoreCase ) )
				partial = i;
		}
		return partial >= 0
			? partial
			: throw NotFound( $"no item matching '{text}' (items: {string.Join( ", ", items.Take( 30 ).Select( ItemText ) )})" );
	}

	private static TreeViewNode? FindTreeNode( IList<TreeViewNode> nodes, string text )
	{
		foreach( TreeViewNode node in nodes )
		{
			if( string.Equals( ItemText( node.Content ), text, StringComparison.OrdinalIgnoreCase ) )
				return node;
			if( FindTreeNode( node.Children, text ) is { } inner )
				return inner;
		}
		return null;
	}

	private static string Expand( FrameworkElement fe, bool expand )
	{
		switch( fe )
		{
			case Expander ex:
				ex.IsExpanded = expand;
				return $"expanded={expand}";
			case ComboBox cb:
				cb.IsDropDownOpen = expand;
				return $"dropDownOpen={expand}";
			case TreeViewItem tvi:
				tvi.IsExpanded = expand;
				return $"expanded={expand}";
		}
		if( GetPattern<IExpandCollapseProvider>( fe, PatternInterface.ExpandCollapse ) is { } ecp )
		{
			if( expand )
				ecp.Expand();
			else
				ecp.Collapse();
			return $"expanded={expand}";
		}
		throw InvalidArg( $"{fe.GetType().Name} cannot be expanded or collapsed" );
	}

	private static string AsString( JsonElement value )
		=> value.ValueKind == JsonValueKind.String ? value.GetString() ?? ""
			: value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? ""
			: value.GetRawText();
}
