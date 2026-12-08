using System;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.Dialogs;
using HackPDM.Infrastructure;

using CommunityToolkit.Mvvm.ComponentModel;

using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;

namespace HackPDM.Settings;

/// <summary>Shared base for settings view models gated by <see cref="IPdmOperationLock"/>.</summary>
[Bindable]
public abstract class SettingsViewModelBase : ObservableObject, IDisposable
{
	protected OperationLockGate LockGate { get; }

	protected SettingsViewModelBase( IPdmOperationLock? operationLock )
		=> LockGate = new OperationLockGate( operationLock, HandleOperationLockChanged );

	public static void BindLifecycle(
		Page page,
		SettingsViewModelBase viewModel,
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

	public bool IsOperationLocked => LockGate.IsLocked;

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

	public virtual void Dispose() => Detach();

	protected virtual void OnAttached() { }
	protected virtual void OnDetached() { }
	protected virtual void OnOperationLockChanged() { }

	private void HandleOperationLockChanged()
	{
		OnPropertyChanged( nameof( IsOperationLocked ) );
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

	protected static async Task ShowErrorSafeAsync( IDialogService dialogs, string logCategory, string title, string message )
	{
		try
		{
			await dialogs.ShowMessageAsync( message, title, MessageBoxButtons.OK, MessageBoxIcon.Error );
		}
		catch( Exception ex )
		{
			HackLogger.Warn( logCategory, $"Could not display settings dialog: {ex.Message}", ex );
		}
	}
}
