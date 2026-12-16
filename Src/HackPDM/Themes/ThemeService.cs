using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;
using HackPDM.Core.Graph;
using HackPDM.Core.Theming;
using HackPDM.Infrastructure;
using HackPDM.Storage;

using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

using Uno.Themes;

using Color = Windows.UI.Color;

namespace HackPDM.Themes;

/// <summary>Applies, edits, and saves color/shape presets and per-color overrides across all open windows.</summary>
public sealed class ThemeService
{
	private const string PageBackgroundKey = "ApplicationPageBackgroundThemeBrush";
	private const int ColorDragCoalesceMs = 30;
	public const string PanelStrokeKey = "HackPanelStrokeBrush";
	public const string PanelCornerKey = "HackPanelCornerRadius";
	public const string PanelThicknessKey = "HackPanelBorderThickness";
	public const string TableViewRowAlternateKey = "TableViewRowBackgroundAlternate";

	private sealed record ThemeDictionaryBinding(
		ResourceDictionary? ThemeDictionary,
		(string Role, string ColorKey)[] ColorEntries,
		(string Role, SolidColorBrush Brush)[] RoleBrushes,
		(string Key, SolidColorBrush Brush)[] FluentBrushes,
		ResourceDictionary? OverrideDictionary );

	private static readonly (string Role, string ColorKey)[] NonAppMaterialColorKeys = MaterialRoles.Names
		.Where( static r => !MaterialRoles.IsAppRole( r ) )
		.Select( static r => (r, MaterialRoles.ColorKey( r )) )
		.ToArray();

	private static (PaletteName Palette, bool HighContrast, IReadOnlyDictionary<string, uint> Scheme)? _startupApplied;

	private readonly List<WeakReference<FrameworkElement>> _roots = [];
	private readonly ConditionalWeakTable<FrameworkElement, SolidColorBrush> _ownedBackgrounds = [];
	private readonly Dictionary<string, ThemeDictionaryBinding[]> _themeBindingsByKey = new( StringComparer.Ordinal );
	private readonly bool _startupDark = StartupIsDark ?? ( Application.Current.RequestedTheme == ApplicationTheme.Dark );
	private readonly FormName _startupForm;

	private IReadOnlyDictionary<string, uint> _applied;
	private ThemeSettings _savedSettings;
	private ThemeSettings _settings;
	private DispatcherQueueTimer? _coalesceTimer;
	private bool _themeChangePending;
	private int _themeUpdateVersion;
	private bool _pendingApplyMode;
	private bool _bindingsPrewarmed;
	private ResourceDictionary? _cachedResourcesRoot;
	private (ResourceDictionary Dict, BaseTheme? Base)[]? _themeableDictionaries;

	public ThemeService()
	{
		_settings = ThemeRules.CloneSettings( UIStorage.GlobalData.Theme );
		(PaletteName palette, FormName form) = StartupTheme( _settings );
		if( !_settings.FollowsSystem )
		{
			_settings.Palette = palette;
			_settings.Mode = ThemePresets.Palette( palette ).IsDark ? AppThemeMode.Dark : AppThemeMode.Light;
		}
		_settings.Form = form;
		_savedSettings = ThemeRules.CloneSettings( _settings );
		_startupForm = form;
		_applied = ThemePresets.Palette( palette ).Scheme;
		DropUnknownOverrides();
		ApplyScheme( skipThemeDictionaryWalk: MatchesStartupApplied( palette ) );
		UpdateDerivedBrushes( updatePanel: true );
	}

	public static bool SystemIsDark { get; set; }
	internal static bool? StartupIsDark { get; private set; }

	public PaletteName Palette => _settings.ResolvePalette( SystemIsDark );
	public bool FollowsSystem => _settings.FollowsSystem;
	public FormName Form => _settings.Form;
	public bool StyleNeedsRestart => ThemeRules.StyleNeedsRestart( _settings.Form, _startupForm );
	public GraphTheme GraphTheme => GraphThemes.From( Palette, Form, _applied );
	public bool ShowTreeBranchLines => _settings.ShowTreeBranchLines;
	public bool HighContrastText => UIStorage.GlobalData.Accessibility.HighContrastText;
	public bool IsDarkActive => ThemePresets.Palette( Palette ).IsDark;
	public ArgbColor AlternateRowColor => ArgbColor.FromPacked( ThemePresets.AlternateRowTint( _applied, IsDarkActive ) );
	public bool NeedsRestart => ThemeRules.NeedsRestart( Palette, _startupDark );
	public bool HasUnsavedChanges => !ThemeRules.SettingsEqual( _settings, _savedSettings );
	public string SavePath => AppSettingsStore.FilePath;
	private bool PresetApplies => ThemeRules.PresetApplies( Palette, _startupDark );

	public event Action? ThemeChanged;
	public event Action? BranchLinesChanged;

	public static ThemeSettings ReadSavedSettings()
		=> ReadSavedSection( static cfg => cfg.Theme, "saved theme; falling back to defaults" );

	public static (PaletteName Palette, FormName Form) ReadSavedTheme() => StartupTheme( ReadSavedSettings() );

	public static AccessibilitySettings ReadSavedAccessibility()
		=> ReadSavedSection( static cfg => cfg.Accessibility, "accessibility settings" );

	public static (PaletteName Palette, FormName Form) StartupTheme( ThemeSettings saved )
	{
		return (saved.ResolvePalette( SystemIsDark ), saved.Form);
	}

	public static IReadOnlyDictionary<string, uint> EffectiveScheme( AppPalette palette, IReadOnlyDictionary<string, string>? overrides )
		=> ThemeRules.EffectiveScheme( palette, overrides );

	public static bool IsCompactDensity( ResourceDictionary resources ) => FindCompactDictionary( resources ) is not null;

	public static void ApplyStartupResources(
		ResourceDictionary resources,
		ThemeSettings savedTheme,
		AccessibilitySettings accessibility,
		bool deferCompactRemoval = false )
	{
		(PaletteName palette, FormName form) = StartupTheme( savedTheme );
		ApplyStartupResourcesCore(
			resources, palette, form,
			savedTheme.OverridesFor( ThemePresets.Palette( palette ).IsDark ),
			savedTheme.Light, savedTheme.Dark,
			accessibility.HighContrastText, deferCompactRemoval );
	}

	public static void ApplyStartupResources(
		ResourceDictionary resources,
		PaletteName palette,
		FormName form,
		IReadOnlyDictionary<string, string>? overrides = null,
		bool highContrastText = false,
		bool deferCompactRemoval = false )
		=> ApplyStartupResourcesCore( resources, palette, form, overrides, null, null, highContrastText, deferCompactRemoval );

	// ------------------------------------------------------------------ window attachment & mutations

	public void Attach( Window window )
	{
		if( window.Content is not FrameworkElement root )
			return;
		_roots.RemoveAll( r => !r.TryGetTarget( out FrameworkElement? existing ) || ReferenceEquals( existing, root ) );
		_roots.Add( new( root ) );
		EnsureOwnedBackground( root );
		ApplyMode( root );
		AccessibilityService.Attach( window );
		if( !_bindingsPrewarmed && window.DispatcherQueue is { } dq )
		{
			_bindingsPrewarmed = true;
			dq.TryEnqueue( DispatcherQueuePriority.Low, PrewarmThemeBindings );
		}
	}

	public void SetPalette( PaletteName? palette )
	{
		if( palette is null ? _settings.FollowsSystem : _settings.Palette == palette )
			return;
		_settings.Palette = palette;
		_settings.Mode = palette is { } p
			? ( ThemePresets.Palette( p ).IsDark ? AppThemeMode.Dark : AppThemeMode.Light )
			: AppThemeMode.System;
		PersistPresetChoice();
		ApplyUpdate( recolorScheme: true, updatePanel: true, applyMode: true, deferNotify: true );
	}

	public void SetForm( FormName form )
	{
		if( _settings.Form == form )
			return;
		_settings.Form = form;
		PersistPresetChoice();
		ApplyUpdate( recolorScheme: false, updatePanel: true, applyMode: false, deferNotify: true );
	}

	public void SetHighContrastText( bool on )
	{
		AccessibilitySettings accessibility = UIStorage.GlobalData.Accessibility;
		if( accessibility.HighContrastText == on )
			return;
		accessibility.HighContrastText = on;
		UIStorage.SaveSafe();
		ApplyUpdate( recolorScheme: true, updatePanel: false, applyMode: false, deferNotify: false );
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
			BranchLinesChanged?.Invoke();
	}

	public IReadOnlyDictionary<string, uint> GetEffectiveScheme()
		=> ThemeRules.EffectiveScheme( ThemePresets.Palette( Palette ), _settings.OverridesFor( IsDarkActive ) );

	public ArgbColor? GetColor( string key )
		=> MaterialRoles.IsRole( key ) ? ArgbColor.FromPacked( GetEffectiveScheme()[ key ] ) : null;

	public bool IsOverridden( string key ) => _settings.OverridesFor( IsDarkActive ).ContainsKey( key );

	public void SetColor( string key, ArgbColor color )
	{
		if( NeedsRestart || !MaterialRoles.IsRole( key ) )
			return;
		_settings.OverridesFor( _startupDark )[ key ] = color.ToString();
		ScheduleCoalescedThemeChanged();
	}

	public void ResetColor( string key )
	{
		if( !NeedsRestart && _settings.OverridesFor( _startupDark ).Remove( key ) )
			ApplyUpdate( recolorScheme: true, updatePanel: false, applyMode: false, deferNotify: false );
	}

	public void ResetAll()
	{
		if( NeedsRestart )
			return;
		_settings.OverridesFor( _startupDark ).Clear();
		ApplyUpdate( recolorScheme: true, updatePanel: false, applyMode: false, deferNotify: false );
	}

	public void Revert()
	{
		_settings = ThemeRules.CloneSettings( _savedSettings );
		ApplyUpdate( recolorScheme: true, updatePanel: true, applyMode: true, deferNotify: false );
	}

	public void Save()
	{
		_savedSettings = PrepareSaveSnapshot();
		UIStorage.Save();
	}

	public async Task SaveAsync()
	{
		ThemeSettings previousGlobal = UIStorage.GlobalData.Theme;
		ThemeSettings snapshot = PrepareSaveSnapshot();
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

	// ------------------------------------------------------------------ startup & scheme application

	private static void ApplyStartupResourcesCore(
		ResourceDictionary resources,
		PaletteName palette,
		FormName form,
		IReadOnlyDictionary<string, string>? activeOverrides,
		IReadOnlyDictionary<string, string>? lightOverrides,
		IReadOnlyDictionary<string, string>? darkOverrides,
		bool highContrastText,
		bool deferCompactRemoval )
	{
		AppPalette resolved = ThemePresets.Palette( palette );
		IReadOnlyDictionary<string, uint> active = ThemeRules.DisplayScheme( resolved, activeOverrides, highContrastText );
		IReadOnlyDictionary<string, uint> light = resolved.IsDark
			? ThemeRules.DisplayScheme( ThemePresets.Palette( PaletteName.Light ), lightOverrides, highContrastText )
			: active;
		IReadOnlyDictionary<string, uint> dark = resolved.IsDark
			? active
			: ThemeRules.DisplayScheme( ThemePresets.Palette( PaletteName.Dark ), darkOverrides, highContrastText );

		StartupIsDark = resolved.IsDark;
		ApplySchemeResources( resources, active, light, dark, resolved.IsDark );
		AppForm f = ThemePresets.Form( form );
		ThemeResources.Set( resources, "ControlCornerRadius", new CornerRadius( f.ControlCornerRadius ) );
		ThemeResources.Set( resources, "OverlayCornerRadius", new CornerRadius( f.OverlayCornerRadius ) );
		CornerRadius panelCorner = new( f.PanelCornerRadius );
		Thickness panelThickness = new( f.PanelBorderThickness );
		foreach( string key in (string[])[ "Default", "Light", "Dark" ] ) {
			if( TryGetThemeDict( resources, key ) is not { } td )
				continue;
			ThemeResources.Set( td, PanelCornerKey, panelCorner );
			ThemeResources.Set( td, PanelThicknessKey, panelThickness );
		}
		RecolorIn( resources, PanelStrokeKey, ThemePresets.PanelStroke( resolved, f ) );
		if( !deferCompactRemoval && !f.CompactDensity && FindCompactDictionary( resources ) is { } compact )
			resources.MergedDictionaries.Remove( compact );
		_startupApplied = (palette, highContrastText, active);
	}

	private static void ApplySchemeResources(
		ResourceDictionary resources,
		IReadOnlyDictionary<string, uint> activeScheme,
		IReadOnlyDictionary<string, uint> lightScheme,
		IReadOnlyDictionary<string, uint> darkScheme,
		bool activeIsDark )
	{
		ResourceDictionary colorOverride = new();
		colorOverride.ThemeDictionaries[ "Light" ] = BuildThemeColors( lightScheme );
		colorOverride.ThemeDictionaries[ "Dark" ] = BuildThemeColors( darkScheme );
		int themes = 0;
#pragma warning disable CS0618
		foreach( BaseTheme theme in EnumerateDictionaries( resources ).OfType<BaseTheme>() )
		{
			theme.ColorOverrideDictionary = colorOverride;
			themes++;
		}
#pragma warning restore CS0618
		if( themes == 0 )
			HackLogger.Warn( nameof( ThemeService ), "No Material theme found in the app resources; the color preset only recolors brushes." );

		foreach( var (key, scheme, isDark) in new[] { ("Default", activeScheme, activeIsDark), ("Light", lightScheme, false), ("Dark", darkScheme, true) } )
		{
			if( TryGetThemeDict( resources, key ) is not { } td )
				continue;
			foreach( string role in MaterialRoles.Names.Where( MaterialRoles.IsAppRole ) )
			{
				ThemeResources.Set( td, MaterialRoles.ColorKey( role ), UiColors.ToUiColor( scheme[ role ] ) );
				RecolorIn( td, MaterialRoles.BrushKey( role ), scheme[ role ] );
			}
			RecolorIn( td, TableViewRowAlternateKey, ThemePresets.AlternateRowTint( scheme, isDark ) );
		}

		static ResourceDictionary BuildThemeColors( IReadOnlyDictionary<string, uint> scheme )
		{
			ResourceDictionary colors = new();
			foreach( var (role, colorKey) in NonAppMaterialColorKeys )
				colors[ colorKey ] = UiColors.ToUiColor( scheme[ role ] );
			return colors;
		}
	}

	private void ApplyScheme( bool skipThemeDictionaryWalk = false )
	{
		AppPalette targetPalette = ThemePresets.Palette( Palette );
		IReadOnlyDictionary<string, uint> scheme = ThemeRules.DisplayScheme(
			targetPalette, _settings.OverridesFor( targetPalette.IsDark ), HighContrastText );
		IReadOnlyDictionary<string, uint> fluentBrushes = MaterialRoles.FluentBrushes( scheme );
		ResourceDictionary resources = Application.Current.Resources;

		foreach( var (key, role) in MaterialRoles.AppBrushes )
			RecolorIn( resources, key, scheme[ role ] );
		if( ThemeResources.TryGetBrush<LinearGradientBrush>( MaterialRoles.TabUnderlineBrushKey ) is { GradientStops.Count: >= 4 } underline )
		{
			Color primary = UiColors.ToUiColor( scheme[ MaterialRoles.Primary ] );
			underline.GradientStops[ ^2 ].Color = primary;
			underline.GradientStops[ ^1 ].Color = primary;
		}

		string targetDictKey = targetPalette.IsDark ? "Dark" : "Light";
		if( PresetApplies )
		{
			foreach( string role in MaterialRoles.Names )
				RecolorIn( resources, MaterialRoles.BrushKey( role ), scheme[ role ] );
			foreach( var (key, argb) in fluentBrushes )
				RecolorIn( resources, key, argb );
		}
		else if( fluentBrushes.TryGetValue( "AccentFillColorDefaultBrush", out uint accentArgb ) )
		{
			RecolorIn( resources, "AccentFillColorDefaultBrush", accentArgb );
		}

		if( !skipThemeDictionaryWalk )
		{
			foreach( string dictKey in PresetApplies ? [ targetDictKey, "Default" ] : (string[])[ targetDictKey ] )
				RecolorThemeDictionaries( resources, dictKey, scheme, fluentBrushes );
		}
		_applied = scheme;
	}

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
					SetColorIfChanged( td, colorKey, scheme[ role ] );
				foreach( var (role, brush) in binding.RoleBrushes )
					SetBrushColor( brush, scheme[ role ] );
				foreach( var (key, brush) in binding.FluentBrushes )
				{
					if( fluentBrushes.TryGetValue( key, out uint argb ) )
						SetBrushColor( brush, argb );
				}
			}
			if( binding.OverrideDictionary is { } od )
			{
				foreach( var (role, colorKey) in NonAppMaterialColorKeys )
					SetColorIfChanged( od, colorKey, scheme[ role ] );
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
			ResourceDictionary? td = TryGetThemeDict( dict, themeKey );
			List<(string Role, string ColorKey)> colorEntries = [];
			List<(string Role, SolidColorBrush Brush)> roleBrushes = [];
			List<(string Key, SolidColorBrush Brush)> fluentTargets = [];

			if( td is not null )
			{
				foreach( string role in MaterialRoles.Names )
				{
					string colorKey = MaterialRoles.ColorKey( role );
					if( td.ContainsKey( colorKey ) )
						colorEntries.Add( (role, colorKey) );
					if( td.TryGetValue( MaterialRoles.BrushKey( role ), out object? b ) && b is SolidColorBrush sb )
						roleBrushes.Add( (role, sb) );
				}
				foreach( string key in fluentBrushes.Keys )
				{
					if( td.TryGetValue( key, out object? fb ) && fb is SolidColorBrush fsb )
						fluentTargets.Add( (key, fsb) );
				}
			}

#pragma warning disable CS0618
			ResourceDictionary? od = baseTheme?.ColorOverrideDictionary is { } overrideDict
				? TryGetThemeDict( overrideDict, themeKey )
				: null;
#pragma warning restore CS0618
			if( colorEntries.Count > 0 || roleBrushes.Count > 0 || fluentTargets.Count > 0 || od is not null )
				bindings.Add( new ThemeDictionaryBinding( td, [ .. colorEntries ], [ .. roleBrushes ], [ .. fluentTargets ], od ) );
		}
		return _themeBindingsByKey[ themeKey ] = [ .. bindings ];
	}

	private (ResourceDictionary Dict, BaseTheme? Base)[] GetThemeableDictionaries( ResourceDictionary root )
	{
		if( ReferenceEquals( _cachedResourcesRoot, root ) && _themeableDictionaries is { } cached )
			return cached;
		_themeBindingsByKey.Clear();
		_cachedResourcesRoot = root;
#pragma warning disable CS0618
		return _themeableDictionaries =
		[
			.. EnumerateDictionaries( root )
				.Select( static d => (Dict: d, Base: d as BaseTheme) )
				.Where( static pair => pair.Dict.ThemeDictionaries.Count > 0 || pair.Base is not null )
		];
#pragma warning restore CS0618
	}

	// ------------------------------------------------------------------ refresh, coalescing & helpers

	private void ApplyUpdate( bool recolorScheme, bool updatePanel, bool applyMode, bool deferNotify )
	{
		CancelDeferredThemeChanged();
		if( recolorScheme )
			ApplyScheme();
		UpdateDerivedBrushes( updatePanel );
		if( deferNotify )
		{
			if( !applyMode )
				ApplyToRoots( applyMode: false );
			ScheduleModeAndThemeChanged( applyMode );
			return;
		}
		ApplyToRoots( applyMode );
		ThemeChanged?.Invoke();
	}

	private void ScheduleModeAndThemeChanged( bool applyMode )
	{
		_pendingApplyMode |= applyMode;
		int version = ++_themeUpdateVersion;
		if( DispatcherQueue.GetForCurrentThread() is not { } dq )
		{
			FlushPendingMode();
			ThemeChanged?.Invoke();
			return;
		}
		dq.TryEnqueue( DispatcherQueuePriority.Low, () =>
		{
			if( version != _themeUpdateVersion )
				return;
			FlushPendingMode();
			dq.TryEnqueue( DispatcherQueuePriority.Low, () =>
			{
				if( version == _themeUpdateVersion )
					ThemeChanged?.Invoke();
			} );
		} );
	}

	private void FlushPendingMode()
	{
		if( !_pendingApplyMode )
			return;
		_pendingApplyMode = false;
		ApplyToRoots( applyMode: true );
	}

	private void PrewarmThemeBindings()
	{
		if( Application.Current?.Resources is not { } resources )
			return;
		IReadOnlyDictionary<string, uint> fluentBrushes = MaterialRoles.FluentBrushes( _applied );
		foreach( string key in (string[])[ "Light", "Dark", "Default" ] )
			_ = GetThemeBindings( resources, key, fluentBrushes );
	}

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

	private void UpdateDerivedBrushes( bool updatePanel )
	{
		ResourceDictionary resources = Application.Current.Resources;
		if( updatePanel )
			RecolorIn( resources, PanelStrokeKey, ThemePresets.PanelStroke( ThemePresets.Palette( Palette ), ThemePresets.Form( Form ) ) );

		uint alternate = ThemePresets.AlternateRowTint( _applied, IsDarkActive );
		uint selected = _applied[ MaterialRoles.SecondaryContainer ];
		uint layer = _applied[ MaterialRoles.OnSecondaryContainer ] & 0x00FFFFFF;
		uint selectedHover = ThemePresets.Blend( 0x14000000 | layer, selected );
		uint selectedPressed = ThemePresets.Blend( 0x1F000000 | layer, selected );
		string targetDictKey = IsDarkActive ? "Dark" : "Light";
		foreach( string dictKey in PresetApplies ? [ targetDictKey, "Default" ] : (string[])[ targetDictKey ] )
		{
			if( TryGetThemeDict( resources, dictKey ) is not { } td )
				continue;
			RecolorIn( td, TableViewRowAlternateKey, alternate );
			RecolorIn( td, "TableViewRowBackgroundSelected", selected );
			RecolorIn( td, "TableViewRowBackgroundSelectedPointerOver", selectedHover );
			RecolorIn( td, "TableViewRowBackgroundSelectedPressed", selectedPressed );
		}
	}

	private void ApplyToRoots( bool applyMode )
	{
		ElementTheme targetMode = IsDarkActive ? ElementTheme.Dark : ElementTheme.Light;
		foreach( FrameworkElement root in LiveRoots() )
		{
			if( applyMode && root.RequestedTheme != targetMode )
				root.RequestedTheme = targetMode;
			UpdateOwnedBackground( root, targetMode );
		}
	}

	private void ApplyMode( FrameworkElement root )
	{
		ElementTheme targetMode = IsDarkActive ? ElementTheme.Dark : ElementTheme.Light;
		if( root.RequestedTheme != targetMode )
			root.RequestedTheme = targetMode;
		UpdateOwnedBackground( root, targetMode );
	}

	private void UpdateOwnedBackground( FrameworkElement root, ElementTheme targetMode )
	{
		if( !_ownedBackgrounds.TryGetValue( root, out SolidColorBrush? owned ) )
			return;
		bool themeIsDark = targetMode == ElementTheme.Dark;
		owned.Color = themeIsDark == IsDarkActive && _applied.TryGetValue( MaterialRoles.Background, out uint bg )
			? UiColors.ToUiColor( bg )
			: themeIsDark == _startupDark && ThemeResources.TryGetBrush<SolidColorBrush>( PageBackgroundKey ) is { } brush
				? brush.Color
				: themeIsDark ? Color.FromArgb( 0xFF, 0x20, 0x20, 0x20 ) : Color.FromArgb( 0xFF, 0xF3, 0xF3, 0xF3 );
	}

	private ThemeSettings PrepareSaveSnapshot()
	{
		FlushDeferredThemeChanged();
		ThemeSettings snapshot = ThemeRules.CloneSettings( _settings );
		UIStorage.GlobalData.Theme = ThemeRules.CloneSettings( snapshot );
		return snapshot;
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
			_coalesceTimer.Tick += ( _, _ ) => FlushDeferredThemeChanged();
		}
		if( !_coalesceTimer.IsRunning )
			_coalesceTimer.Start();
	}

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
		ApplyScheme();
		UpdateDerivedBrushes( updatePanel: false );
		ApplyToRoots( applyMode: false );
		ThemeChanged?.Invoke();
	}

	private bool MatchesStartupApplied( PaletteName palette )
	{
		if( _startupApplied is not var (appliedPalette, appliedHc, appliedScheme)
			|| appliedPalette != palette
			|| appliedHc != HighContrastText )
			return false;
		AppPalette target = ThemePresets.Palette( palette );
		IReadOnlyDictionary<string, uint> scheme = ThemeRules.DisplayScheme(
			target, _settings.OverridesFor( target.IsDark ), HighContrastText );
		return scheme.Count == appliedScheme.Count && scheme.All( kv => appliedScheme.TryGetValue( kv.Key, out uint av ) && av == kv.Value );
	}

	private void DropUnknownOverrides()
	{
		int dropped = ThemeRules.DropUnknownOverrides( _settings );
		_ = ThemeRules.DropUnknownOverrides( _savedSettings );
		_ = ThemeRules.DropUnknownOverrides( UIStorage.GlobalData.Theme );
		if( dropped > 0 )
		{
			HackLogger.Info(
				nameof( ThemeService ),
				$"Reset {dropped} saved theme color(s) from the old Windows-style color list; the Theme Editor now edits Material colors." );
		}
	}

	private void EnsureOwnedBackground( FrameworkElement root )
	{
		switch( root )
		{
			case Panel { Background: null } p:
				p.Background = CreateOwnedBackground( root );
				break;
			case Control { Background: null } c:
				c.Background = CreateOwnedBackground( root );
				break;
			case Border { Background: null } b:
				b.Background = CreateOwnedBackground( root );
				break;
		}
	}

	private SolidColorBrush CreateOwnedBackground( FrameworkElement root )
	{
		SolidColorBrush owned = new();
		_ownedBackgrounds.AddOrUpdate( root, owned );
		return owned;
	}

	private IEnumerable<FrameworkElement> LiveRoots()
	{
		_roots.RemoveAll( static r => !r.TryGetTarget( out _ ) );
		for( int i = 0; i < _roots.Count; i++ )
		{
			if( _roots[ i ].TryGetTarget( out FrameworkElement? root ) )
				yield return root;
		}
	}

	private static T ReadSavedSection<T>( Func<AppUiConfig, T?> selector, string label ) where T : new()
	{
		try
		{
			AppUiConfig config = UIStorage.IsLoaded ? UIStorage.GlobalData : AppSettingsStore.LoadUiConfig();
			return selector( config ) ?? new T();
		}
		catch( Exception ex )
		{
			HackLogger.Warn( nameof( ThemeService ), $"Could not read {label}: {ex.Message}", ex );
			return new T();
		}
	}

	private static IEnumerable<ResourceDictionary> EnumerateDictionaries( ResourceDictionary root )
	{
		yield return root;
		foreach( ResourceDictionary merged in root.MergedDictionaries )
		{
			foreach( ResourceDictionary nested in EnumerateDictionaries( merged ) )
				yield return nested;
		}
	}

	private static ResourceDictionary? FindCompactDictionary( ResourceDictionary resources )
		=> resources.MergedDictionaries.FirstOrDefault(
			static d => d.Source?.OriginalString.EndsWith( "Compact.xaml", StringComparison.OrdinalIgnoreCase ) == true );

	private static ResourceDictionary? TryGetThemeDict( ResourceDictionary dict, string themeKey )
		=> dict.ThemeDictionaries.TryGetValue( themeKey, out object? obj ) ? obj as ResourceDictionary : null;

	private static void RecolorIn( ResourceDictionary dict, string key, uint argb )
	{
		if( dict.TryGetValue( key, out object? val ) && val is SolidColorBrush brush )
			SetBrushColor( brush, argb );
	}

	private static void SetBrushColor( SolidColorBrush brush, uint argb )
	{
		Color next = UiColors.ToUiColor( argb );
		if( brush.Color != next )
			brush.Color = next;
	}

	private static void SetColorIfChanged( ResourceDictionary dict, string key, uint argb )
	{
		Color next = UiColors.ToUiColor( argb );
		if( !dict.TryGetValue( key, out object? cur ) || cur is not Color c || c != next )
			ThemeResources.Set( dict, key, next );
	}
}
