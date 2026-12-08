using Xunit.Abstractions;

namespace HackPDM.Tests.Integration;

/// <summary>
/// Tries to break the vault through the client's own code as two regular (non-admin) users,
/// Alice and Bob, each with their own working folder.
/// </summary>
[Collection( OdooCollection.Name )]
public sealed class AttackTests( ITestOutputHelper output ) : LiveVaultTests, IAsyncLifetime
{
	private const string Password = "hackpdm-attack-pw";

	private readonly TempDir _temp = new( "atk" );
	private readonly string _folder = NewFolder( "AT" );
	private string _alice = "", _bob = "";
	private int _aliceId;

	private string AliceVault => _temp.Combine( "alice" );
	private string BobVault => _temp.Combine( "bob" );

	public async Task InitializeAsync()
	{
		if( !OdooTestServer.IsConfigured )
			return;
		UseTestServer( null );
		await LoginAndInitializeAsync();

		string tag = Guid.NewGuid().ToString( "N" )[ ..8 ];
		(_alice, _aliceId) = await CreateUserAsync( $"atk-alice-{tag}", Password );
		(_bob, _) = await CreateUserAsync( $"atk-bob-{tag}", Password );
		await AsAliceAsync();
	}

	public async Task DisposeAsync()
	{
		output.WriteLine( _reporter.Dump() );
		if( OdooTestServer.IsConfigured )
		{
			await AsAdminAsync();
			await DeleteFolderEntriesAsync( _folder );
		}
		RestoreDefaults();
		_temp.Dispose();
	}

	private static async Task LoginAsync( string login, string password, string vault )
	{
		OdooDefaults.Instance.OdooUser = login;
		OdooDefaults.Instance.OdooPass = password;
		OdooDefaults.Instance.OdooId = await OdooTestServer.LoginAsync();
		UseVault( vault );
	}

	private Task AsAliceAsync() => LoginAsync( _alice, Password, AliceVault );
	private Task AsBobAsync() => LoginAsync( _bob, Password, BobVault );
	private Task AsAdminAsync() => LoginAsync( OdooTestServer.User, OdooTestServer.Password, AliceVault );

	private string PathIn( string vault, string name ) => VaultPath( vault, _folder, name );
	private string Write( string vault, string name, string contents ) => WriteVaultFile( vault, _folder, name, contents );
	private Task<OdooRow?> EntryAsync( string name ) => EntryAsync( _folder, name );
	private Task<OdooRow> RequireEntryAsync( string name ) => RequireEntryAsync( _folder, name );
	private async Task<int> EntryIdAsync( string name ) => Convert.ToInt32( ( await RequireEntryAsync( name ) )[ "id" ] );
	private async Task<int> HolderAsync( string name ) => Id( ( await RequireEntryAsync( name ) )[ "checkout_user" ] );
	private async Task<int> VersionCountAsync( string name ) => ( await RequireEntryAsync( name ) ).RefIds( "version_ids" ).Count;

	private async Task<int> SharedFileAsync( string name, string contents )
	{
		await AsAliceAsync();
		await _service.CommitAsync( [ Hack( Write( AliceVault, name, contents ) ) ] );
		int id = await EntryIdAsync( name );
		await AsBobAsync();
		await _service.GetLatestAsync( [ id ] );
		Assert.Equal( contents, File.ReadAllText( PathIn( BobVault, name ) ) );
		return id;
	}

	private static async Task<(bool Committed, string? Error)> CommitAroundTheClientAsync( string path, bool existing )
	{
		HpPDMCommit commit = new() { node_by = OdooDefaults.Instance.MyNode?.id };
		await commit.CreateCommitAsync();
		Assert.True( await OpCommit.CommitRecordInternalAsync(
			Hack( path ), commit, inOdoo: existing, log: null, onRecordStaged: null, onBytesUploaded: null,
			directoryCache: null, remoteEntryCache: null, clearOnFailure: true, token: default ) );
		return await commit.ServerCommit();
	}

	[OdooFact]
	public async Task Bob_CannotTake_Release_Delete_OrCommit_AFileAliceHasCheckedOut()
	{
		int id = await SharedFileAsync( "held.txt", "alice v1\n" );
		await AsAliceAsync();
		await _service.CheckoutAsync( [ id ] );
		Assert.Equal( _aliceId, await HolderAsync( "held.txt" ) );

		await AsBobAsync();
		_reporter.Clear();
		await _service.CheckoutAsync( [ id ] );
		Assert.Contains( _reporter.Errors, e => e.Contains( "Cannot check out held.txt: it is checked out to" ) );
		await _service.UnCheckoutAsync( [ id ] );
		Assert.Contains( _reporter.Errors, e => e.Contains( "Cannot undo the check out of held.txt" ) );
		await _service.LogicalDeleteAsync( [ id ] );
		Assert.Contains( _reporter.Errors, e => e.Contains( "Could not mark held.txt deleted" ) );
		Assert.Equal( _aliceId, await HolderAsync( "held.txt" ) );
		Assert.Equal( false, ( await RequireEntryAsync( "held.txt" ) )[ "deleted" ] );

		string bobs = Write( BobVault, "held.txt", "bob's change\n" );
		await _service.CommitAsync( [ Hack( bobs ) ] );
		Assert.Contains( _reporter.Errors, e => e.Contains( "not checked out to current user" ) );

		var (committed, error) = await CommitAroundTheClientAsync( bobs, existing: true );
		Assert.False( committed );
		Assert.Contains( "checked out to another user", error );
		Assert.Equal( 1, await VersionCountAsync( "held.txt" ) );
		Assert.Equal( _aliceId, await HolderAsync( "held.txt" ) );
	}

	[OdooFact]
	public async Task Bob_CannotCommit_AFileNobodyHasCheckedOut_EvenAroundTheClient()
	{
		await SharedFileAsync( "free.txt", "v1\n" );
		await AsBobAsync();
		string bobs = Write( BobVault, "free.txt", "bob's unreviewed change\n" );

		_reporter.Clear();
		await _service.CommitAsync( [ Hack( bobs ) ] );
		Assert.Contains( _reporter.Errors, e => e.Contains( "not checked out to current user" ) );

		var (committed, error) = await CommitAroundTheClientAsync( bobs, existing: true );
		Assert.False( committed, "the server accepted a new version of a file nobody checked out" );
		Assert.Contains( "not checked out", error );
		Assert.Equal( 1, await VersionCountAsync( "free.txt" ) );
	}

	[OdooFact]
	public async Task NewFile_WithAnExistingName_CannotReplaceTheVaultFile()
	{
		await SharedFileAsync( "dup.txt", "alice's\n" );
		await AsBobAsync();
		string bobs = Write( BobVault, "dup.txt", "bob's own file of the same name\n" );
		var (committed, error) = await CommitAroundTheClientAsync( bobs, existing: false );
		Assert.False( committed );
		Assert.Contains( "already exists", error );
		Assert.Equal( 1, await VersionCountAsync( "dup.txt" ) );
	}

	[OdooFact]
	public async Task GetLatest_KeepsUncommittedChanges_ToACheckedOutFile()
	{
		int id = await SharedFileAsync( "work.txt", "v1\n" );
		await AsAliceAsync();
		await _service.CheckoutAsync( [ id ] );
		string mine = Write( AliceVault, "work.txt", "two hours of work\n" );

		await _service.GetLatestAsync( [ id ] );
		Assert.Equal( "two hours of work\n", File.ReadAllText( mine ) );
	}

	[OdooFact]
	public async Task GetLatest_KeepsLocalChanges_ToAFileThatIsNotCheckedOut()
	{
		int id = await SharedFileAsync( "draft.txt", "v1\n" );
		await AsBobAsync();
		string bobs = Write( BobVault, "draft.txt", "bob edited without checking out\n" );

		await _service.GetLatestAsync( [ id ] );
		Assert.Equal( "bob edited without checking out\n", File.ReadAllText( bobs ) );
		Assert.Contains( _reporter.Lines, l => l.Contains( "draft.txt" ) && l.Contains( "local changes" ) );
	}

	[OdooFact]
	public async Task GetLatest_UpdatesAnOlderUnchangedCopy()
	{
		int id = await SharedFileAsync( "older.txt", "v1\n" );
		await AsAliceAsync();
		await _service.CheckoutAsync( [ id ] );
		await _service.CommitAsync( [ Hack( Write( AliceVault, "older.txt", "v2\n" ) ) ] );
		Assert.Equal( 2, await VersionCountAsync( "older.txt" ) );

		await AsBobAsync();
		Assert.True( new FileInfo( PathIn( BobVault, "older.txt" ) ).IsReadOnly );
		_reporter.Clear();
		await _service.GetLatestAsync( [ id ] );

		AssertNoErrors();
		Assert.Equal( "v2\n", File.ReadAllText( PathIn( BobVault, "older.txt" ) ) );
		Assert.True( new FileInfo( PathIn( BobVault, "older.txt" ) ).IsReadOnly );
	}

	[OdooFact]
	public async Task Checkout_ThenGetLatest_OfAStaleCopy_UpdatesIt()
	{
		int id = await SharedFileAsync( "stale.txt", "v1\n" );
		await AsAliceAsync();
		await _service.CheckoutAsync( [ id ] );
		await _service.CommitAsync( [ Hack( Write( AliceVault, "stale.txt", "v2\n" ) ) ] );

		await AsBobAsync();
		await _service.CheckoutAsync( [ id ] );
		await _service.GetLatestAsync( [ id ] );
		Assert.Equal( "v2\n", File.ReadAllText( PathIn( BobVault, "stale.txt" ) ) );
	}

	[OdooTheory]
	[InlineData( "CON.txt" )]
	[InlineData( "colon:name.txt" )]
	[InlineData( "question?.txt" )]
	[InlineData( "trailing dot." )]
	public async Task Commit_OfANameWindowsCannotHold_IsRefused_AndLeavesNothing( string name )
	{
		if( OperatingSystem.IsWindows() )
			return;
		await AsBobAsync();
		string good = Write( BobVault, "good.txt", "fine\n" );
		string bad = Write( BobVault, name, "bad name\n" );

		_reporter.Clear();
		await _service.CommitAsync( [ Hack( good ), Hack( bad ) ] );

		Assert.Null( await EntryAsync( name ) );
		if( _reporter.Lines.Any( l => l.StartsWith( "SKIP" ) && l.Contains( name ) ) )
			return;
		Assert.Contains( _reporter.Lines, l => l.StartsWith( "ERROR" ) );
		Assert.DoesNotContain( _reporter.Notices, n => n.Message.EndsWith( "Completed!" ) );
		Assert.Null( await EntryAsync( "good.txt" ) );
	}

	[OdooFact]
	public async Task Commit_OfTwoFilesDifferingOnlyInCase_IsRefused()
	{
		if( OperatingSystem.IsWindows() )
			return;
		await AsBobAsync();
		string upper = Write( BobVault, "Case.txt", "upper\n" );
		string lower = Write( BobVault, "case.txt", "lower\n" );

		_reporter.Clear();
		await _service.CommitAsync( [ Hack( upper ), Hack( lower ) ] );

		Assert.Contains( _reporter.Lines, l => l.StartsWith( "ERROR" ) );
		Assert.Null( await EntryAsync( "Case.txt" ) );
		Assert.Null( await EntryAsync( "case.txt" ) );
	}

	[OdooFact]
	public async Task Commit_OfAFileDeletedAfterItWasPicked_FailsCleanly()
	{
		await AsBobAsync();
		string gone = Write( BobVault, "vanishing.txt", "here a moment\n" );
		HackFile picked = Hack( gone );
		File.Delete( gone );

		_reporter.Clear();
		await _service.CommitAsync( [ picked ] );
		Assert.Null( await EntryAsync( "vanishing.txt" ) );
		Assert.Contains( _reporter.Errors, e => e.Contains( "no longer there" ) );
	}

	[OdooFact]
	public async Task PermanentDelete_ByAUser_IsRefused_AndLeavesTheFileWhole()
	{
		int id = await SharedFileAsync( "keep.txt", "keep me\n" );
		await AsBobAsync();
		_reporter.Clear();
		Assert.False( await _service.PermanentDeleteAsync( [ id ] ) );

		await AsAdminAsync();
		Assert.Single( ( await RequireEntryAsync( "keep.txt" ) ).RefIds( "version_ids" ) );

		string again = _temp.Combine( "check" );
		HackDefaults.Instance.PwaPathAbsolute = again;
		await _service.GetLatestAsync( [ id ] );
		Assert.Equal( "keep me\n", File.ReadAllText( PathIn( again, "keep.txt" ) ) );
	}
}
