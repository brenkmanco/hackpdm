using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using HackPDM.Core.Configuration;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.Dialogs;
using HackPDM.Infrastructure;

using Microsoft.UI.Xaml.Data;

namespace HackPDM.Settings;

[Bindable]
public sealed partial class HackSettingsViewModel : OperationLockedViewModelBase
{
	private const string LogCategory = "HackSettings";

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
		: base( operationLock )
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
		try {
			if( _pickers is not null && await _pickers.PickFolderAsync() is { Length: > 0 } chosen )
				apply( chosen );
		} catch( Exception ex ) {
			HackLogger.Warn( LogCategory, $"Browsing for {label} folder failed: {ex.Message}", ex );
			_session?.LogError( ProfileStatusCategory.Configuration, $"Unable to select {label} folder: {ex.Message}" );
			await ShowErrorSafeAsync( _dialogs, LogCategory, "Local Folders", $"Unable to open folder picker: {ex.Message}" );
		}
	}

	[RelayCommand( CanExecute = nameof( CanSubmit ) )]
	private async Task SubmitAsync()
	{
		if( !await LockGate.EnsureNotLockedAsync( _dialogs, "Save Local Folders" ) )
			return;
		try {
			(string pwa, string temp, List<string> errors) = HackSettingsRules.ValidateFolders( PwaPath, TempFolderPath );
			PwaPath = pwa;
			TempFolderPath = temp;
			bool saved = await RunWithLockAsync( _dialogs, "Save Local Folders", async () =>
			{
				if( errors.Count == 0 )
				{
					(bool pwaOk, bool tempOk) = await Task.Run( () => (TryCreateDirectory( pwa ), TryCreateDirectory( temp )) );
					if( !pwaOk )
						errors.Add( "invalid pwa directory path" );
					if( !tempOk )
						errors.Add( "invalid temporary directory path" );
				}
				if( errors.Count > 0 )
					return;

				bool vaultChanged = await Task.Run( () => ApplyFolderSettings( pwa, temp ) );
				if( vaultChanged && _onVaultPathChanged is not null )
					await _onVaultPathChanged();
			} );
			if( !saved )
				return;
			if( errors.Count > 0 ) {
				_session?.LogError( ProfileStatusCategory.Configuration, $"Local folder configuration error: {string.Join( "; ", errors )}; changes were not saved." );
				errors.Add( "changes were not saved" );
				await _dialogs.ShowMessageAsync( string.Join( Environment.NewLine, errors ) );
				return;
			}

			_session?.LogInfo( ProfileStatusCategory.Configuration, $"Saved local workspace folders: PWA '{pwa}', Temp '{temp}'." );
			await _dialogs.ShowMessageAsync( "Local folder settings saved." );
		} catch( Exception ex ) {
			HackLogger.Error( LogCategory, $"Saving local folder settings failed: {ex.Message}", ex );
			_session?.LogError( ProfileStatusCategory.Configuration, $"Failed saving local folder settings: {ex.Message}" );
			await ShowErrorSafeAsync( _dialogs, LogCategory, "Local Folders", $"Unable to save local folder settings: {ex.Message}" );
		}
	}

	private static bool ApplyFolderSettings( string pwa, string temp )
	{
		string previousPwa = HackDefaults.Instance.PwaPathAbsolute;
		HackDefaults.Instance.SettingsProvider?.SetManyOrThrow(
		[
			new( nameof( SavedProfileData.PWAPathAbsolute ), pwa ),
			new( nameof( PdmConstants.TemporaryPath ), temp ),
		] );
		HackDefaults.Instance.SetPwaPathCached( pwa );
		HackDefaults.Instance.PwaPathRelative = new DirectoryInfo( pwa ).Name;
		PdmConstants.TemporaryPath = temp;
		return HackSettingsRules.HasVaultPathChanged( previousPwa, pwa );
	}

	private static bool TryCreateDirectory( string path )
	{
		if( !HackSettingsRules.IsValidDirectoryPath( path ) )
			return false;
		try {
			Directory.CreateDirectory( path );
			return true;
		} catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException ) {
			HackLogger.Warn( LogCategory, $"Invalid or inaccessible directory '{path}': {ex.Message}", ex );
			return false;
		}
	}
}