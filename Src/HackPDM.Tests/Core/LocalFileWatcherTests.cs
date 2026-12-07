using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;


using Xunit;

namespace HackPDM.Tests.Core;

/// <summary>The working-folder watcher behind the file manager's live row updates and tree badges.</summary>
public class LocalFileWatcherTests
{
	private static readonly DateTime T0 = new( 2026, 1, 1, 0, 0, 0, DateTimeKind.Utc );

	[Theory]
	[InlineData( null, LocalChangeKind.Created, LocalChangeKind.Created )]
	[InlineData( LocalChangeKind.Created, LocalChangeKind.Updated, LocalChangeKind.Created )]
	[InlineData( LocalChangeKind.Updated, LocalChangeKind.Created, LocalChangeKind.Created )]
	[InlineData( LocalChangeKind.Created, LocalChangeKind.Deleted, null )]
	[InlineData( LocalChangeKind.Deleted, LocalChangeKind.Created, LocalChangeKind.Updated )] // saved by rename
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

		Assert.Empty( batcher.TakeDue( T0.AddMilliseconds( 450 ) ) ); // a.txt changed again at 100 ms
		var due = batcher.TakeDue( T0.AddMilliseconds( 700 ) );
		Assert.Equal( [ new LocalFileChange( "/v/a.txt", LocalChangeKind.Updated ) ], due ); // b.txt came to nothing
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
		string root = Path.Combine( Path.GetTempPath(), $"hackpdm-watch-{Guid.NewGuid():N}" );
		string sub = Directory.CreateDirectory( Path.Combine( root, "Projects", "Parts" ) ).FullName;
		ConcurrentQueue<LocalFileChange> seen = new();
		using LocalFileWatcher watcher = new();
		watcher.Changed += batch => { foreach( var change in batch ) seen.Enqueue( change ); };
		try
		{
			watcher.Watch( root );
			string file = Path.Combine( sub, "bracket.txt" );

			await File.WriteAllTextAsync( file, "v1" );
			await WaitFor( seen, file, LocalChangeKind.Created );

			await Task.Delay( 100 );
			await File.AppendAllTextAsync( file, " v2" );
			await WaitFor( seen, file, LocalChangeKind.Updated );

			File.Delete( file );
			await WaitFor( seen, file, LocalChangeKind.Deleted );

			await File.WriteAllTextAsync( Path.Combine( sub, "~$bracket.txt" ), "lock" );
			await Task.Delay( 1000 );
			Assert.DoesNotContain( seen, c => c.FullPath.EndsWith( "~$bracket.txt" ) );
		}
		finally
		{
			Directory.Delete( root, recursive: true );
		}
	}

	[Fact]
	public async Task Watcher_CreatesAMissingFolder_AndReportsFilesWrittenRightAfterTheirFolderIsMade()
	{
		string root = Path.Combine( Path.GetTempPath(), $"hackpdm-watch-{Guid.NewGuid():N}" );
		ConcurrentQueue<LocalFileChange> seen = new();
		using LocalFileWatcher watcher = new();
		watcher.Changed += batch => { foreach( var change in batch ) seen.Enqueue( change ); };
		try
		{
			watcher.Watch( root ); // nothing downloaded yet: the working folder does not exist
			Assert.True( Directory.Exists( root ) );

			// folder and parents made, file written at once: before the new folders are watched
			string sub = Directory.CreateDirectory( Path.Combine( root, "Projects", "Parts" ) ).FullName;
			string file = Path.Combine( sub, "bracket.txt" );
			await File.WriteAllTextAsync( file, "v1" );

			await WaitFor( seen, file, LocalChangeKind.Created );
		}
		finally
		{
			Directory.Delete( root, recursive: true );
		}
	}

	[Fact]
	public async Task Watcher_ReportsCreatedRenamedAndDeletedFolders_AndFilesInsideRenamedFolder()
	{
		string root = Path.Combine( Path.GetTempPath(), $"hackpdm-watch-dir-{Guid.NewGuid():N}" );
		ConcurrentQueue<LocalFileChange> seen = new();
		using LocalFileWatcher watcher = new();
		watcher.Changed += batch => { foreach( var change in batch ) seen.Enqueue( change ); };
		try
		{
			watcher.Watch( root );
			string originalDir = Path.Combine( root, "NewFolder" );
			Directory.CreateDirectory( originalDir );
			await WaitFor( seen, originalDir, LocalChangeKind.Created );

			string fileBefore = Path.Combine( originalDir, "part.txt" );
			await File.WriteAllTextAsync( fileBefore, "data" );
			await WaitFor( seen, fileBefore, LocalChangeKind.Created );

			string renamedDir = Path.Combine( root, "RenamedFolder" );
			Directory.Move( originalDir, renamedDir );
			await WaitFor( seen, originalDir, LocalChangeKind.Deleted );
			await WaitFor( seen, renamedDir, LocalChangeKind.Created );
			await WaitFor( seen, Path.Combine( renamedDir, "part.txt" ), LocalChangeKind.Created );

			Directory.Delete( renamedDir, recursive: true );
			await WaitFor( seen, renamedDir, LocalChangeKind.Deleted );
		}
		finally
		{
			if( Directory.Exists( root ) )
				Directory.Delete( root, recursive: true );
		}
	}

	[Fact]
	public async Task Watcher_Suspend_PausesOsEventsDuringBulkWrites_AndResumesCleanly()
	{
		string root = Path.Combine( Path.GetTempPath(), $"hackpdm-watch-suspend-{Guid.NewGuid():N}" );
		ConcurrentQueue<LocalFileChange> seen = new();
		int overflows = 0;
		using LocalFileWatcher watcher = new();
		watcher.Changed += batch => { foreach( var change in batch ) seen.Enqueue( change ); };
		watcher.Overflowed += () => Interlocked.Increment( ref overflows );
		try
		{
			watcher.Watch( root );
			using( watcher.Suspend() )
			{
				for( int d = 0; d < 10; d++ )
				{
					string dir = Directory.CreateDirectory( Path.Combine( root, $"Dir_{d}" ) ).FullName;
					for( int f = 0; f < 20; f++ )
						await File.WriteAllTextAsync( Path.Combine( dir, $"part_{f}.txt" ), "downloaded" );
				}
				await Task.Delay( 700 );
			}

			Assert.Empty( seen );
			Assert.Equal( 0, overflows );

			// After resuming, new changes are detected normally.
			string after = Path.Combine( root, "after-resume.txt" );
			await File.WriteAllTextAsync( after, "live" );
			await WaitFor( seen, after, LocalChangeKind.Created );
		}
		finally
		{
			if( Directory.Exists( root ) )
				Directory.Delete( root, recursive: true );
		}
	}

	[Fact]
	public async Task Watcher_LargeDeleteBurst_CoalescesIntoBoundedOverflowsAndRecovers()
	{
		string root = Path.Combine( Path.GetTempPath(), $"hackpdm-watch-burst-{Guid.NewGuid():N}" );
		ConcurrentQueue<LocalFileChange> seen = new();
		int overflows = 0;
		using LocalFileWatcher watcher = new();
		watcher.Changed += batch => { foreach( var change in batch ) seen.Enqueue( change ); };
		watcher.Overflowed += () => Interlocked.Increment( ref overflows );
		try
		{
			watcher.Watch( root );

			// Flood far past MaxPendingChanges (simulating a 50 GB recursive delete burst).
			for( int i = 0; i < 5_000; i++ )
				watcher.SimulateChangeForTest( Path.Combine( root, "Bulk", $"f_{i:D5}.sldprt" ), LocalChangeKind.Deleted );

			// Immediately collapses to 1 initial overflow and suppresses further spam during the burst.
			Assert.Equal( 1, Volatile.Read( ref overflows ) );
			Assert.Empty( seen );

			// After BurstSettleMs (800 ms) of quiet, emits one trailing resync overflow and exits burst mode.
			await Task.Delay( 1200 );
			Assert.Equal( 2, Volatile.Read( ref overflows ) );

			// After burst settles, normal single-file live events resume cleanly.
			string after = Path.Combine( root, "after-burst.txt" );
			await File.WriteAllTextAsync( after, "ok" );
			await WaitFor( seen, after, LocalChangeKind.Created );
		}
		finally
		{
			if( Directory.Exists( root ) )
				Directory.Delete( root, recursive: true );
		}
	}

	private static async Task WaitFor( ConcurrentQueue<LocalFileChange> seen, string path, LocalChangeKind kind )
	{
		for( int i = 0; i < 50; i++ )
		{
			if( seen.Any( c => c.FullPath == path && c.Kind == kind ) )
				return;
			await Task.Delay( 100 );
		}
		Assert.Fail( $"no {kind} for {path}; saw: {string.Join( ", ", seen.Select( c => $"{c.Kind} {Path.GetFileName( c.FullPath )}" ) )}" );
	}
}
