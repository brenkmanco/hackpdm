using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Tests.Characterization;
using HackPDM.Tests.Integration;
using HackPDM.Tests.Operations;

using Xunit;

namespace HackPDM.Tests.Core;

[Collection( SharedStateCollection.Name )]
public sealed class PathAndTreeCaseTests
{
	[Fact]
	public void PwaPathsAndLocalFileWriter_ResolveExistingCaseVariantSegments_WithoutDuplicates()
	{
		using PwaScope pwa = new( create: true );
		string existingDir = Directory.CreateDirectory( Path.Combine( pwa.Absolute, "projects", "parts" ) ).FullName;
		string existingFile = Path.Combine( existingDir, "Part.txt" );
		File.WriteAllText( existingFile, "existing" );

		string? resolvedFile = PwaPaths.ToAbsolute( @"root\Projects\Parts\part.txt" );
		Assert.Equal( existingFile, resolvedFile );

		string? resolvedDir = PwaPaths.ToAbsolute( @"root\Projects\Parts" );
		Assert.Equal( existingDir, resolvedDir );

		HackFile targetFile = new()
		{
			Name = "part.txt",
			DirectoryName = @"Projects\Parts",
		};
		Assert.Equal( existingFile, LocalFileWriter.LocalTargetPath( targetFile ) );

		// New child beneath existing case-mismatched folder reuses the existing folder casing
		string? newChild = PwaPaths.ToAbsolute( @"root\Projects\Parts\NewPart.txt" );
		Assert.Equal( Path.Combine( existingDir, "NewPart.txt" ), newChild );
	}

	[Fact]
	public async Task DirectoryTreeService_AndEntryListService_MergeCaseMismatchedFoldersAndFiles()
	{
		byte[] fileBytes = "case-test-payload"u8.ToArray();
		string sha1 = Convert.ToHexStringLower( SHA1.HashData( fileBytes ) );

		await using MockOdooServer server = new( call =>
		{
			if( call.Model == HpDirectory.ModelName && call.ModelMethod == "get_children_directories_by_id" )
			{
				return new Dictionary<string, object?>
				{
					[ "id" ] = 1,
					[ "name" ] = "root",
					[ "directories" ] = new Dictionary<string, object?>
					{
						[ "Projects" ] = new Dictionary<string, object?>
						{
							[ "id" ] = 2,
							[ "name" ] = "Projects",
							[ "directories" ] = new Dictionary<string, object?>
							{
								[ "Parts" ] = new Dictionary<string, object?>
								{
									[ "id" ] = 3,
									[ "name" ] = "Parts",
									[ "directories" ] = new Dictionary<string, object?>(),
									[ "entries" ] = new Dictionary<string, object?>(),
								},
							},
							[ "entries" ] = new Dictionary<string, object?>(),
						},
					},
					[ "entries" ] = new Dictionary<string, object?>(),
				};
			}
			if( call.Model == HpDirectory.ModelName && call.ModelMethod == "get_entries" )
			{
				return new Dictionary<string, object?>
				{
					[ "part.txt" ] = new Dictionary<string, object?>
					{
						[ "id" ] = 10,
						[ "type" ] = "txt",
						[ "checkout" ] = 0,
						[ "fullname" ] = "root / Projects / Parts / part.txt",
						[ "size" ] = fileBytes.Length,
						[ "latest" ] = 100,
						[ "release" ] = 0,
						[ "latest_checksum" ] = sha1,
						[ "deleted" ] = false,
					},
				};
			}
			return Array.Empty<object>();
		} );

		using ScopedOdooEnvironment env = new( server.BaseUrl );
		OdooDefaults.Instance.Lookups = new OdooLookupCache
		{
			HpDirectoryRoot = new HpDirectory { id = 1, name = "root", IsRecord = true },
		};

		string partsDir = Directory.CreateDirectory( Path.Combine( env.Vault, "projects", "parts" ) ).FullName;
		Directory.CreateDirectory( Path.Combine( partsDir, "LocalSub" ) );
		await File.WriteAllBytesAsync( Path.Combine( partsDir, "Part.txt" ), fileBytes );

		DirectoryNode? tree = await new DirectoryTreeService().LoadAsync();
		Assert.NotNull( tree );
		// Only one "Projects" node (no duplicate "projects" local node)
		DirectoryNode projects = Assert.Single( tree!.Children );
		Assert.Equal( "Projects", projects.Name );
		Assert.True( projects.ExistsLocally );
		DirectoryNode parts = Assert.Single( projects.Children );
		Assert.Equal( "Parts", parts.Name );
		Assert.True( parts.ExistsLocally );
		DirectoryNode localSub = Assert.Single( parts.Children );
		Assert.Equal( "LocalSub", localSub.Name );
		Assert.False( localSub.IsRemote );

		EntryListResult list = await new EntryListService().LoadAsync( 3, @"root\Projects\Parts", false, false, CancellationToken.None );
		EntryRow row = Assert.Single( list.Rows );
		Assert.Equal( 10, row.Id );
		Assert.Equal( FileStatus.Ok, row.Status );
		Assert.Equal( 0, list.LocalOnlyCount );
		Assert.Equal( 1, list.LocalAndRemoteCount );
	}

	[Fact]
	public async Task EntryListService_PreservesDistinctLocalCaseDuplicatesOnLinux()
	{
		if( OperatingSystem.IsWindows() )
			return;

		using PwaScope pwa = new( create: true );
		File.WriteAllText( Path.Combine( pwa.Absolute, "dup.txt" ), "lower" );
		File.WriteAllText( Path.Combine( pwa.Absolute, "Dup.txt" ), "upper" );

		EntryListResult list = await new EntryListService().LoadAsync( null, "root", false, false, CancellationToken.None );
		Assert.Equal( 2, list.LocalOnlyCount );
		Assert.Equal( [ "Dup.txt", "dup.txt" ], list.Rows.Select( r => r.Name! ).Order( StringComparer.Ordinal ).ToArray() );
	}

	[Theory]
	[InlineData( null, new string[ 0 ] )]
	[InlineData( "", new string[ 0 ] )]
	[InlineData( "   ", new string[ 0 ] )]
	[InlineData( "root", new string[ 0 ] )]
	[InlineData( "root / Projects", new[] { "Projects" } )]
	[InlineData( "root / Projects / Bracket", new[] { "Projects", "Bracket" } )]
	[InlineData( "MyVault / Sub / Folder With Spaces", new[] { "Sub", "Folder With Spaces" } )]
	[InlineData( @"root\Projects\Bracket", new[] { "Projects", "Bracket" } )]
	public void PwaPaths_SegmentsBelowRoot_SplitsServerDirectoryWithoutWhitespaceArtifacts( string? completeName, string[] expected )
	{
		string[] actual = PwaPaths.SegmentsBelowRoot( completeName );
		Assert.Equal( expected, actual );
	}
}
