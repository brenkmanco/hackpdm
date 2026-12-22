using System;
using System.Collections.Generic;

using HackPDM.Core.Odoo;
using HackPDM.Core.Queries;
using HackPDM.Core.Services;

namespace HackPDM.Tests.Core;

public sealed class SearchPolicyTests
{
	[Theory]
	[InlineData( null, false, 0 )]
	[InlineData( "", false, 0 )]
	[InlineData( "0", false, 0 )]
	[InlineData( "-10", false, 0 )]
	[InlineData( "12.5", false, 0 )]
	[InlineData( "abc", false, 0 )]
	[InlineData( "1", true, 1 )]
	[InlineData( " 250 ", true, 250 )]
	public void TryParseMaxResults_RequiresPositiveInteger( string? raw, bool expectedOk, int expectedValue )
	{
		bool ok = SearchPolicy.TryParseMaxResults( raw, out int maxResults );
		Assert.Equal( expectedOk, ok );
		if( expectedOk ) {
			Assert.Equal( expectedValue, maxResults );
		}
	}

	[Fact]
	public void ValidatePropertyFilter_EnforcesRequiredSelectionsAndTypedValues()
	{
		SearchPropertiesRow prop = new() { ID = 7, Name = "Mass" };
		SearchPropertiesRow unnamedProp = new() { ID = 9, Name = "  " };
		OperatorsRow op = new() { Operator = Operators.Equal };

		(bool noPropOk, string? noPropErr) = SearchPolicy.ValidatePropertyFilter( null, op, "10", "number" );
		Assert.False( noPropOk );
		Assert.NotNull( noPropErr );

		(bool noOpOk, string? noOpErr) = SearchPolicy.ValidatePropertyFilter( prop, null, "10", "number" );
		Assert.False( noOpOk );
		Assert.NotNull( noOpErr );

		Assert.True( SearchPolicy.ValidatePropertyFilter( prop, op, " 42.5 ", "number" ).IsValid );
		Assert.False( SearchPolicy.ValidatePropertyFilter( prop, op, "NaN", "number" ).IsValid );
		Assert.False( SearchPolicy.ValidatePropertyFilter( prop, op, "Infinity", "number" ).IsValid );
		(bool badNumOk, string? badNumErr) = SearchPolicy.ValidatePropertyFilter( unnamedProp, op, "abc", "number" );
		Assert.False( badNumOk );
		Assert.Contains( "#9", badNumErr );

		foreach( string validBool in new[] { "true", "FALSE", "Yes", "no", "1", "0", " true " } ) {
			Assert.True( SearchPolicy.ValidatePropertyFilter( prop, op, validBool, "yesno" ).IsValid );
		}
		Assert.False( SearchPolicy.ValidatePropertyFilter( prop, op, "maybe", "yesno" ).IsValid );

		Assert.True( SearchPolicy.ValidatePropertyFilter( prop, op, "2026-01-15", "date" ).IsValid );
		Assert.False( SearchPolicy.ValidatePropertyFilter( prop, op, "", "date" ).IsValid );
		Assert.False( SearchPolicy.ValidatePropertyFilter( prop, op, "not-a-date", "date" ).IsValid );

		Assert.True( SearchPolicy.ValidatePropertyFilter( prop, op, "any text", "text" ).IsValid );
		Assert.True( SearchPolicy.ValidatePropertyFilter( prop, op, null, null ).IsValid );
	}

	[Fact]
	public void BuildQuery_ValidatesArgumentsAndStripsPropertiesWhenLocalOnly()
	{
		List<SearchPropertiesRow> props = [ new SearchPropertiesRow { ID = 1, Name = "Material", Value = "Steel" } ];

		Assert.Throws<ArgumentOutOfRangeException>( () => SearchPolicy.BuildQuery( "a", "=", false, false, false, 0, props ) );
		Assert.Throws<ArgumentNullException>( () => SearchPolicy.BuildQuery( "a", "=", false, false, false, 10, null! ) );

		EntrySearchQuery remoteQuery = SearchPolicy.BuildQuery( null, null, true, false, false, 50, props );
		Assert.Equal( string.Empty, remoteQuery.FileName );
		Assert.Equal( "=", remoteQuery.NameComparer );
		Assert.True( remoteQuery.CheckedOutToMe );
		Assert.False( remoteQuery.LocalOnly );
		Assert.Equal( 50, remoteQuery.MaxResults );
		Assert.Single( remoteQuery.Properties );

		props.Clear();
		Assert.Single( remoteQuery.Properties );

		EntrySearchQuery localQuery = SearchPolicy.BuildQuery( "*.sldprt", "ilike", false, false, true, 25, [ new SearchPropertiesRow { ID = 2 } ] );
		Assert.True( localQuery.LocalOnly );
		Assert.Empty( localQuery.Properties );
	}

	[Fact]
	public void FormatSearchStatusText_FormatsErrorsZeroSingularAndPluralCounts()
	{
		Assert.Equal( "Search failed: timeout", SearchPolicy.FormatSearchStatusText( Result<List<SearchRow>>.Fail( "timeout" ) ) );
		Assert.Equal( "Search failed: unknown error", SearchPolicy.FormatSearchStatusText( new Result<List<SearchRow>>( null, "unknown error" ) ) );
		Assert.Equal( "No matching files found.", SearchPolicy.FormatSearchStatusText( Result<List<SearchRow>>.Success( [] ) ) );
		Assert.Equal( "No matching files found.", SearchPolicy.FormatSearchStatusText( new Result<List<SearchRow>>( null, null ) ) );
		Assert.Equal( "1 file found", SearchPolicy.FormatSearchStatusText( Result<List<SearchRow>>.Success( [ new SearchRow() ] ) ) );
		Assert.Equal( "3 files found", SearchPolicy.FormatSearchStatusText( Result<List<SearchRow>>.Success( [ new SearchRow(), new SearchRow(), new SearchRow() ] ) ) );
	}

	[Fact]
	public void HasSessionOrLookupsChanged_DetectsReferenceAndAccountTransitions()
	{
		OdooLookupCache lookupsA = OdooLookupCache.Empty;
		OdooLookupCache lookupsB = new();

		Assert.Throws<ArgumentNullException>( () => SearchPolicy.HasSessionOrLookupsChanged<OdooLookupCache>( "a", "a", lookupsA, null! ) );

		Assert.False( SearchPolicy.HasSessionOrLookupsChanged( null, "user@db", lookupsA, lookupsA ) );
		Assert.False( SearchPolicy.HasSessionOrLookupsChanged( "USER@DB", "user@db", lookupsA, lookupsA ) );
		Assert.True( SearchPolicy.HasSessionOrLookupsChanged( "user@db", "user@db", null, lookupsA ) );
		Assert.True( SearchPolicy.HasSessionOrLookupsChanged( "user@db", "user@db", lookupsA, lookupsB ) );
		Assert.True( SearchPolicy.HasSessionOrLookupsChanged( "user@db", "other@db", lookupsA, lookupsA ) );
	}

	[Fact]
	public void ActionEnablementHelpers_DelegateToEntryActionRulesAndRespectOperationLock()
	{
		SearchRow remoteRow = new() { Id = 10, Name = "Part.sldprt", Directory = @"root\Parts" };
		SearchRow[] selected = [ remoteRow ];

		Assert.True( SearchPolicy.CanLocateSelected( selected, isOperationLocked: false ) );
		Assert.False( SearchPolicy.CanLocateSelected( selected, isOperationLocked: true ) );

		Assert.True( SearchPolicy.CanCheckout( selected, false, false, false, isOperationLocked: false ) );
		Assert.False( SearchPolicy.CanCheckout( selected, false, false, true, isOperationLocked: false ) );
		Assert.False( SearchPolicy.CanCheckout( selected, false, false, false, isOperationLocked: true ) );

		Assert.True( SearchPolicy.CanCheckoutSubmenu( selected, false, false, false, isOperationLocked: false ) );
		Assert.False( SearchPolicy.CanCheckoutSubmenu( selected, true, false, false, isOperationLocked: false ) );

		Assert.True( SearchPolicy.CanUndoCheckout( selected, false, false, isOperationLocked: false ) );
		Assert.False( SearchPolicy.CanUndoCheckout( selected, false, true, isOperationLocked: false ) );

		Assert.True( SearchPolicy.CanOpen( selected, resultsAreDeletedRemotely: false, isOperationLocked: false ) );
		Assert.False( SearchPolicy.CanOpen( selected, resultsAreDeletedRemotely: true, isOperationLocked: false ) );
		Assert.False( SearchPolicy.CanOpen( selected, resultsAreDeletedRemotely: false, isOperationLocked: true ) );
	}
}