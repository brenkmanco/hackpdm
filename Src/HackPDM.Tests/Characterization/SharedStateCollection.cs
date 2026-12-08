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
	private readonly ISettingsProvider? _previousSettings = HackDefaults.Instance.SettingsProvider;
	private readonly string _previousRelative = HackDefaults.Instance.PwaPathRelative;
	private readonly TempDir? _ownedRoot;

	public string Absolute { get; }
	public string Relative { get; }

	public PwaScope( bool create = false ) : this( new TempDir( "char", create: false ), create ) { }
	/// <summary>Uses an existing folder as the working folder; it is left in place afterwards.</summary>
	public PwaScope( string existingFolder ) : this( null, false, existingFolder ) { }

	private PwaScope( TempDir? ownedRoot, bool create, string? existingFolder = null )
	{
		_ownedRoot = ownedRoot;
		Absolute = existingFolder ?? ownedRoot!.Combine( "PWA" );
		if( create )
			Directory.CreateDirectory( Absolute );
		Relative = Path.GetFileName( Absolute );
		HackDefaults.Instance.SettingsProvider = new InMemorySettingsProvider();
		HackDefaults.Instance.PwaPathAbsolute = Absolute;
		HackDefaults.Instance.PwaPathRelative = Relative;
	}

	public void Dispose()
	{
		HackDefaults.Instance.SettingsProvider = _previousSettings;
		HackDefaults.Instance.PwaPathRelative = _previousRelative;
		_ownedRoot?.Dispose();
	}
}
