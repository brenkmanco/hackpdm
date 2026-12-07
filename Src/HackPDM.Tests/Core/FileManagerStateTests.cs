using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using HackPDM.Core.Graph;

using Xunit;

namespace HackPDM.Tests.Core;

/// <summary>The file manager's context kept between visits of its page.</summary>
public class FileManagerStateTests
{
	private static EntryListResult Rows( int count )
		=> new( [ .. Enumerable.Range( 1, count ).Select( i => new EntryRow { Name = $"f{i}.txt" } ) ], count, 0, 0 );

	[Fact]
	public void KeptRows_AreReturnedForTheSameFolderAndFilterOnly()
	{
		FileManagerState state = new();
		EntryListResult rows = Rows( 3 );
		state.RememberEntries( @"root\a", includeDeleted: false, rows );

		Assert.True( state.TryGetEntries( @"root\a", false, out var kept ) );
		Assert.Same( rows, kept );
		Assert.True( state.TryGetEntries( @"ROOT\A", false, out _ ) ); // folder names are case-insensitive
		Assert.False( state.TryGetEntries( @"root\b", false, out _ ) );
		Assert.False( state.TryGetEntries( @"root\a", true, out _ ) ); // listed without deleted entries
	}

	[Fact]
	public void LargeEntryLists_AreNotKept()
	{
		FileManagerState state = new();
		state.RememberEntries( @"root\big", false, Rows( FileManagerState.MaxCachedEntries + 1 ) );
		Assert.False( state.TryGetEntries( @"root\big", false, out _ ) );

		state.RememberEntries( @"root\small", false, Rows( 2 ) );
		Assert.True( state.TryGetEntries( @"root\small", false, out _ ) );
	}

	[Fact]
	public void StaleEntries_AreFetchedAgain_UntilNewRowsAreKept()
	{
		FileManagerState state = new();
		state.RememberEntries( @"root\a", false, Rows( 1 ) );

		state.MarkStale( FileManagerRefresh.Entries );
		Assert.False( state.TryGetEntries( @"root\a", false, out _ ) );
		Assert.True( state.Stale.HasFlag( FileManagerRefresh.Entries ) );

		state.RememberEntries( @"root\a", false, Rows( 2 ) );
		Assert.False( state.Stale.HasFlag( FileManagerRefresh.Entries ) );
		Assert.True( state.TryGetEntries( @"root\a", false, out var kept ) );
		Assert.Equal( 2, kept.Rows.Count );
	}

	[Fact]
	public void StaleTree_IsClearedByAFreshTree()
	{
		FileManagerState state = new();
		state.MarkStale( FileManagerRefresh.Tree );
		Assert.True( state.Stale.HasFlag( FileManagerRefresh.Tree ) );

		DirectoryNode tree = new( "root", 1 );
		state.TreeRefreshed( tree );
		Assert.Same( tree, state.Tree );
		Assert.Equal( FileManagerRefresh.None, state.Stale );
	}

	[Fact]
	public async Task LocateRequests_WaitForThePage_OrGoStraightToIt()
	{
		FileManagerState state = new();
		await state.RequestLocateAsync( [ "Projects", "Parts" ], "bracket.txt" );
		Assert.Equal( "bracket.txt", state.PendingLocate?.FileName );

		var pending = state.TakePendingLocate();
		Assert.Equal( [ "Projects", "Parts" ], pending?.Segments );
		Assert.Null( state.PendingLocate );

		List<string?> handled = [];
		state.LocateRequested += ( _, file ) => { handled.Add( file ); return Task.CompletedTask; };
		await state.RequestLocateAsync( [ "Library" ], "plate.txt" );
		Assert.Equal( [ "plate.txt" ], handled );
		Assert.Null( state.PendingLocate );
	}

	[Fact]
	public void Reset_ForgetsTheContext()
	{
		FileManagerState state = new()
		{
			Tree = new DirectoryNode( "root", 1 ),
			SelectedPath = @"root\a",
			SelectedEntryNames = [ "x.txt" ],
		};
		state.ExpandedPaths.Add( "root" );
		state.RememberEntries( @"root\a", false, Rows( 1 ) );

		state.Reset();

		Assert.Null( state.Tree );
		Assert.Null( state.SelectedPath );
		Assert.Empty( state.SelectedEntryNames );
		Assert.Empty( state.ExpandedPaths );
		Assert.False( state.TryGetEntries( @"root\a", false, out _ ) );
	}

	[Fact]
	public void DirectoryNode_EnsureLocalPath_AndMarkLocalDeleted_UpdateTreeInPlace()
	{
		DirectoryNode root = new( "root", 1 ) { ExistsLocally = true };
		DirectoryNode remoteSub = new( "Projects", 2 ) { ExistsLocally = false };
		root.Children.Add( remoteSub );

		// Creating a local nested folder under a remote-only folder marks remote as local and adds local child
		Assert.True( root.EnsureLocalPath( [ "Projects", "NewSub" ] ) );
		Assert.True( remoteSub.ExistsLocally );
		DirectoryNode? localSub = remoteSub.FindChild( "NewSub" );
		Assert.NotNull( localSub );
		Assert.False( localSub!.IsRemote );
		Assert.True( localSub.ExistsLocally );

		// Deleting the local-only folder removes it completely while keeping the remote parent
		Assert.True( root.MarkLocalDeleted( [ "Projects", "NewSub" ] ) );
		Assert.Null( remoteSub.FindChild( "NewSub" ) );
		Assert.True( remoteSub.ExistsLocally );

		// Deleting the local copy of the remote folder keeps the remote node but clears ExistsLocally
		Assert.True( root.MarkLocalDeleted( [ "Projects" ] ) );
		Assert.NotNull( root.FindChild( "Projects" ) );
		Assert.False( remoteSub.ExistsLocally );
	}

	[Fact]
	public void SavedGraph_PersistsAcrossNavigation_InvalidatesCachedGraphOnMarkStale_AndClearsOnReset()
	{
		FileManagerState state = new();
		DependencyGraph graph = new(
			[ 10 ],
			[ new GraphNode( 10, "arm.sldasm", "sldasm", 1024, "", 100, false, false, @"root\Projects\arm.sldasm" ) ],
			[],
			false );
		state.SavedGraph = new GraphViewSnapshot(
			GraphDirection.Both,
			[ 10 ],
			[ 20 ],
			@"root\Projects",
			graph );

		Assert.NotNull( state.SavedGraph );
		Assert.Equal( GraphDirection.Both, state.SavedGraph!.Direction );
		Assert.Equal( [ 10 ], state.SavedGraph.Roots );
		Assert.Equal( [ 20 ], state.SavedGraph.PathTargets );
		Assert.Equal( @"root\Projects", state.SavedGraph.SelectedFolderPath );
		Assert.Same( graph, state.SavedGraph.Graph );

		state.MarkStale( FileManagerRefresh.Entries );
		Assert.NotNull( state.SavedGraph );
		Assert.Null( state.SavedGraph!.Graph );
		Assert.Equal( GraphDirection.Both, state.SavedGraph.Direction );
		Assert.Equal( [ 10 ], state.SavedGraph.Roots );
		Assert.Equal( [ 20 ], state.SavedGraph.PathTargets );
		Assert.Equal( @"root\Projects", state.SavedGraph.SelectedFolderPath );

		state.Reset();
		Assert.Null( state.SavedGraph );
	}

	[Fact]
	public async Task RequestLocateAsync_PendingWhenUnsubscribed_PreservesNotifyOnFailureFlag()
	{
		FileManagerState state = new();

		await state.RequestLocateAsync( [ "No", "Such", "Folder" ], "missing.txt", notifyOnFailure: false );

		var pending = state.TakePendingLocateWithOptions();
		Assert.NotNull( pending );
		Assert.Equal( [ "No", "Such", "Folder" ], pending!.Value.Segments );
		Assert.Equal( "missing.txt", pending.Value.FileName );
		Assert.False( pending.Value.NotifyOnFailure );
		Assert.Null( state.TakePendingLocateWithOptions() );
	}

	[Fact]
	public async Task RequestLocateAsync_WhenSubscribed_ForwardsNotifyOnFailureFlag()
	{
		FileManagerState state = new();
		(IReadOnlyList<string> Segments, string? FileName, bool NotifyOnFailure)? received = null;
		state.LocateWithOptionsRequested += ( segments, fileName, notify ) =>
		{
			received = ( segments, fileName, notify );
			return Task.CompletedTask;
		};

		await state.RequestLocateAsync( [ "Projects" ], "part.txt", notifyOnFailure: false );

		Assert.NotNull( received );
		Assert.Equal( [ "Projects" ], received!.Value.Segments );
		Assert.Equal( "part.txt", received.Value.FileName );
		Assert.False( received.Value.NotifyOnFailure );
	}

	[Fact]
	public void GraphViewSnapshot_DefensivelyCopiesInputs()
	{
		List<int> roots = [ 10, 20 ];
		List<int> targets = [ 30, 40 ];
		GraphViewSnapshot snapshot = new( GraphDirection.Both, roots, targets, @"root\Projects", null );

		roots.Add( 999 );
		targets.Clear();

		Assert.Equal( [ 10, 20 ], snapshot.Roots );
		Assert.Equal( [ 30, 40 ], snapshot.PathTargets );
		Assert.False( snapshot.Roots is int[] );
		Assert.False( snapshot.PathTargets is List<int> );

		GraphViewSnapshot cloned = snapshot with { Graph = null };
		Assert.Equal( [ 10, 20 ], cloned.Roots );
		Assert.Equal( [ 30, 40 ], cloned.PathTargets );
	}

	[Fact]
	public async Task PendingLocate_ConcurrentRequestAndTake_IsAtomicAndNeverTears()
	{
		FileManagerState state = new();
		const int trials = 10_000;
		int tornCount = 0;
		int doubleTakeCount = 0;

		for( int i = 0; i < trials; i++ )
		{
			string expectedFile = ( i & 1 ) == 0 ? "even.txt" : "odd.txt";
			bool expectedNotify = ( i & 1 ) == 0;
			string[] segments = ( i & 1 ) == 0 ? [ "Even" ] : [ "Odd", "Sub" ];

			Task reqTask = Task.Run( () => state.RequestLocateAsync( segments, expectedFile, expectedNotify ) );
			Task<(IReadOnlyList<string> Segments, string? FileName, bool NotifyOnFailure)?> take1 = Task.Run( state.TakePendingLocateWithOptions );
			Task<(IReadOnlyList<string> Segments, string? FileName, bool NotifyOnFailure)?> take2 = Task.Run( state.TakePendingLocateWithOptions );
			await Task.WhenAll( reqTask, take1, take2 );

			var r1 = await take1;
			var r2 = await take2;
			if( r1 is not null && r2 is not null )
				doubleTakeCount++;

			foreach( var r in new[] { r1, r2 } )
			{
				if( r is null )
					continue;
				bool validEven = r.Value.FileName == "even.txt" && r.Value.NotifyOnFailure && r.Value.Segments.Count == 1;
				bool validOdd = r.Value.FileName == "odd.txt" && !r.Value.NotifyOnFailure && r.Value.Segments.Count == 2;
				if( !validEven && !validOdd )
					tornCount++;
			}
			state.TakePendingLocateWithOptions();
		}

		Assert.Equal( 0, tornCount );
		Assert.Equal( 0, doubleTakeCount );
	}

	[Fact]
	public void StaleVersion_IncrementsMonotonicallyOnMarkStale_AndSurvivesReset()
	{
		FileManagerState state = new();
		int v0 = state.StaleVersion;

		state.MarkStale( FileManagerRefresh.None );
		Assert.Equal( v0, state.StaleVersion );

		state.MarkStale( FileManagerRefresh.Entries );
		int v1 = state.StaleVersion;
		Assert.True( v1 > v0 );

		state.RememberEntries( @"root\a", false, Rows( 1 ) );
		Assert.Equal( v1, state.StaleVersion );

		state.MarkStale( FileManagerRefresh.Tree );
		int v2 = state.StaleVersion;
		Assert.True( v2 > v1 );

		state.TreeRefreshed( new DirectoryNode( "root", 1 ) );
		Assert.Equal( v2, state.StaleVersion );

		state.MarkStale( FileManagerRefresh.All );
		int v3 = state.StaleVersion;
		Assert.True( v3 > v2 );

		state.Reset();
		Assert.Equal( v3, state.StaleVersion );

		state.MarkStale( FileManagerRefresh.Entries );
		Assert.True( state.StaleVersion > v3 );
	}
}
