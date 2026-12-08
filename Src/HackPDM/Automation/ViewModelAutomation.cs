using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;

using CommunityToolkit.Mvvm.Input;

using HackPDM.Core.Automation;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace HackPDM.Automation;

/// <summary>A live view model found in the UI.</summary>
internal sealed record LiveViewModel( string Key, object Instance, string? Page, int? WindowId );

/// <summary>Exposes live view models to automation by reflection: commands, properties, and public methods.</summary>
internal static class ViewModelAutomation
{
	private static readonly HashSet<string> IgnoredMethods = new( StringComparer.Ordinal )
	{
		"Dispose", "GetHashCode", "Equals", "ToString", "GetType", "OnPropertyChanged", "OnPropertyChanging", "SetProperty",
	};

	private static readonly string[] IdPropertyNames = [ "Id", "ID", "id", "Version", "DirectoryId" ];

	public static List<LiveViewModel> Discover()
	{
		List<LiveViewModel> found = [];
		HashSet<object> seen = new( ReferenceEqualityComparer.Instance );
		Dictionary<string, int> counts = new( StringComparer.OrdinalIgnoreCase );

		void Add( object vm, string? page, int? windowId )
		{
			if( !seen.Add( vm ) )
				return;
			string baseKey = vm.GetType().Name;
			int n = counts[ baseKey ] = counts.GetValueOrDefault( baseKey ) + 1;
			found.Add( new LiveViewModel( n == 1 ? baseKey : $"{baseKey}#{n}", vm, page, windowId ) );
		}

		foreach( var (windowId, _, root) in UiInspector.Roots( null ) )
		{
			foreach( FrameworkElement fe in TargetedViewContainers( root ) )
			{
				if( ViewModelRules.GetViewModelProperty( fe.GetType() ) is { } prop
					&& UiInspector.SafeGet( () => prop.GetValue( fe ) ) is INotifyPropertyChanged vm )
					Add( vm, fe.GetType().Name, windowId );
			}
		}

		Add( AppComposition.StatusLog, null, null );
		Add( AppComposition.SearchOdoo, null, null );
		return found;
	}

	private static IEnumerable<FrameworkElement> TargetedViewContainers( UIElement root )
	{
		Stack<DependencyObject> stack = new();
		stack.Push( root );
		while( stack.Count > 0 )
		{
			DependencyObject current = stack.Pop();
			if( current is FrameworkElement fe )
				yield return fe;
			if( ViewModelRules.ShouldSkipSubtreeByTypeHierarchy( current.GetType() ) )
				continue;

			if( current is Frame or ScrollViewer or ContentPresenter )
			{
				object? content = current switch
				{
					Frame f => f.Content,
					ScrollViewer sv => sv.Content,
					ContentPresenter cp => cp.Content,
					_ => null,
				};
				if( content is DependencyObject node )
					stack.Push( node );
				continue;
			}
			foreach( DependencyObject child in UiInspector.ChildrenOf( current ).Reverse() )
				stack.Push( child );
		}
	}

	public static LiveViewModel Get( string key )
	{
		List<LiveViewModel> all = Discover();
		return all.FirstOrDefault( v => string.Equals( v.Key, key, StringComparison.OrdinalIgnoreCase ) )
			?? all.FirstOrDefault( v => string.Equals( v.Key.Replace( "ViewModel", "" ), key, StringComparison.OrdinalIgnoreCase ) )
			?? all.FirstOrDefault( v => v.Key.Contains( key, StringComparison.OrdinalIgnoreCase ) )
			?? throw UiInspector.NotFound(
				$"no live view model '{key}'. Open its page first (nav.go). Live: {string.Join( ", ", all.Select( static v => v.Key ) )}" );
	}

	// ------------------------------------------------------------------ describe & read

	public static JsonObject Describe( LiveViewModel vm, bool includeValues )
	{
		Type type = vm.Instance.GetType();
		return new JsonObject
		{
			[ "key" ] = vm.Key,
			[ "type" ] = type.FullName,
			[ "page" ] = vm.Page,
			[ "windowId" ] = vm.WindowId,
			[ "commands" ] = DescribeCommands( vm.Instance, type ),
			[ "properties" ] = DescribeProperties( vm.Instance, type, includeValues ),
			[ "methods" ] = new JsonArray( [ .. PublicMethods( type ).Select( static m => (JsonNode)new JsonObject
			{
				[ "name" ] = m.Name,
				[ "parameters" ] = new JsonArray( [ .. m.GetParameters().Select( static a => (JsonNode)new JsonObject
				{
					[ "name" ] = a.Name,
					[ "type" ] = FriendlyName( a.ParameterType ),
					[ "optional" ] = a.IsOptional,
				} ) ] ),
				[ "returns" ] = FriendlyName( m.ReturnType ),
			} ) ] ),
		};
	}

	private static JsonArray DescribeCommands( object instance, Type type )
	{
		JsonArray commands = [];
		foreach( PropertyInfo p in CommandProperties( type ) )
		{
			if( UiInspector.SafeGet( () => p.GetValue( instance ) as ICommand ) is not { } command )
				continue;
			JsonObject c = new() { [ "name" ] = p.Name };
			if( ParameterTypeOf( command ) is { } paramType )
				c[ "parameterType" ] = paramType.Name;
			else
				c[ "canExecute" ] = UiInspector.SafeGet( () => command.CanExecute( null ) );
			if( command is IAsyncRelayCommand asyncCmd )
			{
				c[ "async" ] = true;
				c[ "isRunning" ] = asyncCmd.IsRunning;
			}
			commands.Add( c );
		}
		return commands;
	}

	private static JsonArray DescribeProperties( object instance, Type type, bool includeValues )
	{
		JsonArray properties = [];
		AutomationJson.SnapshotLimits limits = new( MaxDepth: 2, MaxItems: 20, MaxStringLength: 2000 );
		foreach( PropertyInfo p in AutomationJson.PropertiesOf( type ) )
		{
			if( typeof( ICommand ).IsAssignableFrom( p.PropertyType ) || AutomationJson.IsOpaque( p.PropertyType ) )
				continue;
			JsonObject json = new()
			{
				[ "name" ] = p.Name,
				[ "type" ] = FriendlyName( p.PropertyType ),
				[ "writable" ] = p.SetMethod is { IsPublic: true },
			};
			if( includeValues )
			{
				object? value = UiInspector.SafeGet( () => p.GetValue( instance ) );
				if( value is ICollection col )
					json[ "count" ] = col.Count;
				else
					json[ "value" ] = AutomationJson.ToNode( value, limits );
			}
			properties.Add( json );
		}
		return properties;
	}

	public static JsonNode? ReadProperty( LiveViewModel vm, string name, int maxItems, int offset )
	{
		object? value = FindProperty( vm, name ).GetValue( vm.Instance );
		if( value is IEnumerable items and not string and not IDictionary )
		{
			return new JsonObject
			{
				[ "total" ] = value is ICollection col ? col.Count : null,
				[ "offset" ] = offset,
				[ "items" ] = AutomationJson.ToNode(
					items.Cast<object?>().Skip( offset ).Take( maxItems ).ToList(),
					new AutomationJson.SnapshotLimits( MaxDepth: 3, MaxItems: maxItems ) ),
			};
		}
		return AutomationJson.ToNode( value, new AutomationJson.SnapshotLimits( MaxDepth: 4, MaxItems: maxItems ) );
	}

	// ------------------------------------------------------------------ act

	public static async Task<object?> InvokeCommandAsync( LiveViewModel vm, string name, JsonElement parameter, bool wait )
	{
		Type vmType = vm.Instance.GetType();
		PropertyInfo p = CommandProperties( vmType ).FirstOrDefault( c => NameMatches( c.Name, name, "Command" ) )
			?? throw UiInspector.NotFound(
				$"'{vm.Key}' has no command '{name}'. Commands: {string.Join( ", ", CommandProperties( vmType ).Select( static c => c.Name ) )}" );
		ICommand command = p.GetValue( vm.Instance ) as ICommand
			?? throw UiInspector.NotFound( $"command '{p.Name}' is null" );

		object? arg = ParameterTypeOf( command ) is { } paramType
			? ConvertArgument( vm, parameter, paramType, p.Name )
			: parameter.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)
				? Core.Odoo.OdooValues.FromJson( parameter )
				: null;

		if( !command.CanExecute( arg ) )
			throw UiInspector.BusyError( $"'{p.Name}' cannot execute right now (disabled, already running, or nothing selected)" );

		if( command is IAsyncRelayCommand asyncCommand )
		{
			Task running = asyncCommand.ExecuteAsync( arg );
			if( wait )
				await running;
			return new
			{
				command = p.Name,
				completed = running.IsCompleted,
				faulted = running.IsFaulted,
				error = running.Exception?.GetBaseException().Message,
			};
		}
		command.Execute( arg );
		return new { command = p.Name, completed = true };
	}

	public static object? SetProperty( LiveViewModel vm, string name, JsonElement value )
	{
		PropertyInfo p = FindProperty( vm, name );
		if( p.SetMethod is not { IsPublic: true } )
			throw UiInspector.InvalidArg( $"'{vm.Key}.{p.Name}' is read-only" );
		p.SetValue( vm.Instance, ConvertArgument( vm, value, p.PropertyType, p.Name ) );
		return new
		{
			property = p.Name,
			value = AutomationJson.ToNode( UiInspector.SafeGet( () => p.GetValue( vm.Instance ) ), AutomationJson.SnapshotLimits.Shallow ),
		};
	}

	public static async Task<object?> CallMethodAsync( LiveViewModel vm, string name, JsonElement args )
	{
		List<MethodInfo> candidates = PublicMethods( vm.Instance.GetType() )
			.Where( m => string.Equals( m.Name, name, StringComparison.OrdinalIgnoreCase ) )
			.ToList();
		if( candidates.Count == 0 )
			throw UiInspector.NotFound( $"'{vm.Key}' has no public method '{name}'" );

		int supplied = args.ValueKind switch
		{
			JsonValueKind.Array => args.GetArrayLength(),
			JsonValueKind.Object => args.EnumerateObject().Count(),
			JsonValueKind.Undefined or JsonValueKind.Null => 0,
			_ => 1,
		};
		MethodInfo method = candidates.FirstOrDefault( m => m.GetParameters().Length == supplied )
			?? candidates.FirstOrDefault( m =>
				m.GetParameters().Count( static p => !p.IsOptional ) <= supplied && supplied <= m.GetParameters().Length )
			?? throw UiInspector.InvalidArg( $"no overload of '{name}' takes {supplied} argument(s)" );

		object? result;
		try
		{
			result = method.Invoke( vm.Instance, BindMethodArguments( vm, method.GetParameters(), args ) );
		}
		catch( TargetInvocationException tie ) when( tie.InnerException is not null )
		{
			ExceptionDispatchInfo.Capture( tie.InnerException ).Throw();
			throw;
		}
		if( result is Task task )
		{
			await task;
			Type t = task.GetType();
			result = t.IsGenericType && t.GetProperty( "Result" ) is { } rp && rp.PropertyType.Name != "VoidTaskResult"
				? rp.GetValue( task )
				: null;
		}
		return new { method = method.Name, result = AutomationJson.ToNode( result ) };
	}

	private static object?[] BindMethodArguments( LiveViewModel vm, ParameterInfo[] parameters, JsonElement args )
	{
		object?[] values = new object?[ parameters.Length ];
		for( int i = 0; i < parameters.Length; i++ )
		{
			ParameterInfo param = parameters[ i ];
			JsonElement raw = args.ValueKind switch
			{
				JsonValueKind.Array when i < args.GetArrayLength() => args[ i ],
				JsonValueKind.Object when args.TryGetProperty( param.Name!, out JsonElement named ) => named,
				JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.Array or JsonValueKind.Object => default,
				_ => i == 0 ? args : default,
			};
			values[ i ] = raw.ValueKind != JsonValueKind.Undefined
				? ConvertArgument( vm, raw, param.ParameterType, param.Name ?? $"arg{i}" )
				: param.ParameterType == typeof( CancellationToken ) ? CancellationToken.None
				: param.IsOptional ? ( param.DefaultValue is DBNull ? null : param.DefaultValue )
				: throw UiInspector.InvalidArg( $"missing argument '{param.Name}' ({FriendlyName( param.ParameterType )})" );
		}
		return values;
	}

	// ------------------------------------------------------------------ conversion & reflection

	public static object? ConvertArgument( LiveViewModel vm, JsonElement value, Type target, string what )
	{
		Type underlying = Nullable.GetUnderlyingType( target ) ?? target;
		try
		{
			if( AutomationJson.IsScalar( underlying ) || underlying == typeof( object ) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined )
				return AutomationJson.ConvertTo( value, target );

			if( value.ValueKind == JsonValueKind.Array && ElementTypeOf( underlying ) is { } elementType && !AutomationJson.IsScalar( elementType ) )
			{
				IList list = (IList)Activator.CreateInstance( typeof( List<> ).MakeGenericType( elementType ) )!;
				foreach( JsonElement item in value.EnumerateArray() )
				{
					list.Add( ResolveItemOrNull( vm, item, elementType )
						?? throw UiInspector.NotFound( $"no {elementType.Name} matching {item.GetRawText()} in {vm.Key}'s lists (for '{what}')" ) );
				}
				if( !underlying.IsArray )
					return list;
				Array array = Array.CreateInstance( elementType, list.Count );
				list.CopyTo( array, 0 );
				return array;
			}
			return ResolveItemOrNull( vm, value, underlying ) ?? AutomationJson.ConvertTo( value, target );
		}
		catch( AutomationException )
		{
			throw;
		}
		catch( Exception ex )
		{
			throw UiInspector.InvalidArg( $"'{what}' could not be converted to {FriendlyName( target )}: {ex.Message}" );
		}
	}

	private static object? ResolveItemOrNull( LiveViewModel vm, JsonElement value, Type target )
	{
		(int? id, string? name) = value.ValueKind switch
		{
			JsonValueKind.Number when value.TryGetInt32( out int n ) => ((int?)n, (string?)null),
			JsonValueKind.String => (null, value.GetString()),
			JsonValueKind.Object => (
				value.TryGetProperty( "id", out JsonElement i ) && i.TryGetInt32( out int ii ) ? ii : null,
				value.TryGetProperty( "name", out JsonElement nm ) ? nm.GetString() : null),
			_ => (null, null),
		};
		if( id is null && name is null )
			return null;

		foreach( PropertyInfo p in AutomationJson.PropertiesOf( vm.Instance.GetType() ) )
		{
			if( !typeof( IEnumerable ).IsAssignableFrom( p.PropertyType ) || p.PropertyType == typeof( string )
				|| UiInspector.SafeGet( () => p.GetValue( vm.Instance ) ) is not IEnumerable items )
				continue;
			foreach( object? item in items )
			{
				if( item is null || !target.IsInstanceOfType( item ) )
					continue;
				if( ( id is int wantedId && IdOf( item ) == wantedId )
					|| ( name is not null && string.Equals( NameOf( item ), name, StringComparison.OrdinalIgnoreCase ) ) )
					return item;
			}
		}
		return null;
	}

	private static int? IdOf( object item )
		=> IdPropertyNames
			.Select( prop => item.GetType().GetProperty( prop ) is { } p
				&& UiInspector.SafeGet( () => p.GetValue( item ) ) is int i
				? (int?)i
				: null )
			.FirstOrDefault( static i => i.HasValue );

	private static string? NameOf( object item )
		=> item.GetType().GetProperty( "Name" ) is { } p ? UiInspector.SafeGet( () => p.GetValue( item ) as string ) : item.ToString();

	private static Type? ElementTypeOf( Type type )
		=> type.IsArray ? type.GetElementType()
			: type.IsGenericType && type.GetGenericArguments() is [ var single ] && typeof( IEnumerable ).IsAssignableFrom( type ) ? single
			: null;

	private static IEnumerable<PropertyInfo> CommandProperties( Type type )
		=> type.GetProperties( BindingFlags.Public | BindingFlags.Instance )
			.Where( static p => typeof( ICommand ).IsAssignableFrom( p.PropertyType ) && p.GetIndexParameters().Length == 0 )
			.OrderBy( static p => p.Name, StringComparer.Ordinal );

	private static IEnumerable<MethodInfo> PublicMethods( Type type )
		=> type.GetMethods( BindingFlags.Public | BindingFlags.Instance )
			.Where( static m => !m.IsSpecialName
				&& !m.IsGenericMethodDefinition
				&& m.DeclaringType != typeof( object )
				&& m.DeclaringType?.Namespace?.StartsWith( "CommunityToolkit", StringComparison.Ordinal ) != true
				&& !IgnoredMethods.Contains( m.Name )
				&& m.GetCustomAttribute<CompilerGeneratedAttribute>() is null )
			.OrderBy( static m => m.Name, StringComparer.Ordinal );

	private static PropertyInfo FindProperty( LiveViewModel vm, string name )
		=> AutomationJson.PropertiesOf( vm.Instance.GetType() ).FirstOrDefault( p => string.Equals( p.Name, name, StringComparison.OrdinalIgnoreCase ) )
			?? throw UiInspector.NotFound( $"'{vm.Key}' has no public property '{name}'" );

	private static bool NameMatches( string actual, string wanted, string suffix )
		=> string.Equals( actual, wanted, StringComparison.OrdinalIgnoreCase )
			|| string.Equals( actual, wanted + suffix, StringComparison.OrdinalIgnoreCase )
			|| ( actual.EndsWith( suffix, StringComparison.Ordinal )
				&& string.Equals(
					actual[ ..^suffix.Length ].Replace( "Async", "" ),
					wanted.Replace( "Async", "" ),
					StringComparison.OrdinalIgnoreCase ) );

	private static Type? ParameterTypeOf( ICommand command )
		=> command.GetType().GetInterfaces()
			.FirstOrDefault( static i => i.IsGenericType
				&& ( i.GetGenericTypeDefinition() == typeof( IRelayCommand<> ) || i.GetGenericTypeDefinition() == typeof( IAsyncRelayCommand<> ) ) )
			?.GetGenericArguments()[ 0 ];

	public static string FriendlyName( Type type )
	{
		if( Nullable.GetUnderlyingType( type ) is { } inner )
			return FriendlyName( inner ) + "?";
		if( !type.IsGenericType )
			return type.Name;
		string name = type.Name[ ..type.Name.IndexOf( '`' ) ];
		return $"{name}<{string.Join( ", ", type.GetGenericArguments().Select( FriendlyName ) )}>";
	}
}
