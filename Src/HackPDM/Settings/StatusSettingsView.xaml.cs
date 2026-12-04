using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace HackPDM.Settings;

public sealed partial class StatusSettingsView : Page
{
	public StatusSettingsViewModel ViewModel { get; } = AppComposition.CreateStatusSettings();

	public StatusSettingsView()
	{
		InitializeComponent();
		Loaded += OnLoaded;
		Unloaded += OnUnloaded;
	}

	private void OnLoaded( object sender, RoutedEventArgs e )
		=> ViewModel.Attach();

	private void OnUnloaded( object sender, RoutedEventArgs e )
		=> ViewModel.Dispose();
}
