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
public sealed partial class HackSettingsViewModel : OperationLockViewModelBase
{
	private readonly IDialogService _dialogs;
	private readonly IFilePickerService? _pickers;
	private readonly LoginSession? _session;
	private readonly Func<Task>? _onVaultPathChanged;

	[ObservableProperty] public partial string PwaPath { get; set; }
	[ObservableProperty] public partial string TempFolderPath { get; set; }

	public HackSettingsViewModel(
		IDialogService dialogs,
		IFilePickerService? pickers = null,
		LoginSession? session = null,
		Func<Task>? onVaultPathChanged = null,
		IPdmOperationLock? operationLock = null )
		: base( operationLock, attachImmediately: false )
	{
		_dialogs = dialogs;
		_pickers = pickers;
		_session = session;
		_onVaultPathChanged = onVaultPathChanged;
		PwaPath = HackDefaults.Instance.PwaPathAbsolute is { Length: > 0 } pwa
			? pwa
			: Path.Combine( Environment.GetFolderPath( Environment.SpecialFolder.MyDocuments ), PdmConstants.AppName, "pwa" );
		TempFolderPath = PdmConstants.TemporaryPath;
	}

	protected override void OnOperationLockChanged() => SubmitCommand.NotifyCanExecuteChanged();

	private bool CanSubmit() => !IsOperationLocked;

	[RelayCommand]
	private Task BrowsePwaAsync() => BrowseFolderAsync( "PWA", path => PwaPath = path );

	[RelayCommand]
	private Task BrowseTempAsync() => BrowseFolderAsync( "temporary", path => TempFolderPath = path );

	private async Task BrowseFolderAsync( string label, Action<string> apply )
	{
		try
		{
			if( _pickers is not null && await _pickers.PickFolderAsync() is { Length: > 0 } chosen )
				apply( chosen );
		}
		catch( Exception ex )
		{
			HackLogger.Warn( "HackSettings", $"Browsing for {label} folder failed: {ex.Message}", ex );
			_session?.LogError( ProfileStatusCategory.Configuration, $"Unable to select {label} folder: {ex.Message}" );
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
		if( !await EnsureNotOperationLockedAsync( _dialogs, "Save Local Folders" ) )
			return;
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

			var (acquired, lease) = await TryAcquireOperationLockAsync( _dialogs, "Save Local Folders" );
			if( !acquired )
				return;
			using( lease )
			{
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
