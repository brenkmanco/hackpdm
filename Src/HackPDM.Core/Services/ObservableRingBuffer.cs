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

	private static readonly PropertyChangedEventArgs s_countChangedArgs = new( nameof( Count ) );
	private static readonly PropertyChangedEventArgs s_capacityChangedArgs = new( nameof( Capacity ) );
	private static readonly PropertyChangedEventArgs s_indexerChangedArgs = new( "Item[]" );
	private static readonly NotifyCollectionChangedEventArgs s_resetChangedArgs =
		new( NotifyCollectionChangedAction.Reset );

	private readonly record struct IncrementalAddNotification(
		bool Evicted,
		T Removed,
		int RemovedIndex,
		T Added,
		int AddedIndex );

	private readonly Lock _gate = new();
	private T[] _buffer = [];
	private int _head;
	private int _count;
	private int _capacity;

	public int Capacity {
		get {
			lock( this._gate ) {
				return this._capacity;
			}
		}
	}

	public int Count {
		get {
			lock( this._gate ) {
				return this._count;
			}
		}
	}

	public bool NewestFirst { get; }
	public bool IsReadOnly => false;
	bool IList.IsFixedSize => false;
	bool ICollection.IsSynchronized => false;
	object ICollection.SyncRoot => this;

	public event NotifyCollectionChangedEventHandler? CollectionChanged;
	public event PropertyChangedEventHandler? PropertyChanged;

	public ObservableRingBuffer( int capacity = 10, bool newestFirst = false )
	{
		if( capacity <= 0 ) {
			throw new ArgumentOutOfRangeException( nameof( capacity ), "Capacity must be greater than zero." );
		}
		this._capacity = capacity;
		this.NewestFirst = newestFirst;
	}

	public T this[ int index ] {
		get {
			lock( this._gate ) {
				this.ValidateIndex( index );
				return this._buffer[ this.PhysicalIndex( index ) ]!;
			}
		}
		set {
			T oldItem;
			lock( this._gate ) {
				this.ValidateIndex( index );
				int physical = this.PhysicalIndex( index );
				oldItem = this._buffer[ physical ];
				this._buffer[ physical ] = value;
			}
			this.PropertyChanged?.Invoke( this, s_indexerChangedArgs );
			this.CollectionChanged?.Invoke(
				this,
				new NotifyCollectionChangedEventArgs( NotifyCollectionChangedAction.Replace, value, oldItem, index ) );
		}
	}

	public void Add( T item )
	{
		_ = this.AddCore( item );
	}

	public void AddRange( IReadOnlyList<T> items )
	{
		ArgumentNullException.ThrowIfNull( items );
		int batchCount = items.Count;
		if( batchCount == 0 ) {
			return;
		}

		IncrementalAddNotification[]? incremental = null;
		bool notifyReset = false;
		lock( this._gate ) {
			if( batchCount <= IncrementalBatchLimit && batchCount < this._capacity ) {
				if( this._count < this._capacity ) {
					this.EnsureBufferFor( Math.Min( this._count + batchCount, this._capacity ) );
				}
				incremental = new IncrementalAddNotification[ batchCount ];
				for( int i = 0; i < batchCount; i++ ) {
					incremental[ i ] = this.AddItemLocked( items[ i ] );
				}
			} else if( batchCount >= this._capacity ) {
				this.EnsureBufferFor( this._capacity );
				int start = batchCount - this._capacity;
				for( int i = 0; i < this._capacity; i++ ) {
					this._buffer[ i ] = items[ this.NewestFirst ? batchCount - 1 - i : start + i ];
				}
				this._head = 0;
				this._count = this._capacity;
				notifyReset = true;
			} else {
				this.EnsureBufferFor( Math.Min( this._count + batchCount, this._capacity ) );
				int len = this._buffer.Length;
				for( int i = 0; i < batchCount; i++ ) {
					if( this._count < this._capacity ) {
						this.WriteUncheckedLocked( items[ i ] );
					} else if( this.NewestFirst ) {
						this._head = StepBack( this._head, len );
						this._buffer[ this._head ] = items[ i ];
					} else {
						this._buffer[ this._head ] = items[ i ];
						this._head = StepForward( this._head, len );
					}
				}
				notifyReset = true;
			}
		}

		if( incremental is not null ) {
			for( int i = 0; i < incremental.Length; i++ ) {
				this.RaiseAddNotification( incremental[ i ] );
			}
			return;
		}

		if( notifyReset ) {
			this.NotifyReset();
		}
	}

	public void Clear()
	{
		bool cleared = false;
		lock( this._gate ) {
			if( this._count > 0 ) {
				if( this._buffer.Length > ShrinkClearThreshold ) {
					this._buffer = [];
				} else {
					Array.Clear( this._buffer, 0, this._buffer.Length );
				}
				this._head = 0;
				this._count = 0;
				cleared = true;
			}
		}

		if( cleared ) {
			this.NotifyReset();
		}
	}

	public void Resize( int newCapacity )
	{
		if( newCapacity <= 0 ) {
			throw new ArgumentOutOfRangeException( nameof( newCapacity ), "Capacity must be greater than zero." );
		}

		bool capacityChanged = false;
		bool countChanged = false;
		lock( this._gate ) {
			if( newCapacity != this._capacity ) {
				int previousCount = this._count;
				if( this._count == 0 ) {
					if( this._buffer.Length > newCapacity ) {
						this._buffer = [];
					}
				} else if( this._count > newCapacity || this._buffer.Length > newCapacity ) {
					int keep = Math.Min( this._count, newCapacity );
					T[] next = new T[ newCapacity ];
					this.CopyToCore( next, 0, this.NewestFirst ? 0 : this._count - keep, keep );
					this._buffer = next;
					this._head = 0;
					this._count = keep;
				}
				this._capacity = newCapacity;
				capacityChanged = true;
				countChanged = this._count != previousCount;
			}
		}

		if( capacityChanged ) {
			this.PropertyChanged?.Invoke( this, s_capacityChangedArgs );
			if( countChanged ) {
				this.NotifyReset();
			}
		}
	}

	public IEnumerator<T> GetEnumerator()
	{
		T[] snapshot;
		lock( this._gate ) {
			if( this._count == 0 ) {
				return Enumerable.Empty<T>().GetEnumerator();
			}
			snapshot = new T[ this._count ];
			this.CopyToCore( snapshot, 0, 0, this._count );
		}
		return ( ( IEnumerable<T> )snapshot ).GetEnumerator();
	}

	IEnumerator IEnumerable.GetEnumerator()
	{
		return this.GetEnumerator();
	}

	public int IndexOf( T item )
	{
		EqualityComparer<T> comparer = EqualityComparer<T>.Default;
		lock( this._gate ) {
			for( int i = 0; i < this._count; i++ ) {
				if( comparer.Equals( this._buffer[ this.PhysicalIndex( i ) ], item ) ) {
					return i;
				}
			}
			return -1;
		}
	}

	public bool Contains( T item )
	{
		return this.IndexOf( item ) >= 0;
	}

	public void CopyTo( T[] array, int arrayIndex )
	{
		ArgumentNullException.ThrowIfNull( array );
		ArgumentOutOfRangeException.ThrowIfNegative( arrayIndex );
		lock( this._gate ) {
			this.EnsureDestinationFits( array, arrayIndex );
			this.CopyToCore( array, arrayIndex, 0, this._count );
		}
	}

	public bool Remove( T item )
	{
		throw new NotSupportedException( "Arbitrary removes are not supported on RingBuffers." );
	}

	public void Insert( int index, T item )
	{
		throw new NotSupportedException( "Arbitrary inserts are not supported on RingBuffers." );
	}

	public void RemoveAt( int index )
	{
		throw new NotSupportedException( "Arbitrary removes are not supported on RingBuffers." );
	}

	object? IList.this[ int index ] {
		get => this[ index ];
		set => this[ index ] = ( T )value!;
	}

	int IList.Add( object? value )
	{
		return this.AddCore( ( T )value! );
	}

	bool IList.Contains( object? value )
	{
		return value is T item && this.Contains( item );
	}

	int IList.IndexOf( object? value )
	{
		return value is T item ? this.IndexOf( item ) : -1;
	}

	void IList.Insert( int index, object? value )
	{
		this.Insert( index, ( T )value! );
	}

	void IList.Remove( object? value )
	{
		this.Remove( default! );
	}

	void IList.RemoveAt( int index )
	{
		this.RemoveAt( index );
	}

	void ICollection.CopyTo( Array array, int index )
	{
		ArgumentNullException.ThrowIfNull( array );
		ArgumentOutOfRangeException.ThrowIfNegative( index );
		if( array is T[] typed ) {
			this.CopyTo( typed, index );
			return;
		}
		lock( this._gate ) {
			this.EnsureDestinationFits( array, index );
			for( int i = 0; i < this._count; i++ ) {
				array.SetValue( this._buffer[ this.PhysicalIndex( i ) ], index + i );
			}
		}
	}

	private int AddCore( T item )
	{
		IncrementalAddNotification notification;
		lock( this._gate ) {
			notification = this.AddItemLocked( item );
		}
		this.RaiseAddNotification( notification );
		return notification.AddedIndex;
	}

	private IncrementalAddNotification AddItemLocked( T item )
	{
		bool evicted = this._count >= this._capacity;
		T removed = default!;
		int removedIndex = 0;
		if( !evicted ) {
			this.EnsureBufferFor( this._count + 1 );
		} else {
			removedIndex = this.NewestFirst ? this._count - 1 : 0;
			int slot = this.NewestFirst ? StepBack( this._head, this._buffer.Length ) : this._head;
			removed = this._buffer[ slot ];
			this._buffer[ slot ] = default!;
			if( !this.NewestFirst ) {
				this._head = StepForward( this._head, this._buffer.Length );
			}
			this._count--;
		}

		int addedIndex = this.WriteUncheckedLocked( item );
		return new IncrementalAddNotification( evicted, removed, removedIndex, item, addedIndex );
	}

	private void RaiseAddNotification( IncrementalAddNotification notification )
	{
		if( notification.Evicted ) {
			this.CollectionChanged?.Invoke(
				this,
				new NotifyCollectionChangedEventArgs(
					NotifyCollectionChangedAction.Remove,
					notification.Removed,
					notification.RemovedIndex ) );
		} else {
			this.PropertyChanged?.Invoke( this, s_countChangedArgs );
		}

		this.PropertyChanged?.Invoke( this, s_indexerChangedArgs );
		this.CollectionChanged?.Invoke(
			this,
			new NotifyCollectionChangedEventArgs(
				NotifyCollectionChangedAction.Add,
				notification.Added,
				notification.AddedIndex ) );
	}

	private static int StepBack( int index, int length )
	{
		return index == 0 ? length - 1 : index - 1;
	}

	private static int StepForward( int index, int length )
	{
		return index + 1 == length ? 0 : index + 1;
	}

	private int WriteUncheckedLocked( T item )
	{
		int addedIndex;
		if( this.NewestFirst ) {
			this._head = StepBack( this._head, this._buffer.Length );
			this._buffer[ this._head ] = item;
			addedIndex = 0;
		} else {
			addedIndex = this._count;
			this._buffer[ this.PhysicalIndex( addedIndex ) ] = item;
		}
		this._count++;
		return addedIndex;
	}

	private int PhysicalIndex( int logicalIndex )
	{
		int raw = this._head + logicalIndex;
		return raw >= this._buffer.Length ? raw - this._buffer.Length : raw;
	}

	private void EnsureBufferFor( int needed )
	{
		int target = Math.Min( needed, this._capacity );
		if( this._buffer.Length >= target ) {
			return;
		}
		int grown = this._buffer.Length == 0
			? InitialAllocation
			: ( this._buffer.Length > this._capacity / 2 ? this._capacity : this._buffer.Length * 2 );
		T[] next = new T[ Math.Clamp( grown, target, this._capacity ) ];
		if( this._count > 0 ) {
			this.CopyToCore( next, 0, 0, this._count );
		}
		this._buffer = next;
		this._head = 0;
	}

	private void CopyToCore( T[] destination, int destIndex, int logicalStart, int length )
	{
		if( length <= 0 ) {
			return;
		}
		int start = this.PhysicalIndex( logicalStart );
		int first = Math.Min( length, this._buffer.Length - start );
		Array.Copy( this._buffer, start, destination, destIndex, first );
		if( length > first ) {
			Array.Copy( this._buffer, 0, destination, destIndex + first, length - first );
		}
	}

	private void ValidateIndex( int index )
	{
		if( ( uint )index >= ( uint )this._count ) {
			throw new ArgumentOutOfRangeException( nameof( index ), "Index was out of range." );
		}
	}

	private void EnsureDestinationFits( Array array, int index )
	{
		if( array.Length - index < this._count ) {
			throw new ArgumentException( "Destination array is not long enough to copy all items.", nameof( array ) );
		}
	}

	private void NotifyReset()
	{
		this.PropertyChanged?.Invoke( this, s_countChangedArgs );
		this.PropertyChanged?.Invoke( this, s_indexerChangedArgs );
		this.CollectionChanged?.Invoke( this, s_resetChangedArgs );
	}
}