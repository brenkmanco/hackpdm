using Xunit;

namespace HackPDM.Tests.Operations;

/// <summary>The server URL is built with HTTPS by default, and the password is never sent unencrypted to another computer unless the user chose to.</summary>
public class OdooEndpointTests
{
	[Theory]
	[InlineData( "pdm.example.com", "", true, "https://pdm.example.com" )]
	[InlineData( "pdm.example.com", "8443", true, "https://pdm.example.com:8443" )]
	[InlineData( "pdm.example.com/odoo", "8443", true, "https://pdm.example.com:8443/odoo" )]
	[InlineData( "10.0.0.68/sub/path/", "8069", false, "http://10.0.0.68:8069/sub/path" )]
	[InlineData( "10.0.0.68", "8069", false, "http://10.0.0.68:8069" )]
	[InlineData( " https://pdm.example.com/ ", "9999", false, "https://pdm.example.com" )]
	[InlineData( "", "8069", true, "" )]
	public void BuildUrl( string address, string port, bool useHttps, string expected )
		=> Assert.Equal( expected, OdooEndpoint.BuildUrl( address, port, useHttps ) );

	[Theory]
	[InlineData( "https://pdm.example.com" )]
	[InlineData( "http://localhost:8069" )]
	[InlineData( "http://127.0.0.1:8069" )]
	[InlineData( "http://[::1]:8069" )]
	public void SafeUrls_AreAccepted( string url )
		=> Assert.Null( OdooEndpoint.InsecureReason( url, allowPlainHttp: false ) );

	[Theory]
	[InlineData( "http://10.0.0.68:8069" )]
	[InlineData( "http://pdm.example.com" )]
	public void PlainHttpToAnotherComputer_IsRefused( string url )
		=> Assert.Contains( "unencrypted", OdooEndpoint.InsecureReason( url, allowPlainHttp: false ) );

	[Fact]
	public void PlainHttp_IsAccepted_WhenTheUserTurnedHttpsOff()
		=> Assert.Null( OdooEndpoint.InsecureReason( "http://10.0.0.68:8069", allowPlainHttp: true ) );

	[Theory]
	[InlineData( null )]
	[InlineData( "" )]
	[InlineData( "not a url" )]
	[InlineData( "ftp://pdm.example.com" )]
	public void MissingOrOtherSchemes_AreRefused( string? url )
		=> Assert.NotNull( OdooEndpoint.InsecureReason( url, allowPlainHttp: true ) );

	[Theory]
	[InlineData( "pdm.example.com", "", true, "pdm.example.com", 443 )]
	[InlineData( "pdm.example.com", "", false, "pdm.example.com", 80 )]
	[InlineData( "pdm.example.com/odoo", "8443", true, "pdm.example.com", 8443 )]
	[InlineData( "https://pdm.example.com:8443", "", true, "pdm.example.com", 8443 )]
	[InlineData( "localhost", "8069", false, "localhost", 8069 )]
	public void ResolveEndpoint_HandlesFullUrlsAndDefaultPorts( string address, string port, bool useHttps, string expectedHost, int expectedPort )
		=> Assert.Equal( (expectedHost, expectedPort), OdooConnection.ResolveEndpoint( address, port, useHttps ) );

	[Theory]
	[InlineData( "pdm.example.com/odoo", "abc", true )]
	[InlineData( "pdm.example.com/odoo", "0", true )]
	[InlineData( "pdm.example.com/odoo", "65536", true )]
	[InlineData( "pdm.example.com", "8069@evil.com", true )]
	[InlineData( "pdm.example.com/odoo", "8069/evil", true )]
	[InlineData( "pdm.example.com/odoo", "8069?x=1", true )]
	[InlineData( "pdm.example.com/odoo", "8069#frag", true )]
	[InlineData( "https://user@evil.com", "", true )]
	[InlineData( "https://@evil.com", "", true )]
	[InlineData( "https://pdm.example.com:8069@evil.com", "", true )]
	[InlineData( "pdm.example.com:", "", true )]
	[InlineData( "ftp://pdm.example.com", "", true )]
	[InlineData( "", "", true )]
	public void ResolveEndpoint_RejectsInvalidPortsAndNonHttpSchemes( string address, string port, bool useHttps )
		=> Assert.Null( OdooConnection.ResolveEndpoint( address, port, useHttps ) );

	[Theory]
	[InlineData( "pdm.example.com", "8069@evil.com", true )]
	[InlineData( "pdm.example.com/odoo", "8069/evil", true )]
	[InlineData( "pdm.example.com/odoo", "8069?x=1", true )]
	[InlineData( "pdm.example.com/odoo", "8069#frag", true )]
	[InlineData( "pdm.example.com/odoo", "abc", true )]
	[InlineData( "pdm.example.com/odoo", "0", true )]
	[InlineData( "pdm.example.com/odoo", "65536", true )]
	[InlineData( "https://user@evil.com", "", true )]
	[InlineData( "user@evil.com", "", true )]
	public void BuildUrl_RejectsInjectedPortUserInfoOrQuerySegments( string address, string port, bool useHttps )
	{
		string built = OdooEndpoint.BuildUrl( address, port, useHttps );
		Assert.Equal( "", built );
		Assert.NotNull( OdooEndpoint.InsecureReason( built, allowPlainHttp: true ) );
		Assert.Null( OdooConnection.ResolveEndpoint( address, port, useHttps ) );
	}

	[Theory]
	[InlineData( "https://user@evil.com" )]
	[InlineData( "https://@evil.com" )]
	[InlineData( "https://pdm.example.com:8069@evil.com" )]
	[InlineData( "https://pdm.example.com:8069?x=1" )]
	[InlineData( "https://pdm.example.com:8069#frag" )]
	public void InsecureReason_RejectsUserInfoQueryAndFragmentUrls( string url )
		=> Assert.NotNull( OdooEndpoint.InsecureReason( url, allowPlainHttp: true ) );
}
