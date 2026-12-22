using HackPDM.FileManager;

namespace HackPDM.Tests.Core;

public sealed class InspectorNavTests
{
	[Theory]
	[InlineData( "root / Assemblies / Frame", new[] { "Assemblies", "Frame" } )]
	[InlineData( "Assemblies\\Frame", new[] { "Assemblies", "Frame" } )]
	[InlineData( "root\\Assemblies\\Frame", new[] { "Assemblies", "Frame" } )]
	[InlineData( "root", new string[ 0 ] )]
	[InlineData( "", new string[ 0 ] )]
	[InlineData( null, new string[ 0 ] )]
	public void PwaPaths_Segments_NormalizesRelatedEntryBasePaths( string? basePath, string[] expected )
	{
		string[] actual = PwaPaths.Segments( basePath );
		Assert.Equal( expected, actual );
	}

	[Fact]
	public void HpVersion_WinPathway_PrefersDirIdNameThenDirectoryCompleteNameThenWindowsCompleteName()
	{
		HpVersion fromDirId = new()
		{
			name = "Bracket.sldprt",
			dir_id = new Many2One { id = 12, name = "root / Parts / Brackets" },
		};
		fromDirId.CompleteConstruction();
		Assert.Equal( Path.Combine( "Parts", "Brackets" ), fromDirId.WinPathway );

		HpVersion fromHashed = new()
		{
			name = "Plate.sldprt",
		};
		fromHashed.HashedValues[ "directory_complete_name" ] = "root / Parts / Plates";
		fromHashed.CompleteConstruction();
		Assert.Equal( Path.Combine( "Parts", "Plates" ), fromHashed.WinPathway );

		HpVersion fromRoot = new()
		{
			name = "Top.sldasm",
		};
		fromRoot.HashedValues[ "directory_complete_name" ] = "root";
		fromRoot.CompleteConstruction();
		Assert.Equal( string.Empty, fromRoot.WinPathway );

		HpVersion fromWindowsName = new()
		{
			name = "Pin.sldprt",
			windows_complete_name = @"root\Hardware\Pins\Pin.sldprt",
		};
		fromWindowsName.CompleteConstruction();
		Assert.Equal( Path.Combine( "Hardware", "Pins" ), fromWindowsName.WinPathway );
	}

	[Fact]
	public void QueryEntryDetails_ShapeRelatedRows_OrdersDescendingAndPreservesLocateFields()
	{
		HpVersion older = new() { id = 10, name = "Older.sldasm" };
		older.HashedValues[ "directory_complete_name" ] = "root / Old";
		older.CompleteConstruction();

		HpVersion newer = new() { id = 25, name = "Newer.sldasm" };
		newer.HashedValues[ "directory_complete_name" ] = "root / Assemblies / Top";
		newer.CompleteConstruction();

		List<ParentRow> parents = QueryEntryDetails.ShapeRelatedRows(
			[ older, newer ],
			static v => new ParentRow { Version = v.id ?? 0, Name = v.name, BasePath = v.WinPathway },
			static r => r.Version );

		Assert.Equal( 2, parents.Count );
		Assert.Equal( 25, parents[ 0 ].Version );
		Assert.Equal( "Newer.sldasm", parents[ 0 ].Name );
		Assert.Equal( Path.Combine( "Assemblies", "Top" ), parents[ 0 ].BasePath );
		Assert.Equal( 10, parents[ 1 ].Version );

		List<ChildrenRow> children = QueryEntryDetails.ShapeRelatedRows(
			[ older, newer ],
			static v => new ChildrenRow { Version = v.id ?? 0, Name = v.name, BasePath = v.WinPathway ?? string.Empty },
			static r => r.Version );

		Assert.Equal( 2, children.Count );
		Assert.Equal( 25, children[ 0 ].Version );
		Assert.Equal( "Newer.sldasm", children[ 0 ].Name );
		Assert.Equal( Path.Combine( "Assemblies", "Top" ), children[ 0 ].BasePath );
	}

	[Fact]
	public void ActionRules_CanUploadPreview_EnforcesSingleCommittedEntryAndOptionalHistoryVersion()
	{
		EntryRow committed = new() { Id = 1, LatestId = 42, Status = FileStatus.Ok, Name = "Part.sldprt" };
		EntryRow noLatestWithHistory = new() { Id = 2, LatestId = null, Status = FileStatus.Ok, Name = "Part2.sldprt" };
		EntryRow localOnly = new() { Id = null, LatestId = null, Status = FileStatus.Lo, Name = "Local.sldprt" };
		EntryRow deleted = new() { Id = 3, LatestId = 99, Status = FileStatus.Ds, Name = "Deleted.sldprt" };

		Assert.True( ActionRules.CanUploadPreview( [ committed ] ) );
		Assert.True( ActionRules.CanUploadPreview( [ committed ], selectedHistoryVersionId: 17 ) );
		Assert.False( ActionRules.CanUploadPreview( [ noLatestWithHistory ], selectedHistoryVersionId: null ) );
		Assert.True( ActionRules.CanUploadPreview( [ noLatestWithHistory ], selectedHistoryVersionId: 17 ) );
		Assert.False( ActionRules.CanUploadPreview( [ localOnly ], selectedHistoryVersionId: 17 ) );
		Assert.False( ActionRules.CanUploadPreview( [ deleted ], selectedHistoryVersionId: 17 ) );
		Assert.False( ActionRules.CanUploadPreview( [ committed, noLatestWithHistory ], selectedHistoryVersionId: 17 ) );
		Assert.False( ActionRules.CanUploadPreview( [ committed ], selectedHistoryVersionId: 17, isOperationBusy: true ) );
	}
}