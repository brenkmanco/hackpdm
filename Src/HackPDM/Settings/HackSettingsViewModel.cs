using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using HackPDM.Common;
using HackPDM.Core.Configuration;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;

using Microsoft.UI.Xaml.Data;

namespace HackPDM.Settings;

[Bindable]
public sealed partial class HackSettingsViewModel : ObservableObject, IDisposable
{
	private readonly IDialogService _dialogs;
	private readonly IFilePickerService? _pickers;
	private readonly LoginSession? _session;
	private readonly Func<Task>? _onVaultPathChanged;
	private readonly IPdmOperationLock? _operationLock;
	private bool _attached;

	[ObservableProperty] public partial string PwaPath { get; set; }
	[ObservableProperty] public partial string TempFolderPath { get; set; }

	[ObservableProperty]
	[NotifyCanExecuteChangedFor( nameof( SubmitCommand ) )]
	public partial bool IsOperationLocked { get; private set; }

	public HackSettingsViewModel(
		IDialogService dialogs,
		IFilePickerService? pickers = null,
		LoginSession? session = null,
		Func<Task>? onVaultPathChanged = null,
		IPdmOperationLock? operationLock = null )
	{
		_dialogs = dialogs;
		_pickers = pickers;
		_session = session;
		_onVaultPathChanged = onVaultPathChanged;
		_operationLock = operationLock;
		IsOperationLocked = _operationLock?.IsLocked ?? false;
		PwaPath = HackDefaults.Instance.PwaPathAbsolute is { Length: > 0 } pwa
			? pwa
			: Path.Combine( Environment.GetFolderPath( Environment.SpecialFolder.MyDocuments ), PdmConstants.AppName, "pwa" );
		TempFolderPath = PdmConstants.TemporaryPath;
	}

	public void Attach()
	{
		if( _attached )
			return;
		if( _operationLock is not null )
			_operationLock.StateChanged += OnOperationLockStateChanged;
		_attached = true;
		IsOperationLocked = _operationLock?.IsLocked ?? false;
	}

	public void Detach()
	{
		if( !_attached )
			return;
		if( _operationLock is not null )
			_operationLock.StateChanged -= OnOperationLockStateChanged;
		_attached = false;
	}

	public void Dispose() => Detach();

	private void OnOperationLockStateChanged()
	{
		if( _attached )
			UiDispatcher.RunOrPost( () =>
			{
				if( _attached )
					IsOperationLocked = _operationLock?.IsLocked ?? false;
			} );
	}

	private bool CanSubmit() => !IsOperationLocked;

	[RelayCommand]
	private async Task BrowsePwaAsync()
	{
		try
		{
			if( _pickers is not null && await _pickers.PickFolderAsync() is { Length: > 0 } chosen )
				PwaPath = chosen;
		}
		catch( Exception ex )
		{
			HackLogger.Warn( "HackSettings", $"Browsing for PWA folder failed: {ex.Message}", ex );
			_session?.LogError( ProfileStatusCategory.Configuration, $"Unable to select PWA folder: {ex.Message}" );
			await ShowErrorSafeAsync( $"Unable to open folder picker: {ex.Message}" );
		}
	}

	[RelayCommand]
	private async Task BrowseTempAsync()
	{
		try
		{
			if( _pickers is not null && await _pickers.PickFolderAsync() is { Length: > 0 } chosen )
				TempFolderPath = chosen;
		}
		catch( Exception ex )
		{
			HackLogger.Warn( "HackSettings", $"Browsing for temporary folder failed: {ex.Message}", ex );
			_session?.LogError( ProfileStatusCategory.Configuration, $"Unable to select temporary folder: {ex.Message}" );
			await ShowErrorSafeAsync( $"Unable to open folder picker: {ex.Message}" );
		}
	}

	private List<string> Validate()
	{
		var (pwa, temp, errors) = HackSettingsLogic.ValidateFolders( PwaPath, TempFolderPath );
		PwaPath = pwa;
		TempFolderPath = temp;
		return errors;
	}

	[RelayCommand( CanExecute = nameof( CanSubmit ) )]
	private async Task SubmitAsync()
	{
		if( _operationLock is { IsLocked: true } opLock && !opLock.IsHeldByCurrentFlow )
		{
			await _dialogs.ShowMessageAsync( opLock.FormatBusyMessage( "Save Local Folders" ), "Operation In Progress", MessageBoxButtons.OK, MessageBoxIcon.Information );
			return;
		}
		try
		{
			List<string> errors = Validate();
			string pwa = PwaPath;
			string temp = TempFolderPath;
			if( errors.Count == 0 )
			{
				var (pwaOk, tempOk) = await Task.Run( () => ( TryCreateDirectory( pwa ), TryCreateDirectory( temp ) ) );
				if( !pwaOk )
					errors.Add( "invalid pwa directory path" );
				if( !tempOk )
					errors.Add( "invalid temporary directory path" );
			}
			if( errors.Count > 0 )
			{
				_session?.LogError( ProfileStatusCategory.Configuration, $"Local folder configuration error: {string.Join( "; ", errors )}; changes were not saved." );
				errors.Add( "changes were not saved" );
				await _dialogs.ShowMessageAsync( string.Join( Environment.NewLine, errors ) );
				return;
			}

			using( IDisposable? lease = _operationLock?.TryAcquire( "Save Local Folders" ) )
			{
				if( _operationLock is not null && lease is null )
				{
					await _dialogs.ShowMessageAsync( _operationLock.FormatBusyMessage( "Save Local Folders" ), "Operation In Progress", MessageBoxButtons.OK, MessageBoxIcon.Information );
					return;
				}
				bool vaultChanged = await Task.Run( () =>
				{
					string previousPwa = HackDefaults.Instance.PwaPathAbsolute;
					HackDefaults.Instance.PwaPathAbsolute = pwa;
					HackDefaults.Instance.PwaPathRelative = new DirectoryInfo( pwa ).Name;
					PdmConstants.TemporaryPath = temp;
					HackDefaults.Instance.SettingsProvider?.Set( nameof( PdmConstants.TemporaryPath ), temp );
					return HackSettingsLogic.HasVaultPathChanged( previousPwa, pwa );
				} );

				if( vaultChanged && _onVaultPathChanged is not null )
					await _onVaultPathChanged();
			}

			_session?.LogInfo( ProfileStatusCategory.Configuration, $"Saved local workspace folders: PWA '{pwa}', Temp '{temp}'." );
			await _dialogs.ShowMessageAsync( "Local folder settings saved." );
		}
		catch( Exception ex )
		{
			HackLogger.Error( "HackSettings", $"Saving local folder settings failed: {ex.Message}", ex );
			_session?.LogError( ProfileStatusCategory.Configuration, $"Failed saving local folder settings: {ex.Message}" );
			await ShowErrorSafeAsync( $"Unable to save local folder settings: {ex.Message}" );
		}
	}

	private async Task ShowErrorSafeAsync( string message )
	{
		try
		{
			await _dialogs.ShowMessageAsync( message, "Local Folders", MessageBoxButtons.OK, MessageBoxIcon.Error );
		}
		catch( Exception ex )
		{
			HackLogger.Warn( "HackSettings", $"Could not display settings dialog: {ex.Message}", ex );
		}
	}

	private static bool TryCreateDirectory( string path )
	{
		if( !HackSettingsLogic.IsValidDirectoryPath( path ) )
			return false;
		try
		{
			Directory.CreateDirectory( path );
			return true;
		}
		catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException )
		{
			HackLogger.Warn( "HackSettings", $"Invalid or inaccessible directory '{path}': {ex.Message}", ex );
			return false;
		}
	}
}
