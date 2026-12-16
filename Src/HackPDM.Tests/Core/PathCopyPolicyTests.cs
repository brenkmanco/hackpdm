using System;
using System.IO;

using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.Tests.TestHelpers;

namespace HackPDM.Tests.Core;

public sealed class PathCopyPolicyTests
{
	[Theory]
	[InlineData( null, null, null )]
	[InlineData( "   ", null, null )]
	[InlineData( "root / Assemblies / Frame", null, @"root\Assemblies\Frame" )]
	[InlineData( @"root\Assemblies\Frame", null, @"root\Assemblies\Frame" )]
	[InlineData( "root/Assemblies/Frame", null, @"root\Assemblies\Frame" )]
	public void ResolveFolderRelativePath_FormatsMixedSeparatorsAndPrefersBreadcrumbs(
		string? treePath,
		string[]? breadcrumbs,
		string? expected )
	{
		Assert.Equal( expected, PathCopyPolicy.ResolveFolderRelativePath( treePath, breadcrumbs ) );
	}

	[Fact]
	public void ResolveFolderRelativePath_UsesBreadcrumbsOverTreePathAndSkipsBlanks()
	{
		string? actual = PathCopyPolicy.ResolveFolderRelativePath(
			"root / Ignored",
			[ null, "", "MyVault", "Sub", "Leaf" ] );

		Assert.Equal( @"MyVault\Sub\Leaf", actual );
	}

	[Fact]
	public void ResolveFolderAbsolutePath_ResolvesExplicitVaultAndRejectsTraversalOrMissingVault()
	{
		using TempDir root = new( "pathcopy-folder" );
		string vault = root.SubDir( "vault" );
		string expectedSub = root.SubDir( "vault", "Assemblies", "Frame" );

		Assert.Null( PathCopyPolicy.ResolveFolderAbsolutePath( null, @"root\Assemblies" ) );
		Assert.Null( PathCopyPolicy.ResolveFolderAbsolutePath( "  ", @"root\Assemblies" ) );
		Assert.Null( PathCopyPolicy.ResolveFolderAbsolutePath( vault, null ) );
		Assert.Null( PathCopyPolicy.ResolveFolderAbsolutePath( vault, @"root\..\outside" ) );

		Assert.Equal( vault, PathCopyPolicy.ResolveFolderAbsolutePath( vault, null, [ "MyVault" ] ) );
		Assert.Equal( expectedSub, PathCopyPolicy.ResolveFolderAbsolutePath( vault, null, [ "MyVault", "Assemblies", "Frame" ] ) );
		Assert.Equal( expectedSub, PathCopyPolicy.ResolveFolderAbsolutePath( vault, "root / Assemblies / Frame" ) );
		Assert.Equal( expectedSub, PathCopyPolicy.ResolveFolderAbsolutePath( vault, @"root\Assemblies\Frame" ) );
	}

	[Fact]
	public void ResolveEntryRelativePath_HandlesLocalRemoteAndFallbackEntries()
	{
		using TempDir root = new( "pathcopy-entry-rel" );
		string vault = root.SubDir( "vault" );
		string localFile = Path.Combine( vault, "Parts", "Bolt.sldprt" );
		string outsideFile = Path.Combine( root.Path, "outside", "Bolt.sldprt" );

		Assert.Null( PathCopyPolicy.ResolveEntryRelativePath( vault, null ) );

		EntryRow localEntry = new() { Name = "Bolt.sldprt", FullName = localFile, ReprType = EntryReprType.Local };
		Assert.Equal(
			@"MyVault\Parts\Bolt.sldprt",
			PathCopyPolicy.ResolveEntryRelativePath( vault, localEntry, @"root\Parts", [ "MyVault", "Parts" ] ) );

		EntryRow remoteEntry = new() { Name = "Asm.sldasm", FullName = "root / Assemblies / Asm.sldasm", ReprType = EntryReprType.Remote };
		Assert.Equal(
			@"root\Assemblies\Asm.sldasm",
			PathCopyPolicy.ResolveEntryRelativePath( vault, remoteEntry ) );

		EntryRow outsideEntry = new() { Name = "Bolt.sldprt", FullName = outsideFile, ReprType = EntryReprType.Local };
		Assert.Equal(
			@"MyVault\Parts\Bolt.sldprt",
			PathCopyPolicy.ResolveEntryRelativePath( vault, outsideEntry, @"root\Parts", [ "MyVault", "Parts" ] ) );

		EntryRow nameOnly = new() { Name = "Loose.txt" };
		Assert.Equal( "Loose.txt", PathCopyPolicy.ResolveEntryRelativePath( vault, nameOnly ) );

		EntryRow emptyEntry = new() { Name = "", FullName = "" };
		Assert.Null( PathCopyPolicy.ResolveEntryRelativePath( vault, emptyEntry ) );
	}

	[Fact]
	public void ResolveEntryAbsolutePath_HandlesQualifiedRemoteCustomRootAndUnsafeNames()
	{
		using TempDir root = new( "pathcopy-entry-abs" );
		string vault = root.SubDir( "vault" );
		string subDir = root.SubDir( "vault", "Parts" );
		string localFile = Path.Combine( subDir, "Bolt.sldprt" );

		Assert.Null( PathCopyPolicy.ResolveEntryAbsolutePath( vault, null ) );

		EntryRow qualifiedEntry = new() { FullName = Path.Combine( subDir, ".", "Bolt.sldprt" ), ReprType = EntryReprType.Local };
		Assert.Equal( localFile, PathCopyPolicy.ResolveEntryAbsolutePath( null, qualifiedEntry ) );

		EntryRow customRootRemote = new() { Name = "Bolt.sldprt", FullName = @"MyVault\Parts\Bolt.sldprt", ReprType = EntryReprType.Remote };
		Assert.Equal(
			localFile,
			PathCopyPolicy.ResolveEntryAbsolutePath( vault, customRootRemote, @"MyVault\Parts", [ "MyVault", "Parts" ] ) );

		EntryRow traversalRemote = new() { Name = "Bolt.sldprt", FullName = @"root\..\outside\Bolt.sldprt", ReprType = EntryReprType.Remote };
		Assert.Equal(
			localFile,
			PathCopyPolicy.ResolveEntryAbsolutePath( vault, traversalRemote, @"root\Parts" ) );

		EntryRow unsafeNameOnly = new() { Name = @"..\escape.sldprt" };
		Assert.Null( PathCopyPolicy.ResolveEntryAbsolutePath( vault, unsafeNameOnly, @"root\Parts" ) );
	}

	[Fact]
	public void FormatEntryPathsAndCanCopyEntryPaths_HandleValidationEmptyAndMultiSelection()
	{
		using TempDir root = new( "pathcopy-format" );
		string vault = root.SubDir( "vault" );
		string subDir = root.SubDir( "vault", "Parts" );

		Assert.Throws<ArgumentNullException>( () => PathCopyPolicy.FormatEntryPaths( vault, null!, false ) );
		Assert.Throws<ArgumentNullException>( () => PathCopyPolicy.CanCopyEntryPaths( vault, null!, true ) );

		Assert.Null( PathCopyPolicy.FormatEntryPaths( vault, [], false ) );
		Assert.False( PathCopyPolicy.CanCopyEntryPaths( vault, [], true ) );

		EntryRow valid = new() { Name = "A.sldprt", FullName = @"root\Parts\A.sldprt", ReprType = EntryReprType.Remote };
		EntryRow invalid = new() { Name = "", FullName = "" };
		EntryRow valid2 = new() { Name = "B.sldprt" };

		string? relFormatted = PathCopyPolicy.FormatEntryPaths( vault, [ valid, invalid, valid2 ], absolute: false, @"root\Parts" );
		Assert.Equal( string.Join( Environment.NewLine, [ @"root\Parts\A.sldprt", @"root\Parts\B.sldprt" ] ), relFormatted );

		string? absFormatted = PathCopyPolicy.FormatEntryPaths( vault, [ valid, invalid, valid2 ], absolute: true, @"root\Parts" );
		Assert.Equal(
			string.Join( Environment.NewLine, [ Path.Combine( subDir, "A.sldprt" ), Path.Combine( subDir, "B.sldprt" ) ] ),
			absFormatted );

		Assert.True( PathCopyPolicy.CanCopyEntryPaths( vault, [ invalid, valid2 ], absolute: true, @"root\Parts" ) );
		Assert.False( PathCopyPolicy.CanCopyEntryPaths( vault, [ invalid ], absolute: false, @"root\Parts" ) );
	}
}