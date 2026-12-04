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
	private static AutomationPeer? GetPeer( FrameworkElement fe )
		=> SafeGet( () => FrameworkElementAutomationPeer.FromElement( fe ) ?? FrameworkElementAutomationPeer.CreatePeerForElement( fe ) );

	/// <summary>Performs <paramref name="action"/> on <paramref name="fe"/>. Returns a short description of what changed.</summary>
	public static async Task<JsonObject> PerformAsync( FrameworkElement fe, string action, JsonElement value )
	{
		if( fe is Control { IsEnabled: false } )
			throw new AutomationException( AutomationErrorCodes.InvalidArguments, $"element {IdOf( fe )} ({fe.GetType().Name}) is disabled" );

		string? note;
		switch( action.ToLowerInvariant() )
		{
			case "invoke":
			case "click":
				note = Invoke( fe );
				break;
			case "toggle":
				note = Toggle( fe, value );
				break;
			case "set_text":
				note = SetText( fe, value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? "" : value.GetRawText() );
				break;
			case "set_value":
				note = SetValue( fe, value );
				break;
			case "select":
				note = Select( fe, value );
				break;
			case "expand":
			case "collapse":
				note = Expand( fe, action.Equals( "expand", StringComparison.OrdinalIgnoreCase ) );
				break;
			case "focus":
				note = fe is Control control && control.Focus( FocusState.Programmatic ) ? "focused" : "could not focus";
				break;
			case "scroll_into_view":
				fe.StartBringIntoView();
				note = "brought into view";
				break;
			default:
				throw new AutomationException( AutomationErrorCodes.InvalidArguments, $"unknown action '{action}'; supported: invoke, toggle, set_text, set_value, select, expand, collapse, focus, scroll_into_view" );
		}
		await Task.Yield();
		return new JsonObject { [ "action" ] = action, [ "note" ] = note, [ "element" ] = Describe( fe ) };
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
			// ButtonBase.OnClick raises Click and executes Command, the same as a user click
			MethodInfo? onClick = typeof( ButtonBase ).GetMethod( "OnClick", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public );
			if( onClick is not null )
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
		throw new AutomationException( AutomationErrorCodes.InvalidArguments, $"{fe.GetType().Name} cannot be invoked" );
	}

	private static string Toggle( FrameworkElement fe, JsonElement value )
	{
		bool? wanted = value.ValueKind switch
		{
			JsonValueKind.True => true,
			JsonValueKind.False => false,
			JsonValueKind.Undefined or JsonValueKind.Null => null,
			_ => throw new AutomationException( AutomationErrorCodes.InvalidArguments, "'value' must be a boolean or omitted" ),
		};

		switch( fe )
		{
			case ToggleSwitch ts:
			{
				if( wanted is null || ts.IsOn != wanted )
				{
					if( GetPeer( ts )?.GetPattern( PatternInterface.Toggle ) is IToggleProvider tsToggler )
						tsToggler.Toggle();
					else
						ts.IsOn = wanted ?? !ts.IsOn;
				}
				return $"isOn={ts.IsOn}";
			}
			case ToggleButton tb:
			{
				IToggleProvider? toggler = GetPeer( tb )?.GetPattern( PatternInterface.Toggle ) as IToggleProvider;
				if( wanted is null )
				{
					if( toggler is not null )
						toggler.Toggle();
					else
						tb.IsChecked = !( tb.IsChecked ?? false );
				}
				else if( tb.IsChecked != wanted )
				{
					if( toggler is not null )
					{
						for( int i = 0; i < 2 && tb.IsChecked != wanted; i++ )
							toggler.Toggle();
					}
					if( tb.IsChecked != wanted )
						tb.IsChecked = wanted;
				}
				return $"checked={tb.IsChecked}";
			}
			default:
				throw new AutomationException( AutomationErrorCodes.InvalidArguments, $"{fe.GetType().Name} cannot be toggled" );
		}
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
				throw new AutomationException( AutomationErrorCodes.InvalidArguments, $"{fe.GetType().Name} does not take text" );
		}
	}

	private static string SetValue( FrameworkElement fe, JsonElement value )
	{
		double number = value.ValueKind == JsonValueKind.Number && value.TryGetDouble( out double direct )
			? direct
			: value.ValueKind == JsonValueKind.String && double.TryParse( value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed )
				? parsed
				: throw new AutomationException( AutomationErrorCodes.InvalidArguments, "'value' must be a number" );
		if( !double.IsFinite( number ) )
			throw new AutomationException( AutomationErrorCodes.InvalidArguments, "'value' must be a finite number" );
		switch( fe )
		{
			case NumberBox nb:
				nb.Value = number;
				return $"value={nb.Value}";
			case RangeBase rb:
				rb.Value = number;
				return $"value={rb.Value}";
			default:
				throw new AutomationException( AutomationErrorCodes.InvalidArguments, $"{fe.GetType().Name} does not take a numeric value" );
		}
	}

	/// <summary>Selects by index (number), item text (string) or several (array, list views only).</summary>
	private static string Select( FrameworkElement fe, JsonElement value )
	{
		if( fe is TreeView tree )
		{
			if( value.ValueKind != JsonValueKind.String )
				throw new AutomationException( AutomationErrorCodes.InvalidArguments, "tree selection 'value' must be a string" );
			string wanted = value.GetString() ?? "";
			TreeViewNode? node = FindTreeNode( tree.RootNodes, wanted );
			if( node is null )
				throw new AutomationException( AutomationErrorCodes.NotFound, $"no tree node '{wanted}'" );
			tree.SelectedNode = node;
			return $"selected tree node '{wanted}'";
		}
		if( fe is not Selector selector )
			throw new AutomationException( AutomationErrorCodes.InvalidArguments, $"{fe.GetType().Name} has no items to select" );

		IList<object> items = selector.Items;
		int IndexOf( JsonElement v )
		{
			if( v.ValueKind == JsonValueKind.Number )
			{
				if( !v.TryGetInt32( out int idx ) )
					throw new AutomationException( AutomationErrorCodes.InvalidArguments, "'value' index must be a 32-bit integer" );
				if( idx < 0 || idx >= items.Count )
					throw new AutomationException( AutomationErrorCodes.InvalidArguments, $"index {idx} is out of range (0..{items.Count - 1})" );
				return idx;
			}
			if( v.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null )
				throw new AutomationException( AutomationErrorCodes.InvalidArguments, "'value' must be an item index or string" );
			string text = v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.GetRawText();
			for( int i = 0; i < items.Count; i++ )
			{
				if( string.Equals( ItemText( items[ i ] ), text, StringComparison.OrdinalIgnoreCase ) )
					return i;
			}
			for( int i = 0; i < items.Count; i++ )
			{
				if( ItemText( items[ i ] ).Contains( text, StringComparison.OrdinalIgnoreCase ) )
					return i;
			}
			throw new AutomationException( AutomationErrorCodes.NotFound, $"no item matching '{text}' (items: {string.Join( ", ", items.Cast<object>().Take( 30 ).Select( ItemText ) )})" );
		}

		if( value.ValueKind == JsonValueKind.Array )
		{
			if( fe is not ListViewBase lv )
				throw new AutomationException( AutomationErrorCodes.InvalidArguments, "multiple selection needs a list view" );
			int count = value.GetArrayLength();
			if( lv.SelectionMode == ListViewSelectionMode.None && count > 0 )
				throw new AutomationException( AutomationErrorCodes.InvalidArguments, "list view has SelectionMode None" );
			if( lv.SelectionMode == ListViewSelectionMode.Single && count > 1 )
				throw new AutomationException( AutomationErrorCodes.InvalidArguments, "cannot select multiple items when SelectionMode is Single" );
			List<object> resolved = new( count );
			foreach( JsonElement v in value.EnumerateArray() )
				resolved.Add( items[ IndexOf( v ) ] );
			lv.SelectedItems.Clear();
			foreach( object item in resolved )
				lv.SelectedItems.Add( item );
			return $"selected {lv.SelectedItems.Count} items";
		}
		int index = IndexOf( value );
		selector.SelectedIndex = index;
		return $"selected index {index} ('{ItemText( items[ index ] )}')";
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
			default:
				AutomationPeer? peer = GetPeer( fe );
				if( peer?.GetPattern( PatternInterface.ExpandCollapse ) is IExpandCollapseProvider ecp )
				{
					if( expand ) ecp.Expand(); else ecp.Collapse();
					return $"expanded={expand}";
				}
				throw new AutomationException( AutomationErrorCodes.InvalidArguments, $"{fe.GetType().Name} cannot be expanded or collapsed" );
		}
	}
}
