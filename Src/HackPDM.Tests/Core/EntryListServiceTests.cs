using HackPDM.Tests.Characterization;

namespace HackPDM.Tests.Core;

[Collection( SharedStateCollection.Name )]
public class EntryListServiceTests
{
	[Fact]
	public async Task LoadAsync_LocalOnlyDirectory_ListsAllFilesAndPrePopulatesLocalFile()
	{
		using PwaScope scope = new( create: true );
		string sub = Directory.CreateDirectory( Path.Combine( scope.Absolute, "LocalFolder" ) ).FullName;
		File.WriteAllText( Path.Combine( sub, "part.txt" ), "abc" );
		File.WriteAllText( Path.Combine( sub, ".hidden.txt" ), "hidden" );

		EntryListResult result = await new QueryEntryList().LoadAsync(
			null, @"root\LocalFolder", false, false, null, CancellationToken.None );

		Assert.Equal( 0, result.RemoteCount );
		Assert.Equal( 2, result.LocalOnlyCount );
		Assert.Equal( 0, result.LocalAndRemoteCount );
		Assert.Equal( [ ".hidden.txt", "part.txt" ], result.Rows.Select( r => r.Name ?? string.Empty ).Order( StringComparer.Ordinal ).ToArray() );
		Assert.All( result.Rows, row => Assert.True( row.LocalFile?.Exists is true ) );
	}

	[Fact]
	public async Task LoadAsync_WhenCancelled_ThrowsOperationCanceledException()
	{
		using PwaScope scope = new( create: true );
		using CancellationTokenSource cts = new();
		await cts.CancelAsync();

		await Assert.ThrowsAnyAsync<OperationCanceledException>( () =>
			new QueryEntryList().LoadAsync( null, "root", false, false, null, cts.Token ) );
	}
}
