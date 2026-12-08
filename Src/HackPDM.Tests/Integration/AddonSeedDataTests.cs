using HackPDM.Tests.Operations;

namespace HackPDM.Tests.Integration;

/// <summary>
/// Verifies that every record declared in the hackpdm addon's data file
/// (Odoo/addons/hackpdm/data/hp_settings_data.xml) is loaded into Odoo with the expected values.
/// </summary>
[Collection( OdooCollection.Name )]
public class AddonSeedDataTests
{
	private const string Module = "hackpdm";

	public AddonSeedDataTests() => OdooTestServer.ConfigureClient();

	private static async Task<(string Model, int ResId)?> ResolveXmlIdAsync( string xmlId )
	{
		var rows = await OdooRpc.SearchReadAsync( "ir.model.data",
			OdooDomain.Where( "module", Module ).And( "name", xmlId ), [ "model", "res_id" ] );
		if( rows.Value is not { Count: 1 } found )
			return null;
		return ( found[ 0 ].Text( "model" )!, found[ 0 ].Int( "res_id" ) ?? 0 );
	}

	private static async Task<OdooRow> ReadAsync( string model, string xmlId, params string[] fields )
	{
		var resolved = await ResolveXmlIdAsync( xmlId );
		Assert.True( resolved is not null, $"xml id {Module}.{xmlId} not found" );
		int id = resolved!.Value.ResId;
		var rows = await OdooRpc.ReadAsync( model, [ id ], fields );
		Assert.True( rows.Value is { Count: 1 }, $"read {model}({id}) returned {rows.Value?.Count ?? 0} rows: {rows.Error}" );
		return rows.Value![ 0 ];
	}

	private static async Task AssertBoolSettingAsync( string xmlId, string expectedName, string expectedDesc, bool expectedValue )
	{
		await OdooTestServer.LoginAsync();
		OdooRow row = await ReadAsync( "hp.settings", xmlId, "name", "description", "type", "bool_value" );
		Assert.Equal( expectedName, row[ "name" ] );
		Assert.Equal( expectedDesc, row[ "description" ] );
		Assert.Equal( "bool", row[ "type" ] );
		Assert.Equal( expectedValue, row[ "bool_value" ] );
	}

	public static TheoryData<string, string> AllXmlRecords()
	{
		TheoryData<string, string> data = new();
		foreach( var (id, model) in AddonSeedDataFileTests.XmlRecords() )
			data.Add( id, model );
		return data;
	}

	[OdooTheory]
	[MemberData( nameof( AllXmlRecords ) )]
	public async Task EveryXmlRecord_IsLoadedWithItsModel( string xmlId, string model )
	{
		await OdooTestServer.LoginAsync();
		var resolved = await ResolveXmlIdAsync( xmlId );
		Assert.True( resolved is not null, $"{Module}.{xmlId} missing from ir.model.data" );
		Assert.Equal( model, resolved!.Value.Model );

		var count = await OdooRpc.SearchCountAsync( model, OdooDomain.Where( "id", resolved.Value.ResId ) );
		Assert.Equal( 1, count.Value );
	}

	[OdooFact]
	public Task Settings_RestrictProperties()
		=> AssertBoolSettingAsync( "hp_settings_restrict_properties", "restrict_properties", "don't allow unknown properties", true );

	[OdooFact]
	public Task Settings_RestrictTypes()
		=> AssertBoolSettingAsync( "hp_settings_restrict_types", "restrict_types", "only known file types", true );

	[OdooFact]
	public async Task Settings_ClientVersion()
	{
		await OdooTestServer.LoginAsync();
		OdooRow row = await ReadAsync( "hp.settings", "hp_settings_client_version", "name", "description", "type", "char_value" );

		Assert.Equal( "client_version", row[ "name" ] );
		Assert.Equal( "char", row[ "type" ] );
		Assert.Equal( ">=1.1.0, <2.0.0", row[ "char_value" ] );
		Assert.True( ClientUpdate.CheckVersion( ClientUpdate.Current, row[ "char_value" ] as string ).IsAllowed );
	}

	[OdooFact]
	public async Task Settings_ClientDownload_AreSeededEmpty()
	{
		await OdooTestServer.LoginAsync();
		foreach( string xmlId in new[] { "hp_settings_client_download_url", "hp_settings_client_download_sha256" } )
		{
			OdooRow row = await ReadAsync( "hp.settings", xmlId, "name", "type", "char_value" );
			Assert.Equal( xmlId[ "hp_settings_".Length.. ], row[ "name" ] );
			Assert.Equal( "char", row[ "type" ] );
			Assert.True( row[ "char_value" ] is false or "", $"{xmlId} = {row[ "char_value" ]}" );
		}
	}

	[OdooFact]
	public async Task ProductionInstall_ExcludesHpTestModel()
	{
		await OdooTestServer.LoginAsync();
		var testModule = await OdooRpc.SearchCountAsync( "ir.module.module",
			OdooDomain.Where( "name", "hackpdm_test" ).And( "state", "installed" ) );
		if( testModule.Value > 0 )
			return;

		var hpTestModel = await OdooRpc.SearchCountAsync( "ir.model", OdooDomain.Where( "model", "hp.test" ) );
		Assert.Equal( 0, hpTestModel.Value );
	}
}
