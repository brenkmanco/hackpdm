using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;


using Xunit;

namespace HackPDM.Tests.Core;

/// <summary>The settings file that replaced the packaged app's LocalSettings.</summary>
public sealed class JsonFileSettingsProviderTests : IDisposable
{
	private readonly string _dir = Path.Combine( Path.GetTempPath(), $"hackpdm-settings-{Guid.NewGuid():N}" );
	private string FilePath => Path.Combine( _dir, "config", "settings.json" );

	public void Dispose()
	{
		try
		{
			string dir = Path.GetDirectoryName( FilePath )!;
			if( !OperatingSystem.IsWindows() )
			{
				if( Directory.Exists( dir ) )
					File.SetUnixFileMode( dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute );
				if( File.Exists( FilePath ) )
					File.SetUnixFileMode( FilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite );
			}
		}
		catch { }
		if( Directory.Exists( _dir ) )
			Directory.Delete( _dir, recursive: true );
	}

	[Fact]
	public void Values_AreKeptAcrossRuns_WithTheirTypes()
	{
		JsonFileSettingsProvider first = new( FilePath );
		Assert.False( first.Existed );
		first.Set( "OdooAddress", "10.0.0.68" );
		first.Set( "OdooPort", "8069" );
		first.Set( "AreaFactor", 0.0254m ); // decimal: LocalSettings could not hold this one
		first.Set( "Retries", 3 );
		first.Set( "Enabled", true );

		JsonFileSettingsProvider second = new( FilePath ); // the next run
		Assert.True( second.Existed );
		Assert.Equal( "10.0.0.68", second.Get<string>( "OdooAddress" ) );
		Assert.Equal( "8069", second.Get<string>( "OdooPort" ) );
		Assert.Equal( 0.0254m, second.Get<decimal>( "AreaFactor" ) );
		Assert.Equal( 3, second.Get<int>( "Retries" ) );
		Assert.True( second.Get<bool>( "Enabled" ) );
	}

	[Fact]
	public void MissingOrMismatchedValues_GiveTheDefault()
	{
		JsonFileSettingsProvider settings = new( FilePath );
		settings.Set( "OdooPort", "not a number" );

		Assert.Equal( "fallback", settings.Get( "Nothing", "fallback" ) );
		Assert.Equal( 8069, settings.Get( "OdooPort", 8069 ) ); // saved as text, asked as a number
		Assert.Null( settings.Get<string>( "Nothing" ) );
	}

	[Fact]
	public void SettingNull_RemovesTheKey()
	{
		JsonFileSettingsProvider settings = new( FilePath );
		settings.Set( "SwLicenseKey", "abc" );
		settings.Set<string?>( "SwLicenseKey", null );

		Assert.False( settings.Contains( "SwLicenseKey" ) );
		Assert.False( new JsonFileSettingsProvider( FilePath ).Contains( "SwLicenseKey" ) );
	}

	[Fact]
	public void ImportMissing_BringsOldValuesOver_WithoutReplacingNewOnes()
	{
		JsonFileSettingsProvider settings = new( FilePath );
		settings.Set( "OdooDb", "new-db" );

		int added = settings.ImportMissing(
		[
			new( "OdooDb", "old-db" ),
			new( "OdooAddress", "old-host" ),
			new( "Empty", null ),
		] );

		Assert.Equal( 1, added );
		Assert.Equal( "new-db", settings.Get<string>( "OdooDb" ) );
		Assert.Equal( "old-host", new JsonFileSettingsProvider( FilePath ).Get<string>( "OdooAddress" ) );
	}

	[Fact]
	public void UnreadableFile_StartsWithDefaults_AndIsKeptAsACopy()
	{
		Directory.CreateDirectory( Path.GetDirectoryName( FilePath )! );
		File.WriteAllText( FilePath, "{ not json" );

		JsonFileSettingsProvider settings = new( FilePath );
		Assert.Null( settings.Get<string>( "OdooAddress" ) );
		Assert.Single( settings.Errors );
		Assert.Single( Directory.GetFiles( Path.GetDirectoryName( FilePath )!, "settings.json.unreadable-*" ) );

		settings.Set( "OdooAddress", "host" );
		Assert.Equal( "host", new JsonFileSettingsProvider( FilePath ).Get<string>( "OdooAddress" ) );
	}

	[Fact]
	public void SavedFile_IsPlainJson_ForPeopleToRead()
	{
		JsonFileSettingsProvider settings = new( FilePath );
		settings.Set( "OdooDb", "odoopdm" );

		string json = File.ReadAllText( FilePath );
		Assert.Contains( "\"OdooDb\": \"odoopdm\"", json );
		Assert.Empty( Directory.GetFiles( Path.GetDirectoryName( FilePath )!, "*.tmp" ) );
	}

	[Fact]
	public void ZeroReflectionPaths_SupportFloatJsonElementAndAllPrimitives()
	{
		JsonFileSettingsProvider settings = new( FilePath );
		settings.Set( "Scale", 1.25f );
		settings.Set( "Big", 9876543210L );
		settings.Set( "Ratio", 2.5d );

		using var doc = System.Text.Json.JsonDocument.Parse( "{\"A\":42,\"B\":\"ok\"}" );
		settings.Set( "Obj", doc.RootElement );

		int added = settings.ImportMissing(
		[
			new( "ImportedFloat", 3.5f ),
			new( "ImportedBool", true ),
			new( "ImportedInt", 7 ),
			new( "ImportedLong", 1234567890123L ),
			new( "ImportedDouble", 6.25d ),
			new( "ImportedDecimal", 0.125m ),
			new( "ImportedStrings", new[] { "x", "y" } ),
		] );

		Assert.Equal( 7, added );

		JsonFileSettingsProvider reloaded = new( FilePath );
		Assert.Equal( 1.25f, reloaded.Get<float>( "Scale" ) );
		Assert.Equal( 9876543210L, reloaded.Get<long>( "Big" ) );
		Assert.Equal( 2.5d, reloaded.Get<double>( "Ratio" ) );
		Assert.Equal( 3.5f, reloaded.Get<float>( "ImportedFloat" ) );
		Assert.True( reloaded.Get<bool>( "ImportedBool" ) );
		Assert.Equal( 7, reloaded.Get<int>( "ImportedInt" ) );
		Assert.Equal( 1234567890123L, reloaded.Get<long>( "ImportedLong" ) );
		Assert.Equal( 6.25d, reloaded.Get<double>( "ImportedDouble" ) );
		Assert.Equal( 0.125m, reloaded.Get<decimal>( "ImportedDecimal" ) );

		var obj = reloaded.Get<System.Text.Json.JsonElement>( "Obj" );
		Assert.Equal( System.Text.Json.JsonValueKind.Object, obj.ValueKind );
		Assert.Equal( 42, obj.GetProperty( "A" ).GetInt32() );
		Assert.Equal( "ok", obj.GetProperty( "B" ).GetString() );
	}

	[Theory]
	[InlineData( "null" )]
	[InlineData( "[1, 2, 3]" )]
	public void NonObjectRootJson_RecordsErrorAndBacksUpFile( string content )
	{
		Directory.CreateDirectory( Path.GetDirectoryName( FilePath )! );
		File.WriteAllText( FilePath, content );

		JsonFileSettingsProvider settings = new( FilePath );
		Assert.Single( settings.Errors );
		Assert.Single( Directory.GetFiles( Path.GetDirectoryName( FilePath )!, "settings.json.unreadable-*" ) );
		Assert.Null( settings.Get<string>( "OdooAddress" ) );
	}

	[Fact]
	public void SetMany_BatchesAndPersistsValuesCleanly()
	{
		JsonFileSettingsProvider settings = new( FilePath );
		settings.SetMany(
		[
			new( "KeyA", "alpha" ),
			new( "KeyB", 42 ),
			new( "KeyC", true ),
		] );

		settings.SetMany(
		[
			new( "KeyD", "delta" ),
			new( "KeyB", null ),
		] );
		settings.Set( "KeyE", 99L );

		JsonFileSettingsProvider reloaded = new( FilePath );
		Assert.Equal( "alpha", reloaded.Get<string>( "KeyA" ) );
		Assert.Null( reloaded.Get<int?>( "KeyB" ) );
		Assert.True( reloaded.Get<bool>( "KeyC" ) );
		Assert.Equal( "delta", reloaded.Get<string>( "KeyD" ) );
		Assert.Equal( 99L, reloaded.Get<long>( "KeyE" ) );
	}

	[Fact]
	public void UnreadableFile_WhenBackupFails_ProtectsExistingFileFromOverwrite()
	{
		if( OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable( "USER" ) == "root" )
			return;

		string configDir = Path.GetDirectoryName( FilePath )!;
		Directory.CreateDirectory( configDir );
		const string originalBytes = "{\"OdooAddress\":\"keep-me\"}";
		File.WriteAllText( FilePath, originalBytes );
		File.SetUnixFileMode( FilePath, UnixFileMode.None );
		File.SetUnixFileMode( configDir, UnixFileMode.UserRead | UnixFileMode.UserExecute );
		try
		{
			JsonFileSettingsProvider settings = new( FilePath );
			Assert.True( settings.IsWriteProtected );
			Assert.NotEmpty( settings.Errors );

			List<string> errorEvents = [];
			settings.ErrorOccurred += errorEvents.Add;
			settings.Set( "OdooAddress", "clobber" );
			Assert.Single( errorEvents );
		}
		finally
		{
			File.SetUnixFileMode( configDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute );
			File.SetUnixFileMode( FilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite );
		}

		Assert.Equal( originalBytes, File.ReadAllText( FilePath ) );
	}

	[Fact]
	public void ExternalModification_IsPreservedAcrossSubsequentSet()
	{
		JsonFileSettingsProvider first = new( FilePath );
		first.Set( "OdooAddress", "host-1" );

		JsonFileSettingsProvider second = new( FilePath );
		second.Set( "ExternalKey", "from-second" );

		first.Set( "OdooDb", "db-1" );

		JsonFileSettingsProvider reloaded = new( FilePath );
		Assert.Equal( "host-1", reloaded.Get<string>( "OdooAddress" ) );
		Assert.Equal( "from-second", reloaded.Get<string>( "ExternalKey" ) );
		Assert.Equal( "db-1", reloaded.Get<string>( "OdooDb" ) );
	}

	[Fact]
	public async Task ConcurrentMultiInstanceSet_PreservesAllKeysAcrossInstances()
	{
		const int rounds = 30;
		JsonFileSettingsProvider first = new( FilePath );
		JsonFileSettingsProvider second = new( FilePath );

		for( int i = 0; i < rounds; i++ )
		{
			int round = i;
			using Barrier barrier = new( 2 );
			await Task.WhenAll(
				Task.Run( () =>
				{
					Assert.True( barrier.SignalAndWait( TimeSpan.FromSeconds( 10 ) ) );
					first.Set( $"a_{round}", round );
				} ),
				Task.Run( () =>
				{
					Assert.True( barrier.SignalAndWait( TimeSpan.FromSeconds( 10 ) ) );
					second.Set( $"b_{round}", round );
				} ) );
		}

		Assert.Empty( first.Errors );
		Assert.Empty( second.Errors );

		using var doc = System.Text.Json.JsonDocument.Parse( File.ReadAllText( FilePath ) );
		Assert.Equal( rounds * 2, doc.RootElement.EnumerateObject().Count() );

		JsonFileSettingsProvider reloaded = new( FilePath );
		for( int i = 0; i < rounds; i++ )
		{
			Assert.Equal( i, reloaded.Get<int?>( $"a_{i}" ) );
			Assert.Equal( i, reloaded.Get<int?>( $"b_{i}" ) );
		}
	}
}
