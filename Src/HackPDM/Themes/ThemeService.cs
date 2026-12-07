using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

using HackPDM.Common;
using HackPDM.Core.Configuration;
using HackPDM.Core.Graph;
using HackPDM.Core.Theming;

using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

using Uno.Themes;

using Color = Windows.UI.Color;

namespace HackPDM.Themes;

/// <summary>
/// Applies, edits, and saves color/shape presets and per-color overrides across all open windows. A color preset is a
/// Material scheme (<see cref="AppPalette.Scheme"/>): at startup it becomes Uno Material's color override and the app's
/// own surface-container colors; while running, the role brushes, theme dictionaries, and the Windows (Fluent) brushes
/// derived from the scheme are recolored in place, so edits and cross-mode previews show live.
/// </summary>
public sealed class ThemeService
{
	private const string PageBackgroundKey = "ApplicationPageBackgroundThemeBrush";
	private const int ColorDragCoalesceMs = 30;
	public const string PanelStrokeKey = "HackPanelStrokeBrush";
	public const string PanelCornerKey = "HackPanelCornerRadius";
	public const string PanelThicknessKey = "HackPanelBorderThickness";
	public const string SmokeThemeVariable = "HACKPDM_SMOKE_THEME";

	private readonly List<WeakReference<FrameworkElement>> _roots = [];
	private readonly ConditionalWeakTable<FrameworkElement, SolidColorBrush> _ownedBackgrounds = [];
	private IReadOnlyDictionary<string, uint> _applied;

	private readonly bool _startupDark = StartupIsDark ?? ( Application.Current.RequestedTheme == ApplicationTheme.Dark );
	private readonly FormName _startupForm;
	private ThemeSettings _savedSettings;
	private ThemeSettings _settings;
	private DispatcherQueueTimer? _coalesceTimer;
	private bool _themeChangePending;
	private int _themeUpdateVersion;
	private bool _pendingApplyMode;
	private bool _bindingsPrewarmed;
	private ResourceDictionary? _cachedResourcesRoot;
	private (ResourceDictionary Dict, BaseTheme? Base)[]? _themeableDictionaries;
	private readonly Dictionary<string, ThemeDictionaryBinding[]> _themeBindingsByKey = new( StringComparer.Ordinal );
	private static (PaletteName Palette, bool HighContrast, IReadOnlyDictionary<string, uint> Scheme)? _startupApplied;

	public ThemeService()
	{
		_settings = ThemeLogic.CloneSettings( UIStorage.GlobalData.Theme );
		var (palette, form) = StartupTheme( _settings );
		if( !_settings.FollowsSystem )
		{
			_settings.Palette = palette;
			_settings.Mode = ThemePresets.Palette( palette ).IsDark ? AppThemeMode.Dark : AppThemeMode.Light;
		}
		_settings.Form = form;
		_savedSettings = ThemeLogic.CloneSettings( _settings );
		_startupForm = form;
		_applied = ThemePresets.Palette( palette ).Scheme;
		DropUnknownOverrides();
		ApplyScheme( skipThemeDictionaryWalk: MatchesStartupApplied( palette ) );
		UpdatePanelBrush();
		UpdateTableRowHighlightBrushes();
	}

	private bool MatchesStartupApplied( PaletteName palette )
	{
		if( _startupApplied is not var (appliedPalette, appliedHc, appliedScheme) )
			return false;
		if( appliedPalette != palette || appliedHc != HighContrastText )
			return false;
		AppPalette targetPalette = ThemePresets.Palette( palette );
		IReadOnlyDictionary<string, uint> scheme = DisplayScheme( targetPalette, _settings.OverridesFor( targetPalette.IsDark ), HighContrastText );
		if( scheme.Count != appliedScheme.Count )
			return false;
		foreach( var (k, v) in scheme )
		{
			if( !appliedScheme.TryGetValue( k, out uint av ) || av != v )
				return false;
		}
		return true;
	}

	/// <summary>
	/// Whether the operating system was in dark mode when HackPDM started; set by the app before any theme is read.
	/// The "System" theme picks Light or Dark from it.
	/// </summary>
	public static bool SystemIsDark { get; set; }

	/// <summary>
	/// Polarity (dark vs light) actually applied at startup by <see cref="ApplyStartupResources"/>.
	/// On Windows, <see cref="Application.RequestedTheme"/> cannot be changed after the app constructor runs,
	/// so <see cref="ThemeService"/> uses this resolved startup polarity rather than the OS-locked constructor value.
	/// </summary>
	internal static bool? StartupIsDark { get; private set; }

	public PaletteName Palette => _settings.ResolvePalette( SystemIsDark );
	public bool FollowsSystem => _settings.FollowsSystem;
	public FormName Form => _settings.Form;
	public bool StyleNeedsRestart => ThemeLogic.StyleNeedsRestart( _settings.Form, _startupForm );
	public GraphTheme GraphTheme => GraphThemes.From( Palette, Form, _applied );
	public bool ShowTreeBranchLines => _settings.ShowTreeBranchLines;
	/// <summary>Settings → Accessibility → High-contrast text (stored with the accessibility settings, not the theme).</summary>
	public bool HighContrastText => UIStorage.GlobalData.Accessibility.HighContrastText;
	public bool IsDarkActive => ThemePresets.Palette( Palette ).IsDark;
	/// <summary>The chosen theme is light while the app started dark, or the other way round: a restart finishes the switch.</summary>
	public bool NeedsRestart => ThemeLogic.NeedsRestart( Palette, _startupDark );
	public bool HasUnsavedChanges => !ThemeLogic.SettingsEqual( _settings, _savedSettings );
	public string SavePath => AppSettingsStore.FilePath;

	public event Action? ThemeChanged;

	/// <summary>The theme settings as saved, or defaults when they can't be read.</summary>
	public static ThemeSettings ReadSavedSettings()
	{
		try
		{
			return UIStorage.IsLoaded
				? UIStorage.GlobalData.Theme ?? new ThemeSettings()
				: AppSettingsStore.LoadUiConfig().Theme ?? new ThemeSettings();
		}
		catch( Exception ex )
		{
			HackLogger.Warn( nameof( ThemeService ), $"Could not read saved theme; falling back to defaults: {ex.Message}", ex );
			return new ThemeSettings();
		}
	}

	public static (PaletteName Palette, FormName Form) ReadSavedTheme() => StartupTheme( ReadSavedSettings() );

	/// <summary>The saved Settings → Accessibility choices, or defaults when they can't be read.</summary>
	public static AccessibilitySettings ReadSavedAccessibility()
	{
		try
		{
			return UIStorage.IsLoaded
				? UIStorage.GlobalData.Accessibility ?? new AccessibilitySettings()
				: AppSettingsStore.LoadUiConfig().Accessibility ?? new AccessibilitySettings();
		}
		catch( Exception ex )
		{
			HackLogger.Warn( nameof( ThemeService ), $"Could not read accessibility settings: {ex.Message}", ex );
			return new AccessibilitySettings();
		}
	}

	/// <summary>The palette and form to start with (the smoke tests can ask for others).</summary>
	public static (PaletteName Palette, FormName Form) StartupTheme( ThemeSettings saved )
	{
#if SMOKE_TESTS
		if( HackPDM.SmokeTests.SmokeTestRunner.IsEnabled
			&& Environment.GetEnvironmentVariable( SmokeThemeVariable )?.Split( ':' ) is [ var palette, var form ] )
			return ( ThemePresets.ParsePalette( palette ), ThemePresets.ParseForm( form ) );
#endif
		return ( saved.ResolvePalette( SystemIsDark ), saved.Form );
	}

	/// <summary>Sets up the app resources from loaded <see cref="ThemeSettings"/> and <see cref="AccessibilitySettings"/>.</summary>
	public static void ApplyStartupResources(
		ResourceDictionary resources,
		ThemeSettings savedTheme,
		AccessibilitySettings accessibility,
		bool deferCompactRemoval = false )
	{
		var (palette, form) = StartupTheme( savedTheme );
		AppPalette activePalette = ThemePresets.Palette( palette );
		IReadOnlyDictionary<string, uint> activeScheme = DisplayScheme( activePalette, savedTheme.OverridesFor( activePalette.IsDark ), accessibility.HighContrastText );
		IReadOnlyDictionary<string, uint> lightScheme = activePalette.IsDark
			? DisplayScheme( ThemePresets.Palette( PaletteName.Light ), savedTheme.Light, accessibility.HighContrastText )
			: activeScheme;
		IReadOnlyDictionary<string, uint> darkScheme = activePalette.IsDark
			? activeScheme
			: DisplayScheme( ThemePresets.Palette( PaletteName.Dark ), savedTheme.Dark, accessibility.HighContrastText );

		ApplyStartupResourcesCore( resources, palette, form, activeScheme, lightScheme, darkScheme, deferCompactRemoval );
		_startupApplied = ( palette, accessibility.HighContrastText, activeScheme );
	}

	/// <summary>Sets up the app resources for a preset before any page loads: colors, corners, panel borders and density.</summary>
	public static void ApplyStartupResources(
		ResourceDictionary resources,
		PaletteName palette,
		FormName form,
		IReadOnlyDictionary<string, string>? overrides = null,
		bool highContrastText = false,
		bool deferCompactRemoval = false )
	{
		AppPalette activePalette = ThemePresets.Palette( palette );
		IReadOnlyDictionary<string, uint> activeScheme = DisplayScheme( activePalette, overrides, highContrastText );
		IReadOnlyDictionary<string, uint> lightScheme = activePalette.IsDark
			? DisplayScheme( ThemePresets.Palette( PaletteName.Light ), null, highContrastText )
			: activeScheme;
		IReadOnlyDictionary<string, uint> darkScheme = activePalette.IsDark
			? activeScheme
			: DisplayScheme( ThemePresets.Palette( PaletteName.Dark ), null, highContrastText );

		ApplyStartupResourcesCore( resources, palette, form, activeScheme, lightScheme, darkScheme, deferCompactRemoval );
		_startupApplied = ( palette, highContrastText, activeScheme );
	}

	private static void ApplyStartupResourcesCore(
		ResourceDictionary resources,
		PaletteName palette,
		FormName form,
		IReadOnlyDictionary<string, uint> activeScheme,
		IReadOnlyDictionary<string, uint> lightScheme,
		IReadOnlyDictionary<string, uint> darkScheme,
		bool deferCompactRemoval )
	{
		AppPalette resolvedPalette = ThemePresets.Palette( palette );
		StartupIsDark = resolvedPalette.IsDark;
		ApplySchemeResources( resources, activeScheme, lightScheme, darkScheme );
		AppForm f = ThemePresets.Form( form );
		resources[ "ControlCornerRadius" ] = new CornerRadius( f.ControlCornerRadius );
		resources[ "OverlayCornerRadius" ] = new CornerRadius( f.OverlayCornerRadius );
		resources[ PanelCornerKey ] = new CornerRadius( f.PanelCornerRadius );
		resources[ PanelThicknessKey ] = new Thickness( f.PanelBorderThickness );
		if( resources.TryGetValue( PanelStrokeKey, out object? stroke ) && stroke is SolidColorBrush brush )
			brush.Color = UiColors.ToUiColor( ThemePresets.PanelStroke( resolvedPalette, f ) );
		if( !deferCompactRemoval
			&& !f.CompactDensity
			&& resources.MergedDictionaries.FirstOrDefault( d => d.Source?.OriginalString.EndsWith( "Compact.xaml", StringComparison.OrdinalIgnoreCase ) == true ) is { } compact )
			resources.MergedDictionaries.Remove( compact );
	}

	/// <summary>A preset's scheme with saved overrides applied; unknown roles and unreadable colors are ignored.</summary>
	public static IReadOnlyDictionary<string, uint> EffectiveScheme( AppPalette palette, IReadOnlyDictionary<string, string>? overrides )
		=> ThemeLogic.EffectiveScheme( palette, overrides );

	/// <summary>The scheme as drawn: <see cref="EffectiveScheme"/>, with stronger text when High-contrast text is on.</summary>
	private static IReadOnlyDictionary<string, uint> DisplayScheme( AppPalette palette, IReadOnlyDictionary<string, string>? overrides, bool highContrastText )
		=> ThemeLogic.DisplayScheme( palette, overrides, highContrastText );

	/// <summary>
	/// Hands distinct Light/Dark schemes to Uno Material as its color override (so its derived and state colors follow
	/// them) and sets the app's own surface-container colors in the corresponding theme dictionaries of App.xaml.
	/// </summary>
	private static void ApplySchemeResources(
		ResourceDictionary resources,
		IReadOnlyDictionary<string, uint> activeScheme,
		IReadOnlyDictionary<string, uint> lightScheme,
		IReadOnlyDictionary<string, uint> darkScheme )
	{
		static ResourceDictionary BuildThemeColors( IReadOnlyDictionary<string, uint> scheme )
		{
			ResourceDictionary colors = new();
			foreach( string role in MaterialRoles.Names )
			{
				if( !MaterialRoles.IsAppRole( role ) )
					colors[ MaterialRoles.ColorKey( role ) ] = UiColors.ToUiColor( scheme[ role ] );
			}
			return colors;
		}

		ResourceDictionary colorOverride = new();
		colorOverride.ThemeDictionaries[ "Light" ] = BuildThemeColors( lightScheme );
		colorOverride.ThemeDictionaries[ "Dark" ] = BuildThemeColors( darkScheme );
		int themes = 0;
#pragma warning disable CS0618
		foreach( BaseTheme theme in FindMaterialThemes( resources ) )
		{
			theme.ColorOverrideDictionary = colorOverride;
			themes++;
		}
#pragma warning restore CS0618
		if( themes == 0 )
			HackLogger.Warn( nameof( ThemeService ), "No Material theme found in the app resources; the color preset only recolors brushes." );

		ApplyAppRolesToThemeDictionary( resources, "Default", activeScheme );
		ApplyAppRolesToThemeDictionary( resources, "Light", lightScheme );
		ApplyAppRolesToThemeDictionary( resources, "Dark", darkScheme );
	}

	private static void ApplyAppRolesToThemeDictionary(
		ResourceDictionary resources,
		string themeKey,
		IReadOnlyDictionary<string, uint> scheme )
	{
		if( !resources.ThemeDictionaries.TryGetValue( themeKey, out object? value ) || value is not ResourceDictionary themeDictionary )
			return;
		foreach( string role in MaterialRoles.Names )
		{
			if( !MaterialRoles.IsAppRole( role ) )
				continue;
			Color color = UiColors.ToUiColor( scheme[ role ] );
			themeDictionary[ MaterialRoles.ColorKey( role ) ] = color;
			if( themeDictionary.TryGetValue( MaterialRoles.BrushKey( role ), out object? brush ) && brush is SolidColorBrush solid )
				solid.Color = color;
		}
	}

	private static IEnumerable<BaseTheme> FindMaterialThemes( ResourceDictionary resources )
	{
		foreach( ResourceDictionary merged in resources.MergedDictionaries )
		{
			if( merged is BaseTheme theme )
				yield return theme;
			foreach( BaseTheme nested in FindMaterialThemes( merged ) )
				yield return nested;
		}
	}

	public static bool IsCompactDensity( ResourceDictionary resources )
		=> resources.MergedDictionaries.Any( d => d.Source?.OriginalString.EndsWith( "Compact.xaml", StringComparison.OrdinalIgnoreCase ) == true );

	public void Attach( Window window )
	{
		if( window.Content is not FrameworkElement root )
			return;
		_roots.RemoveAll( r => !r.TryGetTarget( out var existing ) || ReferenceEquals( existing, root ) );
		_roots.Add( new( root ) );

		if( GetBackground( root ) is null )
		{
			SolidColorBrush owned = new();
			_ownedBackgrounds.AddOrUpdate( root, owned );
			SetBackground( root, owned );
		}
		ApplyMode( root );
		if( !_bindingsPrewarmed && window.DispatcherQueue is { } dq )
		{
			_bindingsPrewarmed = true;
			dq.TryEnqueue( DispatcherQueuePriority.Low, PrewarmThemeBindings );
		}
	}

	private void PrewarmThemeBindings()
	{
		if( Application.Current?.Resources is not { } resources )
			return;
		IReadOnlyDictionary<string, uint> fluentBrushes = MaterialRoles.FluentBrushes( _applied );
		_ = GetThemeBindings( resources, "Light", fluentBrushes );
		_ = GetThemeBindings( resources, "Dark", fluentBrushes );
		_ = GetThemeBindings( resources, "Default", fluentBrushes );
	}

	/// <summary>Switches to a color preset, or with null to the system's light/dark setting; the choice is saved at once.</summary>
	public void SetPalette( PaletteName? palette )
	{
		if( palette is null ? _settings.FollowsSystem : _settings.Palette == palette )
			return;
		CancelDeferredThemeChanged();
		_settings.Palette = palette;
		_settings.Mode = palette is { } p
			? ThemePresets.Palette( p ).IsDark ? AppThemeMode.Dark : AppThemeMode.Light
			: AppThemeMode.System;
		PersistPresetChoice();
		ApplyScheme();
		UpdatePanelBrush();
		UpdateTableRowHighlightBrushes();
		ScheduleModeAndThemeChanged( applyMode: true );
	}

	public void SetForm( FormName form )
	{
		if( _settings.Form == form )
			return;
		CancelDeferredThemeChanged();
		_settings.Form = form;
		PersistPresetChoice();
		UpdatePanelBrush();
		UpdateTableRowHighlightBrushes();
		RefreshOwnedBackgrounds();
		ScheduleModeAndThemeChanged( applyMode: false );
	}

	private void ScheduleModeAndThemeChanged( bool applyMode )
	{
		if( applyMode )
			_pendingApplyMode = true;
		int version = ++_themeUpdateVersion;
		if( DispatcherQueue.GetForCurrentThread() is not { } dq )
		{
			if( _pendingApplyMode )
			{
				_pendingApplyMode = false;
				foreach( var root in LiveRoots() )
					ApplyMode( root );
			}
			ThemeChanged?.Invoke();
			return;
		}

		dq.TryEnqueue( DispatcherQueuePriority.Low, () =>
		{
			if( version != _themeUpdateVersion )
				return;
			if( _pendingApplyMode )
			{
				_pendingApplyMode = false;
				foreach( var root in LiveRoots() )
					ApplyMode( root );
			}
			dq.TryEnqueue( DispatcherQueuePriority.Low, () =>
			{
				if( version != _themeUpdateVersion )
					return;
				ThemeChanged?.Invoke();
			} );
		} );
	}

	/// <summary>Turns High-contrast text on or off for every open window; saved at once.</summary>
	public void SetHighContrastText( bool on )
	{
		AccessibilitySettings accessibility = UIStorage.GlobalData.Accessibility;
		if( accessibility.HighContrastText == on )
			return;
		accessibility.HighContrastText = on;
		UIStorage.SaveSafe();
		CancelDeferredThemeChanged();
		ApplyScheme();
		UpdateTableRowHighlightBrushes();
		RefreshOwnedBackgrounds();
		ThemeChanged?.Invoke();
	}

	public void SetShowTreeBranchLines( bool show, bool persistImmediately = true )
	{
		bool changed = _settings.ShowTreeBranchLines != show;
		if( changed )
			_settings.ShowTreeBranchLines = show;
		if( persistImmediately )
		{
			_savedSettings.ShowTreeBranchLines = show;
			UIStorage.GlobalData.Theme.ShowTreeBranchLines = show;
		}
		if( changed )
			ThemeChanged?.Invoke();
	}

	/// <summary>
	/// Saves the chosen color and shape presets right away, so they are kept even if the editor is left without pressing
	/// Save; color edits still wait for Save.
	/// </summary>
	private void PersistPresetChoice()
	{
		foreach( ThemeSettings target in new[] { _savedSettings, UIStorage.GlobalData.Theme } )
		{
			target.Palette = _settings.Palette;
			target.Mode = _settings.Mode;
			target.Form = _settings.Form;
		}
		UIStorage.SaveSafe();
	}

	private bool PresetApplies => ThemeLogic.PresetApplies( Palette, _startupDark );

	private void UpdatePanelBrush()
	{
		if( ThemeResources.TryGetBrush<SolidColorBrush>( PanelStrokeKey ) is { } brush )
			brush.Color = UiColors.ToUiColor( ThemePresets.PanelStroke( ThemePresets.Palette( Palette ), ThemePresets.Form( Form ) ) );
	}

	/// <summary>Selected table rows use Secondary Container, as in the Figma file table; hover and press add a light state layer.</summary>
	private void UpdateTableRowHighlightBrushes()
	{
		uint selected = _applied[ MaterialRoles.SecondaryContainer ];
		uint layer = _applied[ MaterialRoles.OnSecondaryContainer ] & 0x00FFFFFF;
		uint selectedHover = ThemePresets.Blend( 0x14000000 | layer, selected );
		uint selectedPressed = ThemePresets.Blend( 0x1F000000 | layer, selected );

		string targetDictKey = IsDarkActive ? "Dark" : "Light";
		SetThemeDictionaryBrush( Application.Current.Resources, targetDictKey, "TableViewRowBackgroundSelected", selected );
		SetThemeDictionaryBrush( Application.Current.Resources, targetDictKey, "TableViewRowBackgroundSelectedPointerOver", selectedHover );
		SetThemeDictionaryBrush( Application.Current.Resources, targetDictKey, "TableViewRowBackgroundSelectedPressed", selectedPressed );

		if( PresetApplies )
		{
			SetThemeDictionaryBrush( Application.Current.Resources, "Default", "TableViewRowBackgroundSelected", selected );
			SetThemeDictionaryBrush( Application.Current.Resources, "Default", "TableViewRowBackgroundSelectedPointerOver", selectedHover );
			SetThemeDictionaryBrush( Application.Current.Resources, "Default", "TableViewRowBackgroundSelectedPressed", selectedPressed );
		}

		static void SetThemeDictionaryBrush( ResourceDictionary root, string themeKey, string key, uint argb )
		{
			if( root.ThemeDictionaries.TryGetValue( themeKey, out object? tdObj )
				&& tdObj is ResourceDictionary td
				&& td.TryGetValue( key, out object? value )
				&& value is SolidColorBrush brush )
				brush.Color = UiColors.ToUiColor( argb );
		}
	}

	private void ApplyMode( FrameworkElement root )
	{
		ElementTheme targetMode = IsDarkActive ? ElementTheme.Dark : ElementTheme.Light;
		if( root.RequestedTheme != targetMode )
			root.RequestedTheme = targetMode;
		if( _ownedBackgrounds.TryGetValue( root, out SolidColorBrush? owned ) )
			owned.Color = PageBackgroundFor( targetMode );
	}

	private Color PageBackgroundFor( ElementTheme theme )
	{
		bool themeIsDark = theme == ElementTheme.Dark;
		if( themeIsDark == IsDarkActive && _applied.TryGetValue( MaterialRoles.Background, out uint bg ) )
			return UiColors.ToUiColor( bg );
		return themeIsDark == _startupDark && ThemeResources.TryGetBrush<SolidColorBrush>( PageBackgroundKey ) is { } brush
			? brush.Color
			: themeIsDark ? Color.FromArgb( 0xFF, 0x20, 0x20, 0x20 ) : Color.FromArgb( 0xFF, 0xF3, 0xF3, 0xF3 );
	}

	/// <summary>The current color of a Material role (with any override), or null for an unknown role.</summary>
	public ArgbColor? GetColor( string key )
		=> MaterialRoles.IsRole( key )
			? ArgbColor.FromPacked( ThemeLogic.EffectiveScheme( ThemePresets.Palette( Palette ), _settings.OverridesFor( IsDarkActive ) )[ key ] )
			: null;

	public bool IsOverridden( string key ) => _settings.OverridesFor( IsDarkActive ).ContainsKey( key );

	public void SetColor( string key, ArgbColor color )
	{
		if( NeedsRestart || !MaterialRoles.IsRole( key ) )
			return;
		_settings.OverridesFor( _startupDark )[ key ] = color.ToString();
		ApplyScheme();
		ScheduleCoalescedThemeChanged();
	}

	public void ResetColor( string key )
	{
		if( NeedsRestart || !_settings.OverridesFor( _startupDark ).Remove( key ) )
			return;
		CancelDeferredThemeChanged();
		ApplyScheme();
		UpdateTableRowHighlightBrushes();
		RefreshOwnedBackgrounds();
		ThemeChanged?.Invoke();
	}

	public void ResetAll()
	{
		if( NeedsRestart )
			return;
		CancelDeferredThemeChanged();
		_settings.OverridesFor( _startupDark ).Clear();
		ApplyScheme();
		UpdateTableRowHighlightBrushes();
		RefreshOwnedBackgrounds();
		ThemeChanged?.Invoke();
	}

	public void Revert()
	{
		CancelDeferredThemeChanged();
		_settings = ThemeLogic.CloneSettings( _savedSettings );
		ApplyScheme();
		UpdatePanelBrush();
		UpdateTableRowHighlightBrushes();
		foreach( var root in LiveRoots() )
			ApplyMode( root );
		ThemeChanged?.Invoke();
	}

	public void Save()
	{
		FlushDeferredThemeChanged();
		_savedSettings = ThemeLogic.CloneSettings( _settings );
		UIStorage.GlobalData.Theme = ThemeLogic.CloneSettings( _settings );
		UIStorage.Save();
	}

	public async Task SaveAsync()
	{
		FlushDeferredThemeChanged();
		ThemeSettings snapshot = ThemeLogic.CloneSettings( _settings );
		ThemeSettings previousGlobal = UIStorage.GlobalData.Theme;
		UIStorage.GlobalData.Theme = ThemeLogic.CloneSettings( snapshot );
		try
		{
			await UIStorage.SaveAsync();
			_savedSettings = snapshot;
		}
		catch
		{
			UIStorage.GlobalData.Theme = previousGlobal;
			throw;
		}
	}

	private void ScheduleCoalescedThemeChanged()
	{
		_themeChangePending = true;
		if( _coalesceTimer is null )
		{
			if( DispatcherQueue.GetForCurrentThread() is not { } queue )
			{
				FlushDeferredThemeChanged();
				return;
			}
			_coalesceTimer = queue.CreateTimer();
			_coalesceTimer.Interval = TimeSpan.FromMilliseconds( ColorDragCoalesceMs );
			_coalesceTimer.IsRepeating = false;
			_coalesceTimer.Tick += OnCoalesceTimerTick;
		}
		if( !_coalesceTimer.IsRunning )
			_coalesceTimer.Start();
	}

	private void OnCoalesceTimerTick( DispatcherQueueTimer sender, object args )
		=> FlushDeferredThemeChanged();

	private void CancelDeferredThemeChanged()
	{
		_coalesceTimer?.Stop();
		_themeChangePending = false;
	}

	private void FlushDeferredThemeChanged()
	{
		_coalesceTimer?.Stop();
		if( !_themeChangePending )
			return;
		_themeChangePending = false;
		UpdateTableRowHighlightBrushes();
		RefreshOwnedBackgrounds();
		ThemeChanged?.Invoke();
	}

	/// <summary>
	/// Recolors the role brushes, theme dictionaries, app control brushes, and Fluent brushes to the selected preset
	/// plus overrides. Cross-mode previews update the target mode's <c>ThemeDictionaries</c> and app brushes without
	/// clobbering the startup mode's dictionary so switching back restores the startup colors cleanly.
	/// </summary>
	private void ApplyScheme( bool skipThemeDictionaryWalk = false )
	{
		AppPalette targetPalette = ThemePresets.Palette( Palette );
		bool targetDark = targetPalette.IsDark;
		IReadOnlyDictionary<string, uint> scheme = DisplayScheme( targetPalette, _settings.OverridesFor( targetDark ), HighContrastText );
		IReadOnlyDictionary<string, uint> fluentBrushes = MaterialRoles.FluentBrushes( scheme );

		foreach( var (key, role) in MaterialRoles.AppBrushes )
			Recolor( key, scheme[ role ] );
		if( ThemeResources.TryGetBrush<LinearGradientBrush>( MaterialRoles.TabUnderlineBrushKey ) is { GradientStops.Count: >= 4 } underline )
		{
			Color primary = UiColors.ToUiColor( scheme[ MaterialRoles.Primary ] );
			underline.GradientStops[ ^2 ].Color = primary;
			underline.GradientStops[ ^1 ].Color = primary;
		}

		string targetDictKey = targetDark ? "Dark" : "Light";
		if( PresetApplies )
		{
			foreach( string role in MaterialRoles.Names )
				Recolor( MaterialRoles.BrushKey( role ), scheme[ role ] );
			foreach( var (key, argb) in fluentBrushes )
				Recolor( key, argb );
			if( !skipThemeDictionaryWalk )
			{
				RecolorThemeDictionaries( Application.Current.Resources, targetDictKey, scheme, fluentBrushes );
				RecolorThemeDictionaries( Application.Current.Resources, "Default", scheme, fluentBrushes );
			}
		}
		else
		{
			// Keep EntryTableView / PaneSplitter accent highlights aligned with cross-mode previews without
			// disturbing startup-mode surface/page background brushes (restored on switch-back via fluentBrushes).
			if( fluentBrushes.TryGetValue( "AccentFillColorDefaultBrush", out uint accentArgb ) )
				Recolor( "AccentFillColorDefaultBrush", accentArgb );
			if( !skipThemeDictionaryWalk )
				RecolorThemeDictionaries( Application.Current.Resources, targetDictKey, scheme, fluentBrushes );
		}

		_applied = scheme;
	}

	private sealed record ThemeDictionaryBinding(
		ResourceDictionary? ThemeDictionary,
		(string Role, string ColorKey)[] ColorEntries,
		(string Role, SolidColorBrush Brush)[] RoleBrushes,
		(string Key, SolidColorBrush Brush)[] FluentBrushes,
		ResourceDictionary? OverrideDictionary );

	private static readonly (string Role, string ColorKey)[] NonAppMaterialColorKeys = MaterialRoles.Names
		.Where( static r => !MaterialRoles.IsAppRole( r ) )
		.Select( static r => ( r, MaterialRoles.ColorKey( r ) ) )
		.ToArray();

	private void RecolorThemeDictionaries(
		ResourceDictionary resources,
		string themeKey,
		IReadOnlyDictionary<string, uint> scheme,
		IReadOnlyDictionary<string, uint> fluentBrushes )
	{
		foreach( ThemeDictionaryBinding binding in GetThemeBindings( resources, themeKey, fluentBrushes ) )
		{
			if( binding.ThemeDictionary is { } td )
			{
				foreach( var (role, colorKey) in binding.ColorEntries )
					td[ colorKey ] = UiColors.ToUiColor( scheme[ role ] );
				foreach( var (role, brush) in binding.RoleBrushes )
					brush.Color = UiColors.ToUiColor( scheme[ role ] );
				foreach( var (key, brush) in binding.FluentBrushes )
				{
					if( fluentBrushes.TryGetValue( key, out uint argb ) )
						brush.Color = UiColors.ToUiColor( argb );
				}
			}

			if( binding.OverrideDictionary is { } od )
			{
				foreach( var (role, colorKey) in NonAppMaterialColorKeys )
					od[ colorKey ] = UiColors.ToUiColor( scheme[ role ] );
			}
		}
	}

	private ThemeDictionaryBinding[] GetThemeBindings(
		ResourceDictionary root,
		string themeKey,
		IReadOnlyDictionary<string, uint> fluentBrushes )
	{
		(ResourceDictionary Dict, BaseTheme? Base)[] dictionaries = GetThemeableDictionaries( root );
		if( _themeBindingsByKey.TryGetValue( themeKey, out ThemeDictionaryBinding[]? cached ) )
			return cached;

		List<ThemeDictionaryBinding> bindings = [];
		foreach( var (dict, baseTheme) in dictionaries )
		{
			ResourceDictionary? td = dict.ThemeDictionaries.TryGetValue( themeKey, out object? tdObj )
				&& tdObj is ResourceDictionary resolvedTd
				? resolvedTd
				: null;

			List<(string Role, string ColorKey)> colorEntries = [];
			List<(string Role, SolidColorBrush Brush)> roleBrushes = [];
			List<(string Key, SolidColorBrush Brush)> fluentTargets = [];

			if( td is not null )
			{
				foreach( string role in MaterialRoles.Names )
				{
					string colorKey = MaterialRoles.ColorKey( role );
					if( td.ContainsKey( colorKey ) )
						colorEntries.Add( ( role, colorKey ) );
					string brushKey = MaterialRoles.BrushKey( role );
					if( td.TryGetValue( brushKey, out object? b ) && b is SolidColorBrush sb )
						roleBrushes.Add( ( role, sb ) );
				}
				foreach( string key in fluentBrushes.Keys )
				{
					if( td.TryGetValue( key, out object? fb ) && fb is SolidColorBrush fsb )
						fluentTargets.Add( ( key, fsb ) );
				}
			}

#pragma warning disable CS0618
			ResourceDictionary? od = baseTheme?.ColorOverrideDictionary is { } overrideDict
#pragma warning restore CS0618
				&& overrideDict.ThemeDictionaries.TryGetValue( themeKey, out object? odObj )
				&& odObj is ResourceDictionary resolvedOd
				? resolvedOd
				: null;

			if( colorEntries.Count == 0 && roleBrushes.Count == 0 && fluentTargets.Count == 0 && od is null )
				continue;

			bindings.Add( new ThemeDictionaryBinding(
				td,
				[ .. colorEntries ],
				[ .. roleBrushes ],
				[ .. fluentTargets ],
				od ) );
		}

		ThemeDictionaryBinding[] result = [ .. bindings ];
		_themeBindingsByKey[ themeKey ] = result;
		return result;
	}

	private (ResourceDictionary Dict, BaseTheme? Base)[] GetThemeableDictionaries( ResourceDictionary root )
	{
		if( ReferenceEquals( _cachedResourcesRoot, root ) && _themeableDictionaries is { } cached )
			return cached;

		_themeBindingsByKey.Clear();
		List<(ResourceDictionary Dict, BaseTheme? Base)> list = [];
		CollectThemeableDictionaries( root, list );
		_cachedResourcesRoot = root;
		return _themeableDictionaries = [ .. list ];
	}

	private static void CollectThemeableDictionaries( ResourceDictionary resources, List<(ResourceDictionary Dict, BaseTheme? Base)> list )
	{
#pragma warning disable CS0618
		BaseTheme? baseTheme = resources as BaseTheme;
#pragma warning restore CS0618
		if( resources.ThemeDictionaries.Count > 0 || baseTheme is not null )
			list.Add( ( resources, baseTheme ) );

		foreach( ResourceDictionary merged in resources.MergedDictionaries )
			CollectThemeableDictionaries( merged, list );
	}

	private static void Recolor( string key, uint argb )
	{
		if( ThemeResources.TryGetBrush<SolidColorBrush>( key ) is { } brush )
			brush.Color = UiColors.ToUiColor( argb );
	}

	/// <summary>Removes saved overrides that are not Material roles (from before the presets became Material schemes).</summary>
	private void DropUnknownOverrides()
	{
		int dropped = ThemeLogic.DropUnknownOverrides( _settings );
		_ = ThemeLogic.DropUnknownOverrides( _savedSettings );
		_ = ThemeLogic.DropUnknownOverrides( UIStorage.GlobalData.Theme );
		if( dropped > 0 )
			HackLogger.Info( nameof( ThemeService ), $"Reset {dropped} saved theme color(s) from the old Windows-style color list; the Theme Editor now edits Material colors." );
	}

	private void RefreshOwnedBackgrounds()
	{
		ElementTheme targetMode = IsDarkActive ? ElementTheme.Dark : ElementTheme.Light;
		foreach( var root in LiveRoots() )
		{
			if( _ownedBackgrounds.TryGetValue( root, out SolidColorBrush? owned ) )
				owned.Color = PageBackgroundFor( targetMode );
		}
	}

	private IEnumerable<FrameworkElement> LiveRoots()
	{
		_roots.RemoveAll( static r => !r.TryGetTarget( out _ ) );
		for( int i = 0; i < _roots.Count; i++ )
		{
			if( _roots[ i ].TryGetTarget( out var root ) )
				yield return root;
		}
	}

	private static Brush? GetBackground( FrameworkElement element ) => element switch
	{
		Panel panel => panel.Background,
		Control control => control.Background,
		Border border => border.Background,
		_ => null,
	};

	private static void SetBackground( FrameworkElement element, Brush brush )
	{
		switch( element )
		{
			case Panel panel: panel.Background = brush; break;
			case Control control: control.Background = brush; break;
			case Border border: border.Background = brush; break;
		}
	}
}
