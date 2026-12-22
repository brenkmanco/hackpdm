using System.Text.RegularExpressions;

namespace HackPDM.Tests.Core;

/// <summary>Stored SolidWorks references (Windows paths from the saving machine) → local files.</summary>
public sealed class SwReferenceResolverTests : IDisposable
{
	private readonly TempDir _root = new( "refs" );
	private string Vault => _root.Combine( "pwa" );
	public void Dispose() => _root.Dispose();

	private string Touch( params string[] segments ) => _root.WriteText( string.Join( '/', [ "pwa", .. segments ] ), "" );
	private string? Resolve( string reference, string? from = null )
		=> new SwReferenceResolver( Vault ).Resolve( reference, from );

	[Fact]
	public void PathThroughTheVaultFolder_MapsUnderTheLocalVault_IgnoringCase()
		=> Assert.Equal(
			Touch( "Projects", "Parts", "shaft.sldprt" ),
			Resolve( @"D:\Work\PWA\PROJECTS\parts\Shaft.SLDPRT" ) );

	[Fact]
	public void PathFromAnotherMachine_IsFoundNextToTheReferencingFile()
	{
		string assembly = Touch( "Robot", "drive.SLDASM" );
		string wheel = Touch( "Robot", "wheel.SLDPRT" );
		Assert.Equal( wheel, Resolve( @"C:\Users\someone\Desktop\Robot v2\wheel.SLDPRT", assembly ) );
	}

	[Fact]
	public void SearchingTheVault_PrefersTheCopyInTheMatchingFolder()
	{
		Touch( "Old", "Robot", "bracket.SLDPRT" );
		string wanted = Touch( "Library", "Gearbox", "bracket.SLDPRT" );
		string assembly = Touch( "Top", "robot.SLDASM" );
		Assert.Equal( wanted, Resolve( @"C:\cad\Gearbox\bracket.SLDPRT", assembly ) );
	}

	[Fact]
	public void MissingReference_IsNull()
	{
		Assert.Null( Resolve( @"C:\cad\nowhere.SLDPRT", Touch( "Top", "robot.SLDASM" ) ) );
		Assert.Null( new SwReferenceResolver( null ).Resolve( "" ) );
	}

	[Fact]
	public void DotAndDotDotSegments_NormalizeWithinVault_AndNeverEscapeRoot()
	{
		string shaft = Touch( "Projects", "Parts", "shaft.SLDPRT" );
		_root.WriteText( "Outside/secret.SLDPRT", "" );
		SwReferenceResolver resolver = new( Vault );

		Assert.Equal( shaft, resolver.Resolve( @"D:\Work\pwa\Projects\Sub\..\Parts\.\shaft.SLDPRT" ) );
		Assert.Null( resolver.Resolve( @"..\Outside\secret.SLDPRT", shaft ) );
		Assert.Null( resolver.Resolve( @"D:\Work\pwa\..\Outside\secret.SLDPRT", shaft ) );
	}

	[Fact]
	public void WildcardSegments_DoNotExpandToExistingFiles()
	{
		Touch( "Projects", "Parts", "shaft.SLDPRT" );
		string assembly = Touch( "Projects", "Parts", "top.SLDASM" );
		SwReferenceResolver resolver = new( Vault );

		Assert.Null( resolver.Resolve( @"D:\Work\pwa\Projects\Parts\*.SLDPRT", assembly ) );
		Assert.Null( resolver.Resolve( @"D:\Work\pwa\Projects\Parts\shaf?.SLDPRT", assembly ) );
	}

	[Fact]
	public async Task SearchVault_ConcurrentResolution_IsThreadSafe()
	{
		string expected = Touch( "Sub", "Gearbox", "pinion.SLDPRT" );
		SwReferenceResolver resolver = new( Vault );
		string?[] results = await Task.WhenAll(
			Enumerable.Range( 0, 16 ).Select( _ => Task.Run( () => resolver.Resolve( @"C:\foreign\Gearbox\pinion.SLDPRT" ) ) ) );
		Assert.All( results, r => Assert.Equal( expected, r ) );
	}

	[Fact]
	public void ResolveDetailed_ReportsExactTierForVaultRelativeSiblingAndDirectPath()
	{
		string vaultPart = this.Touch( "Projects", "Parts", "shaft.SLDPRT" );
		string assembly = this.Touch( "Robot", "drive.SLDASM" );
		string siblingPart = this.Touch( "Robot", "wheel.SLDPRT" );
		string outsidePart = this._root.WriteText( "External/direct.SLDPRT", "" );
		SwReferenceResolver resolver = new( this.Vault );

		SwReferenceResolution tier1 = resolver.ResolveDetailed( @"D:\Work\PWA\Projects\Parts\shaft.SLDPRT", assembly );
		Assert.Equal( ResolutionTier.VaultRelative, tier1.Tier );
		Assert.Equal( vaultPart, tier1.LocalPath );
		Assert.True( tier1.IsConfirmed );
		Assert.False( tier1.IsAmbiguous );
		Assert.False( tier1.RequiresConfirmation );

		SwReferenceResolution tier2 = resolver.ResolveDetailed( @"C:\OtherMachine\Desktop\wheel.SLDPRT", assembly );
		Assert.Equal( ResolutionTier.Sibling, tier2.Tier );
		Assert.Equal( siblingPart, tier2.LocalPath );
		Assert.True( tier2.IsConfirmed );
		Assert.False( tier2.IsAmbiguous );

		SwReferenceResolution tier3Blocked = resolver.ResolveDetailed( outsidePart, assembly );
		Assert.Equal( ResolutionTier.Unresolved, tier3Blocked.Tier );
		Assert.Null( tier3Blocked.LocalPath );
		Assert.False( tier3Blocked.IsConfirmed );

		SwReferenceResolver noVaultResolver = new( null );
		SwReferenceResolution tier3 = noVaultResolver.ResolveDetailed( outsidePart, assembly );
		Assert.Equal( ResolutionTier.DirectPath, tier3.Tier );
		Assert.Equal( Path.GetFullPath( outsidePart ), tier3.LocalPath );
		Assert.True( tier3.IsConfirmed );
		Assert.False( tier3.IsAmbiguous );
	}

	[Fact]
	public void ResolveDetailed_Tier4_RejectsZeroSharedParentFoldersAsUnconfirmed()
	{
		string candidate = this.Touch( "Unrelated", "Sub", "bracket.SLDPRT" );
		string assembly = this.Touch( "Top", "robot.SLDASM" );
		SwReferenceResolver resolver = new( this.Vault );

		SwReferenceResolution resolution = resolver.ResolveDetailed( @"C:\cad\Gearbox\bracket.SLDPRT", assembly );
		Assert.Equal( ResolutionTier.VaultSearch, resolution.Tier );
		Assert.Null( resolution.LocalPath );
		Assert.Equal( 0, resolution.SharedParentFolders );
		Assert.True( resolution.IsAmbiguous );
		Assert.True( resolution.RequiresConfirmation );
		Assert.False( resolution.IsConfirmed );
		Assert.NotNull( resolution.AmbiguousCandidates );
		Assert.Equal( [ candidate ], resolution.AmbiguousCandidates );
		Assert.Null( resolver.Resolve( @"C:\cad\Gearbox\bracket.SLDPRT", assembly ) );
	}

	[Fact]
	public void ResolveDetailed_Tier4_FlagsAmbiguousTieWhenCandidatesShareSameParentCount()
	{
		string first = this.Touch( "ProjA", "Gearbox", "bracket.SLDPRT" );
		string second = this.Touch( "ProjB", "Gearbox", "bracket.SLDPRT" );
		string assembly = this.Touch( "Top", "robot.SLDASM" );
		SwReferenceResolver resolver = new( this.Vault );

		SwReferenceResolution resolution = resolver.ResolveDetailed( @"C:\cad\Gearbox\bracket.SLDPRT", assembly );
		Assert.Equal( ResolutionTier.VaultSearch, resolution.Tier );
		Assert.Null( resolution.LocalPath );
		Assert.Equal( 1, resolution.SharedParentFolders );
		Assert.True( resolution.IsAmbiguous );
		Assert.True( resolution.RequiresConfirmation );
		Assert.False( resolution.IsConfirmed );
		Assert.NotNull( resolution.AmbiguousCandidates );
		Assert.Equal( 2, resolution.AmbiguousCandidates.Count );
		Assert.Contains( first, resolution.AmbiguousCandidates );
		Assert.Contains( second, resolution.AmbiguousCandidates );
		Assert.Null( resolver.Resolve( @"C:\cad\Gearbox\bracket.SLDPRT", assembly ) );
	}

	[Fact]
	public void ResolveDetailed_Tier4_ConfirmsUniqueMatchSharingParentFolder()
	{
		this.Touch( "Old", "Robot", "bracket.SLDPRT" );
		string wanted = this.Touch( "Library", "Gearbox", "bracket.SLDPRT" );
		string assembly = this.Touch( "Top", "robot.SLDASM" );
		SwReferenceResolver resolver = new( this.Vault );

		SwReferenceResolution resolution = resolver.ResolveDetailed( @"C:\cad\Gearbox\bracket.SLDPRT", assembly );
		Assert.Equal( ResolutionTier.VaultSearch, resolution.Tier );
		Assert.Equal( wanted, resolution.LocalPath );
		Assert.Equal( 1, resolution.SharedParentFolders );
		Assert.False( resolution.IsAmbiguous );
		Assert.False( resolution.RequiresConfirmation );
		Assert.True( resolution.IsConfirmed );
		Assert.Null( resolution.AmbiguousCandidates );
	}

	[Fact]
	public void InvalidateIndex_PicksUpNewlyAddedVaultFiles()
	{
		string assembly = this.Touch( "Top", "robot.SLDASM" );
		SwReferenceResolver resolver = new( this.Vault );

		Assert.Equal( ResolutionTier.Unresolved, resolver.ResolveDetailed( @"C:\cad\Gearbox\late.SLDPRT", assembly ).Tier );

		string added = this.Touch( "Library", "Gearbox", "late.SLDPRT" );
		Assert.Null( resolver.Resolve( @"C:\cad\Gearbox\late.SLDPRT", assembly ) );

		resolver.InvalidateIndex();
		SwReferenceResolution afterInvalidate = resolver.ResolveDetailed( @"C:\cad\Gearbox\late.SLDPRT", assembly );
		Assert.Equal( ResolutionTier.VaultSearch, afterInvalidate.Tier );
		Assert.Equal( added, afterInvalidate.LocalPath );
		Assert.True( afterInvalidate.IsConfirmed );
	}
}

/// <summary>The dependency tree built for a commit, from the SolidWorks 2026 KitBot samples.</summary>
[Collection( SharedStateCollection.Name )]
public class KitBotDependencyTreeTests
{
	[KitBotFact]
	public async Task TopAssembly_ResolvesItsWholeTree_FromForeignPaths()
	{
		string folder = Path.Combine( SwSamples.Root!, SwSamples.KitBotFolder );
		using PwaScope pwa = new( folder );
		HackFile top = new( Path.Combine( folder, "0_Kitbot2026withBumpers.SLDASM" ) );

		var (success, files, broken) = await DependencyScanner.GetFileWithDependenciesAsync( top );
		Assert.True( success, $"broken references: {string.Join( ", ", broken.Select( b => $"{b.Reason} {b.FullPath ?? "(no file)"}" ) )}" );
		Assert.All( files, f => Assert.True( File.Exists( f.FullPath ), f.FullPath ) );

		SwStreamStore store = SwStreamStore.Open( top.FullPath! );
		int treeFiles = Regex.Matches( store.GetText( "swXmlContents/COMPINSTANCETREE" )!, "<swFile " ).Count;
		Assert.Equal( treeFiles, files.Select( f => f.FullPath ).Distinct().Count() );
	}
}