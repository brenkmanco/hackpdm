using HackPDM.Infrastructure;

using Microsoft.UI.Xaml.Controls;

namespace HackPDM.Settings;

/// <summary>Displays application version, server update policy, and on-demand update checks.</summary>
public sealed partial class AboutUpdatesView : Page
{
	public AboutUpdatesViewModel ViewModel { get; } = AppComposition.CreateAboutUpdates();

	public AboutUpdatesView()
	{
		this.InitializeComponent();
		OperationLockedViewModelBase.BindLifecycle( this, this.ViewModel );
	}
}