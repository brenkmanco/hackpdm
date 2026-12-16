using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Services;
using HackPDM.Core.SolidWorks;

namespace HackPDM.Core.Pdm;

/// <summary>A dependency that prevented a SolidWorks file from being committed.</summary>
public sealed record BrokenDependency( string? FullPath, HackResult Reason );

/// <summary>Recursively collects local files and all SolidWorks references needed for a commit.</summary>
public static class DependencyScanner
{
	public static Task<(bool Success, List<HackFile> Files, List<BrokenDependency> Broken)> GetFileWithDependenciesAsync(
		EntryRow entry, CancellationToken token = default )
	{
		return Task.Run( () => ScanSingle( new HackFile( entry ), sharedResolver: null, token: token ), token );
	}

	public static Task<(bool Success, List<HackFile> Files, List<BrokenDependency> Broken)> GetFileWithDependenciesAsync(
		HackFile file, CancellationToken token = default )
	{
		return Task.Run( () => ScanSingle( file, sharedResolver: null, token: token ), token );
	}

	public static Task<(List<HackFile> Files, List<BrokenDependency> Broken)> GetFolderWithDependenciesAsync(
		string folderPath, CancellationToken token = default )
	{
		return Task.Run( () => ScanFolder( folderPath, token ), token );
	}

	internal static Task<(HashSet<HackFile> Files, List<BrokenDependency>? Broken)> CollectEntryFilesAsync(
		EntryRow[] snapshot, bool restrictTypes, CancellationToken token, bool? enforceSandboxIsolation = null )
	{
		bool enforce = ResolveEnforceSandboxIsolation( enforceSandboxIsolation );
		return Task.Run( () =>
		{
			HashSet<HackFile> collected = [];
			ScanContext? scanContext = null;
			foreach( EntryRow item in snapshot ) {
				token.ThrowIfCancellationRequested();
				if( string.IsNullOrEmpty( item.FullName ) || ( restrictTypes && string.IsNullOrEmpty( item.Type ) ) ) {
					continue;
				}

				if( SwDocumentTypes.IsSolidWorksExtension( item.Type ) ) {
					scanContext ??= new ScanContext(
						new SwReferenceResolver( HackDefaults.Instance.PwaPathAbsolute ), useCaches: true, enforce, token );
					(List<HackFile> files, List<BrokenDependency> broken) = scanContext.WalkTree( new HackFile( item ) );
					if( broken.Count > 0 ) {
						return ( collected, (List<BrokenDependency>?)broken );
					}
					collected.UnionWith( files );
					continue;
				}

				if( HackFile.GetFromPath( item.ResolveLocalPath() ) is { Exists: true } hack ) {
					if( !PwaPaths.IsInside( hack.FullPath ) ) {
						return ( collected, (List<BrokenDependency>?)[ new BrokenDependency( hack.FullPath, HackResult.OutOfPWA ) ] );
					}
					collected.Add( hack );
				}
			}
			return ( collected, (List<BrokenDependency>?)null );
		}, token );
	}

	internal static (bool Success, List<HackFile> Files, List<BrokenDependency> Broken) ScanSingle(
		HackFile root,
		SwReferenceResolver? sharedResolver = null,
		CancellationToken token = default,
		bool? enforceSandboxIsolation = null )
	{
		token.ThrowIfCancellationRequested();
		bool enforce = ResolveEnforceSandboxIsolation( enforceSandboxIsolation );
		SwReferenceResolver resolver = sharedResolver ?? new( HackDefaults.Instance.PwaPathAbsolute );
		(List<HackFile> collected, List<BrokenDependency> broken) =
			new ScanContext( resolver, useCaches: false, enforce, token ).WalkTree( root );
		return broken.Count > 0 ? ( false, [], broken ) : ( true, collected, [] );
	}

	internal static (List<HackFile> Files, List<BrokenDependency> Broken) ScanFolder(
		string folderPath, CancellationToken token, bool? enforceSandboxIsolation = null )
	{
		token.ThrowIfCancellationRequested();
		if( string.IsNullOrWhiteSpace( folderPath ) || !Directory.Exists( folderPath ) ) {
			return ( [], [] );
		}

		IEnumerable<string> paths;
		try {
			paths = Directory.EnumerateFiles( folderPath, "*", FileOps.ShallowEnumOptions );
		} catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException ) {
			HackLogger.Warn( nameof( DependencyScanner ), $"Could not enumerate '{folderPath}': {ex.Message}", ex );
			return ( [], [] );
		}

		bool enforce = ResolveEnforceSandboxIsolation( enforceSandboxIsolation );
		HashSet<HackFile> files = [];
		List<BrokenDependency> broken = [];
		HashSet<(string? Path, HackResult Reason)> seenBroken = new( BrokenKeyComparer.Instance );
		ScanContext ctx = new( new SwReferenceResolver( HackDefaults.Instance.PwaPathAbsolute ), useCaches: true, enforce, token );

		foreach( string path in paths ) {
			token.ThrowIfCancellationRequested();
			if( EntryStatusResolver.IsFilteredName( Path.GetFileName( path ) )
				|| ctx.LoadExistingFile( path ) is not { } hack ) {
				continue;
			}
			if( !SwDocumentTypes.IsSolidWorks( path ) ) {
				HackResult check = ValidateFile( hack );
				if( check == HackResult.Clean ) {
					files.Add( hack );
				} else {
					AddBroken( broken, seenBroken, hack.FullPath, check );
				}
				continue;
			}

			(List<HackFile> tree, List<BrokenDependency> treeBroken) = ctx.WalkTree( hack );
			if( treeBroken.Count == 0 ) {
				files.UnionWith( tree );
			} else {
				foreach( BrokenDependency b in treeBroken ) {
					AddBroken( broken, seenBroken, b.FullPath, b.Reason );
				}
			}
		}
		return ( [ .. files ], broken );
	}

	private static bool ResolveEnforceSandboxIsolation( bool? enforceSandboxIsolation )
	{
		return enforceSandboxIsolation ?? OdooDefaults.Instance?.EnforceSandboxIsolation ?? true;
	}

	private sealed class ScanContext(
		SwReferenceResolver resolver, bool useCaches, bool enforceSandboxIsolation, CancellationToken token )
	{
		private readonly Dictionary<string, List<SwDependencies.Reference>?>? _depCache =
			useCaches ? new( PwaPaths.PathComparer ) : null;
		private readonly Dictionary<string, HackFile>? _fileCache = useCaches ? new( PwaPaths.PathComparer ) : null;
		private readonly HashSet<string> _activeBranch = new( PwaPaths.PathComparer );
		private readonly HashSet<string> _visited = new( PwaPaths.PathComparer );

		public HackFile? LoadExistingFile( string path )
		{
			string canonical = PwaPaths.TryFullPath( path );
			if( this._fileCache is not null && this._fileCache.TryGetValue( canonical, out HackFile? cached ) ) {
				return cached;
			}
			if( HackFile.GetFromPath( path, computeChecksum: false ) is not { Exists: true } hack ) {
				return null;
			}
			if( this._fileCache is not null ) {
				this._fileCache[ canonical ] = hack;
			}
			return hack;
		}

		public (List<HackFile> Collected, List<BrokenDependency> Broken) WalkTree( HackFile root )
		{
			List<HackFile> collected = [];
			List<BrokenDependency> broken = [];
			HashSet<(string? Path, HackResult Reason)> seenBroken = new( BrokenKeyComparer.Instance );
			this._activeBranch.Clear();
			this._visited.Clear();
			this.Walk( root, isRoot: true, collected, broken, seenBroken );
			return ( collected, broken );
		}

		private void Walk(
			HackFile file,
			bool isRoot,
			List<HackFile> collected,
			List<BrokenDependency> broken,
			HashSet<(string? Path, HackResult Reason)> seenBroken )
		{
			token.ThrowIfCancellationRequested();
			HackResult check = ValidateFile( file );
			if( check != HackResult.Clean ) {
				if( !isRoot && this.TryHandleOutOfVaultChild( file, check, broken, seenBroken ) ) {
					return;
				}
				AddBroken( broken, seenBroken, file.FullPath, check );
				return;
			}

			string canonical = Path.GetFullPath( file.FullPath! );
			if( this._activeBranch.Contains( canonical ) || !this._visited.Add( canonical ) ) {
				return;
			}
			collected.Add( file );
			if( file.TypeExt is not { } ext || !SwDocumentTypes.IsSolidWorksExtension( ext ) ) {
				return;
			}

			if( this.ReadReferences( canonical ) is not { } references ) {
				AddBroken( broken, seenBroken, canonical, HackResult.CorruptDepFile );
				return;
			}

			this._activeBranch.Add( canonical );
			try {
				foreach( (string stored, string? local) in references ) {
					token.ThrowIfCancellationRequested();
					string refPath = local ?? UnresolvedPath( stored, canonical );
					string refKey = PwaPaths.TryFullPath( refPath );
					if( this._activeBranch.Contains( refKey ) || this._visited.Contains( refKey ) ) {
						continue;
					}
					HackFile child = this._fileCache?.GetValueOrDefault( refKey )
						?? ( HackFile.GetFromPath( refPath, computeChecksum: false ) ?? new HackFile { FullPath = refPath } );
					if( this._fileCache is not null ) {
						this._fileCache[ refKey ] = child;
					}
					this.Walk( child, isRoot: false, collected, broken, seenBroken );
				}
			} finally {
				this._activeBranch.Remove( canonical );
			}
		}

		private bool TryHandleOutOfVaultChild(
			HackFile file,
			HackResult check,
			List<BrokenDependency> broken,
			HashSet<(string? Path, HackResult Reason)> seenBroken )
		{
			if( !check.HasFlag( HackResult.OutOfPWA ) ) {
				return false;
			}

			// Symlinks/reparse points and vault-escaping paths are never relaxed by enforce_sandbox_isolation.
			if( IsSymlinkOrVaultEscape( file.FullPath ) ) {
				HackResult symlinkReason = enforceSandboxIsolation
					? check | HackResult.SandboxedDependency
					: check;
				AddBroken( broken, seenBroken, file.FullPath, symlinkReason );
				return true;
			}

			if( enforceSandboxIsolation ) {
				AddBroken( broken, seenBroken, file.FullPath, check | HackResult.SandboxedDependency );
				return true;
			}

			if( !check.HasFlag( HackResult.MissingFile ) ) {
				this._visited.Add( PwaPaths.TryFullPath( file.FullPath! ) );
				HackLogger.Warn(
					nameof( DependencyScanner ),
					$"Skipping external dependency outside local vault '{file.FullPath}' (enforce_sandbox_isolation is disabled)." );
				return true;
			}

			AddBroken( broken, seenBroken, file.FullPath, HackResult.MissingFile );
			return true;
		}

		private List<SwDependencies.Reference>? ReadReferences( string canonical )
		{
			if( this._depCache is not null && this._depCache.TryGetValue( canonical, out List<SwDependencies.Reference>? cached ) ) {
				return cached;
			}
			try {
				List<SwDependencies.Reference> refs = SwDependencies.Of( canonical, resolver, token );
				if( this._depCache is not null ) {
					this._depCache[ canonical ] = refs;
				}
				return refs;
			} catch( OperationCanceledException ) {
				throw;
			} catch( Exception e ) {
				HackLogger.Warn( "Dependencies", $"References of '{canonical}' could not be read: {e.Message}", e );
				if( this._depCache is not null ) {
					this._depCache[ canonical ] = null;
				}
				return null;
			}
		}
	}

	private static bool IsSymlinkOrVaultEscape( string? path )
	{
		if( string.IsNullOrEmpty( path ) ) {
			return false;
		}
		return PwaPaths.IsReparsePointOrSymlink( path )
			|| ( PwaPaths.IsLexicallyInsideVault( path ) && !PwaPaths.IsInside( path ) );
	}

	private static void AddBroken(
		List<BrokenDependency> broken, HashSet<(string? Path, HackResult Reason)> seen, string? path, HackResult reason )
	{
		if( seen.Add( ( path, reason ) ) ) {
			broken.Add( new BrokenDependency( path, reason ) );
		}
	}

	private static HackResult ValidateFile( HackFile file )
	{
		if( string.IsNullOrEmpty( file.FullPath ) ) {
			return HackResult.MissingFile;
		}
		HackResult result = HackResult.NotTested;
		if( !PwaPaths.IsInside( file.FullPath ) ) {
			result |= HackResult.OutOfPWA;
		}
		if( file.Exists is not true && !File.Exists( file.FullPath ) ) {
			result |= HackResult.MissingFile;
		}
		return result == HackResult.NotTested ? HackResult.Clean : result;
	}

	private static string UnresolvedPath( string stored, string referencing )
	{
		return OperatingSystem.IsWindows() || Path.GetDirectoryName( referencing ) is not { Length: > 0 } dir
			? stored : Path.Combine( dir, SwReferenceResolver.FileName( stored ) );
	}

	private sealed class BrokenKeyComparer : IEqualityComparer<(string? Path, HackResult Reason)>
	{
		public static readonly BrokenKeyComparer Instance = new();

		public bool Equals( (string? Path, HackResult Reason) x, (string? Path, HackResult Reason) y )
		{
			return x.Reason == y.Reason && PwaPaths.PathComparer.Equals( x.Path, y.Path );
		}

		public int GetHashCode( (string? Path, HackResult Reason) obj )
		{
			return HashCode.Combine( obj.Path is null ? 0 : PwaPaths.PathComparer.GetHashCode( obj.Path ), obj.Reason );
		}
	}
}