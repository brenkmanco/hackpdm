using System.Collections;
using System.Collections.Specialized;
using System.ComponentModel;

namespace HackPDM.Core.Services;

/// <summary>Fixed-capacity circular list dropping its oldest item in O(1), supporting oldest-first or newest-first binding.</summary>
public sealed class ObservableRingBuffer<T>
	: IList<T>, IReadOnlyList<T>, IList, INotifyCollectionChanged, INotifyPropertyChanged
{
	private const int InitialAllocation = 16;
	private const int ShrinkClearThreshold = 4096;
	private const int IncrementalBatchLimit = 10;

	private static readonly PropertyChangedEventArgs CountChangedArgs = new( nameof( Count ) );
	private static readonly PropertyChangedEventArgs CapacityChangedArgs = new( nameof( Capacity ) );
	private static readonly PropertyChangedEventArgs IndexerChangedArgs = new( "Item[]" );
	private static readonly NotifyCollectionChangedEventArgs ResetChangedArgs =
		new( NotifyCollectionChangedAction.Reset );

	private readonly object _gate = new();
	private T[] _buffer = [];
	private int _head;
	private int _count;
	private int _capacity;

	public int Capacity
	{
		get
		{
			lock( _gate )
				return _capacity;
		}
	}

	public int Count
	{
		get
		{
			lock( _gate )
				return _count;
		}
	}

	public bool NewestFirst { get; }
	public bool IsReadOnly => false;
	bool IList.IsFixedSize => false;
	bool ICollection.IsSynchronized => true;
	object ICollection.SyncRoot => _gate;

	public event NotifyCollectionChangedEventHandler? CollectionChanged;
	public event PropertyChangedEventHandler? PropertyChanged;

	public ObservableRingBuffer( int capacity = 10, bool newestFirst = false )
	{
		if( capacity <= 0 )
			throw new ArgumentOutOfRangeException( nameof( capacity ), "Capacity must be greater than zero." );
		_capacity = capacity;
		NewestFirst = newestFirst;
	}

	public T this[ int index ]
	{
		get
		{
			lock( _gate )
			{
				ValidateIndex( index );
				return _buffer[ PhysicalIndex( index ) ]!;
			}
		}
		set
		{
			lock( _gate )
			{
				ValidateIndex( index );
				int physical = PhysicalIndex( index );
				T oldItem = _buffer[ physical ];
				_buffer[ physical ] = value;
				PropertyChanged?.Invoke( this, IndexerChangedArgs );
				CollectionChanged?.Invoke(
					this, new NotifyCollectionChangedEventArgs( NotifyCollectionChangedAction.Replace, value, oldItem, index ) );
			}
		}
	}

	public void Add( T item )
	{
		lock( _gate )
		{
			bool evicted = _count >= _capacity;
			if( !evicted )
			{
				EnsureBufferFor( _count + 1 );
			}
			else
			{
				int removedIndex = NewestFirst ? _count - 1 : 0;
				int slot = NewestFirst ? StepBack( _head, _buffer.Length ) : _head;
				T removed = _buffer[ slot ];
				_buffer[ slot ] = default!;
				if( !NewestFirst )
					_head = StepForward( _head, _buffer.Length );
				_count--;
				CollectionChanged?.Invoke(
					this, new NotifyCollectionChangedEventArgs( NotifyCollectionChangedAction.Remove, removed, removedIndex ) );
			}

			int addedIndex = WriteUncheckedLocked( item );
			if( !evicted )
				PropertyChanged?.Invoke( this, CountChangedArgs );
			PropertyChanged?.Invoke( this, IndexerChangedArgs );
			CollectionChanged?.Invoke(
				this, new NotifyCollectionChangedEventArgs( NotifyCollectionChangedAction.Add, item, addedIndex ) );
		}
	}

	public void AddRange( IReadOnlyList<T> items )
	{
		ArgumentNullException.ThrowIfNull( items );
		lock( _gate )
		{
			int batchCount = items.Count;
			if( batchCount == 0 )
				return;
			if( batchCount <= IncrementalBatchLimit && batchCount < _capacity )
			{
				if( _count < _capacity )
					EnsureBufferFor( Math.Min( _count + batchCount, _capacity ) );
				for( int i = 0; i < batchCount; i++ )
					Add( items[ i ] );
				return;
			}

			if( batchCount >= _capacity )
			{
				EnsureBufferFor( _capacity );
				int start = batchCount - _capacity;
				for( int i = 0; i < _capacity; i++ )
					_buffer[ i ] = items[ NewestFirst ? batchCount - 1 - i : start + i ];
				_head = 0;
				_count = _capacity;
			}
			else
			{
				EnsureBufferFor( Math.Min( _count + batchCount, _capacity ) );
				int len = _buffer.Length;
				for( int i = 0; i < batchCount; i++ )
				{
					if( _count < _capacity )
						WriteUncheckedLocked( items[ i ] );
					else if( NewestFirst )
					{
						_head = StepBack( _head, len );
						_buffer[ _head ] = items[ i ];
					}
					else
					{
						_buffer[ _head ] = items[ i ];
						_head = StepForward( _head, len );
					}
				}
			}
			NotifyReset();
		}
	}

	public void Clear()
	{
		lock( _gate )
		{
			if( _count == 0 )
				return;
			if( _buffer.Length > ShrinkClearThreshold )
				_buffer = [];
			else
				Array.Clear( _buffer, 0, _buffer.Length );
			_head = 0;
			_count = 0;
			NotifyReset();
		}
	}

	public void Resize( int newCapacity )
	{
		if( newCapacity <= 0 )
			throw new ArgumentOutOfRangeException( nameof( newCapacity ), "Capacity must be greater than zero." );
		lock( _gate )
		{
			if( newCapacity == _capacity )
				return;
			int previousCount = _count;
			if( _count == 0 )
			{
				if( _buffer.Length > newCapacity )
					_buffer = [];
			}
			else if( _count > newCapacity || _buffer.Length > newCapacity )
			{
				int keep = Math.Min( _count, newCapacity );
				T[] next = new T[ newCapacity ];
				CopyToCore( next, 0, NewestFirst ? 0 : _count - keep, keep );
				_buffer = next;
				_head = 0;
				_count = keep;
			}
			_capacity = newCapacity;
			PropertyChanged?.Invoke( this, CapacityChangedArgs );
			if( _count != previousCount )
				NotifyReset();
		}
	}

	public IEnumerator<T> GetEnumerator()
	{
		T[] snapshot;
		lock( _gate )
		{
			if( _count == 0 )
				return Enumerable.Empty<T>().GetEnumerator();
			snapshot = new T[ _count ];
			CopyToCore( snapshot, 0, 0, _count );
		}
		return ( (IEnumerable<T>)snapshot ).GetEnumerator();
	}

	IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

	public int IndexOf( T item )
	{
		EqualityComparer<T> comparer = EqualityComparer<T>.Default;
		lock( _gate )
		{
			for( int i = 0; i < _count; i++ )
			{
				if( comparer.Equals( _buffer[ PhysicalIndex( i ) ], item ) )
					return i;
			}
			return -1;
		}
	}

	public bool Contains( T item ) => IndexOf( item ) >= 0;

	public void CopyTo( T[] array, int arrayIndex )
	{
		ArgumentNullException.ThrowIfNull( array );
		ArgumentOutOfRangeException.ThrowIfNegative( arrayIndex );
		lock( _gate )
		{
			EnsureDestinationFits( array, arrayIndex );
			CopyToCore( array, arrayIndex, 0, _count );
		}
	}

	public bool Remove( T item )
		=> throw new NotSupportedException( "Arbitrary removes are not supported on RingBuffers." );
	public void Insert( int index, T item )
		=> throw new NotSupportedException( "Arbitrary inserts are not supported on RingBuffers." );
	public void RemoveAt( int index )
		=> throw new NotSupportedException( "Arbitrary removes are not supported on RingBuffers." );

	object? IList.this[ int index ]
	{
		get => this[ index ];
		set => this[ index ] = (T)value!;
	}

	int IList.Add( object? value )
	{
		lock( _gate )
		{
			Add( (T)value! );
			return NewestFirst ? 0 : _count - 1;
		}
	}

	bool IList.Contains( object? value ) => value is T item && Contains( item );
	int IList.IndexOf( object? value ) => value is T item ? IndexOf( item ) : -1;
	void IList.Insert( int index, object? value ) => Insert( index, (T)value! );
	void IList.Remove( object? value ) => Remove( default! );
	void IList.RemoveAt( int index ) => RemoveAt( index );

	void ICollection.CopyTo( Array array, int index )
	{
		ArgumentNullException.ThrowIfNull( array );
		ArgumentOutOfRangeException.ThrowIfNegative( index );
		if( array is T[] typed )
		{
			CopyTo( typed, index );
			return;
		}
		lock( _gate )
		{
			EnsureDestinationFits( array, index );
			for( int i = 0; i < _count; i++ )
				array.SetValue( _buffer[ PhysicalIndex( i ) ], index + i );
		}
	}

	private static int StepBack( int index, int length ) => index == 0 ? length - 1 : index - 1;
	private static int StepForward( int index, int length ) => index + 1 == length ? 0 : index + 1;

	private int WriteUncheckedLocked( T item )
	{
		int addedIndex;
		if( NewestFirst )
		{
			_head = StepBack( _head, _buffer.Length );
			_buffer[ _head ] = item;
			addedIndex = 0;
		}
		else
		{
			addedIndex = _count;
			_buffer[ PhysicalIndex( addedIndex ) ] = item;
		}
		_count++;
		return addedIndex;
	}

	private int PhysicalIndex( int logicalIndex )
	{
		int raw = _head + logicalIndex;
		return raw >= _buffer.Length ? raw - _buffer.Length : raw;
	}

	private void EnsureBufferFor( int needed )
	{
		int target = Math.Min( needed, _capacity );
		if( _buffer.Length >= target )
			return;
		int grown = _buffer.Length == 0
			? InitialAllocation
			: ( _buffer.Length > _capacity / 2 ? _capacity : _buffer.Length * 2 );
		T[] next = new T[ Math.Clamp( grown, target, _capacity ) ];
		if( _count > 0 )
			CopyToCore( next, 0, 0, _count );
		_buffer = next;
		_head = 0;
	}

	private void CopyToCore( T[] destination, int destIndex, int logicalStart, int length )
	{
		if( length <= 0 )
			return;
		int start = PhysicalIndex( logicalStart );
		int first = Math.Min( length, _buffer.Length - start );
		Array.Copy( _buffer, start, destination, destIndex, first );
		if( length > first )
			Array.Copy( _buffer, 0, destination, destIndex + first, length - first );
	}

	private void ValidateIndex( int index )
	{
		if( (uint)index >= (uint)_count )
			throw new ArgumentOutOfRangeException( nameof( index ), "Index was out of range." );
	}

	private void EnsureDestinationFits( Array array, int index )
	{
		if( array.Length - index < _count )
			throw new ArgumentException( "Destination array is not long enough to copy all items.", nameof( array ) );
	}

	private void NotifyReset()
	{
		PropertyChanged?.Invoke( this, CountChangedArgs );
		PropertyChanged?.Invoke( this, IndexerChangedArgs );
		CollectionChanged?.Invoke( this, ResetChangedArgs );
	}
}
