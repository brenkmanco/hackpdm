using HackPDM.Core.Pdm;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace HackPDM.Shell;

public sealed partial class NotLoggedInView : Page
{
	private const string DefaultTitle = "Not Logged In";
	private const string DefaultMessage = "Configure your Odoo server and local folder settings, then sign in through Profile Manager.";
	private const string VersionMismatchTitle = "Client Update Required";
	private const string DefaultVersionMismatchMessage = "Your HackPDM client version is not compatible with the server. Open Settings to check for updates.";

	public NotLoggedInView()
	{
		InitializeComponent();
		Loaded += ( _, _ ) => RefreshMessage();
	}

	protected override void OnNavigatedTo( NavigationEventArgs e )
	{
		base.OnNavigatedTo( e );
		RefreshMessage();
	}

	internal void RefreshMessage()
	{
		if( AppComposition.Session.IsVersionMismatch )
		{
			TitleText.Text = VersionMismatchTitle;
			string? custom = AppComposition.Session.VersionMismatchMessage;
			MessageText.Text = string.IsNullOrWhiteSpace( custom ) ? DefaultVersionMismatchMessage : custom;
		}
		else
		{
			TitleText.Text = DefaultTitle;
			MessageText.Text = DefaultMessage;
		}
	}

	private void OpenProfile_Click( object sender, RoutedEventArgs e )
		=> AppComposition.Navigation.NavigateTo( NavigatePageMenu.ProfileManager );

	private void OpenConfig_Click( object sender, RoutedEventArgs e )
		=> AppComposition.Navigation.NavigateTo( NavigatePageMenu.Configuration );
}
