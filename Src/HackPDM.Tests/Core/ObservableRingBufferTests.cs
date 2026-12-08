using System.Collections;
using System.Collections.Specialized;

namespace HackPDM.Tests.Core;

public sealed class ObservableRingBufferTests
{
	[Fact]
	public void ImplementsNonGenericIList_ForWinUiItemsControls()
	{
		IList list = new ObservableRingBuffer<string>( 3 );
		Assert.Equal( 0, list.Add( "one" ) );
		Assert.Equal( 1, list.Add( "two" ) );
		Assert.Equal( 2, list.Count );
		Assert.Equal( "one", list[ 0 ] );
		Assert.Equal( "two", list[ 1 ] );
		Assert.True( list.Contains( "one" ) );
		Assert.Equal( 1, list.IndexOf( "two" ) );
	}

	[Fact]
	public void NewestFirst_PrependsAtZeroAndDropsOldestAtEndWithConsistentCount()
	{
		ObservableRingBuffer<string> buffer = new( 3, newestFirst: true );
		List<(NotifyCollectionChangedAction Action, int Index, int CountDuringEvent, string? Item)> events = [];
		buffer.CollectionChanged += ( _, e ) =>
		{
			int idx = e.Action == NotifyCollectionChangedAction.Remove ? e.OldStartingIndex : e.NewStartingIndex;
			string? item = ( e.Action == NotifyCollectionChangedAction.Remove ? e.OldItems?[ 0 ] : e.NewItems?[ 0 ] ) as string;
			events.Add( ( e.Action, idx, buffer.Count, item ) );
		};

		foreach( string item in new[] { "first", "second", "third" } )
			buffer.Add( item );
		Assert.Equal( [ "third", "second", "first" ], buffer );

		buffer.Add( "fourth" );
		Assert.Equal( [ "fourth", "third", "second" ], buffer );
		Assert.Equal( 3, buffer.Count );
		Assert.Equal( ( NotifyCollectionChangedAction.Remove, 2, 2, "first" ), events[ ^2 ] );
		Assert.Equal( ( NotifyCollectionChangedAction.Add, 0, 3, "fourth" ), events[ ^1 ] );
	}

	[Fact]
	public void NewestFirst_AddRange_SmallAndLargeBatchesKeepNewestAtZero()
	{
		ObservableRingBuffer<int> buffer = new( 6, newestFirst: true );
		int resetCount = 0;
		buffer.CollectionChanged += ( _, e ) =>
		{
			if( e.Action == NotifyCollectionChangedAction.Reset )
				resetCount++;
		};

		buffer.AddRange( [ 1, 2, 3, 4, 5 ] );
		Assert.Equal( [ 5, 4, 3, 2, 1 ], buffer );
		Assert.Equal( 0, resetCount );

		ObservableRingBuffer<int> larger = new( 14, newestFirst: true );
		int largerResets = 0;
		larger.CollectionChanged += ( _, e ) =>
		{
			if( e.Action == NotifyCollectionChangedAction.Reset )
				largerResets++;
		};
		larger.AddRange( [ 1, 2, 3 ] );
		larger.AddRange( [ 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15 ] );
		Assert.Equal<int>( [ 15, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2 ], larger );
		Assert.Equal( 1, largerResets );

		buffer.AddRange( [ 10, 11, 12, 13, 14, 15, 16 ] );
		Assert.Equal( [ 16, 15, 14, 13, 12, 11 ], buffer );
		Assert.Equal( 1, resetCount );
	}

	[Theory]
	[InlineData( false, new[] { 3, 4, 5 }, new[] { 4, 5, 6 } )]
	[InlineData( true, new[] { 5, 4, 3 }, new[] { 6, 5, 4 } )]
	public void Resize_KeepsNewestItemsAndPreservesOrder( bool newestFirst, int[] expectedAfterResize, int[] expectedAfterAdd )
	{
		ObservableRingBuffer<int> buffer = new( 5, newestFirst );
		for( int i = 1; i <= 5; i++ )
			buffer.Add( i );

		NotifyCollectionChangedAction? action = null;
		buffer.CollectionChanged += ( _, e ) => action = e.Action;
		buffer.Resize( 3 );

		Assert.Equal( 3, buffer.Capacity );
		Assert.Equal( expectedAfterResize, buffer );
		Assert.Equal( NotifyCollectionChangedAction.Reset, action );

		buffer.Add( 6 );
		Assert.Equal( expectedAfterAdd, buffer );
	}

	[Fact]
	public void CopyTo_CopiesWrappedNewestFirstItemsInLogicalOrder()
	{
		ObservableRingBuffer<int> buffer = new( 4, newestFirst: true );
		for( int i = 1; i <= 6; i++ )
			buffer.Add( i );

		int[] dest = new int[ 6 ];
		buffer.CopyTo( dest, 1 );
		Assert.Equal( [ 0, 6, 5, 4, 3, 0 ], dest );
	}

	[Theory]
	[InlineData( true )]
	[InlineData( false )]
	public void CapacityOne_ReplacesSingleSlotCleanly( bool newestFirst )
	{
		ObservableRingBuffer<string> buffer = new( 1, newestFirst );
		buffer.Add( "a" );
		buffer.Add( "b" );
		Assert.Equal( [ "b" ], buffer );
	}
}
