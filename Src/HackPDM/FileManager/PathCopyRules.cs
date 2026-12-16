using System.Collections.Generic;

using HackPDM.Core.Pdm;
using HackPDM.Core.Services;

namespace HackPDM.FileManager;

/// <summary>Client facade over <see cref="PathCopyPolicy"/> binding <see cref="PwaPaths.Vault"/> for folder and entry paths.</summary>
internal static class PathCopyRules
{
	public static string? ResolveFolderRelativePath( string? treePath, IEnumerable<string?>? breadcrumbNames = null )
	{
		return PathCopyPolicy.ResolveFolderRelativePath( treePath, breadcrumbNames );
	}

	public static string? ResolveFolderAbsolutePath( string? treePath, IEnumerable<string?>? breadcrumbNames = null )
	{
		return PathCopyPolicy.ResolveFolderAbsolutePath( PwaPaths.Vault, treePath, breadcrumbNames );
	}

	public static string? ResolveEntryRelativePath(
		EntryRow? entry,
		string? currentFolderTreePath = null,
		IEnumerable<string?>? breadcrumbNames = null )
	{
		return PathCopyPolicy.ResolveEntryRelativePath( PwaPaths.Vault, entry, currentFolderTreePath, breadcrumbNames );
	}

	public static string? ResolveEntryAbsolutePath(
		EntryRow? entry,
		string? currentFolderTreePath = null,
		IEnumerable<string?>? breadcrumbNames = null )
	{
		return PathCopyPolicy.ResolveEntryAbsolutePath( PwaPaths.Vault, entry, currentFolderTreePath, breadcrumbNames );
	}

	public static string? FormatEntryPaths(
		IReadOnlyList<EntryRow> entries,
		bool absolute,
		string? currentFolderTreePath = null,
		IEnumerable<string?>? breadcrumbNames = null )
	{
		return PathCopyPolicy.FormatEntryPaths( PwaPaths.Vault, entries, absolute, currentFolderTreePath, breadcrumbNames );
	}

	public static bool CanCopyEntryPaths(
		IReadOnlyList<EntryRow> entries,
		bool absolute,
		string? currentFolderTreePath = null,
		IEnumerable<string?>? breadcrumbNames = null )
	{
		return PathCopyPolicy.CanCopyEntryPaths( PwaPaths.Vault, entries, absolute, currentFolderTreePath, breadcrumbNames );
	}
}