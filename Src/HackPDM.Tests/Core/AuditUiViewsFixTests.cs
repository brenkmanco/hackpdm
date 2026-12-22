using System;
using System.IO;
using System.Threading;

using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.FileManager;
using HackPDM.Tests.Characterization;
using HackPDM.Tests.TestHelpers;

namespace HackPDM.Tests.Core;

[Collection( SharedStateCollection.Name )]
public sealed class AuditUiViewsFixTests
{
	[Fact]
	public void ActionRules_CanLocalDeleteDirectory_DisablesVaultRootAndAllowsSubfolders()
	{
		using PwaScope scope = new( create: true );

		DirectoryRef syncedRoot = new( "root", 1, "root", IsRemoteOnly: false );
		DirectoryRef localOnlyRoot = new( "root", 0, "root", IsRemoteOnly: false );
		DirectoryRef emptyPathDir = new( "root", 0, string.Empty, IsRemoteOnly: false );
		DirectoryRef syncedSub = new( "Parts", 5, @"root\Parts", IsRemoteOnly: false );
		DirectoryRef localSub = new( "Scratch", 0, @"root\Scratch", IsRemoteOnly: false );
		DirectoryRef remoteSub = new( "RemoteOnly", 6, @"root\RemoteOnly", IsRemoteOnly: true );

		Assert.False( ActionRules.CanLocalDeleteDirectory( null ) );
		Assert.False( ActionRules.CanLocalDeleteDirectory( syncedRoot ) );
		Assert.False( ActionRules.CanLocalDeleteDirectory( localOnlyRoot ) );
		Assert.False( ActionRules.CanLocalDeleteDirectory( emptyPathDir ) );

		// Root still supports remote logical delete when backed by a server directory,
		// and still supports Commit / Open Directory.
		Assert.True( ActionRules.CanCommitDirectory( syncedRoot ) );
		Assert.True( ActionRules.CanOpenDirectory( syncedRoot ) );
		Assert.True( ActionRules.CanDeleteDirectorySubmenu( syncedRoot ) );
		Assert.False( ActionRules.CanDeleteDirectorySubmenu( localOnlyRoot ) );

		Assert.True( ActionRules.CanLocalDeleteDirectory( syncedSub ) );
		Assert.True( ActionRules.CanDeleteDirectorySubmenu( syncedSub ) );
		Assert.False( ActionRules.CanLocalDeleteDirectory( syncedSub, isOperationBusy: true ) );
		Assert.False( ActionRules.CanDeleteDirectorySubmenu( syncedSub, isOperationBusy: true ) );

		Assert.True( ActionRules.CanLocalDeleteDirectory( localSub ) );
		Assert.True( ActionRules.CanDeleteDirectorySubmenu( localSub ) );

		Assert.False( ActionRules.CanLocalDeleteDirectory( remoteSub ) );
		Assert.True( ActionRules.CanDeleteDirectorySubmenu( remoteSub ) );
	}

	[Fact]
	public void WatcherRules_ClassifyChanges_HandlesVaultRootDeletedAndRecreated()
	{
		using PwaScope scope = new( create: true );
		Lock treeLock = new();
		DirectoryNode tree = new( "root", 1 ) { ExistsLocally = true, ChildrenLoaded = true };
		DirectoryNode localSub = new( "LocalSub", 0 ) { ExistsLocally = true, ChildrenLoaded = true };
		DirectoryNode syncedSub = new( "SyncedSub", 5 ) { ExistsLocally = true, ChildrenLoaded = true };
		tree.Children.Add( localSub );
		tree.Children.Add( syncedSub );

		ClassifiedWatcherBatch deletedBatch = WatcherRules.ClassifyChanges(
			[ new LocalFileChange( scope.Absolute, LocalChangeKind.Deleted, IsDirectory: true ) ],
			listed: @"root\LocalSub",
			activeFolder: @"root\LocalSub",
			treeSnapshot: tree,
			treeLock: treeLock,
			entriesLoading: false,
			directoryExists: static _ => false );

		Assert.True( deletedBatch.TreeChanged );
		Assert.True( deletedBatch.ReloadCurrentEntries );
		Assert.Equal( "root", deletedBatch.FallbackSelectedPath );
		Assert.False( tree.ExistsLocally );
		Assert.Single( tree.Children );
		Assert.Same( syncedSub, tree.Children[ 0 ] );
		Assert.False( syncedSub.ExistsLocally );

		ClassifiedWatcherBatch createdBatch = WatcherRules.ClassifyChanges(
			[ new LocalFileChange( scope.Absolute, LocalChangeKind.Created, IsDirectory: true ) ],
			listed: "root",
			activeFolder: "root",
			treeSnapshot: tree,
			treeLock: treeLock,
			entriesLoading: false,
			directoryExists: p => string.Equals( p, scope.Absolute, PwaPaths.PathComparison ) );

		Assert.True( createdBatch.TreeChanged );
		Assert.True( createdBatch.ReloadCurrentEntries );
		Assert.True( tree.ExistsLocally );
	}

	[Fact]
	public void WatcherRules_ClassifyChanges_HandlesVaultRootDeletedWithIsDirectoryFalseAndNullTree()
	{
		using PwaScope scope = new( create: true );
		Lock treeLock = new();
		DirectoryNode tree = new( "root", 1 ) { ExistsLocally = true, ChildrenLoaded = true };
		DirectoryNode localSub = new( "LocalSub", 0 ) { ExistsLocally = true, ChildrenLoaded = true };
		DirectoryNode syncedSub = new( "SyncedSub", 5 ) { ExistsLocally = true, ChildrenLoaded = true };
		tree.Children.Add( localSub );
		tree.Children.Add( syncedSub );

		// Real LocalFileWatcher.HandlePathEvent always emits IsDirectory = false for Deleted events.
		ClassifiedWatcherBatch deletedBatch = WatcherRules.ClassifyChanges(
			[ new LocalFileChange( scope.Absolute, LocalChangeKind.Deleted, IsDirectory: false ) ],
			listed: @"root\LocalSub",
			activeFolder: @"root\LocalSub",
			treeSnapshot: tree,
			treeLock: treeLock,
			entriesLoading: false,
			directoryExists: static _ => false );

		Assert.True( deletedBatch.TreeChanged );
		Assert.True( deletedBatch.ReloadCurrentEntries );
		Assert.Equal( "root", deletedBatch.FallbackSelectedPath );
		Assert.False( tree.ExistsLocally );
		Assert.Single( tree.Children );
		Assert.Same( syncedSub, tree.Children[ 0 ] );
		Assert.False( syncedSub.ExistsLocally );

		// Vault root deletion must also trigger refresh when treeSnapshot has not been loaded yet.
		ClassifiedWatcherBatch nullTreeBatch = WatcherRules.ClassifyChanges(
			[ new LocalFileChange( scope.Absolute, LocalChangeKind.Deleted, IsDirectory: false ) ],
			listed: "root",
			activeFolder: "root",
			treeSnapshot: null,
			treeLock: null,
			entriesLoading: false,
			directoryExists: static _ => false );

		Assert.True( nullTreeBatch.TreeChanged );
		Assert.True( nullTreeBatch.ReloadCurrentEntries );
	}

	[Fact]
	public void PwaPaths_IsInsideDirectory_RejectsVaultRootWhenAllowRootIsFalse()
	{
		using PwaScope scope = new( create: true );
		string subDir = Path.Combine( scope.Absolute, "Sub" );
		Directory.CreateDirectory( subDir );

		Assert.False( PwaPaths.IsInsideDirectory( scope.Absolute, PwaPaths.Vault, allowRoot: false ) );
		Assert.True( PwaPaths.IsInsideDirectory( subDir, PwaPaths.Vault, allowRoot: false ) );
	}
}