using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

using HackPDM.Core.Automation;
using HackPDM.Tests.Mocks;

namespace HackPDM.Tests.Core;

/// <summary>Regression tests for M-23 (ISettingsProvider batch error reporting) and H-07 (JsonIgnore exclusion).</summary>
public sealed class AuditSettingsFixTests : IDisposable
{
	private readonly TempDir _dir = new( "audit-settings", create: false );

	private string FilePath => this._dir.Combine( "config", "settings.json" );

	public void Dispose() => this._dir.Dispose();

	private JsonFileSettingsProvider Open() => new( this.FilePath );

	[Fact]
	public void TrySetMany_And_SetManyOrThrow_PersistAndRemoveValues()
	{
		JsonFileSettingsProvider settings = this.Open();
		ISettingsProvider provider = settings;

		bool ok = provider.TrySetMany(
		[
			new( "OdooAddress", "pdm.example.com" ),
			new( "OdooPort", "443" ),
			new( "OdooUseHttps", true ),
		], out string? error );

		Assert.True( ok );
		Assert.Null( error );

		provider.SetManyOrThrow(
		[
			new( "OdooDb", "prod" ),
			new( "OdooPort", null ),
		] );

		JsonFileSettingsProvider reloaded = this.Open();
		Assert.Equal( "pdm.example.com", reloaded.Get<string>( "OdooAddress" ) );
		Assert.False( reloaded.Contains( "OdooPort" ) );
		Assert.True( reloaded.Get<bool>( "OdooUseHttps" ) );
		Assert.Equal( "prod", reloaded.Get<string>( "OdooDb" ) );
	}

	[Fact]
	public void TrySetMany_And_SetManyOrThrow_EmptyBatch_SucceedsWithoutWriting()
	{
		JsonFileSettingsProvider settings = this.Open();
		ISettingsProvider provider = settings;

		Assert.True( provider.TrySetMany( [], out string? error ) );
		Assert.Null( error );
		provider.SetManyOrThrow( [] );
		Assert.False( File.Exists( this.FilePath ) );
	}

	[Fact]
	public void TrySetMany_And_SetManyOrThrow_NullBatch_ThrowsArgumentNullException()
	{
		JsonFileSettingsProvider settings = this.Open();
		_ = Assert.Throws<ArgumentNullException>( () => settings.TrySetMany( null!, out _ ) );
		_ = Assert.Throws<ArgumentNullException>( () => settings.SetManyOrThrow( null! ) );
	}

	[Fact]
	public void TrySetMany_And_SetManyOrThrow_SurfaceWriteFailures_ThroughISettingsProvider_AndRecover()
	{
		Directory.CreateDirectory( this.FilePath );
		try {
			JsonFileSettingsProvider settings = this.Open();
			ISettingsProvider provider = settings;
			List<string> errorEvents = [];
			settings.ErrorOccurred += errorEvents.Add;

			KeyValuePair<string, object?>[] batch =
			[
				new( nameof( SavedProfileData.PWAPathAbsolute ), "/vault/path" ),
				new( nameof( PdmConstants.TemporaryPath ), "/vault/temp" ),
			];

			Assert.False( provider.TrySetMany( batch, out string? error ) );
			Assert.NotNull( error );
			Assert.False( settings.TrySetMany( batch ) );

			Exception batchEx = Assert.ThrowsAny<Exception>( () => provider.SetManyOrThrow( batch ) );
			Assert.True( batchEx is IOException or UnauthorizedAccessException );

			Exception singleEx = Assert.ThrowsAny<Exception>( () => provider.SetOrThrow( "StatusAutoClose", true ) );
			Assert.True( singleEx is IOException or UnauthorizedAccessException );

			Assert.Equal( 4, errorEvents.Count );

			Directory.Delete( this.FilePath );
			provider.SetManyOrThrow( batch );

			JsonFileSettingsProvider reloaded = this.Open();
			Assert.Equal( "/vault/path", reloaded.Get<string>( nameof( SavedProfileData.PWAPathAbsolute ) ) );
			Assert.Equal( "/vault/temp", reloaded.Get<string>( nameof( PdmConstants.TemporaryPath ) ) );
		} finally {
			if( Directory.Exists( this.FilePath ) ) {
				Directory.Delete( this.FilePath, recursive: true );
			}
		}
	}

	[Fact]
	public void DefaultInterfaceMethods_WorkForInMemoryAndFailingProviders()
	{
		ISettingsProvider memory = new InMemorySettingsProvider();
		memory.SetOrThrow( "StatusHistoryLength", 2500 );
		Assert.True( memory.TrySetMany(
		[
			new( "StatusAutoClose", true ),
			new( HackDefaults.PersistDownloadResumeKey, false ),
		], out string? memError ) );
		Assert.Null( memError );
		Assert.Equal( 2500, memory.Get<int>( "StatusHistoryLength" ) );
		Assert.True( memory.Get<bool>( "StatusAutoClose" ) );
		Assert.False( memory.Get<bool>( HackDefaults.PersistDownloadResumeKey, true ) );

		ISettingsProvider failing = new ThrowingSettingsProvider();
		Assert.False( failing.TrySetMany( [ new( "Key", "Value" ) ], out string? failError ) );
		Assert.Equal( "disk full", failError );
		_ = Assert.Throws<IOException>( () => failing.SetManyOrThrow( [ new( "Key", "Value" ) ] ) );
	}

	[Fact]
	public void AutomationJson_ExcludesJsonIgnorePasswordProperty()
	{
		SampleCredentialModel model = new() { OdooUser = "alice", OdooPass = "super-secret-token" };
		string[] names = AutomationJson.PropertiesOf( typeof( SampleCredentialModel ) )
			.Select( static p => p.Name )
			.ToArray();

		Assert.Contains( nameof( SampleCredentialModel.OdooUser ), names );
		Assert.DoesNotContain( nameof( SampleCredentialModel.OdooPass ), names );

		JsonNode? node = AutomationJson.ToNode( model );
		JsonObject obj = Assert.IsType<JsonObject>( node );
		Assert.Equal( "alice", obj[ nameof( SampleCredentialModel.OdooUser ) ]?.GetValue<string>() );
		Assert.False( obj.ContainsKey( nameof( SampleCredentialModel.OdooPass ) ) );
	}

	private sealed class SampleCredentialModel
	{
		public string OdooUser { get; set; } = string.Empty;

		[JsonIgnore]
		public string OdooPass { get; set; } = string.Empty;
	}

	private sealed class ThrowingSettingsProvider : ISettingsProvider
	{
		public T? Get<T>( string key, T? defaultValue = default ) => defaultValue;
		public void Set<T>( string key, T value ) => throw new IOException( "disk full" );
		public bool Contains( string key ) => false;
		public void Remove( string key ) => throw new IOException( "disk full" );
	}
}