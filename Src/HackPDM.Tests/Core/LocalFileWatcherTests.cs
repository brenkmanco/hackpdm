using System.Collections.Concurrent;

namespace HackPDM.Tests.Core;

/// <summary>The working-folder watcher behind the file manager's live row updates and tree badges.</summary>
public class LocalFileWatcherTests
{
	private static readonly DateTime T0 = new( 2026, 1, 1, 0, 0, 0, DateTimeKind.Utc );

	private sealed class WatcherHarness : IDisposable
	{
		private int _overflows;
		public TempDir Root { get; }
		public LocalFileWatcher Watcher { get; } = new();
		public ConcurrentQueue<LocalFileChange> Seen { get; } = new();
		public int Overflows => Volatile.Read( ref _overflows );

		public WatcherHarness( string prefix = "watch", bool createRoot = false )
		{
			Root = new TempDir( prefix, create: createRoot );
			Watcher.Changed += batch =>
			{
				foreach( LocalFileChange change in batch )
					Seen.Enqueue( change );
			};
			Watcher.Overflowed += () => Interlocked.Increment( ref _overflows );
		}

		public async Task WaitForAsync( string path, LocalChangeKind kind )
		{
			for( int i = 0; i < 50; i++ )
			{
				if( Seen.Any( c => c.FullPath == path && c.Kind == kind ) )
					return;
				await Task.Delay( 100 );
			}
			string saw = string.Join( ", ", Seen.Select( c => $"{c.Kind} {Path.GetFileName( c.FullPath )}" ) );
			Assert.Fail( $"no {kind} for {path}; saw: {saw}" );
		}

		public void Dispose()
		{
			Watcher.Dispose();
			Root.Dispose();
		}
	}

	[Theory]
	[InlineData( null, LocalChangeKind.Created, LocalChangeKind.Created )]
	[InlineData( LocalChangeKind.Created, LocalChangeKind.Updated, LocalChangeKind.Created )]
	[InlineData( LocalChangeKind.Updated, LocalChangeKind.Created, LocalChangeKind.Created )]
	[InlineData( LocalChangeKind.Created, LocalChangeKind.Deleted, null )]
	[InlineData( LocalChangeKind.Deleted, LocalChangeKind.Created, LocalChangeKind.Updated )]
	[InlineData( LocalChangeKind.Updated, LocalChangeKind.Deleted, LocalChangeKind.Deleted )]
	[InlineData( LocalChangeKind.Updated, LocalChangeKind.Updated, LocalChangeKind.Updated )]
	public void Merge_TurnsSeveralEventsIntoTheChangeTheyAddUpTo( LocalChangeKind? earlier, LocalChangeKind later, LocalChangeKind? expected )
		=> Assert.Equal( expected, LocalChangeBatcher.Merge( earlier, later ) );

	[Fact]
	public void Batcher_HandsOutAPathOnlyOnceItIsQuiet()
	{
		LocalChangeBatcher batcher = new( TimeSpan.FromMilliseconds( 400 ) );
		batcher.Add( "/v/a.txt", LocalChangeKind.Deleted, T0 );
		batcher.Add( "/v/a.txt", LocalChangeKind.Created, T0.AddMilliseconds( 100 ) );
		batcher.Add( "/v/b.txt", LocalChangeKind.Created, T0.AddMilliseconds( 100 ) );
		batcher.Add( "/v/b.txt", LocalChangeKind.Deleted, T0.AddMilliseconds( 200 ) );

		Assert.Empty( batcher.TakeDue( T0.AddMilliseconds( 450 ) ) );
		Assert.Equal( [ new LocalFileChange( "/v/a.txt", LocalChangeKind.Updated ) ], batcher.TakeDue( T0.AddMilliseconds( 700 ) ) );
		Assert.Equal( 0, batcher.PendingCount );
	}

	[Theory]
	[InlineData( "~$part.SLDPRT", true )]
	[InlineData( ".~lock.notes.odt#", true )]
	[InlineData( "draft.tmp", true )]
	[InlineData( "notes.txt~", true )]
	[InlineData( "part.SLDPRT", false )]
	public void LockAndTemporaryFiles_AreIgnored( string name, bool noise )
		=> Assert.Equal( noise, LocalFileWatcher.IsNoise( Path.Combine( "vault", name ) ) );

	[Fact]
	public async Task Watcher_ReportsCreatedUpdatedAndDeletedFiles_InSubfolders()
	{
		using WatcherHarness h = new();
		string sub = h.Root.SubDir( "Projects", "Parts" );
		h.Watcher.Watch( h.Root.Path );
		string file = Path.Combine( sub, "bracket.txt" );

		await File.WriteAllTextAsync( file, "v1" );
		await h.WaitForAsync( file, LocalChangeKind.Created );

		await Task.Delay( 100 );
		await File.AppendAllTextAsync( file, " v2" );
		await h.WaitForAsync( file, LocalChangeKind.Updated );

		File.Delete( file );
		await h.WaitForAsync( file, LocalChangeKind.Deleted );

		await File.WriteAllTextAsync( Path.Combine( sub, "~$bracket.txt" ), "lock" );
		await Task.Delay( 1000 );
		Assert.DoesNotContain( h.Seen, c => c.FullPath.EndsWith( "~$bracket.txt" ) );
	}

	[Fact]
	public async Task Watcher_CreatesAMissingFolder_AndReportsFilesWrittenRightAfterTheirFolderIsMade()
	{
		using WatcherHarness h = new();
		h.Watcher.Watch( h.Root.Path );
		Assert.True( Directory.Exists( h.Root.Path ) );

		string file = Path.Combine( h.Root.SubDir( "Projects", "Parts" ), "bracket.txt" );
		await File.WriteAllTextAsync( file, "v1" );
		await h.WaitForAsync( file, LocalChangeKind.Created );
	}

	[Fact]
	public async Task Watcher_ReportsCreatedRenamedAndDeletedFolders_AndFilesInsideRenamedFolder()
	{
		using WatcherHarness h = new( "watch-dir" );
		h.Watcher.Watch( h.Root.Path );

		string originalDir = h.Root.SubDir( "NewFolder" );
		await h.WaitForAsync( originalDir, LocalChangeKind.Created );

		string fileBefore = Path.Combine( originalDir, "part.txt" );
		await File.WriteAllTextAsync( fileBefore, "data" );
		await h.WaitForAsync( fileBefore, LocalChangeKind.Created );

		string renamedDir = h.Root.Combine( "RenamedFolder" );
		Directory.Move( originalDir, renamedDir );
		await h.WaitForAsync( originalDir, LocalChangeKind.Deleted );
		await h.WaitForAsync( renamedDir, LocalChangeKind.Created );
		await h.WaitForAsync( Path.Combine( renamedDir, "part.txt" ), LocalChangeKind.Created );

		Directory.Delete( renamedDir, recursive: true );
		await h.WaitForAsync( renamedDir, LocalChangeKind.Deleted );
	}

	[Fact]
	public async Task Watcher_Suspend_PausesOsEventsDuringBulkWrites_AndResumesCleanly()
	{
		using WatcherHarness h = new( "watch-suspend" );
		h.Watcher.Watch( h.Root.Path );
		using( h.Watcher.Suspend() )
		{
			for( int d = 0; d < 10; d++ )
			{
				string dir = h.Root.SubDir( $"Dir_{d}" );
				for( int f = 0; f < 20; f++ )
					await File.WriteAllTextAsync( Path.Combine( dir, $"part_{f}.txt" ), "downloaded" );
			}
			await Task.Delay( 700 );
		}

		Assert.Empty( h.Seen );
		Assert.Equal( 0, h.Overflows );

		string after = h.Root.Combine( "after-resume.txt" );
		await File.WriteAllTextAsync( after, "live" );
		await h.WaitForAsync( after, LocalChangeKind.Created );
	}

	[Fact]
	public async Task Watcher_LargeDeleteBurst_CoalescesIntoBoundedOverflowsAndRecovers()
	{
		using WatcherHarness h = new( "watch-burst" );
		h.Watcher.Watch( h.Root.Path );

		for( int i = 0; i < 5_000; i++ )
			h.Watcher.SimulateChangeForTest( h.Root.Combine( "Bulk", $"f_{i:D5}.sldprt" ), LocalChangeKind.Deleted );

		Assert.Equal( 1, h.Overflows );
		Assert.Empty( h.Seen );

		await Task.Delay( 1200 );
		Assert.Equal( 2, h.Overflows );

		string after = h.Root.Combine( "after-burst.txt" );
		await File.WriteAllTextAsync( after, "ok" );
		await h.WaitForAsync( after, LocalChangeKind.Created );
	}
}
