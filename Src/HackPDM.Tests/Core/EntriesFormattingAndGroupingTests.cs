using System.Globalization;
using System.Text.Json;

using HackPDM.FileManager;

namespace HackPDM.Tests.Core;

public sealed class EntriesFormattingAndGroupingTests : IDisposable
{
	private readonly TempDir _dir = new( "entries-grouping", create: false );

	private string SettingsPath => this._dir.Combine( "config", "settings.json" );

	public void Dispose() => this._dir.Dispose();

	[Fact]
	public void OdooEntryColumns_DefaultsToUngrouped_WithStatusWidth80()
	{
		OdooEntryColumns columns = new();
		Assert.False( columns.GroupingEnabled );
		Assert.Equal( nameof( EntryRow.Status ), columns.GroupBy.FieldName );
		Assert.Equal( 80, columns.Columns[ nameof( EntryRow.Status ) ]!.Column.Width );

		ResolvedColumnSpec narrowStatus = ColumnRules.ResolveColumn(
			nameof( EntryRow.Status ),
			new OdooEntryColumnID
			{
				BindingPath = nameof( EntryRow.Status ),
				Column = new OdooEntryColumn { Header = "Status", DisplayIndex = 3, Width = 60 },
			},
			null );
		Assert.Equal( 80, narrowStatus.Width );
	}

	[Fact]
	public void GroupingPreference_DefaultsUngrouped_AndPersistsEnabledAndDisabledAcrossReloads()
	{
		// Fresh settings with no UiConfig entry -> defaults to ungrouped.
		JsonFileSettingsProvider fresh = new( this.SettingsPath );
		AppUiConfig freshConfig = LoadUiConfig( fresh );
		Assert.False( freshConfig.ColumnsSettings.GroupingEnabled );

		// Settings JSON with ColumnSettings omitting GroupingEnabled -> still defaults to ungrouped.
		JsonElement partialElement = JsonDocument.Parse(
			"""{"ColumnSettings":{"GroupBy":{"FieldName":"Type","SortDirection":"Ascending"}}}""" )
			.RootElement.Clone();
		fresh.SetOrThrow( "UiConfig", partialElement );
		AppUiConfig partialReload = LoadUiConfig( new JsonFileSettingsProvider( this.SettingsPath ) );
		Assert.False( partialReload.ColumnsSettings.GroupingEnabled );
		Assert.Equal( nameof( EntryRow.Type ), partialReload.ColumnsSettings.GroupBy.FieldName );

		// User enables grouping and chooses LocalDate -> persists across reload.
		partialReload.ColumnsSettings.GroupingEnabled = true;
		partialReload.ColumnsSettings.GroupBy.FieldName = nameof( EntryRow.LocalDate );
		SaveUiConfig( new JsonFileSettingsProvider( this.SettingsPath ), partialReload );

		AppUiConfig enabledReload = LoadUiConfig( new JsonFileSettingsProvider( this.SettingsPath ) );
		Assert.True( enabledReload.ColumnsSettings.GroupingEnabled );
		Assert.Equal( nameof( EntryRow.LocalDate ), enabledReload.ColumnsSettings.GroupBy.FieldName );

		// User disables grouping again -> persists ungrouped across reload while retaining GroupBy field.
		enabledReload.ColumnsSettings.GroupingEnabled = false;
		SaveUiConfig( new JsonFileSettingsProvider( this.SettingsPath ), enabledReload );

		AppUiConfig disabledReload = LoadUiConfig( new JsonFileSettingsProvider( this.SettingsPath ) );
		Assert.False( disabledReload.ColumnsSettings.GroupingEnabled );
		Assert.Equal( nameof( EntryRow.LocalDate ), disabledReload.ColumnsSettings.GroupBy.FieldName );
	}

	[Fact]
	public void ResolveInitialGrouping_UsesUngroupedDefault_RestoresSavedPreference_AndPreservesSession()
	{
		(bool enabledDefault, string fieldDefault) = EntryListRules.ResolveInitialGrouping(
			savedColumns: null,
			sessionGroupingEnabled: null,
			sessionGroupField: null );
		Assert.False( enabledDefault );
		Assert.Equal( nameof( EntryRow.Status ), fieldDefault );

		OdooEntryColumns savedEnabled = new()
		{
			GroupingEnabled = true,
			GroupBy = new GroupByField { FieldName = nameof( EntryRow.Type ) },
		};
		(bool enabledSaved, string fieldSaved) = EntryListRules.ResolveInitialGrouping(
			savedEnabled,
			sessionGroupingEnabled: null,
			sessionGroupField: null );
		Assert.True( enabledSaved );
		Assert.Equal( nameof( EntryRow.Type ), fieldSaved );

		OdooEntryColumns savedInvalidField = new()
		{
			GroupingEnabled = true,
			GroupBy = new GroupByField { FieldName = "NotARealField" },
		};
		(bool enabledFallback, string fieldFallback) = EntryListRules.ResolveInitialGrouping(
			savedInvalidField,
			sessionGroupingEnabled: null,
			sessionGroupField: null );
		Assert.True( enabledFallback );
		Assert.Equal( nameof( EntryRow.Status ), fieldFallback );

		(bool sessionEnabled, string sessionField) = EntryListRules.ResolveInitialGrouping(
			savedEnabled,
			sessionGroupingEnabled: false,
			sessionGroupField: nameof( EntryRow.Checkout ) );
		Assert.False( sessionEnabled );
		Assert.Equal( nameof( EntryRow.Checkout ), sessionField );
	}

	[Fact]
	public void ByteSizeAndFileSizeFormatting_HandlesZeroNegativeBoundariesAndLargeValues()
	{
		Assert.Equal( "0 B", ByteSize.Format( 0 ) );
		Assert.Equal( "0 B", ByteSize.Format( -42 ) );
		Assert.Equal( "512 B", ByteSize.Format( 512 ) );
		Assert.Equal( "1 KB", ByteSize.Format( 1024 ) );
		Assert.Equal( "1 MB", ByteSize.Format( 1048575 ) );
		Assert.Equal( "1 GB", ByteSize.Format( 1073741823 ) );
		Assert.Equal( "1 PB", ByteSize.Format( 1125899906842624L ) );
		Assert.Equal( "2 PB", ByteSize.Format( 2L * 1125899906842624L ) );

		Assert.Equal( string.Empty, EntryListRules.FormatFileSize( null ) );
		Assert.Equal( string.Empty, EntryListRules.FormatFileSize( -1 ) );
		Assert.Equal( "0 B", EntryListRules.FormatFileSize( 0 ) );
		Assert.Equal( "1 MB", EntryListRules.FormatFileSize( 1048576 ) );
	}

	[Fact]
	public void EntryTypeFormatting_NormalizesDotsCaseWhitespace_AndGroupsConsistently()
	{
		Assert.Equal( string.Empty, EntryListRules.FormatType( null ) );
		Assert.Equal( string.Empty, EntryListRules.FormatType( "   " ) );
		Assert.Equal( string.Empty, EntryListRules.FormatType( "..." ) );
		Assert.Equal( "sldprt", EntryListRules.FormatType( ".SLDPRT" ) );
		Assert.Equal( "sldprt", EntryListRules.FormatType( " .SldPrt " ) );
		Assert.Equal( "sldprt", EntryListRules.FormatType( "sldprt" ) );

		Func<EntryRow, IComparable?> typeGroupKey = EntryListRules.ResolveGroupKeySelector( nameof( EntryRow.Type ) )!;
		EntryRow remoteRow = new() { Name = "bracket.SLDPRT", Type = ".SLDPRT" };
		EntryRow localRow = new() { Name = "plate.sldprt", Type = "sldprt" };
		Assert.Equal( typeGroupKey( localRow ), typeGroupKey( remoteRow ) );
		Assert.Equal( "sldprt", EntryListRules.FormatGroupKey( typeGroupKey( remoteRow ), nameof( EntryRow.Type ) ) );
		Assert.Equal( EntryListRules.EmptyGroupLabel, EntryListRules.FormatGroupKey( "", nameof( EntryRow.Type ) ) );

		EntryListResult listResult = new(
			[
				new EntryRow { Name = "z.txt", Type = "txt" },
				remoteRow,
				new EntryRow { Name = "a.asm", Type = ".ASM" },
			],
			RemoteCount: 3,
			LocalOnlyCount: 0,
			LocalAndRemoteCount: 0 );
		PreparedEntriesPresentation sorted = EntryListRules.PreparePresentation(
			listResult,
			( nameof( EntryRow.Type ), false ) );
		Assert.Equal( [ "a.asm", "bracket.SLDPRT", "z.txt" ], sorted.Rows.Select( static r => r.Name ) );
	}

	[Fact]
	public void StatusAndDateAndGroupHeaderFormatting_ProducesReadableTimezoneSafeOutput()
	{
		Assert.Equal( "No Ver", EntryListRules.FormatStatusCode( FileStatus.NoVersions ) );
		Assert.Equal( "Ok", EntryListRules.FormatStatusCode( FileStatus.Ok ) );
		Assert.Equal( "Cm — Checked Out (Me)", EntryListRules.DescribeStatus( FileStatus.Cm ) );
		Assert.Equal( "No Versions", EntryListRules.DescribeStatus( FileStatus.NoVersions ) );

		Assert.Equal( "Cm — Checked Out (Me)", EntryListRules.FormatGroupKey( FileStatus.Cm, nameof( EntryRow.Status ) ) );
		Assert.Equal( "Ok — Latest (In Sync)", EntryListRules.FormatGroupKey( "Ok", nameof( EntryRow.Status ) ) );
		Assert.Equal( "1 MB", EntryListRules.FormatGroupKey( 1048576L, nameof( EntryRow.Size ) ) );
		Assert.Equal( EntryListRules.EmptyGroupLabel, EntryListRules.FormatGroupKey( -5L, nameof( EntryRow.Size ) ) );
		Assert.Equal( EntryListRules.EmptyGroupLabel, EntryListRules.FormatGroupKey( null, nameof( EntryRow.Status ) ) );

		Assert.Equal( "Local Date", EntryListRules.FormatGroupFieldLabel( nameof( EntryRow.LocalDate ) ) );
		Assert.Equal( "Remote Date", EntryListRules.FormatGroupFieldLabel( nameof( EntryRow.RemoteDate ) ) );
		Assert.Equal( "Latest Version", EntryListRules.FormatGroupFieldLabel( nameof( EntryRow.LatestId ) ) );
		Assert.Equal( "Status", EntryListRules.FormatGroupFieldLabel( nameof( EntryRow.Status ) ) );

		Assert.Equal( string.Empty, EntryListRules.FormatLocalDate( null, CultureInfo.InvariantCulture ) );
		Assert.Equal( string.Empty, EntryListRules.FormatLocalDate( DateTime.MinValue, CultureInfo.InvariantCulture ) );

		Func<EntryRow, IComparable?> remoteDateKey = EntryListRules.ResolveGroupKeySelector( nameof( EntryRow.RemoteDate ) )!;
		Assert.Null( remoteDateKey( new EntryRow { RemoteDate = null } ) );
		Assert.Null( remoteDateKey( new EntryRow { RemoteDate = DateTime.MinValue } ) );

		DateTime[] utcSamples =
		[
			new( 2026, 12, 22, 0, 30, 0, DateTimeKind.Utc ),
			new( 2026, 12, 22, 6, 0, 0, DateTimeKind.Utc ),
			new( 2026, 12, 22, 12, 0, 0, DateTimeKind.Utc ),
			new( 2026, 12, 22, 18, 0, 0, DateTimeKind.Utc ),
			new( 2026, 12, 22, 23, 30, 0, DateTimeKind.Utc ),
		];
		foreach( DateTime utcSample in utcSamples ) {
			EntryRow row = new() { RemoteDate = utcSample };
			IComparable? key = remoteDateKey( row );
			string groupHeader = EntryListRules.FormatGroupKey( key, nameof( EntryRow.RemoteDate ) );
			string expectedLocalDay = EntryListRules.ToLocalDateTime( utcSample ).ToString( "yyyy-MM-dd", CultureInfo.InvariantCulture );
			Assert.Equal( expectedLocalDay, groupHeader );
		}
	}

	private static AppUiConfig LoadUiConfig( JsonFileSettingsProvider settings )
	{
		JsonElement raw = settings.Get<JsonElement>( "UiConfig" );
		if( raw.ValueKind != JsonValueKind.Object ) {
			return new AppUiConfig();
		}
		return raw.Deserialize<AppUiConfig>( AppUiConfig.JsonOptions ) ?? new AppUiConfig();
	}

	private static void SaveUiConfig( JsonFileSettingsProvider settings, AppUiConfig config )
	{
		settings.SetOrThrow( "UiConfig", JsonSerializer.SerializeToElement( config, AppUiConfig.JsonOptions ) );
	}
}