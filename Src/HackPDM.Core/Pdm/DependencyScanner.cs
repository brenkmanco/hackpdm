using HackPDM.Core.Configuration;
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
		=> Task.Run( () => ScanSingle( new HackFile( entry ), sharedResolver: null, token ), token );

	public static Task<(bool Success, List<HackFile> Files, List<BrokenDependency> Broken)> GetFileWithDependenciesAsync(
		HackFile file, CancellationToken token = default )
		=> Task.Run( () => ScanSingle( file, sharedResolver: null, token ), token );

	public static Task<(List<HackFile> Files, List<BrokenDependency> Broken)> GetFolderWithDependenciesAsync(
		string folderPath, CancellationToken token = default )
		=> Task.Run( () => ScanFolder( folderPath, token ), token );

	internal static Task<(HashSet<HackFile> Files, List<BrokenDependency>? Broken)> CollectEntryFilesAsync(
		EntryRow[] snapshot, bool restrictTypes, CancellationToken token )
		=> Task.Run( () =>
		{
			HashSet<HackFile> collected = [];
			SwReferenceResolver? sharedResolver = null;
			foreach( EntryRow item in snapshot )
			{
				token.ThrowIfCancellationRequested();
				if( string.IsNullOrEmpty( item.FullName ) || ( restrictTypes && string.IsNullOrEmpty( item.Type ) ) )
					continue;

				if( SwDocumentTypes.IsSolidWorksExtension( item.Type ) )
				{
					sharedResolver ??= new SwReferenceResolver( HackDefaults.Instance.PwaPathAbsolute );
					var (success, files, broken) = ScanSingle( new HackFile( item ), sharedResolver, token );
					if( !success )
						return ( collected, (List<BrokenDependency>?)broken );
					collected.UnionWith( files );
					continue;
				}

				string? localPath = item.ReprType is EntryReprType.Local
					? item.FullName : PwaPaths.ToAbsolute( item.FullName );
				if( HackFile.GetFromPath( localPath ) is { Exists: true } hack )
					collected.Add( hack );
			}
			return ( collected, (List<BrokenDependency>?)null );
		}, token );

	internal static (bool Success, List<HackFile> Files, List<BrokenDependency> Broken) ScanSingle(
		HackFile root, SwReferenceResolver? sharedResolver = null, CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		SwReferenceResolver resolver = sharedResolver ?? new( HackDefaults.Instance.PwaPathAbsolute );
		var (collected, broken) = new ScanContext( resolver, useCaches: false, token ).WalkTree( root );
		return broken.Count > 0 ? ( false, [], broken ) : ( true, collected, [] );
	}

	private static (List<HackFile> Files, List<BrokenDependency> Broken) ScanFolder( string folderPath, CancellationToken token )
	{
		token.ThrowIfCancellationRequested();
		if( string.IsNullOrWhiteSpace( folderPath ) || !Directory.Exists( folderPath ) )
			return ( [], [] );

		IEnumerable<string> paths;
		try
		{
			paths = Directory.EnumerateFiles( folderPath, "*", FileOps.ShallowEnumOptions );
		}
		catch( Exception ex ) when( ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException )
		{
			HackLogger.Warn( nameof( DependencyScanner ), $"Could not enumerate '{folderPath}': {ex.Message}", ex );
			return ( [], [] );
		}

		HashSet<HackFile> files = [];
		List<BrokenDependency> broken = [];
		HashSet<(string? Path, HackResult Reason)> seenBroken = new( BrokenKeyComparer.Instance );
		ScanContext ctx = new( new SwReferenceResolver( HackDefaults.Instance.PwaPathAbsolute ), useCaches: true, token );

		foreach( string path in paths )
		{
			token.ThrowIfCancellationRequested();
			if( EntryStatusResolver.IsFilteredName( Path.GetFileName( path ) )
				|| ctx.LoadExistingFile( path ) is not { } hack )
				continue;
			if( !SwDocumentTypes.IsSolidWorks( path ) )
			{
				HackResult check = ValidateFile( hack );
				if( check == HackResult.Clean )
					files.Add( hack );
				else
					AddBroken( broken, seenBroken, hack.FullPath, check );
				continue;
			}

			var (tree, treeBroken) = ctx.WalkTree( hack );
			if( treeBroken.Count == 0 )
				files.UnionWith( tree );
			else
			{
				foreach( BrokenDependency b in treeBroken )
					AddBroken( broken, seenBroken, b.FullPath, b.Reason );
			}
		}
		return ( [ .. files ], broken );
	}

	private sealed class ScanContext( SwReferenceResolver resolver, bool useCaches, CancellationToken token )
	{
		private readonly Dictionary<string, List<SwDependencies.Reference>?>? _depCache =
			useCaches ? new( PwaPaths.PathComparer ) : null;
		private readonly Dictionary<string, HackFile>? _fileCache = useCaches ? new( PwaPaths.PathComparer ) : null;
		private readonly HashSet<string> _activeBranch = new( PwaPaths.PathComparer );
		private readonly HashSet<string> _visited = new( PwaPaths.PathComparer );

		public HackFile? LoadExistingFile( string path )
		{
			string canonical = PwaPaths.TryFullPath( path );
			if( _fileCache is not null && _fileCache.TryGetValue( canonical, out HackFile? cached ) )
				return cached;
			if( HackFile.GetFromPath( path, computeChecksum: false ) is not { Exists: true } hack )
				return null;
			if( _fileCache is not null )
				_fileCache[ canonical ] = hack;
			return hack;
		}

		public (List<HackFile> Collected, List<BrokenDependency> Broken) WalkTree( HackFile root )
		{
			List<HackFile> collected = [];
			List<BrokenDependency> broken = [];
			HashSet<(string? Path, HackResult Reason)> seenBroken = new( BrokenKeyComparer.Instance );
			_activeBranch.Clear();
			_visited.Clear();
			Walk( root, collected, broken, seenBroken );
			return ( collected, broken );
		}

		private void Walk(
			HackFile file, List<HackFile> collected, List<BrokenDependency> broken,
			HashSet<(string? Path, HackResult Reason)> seenBroken )
		{
			token.ThrowIfCancellationRequested();
			HackResult check = ValidateFile( file );
			if( check != HackResult.Clean )
			{
				AddBroken( broken, seenBroken, file.FullPath, check );
				return;
			}

			string canonical = Path.GetFullPath( file.FullPath! );
			if( _activeBranch.Contains( canonical ) || !_visited.Add( canonical ) )
				return;
			collected.Add( file );
			if( file.TypeExt is not { } ext || !SwDocumentTypes.IsSolidWorksExtension( ext ) )
				return;

			if( ReadReferences( canonical ) is not { } references )
			{
				AddBroken( broken, seenBroken, canonical, HackResult.CorruptDepFile );
				return;
			}

			_activeBranch.Add( canonical );
			try
			{
				foreach( var (stored, local) in references )
				{
					token.ThrowIfCancellationRequested();
					string refPath = local ?? UnresolvedPath( stored, canonical );
					string refKey = PwaPaths.TryFullPath( refPath );
					if( _activeBranch.Contains( refKey ) || _visited.Contains( refKey ) )
						continue;
					HackFile child = _fileCache?.GetValueOrDefault( refKey )
						?? ( HackFile.GetFromPath( refPath, computeChecksum: false ) ?? new HackFile { FullPath = refPath } );
					if( _fileCache is not null )
						_fileCache[ refKey ] = child;
					Walk( child, collected, broken, seenBroken );
				}
			}
			finally
			{
				_activeBranch.Remove( canonical );
			}
		}

		private List<SwDependencies.Reference>? ReadReferences( string canonical )
		{
			if( _depCache is not null && _depCache.TryGetValue( canonical, out List<SwDependencies.Reference>? cached ) )
				return cached;
			try
			{
				List<SwDependencies.Reference> refs = SwDependencies.Of( canonical, resolver, token );
				if( _depCache is not null )
					_depCache[ canonical ] = refs;
				return refs;
			}
			catch( OperationCanceledException )
			{
				throw;
			}
			catch( Exception e )
			{
				HackLogger.Warn( "Dependencies", $"References of '{canonical}' could not be read: {e.Message}", e );
				if( _depCache is not null )
					_depCache[ canonical ] = null;
				return null;
			}
		}
	}

	private static void AddBroken(
		List<BrokenDependency> broken, HashSet<(string? Path, HackResult Reason)> seen, string? path, HackResult reason )
	{
		if( seen.Add( ( path, reason ) ) )
			broken.Add( new BrokenDependency( path, reason ) );
	}

	private static HackResult ValidateFile( HackFile file )
	{
		if( string.IsNullOrEmpty( file.FullPath ) )
			return HackResult.MissingFile;
		HackResult result = HackResult.NotTested;
		if( !PwaPaths.IsInside( file.FullPath ) )
			result |= HackResult.OutOfPWA;
		if( file.Exists is not true && !File.Exists( file.FullPath ) )
			result |= HackResult.MissingFile;
		return result == HackResult.NotTested ? HackResult.Clean : result;
	}

	private static string UnresolvedPath( string stored, string referencing )
		=> OperatingSystem.IsWindows() || Path.GetDirectoryName( referencing ) is not { Length: > 0 } dir
			? stored : Path.Combine( dir, SwReferenceResolver.FileName( stored ) );

	private sealed class BrokenKeyComparer : IEqualityComparer<(string? Path, HackResult Reason)>
	{
		public static readonly BrokenKeyComparer Instance = new();
		public bool Equals( (string? Path, HackResult Reason) x, (string? Path, HackResult Reason) y )
			=> x.Reason == y.Reason && PwaPaths.PathComparer.Equals( x.Path, y.Path );
		public int GetHashCode( (string? Path, HackResult Reason) obj )
			=> HashCode.Combine( obj.Path is null ? 0 : PwaPaths.PathComparer.GetHashCode( obj.Path ), obj.Reason );
	}
}
