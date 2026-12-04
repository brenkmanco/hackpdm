using System.Security.Cryptography;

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
		using var scope = new PwaScope();
		string other = Path.Combine( Path.GetTempPath(), $"hackpdm-other-{Guid.NewGuid():N}", "Second" );
		string first = HackDefaults.Instance.PwaPathAbsolute;
		try
		{
			// the name was worked out once and kept, so it went on naming the first folder
			HackDefaults.Instance.PwaPathAbsolute = other;
			Assert.Equal( "Second", HackDefaults.Instance.PwaPathRelative );
			// the working folder's name stands for root in server paths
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
		using var scope = new PwaScope();
		Assert.False( PwaPaths.IsInside( Path.Combine( scope.Absolute + "2", "a.txt" ) ) );
		Assert.True( PwaPaths.IsInside( Path.Combine( scope.Absolute, "a.txt" ) ) );
	}

	[Fact]
	public async Task UnreadableSolidWorksFile_BreaksTheTree_InsteadOfLookingLikeItHasNoReferences()
	{
		using var scope = new PwaScope( create: true );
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
		string testRoot = Path.Combine( Path.GetTempPath(), $"hackpdm-symlink-write-{Guid.NewGuid():N}" );
		string vaultDir = Path.Combine( testRoot, "vault" );
		string outsideDir = Path.Combine( testRoot, "outside" );
		string escapeDirLink = Path.Combine( vaultDir, "EscapeDir" );
		string existingOutsideFile = Path.Combine( outsideDir, "existing_secret.txt" );
		string fileLink = Path.Combine( vaultDir, "escape_file.txt" );
		string sourceStagingDir = Path.Combine( testRoot, "staging" );
		Directory.CreateDirectory( vaultDir );
		Directory.CreateDirectory( outsideDir );
		Directory.CreateDirectory( sourceStagingDir );
		File.WriteAllText( existingOutsideFile, "DO_NOT_OVERWRITE" );

		string previousVault = HackDefaults.Instance.PwaPathAbsolute;
		try
		{
			try
			{
				Directory.CreateSymbolicLink( escapeDirLink, outsideDir );
				File.CreateSymbolicLink( fileLink, existingOutsideFile );
			}
			catch
			{
				// Windows without Developer Mode / symlink privilege
				return;
			}

			HackDefaults.Instance.PwaPathAbsolute = vaultDir;

			HackFile bytesIntoDirLink = new()
			{
				Name = "pwned.txt",
				DirectoryName = "EscapeDir",
				FileContents = "PWNED"u8.ToArray(),
			};
			Assert.False( await LocalFileWriter.WriteAsync( bytesIntoDirLink ) );
			Assert.False( File.Exists( Path.Combine( outsideDir, "pwned.txt" ) ) );

			HackFile bytesIntoFileLink = new()
			{
				Name = "escape_file.txt",
				DirectoryName = "",
				FileContents = "OVERWRITTEN"u8.ToArray(),
			};
			Assert.False( await LocalFileWriter.WriteAsync( bytesIntoFileLink ) );
			Assert.Equal( "DO_NOT_OVERWRITE", File.ReadAllText( existingOutsideFile ) );

			string largeSource = Path.Combine( sourceStagingDir, "payload.bin" );
			File.WriteAllBytes( largeSource, "LARGE_PAYLOAD"u8.ToArray() );
			HackFile moveIntoDirLink = new()
			{
				Name = "pwned_large.bin",
				DirectoryName = "EscapeDir",
			};
			Assert.False( await LocalFileWriter.WriteFromFileAsync( moveIntoDirLink, largeSource ) );
			Assert.False( File.Exists( Path.Combine( outsideDir, "pwned_large.bin" ) ) );
			Assert.True( File.Exists( largeSource ) );

			HackFile moveIntoFileLink = new()
			{
				Name = "escape_file.txt",
				DirectoryName = "",
			};
			Assert.False( await LocalFileWriter.WriteFromFileAsync( moveIntoFileLink, largeSource ) );
			Assert.Equal( "DO_NOT_OVERWRITE", File.ReadAllText( existingOutsideFile ) );

			// Normal write inside vault still succeeds
			HackFile safeFile = new()
			{
				Name = "safe.txt",
				DirectoryName = "Sub",
				FileContents = "SAFE"u8.ToArray(),
			};
			Assert.True( await LocalFileWriter.WriteAsync( safeFile ) );
			Assert.Equal( "SAFE", File.ReadAllText( Path.Combine( vaultDir, "Sub", "safe.txt" ) ) );
		}
		finally
		{
			HackDefaults.Instance.PwaPathAbsolute = previousVault;
			try
			{
				if( Directory.Exists( testRoot ) )
				{
					FileOps.ClearReadOnlyRecursive( testRoot );
					Directory.Delete( testRoot, recursive: true );
				}
			}
			catch
			{
			}
		}
	}

	[Fact]
	public void PwaPaths_IsInside_RejectsSymlinkOutsideVault()
	{
		string testRoot = Path.Combine( Path.GetTempPath(), $"hackpdm-symlink-path-{Guid.NewGuid():N}" );
		string realParent = Path.Combine( testRoot, "real_parent" );
		string linkParent = Path.Combine( testRoot, "link_parent" );
		string vaultDir = Path.Combine( realParent, "vault" );
		string outsideDir = Path.Combine( testRoot, "outside" );
		string outsideSecret = Path.Combine( outsideDir, "secret.txt" );
		string dirLink = Path.Combine( vaultDir, "EscapeDir" );
		string fileLink = Path.Combine( vaultDir, "leak.txt" );
		string readOnlyVaultFile = Path.Combine( vaultDir, "normal_ro.txt" );
		Directory.CreateDirectory( vaultDir );
		Directory.CreateDirectory( outsideDir );
		File.WriteAllText( outsideSecret, "TOP_SECRET_DATA" );
		File.WriteAllText( readOnlyVaultFile, "NORMAL_READONLY" );
		File.SetAttributes( readOnlyVaultFile, File.GetAttributes( readOnlyVaultFile ) | FileAttributes.ReadOnly );

		string previousVault = HackDefaults.Instance.PwaPathAbsolute;
		try
		{
			try
			{
				Directory.CreateSymbolicLink( linkParent, realParent );
				Directory.CreateSymbolicLink( dirLink, outsideDir );
				File.CreateSymbolicLink( fileLink, outsideSecret );
			}
			catch
			{
				// Windows without Developer Mode / symlink privilege
				return;
			}

			HackDefaults.Instance.PwaPathAbsolute = vaultDir;

			// Directory symlink (both existing file and non-existent leaf under it) and file symlink are rejected
			Assert.False( PwaPaths.IsInside( dirLink ) );
			Assert.False( PwaPaths.IsInside( Path.Combine( dirLink, "secret.txt" ) ) );
			Assert.False( PwaPaths.IsInside( Path.Combine( dirLink, "does_not_exist.txt" ) ) );
			Assert.False( PwaPaths.IsInside( fileLink ) );
			Assert.Null( PwaPaths.ToServerName( fileLink ) );
			Assert.Null( PwaPaths.ToServerDirectory( dirLink ) );
			Assert.Null( HackFile.GetFromPath( fileLink ) );
			Assert.Null( HackFile.GetFromPath( Path.Combine( dirLink, "secret.txt" ) ) );

			// Normal ReadOnly file inside vault remains valid
			Assert.True( PwaPaths.IsInside( readOnlyVaultFile ) );
			HackFile? roHack = HackFile.GetFromPath( readOnlyVaultFile );
			Assert.NotNull( roHack );
			Assert.NotNull( roHack!.Checksum );

			// Symlinked ancestor ABOVE the configured vault root does NOT cause false rejection
			string linkedVault = Path.Combine( linkParent, "vault" );
			string linkedRoFile = Path.Combine( linkedVault, "normal_ro.txt" );
			HackDefaults.Instance.PwaPathAbsolute = linkedVault;
			Assert.True( PwaPaths.IsInside( linkedRoFile ) );
			Assert.False( PwaPaths.IsInside( Path.Combine( linkedVault, "leak.txt" ) ) );
			Assert.False( PwaPaths.IsInside( Path.Combine( linkedVault, "EscapeDir", "new.txt" ) ) );
		}
		finally
		{
			HackDefaults.Instance.PwaPathAbsolute = previousVault;
			try
			{
				if( Directory.Exists( testRoot ) )
				{
					FileOps.ClearReadOnlyRecursive( testRoot );
					Directory.Delete( testRoot, recursive: true );
				}
			}
			catch
			{
			}
		}
	}

	[Fact]
	public async Task VersionFileService_And_EntryFileService_RefuseDirectorySymlinkEscape()
	{
		string testRoot = Path.Combine( Path.GetTempPath(), $"hackpdm-ver-symlink-{Guid.NewGuid():N}" );
		string vaultDir = Path.Combine( testRoot, "vault" );
		string tempDir = Path.Combine( testRoot, "temp" );
		string outsideDir = Path.Combine( testRoot, "outside" );
		string escapeDirLink = Path.Combine( vaultDir, "EscapeDir" );
		string outsideSecret = Path.Combine( outsideDir, "secret.txt" );
		Directory.CreateDirectory( vaultDir );
		Directory.CreateDirectory( tempDir );
		Directory.CreateDirectory( outsideDir );
		File.WriteAllText( outsideSecret, "TOP_SECRET_DATA" );

		string previousVault = HackDefaults.Instance.PwaPathAbsolute;
		string previousTemp = PdmConstants.TemporaryPath;
		try
		{
			try
			{
				Directory.CreateSymbolicLink( escapeDirLink, outsideDir );
			}
			catch
			{
				return;
			}

			HackDefaults.Instance.PwaPathAbsolute = vaultDir;
			PdmConstants.TemporaryPath = tempDir;

			// 1. VersionFileService.LocalDirectory & DownloadFileAsync with symlinked windows_complete_name
			HpVersion symlinkWcn = new()
			{
				id = 1,
				name = "pwned.txt",
				windows_complete_name = @"root\EscapeDir\pwned.txt",
				WinPathway = "EscapeDir",
				file_contents = "OVERWRITTEN"u8.ToArray(),
			};
			Assert.Null( symlinkWcn.LocalDirectory() );
			Assert.False( await symlinkWcn.DownloadFileAsync() );
			Assert.False( await symlinkWcn.DownloadFileAsync( escapeDirLink ) );
			Assert.False( File.Exists( Path.Combine( outsideDir, "pwned.txt" ) ) );

			// 2. VersionFileService with null windows_complete_name and symlinked WinPathway
			HpVersion nullWcn = new()
			{
				id = 2,
				name = "pwned2.txt",
				windows_complete_name = null,
				WinPathway = "EscapeDir",
				file_contents = "OVERWRITTEN"u8.ToArray(),
			};
			Assert.Null( nullWcn.LocalDirectory() );
			Assert.False( await nullWcn.DownloadFileAsync() );
			Assert.False( File.Exists( Path.Combine( outsideDir, "pwned2.txt" ) ) );

			// 3. VersionFileService refuses symlinked allowedRoot / outside target directly
			HpVersion normalVer = new()
			{
				id = 3,
				name = "direct.txt",
				windows_complete_name = @"root\Sub\direct.txt",
				file_contents = "DIRECT"u8.ToArray(),
			};
			Assert.False( await normalVer.DownloadFileAsync( outsideDir ) );
			Assert.False( File.Exists( Path.Combine( outsideDir, "direct.txt" ) ) );

			// 4. EntryFileService.ExecuteMoveAsync refuses symlinked destination and symlinked WinPathway
			EntryFileService entryFiles = new();
			string stagedTempFile = Path.Combine( tempDir, "pwned_move.txt" );
			File.WriteAllText( stagedTempFile, "MOVE_ESCAPE" );
			HpVersion moveTarget = new()
			{
				id = 4,
				name = "pwned_move.txt",
				windows_complete_name = null,
				WinPathway = escapeDirLink,
			};
			VersionMovePlan evilPlan = new(
				new FileInfo( stagedTempFile ),
				new FileInfo( Path.Combine( escapeDirLink, "pwned_move.txt" ) ),
				ToTemp: false );
			await entryFiles.ExecuteMoveAsync( moveTarget, evilPlan );
			Assert.False( File.Exists( Path.Combine( outsideDir, "pwned_move.txt" ) ) );
			Assert.True( File.Exists( stagedTempFile ) );

			// 5. EntryFileService.GetVersionAsync fails closed on symlinked windows_complete_name
			await using MockOdooServer server = new( call =>
			{
				if( call.Model == HpVersion.ModelName && call.ModelMethod == "read" )
				{
					return new object[]
					{
						new Dictionary<string, object?>
						{
							[ "id" ] = 901,
							[ "name" ] = "pwned.txt",
							[ "windows_complete_name" ] = @"root\EscapeDir\pwned.txt",
							[ "file_size" ] = 5,
							[ "checksum" ] = Convert.ToHexStringLower( SHA1.HashData( "hello"u8 ) ),
						},
					};
				}
				return Array.Empty<object>();
			} );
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

			// 6. DownloadOperations.FilterVersionsToDownloadAsync refuses symlinked WinPathway without hashing outside file
			string secretSha1 = Convert.ToHexStringLower( SHA1.HashData( File.ReadAllBytes( outsideSecret ) ) );
			HpVersion filterTarget = new()
			{
				id = 5,
				name = "secret.txt",
				windows_complete_name = null,
				WinPathway = "EscapeDir",
				checksum = secretSha1,
				file_size = 15,
			};
			DownloadOperations.DownloadSummary summary = new();
			List<HpVersion> filtered = await DownloadOperations.FilterVersionsToDownloadAsync( [ filterTarget ], CancellationToken.None, summary );
			Assert.Empty( filtered );
			Assert.Contains( 5, summary.FailedIds );
			Assert.NotEmpty( summary.Failed );
		}
		finally
		{
			HackDefaults.Instance.PwaPathAbsolute = previousVault;
			PdmConstants.TemporaryPath = previousTemp;
			try
			{
				if( Directory.Exists( testRoot ) )
				{
					FileOps.ClearReadOnlyRecursive( testRoot );
					Directory.Delete( testRoot, recursive: true );
				}
			}
			catch
			{
			}
		}
	}

	[Fact]
	public void ResolveLocalDirectory_ReturnsNullOrRefusesSymlink()
	{
		string testRoot = Path.Combine( Path.GetTempPath(), $"hackpdm-resolve-dir-{Guid.NewGuid():N}" );
		string vaultDir = Path.Combine( testRoot, "vault" );
		string outsideDir = Path.Combine( testRoot, "outside" );
		string escapeDirLink = Path.Combine( vaultDir, "EscapeDir" );
		string realSub = Path.Combine( vaultDir, "RealSub" );
		Directory.CreateDirectory( vaultDir );
		Directory.CreateDirectory( realSub );
		Directory.CreateDirectory( outsideDir );

		string previousVault = HackDefaults.Instance.PwaPathAbsolute;
		try
		{
			try
			{
				Directory.CreateSymbolicLink( escapeDirLink, outsideDir );
			}
			catch
			{
				return;
			}

			HackDefaults.Instance.PwaPathAbsolute = vaultDir;
			EntryFileService service = new();

			Assert.Null( service.ResolveLocalDirectory( null ) );
			Assert.Null( service.ResolveLocalDirectory( @"root\EscapeDir" ) );
			Assert.Null( service.ResolveLocalDirectory( "root / EscapeDir" ) );
			Assert.Null( service.ResolveLocalDirectory( @"root\..\outside" ) );
			Assert.Equal( vaultDir, service.ResolveLocalDirectory( "root" ) );
			Assert.Equal( realSub, service.ResolveLocalDirectory( @"root\RealSub" ) );
		}
		finally
		{
			HackDefaults.Instance.PwaPathAbsolute = previousVault;
			try
			{
				if( Directory.Exists( testRoot ) )
				{
					FileOps.ClearReadOnlyRecursive( testRoot );
					Directory.Delete( testRoot, recursive: true );
				}
			}
			catch
			{
			}
		}
	}

	[Fact]
	public void PwaPaths_IsInside_RejectsDotDotThroughSymlink()
	{
		string testRoot = Path.Combine( Path.GetTempPath(), $"hackpdm-dotdot-symlink-{Guid.NewGuid():N}" );
		string vaultDir = Path.Combine( testRoot, "vault" );
		string realSub = Path.Combine( vaultDir, "RealSub" );
		string outsideDir = Path.Combine( testRoot, "outside" );
		string outsideSub = Path.Combine( outsideDir, "sub" );
		string escapeSubLink = Path.Combine( vaultDir, "EscapeSub" );
		string outsideSecret = Path.Combine( outsideDir, "secret.txt" );
		string vaultNormal = Path.Combine( vaultDir, "normal.txt" );
		Directory.CreateDirectory( realSub );
		Directory.CreateDirectory( outsideSub );
		File.WriteAllText( outsideSecret, "TOP_SECRET_DATA" );
		File.WriteAllText( vaultNormal, "NORMAL" );

		string previousVault = HackDefaults.Instance.PwaPathAbsolute;
		try
		{
			try
			{
				Directory.CreateSymbolicLink( escapeSubLink, outsideSub );
			}
			catch
			{
				return;
			}

			HackDefaults.Instance.PwaPathAbsolute = vaultDir;

			// Collapsing EscapeSub/.. would appear lexically inside vault, but OS follows EscapeSub to outside/sub/.. == outside
			Assert.False( PwaPaths.IsInside( Path.Combine( vaultDir, "EscapeSub", "..", "secret.txt" ) ) );
			Assert.False( PwaPaths.IsInside( Path.Combine( vaultDir, "EscapeSub", ".." ) ) );
			Assert.False( PwaPaths.IsInsideDirectory( Path.Combine( vaultDir, "EscapeSub", "..", "secret.txt" ), vaultDir ) );
			Assert.False( PwaPaths.IsInsideDirectory( Path.Combine( vaultDir, "EscapeSub", ".." ), vaultDir, allowRoot: true ) );
			Assert.Null( PwaPaths.ToServerName( Path.Combine( vaultDir, "EscapeSub", "..", "secret.txt" ) ) );

			// Non-symlink traversal staying inside vault still succeeds
			Assert.True( PwaPaths.IsInside( Path.Combine( vaultDir, "RealSub", "..", "normal.txt" ) ) );
			Assert.True( PwaPaths.IsInsideDirectory( Path.Combine( vaultDir, "RealSub", "..", "normal.txt" ), vaultDir ) );
		}
		finally
		{
			HackDefaults.Instance.PwaPathAbsolute = previousVault;
			try
			{
				if( Directory.Exists( testRoot ) )
				{
					FileOps.ClearReadOnlyRecursive( testRoot );
					Directory.Delete( testRoot, recursive: true );
				}
			}
			catch
			{
			}
		}
	}

	[Fact]
	public void PwaPaths_Segments_HandlesMixedSeparators()
	{
		using var scope = new PwaScope();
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
