using HackPDM.Tests.Operations;

namespace HackPDM.Tests.Core;

/// <summary>Working-folder paths and the commit dependency tree when the working folder changes.</summary>
[Collection( SharedStateCollection.Name )]
public class WorkingFolderTests
{
	[Fact]
	public void PwaPathRelative_FollowsTheWorkingFolder()
	{
		using PwaScope scope = new();
		using TempDir otherRoot = new( "other", create: false );
		string other = otherRoot.Combine( "Second" );
		string first = HackDefaults.Instance.PwaPathAbsolute;
		try {
			HackDefaults.Instance.PwaPathAbsolute = other;
			Assert.Equal( "Second", HackDefaults.Instance.PwaPathRelative );
			Assert.Equal( Path.Combine( other, "sub" ), PwaPaths.ToAbsolute( @"Second\sub" ) );
		} finally {
			HackDefaults.Instance.PwaPathAbsolute = first;
		}
	}

	[Fact]
	public void IsInside_IgnoresFoldersThatOnlyStartWithTheWorkingFolderName()
	{
		using PwaScope scope = new();
		Assert.False( PwaPaths.IsInside( Path.Combine( scope.Absolute + "2", "a.txt" ) ) );
		Assert.True( PwaPaths.IsInside( Path.Combine( scope.Absolute, "a.txt" ) ) );
	}

	[Fact]
	public async Task UnreadableSolidWorksFile_BreaksTheTree_InsteadOfLookingLikeItHasNoReferences()
	{
		using PwaScope scope = new( create: true );
		string path = Path.Combine( scope.Absolute, "damaged.SLDASM" );
		File.WriteAllText( path, "not a SolidWorks document" );

		(bool success, List<HackFile> files, List<BrokenDependency> broken) =
			await DependencyScanner.GetFileWithDependenciesAsync( new HackFile( path ) );
		Assert.False( success );
		Assert.Empty( files );
		Assert.Contains( broken, b => b.Reason == HackResult.CorruptDepFile );
	}

	[SymlinkFact]
	public async Task LocalFileWriter_RefusesDirectorySymlinkEscape()
	{
		using SymlinkVaultScope scope = new( "symlink-write" );
		string existingOutsideFile = scope.WriteOutside( "existing_secret.txt", "DO_NOT_OVERWRITE" );
		scope.RequireLinkDir( "EscapeDir", scope.Outside );
		scope.RequireLinkFile( "escape_file.txt", existingOutsideFile );

		Assert.False( await LocalFileWriter.WriteAsync( TestKit.StubFile( "pwned.txt", "EscapeDir", "PWNED" ) ) );
		Assert.False( File.Exists( Path.Combine( scope.Outside, "pwned.txt" ) ) );

		Assert.False( await LocalFileWriter.WriteAsync( TestKit.StubFile( "escape_file.txt", "", "OVERWRITTEN" ) ) );
		Assert.Equal( "DO_NOT_OVERWRITE", File.ReadAllText( existingOutsideFile ) );

		string largeSource = Path.Combine( scope.Temp, "payload.bin" );
		File.WriteAllBytes( largeSource, "LARGE_PAYLOAD"u8.ToArray() );
		Assert.False( await LocalFileWriter.WriteFromFileAsync(
			TestKit.StubFile( "pwned_large.bin", "EscapeDir" ), largeSource ) );
		Assert.False( File.Exists( Path.Combine( scope.Outside, "pwned_large.bin" ) ) );
		Assert.True( File.Exists( largeSource ) );

		Assert.False( await LocalFileWriter.WriteFromFileAsync( TestKit.StubFile( "escape_file.txt", "" ), largeSource ) );
		Assert.Equal( "DO_NOT_OVERWRITE", File.ReadAllText( existingOutsideFile ) );

		Assert.True( await LocalFileWriter.WriteAsync( TestKit.StubFile( "safe.txt", "Sub", "SAFE" ) ) );
		Assert.Equal( "SAFE", File.ReadAllText( Path.Combine( scope.Vault, "Sub", "safe.txt" ) ) );
	}

	[SymlinkFact]
	public void PwaPaths_IsInside_RejectsSymlinkOutsideVault()
	{
		using SymlinkVaultScope scope = new( "symlink-path", vaultSubPath: "real_parent/vault" );
		string realParent = Path.Combine( scope.Root, "real_parent" );
		string linkParent = Path.Combine( scope.Root, "link_parent" );
		string outsideSecret = scope.WriteOutside( "secret.txt", "TOP_SECRET_DATA" );
		string dirLink = Path.Combine( scope.Vault, "EscapeDir" );
		string fileLink = Path.Combine( scope.Vault, "leak.txt" );
		string readOnlyVaultFile = scope.WriteVault( "normal_ro.txt", "NORMAL_READONLY" );
		File.SetAttributes( readOnlyVaultFile, File.GetAttributes( readOnlyVaultFile ) | FileAttributes.ReadOnly );

		SymlinkVaultScope.RequireDirectoryLink( linkParent, realParent );
		scope.RequireLinkDir( "EscapeDir", scope.Outside );
		scope.RequireLinkFile( "leak.txt", outsideSecret );

		string[] blocked =
			[ dirLink, Path.Combine( dirLink, "secret.txt" ), Path.Combine( dirLink, "does_not_exist.txt" ), fileLink ];
		Assert.All( blocked, p => Assert.False( PwaPaths.IsInside( p ) ) );
		Assert.Null( PwaPaths.ToServerName( fileLink ) );
		Assert.Null( PwaPaths.ToServerDirectory( dirLink ) );
		Assert.Null( HackFile.GetFromPath( fileLink ) );
		Assert.Null( HackFile.GetFromPath( Path.Combine( dirLink, "secret.txt" ) ) );
		Assert.True( PwaPaths.IsInside( readOnlyVaultFile ) );
		Assert.NotNull( HackFile.GetFromPath( readOnlyVaultFile )?.Checksum );

		string linkedVault = Path.Combine( linkParent, "vault" );
		HackDefaults.Instance.PwaPathAbsolute = linkedVault;
		Assert.True( PwaPaths.IsInside( Path.Combine( linkedVault, "normal_ro.txt" ) ) );
		Assert.False( PwaPaths.IsInside( Path.Combine( linkedVault, "leak.txt" ) ) );
		Assert.False( PwaPaths.IsInside( Path.Combine( linkedVault, "EscapeDir", "new.txt" ) ) );
	}

	[SymlinkFact]
	public async Task VersionFileService_And_EntryFileService_RefuseDirectorySymlinkEscape()
	{
		using SymlinkVaultScope scope = new( "ver-symlink" );
		string escapeDirLink = Path.Combine( scope.Vault, "EscapeDir" );
		string outsideSecret = scope.WriteOutside( "secret.txt", "TOP_SECRET_DATA" );
		scope.RequireLinkDir( "EscapeDir", scope.Outside );

		async Task AssertRefusedAsync( HpVersion v, string outsideName, string? explicitDir = null )
		{
			Assert.Null( v.LocalDirectory() );
			Assert.False( await v.DownloadFileAsync() );
			if( explicitDir is not null ) {
				Assert.False( await v.DownloadFileAsync( explicitDir ) );
			}
			Assert.False( File.Exists( Path.Combine( scope.Outside, outsideName ) ) );
		}

		byte[] over = "OVERWRITTEN"u8.ToArray();
		await AssertRefusedAsync(
			TestKit.HpVer( 1, "pwned.txt", over, winPath: "EscapeDir", wcn: @"root\EscapeDir\pwned.txt", inline: true ),
			"pwned.txt", escapeDirLink );
		await AssertRefusedAsync(
			TestKit.HpVer( 2, "pwned2.txt", over, winPath: "EscapeDir", inline: true ),
			"pwned2.txt" );

		HpVersion normalVer = TestKit.HpVer( 3, "direct.txt", "DIRECT"u8.ToArray(), wcn: @"root\Sub\direct.txt", inline: true );
		Assert.False( await normalVer.DownloadFileAsync( scope.Outside ) );
		Assert.False( File.Exists( Path.Combine( scope.Outside, "direct.txt" ) ) );

		EntryFileService entryFiles = new();
		string stagedTempFile = Path.Combine( scope.Temp, "pwned_move.txt" );
		File.WriteAllText( stagedTempFile, "MOVE_ESCAPE" );
		HpVersion moveTarget = TestKit.HpVer( 4, "pwned_move.txt", winPath: escapeDirLink );
		VersionMovePlan evilPlan = new(
			new FileInfo( stagedTempFile ), new FileInfo( Path.Combine( escapeDirLink, "pwned_move.txt" ) ), ToTemp: false );
		Assert.False( ( await entryFiles.ExecuteMoveAsync( moveTarget, evilPlan ) ).Ok );
		Assert.False( File.Exists( Path.Combine( scope.Outside, "pwned_move.txt" ) ) );
		Assert.True( File.Exists( stagedTempFile ) );

		await using MockOdooServer server = OdooMock.Create()
			.OnRows( HpVersion.ModelName, "read",
				OdooRows.Version( 901, "pwned.txt", "hello"u8.ToArray(), wcn: @"root\EscapeDir\pwned.txt" ) )
			.Server();
		string? prevUrl = OdooDefaults.Instance.OdooUrl;
		string? prevAddr = OdooDefaults.Instance.OdooAddress;
		OdooDefaults.Instance.OdooUrl = server.BaseUrl;
		OdooDefaults.Instance.OdooAddress = server.BaseUrl;
		try {
			Assert.Null( await entryFiles.GetVersionAsync( 901 ) );
		} finally {
			OdooDefaults.Instance.OdooUrl = prevUrl;
			OdooDefaults.Instance.OdooAddress = prevAddr;
		}

		HpVersion filterTarget = TestKit.HpVer(
			5, "secret.txt", checksum: TestKit.Sha1File( outsideSecret ), size: 15, winPath: "EscapeDir" );
		OpDownload.DownloadSummary summary = new();
		Assert.Empty( await OpDownload.FilterVersionsToDownloadAsync( [ filterTarget ], CancellationToken.None, summary ) );
		Assert.Contains( 5, summary.FailedIds );
		Assert.NotEmpty( summary.Failed );
	}

	[SymlinkFact]
	public void ResolveLocalDirectory_ReturnsNullOrRefusesSymlink()
	{
		using SymlinkVaultScope scope = new( "resolve-dir" );
		string realSub = Directory.CreateDirectory( Path.Combine( scope.Vault, "RealSub" ) ).FullName;
		scope.RequireLinkDir( "EscapeDir", scope.Outside );

		EntryFileService service = new();
		Assert.All( new string?[] { null, @"root\EscapeDir", "root / EscapeDir", @"root\..\outside" },
			p => Assert.Null( service.ResolveLocalDirectory( p ) ) );
		Assert.Equal( scope.Vault, service.ResolveLocalDirectory( "root" ) );
		Assert.Equal( realSub, service.ResolveLocalDirectory( @"root\RealSub" ) );
	}

	[SymlinkFact]
	public void PwaPaths_IsInside_RejectsDotDotThroughSymlink()
	{
		using SymlinkVaultScope scope = new( "dotdot-symlink" );
		Directory.CreateDirectory( Path.Combine( scope.Vault, "RealSub" ) );
		string outsideSub = Directory.CreateDirectory( Path.Combine( scope.Outside, "sub" ) ).FullName;
		scope.WriteOutside( "secret.txt", "TOP_SECRET_DATA" );
		scope.WriteVault( "normal.txt", "NORMAL" );
		scope.RequireLinkDir( "EscapeSub", outsideSub );

		string dotDotSecret = Path.Combine( scope.Vault, "EscapeSub", "..", "secret.txt" );
		string dotDotDir = Path.Combine( scope.Vault, "EscapeSub", ".." );
		Assert.False( PwaPaths.IsInside( dotDotSecret ) );
		Assert.False( PwaPaths.IsInside( dotDotDir ) );
		Assert.False( PwaPaths.IsInsideDirectory( dotDotSecret, scope.Vault ) );
		Assert.False( PwaPaths.IsInsideDirectory( dotDotDir, scope.Vault, allowRoot: true ) );
		Assert.Null( PwaPaths.ToServerName( dotDotSecret ) );

		string safeNormal = Path.Combine( scope.Vault, "RealSub", "..", "normal.txt" );
		Assert.True( PwaPaths.IsInside( safeNormal ) );
		Assert.True( PwaPaths.IsInsideDirectory( safeNormal, scope.Vault ) );
	}

	[Fact]
	public void PwaPaths_Segments_HandlesMixedSeparators()
	{
		using PwaScope scope = new();
		Assert.Equal( [ "a", "b" ], PwaPaths.Segments( @"root / a\b" ) );
		Assert.Equal( [ "a", "b", "c" ], PwaPaths.Segments( @"root / a\b/c" ) );
		Assert.Equal( [ "Sub", "Folder With Spaces", "part.txt" ], PwaPaths.Segments( @"root / Sub / Folder With Spaces\part.txt" ) );
		Assert.Equal( [ "a", "b" ], PwaPaths.SegmentsBelowRoot( @"root / a\b" ) );
		Assert.True( PwaPaths.ContainsTraversalSegment( @"root / ..\outside" ) );
		Assert.True( PwaPaths.ContainsTraversalSegment( @"root / sub/..\../outside" ) );
		Assert.Equal( Path.Combine( "a", "b" ), PwaPaths.ToRelative( @"root / a\b" ) );
		Assert.True( PwaPaths.SameTreePath( @"root / a\b", @"root\a\b" ) );
	}

	[SymlinkFact]
	public void PwaPaths_ResolveInsideRoot_RejectsTraversalBeforeGetFullPath()
	{
		using SymlinkVaultScope scope = new( "resolve-root" );
		Directory.CreateDirectory( Path.Combine( scope.Vault, "RealSub" ) );
		string outsideSub = Directory.CreateDirectory( Path.Combine( scope.Outside, "sub" ) ).FullName;
		scope.WriteVault( "normal.txt", "NORMAL" );
		scope.RequireLinkDir( "EscapeSub", outsideSub );

		Assert.Null( PwaPaths.ResolveInsideRoot( scope.Vault, "EscapeSub/../normal.txt", allowRoot: false ) );
		Assert.Null( PwaPaths.ResolveInsideRoot( scope.Vault, @"EscapeSub\..\normal.txt", allowRoot: false ) );
		Assert.Null( PwaPaths.ResolveInsideRoot( scope.Vault, "RealSub/../normal.txt", allowRoot: false ) );
		Assert.Equal( Path.Combine( scope.Vault, "normal.txt" ), PwaPaths.ResolveInsideRoot( scope.Vault, "normal.txt", allowRoot: false ) );
	}

	[Fact]
	public void PwaPaths_ResolveVaultFilePath_NormalizesAndBlocksEscapesAcrossPlatforms()
	{
		using TempDir root = new( "vault-file" );
		string vaultDir = Directory.CreateDirectory( Path.Combine( root.Path, "vault" ) ).FullName;
		string subDir = Directory.CreateDirectory( Path.Combine( vaultDir, "Sub", "Dir" ) ).FullName;
		string existingPart = Path.Combine( subDir, "Part.txt" );
		File.WriteAllText( existingPart, "PART" );

		string previousVault = HackDefaults.Instance.PwaPathAbsolute;
		try
		{
			HackDefaults.Instance.PwaPathAbsolute = "";
			Assert.Null( PwaPaths.ResolveVaultFilePath( "Sub", "Part.txt" ) );

			HackDefaults.Instance.PwaPathAbsolute = vaultDir;
			Assert.Equal( existingPart, PwaPaths.ResolveVaultFilePath( @"Sub\Dir", "Part.txt" ) );
			Assert.Equal( existingPart, PwaPaths.ResolveVaultFilePath( "Sub/Dir", "Part.txt" ) );
			Assert.Equal( existingPart, PwaPaths.ResolveVaultFilePath( "root / Sub / Dir", "Part.txt" ) );
			Assert.Equal( existingPart, PwaPaths.ResolveVaultFilePath( @"root\sub\dir", "part.txt" ) );
			Assert.Equal( Path.Combine( vaultDir, "top.txt" ), PwaPaths.ResolveVaultFilePath( null, "top.txt" ) );
			Assert.Equal( Path.Combine( vaultDir, "top.txt" ), PwaPaths.ResolveVaultFilePath( "", "top.txt" ) );

			Assert.Null( PwaPaths.ResolveVaultFilePath( @"C:\Windows", "win.ini" ) );
			Assert.Null( PwaPaths.ResolveVaultFilePath( "C:/Windows", "win.ini" ) );
			Assert.Null( PwaPaths.ResolveVaultFilePath( "C:Windows", "win.ini" ) );
			Assert.Null( PwaPaths.ResolveVaultFilePath( @"\\srv\share", "file.txt" ) );
			Assert.Null( PwaPaths.ResolveVaultFilePath( "//srv/share", "file.txt" ) );
			Assert.Null( PwaPaths.ResolveVaultFilePath( @" \\srv\share", "file.txt" ) );
			Assert.Null( PwaPaths.ResolveVaultFilePath( "../", "file.txt" ) );
			Assert.Null( PwaPaths.ResolveVaultFilePath( @"Sub\..\Outside", "file.txt" ) );
			Assert.Null( PwaPaths.ResolveVaultFilePath( "root / .. / outside", "file.txt" ) );
			Assert.Null( PwaPaths.ResolveVaultFilePath( "/etc", "passwd" ) );
			Assert.Null( PwaPaths.ResolveVaultFilePath( @"\Windows", "win.ini" ) );

			Assert.Null( PwaPaths.ResolveVaultFilePath( "Sub", null ) );
			Assert.Null( PwaPaths.ResolveVaultFilePath( "Sub", "" ) );
			Assert.Null( PwaPaths.ResolveVaultFilePath( "Sub", "../x.txt" ) );
			Assert.Null( PwaPaths.ResolveVaultFilePath( "Sub", "/etc/passwd" ) );
			Assert.Null( PwaPaths.ResolveVaultFilePath( "Sub", @"a\b.txt" ) );
		}
		finally
		{
			HackDefaults.Instance.PwaPathAbsolute = previousVault;
		}
	}

	[SymlinkFact]
	public void PwaPaths_ResolveVaultFilePath_And_ClearReadOnlyIfPresent_RejectSymlinks()
	{
		using SymlinkVaultScope scope = new( "vault-file-sym" );
		string outsideSecret = scope.WriteOutside( "secret.txt", "KEEP_READONLY" );
		File.SetAttributes( outsideSecret, File.GetAttributes( outsideSecret ) | FileAttributes.ReadOnly );
		scope.RequireLinkDir( "EscapeDir", scope.Outside );
		scope.RequireLinkFile( "link.txt", outsideSecret );

		Assert.Null( PwaPaths.ResolveVaultFilePath( "EscapeDir", "secret.txt" ) );
		Assert.Null( PwaPaths.ResolveVaultFilePath( "", "link.txt" ) );

		FileOps.ClearReadOnlyIfPresent( Path.Combine( scope.Vault, "link.txt" ) );
		Assert.True( ( File.GetAttributes( outsideSecret ) & FileAttributes.ReadOnly ) != 0 );
	}
}