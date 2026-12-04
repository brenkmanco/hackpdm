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

		var (types, filters, policy) = OdooFileTypeLogic.BuildRows( cache );

		Assert.Equal( 2, types.Count );
		Assert.Equal( ".sldasm", types[ 0 ].Extension );
		Assert.Equal( "CAD Assembly", types[ 0 ].Category );
		Assert.Equal( ".sldprt", types[ 1 ].Extension );
		Assert.Equal( "CAD Part", types[ 1 ].Category );

		Assert.Equal( 2, filters.Count );
		Assert.Equal( "*.tmp", filters[ 0 ].Proto );
		Assert.Equal( "~$*", filters[ 1 ].Proto );

		Assert.Equal( "Unknown extensions: Restricted to registered types · Custom properties: Unrestricted", policy );

		var (allT, allF) = OdooFileTypeLogic.FilterRows( types, filters, "   " );
		Assert.Equal( 2, allT.Count );
		Assert.Equal( 2, allF.Count );

		var (matchedT, matchedF) = OdooFileTypeLogic.FilterRows( types, filters, "solidworks" );
		Assert.Single( matchedT );
		Assert.Equal( ".sldprt", matchedT[ 0 ].Extension );
		Assert.Empty( matchedF );

		var (matchedT2, matchedF2) = OdooFileTypeLogic.FilterRows( types, filters, "lock" );
		Assert.Empty( matchedT2 );
		Assert.Single( matchedF2 );
		Assert.Equal( "~$*", matchedF2[ 0 ].Proto );
	}

	[Fact]
	public void IsCompleteLookupCache_RejectsPartialCachesWithNullCollections_AndAcceptsEmptyArrays()
	{
		OdooLookupCache completeEmpty = new()
		{
			HpSettings = [],
			HpTypes = [],
			HpCategories = [],
			HpEntryNameFilters = [],
		};
		Assert.True( OdooFileTypeLogic.IsCompleteLookupCache( completeEmpty ) );
		Assert.False( OdooFileTypeLogic.IsCompleteLookupCache( null ) );
		Assert.False( OdooFileTypeLogic.IsCompleteLookupCache( OdooLookupCache.Empty ) );
		Assert.False( OdooFileTypeLogic.IsCompleteLookupCache( completeEmpty with { HpSettings = null } ) );
		Assert.False( OdooFileTypeLogic.IsCompleteLookupCache( completeEmpty with { HpTypes = null } ) );
		Assert.False( OdooFileTypeLogic.IsCompleteLookupCache( completeEmpty with { HpCategories = null } ) );
		Assert.False( OdooFileTypeLogic.IsCompleteLookupCache( completeEmpty with { HpEntryNameFilters = null } ) );
	}

	private sealed class InMemorySettingsProvider : ISettingsProvider
	{
		private readonly Dictionary<string, object?> _values = [];
		public T? Get<T>( string key, T? defaultValue = default )
			=> _values.TryGetValue( key, out object? val ) && val is T typed ? typed : defaultValue;
		public void Set<T>( string key, T value ) => _values[ key ] = value;
		public bool Contains( string key ) => _values.ContainsKey( key );
		public void Remove( string key ) => _values.Remove( key );
	}

	[Fact]
	public void OdooSessionEpoch_RejectsLogoutAccountSwitchEndpointChangeAndAbaLookupReplacement()
	{
		OdooDefaults defaults = new() { Settings = new InMemorySettingsProvider() };
		defaults.OdooAddress = "pdm.example.com";
		defaults.OdooPort = "443";
		defaults.OdooUseHttps = true;
		defaults.OdooDb = "odoopdm";
		defaults.OdooUser = "alice";
		defaults.OdooId = 42;
		defaults.Lookups = OdooLookupCache.Empty;
		LoginSession session = new();
		session.LoggedInAs( "https://pdm.example.com|odoopdm|alice|C:\\vault" );

		OdooSessionEpoch epoch = OdooFileTypeLogic.CaptureEpoch( defaults, session );
		Assert.True( OdooFileTypeLogic.IsStillValid( epoch, defaults, session ) );

		// ABA race: Lookups reference replaced (even if OdooId was restored to 42 after relogin).
		OdooLookupCache otherCache = new() { HpSettings = [], HpTypes = [], HpCategories = [], HpEntryNameFilters = [] };
		defaults.Lookups = otherCache;
		Assert.False( OdooFileTypeLogic.IsStillValid( epoch, defaults, session ) );

		// Reset Lookups back and verify OdooId == 0 or changed OdooId fails.
		defaults.Lookups = epoch.LookupsSnapshot;
		defaults.OdooId = 0;
		Assert.False( OdooFileTypeLogic.IsStillValid( epoch, defaults, session ) );
		defaults.OdooId = 99;
		Assert.False( OdooFileTypeLogic.IsStillValid( epoch, defaults, session ) );
		defaults.OdooId = 42;

		// User / DB / URL changes fail.
		defaults.OdooUser = "bob";
		Assert.False( OdooFileTypeLogic.IsStillValid( epoch, defaults, session ) );
		defaults.OdooUser = "alice";

		defaults.OdooDb = "other_db";
		Assert.False( OdooFileTypeLogic.IsStillValid( epoch, defaults, session ) );
		defaults.OdooDb = "odoopdm";

		defaults.OdooAddress = "other.example.com";
		Assert.False( OdooFileTypeLogic.IsStillValid( epoch, defaults, session ) );
		defaults.OdooAddress = "pdm.example.com";

		// LoginSession logged out or switched account fails.
		session.IsLoggedIn = false;
		Assert.False( OdooFileTypeLogic.IsStillValid( epoch, defaults, session ) );
		session.LoggedInAs( "https://pdm.example.com|odoopdm|bob|C:\\vault" );
		Assert.False( OdooFileTypeLogic.IsStillValid( epoch, defaults, session ) );
	}
}
