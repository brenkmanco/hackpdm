namespace HackPDM.Tests.Characterization;

/// <summary>Tests that change process-wide statics (<see cref="HackDefaults.Instance"/>) run serially here.</summary>
[CollectionDefinition( Name, DisableParallelization = true )]
public sealed class SharedStateCollection
{
	public const string Name = "Process-wide state";
}

/// <summary>Points <see cref="HackDefaults.Instance"/> at a fake working folder for one test and restores previous settings.</summary>
internal sealed class PwaScope : IDisposable
{
	private readonly ISettingsProvider? _previousSettings;
	private readonly string _previousRelative;
	private readonly TempDir? _ownedRoot;

	public string Absolute { get; }
	public string Relative { get; }

	public PwaScope( bool create = false )
	{
		_ownedRoot = new TempDir( "char", create: false );
		Absolute = _ownedRoot.Combine( "PWA" );
		if( create )
			Directory.CreateDirectory( Absolute );
		Relative = Path.GetFileName( Absolute );
		(_previousSettings, _previousRelative) = Apply( Absolute, Relative );
	}

	/// <summary>Uses an existing folder as the working folder; it is left in place afterwards.</summary>
	public PwaScope( string existingFolder )
	{
		Absolute = existingFolder;
		Relative = Path.GetFileName( existingFolder );
		(_previousSettings, _previousRelative) = Apply( Absolute, Relative );
	}

	private static (ISettingsProvider?, string) Apply( string absolute, string relative )
	{
		ISettingsProvider? prevSettings = HackDefaults.Instance.SettingsProvider;
		string prevRelative = HackDefaults.Instance.PwaPathRelative;
		HackDefaults.Instance.SettingsProvider = new InMemorySettingsProvider();
		HackDefaults.Instance.PwaPathAbsolute = absolute;
		HackDefaults.Instance.PwaPathRelative = relative;
		return ( prevSettings, prevRelative );
	}

	public void Dispose()
	{
		HackDefaults.Instance.SettingsProvider = _previousSettings;
		HackDefaults.Instance.PwaPathRelative = _previousRelative;
		_ownedRoot?.Dispose();
	}
}
