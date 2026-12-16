using System.Text;

using HackPDM.Tests.Operations;

using static HackPDM.Tests.Core.SwStreamStoreChunkTests;

namespace HackPDM.Tests.Core;

/// <summary>Verifies <c>enforce_sandbox_isolation</c> enforcement and opt-out behavior in <see cref="DependencyScanner"/> and <see cref="PdmWorkflowService"/>.</summary>
[Collection( SharedStateCollection.Name )]
public sealed class SandboxIsolationTests
{
	[Fact]
	public void ScanSingle_EnforceTrue_FlagsOutOfVaultChildWithSandboxedDependencyAndOutOfPwa()
	{
		using TempDir root = new( "sandbox-on" );
		string vault = root.SubDir( "PWA" );
		string outside = root.SubDir( "Library" );
		using PwaScope scope = new( vault );

		string outsidePart = WriteModernSwFile( outside, "bolt.SLDPRT" );
		string vaultAsm = WriteModernSwFile( vault, "top.SLDASM", [ outsidePart ] );

		(bool success, List<HackFile> files, List<BrokenDependency> broken) = DependencyScanner.ScanSingle(
			new HackFile( vaultAsm ),
			sharedResolver: new SwReferenceResolver( vault ),
			enforceSandboxIsolation: true );

		Assert.False( success );
		Assert.Empty( files );
		BrokenDependency item = Assert.Single( broken );
		Assert.Equal( Path.GetFullPath( outsidePart ), item.FullPath, PwaPaths.PathComparer );
		Assert.True( item.Reason.HasFlag( HackResult.SandboxedDependency ) );
		Assert.True( item.Reason.HasFlag( HackResult.OutOfPWA ) );
		Assert.False( item.Reason.HasFlag( HackResult.MissingFile ) );
	}

	[Fact]
	public void ScanSingle_EnforceFalse_SkipsExistingOutOfVaultChildAndStopsWalkingItsTree()
	{
		using TempDir root = new( "sandbox-off" );
		string vault = root.SubDir( "PWA" );
		string outside = root.SubDir( "Library" );
		using PwaScope scope = new( vault );

		string nestedMissing = Path.Combine( outside, "missing_nested.SLDPRT" );
		string outsideSubAsm = WriteModernSwFile( outside, "sub_lib.SLDASM", [ nestedMissing ] );
		string vaultPart = WriteModernSwFile( vault, "frame.SLDPRT" );
		string vaultAsm = WriteModernSwFile( vault, "top.SLDASM", [ vaultPart, outsideSubAsm ] );

		(bool success, List<HackFile> files, List<BrokenDependency> broken) = DependencyScanner.ScanSingle(
			new HackFile( vaultAsm ),
			sharedResolver: new SwReferenceResolver( vault ),
			enforceSandboxIsolation: false );

		Assert.True( success );
		Assert.Empty( broken );
		Assert.Equal(
			[ Path.GetFullPath( vaultPart ), Path.GetFullPath( vaultAsm ) ],
			[ .. files.Select( static f => Path.GetFullPath( f.FullPath! ) ).Order( PwaPaths.PathComparer ) ],
			PwaPaths.PathComparer );
		Assert.DoesNotContain(
			files,
			f => PwaPaths.PathComparer.Equals( Path.GetFullPath( f.FullPath! ), Path.GetFullPath( outsideSubAsm ) ) );
	}

	[Fact]
	public void ScanSingle_EnforceFalse_StillFlagsMissingChildrenAndOutOfVaultRoots()
	{
		using TempDir root = new( "sandbox-off-guards" );
		string vault = root.SubDir( "PWA" );
		string outside = root.SubDir( "Library" );
		using PwaScope scope = new( vault );

		string existingLib = WriteModernSwFile( outside, "bolt.SLDPRT" );
		string missingChild = Path.Combine( vault, "Sub", "missing_part.SLDPRT" );
		string vaultAsm = WriteModernSwFile( vault, "top.SLDASM", [ existingLib, missingChild ] );

		(bool asmSuccess, List<HackFile> asmFiles, List<BrokenDependency> asmBroken) = DependencyScanner.ScanSingle(
			new HackFile( vaultAsm ),
			sharedResolver: new SwReferenceResolver( vault ),
			enforceSandboxIsolation: false );

		Assert.False( asmSuccess );
		Assert.Empty( asmFiles );
		BrokenDependency missingBroken = Assert.Single( asmBroken );
		Assert.True( missingBroken.Reason.HasFlag( HackResult.MissingFile ) );
		Assert.False( missingBroken.Reason.HasFlag( HackResult.SandboxedDependency ) );

		string outsideRoot = WriteModernSwFile( outside, "outside_root.SLDPRT" );
		(bool rootSuccess, List<HackFile> rootFiles, List<BrokenDependency> rootBroken) = DependencyScanner.ScanSingle(
			new HackFile( outsideRoot ),
			sharedResolver: new SwReferenceResolver( vault ),
			enforceSandboxIsolation: false );

		Assert.False( rootSuccess );
		Assert.Empty( rootFiles );
		BrokenDependency outRoot = Assert.Single( rootBroken );
		Assert.Equal( HackResult.OutOfPWA, outRoot.Reason );
		Assert.False( outRoot.Reason.HasFlag( HackResult.SandboxedDependency ) );
	}

	[Fact]
	public void ScanSingle_EnforceFalse_StillRejectsSymlinkEscapeInsideVault()
	{
		using SymlinkVaultScope scope = new( "sandbox-symlink" );
		string outsidePart = WriteModernSwFile( scope.Outside, "secret.SLDPRT" );
		string symlinkPart = Path.Combine( scope.Vault, "EscapeLink.SLDPRT" );
		if( !SymlinkVaultScope.TryLinkFile( symlinkPart, outsidePart ) ) {
			return;
		}

		string vaultAsm = WriteModernSwFile( scope.Vault, "top.SLDASM", [ symlinkPart ] );
		(bool success, List<HackFile> files, List<BrokenDependency> broken) = DependencyScanner.ScanSingle(
			new HackFile( vaultAsm ),
			sharedResolver: new SwReferenceResolver( scope.Vault ),
			enforceSandboxIsolation: false );

		Assert.False( success );
		Assert.Empty( files );
		BrokenDependency item = Assert.Single( broken );
		Assert.True( item.Reason.HasFlag( HackResult.OutOfPWA ) );
	}

	[Fact]
	public async Task PdmWorkflowService_CollectCommitFilesAsync_RespectsOdooSettingAndLogsActionableSandboxError()
	{
		using ScopedOdooEnvironment env = new();
		string outsideDir = Directory.CreateDirectory( Path.Combine( Path.GetDirectoryName( env.Vault )!, "Library" ) ).FullName;
		string outsidePart = WriteModernSwFile( outsideDir, "std_washer.SLDPRT" );
		string vaultPart = WriteModernSwFile( env.Vault, "plate.SLDPRT" );
		string vaultAsm = WriteModernSwFile( env.Vault, "assembly.SLDASM", [ vaultPart, outsidePart ] );

		EntryRow[] rows =
		[
			new EntryRow
			{
				Name = "assembly.SLDASM",
				FullName = vaultAsm,
				Type = "sldasm",
				ReprType = EntryReprType.Local,
			},
		];

		OdooDefaults.Instance.Lookups = new OdooLookupCache { EnforceSandboxIsolation = true };
		RecordingReporter blockedReporter = new();
		HashSet<HackFile> blockedFiles = await new PdmWorkflowService( blockedReporter ).CollectCommitFilesAsync( rows );

		Assert.Empty( blockedFiles );
		Assert.Contains(
			blockedReporter.Logs,
			static l => l.Status == StatusMessage.ERROR
				&& l.Message.Contains( nameof( HackResult.SandboxedDependency ), StringComparison.Ordinal )
				&& l.Message.Contains( PdmConstants.EnforceSandboxIsolationKey, StringComparison.Ordinal ) );
		Assert.Contains(
			blockedReporter.Logs,
			static l => l.Status == StatusMessage.ERROR && l.Message == "Commit Terminated" );

		OdooDefaults.Instance.Lookups = new OdooLookupCache { EnforceSandboxIsolation = false };
		RecordingReporter allowedReporter = new();
		HashSet<HackFile> allowedFiles = await new PdmWorkflowService( allowedReporter ).CollectCommitFilesAsync( rows );

		Assert.Equal( 2, allowedFiles.Count );
		Assert.Contains( allowedFiles, static f => string.Equals( f.Name, "assembly.SLDASM", StringComparison.OrdinalIgnoreCase ) );
		Assert.Contains( allowedFiles, static f => string.Equals( f.Name, "plate.SLDPRT", StringComparison.OrdinalIgnoreCase ) );
		Assert.DoesNotContain( allowedFiles, static f => string.Equals( f.Name, "std_washer.SLDPRT", StringComparison.OrdinalIgnoreCase ) );
		Assert.DoesNotContain( allowedReporter.Logs, static l => l.Status == StatusMessage.ERROR );
	}

	private static string WriteModernSwFile( string directory, string fileName, string[]? references = null )
	{
		Directory.CreateDirectory( directory );
		string fullPath = Path.Combine( directory, fileName );
		string[] allPaths = references is { Length: > 0 }
			? [ fullPath, .. references ]
			: [ fullPath ];
		byte[] infoBytes = Encoding.Unicode.GetBytes( string.Join( "\0", allPaths ) + "\0" );
		byte[] fileBytes = Container(
			Chunk( "PreviewPNG", TestKit.MinimalPng ),
			Chunk( "SwDocContentMgr/SwDocContentMgrInfo", infoBytes ) );
		File.WriteAllBytes( fullPath, fileBytes );
		return fullPath;
	}
}