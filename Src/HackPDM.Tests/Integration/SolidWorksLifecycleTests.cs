using HackPDM.Tests.Core;

using Xunit.Abstractions;

namespace HackPDM.Tests.Integration;

/// <summary>
/// Full SolidWorks assembly life cycle against a live Odoo server through
/// <see cref="PdmWorkflowService"/> and <see cref="EntryListService"/>.
/// Needs the gitignored KitBot samples (skipped when absent).
/// </summary>
[Collection( OdooCollection.Name )]
public sealed class SolidWorksLifecycleTests( ITestOutputHelper output ) : LiveVaultTests( "sw-life", "SW" ), IAsyncLifetime
{
	private const string Assembly = SwSamples.ScrewAndNutsAssembly;
	private static readonly string[] Parts = SwSamples.ScrewAndNutsParts;
	private static string[] AllFiles => [ Assembly, .. Parts ];

	private int _me;

	private string Vault => _temp.Combine( "pwa" );
	private string Folder => LocalPath( Vault );
	private string OriginalsOutside => _temp.Combine( "originals" );
	private string DownloadsOutside => _temp.Combine( "downloads" );

	public async Task InitializeAsync()
	{
		if( !OdooTestServer.IsConfigured || !SwSamples.HasKitBot )
			return;
		foreach( string dir in new[] { Folder, OriginalsOutside, DownloadsOutside } )
			Directory.CreateDirectory( dir );
		UseTestServer( Vault );
		_me = await LoginAndInitializeAsync();
	}

	public async Task DisposeAsync()
	{
		output.WriteLine( _steps.ToString() );
		if( OdooTestServer.IsConfigured && SwSamples.HasKitBot )
		{
			List<int> leftovers = [];
			foreach( string name in AllFiles )
				if( await EntryIdAsync( name, includeDeleted: true ) is int id )
					leftovers.Add( id );
			if( leftovers.Count > 0 )
				await _service.PermanentDeleteAsync( leftovers );
		}
		RestoreAndDispose();
	}

	private Task ExpectAsync( IEnumerable<string> names, FileStatus expected )
		=> AssertEntryStatusesAsync( subFolder: null, names, expected );
	private Task ExpectAsync( string name, FileStatus expected ) => ExpectAsync( [ name ], expected );

	private async Task<int> CommitAssemblyAsync()
	{
		int? dirId = await DirectoryIdAsync( _folder );
		var rows = ( await _list.LoadAsync(
			dirId, $@"root\{_folder}", includeDeleted: true, filterUnknownTypes: false, CancellationToken.None ) ).Rows;
		HashSet<HackFile> files = await _service.CollectCommitFilesAsync( [ rows.Single( r => r.Name == Assembly ) ] );
		Note( $"commit picked up {files.Count} file(s): {string.Join( ", ", files.Select( f => Short( f.Name ?? "" ) ) )}" );

		var existingCommits = ( await OdooRpc.SearchAsync( "hp.pdm.commit", OdooDomain.Where( "id", ">", 0 ) ) ).Unwrap();
		int before = existingCommits.Count == 0 ? 0 : existingCommits.Max();
		await _service.CommitAsync( files );
		AssertNoErrors();

		var commits = ( await OdooRpc.SearchAsync( "hp.pdm.commit", OdooDomain.Where( "id", ">", before ) ) ).Unwrap();
		Assert.Single( commits );
		OdooRow commit = ( await OdooRpc.ReadAsync(
			"hp.pdm.commit", commits, [ "committed", "errored", "message_exception", "staged_ids" ] ) ).Unwrap()[ 0 ];
		Assert.True( commit[ "committed" ] is true, $"commit not done: {commit[ "message_exception" ]}" );
		Assert.True( commit[ "errored" ] is false );
		var staged = ( await OdooRpc.ReadAsync(
			"hp.record.staged", commit.RefIds( "staged_ids" ), [ "target_model", "target_id" ] ) ).Unwrap();
		Note( $"hp.pdm.commit {commits[ 0 ]}: committed, {staged.Count} hp.record.staged record(s): "
			+ string.Join( ", ", staged.GroupBy( s => s[ "target_model" ] ).Select( g => $"{g.Count()} {g.Key}" ) ) );
		return commits[ 0 ];
	}

	private static async Task<(string Entry, string Version)> CheckoutFieldsAsync( int entryId, int versionId )
	{
		static string Value( object? v ) => v switch
		{
			null or false => "-",
			IEnumerable<object?> m2o when OdooValues.Many2OneId( m2o ) is int id => id.ToString(),
			_ => v.ToString() ?? "-",
		};
		static string Show( OdooRow row, string[] fields ) => string.Join( ", ", fields.Select( f => $"{f}={Value( row[ f ] )}" ) );

		string[] entryFields = [ "checkout_user", "checkout_node", "checkout_date", "is_checked_out" ];
		string[] versionFields = [ "checkout_user", "checkout_node", "checkout_date", "is_checked_out", "is_checkout_version", "node_id" ];
		OdooRow entry = ( await OdooRpc.ReadAsync( "hp.entry", [ entryId ], entryFields ) ).Unwrap()[ 0 ];
		OdooRow version = ( await OdooRpc.ReadAsync( "hp.version", [ versionId ], versionFields ) ).Unwrap()[ 0 ];
		return ( Show( entry, entryFields ), Show( version, versionFields ) );
	}

	[KitBotOdooFact]
	public async Task Assembly_WithParts_GoesThroughTheWholeLifeCycle()
	{
		Assert.True( SwSamples.HasKitBot );
		string asm = Path.Combine( Folder, Assembly );

		Step( "1. local-only assembly and parts in the working folder" );
		CopyKitBot( Folder, AllFiles );
		var references = new SwFileReader().GetDependencies( asm ) ?? [];
		Note( $"the assembly references {references.Count} part(s): {string.Join( ", ", references.Select( r => Short( r[ 0 ] ) ) )}" );
		Assert.Equal( Parts.Order(), references.Select( r => r[ 0 ] ).Order() );
		foreach( string name in AllFiles )
			Assert.Null( await EntryIdAsync( name, includeDeleted: true ) );
		await ExpectAsync( AllFiles, FileStatus.Lo );

		Step( "2. commit the local-only assembly" );
		await CommitAssemblyAsync();
		Assert.Contains( _reporter.Lines, l => l.Contains( "Queued commit for " + Assembly ) );
		OdooRow entry = await RequireEntryAsync( Assembly );
		int asmId = RowId( entry );
		int v1 = LatestVersionId( entry );
		OdooRow v1Row = await VersionAsync( v1, "child_ids", "parent_ids" );
		Assert.Equal( Sha1( asm ), v1Row[ "checksum" ] );
		Assert.Equal( Parts.Length, v1Row.RefIds( "child_ids" ).Count );
		await ExpectAsync( AllFiles, FileStatus.Ok );

		Step( "3. move the local files outside the working folder" );
		MoveAll( Folder, OriginalsOutside, AllFiles );
		await ExpectAsync( AllFiles, FileStatus.Ro );

		Step( "4. get latest of the assembly (downloads its parts too)" );
		_reporter.Logs.Clear();
		await _service.GetLatestAsync( [ asmId ] );
		AssertNoErrors();
		foreach( string name in AllFiles )
		{
			string downloaded = Path.Combine( Folder, name );
			Assert.True( File.Exists( downloaded ), $"{name} was not downloaded to {Folder}\n{_reporter.Dump()}" );
			Assert.Equal( Sha1( Path.Combine( OriginalsOutside, name ) ), Sha1( downloaded ) );
		}
		await ExpectAsync( AllFiles, FileStatus.Ok );

		Step( "5. change the downloaded assembly" );
		Assert.True( new FileInfo( asm ).IsReadOnly, "a downloaded file that is not checked out should be read-only" );
		new FileInfo( asm ).IsReadOnly = false;
		AppendPadding( asm );
		Assert.Equal( Parts.Length, new SwFileReader().GetDependencies( asm )?.Count );
		await ExpectAsync( Assembly, FileStatus.Lm );
		await ExpectAsync( Parts, FileStatus.Ok );

		Step( "6. downloaded files out, originals into the working folder" );
		MoveAll( Folder, DownloadsOutside, AllFiles );
		MoveAll( OriginalsOutside, Folder, AllFiles );
		await ExpectAsync( AllFiles, FileStatus.Ok );

		Step( "7. originals out again; downloaded parts back, changed assembly outside" );
		MoveAll( Folder, OriginalsOutside, AllFiles );
		MoveAll( DownloadsOutside, Folder, Parts );
		await ExpectAsync( Assembly, FileStatus.Ro );
		await ExpectAsync( Parts, FileStatus.Ok );

		Step( "8. check out the remote-only assembly" );
		_reporter.Logs.Clear();
		await _service.CheckoutLatestAsync( [ asmId ], includeDependencies: true );
		AssertNoErrors();
		Assert.True( File.Exists( asm ), "checkout did not get the latest first" );
		Assert.Equal( v1Row[ "checksum" ], Sha1( asm ) );
		await ExpectAsync( AllFiles, FileStatus.Cm );

		var (beforeEntry, beforeVer) = await CheckoutFieldsAsync( asmId, v1 );
		int nodeId = OdooDefaults.Instance.MyNode!.id!.Value;
		Assert.All( new[] { $"checkout_user={_me}", $"checkout_node={nodeId}", "is_checked_out=True" },
			s => Assert.Contains( s, beforeEntry ) );
		Assert.DoesNotContain( "checkout_date=-", beforeEntry );
		Assert.All( new[] { $"checkout_user={_me}", "is_checkout_version=True", $"node_id={nodeId}" },
			s => Assert.Contains( s, beforeVer ) );

		Step( "9. replace the assembly with the changed one and commit it" );
		File.Delete( asm );
		File.Copy( Path.Combine( DownloadsOutside, Assembly ), asm );
		string changed = Sha1( asm );
		_reporter.Logs.Clear();
		await CommitAssemblyAsync();
		entry = await RequireEntryAsync( Assembly );
		int v2 = LatestVersionId( entry );
		Assert.NotEqual( v1, v2 );
		OdooRow v2Row = await VersionAsync( v2, "child_ids" );
		Assert.Equal( changed, v2Row[ "checksum" ] );
		Assert.Equal( 2, entry.RefIds( "version_ids" ).Count );
		Assert.Equal( Parts.Length, v2Row.RefIds( "child_ids" ).Count );

		var (afterEntry, afterV1) = await CheckoutFieldsAsync( asmId, v1 );
		Assert.All( new[] { "checkout_user=-", "checkout_date=-", "is_checked_out=-" }, s => Assert.Contains( s, afterEntry ) );
		Assert.Contains( "checkout_user=-", afterV1 );
		await ExpectAsync( Assembly, FileStatus.Ok );
		Assert.Contains( _reporter.Lines, l => l.Contains( "unchanged file(s): checked in without a new version" ) );
		await ExpectAsync( Parts, FileStatus.Ok );

		// 10. Nv, for real
		Step( "10. older version in working folder while server has v2" );
		File.Move( asm, Path.Combine( DownloadsOutside, "changed-" + Assembly ) );
		File.Copy( Path.Combine( OriginalsOutside, Assembly ), asm );
		File.SetLastWriteTimeUtc( asm, DateTime.UtcNow.AddDays( -1 ) );
		await ExpectAsync( Assembly, FileStatus.Nv );
		File.Delete( asm );
		File.Move( Path.Combine( DownloadsOutside, "changed-" + Assembly ), asm );
		await ExpectAsync( Assembly, FileStatus.Ok );

		Step( "11. logically delete the assembly" );
		_reporter.Logs.Clear();
		await _service.LogicalDeleteAsync( [ asmId ] );
		AssertNoErrors();
		entry = await RequireEntryAsync( Assembly, includeDeleted: true );
		Assert.True( entry[ "deleted" ] is true );
		await ExpectAsync( Assembly, FileStatus.Dt );
		await ExpectAsync( Parts, FileStatus.Ok );

		Step( "12. permanently delete the assembly" );
		_reporter.Logs.Clear();
		Assert.True( await _service.PermanentDeleteAsync( [ asmId ] ), _reporter.Dump() );
		Assert.Null( await EntryAsync( Assembly, includeDeleted: true ) );
		Assert.Empty( ( await OdooRpc.SearchAsync( "hp.version", OdooDomain.Where( "id", "in", new[] { v1, v2 } ) ) ).Unwrap() );
		Assert.True( File.Exists( asm ), "the local file must stay" );
		await ExpectAsync( Assembly, FileStatus.Lo );
	}
}