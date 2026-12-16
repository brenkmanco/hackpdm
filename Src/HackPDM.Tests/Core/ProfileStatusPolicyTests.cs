using System;
using System.Collections.Generic;

using HackPDM.Core.Pdm;
using HackPDM.Core.Services;

namespace HackPDM.Tests.Core;

public sealed class ProfileStatusPolicyTests
{
	private static BasicStatusMessage MakeMessage(
		StatusMessage status,
		string category = ProfileStatusCategory.Login,
		string message = "msg" )
	{
		return new BasicStatusMessage {
			Status = status,
			Category = category,
			Message = message,
		};
	}

	[Fact]
	public void IncrementAndDecrement_UpdateCountsAndNeverGoNegative()
	{
		StatusCounts counts = default;
		counts = ProfileStatusPolicy.Increment( counts, StatusMessage.ERROR );
		counts = ProfileStatusPolicy.Increment( counts, StatusMessage.WARNING );
		counts = ProfileStatusPolicy.Increment( counts, StatusMessage.INFO );
		counts = ProfileStatusPolicy.Increment( counts, StatusMessage.SUCCESS );
		counts = ProfileStatusPolicy.Increment( counts, StatusMessage.FOUND );
		Assert.Equal( new StatusCounts( 1, 1, 3 ), counts );

		counts = ProfileStatusPolicy.Decrement( counts, StatusMessage.ERROR );
		counts = ProfileStatusPolicy.Decrement( counts, StatusMessage.ERROR );
		counts = ProfileStatusPolicy.Decrement( counts, StatusMessage.WARNING );
		counts = ProfileStatusPolicy.Decrement( counts, StatusMessage.WARNING );
		counts = ProfileStatusPolicy.Decrement( counts, StatusMessage.INFO );
		Assert.Equal( new StatusCounts( 0, 0, 2 ), counts );
	}

	[Fact]
	public void AppendCapped_ValidatesArgumentsInsertsNewestFirstAndEvictsAtCapacity()
	{
		List<BasicStatusMessage> oStatus = [];
		List<BasicStatusMessage> filtered = [];
		StatusCounts counts = default;

		Assert.Throws<ArgumentNullException>( () => ProfileStatusPolicy.AppendCapped(
			null!, filtered, ref counts, MakeMessage( StatusMessage.INFO ), _ => true, null, out _ ) );
		Assert.Throws<ArgumentNullException>( () => ProfileStatusPolicy.AppendCapped(
			oStatus, null!, ref counts, MakeMessage( StatusMessage.INFO ), _ => true, null, out _ ) );
		Assert.Throws<ArgumentNullException>( () => ProfileStatusPolicy.AppendCapped(
			oStatus, filtered, ref counts, null!, _ => true, null, out _ ) );
		Assert.Throws<ArgumentNullException>( () => ProfileStatusPolicy.AppendCapped(
			oStatus, filtered, ref counts, MakeMessage( StatusMessage.INFO ), null!, null, out _ ) );

		BasicStatusMessage first = MakeMessage( StatusMessage.ERROR, ProfileStatusCategory.Connection, "first" );
		ProfileStatusPolicy.AppendCapped( oStatus, filtered, ref counts, first, _ => true, null, out bool clear1 );
		Assert.False( clear1 );

		for( int i = 1; i < ProfileStatusPolicy.MaxStatusMessages; i++ ) {
			BasicStatusMessage filler = MakeMessage( StatusMessage.INFO, ProfileStatusCategory.Login, $"item-{i}" );
			ProfileStatusPolicy.AppendCapped( oStatus, filtered, ref counts, filler, _ => true, first, out bool clearLoop );
			Assert.False( clearLoop );
		}

		Assert.Equal( ProfileStatusPolicy.MaxStatusMessages, oStatus.Count );
		Assert.Equal( new StatusCounts( 1, 0, ProfileStatusPolicy.MaxStatusMessages - 1 ), counts );

		BasicStatusMessage newest = MakeMessage( StatusMessage.WARNING, ProfileStatusCategory.Configuration, "newest" );
		ProfileStatusPolicy.AppendCapped( oStatus, filtered, ref counts, newest, m => m.Status == StatusMessage.WARNING, first, out bool clearEvicted );

		Assert.True( clearEvicted );
		Assert.Equal( ProfileStatusPolicy.MaxStatusMessages, oStatus.Count );
		Assert.DoesNotContain( first, oStatus );
		Assert.DoesNotContain( first, filtered );
		Assert.Same( newest, filtered[ 0 ] );
		Assert.Equal( new StatusCounts( 0, 1, ProfileStatusPolicy.MaxStatusMessages - 1 ), counts );
	}

	[Fact]
	public void SyncCapped_CapsToNewest200BuildsReverseFilteredListAndUpdatesClearSelected()
	{
		List<BasicStatusMessage> source = [];
		for( int i = 0; i < 205; i++ ) {
			source.Add( MakeMessage( i % 2 == 0 ? StatusMessage.ERROR : StatusMessage.INFO, message: $"m-{i}" ) );
		}

		IReadOnlyList<BasicStatusMessage>? capturedAll = null;
		IReadOnlyList<BasicStatusMessage>? capturedFiltered = null;
		BasicStatusMessage evictedSelected = source[ 0 ];

		Assert.Throws<ArgumentNullException>( () => ProfileStatusPolicy.SyncCapped(
			null!, _ => { }, _ => { }, _ => true, null, out _ ) );

		StatusCounts counts = ProfileStatusPolicy.SyncCapped(
			source,
			list => capturedAll = list,
			list => capturedFiltered = list,
			m => m.Status == StatusMessage.ERROR,
			evictedSelected,
			out bool clearSelected );

		Assert.True( clearSelected );
		Assert.NotNull( capturedAll );
		Assert.NotNull( capturedFiltered );
		Assert.Equal( ProfileStatusPolicy.MaxStatusMessages, capturedAll.Count );
		Assert.Same( source[ 5 ], capturedAll[ 0 ] );
		Assert.Same( source[ 204 ], capturedAll[ ^1 ] );
		Assert.Same( source[ 204 ], capturedFiltered[ 0 ] );
		Assert.Equal( 100, counts.Error );
		Assert.Equal( 100, counts.Info );
	}

	[Theory]
	[InlineData( 0, 0, ProfileStatusCategory.Configuration, StatusMessage.INFO, true )]
	[InlineData( 1, 0, "configuration", StatusMessage.INFO, true )]
	[InlineData( 1, 0, ProfileStatusCategory.Connection, StatusMessage.INFO, false )]
	[InlineData( 99, 0, ProfileStatusCategory.Connection, StatusMessage.INFO, true )]
	[InlineData( 0, 1, ProfileStatusCategory.Login, StatusMessage.WARNING, true )]
	[InlineData( 0, 1, ProfileStatusCategory.Login, StatusMessage.INFO, false )]
	[InlineData( 0, 2, ProfileStatusCategory.Login, StatusMessage.ERROR, true )]
	[InlineData( 0, 2, ProfileStatusCategory.Login, StatusMessage.WARNING, false )]
	[InlineData( 0, 3, ProfileStatusCategory.Login, StatusMessage.SUCCESS, true )]
	[InlineData( 0, 3, ProfileStatusCategory.Login, StatusMessage.FOUND, true )]
	[InlineData( 0, 3, ProfileStatusCategory.Login, StatusMessage.ERROR, false )]
	public void MatchesFilters_EvaluatesCategoryAndLevelIndices(
		int categoryIdx,
		int levelIdx,
		string itemCategory,
		StatusMessage itemStatus,
		bool expected )
	{
		string[] categories = [ "All", ProfileStatusCategory.Configuration, ProfileStatusCategory.Connection ];
		BasicStatusMessage item = MakeMessage( itemStatus, itemCategory );
		Assert.Equal( expected, ProfileStatusPolicy.MatchesFilters( item, categoryIdx, categories, levelIdx ) );
	}

	[Fact]
	public void FormatCountsText_FormatsZeroSingularPluralAndThrowsOnNegative()
	{
		Assert.Throws<ArgumentOutOfRangeException>( () => ProfileStatusPolicy.FormatCountsText( -1, default ) );
		Assert.Equal( "No status messages", ProfileStatusPolicy.FormatCountsText( 0, new StatusCounts( 1, 1, 1 ) ) );
		Assert.Equal( "1 error · 2 warnings · 3 info", ProfileStatusPolicy.FormatCountsText( 6, new StatusCounts( 1, 2, 3 ) ) );
		Assert.Equal( "2 errors · 1 warning", ProfileStatusPolicy.FormatCountsText( 3, new StatusCounts( 2, 1, 0 ) ) );
	}

	[Theory]
	[InlineData( null, ProfileStatusCategory.Login )]
	[InlineData( "   ", ProfileStatusCategory.Login )]
	[InlineData( "Odoo database must be set", ProfileStatusCategory.Configuration )]
	[InlineData( "The Odoo server address is not set", ProfileStatusCategory.Configuration )]
	[InlineData( "Connection timed out after 10s", ProfileStatusCategory.Connection )]
	[InlineData( "TLS handshake failed", ProfileStatusCategory.Connection )]
	[InlineData( "Invalid username or password", ProfileStatusCategory.Login )]
	public void ClassifyErrorCategory_MapsKeywordsAndFallsBackToLogin( string? message, string expected )
	{
		Assert.Equal( expected, ProfileStatusPolicy.ClassifyErrorCategory( message ) );
	}

	[Fact]
	public void FormatConnectionTarget_HandlesMissingHostExistingUrlAndFallbacks()
	{
		Assert.Equal(
			"No Odoo server configured yet",
			ProfileStatusPolicy.FormatConnectionTarget( "  ", "8069", true, null, "alice", "pdm" ) );

		Assert.Equal(
			"alice @ pdm — https://odoo.example.com:8443",
			ProfileStatusPolicy.FormatConnectionTarget( "odoo.example.com", "8443", true, "https://odoo.example.com:8443", "alice", "pdm" ) );

		Assert.Equal(
			"(no user) @ (no db) — http://odoo.example.com:8069",
			ProfileStatusPolicy.FormatConnectionTarget( "odoo.example.com", "8069", false, null, "", null ) );
	}
}