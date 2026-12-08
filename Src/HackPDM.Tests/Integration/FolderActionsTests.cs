using System.Text;

using HackPDM.Tests.Core;

using Xunit.Abstractions;

namespace HackPDM.Tests.Integration;

/// <summary>
/// Directory-tree actions (commit folder, get latest with/without sub-folders, check out,
/// undo check out, delete, restore) and single-assembly undo checkout on KitBot samples.
/// </summary>
[Collection( OdooCollection.Name )]
public sealed class FolderActionsTests( ITestOutputHelper output ) : LiveVaultTests, IAsyncLifetime
{
	private const string TopAssembly = SwSamples.ScrewAndNutsAssembly;
	private static readonly string[] TopParts = SwSamples.ScrewAndNutsParts;
	private const string SubAssembly = "am-4722 am-4722_pin am-4722_mag ToughBox S AM14U Length Hex Output Shaft_Inboard Pin  _1__1.SLDASM";
	private static readonly string[] SubParts =
	[
		"250x1000_dowel_1.SLDPRT",
		"am-4722 ToughBox S AM14U Length Hex Output Shaft_1.SLDPRT",
	];
	private static string[] TopFiles => [ TopAssembly, .. TopParts ];
	private static string[] SubFiles => [ SubAssembly, .. SubParts ];

	private readonly TempDir _temp = new( "tree-act" );
	private readonly string _folder = NewFolder( "TR" );
	private readonly QueryEntryList _list = new();
	private readonly StringBuilder _steps = new();

	private string Vault => _temp.Combine( "pwa" );
	private string Top => VaultPath( Vault, _folder );
	private string Sub => Path.Combine( Top, "Sub" );
	private string Outside => _temp.Combine( "outside" );

	public async Task InitializeAsync()
	{
		if( !OdooTestServer.IsConfigured || !SwSamples.HasKitBot )
			return;
		foreach( string dir in new[] { Sub, Path.Combine( Outside, "Sub" ) } )
			Directory.CreateDirectory( dir );
		UseTestServer( Vault );
		await LoginAndInitializeAsync();
	}

	public async Task DisposeAsync()
	{
		output.WriteLine( _steps.ToString() );
		if( OdooTestServer.IsConfigured && SwSamples.HasKitBot )
			await DeleteFolderEntriesAsync( _folder );
		RestoreDefaults();
		_temp.Dispose();
	}

	private void Step( string text ) => _steps.AppendLine( $"\n== {text}" );
	private void Note( string text ) => _steps.AppendLine( $"   {text}" );

	private Task ExpectAsync( bool inSub, IEnumerable<string> names, FileStatus expected )
		=> AssertEntryStatusesAsync( _list, _folder, inSub ? "Sub" : null, names, expected, _steps );
	private Task ExpectTopAsync( FileStatus expected ) => ExpectAsync( false, TopFiles, expected );
	private Task ExpectSubAsync( FileStatus expected ) => ExpectAsync( true, SubFiles, expected );

	private async Task OnFolderAsync( bool withSubdirectories, Func<IReadOnlyList<int>, Task> action, bool withDeleted = false )
	{
		int top = await DirectoryIdAsync( _folder ) ?? throw new Xunit.Sdk.XunitException( "no folder on the server" );
		var ids = await _service.GetDirectoryEntryIdsAsync( top, withSubdirectories, withDeleted );
		Note( $"folder {_folder}{( withSubdirectories ? " and its sub-folders" : " only" )}: {ids.Count} entries" );
		_reporter.Logs.Clear();
		await action( ids );
		AssertNoErrors();
	}

	[OdooFact]
	public async Task TreeActions_ApplyToTheFolder_AndItsSubFolders()
	{
		if( !SwSamples.HasKitBot )
			return;

		Step( "1. commit folder on top, then on Sub" );
		foreach( string name in TopFiles )
			File.Copy( SwSamples.KitBot( name ), Path.Combine( Top, name ) );
		foreach( string name in SubFiles )
			File.Copy( SwSamples.KitBot( name ), Path.Combine( Sub, name ) );

		var topFiles = await _service.CollectFolderCommitFilesAsync( Top );
		Assert.Equal( TopFiles.Order(), topFiles.Select( f => f.Name! ).Order() );
		await _service.CommitAsync( topFiles );
		AssertNoErrors();
		await ExpectTopAsync( FileStatus.Ok );
		await ExpectSubAsync( FileStatus.Lo );

		await _service.CommitAsync( await _service.CollectFolderCommitFilesAsync( Sub ) );
		AssertNoErrors();
		await ExpectSubAsync( FileStatus.Ok );

		Step( "2. local files gone; get latest top-only, then recursive" );
		MoveAll( Top, Outside, TopFiles );
		MoveAll( Sub, Path.Combine( Outside, "Sub" ), SubFiles );
		await ExpectTopAsync( FileStatus.Ro );
		await ExpectSubAsync( FileStatus.Ro );
		await OnFolderAsync( withSubdirectories: false, _service.GetLatestAsync );
		await ExpectTopAsync( FileStatus.Ok );
		await ExpectSubAsync( FileStatus.Ro );
		await OnFolderAsync( withSubdirectories: true, _service.GetLatestAsync );
		await ExpectTopAsync( FileStatus.Ok );
		await ExpectSubAsync( FileStatus.Ok );

		Step( "3. check out the folder tree" );
		await OnFolderAsync( withSubdirectories: true, _service.CheckoutLatestAsync );
		await ExpectTopAsync( FileStatus.Cm );
		await ExpectSubAsync( FileStatus.Cm );
		Assert.False( new FileInfo( Path.Combine( Sub, SubAssembly ) ).IsReadOnly, "checked out files are writable" );

		Step( "4. undo the check out of the folder tree" );
		await OnFolderAsync( withSubdirectories: true, _service.UnCheckoutAsync );
		await ExpectTopAsync( FileStatus.Ok );
		await ExpectSubAsync( FileStatus.Ok );
		Assert.True( new FileInfo( Path.Combine( Sub, SubAssembly ) ).IsReadOnly, "released files are read-only again" );

		Step( "5. undo check out of one selected assembly (with a local change)" );
		int topAsm = ( await EntryIdAsync( _folder, TopAssembly ) )!.Value;
		_reporter.Logs.Clear();
		await _service.CheckoutLatestAsync( [ topAsm ], includeDependencies: true );
		await ExpectTopAsync( FileStatus.Cm );
		await ExpectSubAsync( FileStatus.Ok );

		string asm = Path.Combine( Top, TopAssembly );
		using( FileStream stream = new( asm, FileMode.Append ) )
			stream.Write( new byte[ 512 ] );
		await _service.UnCheckoutAsync( [ topAsm ], includeDependencies: true );
		AssertNoErrors();
		await ExpectAsync( false, [ TopAssembly ], FileStatus.Lm );
		await ExpectAsync( false, TopParts, FileStatus.Ok );
		Assert.False( new FileInfo( asm ).IsReadOnly );

		Step( "6. logically delete the folder tree, then restore top-only and recursively" );
		await OnFolderAsync( withSubdirectories: true, _service.LogicalDeleteAsync );
		await ExpectTopAsync( FileStatus.Dt );
		await ExpectSubAsync( FileStatus.Dt );

		int top = await DirectoryIdAsync( _folder ) ?? 0;
		await _service.RestoreDeletedInDirectoryAsync( top, withSubdirectories: false );
		await ExpectAsync( false, [ TopAssembly ], FileStatus.Lm );
		await ExpectAsync( false, TopParts, FileStatus.Ok );
		await ExpectSubAsync( FileStatus.Dt );

		await _service.RestoreDeletedInDirectoryAsync( top, withSubdirectories: true );
		await ExpectAsync( false, [ TopAssembly ], FileStatus.Lm );
		await ExpectAsync( false, TopParts, FileStatus.Ok );
		await ExpectSubAsync( FileStatus.Ok );
	}
}
