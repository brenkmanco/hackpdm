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
			firstEvictedTarget ??= entry;

			BasicStatusMessage? selected = i == 200 ? firstEvictedTarget : null;
			ProfileStatusRules.AppendCapped( oStatus, filtered, ref counts, entry, static _ => true, selected, out bool clearSelected );
			if( i == 200 )
				Assert.True( clearSelected );
		}

		Assert.Equal( ProfileStatusRules.MaxStatusMessages, oStatus.Count );
		Assert.Equal( ProfileStatusRules.MaxStatusMessages, filtered.Count );
		Assert.Equal( "msg-50", oStatus[ 0 ].Message );
		Assert.Equal( "msg-249", oStatus[ ^1 ].Message );
		Assert.Equal( "msg-249", filtered[ 0 ].Message );
		Assert.Equal( "msg-50", filtered[ ^1 ].Message );
		Assert.Equal( ProfileStatusRules.MaxStatusMessages, counts.Error + counts.Warning + counts.Info );

		Assert.Equal( Enumerable.Range( 50, 200 ).Count( idx => idx % 3 == 0 ), counts.Error );
		Assert.Equal( Enumerable.Range( 50, 200 ).Count( idx => idx % 3 == 1 ), counts.Warning );
		Assert.Equal( Enumerable.Range( 50, 200 ).Count( idx => idx % 3 == 2 ), counts.Info );
	}

	[Fact]
	public void SyncCapped_RetainsLatest200_AndClearsMissingSelectedMessage()
	{
		List<BasicStatusMessage> source = Enumerable.Range( 0, 230 )
			.Select( i => new BasicStatusMessage
			{
				Status = i % 2 == 0 ? StatusMessage.ERROR : StatusMessage.INFO,
				Category = ProfileStatusCategory.Connection,
				Message = $"sync-{i}",
			} )
			.ToList();

		static void ReplaceAll( List<BasicStatusMessage> target, IEnumerable<BasicStatusMessage> items )
		{
			target.Clear();
			target.AddRange( items );
		}

		List<BasicStatusMessage> oStatus = [];
		List<BasicStatusMessage> filtered = [];
		StatusCounts counts = ProfileStatusRules.SyncCapped(
			source,
			capped => ReplaceAll( oStatus, capped ),
			filt => ReplaceAll( filtered, filt ),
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

	[Theory]
	[InlineData( "1.0.0", ">=2.0.0", "1.2.0", "https://example.com/hackpdm-1.2.0.exe", ValidSha, true, null, true )]
	[InlineData( "1.0.0", ">=2.0.0", "not-a-version", "https://example.com/hackpdm.exe", ValidSha, true, null, true )]
	[InlineData( "1.0.0", ">=2.0.0", "2.1 .0", "https://example.com/hackpdm-2.1.0.exe", ValidSha, true, null, true )]
	[InlineData( "1.0.0", ">=2.0.0", "2.1.0", "https://example.com/hackpdm-2.1.0.exe", ValidSha, true, "2.1.0", false )]
	[InlineData( "1.0.0", ">=2.0.0", null, "https://example.com/hackpdm-2.0.0.exe", ValidSha, true, ">=2.0.0", false )]
	[InlineData( "1.2.0", ">=1.1.0, <2.0.0", "2.0.0", "https://example.com/hackpdm-2.0.0.exe", ValidSha, false, null, true )]
	[InlineData( "1.0.0", ">=1.0.0", "1.1.0", null, ValidSha, false, null, false )]
	[InlineData( "1.0.0", ">=1.0.0", "1.1.0", "https://example.com/a.exe", "bad-sha", false, null, false )]
	public void ResolveServerUpdateInfo_ValidatesCompatibilityAndMetadata(
		string currentVersion,
		string requirement,
		string? latestVersion,
		string? downloadUrl,
		string rawSha256,
		bool isMandatory,
		string? expectedVersion,
		bool expectReason )
	{
		UpdateInfo? info = UpdateRules.ResolveServerUpdateInfo(
			Version.Parse( currentVersion ),
			requirement,
			latestVersion,
			downloadUrl,
			rawSha256,
			isMandatory,
			out string? reason );

		if( expectedVersion is not null )
		{
			Assert.Null( reason );
			Assert.NotNull( info );
			Assert.Equal( isMandatory, info.IsMandatory );
			Assert.Equal( expectedVersion, info.Version );
		}
		else
		{
			Assert.Null( info );
			if( expectReason )
				Assert.NotNull( reason );
		}
	}
}
