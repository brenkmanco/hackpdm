using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Windows.Input;

using CommunityToolkit.Mvvm.Input;

using HackPDM.Core.Automation;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace HackPDM.Automation;

/// <summary>A live view model found in the UI.</summary>
internal sealed record LiveViewModel( string Key, object Instance, string? Page, int? WindowId );

/// <summary>
/// Exposes the app's view models to automation by reflection: every <see cref="ICommand"/> (all the
/// <c>[RelayCommand]</c> actions behind buttons and context menus), every public property (state and settable
/// inputs such as search text or filters) and every public method. New commands and properties added to a view
/// model show up automatically. All members must run on the UI thread.
/// </summary>
internal static class ViewModelAutomation
{
	private static readonly HashSet<string> IgnoredMethods = new( StringComparer.Ordinal )
	{
		"Dispose", "GetHashCode", "Equals", "ToString", "GetType", "OnPropertyChanged", "OnPropertyChanging", "SetProperty",
	};

	/// <summary>The view models of the pages currently shown in any window, plus the app-wide ones (status log, search).</summary>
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
				if( ViewModelDiscoveryPolicy.GetViewModelProperty( fe.GetType() ) is { } prop
					&& TryGet( () => prop.GetValue( fe ) ) is INotifyPropertyChanged vm )
					Add( vm, fe.GetType().Name, windowId );
			}
		}

		// app-wide view models exist even while their panel is closed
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

			if( ViewModelDiscoveryPolicy.ShouldSkipSubtreeByTypeHierarchy( current.GetType() ) )
				continue;

			if( current is Frame frame )
			{
				if( frame.Content is DependencyObject frameContent )
					stack.Push( frameContent );
				continue;
			}
			if( current is ScrollViewer scrollViewer )
			{
				if( scrollViewer.Content is DependencyObject svContent )
					stack.Push( svContent );
				continue;
			}
			if( current is ContentPresenter presenter )
			{
				if( presenter.Content is DependencyObject cpContent )
					stack.Push( cpContent );
				continue;
			}

			int count;
			try { count = VisualTreeHelper.GetChildrenCount( current ); }
			catch { continue; }
			for( int i = count - 1; i >= 0; i-- )
			{
				DependencyObject? child = null;
				try { child = VisualTreeHelper.GetChild( current, i ); }
				catch { }
				if( child is not null )
					stack.Push( child );
			}
		}
	}

	public static LiveViewModel Get( string key )
	{
		List<LiveViewModel> all = Discover();
		LiveViewModel? match = all.FirstOrDefault( v => string.Equals( v.Key, key, StringComparison.OrdinalIgnoreCase ) )
			?? all.FirstOrDefault( v => string.Equals( v.Key.Replace( "ViewModel", "" ), key, StringComparison.OrdinalIgnoreCase ) )
			?? all.FirstOrDefault( v => v.Key.Contains( key, StringComparison.OrdinalIgnoreCase ) );
		return match ?? throw new AutomationException(
			AutomationErrorCodes.NotFound,
			$"no live view model '{key}'. Open its page first (nav.go). Live: {string.Join( ", ", all.Select( v => v.Key ) )}" );
	}

	// ------------------------------------------------------------------ describe

	public static JsonObject Describe( LiveViewModel vm, bool includeValues )
	{
		Type type = vm.Instance.GetType();
		JsonArray commands = [];
		foreach( PropertyInfo p in CommandProperties( type ) )
		{
			ICommand? command = TryGet( () => p.GetValue( vm.Instance ) as ICommand );
			if( command is null )
				continue;
			JsonObject c = new() { [ "name" ] = p.Name };
			if( ParameterTypeOf( command ) is { } paramType )
				c[ "parameterType" ] = paramType.Name;
			else
				c[ "canExecute" ] = TryGet( () => command.CanExecute( null ) );
			if( command is IAsyncRelayCommand async )
			{
				c[ "async" ] = true;
				c[ "isRunning" ] = async.IsRunning;
			}
			commands.Add( c );
		}

		JsonArray properties = [];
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
				object? value = TryGet( () => p.GetValue( vm.Instance ) );
				if( value is ICollection col && value is not string )
					json[ "count" ] = col.Count;
				else
					json[ "value" ] = AutomationJson.ToNode( value, new AutomationJson.SnapshotLimits( MaxDepth: 2, MaxItems: 20, MaxStringLength: 2000 ) );
			}
			properties.Add( json );
		}

		JsonArray methods = [];
		foreach( MethodInfo m in PublicMethods( type ) )
		{
			methods.Add( new JsonObject
			{
				[ "name" ] = m.Name,
				[ "parameters" ] = new JsonArray( [ .. m.GetParameters().Select( a => (JsonNode)new JsonObject
				{
					[ "name" ] = a.Name,
					[ "type" ] = FriendlyName( a.ParameterType ),
					[ "optional" ] = a.IsOptional,
				} ) ] ),
				[ "returns" ] = FriendlyName( m.ReturnType ),
			} );
		}

		return new JsonObject
		{
			[ "key" ] = vm.Key,
			[ "type" ] = type.FullName,
			[ "page" ] = vm.Page,
			[ "windowId" ] = vm.WindowId,
			[ "commands" ] = commands,
			[ "properties" ] = properties,
			[ "methods" ] = methods,
		};
	}

	public static JsonNode? ReadProperty( LiveViewModel vm, string name, int maxItems, int offset )
	{
		PropertyInfo p = FindProperty( vm, name );
		object? value = p.GetValue( vm.Instance );
		if( value is IEnumerable items and not string and not IDictionary )
		{
			List<object?> page = items.Cast<object?>().Skip( offset ).Take( maxItems ).ToList();
			int? total = value is ICollection col ? col.Count : null;
			return new JsonObject
			{
				[ "total" ] = total,
				[ "offset" ] = offset,
				[ "items" ] = AutomationJson.ToNode( page, new AutomationJson.SnapshotLimits( MaxDepth: 3, MaxItems: maxItems ) ),
			};
		}
		return AutomationJson.ToNode( value, new AutomationJson.SnapshotLimits( MaxDepth: 4, MaxItems: maxItems ) );
	}

	// ------------------------------------------------------------------ act

	public static async Task<object?> InvokeCommandAsync( LiveViewModel vm, string name, JsonElement parameter, bool wait )
	{
		PropertyInfo p = CommandProperties( vm.Instance.GetType() ).FirstOrDefault( c => NameMatches( c.Name, name, "Command" ) )
			?? throw new AutomationException(
				AutomationErrorCodes.NotFound,
				$"'{vm.Key}' has no command '{name}'. Commands: {string.Join( ", ", CommandProperties( vm.Instance.GetType() ).Select( c => c.Name ) )}" );
		ICommand command = p.GetValue( vm.Instance ) as ICommand
			?? throw new AutomationException( AutomationErrorCodes.NotFound, $"command '{p.Name}' is null" );

		object? arg = null;
		if( ParameterTypeOf( command ) is { } paramType )
			arg = ConvertArgument( vm, parameter, paramType, p.Name );
		else if( parameter.ValueKind is not ( JsonValueKind.Undefined or JsonValueKind.Null ) )
			arg = Core.Odoo.OdooValues.FromJson( parameter );

		if( !command.CanExecute( arg ) )
			throw new AutomationException( AutomationErrorCodes.Busy, $"'{p.Name}' cannot execute right now (disabled, already running, or nothing selected)" );

		if( command is IAsyncRelayCommand asyncCommand )
		{
			Task running = asyncCommand.ExecuteAsync( arg );
			if( wait )
				await running;
			return new { command = p.Name, completed = running.IsCompleted, faulted = running.IsFaulted, error = running.Exception?.GetBaseException().Message };
		}
		command.Execute( arg );
		return new { command = p.Name, completed = true };
	}

	public static object? SetProperty( LiveViewModel vm, string name, JsonElement value )
	{
		PropertyInfo p = FindProperty( vm, name );
		if( p.SetMethod is not { IsPublic: true } )
			throw new AutomationException( AutomationErrorCodes.InvalidArguments, $"'{vm.Key}.{p.Name}' is read-only" );
		object? converted = ConvertArgument( vm, value, p.PropertyType, p.Name );
		p.SetValue( vm.Instance, converted );
		return new { property = p.Name, value = AutomationJson.ToNode( TryGet( () => p.GetValue( vm.Instance ) ), AutomationJson.SnapshotLimits.Shallow ) };
	}

	public static async Task<object?> CallMethodAsync( LiveViewModel vm, string name, JsonElement args )
	{
		List<MethodInfo> candidates = PublicMethods( vm.Instance.GetType() ).Where( m => string.Equals( m.Name, name, StringComparison.OrdinalIgnoreCase ) ).ToList();
		if( candidates.Count == 0 )
			throw new AutomationException( AutomationErrorCodes.NotFound, $"'{vm.Key}' has no public method '{name}'" );

		int supplied = args.ValueKind switch
		{
			JsonValueKind.Array => args.GetArrayLength(),
			JsonValueKind.Object => args.EnumerateObject().Count(),
			JsonValueKind.Undefined or JsonValueKind.Null => 0,
			_ => 1,
		};
		MethodInfo method = candidates.FirstOrDefault( m => m.GetParameters().Length == supplied )
			?? candidates.FirstOrDefault( m => m.GetParameters().Count( p => !p.IsOptional ) <= supplied && supplied <= m.GetParameters().Length )
			?? throw new AutomationException( AutomationErrorCodes.InvalidArguments, $"no overload of '{name}' takes {supplied} argument(s)" );

		ParameterInfo[] parameters = method.GetParameters();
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
			if( raw.ValueKind == JsonValueKind.Undefined )
			{
				if( param.ParameterType == typeof( System.Threading.CancellationToken ) )
					values[ i ] = System.Threading.CancellationToken.None;
				else if( param.IsOptional )
					values[ i ] = param.DefaultValue is DBNull ? null : param.DefaultValue;
				else
					throw new AutomationException( AutomationErrorCodes.InvalidArguments, $"missing argument '{param.Name}' ({FriendlyName( param.ParameterType )})" );
				continue;
			}
			values[ i ] = ConvertArgument( vm, raw, param.ParameterType, param.Name ?? $"arg{i}" );
		}

		object? result;
		try
		{
			result = method.Invoke( vm.Instance, values );
		}
		catch( TargetInvocationException tie ) when( tie.InnerException is not null )
		{
			System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture( tie.InnerException ).Throw();
			throw;
		}
		if( result is Task task )
		{
			await task;
			Type t = task.GetType();
			result = t.IsGenericType && t.GetProperty( "Result" ) is { } rp && rp.PropertyType.Name != "VoidTaskResult" ? rp.GetValue( task ) : null;
		}
		return new { method = method.Name, result = AutomationJson.ToNode( result ) };
	}

	// ------------------------------------------------------------------ conversion

	/// <summary>
	/// Converts a JSON argument to <paramref name="target"/>. Row/model types (e.g. EntryRow) are looked up in the
	/// view model's collections by id or name, so an agent can pass <c>42</c>, <c>"part.sldprt"</c> or
	/// <c>{"id": 42}</c> instead of a whole object.
	/// </summary>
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
					list.Add( ResolveItem( vm, item, elementType, what ) );
				if( underlying.IsArray )
				{
					Array array = Array.CreateInstance( elementType, list.Count );
					list.CopyTo( array, 0 );
					return array;
				}
				return list;
			}

			if( ResolveItemOrNull( vm, value, underlying ) is { } resolved )
				return resolved;
			return AutomationJson.ConvertTo( value, target );
		}
		catch( AutomationException )
		{
			throw;
		}
		catch( Exception e )
		{
			throw new AutomationException( AutomationErrorCodes.InvalidArguments, $"'{what}' could not be converted to {FriendlyName( target )}: {e.Message}" );
		}
	}

	private static object ResolveItem( LiveViewModel vm, JsonElement value, Type target, string what )
		=> ResolveItemOrNull( vm, value, target )
			?? throw new AutomationException( AutomationErrorCodes.NotFound, $"no {target.Name} matching {value.GetRawText()} in {vm.Key}'s lists (for '{what}')" );

	private static object? ResolveItemOrNull( LiveViewModel vm, JsonElement value, Type target )
	{
		(int? id, string? name) = value.ValueKind switch
		{
			JsonValueKind.Number when value.TryGetInt32( out int n ) => ( (int?)n, (string?)null ),
			JsonValueKind.String => ( null, value.GetString() ),
			JsonValueKind.Object => (
				value.TryGetProperty( "id", out JsonElement i ) && i.TryGetInt32( out int ii ) ? ii : null,
				value.TryGetProperty( "name", out JsonElement nm ) ? nm.GetString() : null ),
			_ => ( null, null ),
		};
		if( id is null && name is null )
			return null;

		foreach( PropertyInfo p in AutomationJson.PropertiesOf( vm.Instance.GetType() ) )
		{
			if( !typeof( IEnumerable ).IsAssignableFrom( p.PropertyType ) || p.PropertyType == typeof( string ) )
				continue;
			if( TryGet( () => p.GetValue( vm.Instance ) ) is not IEnumerable items )
				continue;
			foreach( object? item in items )
			{
				if( item is null || !target.IsInstanceOfType( item ) )
					continue;
				if( id is int wantedId && IdOf( item ) == wantedId )
					return item;
				if( name is not null && string.Equals( NameOf( item ), name, StringComparison.OrdinalIgnoreCase ) )
					return item;
			}
		}
		return null;
	}

	private static int? IdOf( object item )
	{
		foreach( string prop in (string[])[ "Id", "ID", "id", "Version", "DirectoryId" ] )
		{
			if( item.GetType().GetProperty( prop ) is { } p && TryGet( () => p.GetValue( item ) ) is int i )
				return i;
		}
		return null;
	}

	private static string? NameOf( object item )
		=> item.GetType().GetProperty( "Name" ) is { } p ? TryGet( () => p.GetValue( item ) as string ) : item.ToString();

	private static Type? ElementTypeOf( Type type )
	{
		if( type.IsArray )
			return type.GetElementType();
		if( type.IsGenericType && type.GetGenericArguments() is [ var single ] && typeof( IEnumerable ).IsAssignableFrom( type ) )
			return single;
		return null;
	}

	// ------------------------------------------------------------------ reflection helpers

	private static IEnumerable<PropertyInfo> CommandProperties( Type type )
		=> type.GetProperties( BindingFlags.Public | BindingFlags.Instance )
			.Where( p => typeof( ICommand ).IsAssignableFrom( p.PropertyType ) && p.GetIndexParameters().Length == 0 )
			.OrderBy( p => p.Name, StringComparer.Ordinal );

	private static IEnumerable<MethodInfo> PublicMethods( Type type )
		=> type.GetMethods( BindingFlags.Public | BindingFlags.Instance )
			.Where( m => !m.IsSpecialName
				&& !m.IsGenericMethodDefinition
				&& m.DeclaringType != typeof( object )
				&& m.DeclaringType?.Namespace?.StartsWith( "CommunityToolkit", StringComparison.Ordinal ) != true
				&& !IgnoredMethods.Contains( m.Name )
				&& m.GetCustomAttribute<CompilerGeneratedAttribute>() is null )
			.OrderBy( m => m.Name, StringComparer.Ordinal );

	private static PropertyInfo FindProperty( LiveViewModel vm, string name )
		=> AutomationJson.PropertiesOf( vm.Instance.GetType() ).FirstOrDefault( p => string.Equals( p.Name, name, StringComparison.OrdinalIgnoreCase ) )
			?? throw new AutomationException( AutomationErrorCodes.NotFound, $"'{vm.Key}' has no public property '{name}'" );

	private static bool NameMatches( string actual, string wanted, string suffix )
		=> string.Equals( actual, wanted, StringComparison.OrdinalIgnoreCase )
			|| string.Equals( actual, wanted + suffix, StringComparison.OrdinalIgnoreCase )
			|| ( actual.EndsWith( suffix, StringComparison.Ordinal ) && string.Equals( actual[ ..^suffix.Length ].Replace( "Async", "" ), wanted.Replace( "Async", "" ), StringComparison.OrdinalIgnoreCase ) );

	private static Type? ParameterTypeOf( ICommand command )
	{
		foreach( Type i in command.GetType().GetInterfaces() )
		{
			if( i.IsGenericType && ( i.GetGenericTypeDefinition() == typeof( IRelayCommand<> ) || i.GetGenericTypeDefinition() == typeof( IAsyncRelayCommand<> ) ) )
				return i.GetGenericArguments()[ 0 ];
		}
		return null;
	}

	public static string FriendlyName( Type type )
	{
		if( Nullable.GetUnderlyingType( type ) is { } inner )
			return FriendlyName( inner ) + "?";
		if( !type.IsGenericType )
			return type.Name;
		string name = type.Name[ ..type.Name.IndexOf( '`' ) ];
		return $"{name}<{string.Join( ", ", type.GetGenericArguments().Select( FriendlyName ) )}>";
	}

	private static T? TryGet<T>( Func<T> getter )
	{
		try { return getter(); }
		catch { return default; }
	}
}
