namespace HackPDM.Tests.Integration;

/// <summary>
/// Shared plumbing for the live-Odoo tests that work in a temporary working folder: remembers the
/// settings and working folder they replace, points the client at the test server, and puts
/// everything back (and removes the temporary folders) afterwards.
/// </summary>
public abstract class LiveVaultTests
{
	private readonly ISettingsProvider? _previousSettings = HackDefaults.Instance.SettingsProvider;
	private readonly string _previousPwa = HackDefaults.Instance.PwaPathAbsolute;
	private protected readonly RecordingReporter _reporter = new();
	private protected readonly PdmWorkflowService _service;

	protected LiveVaultTests() => _service = new PdmWorkflowService( _reporter );

	/// <summary>Configures the client for the test server with in-memory settings and, when given, <paramref name="vault"/> as the working folder.</summary>
	protected static void UseTestServer( string? vault )
	{
		OdooTestServer.ConfigureClient();
		HackDefaults.Instance.SettingsProvider = new InMemorySettingsProvider();
		if( vault is not null )
			HackDefaults.Instance.PwaPathAbsolute = vault;
	}

	/// <summary>Logs in as the test user and loads the client defaults; returns the user id.</summary>
	protected static async Task<int> LoginAndInitializeAsync()
	{
		int me = await OdooTestServer.LoginAsync();
		OdooDefaults.Instance.OdooId = me;
		await OdooDefaults.Instance.InitializeAsync();
		return me;
	}

	/// <summary>Puts the settings and working folder back and deletes <paramref name="tempDirs"/>.</summary>
	protected void RestoreDefaults( params string[] tempDirs )
	{
		HackDefaults.Instance.SettingsProvider = _previousSettings;
		HackDefaults.Instance.PwaPathAbsolute = _previousPwa;
		foreach( string dir in tempDirs )
			try { Directory.Delete( dir, true ); } catch { }
	}
}
