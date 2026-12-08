using System.Text;

using HackPDM.Tests.Core;

using Xunit.Abstractions;

namespace HackPDM.Tests.Integration;

/// <summary>
/// Full SolidWorks assembly life cycle against a live Odoo server through
/// <see cref="PdmWorkflowService"/> and <see cref="EntryListService"/>.
/// Needs the gitignored KitBot samples (skipped when absent).
/// </summary>
[Collection( OdooCollection.Name )]
public sealed class SolidWorksLifecycleTests( ITestOutputHelper output ) : LiveVaultTests, IAsyncLifetime
{
	private const string Assembly = SwSamples.ScrewAndNutsAssembly;
	private static readonly string[] Parts = SwSamples.ScrewAndNutsParts;
	private static string[] AllFiles => [ Assembly, .. Parts ];

	private readonly TempDir _temp = new( "sw-life" );
	private readonly string _folder = NewFolder( "SW" );
	private readonly QueryEntryList _list = new();
	private readonly StringBuilder _steps = new();
	private int _me;

	private string Vault => _temp.Combine( "pwa" );
	private string Folder => VaultPath( Vault, _folder );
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
				if( await EntryIdAsync( _folder, name, includeDeleted: true ) is int id )
					leftovers.Add( id );
			if( leftovers.Count > 0 )
				await _service.PermanentDeleteAsync( leftovers );
		}
		RestoreDefaults();
		_temp.Dispose();
	}

	private void Step( string text ) => _steps.AppendLine( $"\n== {text}" );
	private void Note( string text ) => _steps.AppendLine( $"   {text}" );
	private Task ExpectAsync( IEnumerable<string> names, FileStatus expected )
		=> AssertEntryStatusesAsync( _list, _folder, subFolder: null, names, expected, _steps );
	private Task ExpectAsync( string name, FileStatus expected ) => ExpectAsync( [ name ], expected );

	private async Task<int> CommitAssemblyAsync()
	{
		int? dirId = await DirectoryIdAsync( _folder );
		var loaded = await _list.LoadAsync(
			dirId, $@"root\{_folder}", includeDeleted: true, filterUnknownTypes: false, CancellationToken.None );
		var rows = loaded.Rows;
		EntryRow row = rows.Single( r => r.Name == Assembly );
		HashSet<HackFile> files = await _service.CollectCommitFilesAsync( [ row ] );
		Note( $"commit picked up {files.Count} file(s): {string.Join( ", ", files.Select( f => Short( f.Name ?? "" ) ) )}" );

		var existingCommits = ( await OdooRpc.SearchAsync( "hp.pdm.commit", OdooDomain.Where( "id", ">", 0 ) ) ).Unwrap();
		int before = existingCommits.Count == 0 ? 0 : existingCommits.Max();
		await _service.CommitAsync( files );
		AssertNoErrors();

		var commits = ( await OdooRpc.SearchAsync( "hp.pdm.commit", OdooDomain.Where( "id", ">", before ) ) ).Unwrap();
		Assert.Single( commits );
		OdooRow commit = ( await OdooRpc.ReadAsync( "hp.pdm.commit", commits, [ "committed", "errored", "message_exception", "staged_ids" ] ) ).Unwrap()[ 0 ];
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

	private static void ChangeAssembly( string path )
	{
		using FileStream stream = new( path, FileMode.Append );
		stream.Write( new byte[ 512 ] );
	}

	[OdooFact]
	public async Task Assembly_WithParts_GoesThroughTheWholeLifeCycle()
	{
		if( !SwSamples.HasKitBot )
			return;
		string asm = Path.Combine( Folder, Assembly );

		// 1. local only
		Step( "1. local-only assembly and parts in the working folder" );
		foreach( string name in AllFiles )
			File.Copy( SwSamples.KitBot( name ), Path.Combine( Folder, name ) );
		var references = new SwFileReader().GetDependencies( asm ) ?? [];
		Note( $"the assembly references {references.Count} part(s): {string.Join( ", ", references.Select( r => Short( r[ 0 ] ) ) )}" );
		Assert.Equal( Parts.Order(), references.Select( r => r[ 0 ] ).Order() );
		foreach( string name in AllFiles )
			Assert.Null( await EntryIdAsync( _folder, name, includeDeleted: true ) );
		await ExpectAsync( AllFiles, FileStatus.Lo );

		// 2. commit
		Step( "2. commit the local-only assembly" );
		await CommitAssemblyAsync();
		Assert.Contains( _reporter.Lines, l => l.Contains( "Queued commit for " + Assembly ) );
		OdooRow entry = await RequireEntryAsync( _folder, Assembly );
		int asmId = Convert.ToInt32( entry[ "id" ] );
		int v1 = Id( entry[ "latest_version_id" ] );
		OdooRow v1Row = await VersionAsync( v1, "child_ids", "parent_ids" );
		Assert.Equal( Sha1( asm ), v1Row[ "checksum" ] );
		Assert.Equal( Parts.Length, v1Row.RefIds( "child_ids" ).Count );
		await ExpectAsync( AllFiles, FileStatus.Ok );

		// 3. local copies gone
		Step( "3. move the local files outside the working folder" );
		MoveAll( Folder, OriginalsOutside, AllFiles );
		await ExpectAsync( AllFiles, FileStatus.Ro );

		// 4. get latest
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

		// 5. local change
		Step( "5. change the downloaded assembly" );
		Assert.True( new FileInfo( asm ).IsReadOnly, "a downloaded file that is not checked out should be read-only" );
		new FileInfo( asm ).IsReadOnly = false;
		ChangeAssembly( asm );
		Assert.Equal( Parts.Length, new SwFileReader().GetDependencies( asm )?.Count );
		await ExpectAsync( Assembly, FileStatus.Lm );
		await ExpectAsync( Parts, FileStatus.Ok );

		// 6. originals back in place
		Step( "6. downloaded files out, originals into the working folder" );
		MoveAll( Folder, DownloadsOutside, AllFiles );
		MoveAll( OriginalsOutside, Folder, AllFiles );
		await ExpectAsync( AllFiles, FileStatus.Ok );

		// 7. back, minus the changed assembly
		Step( "7. originals out again; downloaded parts back, changed assembly outside" );
		MoveAll( Folder, OriginalsOutside, AllFiles );
		MoveAll( DownloadsOutside, Folder, Parts );
		await ExpectAsync( Assembly, FileStatus.Ro );
		await ExpectAsync( Parts, FileStatus.Ok );

		// 8. checkout
		Step( "8. check out the remote-only assembly" );
		_reporter.Logs.Clear();
		await _service.CheckoutLatestAsync( [ asmId ], includeDependencies: true );
		AssertNoErrors();
		Assert.True( File.Exists( asm ), "checkout did not get the latest first" );
		Assert.Equal( v1Row[ "checksum" ], Sha1( asm ) );
		await ExpectAsync( AllFiles, FileStatus.Cm );

		var (beforeEntry, beforeVer) = await CheckoutFieldsAsync( asmId, v1 );
		int nodeId = OdooDefaults.Instance.MyNode!.id!.Value;
		Assert.Contains( $"checkout_user={_me}", beforeEntry );
		Assert.Contains( $"checkout_node={nodeId}", beforeEntry );
		Assert.Contains( "is_checked_out=True", beforeEntry );
		Assert.DoesNotContain( "checkout_date=-", beforeEntry );
		Assert.Contains( $"checkout_user={_me}", beforeVer );
		Assert.Contains( "is_checkout_version=True", beforeVer );
		Assert.Contains( $"node_id={nodeId}", beforeVer );

		// 9. commit the change
		Step( "9. replace the assembly with the changed one and commit it" );
		File.Delete( asm );
		File.Copy( Path.Combine( DownloadsOutside, Assembly ), asm );
		string changed = Sha1( asm );
		_reporter.Logs.Clear();
		await CommitAssemblyAsync();
		entry = await RequireEntryAsync( _folder, Assembly );
		int v2 = Id( entry[ "latest_version_id" ] );
		Assert.NotEqual( v1, v2 );
		OdooRow v2Row = await VersionAsync( v2, "child_ids" );
		Assert.Equal( changed, v2Row[ "checksum" ] );
		Assert.Equal( 2, entry.RefIds( "version_ids" ).Count );
		Assert.Equal( Parts.Length, v2Row.RefIds( "child_ids" ).Count );

		var (afterEntry, afterV1) = await CheckoutFieldsAsync( asmId, v1 );
		Assert.Contains( "checkout_user=-", afterEntry );
		Assert.Contains( "checkout_date=-", afterEntry );
		Assert.Contains( "is_checked_out=-", afterEntry );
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

		// 11. logical delete
		Step( "11. logically delete the assembly" );
		_reporter.Logs.Clear();
		await _service.LogicalDeleteAsync( [ asmId ] );
		AssertNoErrors();
		entry = await RequireEntryAsync( _folder, Assembly, includeDeleted: true );
		Assert.True( entry[ "deleted" ] is true );
		await ExpectAsync( Assembly, FileStatus.Dt );
		await ExpectAsync( Parts, FileStatus.Ok );

		// 12. permanent delete
		Step( "12. permanently delete the assembly" );
		_reporter.Logs.Clear();
		Assert.True( await _service.PermanentDeleteAsync( [ asmId ] ), _reporter.Dump() );
		Assert.Null( await EntryAsync( _folder, Assembly, includeDeleted: true ) );
		Assert.Empty( ( await OdooRpc.SearchAsync( "hp.version", OdooDomain.Where( "id", "in", new[] { v1, v2 } ) ) ).Unwrap() );
		Assert.True( File.Exists( asm ), "the local file must stay" );
		await ExpectAsync( Assembly, FileStatus.Lo );
	}
}
