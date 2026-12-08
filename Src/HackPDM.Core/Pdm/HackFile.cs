using HackPDM.Core.Configuration;
using HackPDM.Core.Services;

namespace HackPDM.Core.Pdm;

/// <summary>Represents a local/vault file along with disk metadata and optional server ids.</summary>
public sealed class HackFile
{
	private string? _identityPath;
	private bool _identityResolved;
	private bool? _exists;

	public string? Name
	{
		get;
		set
		{
			field = value;
			_identityResolved = false;
		}
	}

	public string? FullPath
	{
		get;
		set
		{
			field = value;
			_identityResolved = false;
			_exists = null;
		}
	}

	public string? DirectoryName
	{
		get;
		set
		{
			field = value;
			_identityResolved = false;
		}
	}

	public string? RelativePath
	{
		get => field ??= FullPath is null || string.IsNullOrEmpty( HackDefaults.Instance.PwaPathAbsolute )
			? null : Path.GetRelativePath( HackDefaults.Instance.PwaPathAbsolute, FullPath );
		set;
	}

	public byte[]? FileContents { get; set; }

	public FileInfo? Info
	{
		get;
		set
		{
			field = value;
			_exists = null;
		}
	}

	public string? TypeExt
	{
		get => field ??= Info?.Extension;
		set => field = value ?? Info?.Extension;
	}

	public DateTime ModifiedDate
	{
		get;
		set
		{
			if( OverwriteDate != default )
			{
				field = OverwriteDate;
				return;
			}
			if( field == default )
			{
				field = value == default
					? ( Info is { Exists: true } info ? info.LastWriteTime.ToUniversalTime() : default )
					: value;
				return;
			}
			if( Exists is true )
			{
				Info?.LastWriteTime = value;
				field = value == default ? ( Info?.LastWriteTime.ToUniversalTime() ?? default ) : value;
				return;
			}
			field = value;
		}
	}

	public DateTime OverwriteDate { get; set; }
	public string? Checksum { get; set; }

	public long? FileSize
	{
		get => field ??= Info is { Exists: true } info
			? info.Length
			: FullPath is null || ( Info = new FileInfo( FullPath ) ) is not { Exists: true } found
				? null : found.Length;
		set => field = value ?? ( Info is { Exists: true } info ? info.Length : null );
	}

	public int? HpEntryId { get; set; }
	public bool? HasRemoteEntry { get; set; }
	public int? HpVersionId { get; set; }
	public bool? HasRemoteVersion { get; set; }
	public bool? Owner { get; set; }
	public bool? Exists => _exists ??= Info?.Exists ?? ( FullPath is not null ? Path.Exists( FullPath ) : null );

	public HackFile() { }

	public HackFile(
		string name, string? fullPath = null, string? typeExt = null, DateTime modifiedDate = default,
		string? sha1Checksum = null, long? fileSize = null, int? hpVersionId = null, int? hpEntryId = null,
		bool? hasRemoteEntry = null, bool? hasRemoteVersion = null, string? basePath = null, string? relativePath = null )
	{
		if( !string.IsNullOrEmpty( fullPath ) && new FileInfo( fullPath ) is { Exists: true } file )
			Info = file;
		FullPath = fullPath;
		Name = name;
		DirectoryName = basePath;
		RelativePath = relativePath;
		TypeExt = typeExt;
		ModifiedDate = modifiedDate;
		Checksum = sha1Checksum;
		HpVersionId = hpVersionId;
		HpEntryId = hpEntryId;
		HasRemoteEntry = hasRemoteEntry;
		HasRemoteVersion = hasRemoteVersion;
		FileSize = fileSize;
	}

	public HackFile( FileInfo? file, bool computeChecksum = true )
	{
		if( file is not null )
			InitFromFileInfo( file, computeChecksum );
	}

	public HackFile( EntryRow entry )
	{
		if( entry.LocalFile is null )
			return;

		FullPath = entry.ReprType is EntryReprType.Local ? entry.FullName : PwaPaths.ToAbsolute( entry.FullName );
		FileInfo? existing = null;
		if( !string.IsNullOrEmpty( FullPath ) )
		{
			try
			{
				FileInfo info = new( FullPath );
				if( info.Exists )
					existing = info;
			}
			catch( Exception ex ) when(
				ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException )
			{
				HackLogger.Warn( nameof( HackFile ), $"Could not inspect '{FullPath}': {ex.Message}", ex );
			}
		}

		if( existing is not null )
		{
			InitFromFileInfo( existing, computeChecksum: false );
		}
		else
		{
			Name = entry.Name;
			DirectoryName = Path.GetDirectoryName( FullPath );
			FileSize = entry.Size;
			ModifiedDate = entry.LocalDate ?? entry.RemoteDate ?? default;
			TypeExt = entry.Type;
		}
		HpVersionId = entry.LatestId;
		HpEntryId = entry.Id;
		HasRemoteEntry = entry.Id is not ( null or 0 );
		HasRemoteVersion = entry.LatestId is not ( null or 0 );
	}

	public HackFile( string? fullPath ) => PopulateFromPath( fullPath, null, initWithFileInfo: true, computeChecksum: true );

	public void SetModifiedDate( DateTime date ) => OverwriteDate = date;
	public string? GetChecksum() => Checksum ??= Checksums.OfFile( FullPath );

	internal void ApplyModifiedDateToLocal()
	{
		if( OverwriteDate != default )
			ApplyLocalAttribute( "set modified date", info => info.LastWriteTimeUtc = OverwriteDate.Kind == DateTimeKind.Local
				? OverwriteDate.ToUniversalTime() : DateTime.SpecifyKind( OverwriteDate, DateTimeKind.Utc ) );
	}

	internal void ApplyNonOwnerReadOnly()
	{
		if( Owner is not true )
			ApplyLocalAttribute( "set read-only attribute", static info => info.Attributes |= FileAttributes.ReadOnly );
	}

	public static HackFile? GetFromPath(
		string? path, string? directory = null, bool initWithFileInfo = true, bool computeChecksum = true )
	{
		HackFile hack = new();
		return hack.PopulateFromPath( path, directory, initWithFileInfo, computeChecksum ) ? hack : null;
	}

	private bool PopulateFromPath( string? path, string? directory, bool initWithFileInfo, bool computeChecksum )
	{
		if( string.IsNullOrWhiteSpace( path ) )
			return false;
		if( PwaPaths.IsReparsePointOrSymlink( path )
			|| ( PwaPaths.IsLexicallyInsideVault( path ) && !PwaPaths.IsInside( path ) ) )
		{
			HackLogger.Warn( nameof( HackFile ), $"Refused reading symlink or vault-escaping path '{path}'" );
			return false;
		}

		if( initWithFileInfo )
		{
			FileInfo file = new( path );
			InitFromFileInfo( file, computeChecksum );
			if( !file.Exists )
				return true;
		}
		else
		{
			Name = Path.GetFileName( path );
			FullPath = Path.GetFullPath( path );
			DirectoryName = directory ?? Path.GetDirectoryName( path );
			TypeExt = Path.GetExtension( path );
			ModifiedDate = File.GetLastWriteTime( path ).ToUniversalTime();
		}

		RelativePath = PwaPaths.ToTreeFolderPath( DirectoryName );
		return true;
	}

	private void InitFromFileInfo( FileInfo file, bool computeChecksum )
	{
		Info = file;
		Name = file.Name;
		DirectoryName = file.DirectoryName;
		FullPath = file.FullName;
		TypeExt = file.Extension;
		if( !file.Exists )
			return;
		ModifiedDate = file.LastWriteTime.ToUniversalTime();
		FileSize = file.Length;
		if( computeChecksum )
			Checksum = Checksums.OfFile( file.FullName );
	}

	private void ApplyLocalAttribute( string action, Action<FileInfo> mutate )
	{
		if( FullPath is not { } fullPath )
			return;
		Info ??= new( fullPath );
		if( Exists is not true )
			return;
		try
		{
			mutate( Info );
		}
		catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException )
		{
			HackLogger.Warn( nameof( HackFile ), $"Could not {action} on '{fullPath}': {ex.Message}", ex );
		}
	}

	private string? IdentityPath
	{
		get
		{
			if( _identityResolved )
				return _identityPath;
			_identityResolved = true;
			string? path = FullPath is { Length: > 0 } full
				? full
				: DirectoryName is { Length: > 0 } dir && Name is { Length: > 0 } name
					? Path.Combine( dir, name ) : null;
			return _identityPath = path is null ? null : PwaPaths.TryFullPath( path );
		}
	}

	public override bool Equals( object? obj )
		=> ReferenceEquals( this, obj )
			|| ( obj is HackFile other && IdentityPath is { } mine && other.IdentityPath is { } theirs
				&& PwaPaths.PathComparer.Equals( mine, theirs ) );

	public override int GetHashCode() => IdentityPath is { } path ? PwaPaths.PathComparer.GetHashCode( path ) : 0;
}
