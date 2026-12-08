using Xunit.Abstractions;

namespace HackPDM.Tests.Integration;

/// <summary>
/// Tries to break the vault through the client's own code as two regular (non-admin) users,
/// Alice and Bob, each with their own working folder.
/// </summary>
[Collection( OdooCollection.Name )]
public sealed class AttackTests( ITestOutputHelper output ) : LiveVaultTests( "atk", "AT" ), IAsyncLifetime
{
	private const string Password = "hackpdm-attack-pw";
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
			await DeleteFolderEntriesAsync();
		}
		RestoreAndDispose();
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

	private async Task<int> SharedFileAsync( string name, string contents )
	{
		await AsAliceAsync();
		await _service.CommitAsync( [ Hack( WriteVaultFile( AliceVault, name, contents ) ) ] );
		int id = await RequireEntryIdAsync( name );
		await AsBobAsync();
		await _service.GetLatestAsync( [ id ] );
		Assert.Equal( contents, File.ReadAllText( LocalPath( BobVault, name ) ) );
		return id;
	}

	private async Task<int> AliceUpdatesToV2Async( string name )
	{
		int id = await SharedFileAsync( name, "v1\n" );
		await AsAliceAsync();
		await _service.CheckoutAsync( [ id ] );
		await _service.CommitAsync( [ Hack( WriteVaultFile( AliceVault, name, "v2\n" ) ) ] );
		return id;
	}

	private async Task AssertCommitAroundRefusedAsync(
		string path, bool existing, string expectedError, string name, string? failMessage = null )
	{
		HpPDMCommit commit = new() { node_by = OdooDefaults.Instance.MyNode?.id };
		await commit.CreateCommitAsync();
		Assert.True( await OpCommit.CommitRecordInternalAsync(
			Hack( path ), commit, inOdoo: existing, log: null, onRecordStaged: null, onBytesUploaded: null,
			directoryCache: null, remoteEntryCache: null, clearOnFailure: true, token: default ) );
		var (committed, error) = await commit.ServerCommit();
		Assert.False( committed, failMessage );
		Assert.Contains( expectedError, error );
		Assert.Equal( 1, await VersionCountAsync( name ) );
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

		string bobs = WriteVaultFile( BobVault, "held.txt", "bob's change\n" );
		await _service.CommitAsync( [ Hack( bobs ) ] );
		Assert.Contains( _reporter.Errors, e => e.Contains( "not checked out to current user" ) );
		await AssertCommitAroundRefusedAsync( bobs, existing: true, "checked out to another user", "held.txt" );
		Assert.Equal( _aliceId, await HolderAsync( "held.txt" ) );
	}

	[OdooFact]
	public async Task Bob_CannotCommit_AFileNobodyHasCheckedOut_EvenAroundTheClient()
	{
		await SharedFileAsync( "free.txt", "v1\n" );
		await AsBobAsync();
		string bobs = WriteVaultFile( BobVault, "free.txt", "bob's unreviewed change\n" );

		_reporter.Clear();
		await _service.CommitAsync( [ Hack( bobs ) ] );
		Assert.Contains( _reporter.Errors, e => e.Contains( "not checked out to current user" ) );
		await AssertCommitAroundRefusedAsync(
			bobs, existing: true, "not checked out", "free.txt",
			"the server accepted a new version of a file nobody checked out" );
	}

	[OdooFact]
	public async Task NewFile_WithAnExistingName_CannotReplaceTheVaultFile()
	{
		await SharedFileAsync( "dup.txt", "alice's\n" );
		await AsBobAsync();
		string dup = WriteVaultFile( BobVault, "dup.txt", "bob's own file of the same name\n" );
		await AssertCommitAroundRefusedAsync( dup, existing: false, "already exists", "dup.txt" );
	}

	[OdooFact]
	public async Task GetLatest_KeepsUncommittedChanges_ToACheckedOutFile()
	{
		int id = await SharedFileAsync( "work.txt", "v1\n" );
		await AsAliceAsync();
		await _service.CheckoutAsync( [ id ] );
		string mine = WriteVaultFile( AliceVault, "work.txt", "two hours of work\n" );
		await _service.GetLatestAsync( [ id ] );
		Assert.Equal( "two hours of work\n", File.ReadAllText( mine ) );
	}

	[OdooFact]
	public async Task GetLatest_KeepsLocalChanges_ToAFileThatIsNotCheckedOut()
	{
		int id = await SharedFileAsync( "draft.txt", "v1\n" );
		await AsBobAsync();
		string bobs = WriteVaultFile( BobVault, "draft.txt", "bob edited without checking out\n" );
		await _service.GetLatestAsync( [ id ] );
		Assert.Equal( "bob edited without checking out\n", File.ReadAllText( bobs ) );
		Assert.Contains( _reporter.Lines, l => l.Contains( "draft.txt" ) && l.Contains( "local changes" ) );
	}

	[OdooFact]
	public async Task GetLatest_UpdatesAnOlderUnchangedCopy()
	{
		int id = await AliceUpdatesToV2Async( "older.txt" );
		Assert.Equal( 2, await VersionCountAsync( "older.txt" ) );

		await AsBobAsync();
		string bobs = LocalPath( BobVault, "older.txt" );
		Assert.True( new FileInfo( bobs ).IsReadOnly );
		_reporter.Clear();
		await _service.GetLatestAsync( [ id ] );
		AssertNoErrors();
		Assert.Equal( "v2\n", File.ReadAllText( bobs ) );
		Assert.True( new FileInfo( bobs ).IsReadOnly );
	}

	[OdooFact]
	public async Task Checkout_ThenGetLatest_OfAStaleCopy_UpdatesIt()
	{
		int id = await AliceUpdatesToV2Async( "stale.txt" );
		await AsBobAsync();
		await _service.CheckoutAsync( [ id ] );
		await _service.GetLatestAsync( [ id ] );
		Assert.Equal( "v2\n", File.ReadAllText( LocalPath( BobVault, "stale.txt" ) ) );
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
		string good = WriteVaultFile( BobVault, "good.txt", "fine\n" );
		string bad = WriteVaultFile( BobVault, name, "bad name\n" );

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
		string upper = WriteVaultFile( BobVault, "Case.txt", "upper\n" );
		string lower = WriteVaultFile( BobVault, "case.txt", "lower\n" );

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
		string gone = WriteVaultFile( BobVault, "vanishing.txt", "here a moment\n" );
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
		Assert.Equal( 1, await VersionCountAsync( "keep.txt" ) );

		string again = _temp.Combine( "check" );
		HackDefaults.Instance.PwaPathAbsolute = again;
		await _service.GetLatestAsync( [ id ] );
		Assert.Equal( "keep me\n", File.ReadAllText( LocalPath( again, "keep.txt" ) ) );
	}
}
