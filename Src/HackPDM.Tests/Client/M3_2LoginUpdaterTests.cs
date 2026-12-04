using HackPDM.Login;

namespace HackPDM.Tests.Client;

public sealed class M3_2LoginUpdaterTests
{
	private const string ValidSha = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

	[Fact]
	public void AppendCapped_CapsAt200Messages_UpdatesCounts_EvictsFiltered_AndClearsSelected()
	{
		List<BasicStatusMessage> oStatus = [];
		List<BasicStatusMessage> filtered = [];
		StatusCounts counts = default;
		static bool AllMatch( BasicStatusMessage _ ) => true;

		BasicStatusMessage? firstEvictedTarget = null;
		for( int i = 0; i < 250; i++ )
		{
			StatusMessage level = ( i % 3 ) switch
			{
				0 => StatusMessage.ERROR,
				1 => StatusMessage.WARNING,
				_ => StatusMessage.INFO,
			};
			BasicStatusMessage entry = new()
			{
				Status = level,
				Category = ProfileStatusCategory.Login,
				Message = $"msg-{i}",
			};
			if( i == 0 )
				firstEvictedTarget = entry;

			BasicStatusMessage? selected = i == 200 ? firstEvictedTarget : null;
			ProfileStatusLogic.AppendCapped( oStatus, filtered, ref counts, entry, AllMatch, selected, out bool clearSelected );
			if( i == 200 )
				Assert.True( clearSelected );
		}

		Assert.Equal( ProfileStatusLogic.MaxStatusMessages, oStatus.Count );
		Assert.Equal( ProfileStatusLogic.MaxStatusMessages, filtered.Count );
		Assert.Equal( "msg-50", oStatus[ 0 ].Message );
		Assert.Equal( "msg-249", oStatus[ ^1 ].Message );
		Assert.Equal( "msg-249", filtered[ 0 ].Message );
		Assert.Equal( "msg-50", filtered[ ^1 ].Message );
		Assert.Equal( ProfileStatusLogic.MaxStatusMessages, counts.Error + counts.Warning + counts.Info );

		// Messages 50..249: count of 200 items starting at 50 (50%3 == 2 => INFO)
		int expectedErrors = Enumerable.Range( 50, 200 ).Count( idx => idx % 3 == 0 );
		int expectedWarnings = Enumerable.Range( 50, 200 ).Count( idx => idx % 3 == 1 );
		int expectedInfo = Enumerable.Range( 50, 200 ).Count( idx => idx % 3 == 2 );
		Assert.Equal( expectedErrors, counts.Error );
		Assert.Equal( expectedWarnings, counts.Warning );
		Assert.Equal( expectedInfo, counts.Info );
	}

	[Fact]
	public void SyncCapped_RetainsLatest200_AndClearsMissingSelectedMessage()
	{
		List<BasicStatusMessage> source = [];
		for( int i = 0; i < 230; i++ )
		{
			source.Add( new BasicStatusMessage
			{
				Status = i % 2 == 0 ? StatusMessage.ERROR : StatusMessage.INFO,
				Category = ProfileStatusCategory.Connection,
				Message = $"sync-{i}",
			} );
		}

		List<BasicStatusMessage> oStatus = [];
		List<BasicStatusMessage> filtered = [];
		StatusCounts counts = ProfileStatusLogic.SyncCapped(
			source,
			capped => { oStatus.Clear(); oStatus.AddRange( capped ); },
			filt => { filtered.Clear(); filtered.AddRange( filt ); },
			static m => m.Status == StatusMessage.ERROR,
			selectedMessage: source[ 0 ],
			out bool clearSelected );

		Assert.True( clearSelected );
		Assert.Equal( 200, oStatus.Count );
		Assert.Equal( "sync-30", oStatus[ 0 ].Message );
		Assert.Equal( 100, counts.Error );
		Assert.Equal( 100, counts.Info );
		Assert.Equal( 100, filtered.Count );
		Assert.Equal( "sync-228", filtered[ 0 ].Message );
	}

	[Fact]
	public void ResolveServerUpdateInfo_RejectsIncompatibleOrInvalidLatestVersion_OnMandatoryAndOptionalUpdates()
	{
		Version current = new( 1, 0, 0 );

		// Mandatory update with incompatible client_latest_version (1.2.0 fails >=2.0.0) -> rejected!
		UpdateInfo? badMandatory = UpdatePolicyLogic.ResolveServerUpdateInfo(
			current,
			requiredRequirement: ">=2.0.0",
			latestVersion: "1.2.0",
			downloadUrl: "https://example.com/hackpdm-1.2.0.exe",
			rawSha256: ValidSha,
			isMandatory: true,
			out string? badMandatoryReason );
		Assert.Null( badMandatory );
		Assert.NotNull( badMandatoryReason );

		// Mandatory update with unparseable client_latest_version -> rejected!
		UpdateInfo? unparseable = UpdatePolicyLogic.ResolveServerUpdateInfo(
			current,
			requiredRequirement: ">=2.0.0",
			latestVersion: "not-a-version",
			downloadUrl: "https://example.com/hackpdm.exe",
			rawSha256: ValidSha,
			isMandatory: true,
			out string? unparseableReason );
		Assert.Null( unparseable );
		Assert.NotNull( unparseableReason );

		// Version containing embedded whitespace (which Version.TryParse normally tolerates) -> rejected!
		UpdateInfo? embeddedWhitespace = UpdatePolicyLogic.ResolveServerUpdateInfo(
			current,
			requiredRequirement: ">=2.0.0",
			latestVersion: "2.1 .0",
			downloadUrl: "https://example.com/hackpdm-2.1.0.exe",
			rawSha256: ValidSha,
			isMandatory: true,
			out string? whitespaceReason );
		Assert.Null( embeddedWhitespace );
		Assert.NotNull( whitespaceReason );

		// Mandatory update with compatible client_latest_version (2.1.0 satisfies >=2.0.0) -> accepted!
		UpdateInfo? goodMandatory = UpdatePolicyLogic.ResolveServerUpdateInfo(
			current,
			requiredRequirement: ">=2.0.0",
			latestVersion: "2.1.0",
			downloadUrl: "https://example.com/hackpdm-2.1.0.exe",
			rawSha256: ValidSha,
			isMandatory: true,
			out string? goodReason );
		Assert.Null( goodReason );
		Assert.NotNull( goodMandatory );
		Assert.True( goodMandatory.IsMandatory );
		Assert.Equal( "2.1.0", goodMandatory.Version );

		// Mandatory update with omitted client_latest_version (optional per publish_client_release.py) -> uses requirement label!
		UpdateInfo? omittedLatestMandatory = UpdatePolicyLogic.ResolveServerUpdateInfo(
			current,
			requiredRequirement: ">=2.0.0",
			latestVersion: null,
			downloadUrl: "https://example.com/hackpdm-2.0.0.exe",
			rawSha256: ValidSha,
			isMandatory: true,
			out string? omittedReason );
		Assert.Null( omittedReason );
		Assert.NotNull( omittedLatestMandatory );
		Assert.Equal( ">=2.0.0", omittedLatestMandatory.Version );

		// Recommended update (isMandatory: false) where 2.0.0 is newer than 1.2.0 but violates >=1.1.0, <2.0.0 -> rejected!
		UpdateInfo? badRecommended = UpdatePolicyLogic.ResolveServerUpdateInfo(
			new Version( 1, 2, 0 ),
			requiredRequirement: ">=1.1.0, <2.0.0",
			latestVersion: "2.0.0",
			downloadUrl: "https://example.com/hackpdm-2.0.0.exe",
			rawSha256: ValidSha,
			isMandatory: false,
			out string? badRecReason );
		Assert.Null( badRecommended );
		Assert.NotNull( badRecReason );

		// Missing URL or invalid SHA-256 -> null!
		Assert.Null( UpdatePolicyLogic.ResolveServerUpdateInfo( current, ">=1.0.0", "1.1.0", null, ValidSha, false, out _ ) );
		Assert.Null( UpdatePolicyLogic.ResolveServerUpdateInfo( current, ">=1.0.0", "1.1.0", "https://example.com/a.exe", "bad-sha", false, out _ ) );
	}
}
