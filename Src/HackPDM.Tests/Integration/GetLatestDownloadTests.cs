namespace HackPDM.Tests.Integration;

/// <summary>DownloadOperations timeout scaling and live-server adaptive batch download tests.</summary>
public class DownloadBatchingTests
{
	private const int MB = 1024 * 1024;

	[Fact]
	public void ContentsTimeout_ScalesWithPayloadAndAttempt()
	{
		Assert.Equal( 90_000, OpDownload.ContentsTimeoutMs( 1024 ) );
		int forty = OpDownload.ContentsTimeoutMs( 40L * MB );
		Assert.True( forty > 200_000, $"40 MB should allow well over 90 s, got {forty} ms" );
		Assert.True( OpDownload.ContentsTimeoutMs( 40L * MB, attempt: 2 ) > forty );
		Assert.Equal( 30 * 60_000, OpDownload.ContentsTimeoutMs( 10_000L * MB ) );
	}
}

/// <summary>Downloads against the live server (seed data: root / Projects / Parts, 3 small files).</summary>
[Collection( OdooCollection.Name )]
public class GetLatestDownloadTests : LiveVaultTests, IDisposable
{
	private static readonly string[] Seeded = [ "bracket.txt", "plate.txt", "readme.txt" ];
	private static readonly string[] LatestExcluded =
		[ "preview_image", "entry_id", "node_id", "file_modify_stamp", "attachment_id", "file_contents" ];

	private readonly TempDir _pwa = new( "getlatest" );

	public GetLatestDownloadTests() => UseTestServer( _pwa.Path );

	public void Dispose()
	{
		RestoreDefaults();
		_pwa.Dispose();
	}

	private static async Task<HpVersion[]> SeededLatestVersionsAsync()
	{
		await OdooTestServer.LoginAsync();
		var ids = await OdooRpc.SearchAsync( "hp.entry", OdooDomain.Where( "name", "in", Seeded ) );
		Assert.True( ids.Value?.Count == Seeded.Length, $"seed data missing (Odoo/ci/seed_smoke_data.py): {ids}" );
		var versions = await OpDownload.GetLatestVersionsAsync( ids.Value!, LatestExcluded );
		Assert.Equal( Seeded.Length, versions?.Length );
		return versions!;
	}

	private static async Task<(OpDownload.DownloadSummary Summary, List<string> Log)> DownloadAsync(
		HpVersion[] versions, int maxConcurrency, int? maxBatchCount = null )
	{
		List<string> log = [];
		OpDownload.DownloadSummary summary = new();
		Action<StatusMessage, string> sink = ( s, m ) =>
		{
			lock( log )
				log.Add( $"{s}: {m}" );
		};
		if( maxBatchCount is int cap )
		{
			await OpDownload.DownloadAdaptiveAsync(
				versions, CancellationToken.None, summary,
				maxBatchCount: cap, maxConcurrency: maxConcurrency, log: sink );
		}
		else
		{
			await OpDownload.DownloadAdaptiveAsync(
				versions, CancellationToken.None, summary,
				maxConcurrency: maxConcurrency, log: sink );
		}
		return ( summary, log );
	}

	private HashSet<string> WrittenContents()
		=> Directory.EnumerateFiles( _pwa.Path, "*", SearchOption.AllDirectories ).Select( File.ReadAllText ).ToHashSet();

	[OdooFact]
	public async Task GetLatest_DownloadsEveryFile()
	{
		var (summary, _) = await DownloadAsync( await SeededLatestVersionsAsync(), maxConcurrency: 2, maxBatchCount: 1 );

		Assert.True( summary.Failed.IsEmpty, string.Join( "; ", summary.Failed ) );
		Assert.Equal( Seeded.Length, summary.Downloaded );
		HashSet<string> written = WrittenContents();
		Assert.All( Seeded, name => Assert.Contains( $"hackpdm smoke test file {name}\n", written ) );
		Assert.All( Seeded, name =>
		{
			string expected = _pwa.Combine( "Projects", "Parts", name );
			Assert.True( File.Exists( expected ), $"{expected} missing" );
			Assert.Equal( $"hackpdm smoke test file {name}\n", File.ReadAllText( expected ) );
		} );
	}

	[OdooFact]
	public async Task GetLatest_FileThatCannotBeDownloaded_IsReportedNotSkipped()
	{
		HpVersion[] versions = await SeededLatestVersionsAsync();
		HpVersion ghost = new()
		{
			id = 987_654_321,
			name = "ghost.txt",
			checksum = new string( '0', 40 ),
			file_size = 10,
			windows_complete_name = @"root\Projects\Parts\ghost.txt",
		};

		var (summary, log) = await DownloadAsync( [ .. versions, ghost ], maxConcurrency: 1 );

		Assert.Equal( Seeded.Length, summary.Downloaded );
		Assert.Contains( "ghost.txt", Assert.Single( summary.Failed ) );
		Assert.Contains( log, l => l.StartsWith( $"{StatusMessage.ERROR}" ) && l.Contains( "ghost.txt" ) );
		Assert.Contains( log, l => l.Contains( "Retrying" ) );
		HashSet<string> written = WrittenContents();
		Assert.All( Seeded, name => Assert.Contains( $"hackpdm smoke test file {name}\n", written ) );
	}
}
