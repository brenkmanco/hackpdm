using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace HackPDM.Settings;

public sealed partial class HackSettingsView : Page
{
	public HackSettingsViewModel ViewModel { get; } = AppComposition.CreateHackSettings();

	public HackSettingsView()
	{
		InitializeComponent();
		Loaded += OnLoaded;
		Unloaded += OnUnloaded;
	}

	private void OnLoaded( object sender, RoutedEventArgs e ) => ViewModel.Attach();
	private void OnUnloaded( object sender, RoutedEventArgs e ) => ViewModel.Detach();
}
