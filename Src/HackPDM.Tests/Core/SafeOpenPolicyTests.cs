namespace HackPDM.Tests.Core;

[Collection( SharedStateCollection.Name )]
public sealed class SafeOpenPolicyTests
{
	[Theory]
	[InlineData( "payload.exe", true )]
	[InlineData( "payload.exe ", true )]
	[InlineData( "payload.exe..", true )]
	[InlineData( "run.sh.. ", true )]
	[InlineData( "launch.desktop", true )]
	[InlineData( "installer.appimage", true )]
	[InlineData( "shortcut.webloc", true )]
	[InlineData( "script.pyw", true )]
	[InlineData( "script.fish", true )]
	[InlineData( "tool.flatpakref", true )]
	[InlineData( "bracket.sldprt", false )]
	[InlineData( "assembly.step", false )]
	[InlineData( "notes.txt", false )]
	public void IsBlockedExtension_BlocksExecutablesAndTrailingSpacesOrDots( string fileName, bool expected )
		=> Assert.Equal( expected, SafeOpenPolicy.IsBlockedExtension( fileName ) );

	[Fact]
	public void CanOpenFile_EnforcesContainmentControlCharsAndUnixExecuteBit()
	{
		using SymlinkVaultScope scope = new( "safe-open" );
		string outsideTxt = scope.WriteOutside( "outside.txt", "nope" );
		string vaultTxt = scope.WriteVault( "readme.txt", "ok" );
		string vaultExe = scope.WriteVault( "evil.sh ", "echo hi" );
		string vaultExecTxt = scope.WriteVault( "exec.txt", "echo hi" );
		string vaultCad = scope.WriteVault( "part.sldprt", "cad" );

		Assert.False( SafeOpenPolicy.CanOpenFile( outsideTxt, out _, out _ ) );
		Assert.False( SafeOpenPolicy.CanOpenFile( Path.Combine( scope.Vault, "bad\n.txt" ), out _, out _ ) );
		Assert.False( SafeOpenPolicy.CanOpenFile( "-flag.txt", out _, out _ ) );
		Assert.False( SafeOpenPolicy.CanOpenFile( vaultExe, out _, out _ ) );
		Assert.True( SafeOpenPolicy.CanOpenFile( vaultTxt, out string normalizedTxt, out _ ) );
		Assert.Equal( Path.GetFullPath( vaultTxt ), normalizedTxt );

		if( !OperatingSystem.IsWindows() )
		{
			UnixFileMode execMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
			File.SetUnixFileMode( vaultExecTxt, execMode );
			File.SetUnixFileMode( vaultCad, execMode );

			Assert.False( SafeOpenPolicy.CanOpenFile( vaultExecTxt, out _, out _ ) );
			Assert.True( SafeOpenPolicy.CanOpenFile( vaultCad, out _, out _ ) );
		}

		Assert.False( SafeOpenPolicy.CanOpenFolder( scope.Outside, out _, out _ ) );
		Assert.True( SafeOpenPolicy.CanOpenFolder( scope.Vault, out _, out _ ) );
	}

	[SymlinkFact]
	public void CanOpenFile_And_CanOpenFolder_RejectSymlinks()
	{
		using SymlinkVaultScope scope = new( "safe-open-sym" );
		string outside = scope.WriteOutside( "secret.txt", "secret" );
		string linkedFile = Path.Combine( scope.Vault, "link.txt" );
		string linkedDir = Path.Combine( scope.Vault, "link-dir" );
		scope.RequireLinkFile( "link.txt", outside );
		scope.RequireLinkDir( "link-dir", scope.Outside );

		Assert.False( SafeOpenPolicy.CanOpenFile( linkedFile, out _, out _ ) );
		Assert.False( SafeOpenPolicy.CanOpenFolder( linkedDir, out _, out _ ) );
	}

	[Fact]
	public async Task EntryFileService_RefusesUnsafePathsAndReturnsResultFailures()
	{
		using SymlinkVaultScope scope = new( "entry-files-sec" );
		string outsideFile = scope.WriteOutside( "keep.txt", "keep" );
		EntryFileService service = new();

		Assert.False( service.OpenFile( outsideFile ) );
		Assert.False( service.OpenFolder( scope.Outside ) );

		IReadOnlyList<string> folderErrors = service.OpenContainingFolders(
			[ new EntryRow { Name = "keep.txt", FullName = outsideFile } ] );
		Assert.NotEmpty( folderErrors );

		IReadOnlyList<string> openErrors = await service.OpenEntriesAsync(
			[ new EntryRow { Name = "keep.txt", FullName = outsideFile, Status = FileStatus.Lo } ],
			EntryOpenMode.Open );
		Assert.NotEmpty( openErrors );

		Assert.Empty( service.FindLocalFiles( scope.Outside, [ new EntryRow { Name = "keep.txt" } ] ) );

		service.DeleteFiles( [ new FileInfo( outsideFile ) ] );
		Assert.True( File.Exists( outsideFile ) );

		HpVersion badName = TestKit.HpVer( 1, "../evil.txt", winPath: "Sub" );
		Assert.False( service.PlanMove( badName, toTemp: true ).Ok );
		Assert.False( ( await service.DownloadVersionAsync( badName, toTemp: true ) ).Ok );

		using CancellationTokenSource cts = new();
		cts.Cancel();
		await Assert.ThrowsAnyAsync<OperationCanceledException>(
			() => service.DownloadVersionAsync( TestKit.HpVer( 2, "part.sldprt", winPath: "Sub" ), toTemp: true, cts.Token ) );

		VersionMovePlan badPlan = new(
			new FileInfo( outsideFile ),
			new FileInfo( Path.Combine( scope.Outside, "dest.txt" ) ),
			ToTemp: false );
		Assert.False( ( await service.ExecuteMoveAsync( TestKit.HpVer( 3, "dest.txt", winPath: "Sub" ), badPlan ) ).Ok );
	}
}
