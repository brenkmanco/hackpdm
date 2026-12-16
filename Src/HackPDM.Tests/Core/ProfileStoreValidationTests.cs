using System;
using System.IO;
using System.Threading.Tasks;

using HackPDM.Tests.Operations;

namespace HackPDM.Tests.Core;

[Collection( SharedStateCollection.Name )]
public sealed class ProfileStoreValidationTests
{
	[Fact]
	public void Apply_ThrowsArgumentNullException_WhenProfileIsNull()
	{
		Assert.Throws<ArgumentNullException>( static () => ProfileStore.Apply( null! ) );
	}

	[Theory]
	[InlineData( "", "", true )]
	[InlineData( "   ", "", true )]
	[InlineData( "ftp://odoo.example.com", "", true )]
	[InlineData( "https://user:pass@odoo.example.com", "", true )]
	[InlineData( "https://odoo.example.com?db=prod", "", true )]
	[InlineData( "https://odoo.example.com#frag", "", true )]
	[InlineData( "odoo.example.com", "0", true )]
	[InlineData( "odoo.example.com", "65536", true )]
	[InlineData( "odoo.example.com", "abc", true )]
	[InlineData( "https://odoo.example.com:8069", "8443", true )]
	public void Apply_RejectsInvalidEndpoint_AndLeavesStateUnchanged(
		string address,
		string port,
		bool useHttps )
	{
		using ScopedOdooEnvironment env = new( "http://127.0.0.1:8069" );
		string newVault = Path.Combine( Path.GetDirectoryName( env.Vault )!, "NewVault" );
		OdooLookupCache sentinelLookups = new() { HpProperties = [ new HpProperty { id = 7, name = "Material" } ] };
		OdooDefaults.Instance.Lookups = sentinelLookups;

		SavedProfileData invalid = new()
		{
			OdooAddress = address,
			OdooPort = port,
			OdooUseHttps = useHttps,
			OdooDb = "otherdb",
			PWAPathAbsolute = newVault,
			Username = "mallory",
			Password = "bad",
		};

		Assert.Throws<ArgumentException>( () => ProfileStore.Apply( invalid ) );

		Assert.Equal( "127.0.0.1", OdooDefaults.Instance.OdooAddress );
		Assert.Equal( "", OdooDefaults.Instance.OdooPort );
		Assert.Equal( "testdb", OdooDefaults.Instance.OdooDb );
		Assert.False( OdooDefaults.Instance.OdooUseHttps );
		Assert.Equal( "http://127.0.0.1:8069", OdooDefaults.Instance.OdooUrl );
		Assert.Equal( 10, OdooDefaults.Instance.OdooId );
		Assert.Same( sentinelLookups, OdooDefaults.Instance.Lookups );
		Assert.Equal( env.Vault, HackDefaults.Instance.PwaPathAbsolute );
	}

	[Fact]
	public void Apply_RejectsInvalidOrOverlappingPwaPath_WithoutPersistingEndpointChanges()
	{
		using ScopedOdooEnvironment env = new( "http://127.0.0.1:8069" );
		OdooLookupCache sentinelLookups = new() { HpProperties = [ new HpProperty { id = 3, name = "Finish" } ] };
		OdooDefaults.Instance.Lookups = sentinelLookups;

		string[] invalidPaths =
		[
			"",
			"   ",
			"relative/pwa",
			Path.Combine( env.Vault, "bad\0dir" ),
			env.TempDir,
			Path.Combine( env.TempDir, "nested" ),
			Path.GetDirectoryName( env.TempDir )!,
		];

		foreach( string badPath in invalidPaths ) {
			SavedProfileData invalid = new()
			{
				OdooAddress = "odoo.example.com",
				OdooPort = "8443",
				OdooUseHttps = true,
				OdooDb = "prod",
				PWAPathAbsolute = badPath,
			};

			Assert.Throws<ArgumentException>( () => ProfileStore.Apply( invalid ) );
			Assert.Equal( "127.0.0.1", OdooDefaults.Instance.OdooAddress );
			Assert.Equal( "testdb", OdooDefaults.Instance.OdooDb );
			Assert.Equal( 10, OdooDefaults.Instance.OdooId );
			Assert.Same( sentinelLookups, OdooDefaults.Instance.Lookups );
			Assert.Equal( env.Vault, HackDefaults.Instance.PwaPathAbsolute );
		}
	}

	[Fact]
	public void Apply_RejectsPortUpdate_WhenNoAddressIsConfigured()
	{
		using ScopedOdooEnvironment env = new();
		OdooDefaults.Instance.OdooAddress = "";

		SavedProfileData invalid = new()
		{
			OdooAddress = null,
			OdooPort = "8069",
		};

		Assert.Throws<ArgumentException>( () => ProfileStore.Apply( invalid ) );
		Assert.Equal( "", OdooDefaults.Instance.OdooPort );
	}

	[Fact]
	public void Apply_NormalizesEndpointAndTrimsPwaPath_BeforePersisting()
	{
		using ScopedOdooEnvironment env = new();
		string newVault = Path.Combine( Path.GetDirectoryName( env.Vault )!, "NormalizedVault" );
		SavedProfileData valid = new()
		{
			OdooAddress = "  https://odoo.example.com:8443/pdm/  ",
			OdooPort = "",
			OdooUseHttps = false,
			OdooDb = "prod",
			PWAPathAbsolute = $"  {newVault}  ",
			Username = "bob",
			Password = "pw",
		};

		ProfileStore.Apply( valid );

		OdooDefaults odoo = OdooDefaults.Instance;
		Assert.Equal( "odoo.example.com/pdm", odoo.OdooAddress );
		Assert.Equal( "8443", odoo.OdooPort );
		Assert.True( odoo.OdooUseHttps );
		Assert.Equal( "https://odoo.example.com:8443/pdm", odoo.OdooUrl );
		Assert.Equal( "prod", odoo.OdooDb );
		Assert.Equal( 0, odoo.OdooId );
		Assert.Same( OdooLookupCache.Empty, odoo.Lookups );
		Assert.Equal( newVault, HackDefaults.Instance.PwaPathAbsolute );
		Assert.Equal( "odoo.example.com/pdm", odoo.Settings?.Get<string>( nameof( OdooDefaults.OdooAddress ) ) );
		Assert.Equal( "8443", odoo.Settings?.Get<string>( nameof( OdooDefaults.OdooPort ) ) );
		Assert.True( odoo.Settings?.Get<bool>( nameof( OdooDefaults.OdooUseHttps ) ) );
	}

	[Fact]
	public void Apply_PartialProfile_PreservesOmittedEndpointAndPwaFields()
	{
		using ScopedOdooEnvironment env = new( "http://127.0.0.1:8069" );
		SavedProfileData partialDbOnly = new()
		{
			OdooDb = "staging",
			Username = "bob",
		};

		ProfileStore.Apply( partialDbOnly );

		Assert.Equal( "127.0.0.1", OdooDefaults.Instance.OdooAddress );
		Assert.Equal( "", OdooDefaults.Instance.OdooPort );
		Assert.False( OdooDefaults.Instance.OdooUseHttps );
		Assert.Equal( "staging", OdooDefaults.Instance.OdooDb );
		Assert.Equal( "bob", OdooDefaults.Instance.OdooUser );
		Assert.Equal( env.Vault, HackDefaults.Instance.PwaPathAbsolute );
		Assert.Equal( 0, OdooDefaults.Instance.OdooId );

		string newVault = Path.Combine( Path.GetDirectoryName( env.Vault )!, "PartialVault" );
		SavedProfileData partialVaultOnly = new()
		{
			PWAPathAbsolute = newVault,
		};

		ProfileStore.Apply( partialVaultOnly );

		Assert.Equal( "127.0.0.1", OdooDefaults.Instance.OdooAddress );
		Assert.Equal( newVault, HackDefaults.Instance.PwaPathAbsolute );
	}

	[Fact]
	public async Task ApplyAsync_PropagatesValidationFailure_AndHonorsCancellation()
	{
		using ScopedOdooEnvironment env = new();
		SavedProfileData invalid = new()
		{
			OdooAddress = "odoo.example.com",
			OdooPort = "99999",
		};

		await Assert.ThrowsAsync<ArgumentException>( () => ProfileStore.ApplyAsync( invalid ) );

		SavedProfileData valid = new()
		{
			OdooAddress = "odoo.example.com",
			OdooPort = "443",
			OdooUseHttps = true,
			PWAPathAbsolute = env.Vault,
		};

		await Assert.ThrowsAnyAsync<OperationCanceledException>( () => ProfileStore.ApplyAsync( valid, TestKit.Canceled ) );
	}
}