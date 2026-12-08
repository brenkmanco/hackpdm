using HackPDM.Infrastructure;

using Microsoft.UI.Xaml.Controls;

namespace HackPDM.Settings;

public sealed partial class StatusSettingsView : Page
{
	public StatusSettingsViewModel ViewModel { get; } = AppComposition.CreateStatusSettings();

	public StatusSettingsView()
	{
		InitializeComponent();
		OperationLockedViewModelBase.BindLifecycle( this, ViewModel, disposeOnUnload: true );
	}
}
