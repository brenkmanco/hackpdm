using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.Dialogs;
using HackPDM.FileManager;

using CommunityToolkit.Mvvm.ComponentModel;

using Microsoft.UI.Xaml.Controls;

using BindableAttribute = Microsoft.UI.Xaml.Data.BindableAttribute;

namespace HackPDM.Infrastructure;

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
		int before = Items.Count;
		AppendItems( items );
		if( Items.Count != before )
			NotifyReset();
	}

	public void ReplaceAll( IEnumerable<T> items )
	{
		CheckReentrancy();
		if( Items.Count == 0 && items is ICollection<T> { Count: 0 } )
			return;
		Items.Clear();
		AppendItems( items );
		NotifyReset();
	}

	/// <summary>Replaces items by seeding <paramref name="initialSeedCount"/> first, then yielding slices.</summary>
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
		if( shouldContinue?.Invoke() == false )
			return false;

		int safeSeed = Math.Max( 0, initialSeedCount );
		int safeSlice = Math.Max( 1, sliceSize );
		bool fitsInSeed = source.Count <= safeSeed;
		List<T>? sliceBuffer = fitsInSeed ? null : new List<T>( Math.Max( safeSeed, safeSlice ) );
		if( sliceBuffer is not null )
		{
			for( int i = 0; i < safeSeed; i++ )
				sliceBuffer.Add( source[ i ] );
		}

		IReadOnlyList<T> seedItems = sliceBuffer ?? source;
		RunGuarded( () =>
		{
			ReplaceAll( seedItems );
			onSliceApplied?.Invoke( seedItems, true );
		} );
		if( fitsInSeed )
			return true;

		await UiDispatcher.YieldSliceAsync( token );
		for( int offset = safeSeed; offset < source.Count; )
		{
			token.ThrowIfCancellationRequested();
			if( shouldContinue?.Invoke() == false )
				return false;

			Stopwatch sw = Stopwatch.StartNew();
			sliceBuffer!.Clear();
			RunGuarded( () =>
			{
				for( int added = 0; offset < source.Count && added < safeSlice; added++ )
				{
					T item = source[ offset++ ];
					Add( item );
					sliceBuffer.Add( item );
					if( sw.ElapsedMilliseconds >= sliceBudgetMs )
						break;
				}
				onSliceApplied?.Invoke( sliceBuffer, false );
			} );

			if( offset < source.Count )
				await UiDispatcher.YieldSliceAsync( token );
		}
		return true;

		void RunGuarded( Action work )
		{
			setUpdateGuard?.Invoke( true );
			try
			{
				work();
			}
			finally
			{
				setUpdateGuard?.Invoke( false );
			}
		}
	}

	public void Sort( Func<T, IComparable?> keySelector, bool descending )
		=> ReplaceAll( descending
			? [ .. Items.OrderByDescending( keySelector, SafeComparableComparer.Instance ) ]
			: [ .. Items.OrderBy( keySelector, SafeComparableComparer.Instance ) ] );

	private void AppendItems( IEnumerable<T> items )
	{
		if( items is ICollection<T> col )
		{
			if( col.Count == 0 )
				return;
			if( Items is List<T> list )
				list.EnsureCapacity( Items.Count + col.Count );
		}
		foreach( T item in items )
			Items.Add( item );
	}

	private void NotifyReset()
	{
		OnPropertyChanged( CountChangedArgs );
		OnPropertyChanged( IndexerChangedArgs );
		OnCollectionChanged( ResetChangedArgs );
	}
}

/// <summary>Composable gate managing <see cref="IPdmOperationLock"/> subscription lifecycle and busy-lock dialogs.</summary>
public sealed class OperationLockGate( IPdmOperationLock? operationLock, Action onStateChanged ) : IDisposable
{
	private bool _attached;
	private bool _isLocked = operationLock?.IsLocked ?? false;

	public bool IsAttached => _attached;
	public bool IsLocked => _isLocked;
	public IPdmOperationLock? Lock => operationLock;

	public void Attach() => SetAttached( true );
	public void Detach() => SetAttached( false );
	public void Dispose() => SetAttached( false );

	public async Task<bool> EnsureNotLockedAsync( IDialogService dialogs, string actionName )
	{
		if( operationLock is not { IsLocked: true } opLock || opLock.IsHeldByCurrentFlow )
			return true;
		await ShowBusyDialogAsync( dialogs, opLock, actionName );
		return false;
	}

	public async Task<(bool Acquired, IDisposable? Lease)> TryAcquireAsync( IDialogService dialogs, string actionName )
	{
		if( operationLock is null )
			return ( true, null );
		if( operationLock.TryAcquire( actionName ) is { } lease )
			return ( true, lease );
		await ShowBusyDialogAsync( dialogs, operationLock, actionName );
		return ( false, null );
	}

	private void SetAttached( bool attach )
	{
		if( _attached == attach )
			return;
		if( operationLock is not null )
		{
			if( attach )
				operationLock.StateChanged += OnOperationLockStateChanged;
			else
				operationLock.StateChanged -= OnOperationLockStateChanged;
		}
		_attached = attach;
		if( !attach )
			return;
		bool next = operationLock?.IsLocked ?? false;
		if( _isLocked != next )
		{
			_isLocked = next;
			onStateChanged();
		}
	}

	private static Task ShowBusyDialogAsync( IDialogService dialogs, IPdmOperationLock opLock, string actionName )
		=> dialogs.ShowMessageAsync(
			opLock.FormatBusyMessage( actionName ),
			"Operation In Progress",
			MessageBoxButtons.OK,
			MessageBoxIcon.Information );

	private void OnOperationLockStateChanged()
	{
		if( !_attached )
			return;
		UiDispatcher.RunOrPost( () =>
		{
			if( !_attached )
				return;
			_isLocked = operationLock?.IsLocked ?? false;
			onStateChanged();
		} );
	}
}

/// <summary>Shared base for view models gated by <see cref="IPdmOperationLock"/> with attach/detach lifecycle.</summary>
[Bindable]
public abstract class OperationLockedViewModelBase : ObservableObject, IDisposable
{
	protected OperationLockGate LockGate { get; }

	protected OperationLockedViewModelBase( IPdmOperationLock? operationLock, bool attachImmediately = false )
	{
		LockGate = new OperationLockGate( operationLock, HandleOperationLockChanged );
		if( attachImmediately )
			LockGate.Attach();
	}

	public static void BindLifecycle(
		Page page,
		OperationLockedViewModelBase viewModel,
		Action? onLoaded = null,
		Action? onUnloaded = null,
		bool disposeOnUnload = false )
	{
		page.Loaded += ( _, _ ) =>
		{
			viewModel.Attach();
			onLoaded?.Invoke();
		};
		page.Unloaded += ( _, _ ) =>
		{
			if( disposeOnUnload )
				viewModel.Dispose();
			else
				viewModel.Detach();
			onUnloaded?.Invoke();
		};
	}

	public virtual bool IsOperationLocked => LockGate.IsLocked;
	public bool IsNotOperationLocked => !IsOperationLocked;

	public void Attach()
	{
		if( LockGate.IsAttached )
			return;
		LockGate.Attach();
		OnAttached();
	}

	public void Detach()
	{
		if( !LockGate.IsAttached )
			return;
		LockGate.Detach();
		OnDetached();
	}

	public virtual void Dispose()
	{
		Detach();
		GC.SuppressFinalize( this );
	}

	protected virtual void OnAttached() { }
	protected virtual void OnDetached() { }
	protected virtual void OnOperationLockChanged() { }

	private void HandleOperationLockChanged()
	{
		OnPropertyChanged( nameof( IsOperationLocked ) );
		OnPropertyChanged( nameof( IsNotOperationLocked ) );
		OnOperationLockChanged();
	}

	protected async Task<bool> RunWithLockAsync( IDialogService dialogs, string actionName, Func<Task> body )
	{
		(bool acquired, IDisposable? lease) = await LockGate.TryAcquireAsync( dialogs, actionName );
		if( !acquired )
			return false;
		using( lease )
			await body();
		return true;
	}

	protected static async Task ShowDialogSafeAsync(
		IDialogService dialogs,
		string logCategory,
		string message,
		string? caption = null,
		MessageBoxIcon icon = MessageBoxIcon.Information )
	{
		try
		{
			await dialogs.ShowMessageAsync( message, caption, MessageBoxButtons.OK, icon );
		}
		catch( Exception ex )
		{
			HackLogger.Warn( logCategory, $"Could not display dialog: {ex.Message}", ex );
		}
	}

	protected static Task ShowErrorSafeAsync(
		IDialogService dialogs,
		string logCategory,
		string title,
		string message )
		=> ShowDialogSafeAsync( dialogs, logCategory, message, title, MessageBoxIcon.Error );
}

/// <summary>Base view model for pages that run lock-gated PDM operations reporting into the status window.</summary>
[Bindable]
public abstract class OperationViewModel : OperationLockedViewModelBase
{
	protected OperationViewModel(
		IDialogService dialogs,
		IOperationReporter reporter,
		IPdmOperationLock? operationLock = null )
		: base( operationLock, attachImmediately: true )
	{
		Dialogs = dialogs;
		Reporter = reporter;
	}

	protected IDialogService Dialogs { get; }
	protected IOperationReporter Reporter { get; }

	protected virtual bool IsShuttingDown => false;

	protected Task<bool> EnsureNotLockedAsync( string actionName )
		=> LockGate.EnsureNotLockedAsync( Dialogs, actionName );

	protected Task<bool> RunWithLockAsync( string actionName, Func<Task> body )
		=> RunWithLockAsync( Dialogs, actionName, body );

	protected Task ShowSafelyAsync(
		string message,
		string? caption = null,
		MessageBoxIcon icon = MessageBoxIcon.Information )
		=> ShowDialogSafeAsync( Dialogs, "Dialogs", message, caption, icon );

	protected static int[] RemoteIds( IEnumerable<int?> ids ) => [ .. ids.OfType<int>().Where( id => id != 0 ) ];

	/// <summary>Runs a command so a cancel or failure is reported instead of reaching the fatal crash handler.</summary>
	protected async Task GuardAsync( string what, Func<Task> body )
	{
		try
		{
			await body();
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
		catch( ObjectDisposedException ) when( IsShuttingDown ) { }
		catch( Exception ex )
		{
			HackLogger.Error( what, $"{what} failed: {ex.Message}", ex );
			Reporter.Log( StatusMessage.ERROR, $"{what} failed: {ex.Message}" );
			await ShowSafelyAsync( $"{what} failed: {ex.Message}", "Error", MessageBoxIcon.Error );
		}
	}
}
