using System.Text.RegularExpressions;

using HackPDM.Core.Odoo;

namespace HackPDM.Core.Pdm;

/// <summary>Pure status resolution comparing remote Odoo metadata against local disk state.</summary>
public static class EntryStatusResolver
{
	private sealed record CachedFilterRegex( string[] Patterns, Regex? Regex );
	private static CachedFilterRegex? _filterRegexCache;

	public static FileStatus ResolveRemote(
		bool? deleted, int? checkoutUserId, int myUserId, object? latestChecksum,
		string? localChecksum, DateTime? remoteDate, DateTime? localModified )
	{
		if( deleted is not false )
			return FileStatus.Dt;
		if( checkoutUserId is not ( null or 0 ) )
			return checkoutUserId == myUserId ? FileStatus.Cm : FileStatus.Co;

		return latestChecksum switch
		{
			bool => FileStatus.NoVersions,
			string when localChecksum is null => localModified is null ? FileStatus.Ro : FileStatus.Unknown,
			string latest when string.Equals( localChecksum, latest, StringComparison.OrdinalIgnoreCase ) => FileStatus.Ok,
			string => remoteDate > localModified ? FileStatus.Nv : FileStatus.Lm,
			_ => FileStatus.Unknown,
		};
	}

	public static FileStatus ResolveLocal( bool restrictTypes, bool filtered, bool knownType, bool ignored )
		=> restrictTypes && ignored
			? FileStatus.If
			: ( restrictTypes || filtered ) && !knownType ? FileStatus.Ft : FileStatus.Lo;

	public static bool IsFilteredName( string? name )
		=> EntryFilter() is { } regex && regex.IsMatch( name ?? "" );

	private static Regex? EntryFilter()
	{
		OdooLookupCache? lookups = OdooDefaults.Instance?.Lookups;
		if( lookups is null )
			return null;
		if( lookups.EntryFilterRegex is { } compiled )
			return compiled;
		string[] patterns = lookups.EntryFilterPatterns;
		if( patterns.Length == 0 )
			return null;
		if( _filterRegexCache is { } cached && ReferenceEquals( cached.Patterns, patterns ) )
			return cached.Regex;
		Regex? built = OdooLookupCache.BuildFilterRegex( patterns );
		_filterRegexCache = new CachedFilterRegex( patterns, built );
		return built;
	}
}

public enum EntryOpenTarget
{
	None,
	Local,
	Remote,
}

/// <summary>Decides whether an entry opens locally, remotely, or cannot be opened.</summary>
public static class FileStatusPolicy
{
	private static bool HasLocalCopy( FileStatus status )
		=> status is FileStatus.Lm or FileStatus.Ok or FileStatus.Co or FileStatus.Ft or FileStatus.If or FileStatus.Cm;

	public static EntryOpenTarget ForOpen( bool hasRemoteId, FileStatus status )
		=> !hasRemoteId ? EntryOpenTarget.Local
			: status is FileStatus.Ro or FileStatus.Nv ? EntryOpenTarget.Remote
			: HasLocalCopy( status ) ? EntryOpenTarget.Local : EntryOpenTarget.None;

	public static EntryOpenTarget ForLatestRemote( bool hasRemoteId, FileStatus status )
		=> hasRemoteId && ( status is FileStatus.Ro or FileStatus.Nv || HasLocalCopy( status ) )
			? EntryOpenTarget.Remote
			: EntryOpenTarget.None;

	public static EntryOpenTarget ForLatestLocal( bool hasRemoteId, FileStatus status )
		=> !hasRemoteId || status is FileStatus.Nv || HasLocalCopy( status )
			? EntryOpenTarget.Local
			: EntryOpenTarget.None;
}

/// <summary>Validates preview image bytes before upload to hp.version.preview_image.</summary>
public static class PreviewImageValidator
{
	public const int MaxBytes = 4 * 1024 * 1024;
	public static readonly string[] SupportedExtensions = [ ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp" ];

	public static string? Validate( byte[]? bytes )
	{
		if( bytes is not { Length: > 0 } )
			return "The selected image file is empty.";
		if( bytes.Length > MaxBytes )
			return $"Preview images must be {MaxBytes / ( 1024 * 1024 )} MiB or smaller.";
		return HasSupportedImageHeader( bytes )
			? null
			: "Preview image must be a PNG, JPEG, BMP, GIF, or WebP image.";
	}

	public static bool HasSupportedImageHeader( ReadOnlySpan<byte> bytes )
		=> bytes.StartsWith( (ReadOnlySpan<byte>)[ 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A ] )
			|| bytes.StartsWith( (ReadOnlySpan<byte>)[ 0xFF, 0xD8, 0xFF ] )
			|| bytes.StartsWith( "GIF87a"u8 )
			|| bytes.StartsWith( "GIF89a"u8 )
			|| bytes.StartsWith( "BM"u8 )
			|| ( bytes.Length >= 12 && bytes.StartsWith( "RIFF"u8 ) && bytes[ 8.. ].StartsWith( "WEBP"u8 ) );
}
