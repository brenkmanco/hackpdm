using System.Text.RegularExpressions;

using HackPDM.Tests.Characterization;

namespace HackPDM.Tests.Core;

/// <summary>Stored SolidWorks references (Windows paths from the saving machine) → local files.</summary>
public sealed class SwReferenceResolverTests : IDisposable
{
	private readonly TempDir _root = new( "refs" );
	private string Vault => _root.Combine( "pwa" );
	public void Dispose() => _root.Dispose();

	private string Touch( params string[] segments ) => _root.WriteText( string.Join( '/', [ "pwa", .. segments ] ), "" );

	[Fact]
	public void PathThroughTheVaultFolder_MapsUnderTheLocalVault_IgnoringCase()
	{
		string shaft = Touch( "Projects", "Parts", "shaft.sldprt" );
		Assert.Equal( shaft, new SwReferenceResolver( Vault ).Resolve( @"D:\Work\PWA\PROJECTS\parts\Shaft.SLDPRT" ) );
	}

	[Fact]
	public void PathFromAnotherMachine_IsFoundNextToTheReferencingFile()
	{
		string assembly = Touch( "Robot", "drive.SLDASM" );
		string wheel = Touch( "Robot", "wheel.SLDPRT" );
		Assert.Equal( wheel, new SwReferenceResolver( Vault ).Resolve( @"C:\Users\someone\Desktop\Robot v2\wheel.SLDPRT", assembly ) );
	}

	[Fact]
	public void SearchingTheVault_PrefersTheCopyInTheMatchingFolder()
	{
		Touch( "Old", "Robot", "bracket.SLDPRT" );
		string wanted = Touch( "Library", "Gearbox", "bracket.SLDPRT" );
		string assembly = Touch( "Top", "robot.SLDASM" );
		Assert.Equal( wanted, new SwReferenceResolver( Vault ).Resolve( @"C:\cad\Gearbox\bracket.SLDPRT", assembly ) );
	}

	[Fact]
	public void MissingReference_IsNull()
	{
		string asm = Touch( "Top", "robot.SLDASM" );
		Assert.Null( new SwReferenceResolver( Vault ).Resolve( @"C:\cad\nowhere.SLDPRT", asm ) );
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
			Enumerable.Range( 0, 16 )
				.Select( _ => Task.Run( () => resolver.Resolve( @"C:\foreign\Gearbox\pinion.SLDPRT" ) ) ) );
		Assert.All( results, r => Assert.Equal( expected, r ) );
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
