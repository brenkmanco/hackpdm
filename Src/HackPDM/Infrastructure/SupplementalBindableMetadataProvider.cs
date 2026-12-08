#if !WINDOWS
using System;
using System.Threading;

using Microsoft.UI.Xaml.Controls;

using Uno.UI.DataBinding;

using WinUI.TableView;

namespace HackPDM.Infrastructure;

/// <summary>
/// Wraps Uno's generated <see cref="IBindableMetadataProvider"/> to supply static, zero-reflection
/// binding metadata for public framework and third-party types that lack <c>[Bindable]</c>.
/// </summary>
internal sealed class SupplementalBindableMetadataProvider( IBindableMetadataProvider inner ) : IBindableMetadataProvider
{
	private static readonly string? ToolTipServiceFullName = typeof( ToolTipService ).FullName;
	private static readonly string? TableViewFilterItemFullName = typeof( TableViewFilterItem ).FullName;

	private IBindableType? _toolTipServiceType;
	private IBindableType? _tableViewFilterItemType;

	internal static void Install()
	{
		if( BindableMetadata.Provider is { } existing and not SupplementalBindableMetadataProvider )
			BindableMetadata.Provider = new SupplementalBindableMetadataProvider( existing );
	}

	public IBindableType? GetBindableTypeByType( Type type )
		=> Resolve( type == typeof( ToolTipService ), type == typeof( TableViewFilterItem ) )
			?? inner.GetBindableTypeByType( type );

	public IBindableType? GetBindableTypeByFullName( string fullName )
		=> Resolve(
				string.Equals( fullName, ToolTipServiceFullName, StringComparison.Ordinal ),
				string.Equals( fullName, TableViewFilterItemFullName, StringComparison.Ordinal ) )
			?? inner.GetBindableTypeByFullName( fullName );

	private IBindableType? Resolve( bool isToolTip, bool isFilterItem )
	{
		if( isToolTip )
			return GetOrBuild( ref _toolTipServiceType, BuildToolTipServiceType );
		if( isFilterItem )
			return GetOrBuild( ref _tableViewFilterItemType, BuildTableViewFilterItemType );
		return null;
	}

	private static IBindableType GetOrBuild( ref IBindableType? cache, Func<IBindableType> build )
	{
		if( Volatile.Read( ref cache ) is { } existing )
			return existing;
		Interlocked.CompareExchange( ref cache, build(), null );
		return Volatile.Read( ref cache )!;
	}

	private static BindableType BuildToolTipServiceType()
	{
		BindableType type = new( 3, typeof( ToolTipService ) );
		type.AddProperty( ToolTipService.ToolTipProperty );
		type.AddProperty( ToolTipService.PlacementProperty );
		type.AddProperty( ToolTipService.PlacementTargetProperty );
		return type;
	}

	private static BindableType BuildTableViewFilterItemType()
	{
		BindableType type = new( 5, typeof( TableViewFilterItem ) );
		AddProp(
			type, nameof( TableViewFilterItem.IsSelected ),
			static i => i.IsSelected, static ( i, v ) => i.IsSelected = v );
		AddProp<object?>( type, nameof( TableViewFilterItem.Value ), static i => i.Value );
		AddProp( type, nameof( TableViewFilterItem.ValueText ), static i => i.ValueText );
		AddProp( type, nameof( TableViewFilterItem.Count ), static i => i.Count, static ( i, v ) => i.Count = v );
		AddProp( type, nameof( TableViewFilterItem.ShowCount ), static i => i.ShowCount );
		return type;
	}

	private static void AddProp<T>(
		BindableType type,
		string name,
		Func<TableViewFilterItem, T> getter,
		Action<TableViewFilterItem, T>? setter = null )
		=> type.AddProperty<T>(
			name,
			( instance, _ ) => getter( (TableViewFilterItem)instance )!,
			setter is null ? null : ( instance, value, _ ) =>
			{
				if( value is T typed )
					setter( (TableViewFilterItem)instance, typed );
			} );
}
#endif
