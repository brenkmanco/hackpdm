using HackPDM.Infrastructure;

using Microsoft.UI.Xaml.Controls;

namespace HackPDM.Settings;

public sealed partial class HackSettingsView : Page
{
	public HackSettingsViewModel ViewModel { get; } = AppComposition.CreateHackSettings();

	public HackSettingsView()
	{
		InitializeComponent();
		OperationLockedViewModelBase.BindLifecycle( this, ViewModel );
	}
}
