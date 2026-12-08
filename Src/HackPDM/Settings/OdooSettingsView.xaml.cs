using System;

using HackPDM.Core.Configuration;
using HackPDM.Infrastructure;

using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

using Windows.System;

namespace HackPDM.Settings;

public sealed partial class OdooSettingsView : Page
{
	public OdooSettingsViewModel ViewModel { get; } = new(
		AppComposition.Dialogs,
		AppComposition.Session,
		AppComposition.FileManagerState,
		AppComposition.SearchOdoo,
		AppComposition.OnVaultPathChangedAsync,
		() => UiDispatcher.RunOrPost( () => AppComposition.StatusLog.RefreshResumableDownloadState() ),
		AppComposition.OperationLock );

	public OdooSettingsView()
	{
		InitializeComponent();
		SettingsViewModelBase.BindLifecycle(
			this,
			ViewModel,
			onLoaded: () => _ = ViewModel.LoadCredentialsAsync(),
			onUnloaded: ViewModel.CancelPendingLoads );
	}

	private async void TxtOdooPass_KeyDown( object sender, KeyRoutedEventArgs e )
	{
		if( e.Key != VirtualKey.Enter || !ViewModel.SubmitCommand.CanExecute( null ) )
			return;
		e.Handled = true;
		try
		{
			await ViewModel.SubmitCommand.ExecuteAsync( null );
		}
		catch( Exception ex )
		{
			HackLogger.Warn( "OdooSettings", $"Submitting Odoo settings failed: {ex.Message}", ex );
		}
	}
}
