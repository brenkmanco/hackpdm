using HackPDM.Settings;

namespace HackPDM.Tests.Client;

public sealed class M3_2OdooFileTypeLogicTests
{
	[Fact]
	public void BuildRows_AndFilterRows_SortMapResolveCategoriesAndFilterCaseInsensitively()
	{
		OdooLookupCache cache = new()
		{
			HpCategories =
			[
				new HpCategory { id = 10, name = "CAD Assembly" },
				new HpCategory { id = 20, name = "CAD Part" },
			],
			HpTypes =
			[
				new HpType { file_ext = "SLDPRT", cat_id = 20, type_regex = @"\.sldprt$", description = "SolidWorks Part" },
				new HpType { file_ext = ".sldasm", cat_id = new Many2One { id = 10, name = "Fallback" }, type_regex = @"\.sldasm$", description = "Assembly" },
			],
			HpEntryNameFilters =
			[
				new HpEntryNameFilter { id = 2, name_proto = "~$*", name_regex = @"^~\$", description = "Office lock file" },
				new HpEntryNameFilter { id = 1, name_proto = "*.tmp", name_regex = @"\.tmp$", description = "Temp file" },
			],
			HpSettings = [],
			RestrictTypes = true,
			RestrictProperties = false,
		};

		var (types, filters, policy) = OdooFileTypeRules.BuildRows( cache );

		Assert.Equal( [ ( ".sldasm", "CAD Assembly" ), ( ".sldprt", "CAD Part" ) ], types.Select( t => ( t.Extension, t.Category ) ) );
		Assert.Equal( [ "*.tmp", "~$*" ], filters.Select( f => f.Proto ) );
		Assert.Equal( "Unknown extensions: Restricted to registered types · Custom properties: Unrestricted", policy );

		var (allT, allF) = OdooFileTypeRules.FilterRows( types, filters, "   " );
		Assert.Equal( 2, allT.Count );
		Assert.Equal( 2, allF.Count );

		var (matchedT, matchedF) = OdooFileTypeRules.FilterRows( types, filters, "solidworks" );
		Assert.Equal( ".sldprt", Assert.Single( matchedT ).Extension );
		Assert.Empty( matchedF );

		var (matchedT2, matchedF2) = OdooFileTypeRules.FilterRows( types, filters, "lock" );
		Assert.Empty( matchedT2 );
		Assert.Equal( "~$*", Assert.Single( matchedF2 ).Proto );
	}

	[Fact]
	public void IsCompleteLookupCache_RejectsPartialCachesWithNullCollections_AndAcceptsEmptyArrays()
	{
		OdooLookupCache completeEmpty = new() { HpSettings = [], HpTypes = [], HpCategories = [], HpEntryNameFilters = [] };
		Assert.True( OdooFileTypeRules.IsCompleteLookupCache( completeEmpty ) );
		Assert.False( OdooFileTypeRules.IsCompleteLookupCache( null ) );
		Assert.False( OdooFileTypeRules.IsCompleteLookupCache( OdooLookupCache.Empty ) );
		Assert.False( OdooFileTypeRules.IsCompleteLookupCache( completeEmpty with { HpSettings = null } ) );
		Assert.False( OdooFileTypeRules.IsCompleteLookupCache( completeEmpty with { HpTypes = null } ) );
		Assert.False( OdooFileTypeRules.IsCompleteLookupCache( completeEmpty with { HpCategories = null } ) );
		Assert.False( OdooFileTypeRules.IsCompleteLookupCache( completeEmpty with { HpEntryNameFilters = null } ) );
	}

	[Fact]
	public void OdooSessionEpoch_RejectsLogoutAccountSwitchEndpointChangeAndAbaLookupReplacement()
	{
		OdooDefaults defaults = new()
		{
			Settings = new InMemorySettingsProvider(),
			OdooAddress = "pdm.example.com",
			OdooPort = "443",
			OdooUseHttps = true,
			OdooDb = "odoopdm",
			OdooUser = "alice",
			OdooId = 42,
			Lookups = OdooLookupCache.Empty,
		};
		LoginSession session = new();
		session.LoggedInAs( "https://pdm.example.com|odoopdm|alice|C:\\vault" );

		OdooSessionEpoch epoch = OdooFileTypeRules.CaptureEpoch( defaults, session );
		Assert.True( OdooFileTypeRules.IsStillValid( epoch, defaults, session ) );

		void AssertInvalidated( Action mutate, Action restore )
		{
			mutate();
			Assert.False( OdooFileTypeRules.IsStillValid( epoch, defaults, session ) );
			restore();
		}

		// ABA lookup replacement, OdooId changes, user/db/address mutations, and logout/switch must all invalidate.
		OdooLookupCache otherCache = new() { HpSettings = [], HpTypes = [], HpCategories = [], HpEntryNameFilters = [] };
		AssertInvalidated( () => defaults.Lookups = otherCache, () => defaults.Lookups = epoch.LookupsSnapshot );
		AssertInvalidated( () => defaults.OdooId = 0, () => defaults.OdooId = 42 );
		AssertInvalidated( () => defaults.OdooId = 99, () => defaults.OdooId = 42 );
		AssertInvalidated( () => defaults.OdooUser = "bob", () => defaults.OdooUser = "alice" );
		AssertInvalidated( () => defaults.OdooDb = "other_db", () => defaults.OdooDb = "odoopdm" );
		AssertInvalidated( () => defaults.OdooAddress = "other.example.com", () => defaults.OdooAddress = "pdm.example.com" );

		session.IsLoggedIn = false;
		Assert.False( OdooFileTypeRules.IsStillValid( epoch, defaults, session ) );
		session.LoggedInAs( "https://pdm.example.com|odoopdm|bob|C:\\vault" );
		Assert.False( OdooFileTypeRules.IsStillValid( epoch, defaults, session ) );
	}
}
