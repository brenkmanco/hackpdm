using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

using HackPDM.Core.Pdm;
using HackPDM.Core.Services;

namespace HackPDM.FileManager;

internal sealed record ClassifiedWatcherBatch(
	List<LocalFileChange> Here,
	List<LocalFileChange> Pending,
	Dictionary<string, LocalChangeKind> Elsewhere,
	bool TreeChanged,
	bool ReloadCurrentEntries,
	string? FallbackSelectedPath );

/// <summary>Pure-C# watcher queue merging, folder/entry classification, and case-aware live-batch rules.</summary>
internal static class WatcherRules
{
	public static void MergeQueuedChange( Dictionary<string, LocalFileChange> queue, LocalFileChange incoming )
	{
		ArgumentNullException.ThrowIfNull( queue );
		ArgumentNullException.ThrowIfNull( incoming );

		if( !queue.TryGetValue( incoming.FullPath, out LocalFileChange? existing ) )
		{
			queue[ incoming.FullPath ] = incoming;
			return;
		}

		if( LocalChangeBatcher.Merge( existing.Kind, incoming.Kind ) is { } kind )
			queue[ incoming.FullPath ] = new LocalFileChange( incoming.FullPath, kind, existing.IsDirectory || incoming.IsDirectory );
		else
			queue.Remove( incoming.FullPath );
	}

	public static void MergeElsewhere( Dictionary<string, LocalChangeKind> map, string folder, LocalChangeKind kind )
		=> map[ folder ] = map.TryGetValue( folder, out LocalChangeKind prev ) && prev != kind ? LocalChangeKind.Updated : kind;

	public static Dictionary<string, int> BuildNameIndex( IReadOnlyList<EntryRow> entries )
	{
		Dictionary<string, int> indexByName = new( entries.Count, PwaPaths.PathComparer );
		for( int i = 0; i < entries.Count; i++ )
		{
			if( entries[ i ].Name is { } name )
				indexByName.TryAdd( name, i );
		}
		return indexByName;
	}

	public static ClassifiedWatcherBatch ClassifyChanges(
		IReadOnlyList<LocalFileChange> batch,
		string? listed,
		string? activeFolder,
		DirectoryNode? treeSnapshot,
		Lock? treeLock,
		bool entriesLoading,
		Func<string, bool>? directoryExists = null )
	{
		directoryExists ??= Directory.Exists;
		List<LocalFileChange> here = [];
		List<LocalFileChange> pending = [];
		Dictionary<string, LocalChangeKind> elsewhere = new( PwaPaths.PathComparer );
		bool treeChanged = false;
		bool reloadCurrentEntries = false;

		for( int i = 0; i < batch.Count; i++ )
		{
			LocalFileChange change = batch[ i ];
			string? itemServerPath = PwaPaths.ToServerName( change.FullPath );
			string? parentFolder = PwaPaths.ToServerName( Path.GetDirectoryName( change.FullPath ) );
			if( itemServerPath is null && parentFolder is null )
				continue;

			string[]? itemSegments = null;
			bool isDirectory = change.IsDirectory || ( change.Kind != LocalChangeKind.Deleted && directoryExists( change.FullPath ) );
			if( !isDirectory && itemServerPath is not null ) {
				itemSegments = PwaPaths.Segments( itemServerPath );
				if( itemSegments.Length == 0 ) {
					isDirectory = true;
				} else if( change.Kind == LocalChangeKind.Deleted && treeSnapshot is not null ) {
					isDirectory = WithTreeLock( treeLock, () => treeSnapshot.FindBySegments( itemSegments ) is not null );
				}
			}

			if( isDirectory ) {
				itemSegments ??= PwaPaths.Segments( itemServerPath );
				if( itemSegments.Length > 0 && treeSnapshot is not null ) {
					WithTreeLock( treeLock, () => {
						if( change.Kind == LocalChangeKind.Created ) {
							treeChanged |= treeSnapshot.EnsureLocalPath( itemSegments );
						} else if( change.Kind == LocalChangeKind.Deleted ) {
							treeChanged |= treeSnapshot.MarkLocalDeleted( itemSegments );
							if( activeFolder is not null && PwaPaths.IsSameOrAncestorTreePath( itemServerPath, activeFolder ) ) {
								reloadCurrentEntries = true;
							}
						}
						return true;
					} );
				} else if( itemSegments.Length == 0 && itemServerPath is not null ) {
					if( change.Kind == LocalChangeKind.Deleted ) {
						if( treeSnapshot is not null ) {
							WithTreeLock( treeLock, () => {
								if( treeSnapshot.ExistsLocally ) {
									treeSnapshot.ExistsLocally = false;
									treeChanged = true;
								}
								for( int childIndex = treeSnapshot.Children.Count - 1; childIndex >= 0; childIndex-- ) {
									treeChanged |= treeSnapshot.MarkLocalDeleted( [ treeSnapshot.Children[ childIndex ].Name ] );
								}
								return true;
							} );
						} else {
							treeChanged = true;
						}
						if( activeFolder is not null ) {
							reloadCurrentEntries = true;
						}
					} else if( change.Kind == LocalChangeKind.Created ) {
						if( treeSnapshot is not null ) {
							WithTreeLock( treeLock, () => {
								if( !treeSnapshot.ExistsLocally ) {
									treeSnapshot.ExistsLocally = true;
									treeChanged = true;
								}
								return true;
							} );
						} else {
							treeChanged = true;
						}
						if( activeFolder is not null && PwaPaths.SameTreePath( itemServerPath, activeFolder ) ) {
							reloadCurrentEntries = true;
						}
					}
				}
				if( parentFolder is not null && ( listed is null || !PwaPaths.SameTreePath( parentFolder, listed ) ) ) {
					MergeElsewhere( elsewhere, parentFolder, change.Kind );
				}
				continue;
			}

			if( parentFolder is null )
				continue;
			if( listed is not null && PwaPaths.SameTreePath( parentFolder, listed ) )
				here.Add( change );
			else if( entriesLoading && PwaPaths.SameTreePath( parentFolder, activeFolder ) )
				pending.Add( change );
			else
				MergeElsewhere( elsewhere, parentFolder, change.Kind );
		}

		string? fallbackSelectedPath = null;
		if( treeChanged && treeSnapshot is not null && activeFolder is not null )
		{
			string[] selectedSegments = PwaPaths.Segments( activeFolder );
			WithTreeLock( treeLock, () =>
			{
				if( treeSnapshot.FindBySegments( selectedSegments ) is not null )
					return true;
				int len = selectedSegments.Length - 1;
				while( len > 0 && treeSnapshot.FindBySegments( selectedSegments.AsSpan( 0, len ) ) is null )
					len--;
				fallbackSelectedPath = len == 0
					? treeSnapshot.Name
					: string.Join( PwaPaths.NameSeparator, [ treeSnapshot.Name, .. selectedSegments[ ..len ] ] );
				reloadCurrentEntries = true;
				return true;
			} );
		}

		return new ClassifiedWatcherBatch( here, pending, elsewhere, treeChanged, reloadCurrentEntries, fallbackSelectedPath );
	}

	private static T WithTreeLock<T>( Lock? treeLock, Func<T> action )
	{
		if( treeLock is null )
			return action();
		lock( treeLock )
			return action();
	}
}