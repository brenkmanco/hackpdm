using System.Buffers.Binary;

using static HackPDM.Tests.Core.SwStreamStoreChunkTests;

namespace HackPDM.Tests.Core;

/// <summary>Pure regression tests for H-04, M-11, M-12, and M-16 (no shared static state).</summary>
public sealed class AuditCoreInfraCadPureFixTests
{
	private static readonly Guid UserDefinedFmtId = new( "D5CDD505-2E9C-101B-9397-08002B2CF9AE" );

	// ------------------------------------------------------------------ H-04: OlePropertySet

	[Fact]
	public void OlePropertySet_RepeatedUserDefinedSections_ReadsOnlyFirstSection()
	{
		byte[] singleSection = SyntheticOleBuilder.BuildOlePropertySet(
			[ ( "PartNo", OlePropertySet.VarType.LpStr, "ABC-123" ) ],
			codePage: 1252 );

		// Rebuild header with 10 UserDefined section headers all pointing to the same section payload.
		const int duplicateSections = 10;
		int originalSectionOffset = (int)BinaryPrimitives.ReadUInt32LittleEndian( singleSection.AsSpan( 44 ) );
		byte[] sectionBytes = singleSection[ originalSectionOffset.. ];
		int newSectionOffset = 28 + duplicateSections * 20;
		byte[] crafted = new byte[ newSectionOffset + sectionBytes.Length ];
		BinaryPrimitives.WriteUInt16LittleEndian( crafted.AsSpan( 0 ), 0xFFFE );
		BinaryPrimitives.WriteUInt32LittleEndian( crafted.AsSpan( 24 ), duplicateSections );
		for( int s = 0; s < duplicateSections; s++ ) {
			int off = 28 + s * 20;
			UserDefinedFmtId.TryWriteBytes( crafted.AsSpan( off, 16 ) );
			BinaryPrimitives.WriteUInt32LittleEndian( crafted.AsSpan( off + 16 ), ( uint )newSectionOffset );
		}
		sectionBytes.CopyTo( crafted, newSectionOffset );

		List<(string Name, ushort VarType, object? Value)> props = OlePropertySet.ReadUserDefined( crafted );
		Assert.Single( props );
		Assert.Equal( "PartNo", props[ 0 ].Name );
		Assert.Equal( "ABC-123", props[ 0 ].Value );
	}

	[Fact]
	public void OlePropertySet_DuplicatePidsInDictionary_AreDeduplicated()
	{
		byte[] stream = BuildRawOleSectionWithAliasing(
			dictEntries: [ ( 2u, "PropA" ), ( 2u, "PropA_Dup1" ), ( 2u, "PropA_Dup2" ), ( 3u, "PropB" ) ],
			pidToValueIndex: [ ( 2u, 0 ), ( 3u, 1 ) ],
			stringValues: [ "ValA", "ValB" ] );

		List<(string Name, ushort VarType, object? Value)> props = OlePropertySet.ReadUserDefined( stream );
		Assert.Equal( 2, props.Count );
		Assert.Equal( ("PropA", OlePropertySet.VarType.LpStr, ( object? )"ValA"), props[ 0 ] );
		Assert.Equal( ("PropB", OlePropertySet.VarType.LpStr, ( object? )"ValB"), props[ 1 ] );
	}

	[Fact]
	public void OlePropertySet_AliasedLargeValues_StopsAtDecodedCharBudgetWithoutOom()
	{
		// 500 distinct PIDs all pointing to the same 16 KiB string => 8 MiB if uncapped;
		// budget of 64 KiB chars must stop cleanly after a few properties.
		const int pidCount = 500;
		string sharedPayload = new( 'X', 16_384 );
		List<(uint Pid, string Name)> dict = new( pidCount );
		List<(uint Pid, int ValueIndex)> mapping = new( pidCount );
		for( uint pid = 2; pid < 2 + pidCount; pid++ ) {
			dict.Add( (pid, $"P{pid}") );
			mapping.Add( (pid, 0) );
		}

		byte[] stream = BuildRawOleSectionWithAliasing( dict, mapping, [ sharedPayload ] );

		List<(string Name, ushort VarType, object? Value)> props = OlePropertySet.ReadUserDefined( stream, maxDecodedChars: 65_536 );
		Assert.InRange( props.Count, 1, 5 );
		long totalChars = props.Sum( static p => p.Name.Length + ( p.Value is string s ? s.Length : 0 ) );
		Assert.True( totalChars <= 65_536, $"Expected <= 65536 chars decoded, got {totalChars}." );
	}

	private static byte[] BuildRawOleSectionWithAliasing(
		IReadOnlyList<(uint Pid, string Name)> dictEntries,
		IReadOnlyList<(uint Pid, int ValueIndex)> pidToValueIndex,
		IReadOnlyList<string> stringValues )
	{
		using MemoryStream dictMs = new();
		byte[] u32 = new byte[ 4 ];
		BinaryPrimitives.WriteUInt32LittleEndian( u32, ( uint )dictEntries.Count );
		dictMs.Write( u32 );
		foreach( (uint pid, string name) in dictEntries ) {
			byte[] nameBytes = Encoding.Latin1.GetBytes( name + "\0" );
			BinaryPrimitives.WriteUInt32LittleEndian( u32, pid );
			dictMs.Write( u32 );
			BinaryPrimitives.WriteUInt32LittleEndian( u32, ( uint )nameBytes.Length );
			dictMs.Write( u32 );
			dictMs.Write( nameBytes );
		}
		byte[] dictBlob = dictMs.ToArray();

		byte[] cpBlob = new byte[ 8 ];
		BinaryPrimitives.WriteUInt32LittleEndian( cpBlob.AsSpan( 0 ), OlePropertySet.VarType.I2 );
		BinaryPrimitives.WriteInt16LittleEndian( cpBlob.AsSpan( 4 ), 1252 );

		List<byte[]> valueBlobs = new( stringValues.Count );
		foreach( string val in stringValues ) {
			byte[] raw = Encoding.Latin1.GetBytes( val + "\0" );
			byte[] blob = new byte[ 8 + raw.Length ];
			BinaryPrimitives.WriteUInt32LittleEndian( blob.AsSpan( 0 ), OlePropertySet.VarType.LpStr );
			BinaryPrimitives.WriteUInt32LittleEndian( blob.AsSpan( 4 ), ( uint )raw.Length );
			raw.CopyTo( blob, 8 );
			valueBlobs.Add( blob );
		}

		// Section layout: [size(4), count(4), entries(count * 8), dictBlob, cpBlob, valueBlobs...]
		int entryCount = 2 + pidToValueIndex.Count;
		int dataOffset = 8 + entryCount * 8;
		int dictOffset = dataOffset;
		int cpOffset = dictOffset + dictBlob.Length;
		int[] valueOffsets = new int[ valueBlobs.Count ];
		int cursor = cpOffset + cpBlob.Length;
		for( int i = 0; i < valueBlobs.Count; i++ ) {
			valueOffsets[ i ] = cursor;
			cursor += valueBlobs[ i ].Length;
		}

		byte[] section = new byte[ cursor ];
		BinaryPrimitives.WriteUInt32LittleEndian( section.AsSpan( 0 ), ( uint )section.Length );
		BinaryPrimitives.WriteUInt32LittleEndian( section.AsSpan( 4 ), ( uint )entryCount );
		int tablePos = 8;
		BinaryPrimitives.WriteUInt32LittleEndian( section.AsSpan( tablePos ), 0u );
		BinaryPrimitives.WriteUInt32LittleEndian( section.AsSpan( tablePos + 4 ), ( uint )dictOffset );
		tablePos += 8;
		BinaryPrimitives.WriteUInt32LittleEndian( section.AsSpan( tablePos ), 1u );
		BinaryPrimitives.WriteUInt32LittleEndian( section.AsSpan( tablePos + 4 ), ( uint )cpOffset );
		tablePos += 8;
		foreach( (uint pid, int valIdx) in pidToValueIndex ) {
			BinaryPrimitives.WriteUInt32LittleEndian( section.AsSpan( tablePos ), pid );
			BinaryPrimitives.WriteUInt32LittleEndian( section.AsSpan( tablePos + 4 ), ( uint )valueOffsets[ valIdx ] );
			tablePos += 8;
		}
		dictBlob.CopyTo( section, dictOffset );
		cpBlob.CopyTo( section, cpOffset );
		for( int i = 0; i < valueBlobs.Count; i++ ) {
			valueBlobs[ i ].CopyTo( section, valueOffsets[ i ] );
		}

		byte[] stream = new byte[ 48 + section.Length ];
		BinaryPrimitives.WriteUInt16LittleEndian( stream.AsSpan( 0 ), 0xFFFE );
		BinaryPrimitives.WriteUInt32LittleEndian( stream.AsSpan( 24 ), 1u );
		UserDefinedFmtId.TryWriteBytes( stream.AsSpan( 28, 16 ) );
		BinaryPrimitives.WriteUInt32LittleEndian( stream.AsSpan( 44 ), 48u );
		section.CopyTo( stream, 48 );
		return stream;
	}

	// ------------------------------------------------------------------ M-11: SwFileReader XML DTD Prohibition

	[Fact]
	public void SwFileReader_ParseXml_ProhibitsDtdEntityExpansionAndOverlongXml()
	{
		const string dtdXml =
			"""
			<?xml version="1.0" encoding="utf-8"?>
			<!DOCTYPE Properties [
			  <!ENTITY a "AAAAAAAAAA">
			  <!ENTITY b "&a;&a;&a;&a;&a;&a;&a;&a;&a;&a;">
			]>
			<Properties>
			  <propertySection name="UserDefinedProperties">
			    <property name="Bomb"><lpstr>&b;</lpstr></property>
			  </propertySection>
			</Properties>
			""";

		Assert.Null( SwFileReader.ParseXml( dtdXml ) );

		// Custom properties stream with DTD must be rejected (empty on modern-only, falls back to OLE when OLE stream is present).
		SwStreamStore modernStore = StoreFrom( Chunk( "docProps/custom.xml", dtdXml ) );
		Assert.Empty( SwFileReader.ReadProperties( modernStore, includeConfigurations: false ) );

		byte[] fallbackOle = SyntheticOleBuilder.BuildOlePropertySet(
			[ ( "SafeProp", OlePropertySet.VarType.LpStr, "FromOleFallback" ) ],
			codePage: 1252 );
		byte[] oleBytes = new SyntheticOleBuilder()
			.AddStream( "docProps/custom.xml", Encoding.UTF8.GetBytes( dtdXml ) )
			.AddStream( "\u0005DocumentSummaryInformation", fallbackOle )
			.Build();
		SwStreamStore oleStore = SwStreamStore.FromBytes( oleBytes );

		List<SwFileReader.SwProperty> props = SwFileReader.ReadProperties( oleStore, includeConfigurations: false );
		Assert.Single( props );
		Assert.Equal( "SafeProp", props[ 0 ].Name );
		Assert.Equal( "FromOleFallback", props[ 0 ].Value );

		// Overlong XML must also be rejected cleanly.
		string validXml = "<Properties><propertySection name=\"UserDefinedProperties\" /></Properties>";
		Assert.NotNull( SwFileReader.ParseXml( validXml, maxCharacters: 1024 ) );
		Assert.Null( SwFileReader.ParseXml( validXml, maxCharacters: 16 ) );
	}

	// ------------------------------------------------------------------ M-12: SwStreamStore Budgets & InflateZlb Capacity

	[Fact]
	public void SwStreamStore_ComputeZlbInitialCapacity_CapsUntrustedHeaderHint()
	{
		// A tiny 26-byte ZLB stream claiming 64 MiB uncompressed must NOT allocate 64 MiB upfront.
		int capSmall = SwStreamStore.ComputeZlbInitialCapacity( hinted: 64u * 1024u * 1024u, rawLength: 26 );
		Assert.Equal( 65_536, capSmall );

		int capZero = SwStreamStore.ComputeZlbInitialCapacity( hinted: 0, rawLength: 26 );
		Assert.Equal( 52, capZero );

		int capTightBudget = SwStreamStore.ComputeZlbInitialCapacity( hinted: 64u * 1024u * 1024u, rawLength: 4096, maxOutputBytes: 1024 );
		Assert.Equal( 1024, capTightBudget );
	}

	[Fact]
	public void SwStreamStore_CraftedZlbWithHugeHint_DecompressesWithoutHugeUpfrontAllocation()
	{
		byte[] expected = Encoding.UTF8.GetBytes( "tiny-zlb-payload" );
		byte[] zlb = SyntheticOleBuilder.BuildZlbPayload( expected );
		// Forge header offset 16 (uncompressed size hint) to 64 MiB.
		BinaryPrimitives.WriteUInt32LittleEndian( zlb.AsSpan( 16 ), 64u * 1024u * 1024u );

		byte[] ole = new SyntheticOleBuilder()
			.AddStream( "Config-0-Properties__ZLB", zlb )
			.Build();

		SwStreamStore store = SwStreamStore.FromBytes( ole );
		Assert.Equal( expected, store.Get( "Config-0-Properties" ) );
	}

	[Fact]
	public void SwStreamStore_EnforcesAggregateAndPerStreamDecodedByteBudgets()
	{
		byte[] payloadA = new byte[ 4096 ];
		byte[] payloadB = new byte[ 4096 ];
		byte[] payloadC = new byte[ 4096 ];
		Array.Fill( payloadA, ( byte )'A' );
		Array.Fill( payloadB, ( byte )'B' );
		Array.Fill( payloadC, ( byte )'C' );

		byte[] modernBytes = Container(
			Chunk( "StreamA", payloadA ),
			Chunk( "StreamB", payloadB ),
			Chunk( "StreamC", payloadC ) );

		// Aggregate budget of 9000 bytes allows StreamA (4096) + StreamB (4096) = 8192, but blocks StreamC.
		SwStreamStore modernStore = SwStreamStore.FromBytes( modernBytes, maxTotalDecodedBytes: 9000, maxStreamDecodedBytes: 8192 );
		Assert.Equal( payloadA, modernStore.Get( "StreamA" ) );
		Assert.Equal( payloadB, modernStore.Get( "StreamB" ) );
		Assert.Equal( 8192, modernStore.DecodedBytes );
		Assert.Null( modernStore.Get( "StreamC" ) );
		Assert.Equal( 8192, modernStore.DecodedBytes );

		// Per-stream cap rejects StreamA directly when maxStreamDecodedBytes < 4096.
		SwStreamStore perStreamLimited = SwStreamStore.FromBytes( modernBytes, maxTotalDecodedBytes: 65_536, maxStreamDecodedBytes: 2048 );
		Assert.Null( perStreamLimited.Get( "StreamA" ) );
		Assert.Equal( 0, perStreamLimited.DecodedBytes );

		// Same aggregate enforcement for OLE raw and OLE ZLB streams.
		byte[] oleBytes = new SyntheticOleBuilder()
			.AddStream( "RawA", payloadA )
			.AddZlbStream( "ZlbB", payloadB )
			.Build();
		SwStreamStore oleStore = SwStreamStore.FromBytes( oleBytes, maxTotalDecodedBytes: 5000, maxStreamDecodedBytes: 5000 );
		Assert.Equal( payloadA, oleStore.Get( "RawA" ) );
		Assert.Null( oleStore.Get( "ZlbB" ) );
		Assert.Equal( 4096, oleStore.DecodedBytes );
	}

	// ------------------------------------------------------------------ M-16: GraphFilter PruneSideBranches

	[Fact]
	public void GraphFilter_BothDirection_AcyclicMultiRootBridge_PreservesAncestorSubtree()
	{
		// Roots = [ 1, 2 ], MaxBranchDepth = 2, GraphDirection.Both.
		// Children pass from root 1 visits 3 (1 -> 3), putting 3 in `keep`.
		// Parents pass from root 2 has tall trunk 2 <- 5 <- 6 <- 7 (height 3) and side branch 2 <- 3 <- 4 (off = 1, off = 2).
		// Previously `keep.Add(3)` returned false on the Parents side and dropped node 4!
		DependencyGraph graph = GraphTestKit.Graph(
			[ 1, 2 ],
			[
				( 1, 3 ),
				( 4, 3 ),
				( 3, 2 ),
				( 5, 2 ),
				( 6, 5 ),
				( 7, 6 ),
			] );

		DependencyGraph limited = GraphFilter.Limit( graph, GraphDirection.Both, new GraphLimits { MaxBranchDepth = 2 } );
		int[] ids = [ .. limited.Nodes.Select( static n => n.Id ).Order() ];
		Assert.Contains( 3, ids );
		Assert.Contains( 4, ids );
		Assert.Equal( [ 1, 2, 3, 4, 5, 6, 7 ], ids );
	}

	[Fact]
	public void GraphFilter_BothDirection_CycleNodeWithUpstreamAncestor_PreservesAncestorSubtree()
	{
		// Root = [ 10 ], MaxBranchDepth = 2, GraphDirection.Both.
		// Cycle 10 -> 20 -> 30 -> 10 adds 10, 20, 30 during Children pass.
		// Parents pass from 10 has tall trunk 10 <- 1 <- 2 <- 3 (height 3) and side branch 10 <- 30 <- 40 (off = 1, off = 2).
		DependencyGraph graph = GraphTestKit.Graph(
			[ 10 ],
			[
				( 10, 20 ),
				( 20, 30 ),
				( 30, 10 ),
				( 40, 30 ),
				( 1, 10 ),
				( 2, 1 ),
				( 3, 2 ),
			] );

		DependencyGraph limited = GraphFilter.Limit( graph, GraphDirection.Both, new GraphLimits { MaxBranchDepth = 2 } );
		int[] ids = [ .. limited.Nodes.Select( static n => n.Id ).Order() ];
		Assert.Contains( 40, ids );
		Assert.Equal( [ 1, 2, 3, 10, 20, 30, 40 ], ids );
	}
}

/// <summary>Regression tests for M-10, M-15, and M-17 that touch shared static state.</summary>
[Collection( SharedStateCollection.Name )]
public sealed class AuditCoreInfraCadSharedStateFixTests : IDisposable
{
	private readonly TempDir _tempDir = new( "audit-core-infra-cad" );
	private readonly ICredentialStore? _previousPlatformStore = CrossPlatformCredentialManager.PlatformStore;

	public AuditCoreInfraCadSharedStateFixTests()
	{
		HackLogger.FlushAsync().GetAwaiter().GetResult();
		HackLogger.ResetToDefaults();
		HackLogger.Configure( this._tempDir.Path, HackLogLevel.Debug, maxFileBytes: 1024 * 1024, maxRetainedFiles: 5 );
		CrossPlatformCredentialManager.ClearSessionStore();
	}

	public void Dispose()
	{
		TestKit.TryIgnore( () => HackLogger.FlushAsync().GetAwaiter().GetResult() );
		HackLogger.ResetToDefaults();
		CrossPlatformCredentialManager.ClearSessionStore();
		CrossPlatformCredentialManager.PlatformStore = this._previousPlatformStore;
		this._tempDir.Dispose();
	}

	// ------------------------------------------------------------------ M-10: HackLogger Bounded Channel & Crash Dump

	[Fact]
	public async Task HackLogger_BoundedChannel_DropsOverflowTracksCountLogsRecoveryAndWritesCrashDumpSynchronously()
	{
		const int overflow = 25;
		string? crashDumpPath;
		using( HackLogger.PauseWriterForTests() ) {
			// Wait for the writer to park on the pause gate by writing one entry, then fill capacity + overflow.
			for( int i = 0; i < HackLogger.DefaultChannelCapacity + overflow; i++ ) {
				HackLogger.Info( "Storm", $"Flood message {i}" );
			}

			Assert.True( HackLogger.DroppedEntryCount >= overflow - 1, $"Expected dropped entries >= {overflow - 1}, got {HackLogger.DroppedEntryCount}." );

			// Even while the bounded queue is full and paused, WriteCrashDump MUST write the critical entry synchronously to the rolling log.
			Exception fatal = new InvalidOperationException( "FatalCrashMarker_M10" );
			crashDumpPath = HackLogger.WriteCrashDump( "CrashSource_M10", fatal );
			Assert.NotNull( crashDumpPath );
			Assert.True( File.Exists( crashDumpPath ) );

			string rollingBeforeResume = string.Concat( Directory.GetFiles( this._tempDir.Path, "hackpdm-*.log" ).Select( File.ReadAllText ) );
			Assert.Contains( "FatalCrashMarker_M10", rollingBeforeResume );
			Assert.Contains( "[CRT]", rollingBeforeResume );
		}

		await HackLogger.FlushAsync().WaitAsync( TimeSpan.FromSeconds( 10 ) );

		string rollingAfterResume = string.Concat( Directory.GetFiles( this._tempDir.Path, "hackpdm-*.log" ).Select( File.ReadAllText ) );
		Assert.Contains( "Log queue full", rollingAfterResume );
		Assert.Contains( "dropped", rollingAfterResume );
	}

	// ------------------------------------------------------------------ M-15: CrossPlatformCredentialManager

	private sealed class HookableKeychain : ICredentialStore
	{
		public bool Reachable { get; set; } = true;
		public Dictionary<string, StoredCredential> Items { get; } = [];
		public Action<string, string, string>? OnWrite { get; set; }
		public string Name => "hookable keychain";

		public StoredCredential? Read( string target )
		{
			return this.Reachable && this.Items.TryGetValue( target, out StoredCredential? c ) ? c : null;
		}

		public bool Write( string target, string userName, string password )
		{
			this.OnWrite?.Invoke( target, userName, password );
			if( !this.Reachable ) {
				return false;
			}
			this.Items[ target ] = new( userName, password );
			return true;
		}

		public bool Delete( string target )
		{
			if( !this.Reachable ) {
				return false;
			}
			_ = this.Items.Remove( target );
			return true;
		}
	}

	[Fact]
	public void ReadCredential_MigrationRace_DoesNotDeleteNewerConcurrentSessionEntry()
	{
		const string target = "HackPDM-RaceTarget";
		HookableKeychain keychain = new();
		CrossPlatformCredentialManager.PlatformStore = keychain;
		CrossPlatformCredentialManager.WriteSession( target, "alice", "old-pass" );

		bool injected = false;
		keychain.OnWrite = ( t, _, _ ) => {
			if( !injected ) {
				injected = true;
				// Simulate a concurrent WriteCredential fallback replacing the session entry while migration is in flight.
				CrossPlatformCredentialManager.WriteSession( t, "alice", "newer-pass" );
			}
		};

		(string? UserName, string? Password)? firstRead = CrossPlatformCredentialManager.ReadCredential( target );
		Assert.Equal( ("alice", "old-pass"), firstRead );

		// The newer session entry MUST still be intact and degraded state preserved.
		Assert.Equal( ("alice", "newer-pass"), CrossPlatformCredentialManager.ReadSession( target ) );
		Assert.True( CrossPlatformCredentialManager.IsDegraded );

		// Next read migrates the newer password cleanly and clears degraded state.
		(string? UserName, string? Password)? secondRead = CrossPlatformCredentialManager.ReadCredential( target );
		Assert.Equal( ("alice", "newer-pass"), secondRead );
		Assert.Null( CrossPlatformCredentialManager.ReadSession( target ) );
		Assert.Equal( new StoredCredential( "alice", "newer-pass" ), keychain.Items[ target ] );
		Assert.False( CrossPlatformCredentialManager.IsDegraded );
	}

	[Fact]
	public async Task DeleteCredential_WhenPlatformDeleteFailsOnKeychainEntry_ReturnsFalseLogsAndRetainsDegradedStatus()
	{
		const string target = "HackPDM-DeleteFailTarget";
		HookableKeychain keychain = new();
		CrossPlatformCredentialManager.PlatformStore = keychain;

		CrossPlatformCredentialManager.WriteCredential( target, "bob", "secret-1" );
		Assert.False( CrossPlatformCredentialManager.IsDegraded );

		// Keychain becomes unreachable before delete.
		keychain.Reachable = false;
		bool deleted = CrossPlatformCredentialManager.DeleteCredential( target );
		Assert.False( deleted );
		Assert.True( CrossPlatformCredentialManager.IsDegraded );
		Assert.NotNull( CrossPlatformCredentialManager.DegradedWarning );
		Assert.Contains( "could not delete", CrossPlatformCredentialManager.DegradedWarning, StringComparison.OrdinalIgnoreCase );

		await HackLogger.FlushAsync().WaitAsync( TimeSpan.FromSeconds( 5 ) );
		string logs = string.Concat( Directory.GetFiles( this._tempDir.Path, "hackpdm-*.log" ).Select( File.ReadAllText ) );
		Assert.Contains( "[Credentials]", logs );
		Assert.Contains( "could not delete", logs, StringComparison.OrdinalIgnoreCase );

		// Once keychain recovers, DeleteCredential succeeds and clears degraded state.
		keychain.Reachable = true;
		Assert.True( CrossPlatformCredentialManager.DeleteCredential( target ) );
		Assert.False( CrossPlatformCredentialManager.IsDegraded );
		Assert.Null( CrossPlatformCredentialManager.DegradedWarning );
	}

	// ------------------------------------------------------------------ M-17: SwDocMgr & SolidWorksUtil

	[Fact]
	public void SolidWorksUtil_ExplicitOverrideAndEmptyKey_ResetsCleanlyToSwFileReader()
	{
		ISwDocumentReader prevDocMgr = SolidWorksUtil.DocMgr;
		OdooLookupCache prevLookups = OdooDefaults.Instance.Lookups;
		try {
			SolidWorksUtil.Reset();
			OdooDefaults.Instance.Lookups = prevLookups with { SwApi = "" };
			Assert.IsType<SwFileReader>( SolidWorksUtil.DocMgr );

			// Explicit ISwDocumentReader test double overrides lazy lookup without production test hooks.
			StubSwDocumentReader stubReader = new();
			SolidWorksUtil.DocMgr = stubReader;
			OdooDefaults.Instance.Lookups = prevLookups with { SwApi = "REVOKED-KEY" };
			Assert.Same( stubReader, SolidWorksUtil.DocMgr );

			// Reset clears the explicit override and re-evaluates the current key (SwDocMgr if installed, else SwFileReader).
			SolidWorksUtil.Reset();
			ISwDocumentReader evaluated = SolidWorksUtil.DocMgr;
			Assert.NotNull( evaluated );

			// Switching to empty SwApi clears any cached COM handle and falls back to SwFileReader.
			OdooDefaults.Instance.Lookups = prevLookups with { SwApi = "" };
			Assert.IsType<SwFileReader>( SolidWorksUtil.DocMgr );
		} finally {
			OdooDefaults.Instance.Lookups = prevLookups;
			SolidWorksUtil.DocMgr = prevDocMgr;
			SolidWorksUtil.Reset();
		}
	}

	private sealed class StubSwDocumentReader : ISwDocumentReader
	{
		public List<string[]>? GetDependencies( string fileName, bool deep = false, bool noInterrupt = false )
		{
			return [];
		}

		public List<Tuple<string, string, string, object>>? GetProperties( string fileName )
		{
			return [];
		}

		public byte[]? GetPreviewPng( string fileName )
		{
			return null;
		}
	}
}