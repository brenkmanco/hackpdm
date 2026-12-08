using System.Diagnostics;
using System.Security.Cryptography;

using HackPDM.Tests.Core;

namespace HackPDM.Tests.Integration;

/// <summary>
/// The user-facing PDM workflows end to end, through <see cref="PdmWorkflowService"/>
/// against a live Odoo server and a temporary working folder.
/// </summary>
[Collection( OdooCollection.Name )]
public class PdmWorkflowTests() : LiveVaultTests( "vault-wf", "WF" ), IAsyncLifetime
{
	private static readonly string[] SwAssemblyFiles = [ "new.SLDASM", "new.SLDPRT", "old.SLDASM", "tmp engine 2.SLDPRT" ];
	private int _me;

	private string Vault => _temp.Combine( "v1" );
	private string OtherVault => _temp.Combine( "v2" );

	public async Task InitializeAsync()
	{
		if( !OdooTestServer.IsConfigured )
			return;
		Directory.CreateDirectory( Vault );
		UseTestServer( Vault );
		_me = await LoginAndInitializeAsync();
		Assert.NotNull( OdooDefaults.Instance.MyNode );
	}

	public Task DisposeAsync()
	{
		RestoreAndDispose();
		return Task.CompletedTask;
	}

	private string WriteFile( string relative, string contents ) => WriteVaultFile( Vault, relative, contents );
	private Task CommitAsync( params string[] paths ) => _service.CommitAsync( paths.Select( Hack ) );

	private async Task<(string Path, OdooRow Entry, int EntryId)> CommitNewFileAsync( string relative, string contents )
	{
		string path = WriteFile( relative, contents );
		await CommitAsync( path );
		OdooRow entry = await RequireEntryAsync( relative );
		return ( path, entry, RowId( entry ) );
	}

	private async Task GetLatestInOtherVaultAsync( params int[] ids )
	{
		UseVault( OtherVault );
		await _service.GetLatestAsync( ids );
		AssertNoErrors();
	}

	private async Task<string> DownloadHistoricalInOtherVaultAsync( int versionId, string fileName, bool clearReadOnly = false )
	{
		var plan = await _service.PlanVersionDownloadAsync( versionId );
		Assert.NotNull( plan );
		Assert.False( plan.IsLatest );
		UseVault( OtherVault );
		string target = LocalPath( OtherVault, fileName );
		if( clearReadOnly )
			File.SetAttributes( target, FileAttributes.Normal );
		Assert.Empty( await _service.DownloadVersionsAsync( plan.VersionIds ) );
		Assert.True( File.Exists( target ), $"versions [{string.Join( ",", plan.VersionIds.Cast<object>() )}]" );
		return target;
	}

	[OdooFact]
	public async Task Commit_NewFiles_CreatesDirectoriesEntriesAndVersions()
	{
		string a = WriteFile( "Sub/a.txt", "alpha\n" );
		string b = WriteFile( "Sub/Deeper/b.txt", "bravo bravo\n" );
		await CommitAsync( a, b );
		AssertNoErrors();

		OdooRow entryA = await RequireEntryAsync( "Sub/a.txt" );
		OdooRow entryB = await RequireEntryAsync( "Sub/Deeper/b.txt" );
		Assert.Equal( $"root / {_folder} / Sub", entryA[ "directory_complete_name" ] );
		Assert.Equal( $"root / {_folder} / Sub / Deeper", entryB[ "directory_complete_name" ] );

		OdooRow versionA = await VersionAsync( LatestVersionId( entryA ) );
		Assert.Equal( Sha1( a ), versionA[ "checksum" ] );
		Assert.Equal( 6L, Convert.ToInt64( versionA[ "file_size" ] ) );
		Assert.Single( entryA.RefIds( "version_ids" ) );
		Assert.Equal( false, entryA[ "is_checked_out" ] );
	}

	[OdooFact]
	public async Task GetLatest_IntoAnotherWorkingFolder_ReproducesTheFiles()
	{
		await CommitAsync( WriteFile( "Sub/a.txt", "alpha\n" ), WriteFile( "Sub/Deeper/b.txt", "bravo bravo\n" ) );
		AssertNoErrors();
		int[] ids = [ await RequireEntryIdAsync( "Sub/a.txt" ), await RequireEntryIdAsync( "Sub/Deeper/b.txt" ) ];

		await GetLatestInOtherVaultAsync( ids );
		Assert.Equal( "alpha\n", File.ReadAllText( LocalPath( OtherVault, "Sub", "a.txt" ) ) );
		Assert.Equal( "bravo bravo\n", File.ReadAllText( LocalPath( OtherVault, "Sub", "Deeper", "b.txt" ) ) );
		Assert.Contains( _reporter.Notices, n => n.Message.Contains( "Completed! 2 downloaded" ) );

		await _service.GetLatestAsync( ids );
		Assert.Contains( _reporter.Notices, n => n.Message.Contains( "0 downloaded, 2 already up to date" ) );
	}

	[OdooFact]
	public async Task LargeFiles_GoInPieces_ThroughCommitGetLatestNewVersionAndHistory()
	{
		using IDisposable _ = TestKit.TransferLimits( inlineBytes: 64 * 1024, chunkBytes: 100 * 1024 );

		byte[] first = RandomNumberGenerator.GetBytes( 350 * 1024 + 7 );
		string a = WriteFile( "big.txt", "" );
		File.WriteAllBytes( a, first );
		await CommitAsync( a );
		AssertNoErrors();

		OdooRow entry = await RequireEntryAsync( "big.txt" );
		int entryId = RowId( entry );
		int firstVersion = LatestVersionId( entry );
		OdooRow stored = await VersionAsync( firstVersion );
		Assert.Equal( Sha1( a ), stored[ "checksum" ] );
		Assert.Equal( (long)first.Length, Convert.ToInt64( stored[ "file_size" ] ) );
		Assert.NotEmpty( ( await OdooRpc.SearchAsync( "hp.upload",
			OdooDomain.Where( "size", first.Length ).And( "state", "used" ).And( "checksum", Sha1( a ) ) ) ).Unwrap() );

		await GetLatestInOtherVaultAsync( entryId );
		Assert.Equal( first, File.ReadAllBytes( LocalPath( OtherVault, "big.txt" ) ) );
		Assert.DoesNotContain(
			Directory.EnumerateFiles( Path.GetTempPath(), "hackpdm-*.part" ),
			f => File.GetLastWriteTimeUtc( f ) > DateTime.UtcNow.AddMinutes( -5 ) );

		UseVault( Vault );
		await _service.CheckoutAsync( [ entryId ] );
		byte[] second = RandomNumberGenerator.GetBytes( 200 * 1024 );
		File.SetAttributes( a, FileAttributes.Normal );
		File.WriteAllBytes( a, second );
		await CommitAsync( a );
		AssertNoErrors();
		entry = await RequireEntryAsync( "big.txt" );
		Assert.Equal( 2, entry.RefIds( "version_ids" ).Count );
		Assert.Equal( Sha1( a ), ( await VersionAsync( LatestVersionId( entry ) ) )[ "checksum" ] );

		string historical = await DownloadHistoricalInOtherVaultAsync( firstVersion, "big.txt", clearReadOnly: true );
		Assert.Equal( first, File.ReadAllBytes( historical ) );
	}

	[BigFileFact]
	public async Task VeryLargeFile_CommitAndGetLatest()
	{
		long size = BigFileFactAttribute.SizeMb * 1024L * 1024 + 4321;
		string a = WriteFile( "huge.txt", "" );
		await using( FileStream file = File.Create( a ) )
		{
			byte[] block = new byte[ 1024 * 1024 ];
			for( long written = 0; written < size; written += block.Length )
			{
				RandomNumberGenerator.Fill( block );
				await file.WriteAsync( block.AsMemory( 0, (int)Math.Min( block.Length, size - written ) ) );
			}
		}
		string expected = Checksums.OfFile( a )!;

		Stopwatch clock = Stopwatch.StartNew();
		await CommitAsync( a );
		TimeSpan commitTime = clock.Elapsed;
		AssertNoErrors();
		OdooRow entry = await RequireEntryAsync( "huge.txt" );
		OdooRow stored = await VersionAsync( LatestVersionId( entry ) );
		Assert.Equal( expected, stored[ "checksum" ] );
		Assert.Equal( size, Convert.ToInt64( stored[ "file_size" ] ) );

		clock.Restart();
		await GetLatestInOtherVaultAsync( RowId( entry ) );
		TimeSpan downloadTime = clock.Elapsed;
		Assert.Equal( expected, Checksums.OfFile( LocalPath( OtherVault, "huge.txt" ) ) );
		Console.WriteLine( $"[big file] {size / 1024 / 1024} MB: commit {commitTime.TotalSeconds:F1}s, get latest {downloadTime.TotalSeconds:F1}s" );
	}

	[OdooFact]
	public async Task LargeUpload_ContinuesFromWhatTheServerHas_AndRefusesADamagedFile()
	{
		using IDisposable _ = TestKit.TransferLimits( chunkBytes: 1000 );

		byte[] data = RandomNumberGenerator.GetBytes( 3500 );
		using MemoryStream stream = new( data );
		Result<int> uploaded = await ContentTransfer.UploadAsync( stream );
		Assert.True( uploaded.Ok, uploaded.Error );
		OdooRow row = ( await OdooRpc.ReadAsync(
			"hp.upload", [ uploaded.Value ], [ "state", "received", "size" ] ) ).Unwrap()[ 0 ];
		Assert.Equal( "done", row[ "state" ] );
		Assert.Equal( 3500, row.Int( "received" ) );

		var begun = ( await OdooRpc.ExecuteAsync<OdooRow>(
			"hp.upload", "upload_begin", [ data.Length, TestKit.Sha1Hex( data ) ] ) ).Unwrap();
		int id = begun.Int( "id" ) ?? 0;
		async Task<int> SendChunkAsync( int offset, byte[] src, int start, int len )
			=> ( await OdooRpc.ExecuteAsync<int>(
				"hp.upload", "upload_chunk", [ id, offset, Convert.ToBase64String( src, start, len ) ] ) ).Unwrap();

		Assert.Equal( 0, await SendChunkAsync( 1000, data, 1000, 1000 ) );
		Assert.Equal( 1000, await SendChunkAsync( 0, data, 0, 1000 ) );
		Assert.Equal( 3500, await SendChunkAsync( 1000, new byte[ 2500 ], 0, 2500 ) );
		Assert.False( ( await OdooRpc.ExecuteAsync<bool>( "hp.upload", "upload_finish", [ id ] ) ).Unwrap() );
	}

	[OdooFact]
	public async Task Checkout_ThenUndoCheckout_SetsAndClearsTheOwner()
	{
		var (_, _, entryId) = await CommitNewFileAsync( "a.txt", "alpha\n" );

		await _service.CheckoutAsync( [ entryId ] );
		OdooRow checkedOut = await RequireEntryAsync( "a.txt" );
		Assert.True( true.Equals( checkedOut[ "is_checked_out" ] ), _reporter.Dump() );
		Assert.Equal( _me, CheckoutUserId( checkedOut ) );
		Assert.Equal( OdooDefaults.Instance.MyNode!.id, Id( checkedOut[ "checkout_node" ] ) );

		await _service.UnCheckoutAsync( [ entryId ] );
		OdooRow released = await RequireEntryAsync( "a.txt" );
		Assert.Equal( false, released[ "is_checked_out" ] );
		Assert.Equal( 0, CheckoutUserId( released ) );
		AssertNoErrors();
	}

	[OdooFact]
	public async Task Commit_ChangedFile_WhenCheckedOut_AddsAVersion_OtherwiseIsRefused()
	{
		var (a, entry, entryId) = await CommitNewFileAsync( "a.txt", "version one\n" );
		Assert.True( new FileInfo( a ).IsReadOnly );
		int firstVersion = LatestVersionId( entry );

		WriteFile( "a.txt", "version two, not checked out\n" );
		await CommitAsync( a );
		Assert.True( _reporter.Errors.Any( e => e.Contains( "not checked out" ) ), _reporter.Dump() );
		Assert.Equal( 1, await VersionCountAsync( "a.txt" ) );

		await _service.CheckoutAsync( [ entryId ] );
		File.WriteAllText( a, "version two\n" );
		_reporter.Logs.Clear();
		await CommitAsync( a );
		AssertNoErrors();

		entry = await RequireEntryAsync( "a.txt" );
		Assert.Equal( 2, entry.RefIds( "version_ids" ).Count );
		int latest = LatestVersionId( entry );
		Assert.NotEqual( firstVersion, latest );
		Assert.Equal( Sha1( a ), ( await VersionAsync( latest ) )[ "checksum" ] );

		Assert.Equal( "version one\n", File.ReadAllText( await DownloadHistoricalInOtherVaultAsync( firstVersion, "a.txt" ) ) );
	}

	[OdooFact]
	public async Task Commit_UnchangedFile_DoesNotAddAVersion()
	{
		var (a, _, entryId) = await CommitNewFileAsync( "a.txt", "same\n" );
		await _service.CheckoutAsync( [ entryId ] );
		await CommitAsync( a );
		Assert.Equal( 1, await VersionCountAsync( "a.txt" ) );
	}

	[OdooFact]
	public async Task LogicalDelete_ThenRestore()
	{
		var (_, entry, entryId) = await CommitNewFileAsync( "a.txt", "alpha\n" );
		int dirId = Id( entry[ "dir_id" ] );

		await _service.LogicalDeleteAsync( [ entryId ] );
		Assert.Null( await EntryAsync( "a.txt" ) );
		Assert.Equal( true, ( await RequireEntryAsync( "a.txt", includeDeleted: true ) )[ "deleted" ] );

		await _service.RestoreDeletedInDirectoryAsync( dirId );
		Assert.Equal( false, ( await RequireEntryAsync( "a.txt" ) )[ "deleted" ] );
		AssertNoErrors();
	}

	[OdooFact]
	public async Task PermanentDelete_RemovesEntryAndVersions()
	{
		var (a, entry, entryId) = await CommitNewFileAsync( "a.txt", "alpha\n" );
		IReadOnlyList<int> versionIds = entry.RefIds( "version_ids" );

		Assert.True( await _service.PermanentDeleteAsync( [ entryId ] ), _reporter.Dump() );
		Assert.Null( await EntryAsync( "a.txt", includeDeleted: true ) );
		Assert.Empty( ( await OdooRpc.SearchAsync( "hp.version", OdooDomain.IdIn( versionIds ) ) ).Unwrap() );
		Assert.True( File.Exists( a ) );
	}

	private string CopySolidWorksSamples( bool withBasePart )
	{
		string dir = LocalPath( Vault, "Sw" );
		Directory.CreateDirectory( dir );
		foreach( string name in new[] { "new.SLDASM", "old.SLDASM", "new.SLDPRT" } )
			File.Copy( SwSamples.Old( name ), Path.Combine( dir, name ) );
		if( withBasePart )
			File.Copy( SwSamples.Old( "old.SLDPRT" ), Path.Combine( dir, "tmp engine 2.SLDPRT" ) );
		return dir;
	}

	private static EntryRow LocalRow( string path )
		=> new() { Id = 0, FullName = path, Type = Path.GetExtension( path ).TrimStart( '.' ).ToLowerInvariant(), ReprType = EntryReprType.Local };

	[OdooFact]
	public async Task Commit_SolidWorksAssembly_PullsInItsReferences_AndLinksTheExactFiles()
	{
		var (_, decoyEntry, _) = await CommitNewFileAsync( "Decoy/new.SLDPRT", "not the part the assembly uses\n" );
		AssertNoErrors();
		int decoyVersion = LatestVersionId( decoyEntry );

		string dir = CopySolidWorksSamples( withBasePart: true );
		HashSet<HackFile> files = await _service.CollectCommitFilesAsync( [ LocalRow( Path.Combine( dir, "new.SLDASM" ) ) ] );
		Assert.True( files.Count == 4, $"collected [{string.Join( ", ", files.Select( f => f.Name ) )}]\n{_reporter.Dump()}" );
		Assert.Equal( SwAssemblyFiles, files.Select( f => f.Name ).Order() );

		await _service.CommitAsync( files );
		AssertNoErrors();

		async Task<OdooRow> Latest( string name, params string[] fields )
			=> await VersionAsync(
				LatestVersionId( await RequireEntryAsync( $"Sw/{name}" ) ), [ "child_ids", "parent_ids", .. fields ] );
		OdooRow asm = await Latest( "new.SLDASM", "preview_image" );
		OdooRow oldAsm = await Latest( "old.SLDASM" );
		OdooRow part = await Latest( "new.SLDPRT", "version_property_ids" );
		OdooRow basePart = await Latest( "tmp engine 2.SLDPRT", "version_property_ids" );

		Assert.Equal( new HashSet<int> { RowId( part ), RowId( oldAsm ) }, IdSet( asm[ "child_ids" ] ) );
		Assert.Equal( new HashSet<int> { RowId( part ) }, IdSet( oldAsm[ "child_ids" ] ) );
		Assert.Equal( new HashSet<int> { RowId( basePart ) }, IdSet( part[ "child_ids" ] ) );
		Assert.DoesNotContain( decoyVersion, IdSet( asm[ "child_ids" ] ) );
		Assert.Empty( IdSet( ( await VersionAsync( decoyVersion, "parent_ids" ) )[ "parent_ids" ] ) );

		Assert.False( asm[ "preview_image" ] is null or false, "assembly preview missing" );
		var props = ( await OdooRpc.ReadAsync( "hp.version.property",
			basePart.RefIds( "version_property_ids" ), [ "prop_name", "sw_config_name", "text_value" ] ) ).Unwrap();
		Assert.Contains( props, p => p.Text( "prop_name" ) == "PartNum" && p.Text( "text_value" ) == "X000545" );
	}

	[OdooFact]
	public async Task Commit_SolidWorksAssembly_WithAMissingReference_IsRefused()
	{
		string dir = CopySolidWorksSamples( withBasePart: false );
		Assert.Empty( await _service.CollectCommitFilesAsync( [ LocalRow( Path.Combine( dir, "new.SLDASM" ) ) ] ) );
		Assert.Contains( _reporter.Errors, e => e.Contains( "MissingFile" ) && e.Contains( "tmp engine 2.SLDPRT" ) );
		Assert.Contains( _reporter.Errors, e => e.Contains( "Commit Terminated" ) );
	}

	[OdooFact]
	public async Task CommitFolder_CommitsItsFilesAndReferences_ButNotLockFiles()
	{
		string dir = CopySolidWorksSamples( withBasePart: true );
		File.WriteAllText( Path.Combine( dir, "notes.txt" ), "notes\n" );
		File.WriteAllText( Path.Combine( dir, "~$new.SLDASM" ), "SolidWorks lock file" );

		string[] expected = [ "new.SLDASM", "new.SLDPRT", "notes.txt", "old.SLDASM", "tmp engine 2.SLDPRT" ];
		List<HackFile>? files = await _service.CollectFolderCommitFilesAsync( dir );
		Assert.NotNull( files );
		Assert.Equal( expected, files.Select( f => f.Name ).Where( n => !n!.StartsWith( "~$" ) ).Distinct().Order() );

		await _service.CommitAsync( files );
		AssertNoErrors();
		foreach( string name in expected )
			await RequireEntryAsync( $"Sw/{name}" );
		Assert.Null( await EntryAsync( "Sw/~$new.SLDASM", includeDeleted: true ) );
	}

	[OdooFact]
	public async Task GetLatest_AndCheckout_OfAnAssembly_IncludeItsReferences()
	{
		string dir = CopySolidWorksSamples( withBasePart: true );
		await _service.CommitAsync( await _service.CollectCommitFilesAsync( [ LocalRow( Path.Combine( dir, "new.SLDASM" ) ) ] ) );
		AssertNoErrors();
		int asmEntry = await RequireEntryIdAsync( "Sw/new.SLDASM" );

		await GetLatestInOtherVaultAsync( asmEntry );
		Assert.All( SwAssemblyFiles, name => Assert.Equal(
			File.ReadAllBytes( Path.Combine( dir, name ) ), File.ReadAllBytes( LocalPath( OtherVault, "Sw", name ) ) ) );

		await _service.CheckoutAsync( [ asmEntry ], includeDependencies: true );
		AssertNoErrors();
		foreach( string name in SwAssemblyFiles )
			Assert.Equal( _me, CheckoutUserId( await RequireEntryAsync( $"Sw/{name}" ) ) );

		await _service.UnCheckoutAsync( [ asmEntry ], includeDependencies: true );
		foreach( string name in SwAssemblyFiles )
			Assert.Equal( false, ( await RequireEntryAsync( $"Sw/{name}" ) )[ "is_checked_out" ] );
	}

	[OdooFact]
	public async Task Checkout_LocalCopyIsWritableOnlyWhileCheckedOut()
	{
		var (a, _, entryId) = await CommitNewFileAsync( "a.txt", "alpha\n" );
		await _service.CheckoutAsync( [ entryId ] );
		Assert.False( new FileInfo( a ).IsReadOnly );
		await _service.UnCheckoutAsync( [ entryId ] );
		Assert.True( new FileInfo( a ).IsReadOnly );
		await _service.CheckoutAsync( [ entryId ] );
		Assert.False( new FileInfo( a ).IsReadOnly );
	}

	[OdooFact]
	public async Task FileCheckedOutBySomeoneElse_CannotBeTakenReleasedOrCommitted()
	{
		var (a, entry, entryId) = await CommitNewFileAsync( "a.txt", "alpha\n" );
		var (_, other) = await CreateUserAsync( $"other-{Guid.NewGuid():N}"[ ..16 ] );
		var held = await OdooRpc.WriteAsync( "hp.entry", [ entryId ], new Dictionary<string, object?>
		{
			[ "checkout_user" ] = other, [ "checkout_node" ] = OdooDefaults.Instance.MyNode!.id, [ "is_checked_out" ] = true,
		} );
		Assert.True( held.Value, held.Error );

		await _service.CheckoutAsync( [ entryId ] );
		Assert.Equal( other, CheckoutUserId( await RequireEntryAsync( "a.txt" ) ) );

		await _service.UnCheckoutAsync( [ entryId ] );
		Assert.Equal( other, CheckoutUserId( await RequireEntryAsync( "a.txt" ) ) );

		WriteFile( "a.txt", "my change\n" );
		await CommitAsync( a );
		Assert.Contains( _reporter.Errors, e => e.Contains( "not checked out to current user" ) );
		Assert.Equal( 1, await VersionCountAsync( "a.txt" ) );

		var refused = await OdooRpc.ExecuteAsync<bool>(
			"hp.version", "checkout_entry", [ LatestVersionId( entry ), OdooDefaults.Instance.MyNode!.id! ] );
		Assert.False( refused.Ok );
		Assert.Contains( "already checked out", refused.Error );
	}
}
