namespace HackPDM.Tests.Core;

[Collection( SharedStateCollection.Name )]
public sealed class SingleInstanceGuardTests : IDisposable
{
	private readonly TempDir _dir = new( "single-instance" );
	private readonly IDisposable _clearMultiEnv = TestKit.WithEnvVar( SingleInstanceGuard.AllowMultiInstanceEnvVar, null );

	public void Dispose()
	{
		this._clearMultiEnv.Dispose();
		this._dir.Dispose();
	}

	[Fact]
	public void TryAcquire_Succeeds_AndCreatesLockFileInDataDirectory()
	{
		string dataDir = this._dir.SubDir( "data-a" );
		using SingleInstanceGuard? guard = SingleInstanceGuard.TryAcquire( dataDir );

		Assert.NotNull( guard );
		Assert.False( guard.IsBypassed );
		Assert.Equal( Path.Combine( dataDir, SingleInstanceGuard.LockFileName ), guard.LockFilePath );
		Assert.True( File.Exists( guard.LockFilePath ) );
	}

	[Fact]
	public void TryAcquire_SecondAcquireOnSameDirectory_ReturnsNull()
	{
		string dataDir = this._dir.SubDir( "data-same" );
		using SingleInstanceGuard? first = SingleInstanceGuard.TryAcquire( dataDir );
		using SingleInstanceGuard? second = SingleInstanceGuard.TryAcquire( dataDir );
		using SingleInstanceGuard? trailingSeparator = SingleInstanceGuard.TryAcquire( dataDir + Path.DirectorySeparatorChar );

		Assert.NotNull( first );
		Assert.Null( second );
		Assert.Null( trailingSeparator );
	}

	[Fact]
	public void Dispose_ReleasesLock_AndAllowsReAcquire()
	{
		string dataDir = this._dir.SubDir( "data-reacquire" );
		SingleInstanceGuard? first = SingleInstanceGuard.TryAcquire( dataDir );
		Assert.NotNull( first );
		Assert.Null( SingleInstanceGuard.TryAcquire( dataDir ) );

		first.Dispose();
		first.Dispose();

		using SingleInstanceGuard? second = SingleInstanceGuard.TryAcquire( dataDir );
		Assert.NotNull( second );
	}

	[Fact]
	public void TryAcquire_DistinctDirectories_CanRunConcurrently()
	{
		string dirA = this._dir.SubDir( "data-1" );
		string dirB = this._dir.SubDir( "data-2" );

		using SingleInstanceGuard? guardA = SingleInstanceGuard.TryAcquire( dirA );
		using SingleInstanceGuard? guardB = SingleInstanceGuard.TryAcquire( dirB );

		Assert.NotNull( guardA );
		Assert.NotNull( guardB );
		Assert.NotEqual( guardA.LockFilePath, guardB.LockFilePath );
	}

	[Fact]
	public void TryAcquire_DefaultDirectory_UsesCanonicalAppDataPathsData()
	{
		string isolatedDir = this._dir.SubDir( "env-data" );
		using IDisposable dataEnv = TestKit.WithEnvVar( AppDataPaths.DataDirVariable, isolatedDir );

		using SingleInstanceGuard? first = SingleInstanceGuard.TryAcquire();
		using SingleInstanceGuard? second = SingleInstanceGuard.TryAcquire();

		Assert.NotNull( first );
		Assert.Null( second );
		Assert.Equal( Path.Combine( isolatedDir, SingleInstanceGuard.LockFileName ), first.LockFilePath );
	}

	[Fact]
	public void TryAcquire_AllowMultiInstanceTrue_BypassesLockWithoutDisturbingHolder()
	{
		string dataDir = this._dir.SubDir( "data-multi" );
		using SingleInstanceGuard? primary = SingleInstanceGuard.TryAcquire( dataDir );
		Assert.NotNull( primary );

		SingleInstanceGuard? bypassed = SingleInstanceGuard.TryAcquire( dataDir, allowMultiInstance: true );
		Assert.NotNull( bypassed );
		Assert.True( bypassed.IsBypassed );

		bypassed.Dispose();
		Assert.Null( SingleInstanceGuard.TryAcquire( dataDir ) );
	}

	[Fact]
	public void TryAcquire_AllowMultiInstanceEnvVar_BypassesLockWhenParamIsFalse()
	{
		string dataDir = this._dir.SubDir( "data-multi-env" );
		using SingleInstanceGuard? primary = SingleInstanceGuard.TryAcquire( dataDir );
		Assert.NotNull( primary );

		using( TestKit.WithEnvVar( SingleInstanceGuard.AllowMultiInstanceEnvVar, "1" ) ) {
			using SingleInstanceGuard? bypassed = SingleInstanceGuard.TryAcquire( dataDir );
			Assert.NotNull( bypassed );
			Assert.True( bypassed.IsBypassed );
		}

		Assert.Null( SingleInstanceGuard.TryAcquire( dataDir ) );
	}

	[Theory]
	[InlineData( "" )]
	[InlineData( "   " )]
	public void TryAcquire_EmptyOrWhitespaceDirectory_ThrowsArgumentException( string invalidDir )
	{
		Assert.Throws<ArgumentException>( () => SingleInstanceGuard.TryAcquire( invalidDir ) );
	}
}