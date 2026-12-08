using HackPDM.Tests.Characterization;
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
		try
		{
			HackDefaults.Instance.PwaPathAbsolute = other;
			Assert.Equal( "Second", HackDefaults.Instance.PwaPathRelative );
			Assert.Equal( Path.Combine( other, "sub" ), PwaPaths.ToAbsolute( @"Second\sub" ) );
		}
		finally
		{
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

		var (success, files, broken) = await DependencyScanner.GetFileWithDependenciesAsync( new HackFile( path ) );
		Assert.False( success );
		Assert.Empty( files );
		Assert.Contains( broken, b => b.Reason == HackResult.CorruptDepFile );
	}

	[Fact]
	public async Task LocalFileWriter_RefusesDirectorySymlinkEscape()
	{
		using SymlinkVaultScope scope = new( "symlink-write" );
		string existingOutsideFile = Path.Combine( scope.Outside, "existing_secret.txt" );
		File.WriteAllText( existingOutsideFile, "DO_NOT_OVERWRITE" );

		if( !SymlinkVaultScope.TryLinkDirectory( Path.Combine( scope.Vault, "EscapeDir" ), scope.Outside )
			|| !SymlinkVaultScope.TryLinkFile( Path.Combine( scope.Vault, "escape_file.txt" ), existingOutsideFile ) )
			return;

		HackFile escapeDirWrite = new()
		{
			Name = "pwned.txt", DirectoryName = "EscapeDir", FileContents = "PWNED"u8.ToArray(),
		};
		Assert.False( await LocalFileWriter.WriteAsync( escapeDirWrite ) );
		Assert.False( File.Exists( Path.Combine( scope.Outside, "pwned.txt" ) ) );

		HackFile escapeFileWrite = new()
		{
			Name = "escape_file.txt", DirectoryName = "", FileContents = "OVERWRITTEN"u8.ToArray(),
		};
		Assert.False( await LocalFileWriter.WriteAsync( escapeFileWrite ) );
		Assert.Equal( "DO_NOT_OVERWRITE", File.ReadAllText( existingOutsideFile ) );

		string largeSource = Path.Combine( scope.Temp, "payload.bin" );
		File.WriteAllBytes( largeSource, "LARGE_PAYLOAD"u8.ToArray() );
		HackFile largeDirEscape = new() { Name = "pwned_large.bin", DirectoryName = "EscapeDir" };
		Assert.False( await LocalFileWriter.WriteFromFileAsync( largeDirEscape, largeSource ) );
		Assert.False( File.Exists( Path.Combine( scope.Outside, "pwned_large.bin" ) ) );
		Assert.True( File.Exists( largeSource ) );

		HackFile largeFileEscape = new() { Name = "escape_file.txt", DirectoryName = "" };
		Assert.False( await LocalFileWriter.WriteFromFileAsync( largeFileEscape, largeSource ) );
		Assert.Equal( "DO_NOT_OVERWRITE", File.ReadAllText( existingOutsideFile ) );

		HackFile safeFile = new() { Name = "safe.txt", DirectoryName = "Sub", FileContents = "SAFE"u8.ToArray() };
		Assert.True( await LocalFileWriter.WriteAsync( safeFile ) );
		Assert.Equal( "SAFE", File.ReadAllText( Path.Combine( scope.Vault, "Sub", "safe.txt" ) ) );
	}

	[Fact]
	public void PwaPaths_IsInside_RejectsSymlinkOutsideVault()
	{
		using SymlinkVaultScope scope = new( "symlink-path", vaultSubPath: "real_parent/vault" );
		string realParent = Path.Combine( scope.Root, "real_parent" );
		string linkParent = Path.Combine( scope.Root, "link_parent" );
		string outsideSecret = Path.Combine( scope.Outside, "secret.txt" );
		string dirLink = Path.Combine( scope.Vault, "EscapeDir" );
		string fileLink = Path.Combine( scope.Vault, "leak.txt" );
		string readOnlyVaultFile = Path.Combine( scope.Vault, "normal_ro.txt" );

		File.WriteAllText( outsideSecret, "TOP_SECRET_DATA" );
		File.WriteAllText( readOnlyVaultFile, "NORMAL_READONLY" );
		File.SetAttributes( readOnlyVaultFile, File.GetAttributes( readOnlyVaultFile ) | FileAttributes.ReadOnly );

		if( !SymlinkVaultScope.TryLinkDirectory( linkParent, realParent )
			|| !SymlinkVaultScope.TryLinkDirectory( dirLink, scope.Outside )
			|| !SymlinkVaultScope.TryLinkFile( fileLink, outsideSecret ) )
			return;

		Assert.False( PwaPaths.IsInside( dirLink ) );
		Assert.False( PwaPaths.IsInside( Path.Combine( dirLink, "secret.txt" ) ) );
		Assert.False( PwaPaths.IsInside( Path.Combine( dirLink, "does_not_exist.txt" ) ) );
		Assert.False( PwaPaths.IsInside( fileLink ) );
		Assert.Null( PwaPaths.ToServerName( fileLink ) );
		Assert.Null( PwaPaths.ToServerDirectory( dirLink ) );
		Assert.Null( HackFile.GetFromPath( fileLink ) );
		Assert.Null( HackFile.GetFromPath( Path.Combine( dirLink, "secret.txt" ) ) );

		Assert.True( PwaPaths.IsInside( readOnlyVaultFile ) );
		HackFile? roHack = HackFile.GetFromPath( readOnlyVaultFile );
		Assert.NotNull( roHack?.Checksum );

		string linkedVault = Path.Combine( linkParent, "vault" );
		HackDefaults.Instance.PwaPathAbsolute = linkedVault;
		Assert.True( PwaPaths.IsInside( Path.Combine( linkedVault, "normal_ro.txt" ) ) );
		Assert.False( PwaPaths.IsInside( Path.Combine( linkedVault, "leak.txt" ) ) );
		Assert.False( PwaPaths.IsInside( Path.Combine( linkedVault, "EscapeDir", "new.txt" ) ) );
	}

	[Fact]
	public async Task VersionFileService_And_EntryFileService_RefuseDirectorySymlinkEscape()
	{
		using SymlinkVaultScope scope = new( "ver-symlink" );
		string escapeDirLink = Path.Combine( scope.Vault, "EscapeDir" );
		string outsideSecret = Path.Combine( scope.Outside, "secret.txt" );
		File.WriteAllText( outsideSecret, "TOP_SECRET_DATA" );
		if( !SymlinkVaultScope.TryLinkDirectory( escapeDirLink, scope.Outside ) )
			return;

		HpVersion symlinkWcn = new()
		{
			id = 1, name = "pwned.txt", windows_complete_name = @"root\EscapeDir\pwned.txt",
			WinPathway = "EscapeDir", file_contents = "OVERWRITTEN"u8.ToArray(),
		};
		Assert.Null( symlinkWcn.LocalDirectory() );
		Assert.False( await symlinkWcn.DownloadFileAsync() );
		Assert.False( await symlinkWcn.DownloadFileAsync( escapeDirLink ) );
		Assert.False( File.Exists( Path.Combine( scope.Outside, "pwned.txt" ) ) );

		HpVersion nullWcn = new()
		{
			id = 2, name = "pwned2.txt", windows_complete_name = null,
			WinPathway = "EscapeDir", file_contents = "OVERWRITTEN"u8.ToArray(),
		};
		Assert.Null( nullWcn.LocalDirectory() );
		Assert.False( await nullWcn.DownloadFileAsync() );
		Assert.False( File.Exists( Path.Combine( scope.Outside, "pwned2.txt" ) ) );

		HpVersion normalVer = new()
		{
			id = 3, name = "direct.txt", windows_complete_name = @"root\Sub\direct.txt",
			file_contents = "DIRECT"u8.ToArray(),
		};
		Assert.False( await normalVer.DownloadFileAsync( scope.Outside ) );
		Assert.False( File.Exists( Path.Combine( scope.Outside, "direct.txt" ) ) );

		EntryFileService entryFiles = new();
		string stagedTempFile = Path.Combine( scope.Temp, "pwned_move.txt" );
		File.WriteAllText( stagedTempFile, "MOVE_ESCAPE" );
		HpVersion moveTarget = new() { id = 4, name = "pwned_move.txt", windows_complete_name = null, WinPathway = escapeDirLink };
		VersionMovePlan evilPlan = new(
			new FileInfo( stagedTempFile ),
			new FileInfo( Path.Combine( escapeDirLink, "pwned_move.txt" ) ),
			ToTemp: false );
		await entryFiles.ExecuteMoveAsync( moveTarget, evilPlan );
		Assert.False( File.Exists( Path.Combine( scope.Outside, "pwned_move.txt" ) ) );
		Assert.True( File.Exists( stagedTempFile ) );

		await using MockOdooServer server = new( call => call.Is( HpVersion.ModelName, "read" )
			? new object[] { OdooRows.Version( 901, "pwned.txt", "hello"u8.ToArray(), wcn: @"root\EscapeDir\pwned.txt" ) }
			: Array.Empty<object>() );
		string? prevUrl = OdooDefaults.Instance.OdooUrl;
		string? prevAddr = OdooDefaults.Instance.OdooAddress;
		OdooDefaults.Instance.OdooUrl = server.BaseUrl;
		OdooDefaults.Instance.OdooAddress = server.BaseUrl;
		try
		{
			Assert.Null( await entryFiles.GetVersionAsync( 901 ) );
		}
		finally
		{
			OdooDefaults.Instance.OdooUrl = prevUrl;
			OdooDefaults.Instance.OdooAddress = prevAddr;
		}

		HpVersion filterTarget = new()
		{
			id = 5, name = "secret.txt", windows_complete_name = null, WinPathway = "EscapeDir",
			checksum = TestKit.Sha1File( outsideSecret ), file_size = 15,
		};
		OpDownload.DownloadSummary summary = new();
		Assert.Empty( await OpDownload.FilterVersionsToDownloadAsync( [ filterTarget ], CancellationToken.None, summary ) );
		Assert.Contains( 5, summary.FailedIds );
		Assert.NotEmpty( summary.Failed );
	}

	[Fact]
	public void ResolveLocalDirectory_ReturnsNullOrRefusesSymlink()
	{
		using SymlinkVaultScope scope = new( "resolve-dir" );
		string realSub = Directory.CreateDirectory( Path.Combine( scope.Vault, "RealSub" ) ).FullName;
		if( !SymlinkVaultScope.TryLinkDirectory( Path.Combine( scope.Vault, "EscapeDir" ), scope.Outside ) )
			return;

		EntryFileService service = new();
		Assert.Null( service.ResolveLocalDirectory( null ) );
		Assert.Null( service.ResolveLocalDirectory( @"root\EscapeDir" ) );
		Assert.Null( service.ResolveLocalDirectory( "root / EscapeDir" ) );
		Assert.Null( service.ResolveLocalDirectory( @"root\..\outside" ) );
		Assert.Equal( scope.Vault, service.ResolveLocalDirectory( "root" ) );
		Assert.Equal( realSub, service.ResolveLocalDirectory( @"root\RealSub" ) );
	}

	[Fact]
	public void PwaPaths_IsInside_RejectsDotDotThroughSymlink()
	{
		using SymlinkVaultScope scope = new( "dotdot-symlink" );
		Directory.CreateDirectory( Path.Combine( scope.Vault, "RealSub" ) );
		string outsideSub = Directory.CreateDirectory( Path.Combine( scope.Outside, "sub" ) ).FullName;
		File.WriteAllText( Path.Combine( scope.Outside, "secret.txt" ), "TOP_SECRET_DATA" );
		File.WriteAllText( Path.Combine( scope.Vault, "normal.txt" ), "NORMAL" );
		if( !SymlinkVaultScope.TryLinkDirectory( Path.Combine( scope.Vault, "EscapeSub" ), outsideSub ) )
			return;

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
}
