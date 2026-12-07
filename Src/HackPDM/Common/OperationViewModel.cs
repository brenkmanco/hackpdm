using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using CommunityToolkit.Mvvm.ComponentModel;

using HackPDM.Core.Configuration;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;

namespace HackPDM.Common;

/// <summary>ObservableCollection that swaps, appends, trims, or sorts its items with a single Reset notification.</summary>
public sealed class RangeObservableCollection<T> : ObservableCollection<T>
{
	private static readonly PropertyChangedEventArgs CountChangedArgs = new( nameof( Count ) );
	private static readonly PropertyChangedEventArgs IndexerChangedArgs = new( "Item[]" );
	private static readonly NotifyCollectionChangedEventArgs ResetChangedArgs = new( NotifyCollectionChangedAction.Reset );

	public void ClearIfNonEmpty()
	{
		if( Items.Count > 0 )
			Clear();
	}

	public void AddRange( IEnumerable<T> items )
	{
		CheckReentrancy();
		if( items is ICollection<T> col )
		{
			if( col.Count == 0 )
				return;
			if( Items is List<T> list )
				list.EnsureCapacity( Items.Count + col.Count );
		}
		int before = Items.Count;
		foreach( T item in items )
			Items.Add( item );
		if( Items.Count != before )
			NotifyReset();
	}

	public void ReplaceAll( IEnumerable<T> items )
	{
		CheckReentrancy();
		if( Items.Count == 0 && items is ICollection<T> { Count: 0 } )
			return;

		Items.Clear();
		if( Items is List<T> list && items is ICollection<T> col && col.Count > 0 )
			list.EnsureCapacity( col.Count );
		foreach( T item in items )
			Items.Add( item );
		NotifyReset();
	}

	/// <summary>
	/// Replaces the collection with <paramref name="source"/> by seeding <paramref name="initialSeedCount"/>
	/// items immediately and appending remaining items in UI-yielded slices bounded by <paramref name="sliceSize"/>
	/// and <paramref name="sliceBudgetMs"/>.
	/// </summary>
	public async Task<bool> ReplaceSlicedAsync(
		IReadOnlyList<T> source,
		int initialSeedCount,
		int sliceSize,
		int sliceBudgetMs,
		Func<bool>? shouldContinue = null,
		Action<IReadOnlyList<T>, bool>? onSliceApplied = null,
		Action<bool>? setUpdateGuard = null,
		CancellationToken token = default )
	{
		ArgumentNullException.ThrowIfNull( source );
		token.ThrowIfCancellationRequested();
		if( shouldContinue is not null && !shouldContinue() )
			return false;

		int safeSeedCount = Math.Max( 0, initialSeedCount );
		int safeSliceSize = Math.Max( 1, sliceSize );

		if( source.Count <= safeSeedCount )
		{
			setUpdateGuard?.Invoke( true );
			try
			{
				ReplaceAll( source );
				onSliceApplied?.Invoke( source, true );
			}
			finally
			{
				setUpdateGuard?.Invoke( false );
			}
			return true;
		}

		List<T> sliceBuffer = new( Math.Max( safeSeedCount, safeSliceSize ) );
		for( int i = 0; i < safeSeedCount; i++ )
			sliceBuffer.Add( source[ i ] );

		setUpdateGuard?.Invoke( true );
		try
		{
			ReplaceAll( sliceBuffer );
			onSliceApplied?.Invoke( sliceBuffer, true );
		}
		finally
		{
			setUpdateGuard?.Invoke( false );
		}

		await UiDispatcher.YieldSliceAsync( token );
		for( int offset = safeSeedCount; offset < source.Count; )
		{
			token.ThrowIfCancellationRequested();
			if( shouldContinue is not null && !shouldContinue() )
				return false;

			Stopwatch sw = Stopwatch.StartNew();
			int added = 0;
			sliceBuffer.Clear();
			setUpdateGuard?.Invoke( true );
			try
			{
				while( offset < source.Count && added < safeSliceSize )
				{
					T item = source[ offset++ ];
					Add( item );
					sliceBuffer.Add( item );
					added++;
					if( sw.ElapsedMilliseconds >= sliceBudgetMs )
						break;
				}
				onSliceApplied?.Invoke( sliceBuffer, false );
			}
			finally
			{
				setUpdateGuard?.Invoke( false );
			}

			if( offset < source.Count )
				await UiDispatcher.YieldSliceAsync( token );
		}
		return true;
	}

	public void Sort( Func<T, IComparable?> keySelector, bool descending )
		=> ReplaceAll( SortToList( Items, keySelector, descending ) );

	private static List<T> SortToList( IEnumerable<T> items, Func<T, IComparable?> keySelector, bool descending )
		=> descending
			? [ .. items.OrderByDescending( keySelector, SafeComparableComparer.Instance ) ]
			: [ .. items.OrderBy( keySelector, SafeComparableComparer.Instance ) ];

	private void NotifyReset()
	{
		OnPropertyChanged( CountChangedArgs );
		OnPropertyChanged( IndexerChangedArgs );
		OnCollectionChanged( ResetChangedArgs );
	}
}

/// <summary>
/// Base view model managing <see cref="IPdmOperationLock"/> subscription lifecycle (<see cref="Attach"/> / <see cref="Detach"/>),
/// UI-marshaled lock-state updates, and busy-lock dialog checks.
/// </summary>
[Microsoft.UI.Xaml.Data.Bindable]
public abstract class OperationLockViewModelBase : ObservableObject, IDisposable
{
	protected readonly IPdmOperationLock? _operationLock;
	protected bool _attached;
	private bool _isOperationLocked;

	protected OperationLockViewModelBase( IPdmOperationLock? operationLock = null, bool attachImmediately = false )
	{
		_operationLock = operationLock;
		_isOperationLocked = operationLock?.IsLocked ?? false;
		if( attachImmediately )
			Attach();
	}

	public bool IsOperationLocked
	{
		get => _isOperationLocked;
		private set
		{
			if( SetProperty( ref _isOperationLocked, value ) )
				OnOperationLockChanged();
		}
	}

	public void Attach()
	{
		if( _attached )
			return;
		if( _operationLock is not null )
			_operationLock.StateChanged += OnOperationLockStateChanged;
		_attached = true;
		IsOperationLocked = _operationLock?.IsLocked ?? false;
		OnAttached();
	}

	public void Detach()
	{
		OnDetaching();
		if( !_attached )
			return;
		if( _operationLock is not null )
			_operationLock.StateChanged -= OnOperationLockStateChanged;
		_attached = false;
		OnDetached();
	}

	public void Dispose()
	{
		Dispose( true );
		GC.SuppressFinalize( this );
	}

	protected virtual void Dispose( bool disposing )
	{
		if( disposing )
			Detach();
	}

	protected void OnOperationLockStateChanged()
	{
		if( !_attached )
			return;
		UiDispatcher.RunOrPost( () =>
		{
			if( !_attached )
				return;
			bool next = _operationLock?.IsLocked ?? false;
			bool changed = IsOperationLocked != next;
			IsOperationLocked = next;
			if( !changed )
				OnOperationLockChanged();
		} );
	}

	protected virtual void OnOperationLockChanged() { }
	protected virtual void OnAttached() { }
	protected virtual void OnDetaching() { }
	protected virtual void OnDetached() { }

	protected async Task<bool> EnsureNotOperationLockedAsync( IDialogService dialogs, string actionName )
	{
		if( _operationLock is not { IsLocked: true } opLock || opLock.IsHeldByCurrentFlow )
			return true;
		await dialogs.ShowMessageAsync( opLock.FormatBusyMessage( actionName ), "Operation In Progress", MessageBoxButtons.OK, MessageBoxIcon.Information );
		return false;
	}

	protected async Task<(bool Acquired, IDisposable? Lease)> TryAcquireOperationLockAsync( IDialogService dialogs, string actionName )
	{
		if( _operationLock is null )
			return ( true, null );
		IDisposable? lease = _operationLock.TryAcquire( actionName );
		if( lease is not null )
			return ( true, lease );
		await dialogs.ShowMessageAsync( _operationLock.FormatBusyMessage( actionName ), "Operation In Progress", MessageBoxButtons.OK, MessageBoxIcon.Information );
		return ( false, null );
	}
}

/// <summary>Base view model for pages that run PDM operations reporting into the status window.</summary>
[Microsoft.UI.Xaml.Data.Bindable]
public abstract class OperationViewModel( IDialogService dialogs, IOperationReporter reporter ) : ObservableObject
{
	protected IDialogService Dialogs { get; } = dialogs;
	protected IOperationReporter Reporter { get; } = reporter;

	protected async Task RunOperationAsync( Func<Task> operation, string? completedMessage = null )
	{
		Reporter.ShowWindow();
		if( !await TryRunAsync( "Operation", operation ) )
			return;
		if( completedMessage is not null )
			await ShowSafelyAsync( completedMessage );
	}

	/// <summary>
	/// Runs a command body so a cancel or failure is reported instead of closing the app (audit S3-01):
	/// async relay commands rethrow faults onto the UI thread, which reaches the fatal crash handler.
	/// </summary>
	protected async Task GuardAsync( string what, Func<Task> body ) => await TryRunAsync( what, body );

	/// <returns>True when <paramref name="body"/> ran to completion.</returns>
	private async Task<bool> TryRunAsync( string what, Func<Task> body )
	{
		try
		{
			await body();
			return true;
		}
		catch( PdmOperationInProgressException ex )
		{
			HackLogger.Info( what, ex.Message );
			Reporter.Log( StatusMessage.INFO, ex.Message );
			await ShowSafelyAsync( ex.Message, "Operation In Progress", MessageBoxIcon.Information );
		}
		catch( OperationCanceledException )
		{
			HackLogger.Info( what, "Cancelled." );
			Reporter.Log( StatusMessage.INFO, $"{what}: cancelled." );
		}
		catch( ObjectDisposedException ) when( IsShuttingDown )
		{
			// the page went away while the command was awaiting; nothing left to report to
		}
		catch( Exception ex )
		{
			HackLogger.Error( what, $"{what} failed: {ex.Message}", ex );
			Reporter.Log( StatusMessage.ERROR, $"{what} failed: {ex.Message}" );
			await ShowSafelyAsync( $"{what} failed: {ex.Message}", "Error", MessageBoxIcon.Error );
		}
		return false;
	}

	/// <summary>True once the page that owns this view model is being torn down.</summary>
	protected virtual bool IsShuttingDown => false;

	protected async Task ShowSafelyAsync( string message, string? caption = null, MessageBoxIcon icon = MessageBoxIcon.Information )
	{
		try
		{
			await Dialogs.ShowMessageAsync( message, caption, MessageBoxButtons.OK, icon );
		}
		catch( Exception ex )
		{
			HackLogger.Warn( "Dialogs", $"Could not show message '{message}': {ex.Message}", ex );
		}
	}

	protected Task RunOnIdsAsync( IReadOnlyList<int> ids, Func<IReadOnlyList<int>, Task> operation, string? completedMessage = null )
		=> ids.Count == 0 ? Task.CompletedTask : RunOperationAsync( () => operation( ids ), completedMessage );

	protected static int[] RemoteIds( IEnumerable<int?> ids ) => [ .. ids.OfType<int>().Where( id => id != 0 ) ];
}
