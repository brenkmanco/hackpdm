using HackPDM.Infrastructure;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace HackPDM.Settings;

public sealed partial class ConfigurationView : Page
{
	public ConfigurationView()
	{
		this.InitializeComponent();
		this.OdooFrame.Navigated += this.NestedFrame_Navigated;
		this.HackFrame.Navigated += this.NestedFrame_Navigated;
		this.OdooFrame.Navigate( typeof( OdooSettingsView ) );
		this.HackFrame.Navigate( typeof( HackSettingsView ) );
	}

	private void NestedFrame_Navigated( object sender, NavigationEventArgs e )
	{
		AccessibilityService.ApplyToElement( e.Content as FrameworkElement ?? ( sender as Frame )?.Content as FrameworkElement );
	}
}