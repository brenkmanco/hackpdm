using HackPDM.Tests.Core;

using Xunit.Abstractions;

namespace HackPDM.Tests.Integration;

/// <summary>A live-Odoo [Fact] that also skips explicitly when gitignored KitBot SolidWorks sample files are absent.</summary>
public sealed class KitBotOdooFactAttribute : FactAttribute
{
	public KitBotOdooFactAttribute()
	{
		if( !OdooTestServer.IsConfigured ) {
			this.Skip = OdooTestServer.MissingUrlSkip;
		} else if( !SwSamples.HasKitBot ) {
			this.Skip = "KitBot SolidWorks sample files are absent; live SolidWorks integration test skipped.";
		}
	}
}

/// <summary>
/// Directory-tree actions (commit folder, get latest with/without sub-folders, check out,
/// undo check out, delete, restore) and single-assembly undo checkout on KitBot samples.
/// </summary>
[Collection( OdooCollection.Name )]
public sealed class FolderActionsTests( ITestOutputHelper output ) : LiveVaultTests( "tree-act", "TR" ), IAsyncLifetime
{
	private const string TopAssembly = SwSamples.ScrewAndNutsAssembly;
	private const string SubAssembly = SwSamples.ShaftAssembly;
	private static readonly string[] TopParts = SwSamples.ScrewAndNutsParts;
	private static readonly string[] SubParts = SwSamples.ShaftParts;
	private static string[] TopFiles => [ TopAssembly, .. TopParts ];
	private static string[] SubFiles => [ SubAssembly, .. SubParts ];

	private string Vault => _temp.Combine( "pwa" );
	private string Top => LocalPath( Vault );
	private string Sub => Path.Combine( Top, "Sub" );
	private string Outside => _temp.Combine( "outside" );

	public async Task InitializeAsync()
	{
		if( !OdooTestServer.IsConfigured || !SwSamples.HasKitBot )
			return;
		Directory.CreateDirectory( Sub );
		Directory.CreateDirectory( Path.Combine( Outside, "Sub" ) );
		UseTestServer( Vault );
		await LoginAndInitializeAsync();
	}

	public async Task DisposeAsync()
	{
		output.WriteLine( _steps.ToString() );
		if( OdooTestServer.IsConfigured && SwSamples.HasKitBot )
			await DeleteFolderEntriesAsync();
		RestoreAndDispose();
	}

	private Task ExpectAsync( bool inSub, IEnumerable<string> names, FileStatus expected )
		=> AssertEntryStatusesAsync( inSub ? "Sub" : null, names, expected );
	private async Task ExpectAsync( FileStatus top, FileStatus sub )
	{
		await ExpectAsync( false, TopFiles, top );
		await ExpectAsync( true, SubFiles, sub );
	}

	private async Task OnFolderAsync( bool withSubdirectories, Func<IReadOnlyList<int>, Task> action, bool withDeleted = false )
	{
		int top = await DirectoryIdAsync( _folder ) ?? throw new Xunit.Sdk.XunitException( "no folder on the server" );
		var ids = await _service.GetDirectoryEntryIdsAsync( top, withSubdirectories, withDeleted );
		Note( $"folder {_folder}{( withSubdirectories ? " and its sub-folders" : " only" )}: {ids.Count} entries" );
		_reporter.Logs.Clear();
		await action( ids );
		AssertNoErrors();
	}

	[KitBotOdooFact]
	public async Task TreeActions_ApplyToTheFolder_AndItsSubFolders()
	{
		Assert.True( SwSamples.HasKitBot );

		Step( "1. commit folder on top, then on Sub" );
		CopyKitBot( Top, TopFiles );
		CopyKitBot( Sub, SubFiles );
		var topFiles = await _service.CollectFolderCommitFilesAsync( Top );
		Assert.Equal( TopFiles.Order(), topFiles.Select( f => f.Name! ).Order() );
		await _service.CommitAsync( topFiles );
		AssertNoErrors();
		await ExpectAsync( FileStatus.Ok, FileStatus.Lo );

		await _service.CommitAsync( await _service.CollectFolderCommitFilesAsync( Sub ) );
		AssertNoErrors();
		await ExpectAsync( true, SubFiles, FileStatus.Ok );

		Step( "2. local files gone; get latest top-only, then recursive" );
		MoveAll( Top, Outside, TopFiles );
		MoveAll( Sub, Path.Combine( Outside, "Sub" ), SubFiles );
		await ExpectAsync( FileStatus.Ro, FileStatus.Ro );
		await OnFolderAsync( withSubdirectories: false, _service.GetLatestAsync );
		await ExpectAsync( FileStatus.Ok, FileStatus.Ro );
		await OnFolderAsync( withSubdirectories: true, _service.GetLatestAsync );
		await ExpectAsync( FileStatus.Ok, FileStatus.Ok );

		Step( "3. check out the folder tree" );
		await OnFolderAsync( withSubdirectories: true, _service.CheckoutLatestAsync );
		await ExpectAsync( FileStatus.Cm, FileStatus.Cm );
		Assert.False( new FileInfo( Path.Combine( Sub, SubAssembly ) ).IsReadOnly, "checked out files are writable" );

		Step( "4. undo the check out of the folder tree" );
		await OnFolderAsync( withSubdirectories: true, _service.UnCheckoutAsync );
		await ExpectAsync( FileStatus.Ok, FileStatus.Ok );
		Assert.True( new FileInfo( Path.Combine( Sub, SubAssembly ) ).IsReadOnly, "released files are read-only again" );

		Step( "5. undo check out of one selected assembly (with a local change)" );
		int topAsm = ( await EntryIdAsync( TopAssembly ) )!.Value;
		_reporter.Logs.Clear();
		await _service.CheckoutLatestAsync( [ topAsm ], includeDependencies: true );
		await ExpectAsync( FileStatus.Cm, FileStatus.Ok );

		string asm = Path.Combine( Top, TopAssembly );
		AppendPadding( asm );
		await _service.UnCheckoutAsync( [ topAsm ], includeDependencies: true );
		AssertNoErrors();
		await ExpectAsync( false, [ TopAssembly ], FileStatus.Lm );
		await ExpectAsync( false, TopParts, FileStatus.Ok );
		Assert.False( new FileInfo( asm ).IsReadOnly );

		Step( "6. logically delete the folder tree, then restore top-only and recursively" );
		await OnFolderAsync( withSubdirectories: true, _service.LogicalDeleteAsync );
		await ExpectAsync( FileStatus.Dt, FileStatus.Dt );

		int top = await DirectoryIdAsync( _folder ) ?? 0;
		await _service.RestoreDeletedInDirectoryAsync( top, withSubdirectories: false );
		await ExpectAsync( false, [ TopAssembly ], FileStatus.Lm );
		await ExpectAsync( false, TopParts, FileStatus.Ok );
		await ExpectAsync( true, SubFiles, FileStatus.Dt );

		await _service.RestoreDeletedInDirectoryAsync( top, withSubdirectories: true );
		await ExpectAsync( false, [ TopAssembly ], FileStatus.Lm );
		await ExpectAsync( false, TopParts, FileStatus.Ok );
		await ExpectAsync( true, SubFiles, FileStatus.Ok );
	}
}