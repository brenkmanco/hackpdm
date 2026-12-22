using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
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
	private readonly Dictionary<string, SolidColorBrush> _activeRoleBrushes = new( StringComparer.Ordinal );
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
		this._settings = ThemeRules.CloneSettings( UIStorage.GlobalData.Theme );
		(PaletteName palette, FormName form) = StartupTheme( this._settings );
		if( !this._settings.FollowsSystem ) {
			this._settings.Palette = palette;
			this._settings.Mode = ThemePresets.Palette( palette ).IsDark ? AppThemeMode.Dark : AppThemeMode.Light;
		}
		this._settings.Form = form;
		this._savedSettings = ThemeRules.CloneSettings( this._settings );
		this._startupForm = form;
		this._applied = ThemePresets.Palette( palette ).Scheme;
		this.DropUnknownOverrides();
		this.ApplyScheme( skipThemeDictionaryWalk: this.MatchesStartupApplied( palette ) );
		this.UpdateDerivedBrushes( updatePanel: true );
	}

	public static bool SystemIsDark { get; set; }
	internal static bool? StartupIsDark { get; private set; }

	public PaletteName Palette => this._settings.ResolvePalette( SystemIsDark );
	public bool FollowsSystem => this._settings.FollowsSystem;
	public FormName Form => this._settings.Form;
	public bool StyleNeedsRestart => ThemeRules.StyleNeedsRestart( this._settings.Form, this._startupForm );
	public GraphTheme GraphTheme => GraphThemes.From( this.Palette, this.Form, this._applied );
	public bool ShowTreeBranchLines => this._settings.ShowTreeBranchLines;
	public bool HighContrastText => UIStorage.GlobalData.Accessibility.HighContrastText;
	public bool IsDarkActive => ThemePresets.Palette( this.Palette ).IsDark;
	public ArgbColor AlternateRowColor => ArgbColor.FromPacked( ThemePresets.AlternateRowTint( this._applied, this.IsDarkActive ) );
	public bool NeedsRestart => ThemeRules.NeedsRestart( this.Palette, this._startupDark );
	public bool HasUnsavedChanges => !ThemeRules.SettingsEqual( this._settings, this._savedSettings );
	public string SavePath => AppSettingsStore.FilePath;
	private bool PresetApplies => ThemeRules.PresetApplies( this.Palette, this._startupDark );
	private ElementTheme TargetThemeMode => this.IsDarkActive ? ElementTheme.Dark : ElementTheme.Light;

	public event Action? ThemeChanged;
	public event Action? BranchLinesChanged;

	public static ThemeSettings ReadSavedSettings()
		=> ReadSavedSection( static cfg => cfg.Theme, "saved theme; falling back to defaults" );

	public static (PaletteName Palette, FormName Form) StartupTheme( ThemeSettings saved )
	{
		return ( saved.ResolvePalette( SystemIsDark ), saved.Form );
	}

	public static IReadOnlyDictionary<string, uint> EffectiveScheme( AppPalette palette, IReadOnlyDictionary<string, string>? overrides )
		=> ThemeRules.EffectiveScheme( palette, overrides );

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
		if( window.Content is not FrameworkElement root ) {
			return;
		}
		this._roots.RemoveAll( r => !r.TryGetTarget( out FrameworkElement? existing ) || ReferenceEquals( existing, root ) );
		this._roots.Add( new( root ) );
		this.EnsureOwnedBackground( root );
		this.ApplyRootMode( root, this.TargetThemeMode, applyMode: true );
		AccessibilityService.Attach( window );
		if( !this._bindingsPrewarmed && window.DispatcherQueue is { } dq ) {
			this._bindingsPrewarmed = true;
			dq.TryEnqueue( DispatcherQueuePriority.Low, this.PrewarmThemeBindings );
		}
	}

	public void SetPalette( PaletteName? palette )
	{
		if( palette is null ? this._settings.FollowsSystem : this._settings.Palette == palette ) {
			return;
		}
		this._settings.Palette = palette;
		this._settings.Mode = palette is { } p
			? ( ThemePresets.Palette( p ).IsDark ? AppThemeMode.Dark : AppThemeMode.Light )
			: AppThemeMode.System;
		this.PersistPresetChoice();
		this.ApplyUpdate( recolorScheme: true, updatePanel: true, applyMode: true, deferNotify: true );
	}

	public void SetForm( FormName form )
	{
		if( this._settings.Form == form ) {
			return;
		}
		this._settings.Form = form;
		this.PersistPresetChoice();
		this.ApplyUpdate( recolorScheme: false, updatePanel: true, applyMode: false, deferNotify: true );
	}

	public void SetHighContrastText( bool on )
	{
		AccessibilitySettings accessibility = UIStorage.GlobalData.Accessibility;
		if( accessibility.HighContrastText == on ) {
			return;
		}
		accessibility.HighContrastText = on;
		UIStorage.SaveSafe();
		this.ApplyUpdate( recolorScheme: true, updatePanel: false, applyMode: false, deferNotify: false );
	}

	public void SetShowTreeBranchLines( bool show, bool persistImmediately = true )
	{
		bool changed = this._settings.ShowTreeBranchLines != show;
		if( changed ) {
			this._settings.ShowTreeBranchLines = show;
		}
		if( persistImmediately ) {
			this._savedSettings.ShowTreeBranchLines = show;
			UIStorage.GlobalData.Theme.ShowTreeBranchLines = show;
		}
		if( changed ) {
			this.BranchLinesChanged?.Invoke();
		}
	}

	public IReadOnlyDictionary<string, uint> GetEffectiveScheme()
		=> ThemeRules.EffectiveScheme( ThemePresets.Palette( this.Palette ), this._settings.OverridesFor( this.IsDarkActive ) );

	public IReadOnlyDictionary<string, uint> GetDisplayScheme()
		=> ThemeRules.DisplayScheme( ThemePresets.Palette( this.Palette ), this._settings.OverridesFor( this.IsDarkActive ), this.HighContrastText );

	public Brush? TryGetActiveBrush( string key )
	{
		if( string.IsNullOrEmpty( key ) ) {
			return null;
		}
		if( MaterialRoles.TryGetRoleFromBrushKey( key, out string role )
			&& this.GetDisplayScheme().TryGetValue( role, out uint argb ) ) {
			if( this._activeRoleBrushes.TryGetValue( role, out SolidColorBrush? cached ) ) {
				SetBrushColor( cached, argb );
				return cached;
			}
			SolidColorBrush brush = new( UiColors.ToUiColor( argb ) );
			this._activeRoleBrushes[ role ] = brush;
			return brush;
		}
		ResourceDictionary resources = Application.Current.Resources;
		string targetDictKey = ThemeRules.ResolveActiveThemeDictionaryKey( this.IsDarkActive );
		if( TryGetThemeDict( resources, targetDictKey ) is { } td
			&& td.TryGetValue( key, out object? themed )
			&& themed is Brush themedBrush ) {
			return themedBrush;
		}
		return ThemeResources.TryGetBrush<Brush>( key );
	}

	public bool IsOverridden( string key ) => this._settings.OverridesFor( this.IsDarkActive ).ContainsKey( key );

	public void SetColor( string key, ArgbColor color )
	{
		if( !MaterialRoles.IsRole( key ) ) {
			return;
		}
		this._settings.OverridesFor( this.IsDarkActive )[ key ] = color.ToString();
		this.ScheduleCoalescedThemeChanged();
	}

	public void ResetColor( string key )
	{
		if( this._settings.OverridesFor( this.IsDarkActive ).Remove( key ) ) {
			this.ApplyUpdate( recolorScheme: true, updatePanel: false, applyMode: false, deferNotify: false );
		}
	}

	public void ResetAll()
	{
		this._settings.OverridesFor( this.IsDarkActive ).Clear();
		this.ApplyUpdate( recolorScheme: true, updatePanel: false, applyMode: false, deferNotify: false );
	}

	public void Revert()
	{
		this._settings = ThemeRules.CloneSettings( this._savedSettings );
		this.ApplyUpdate( recolorScheme: true, updatePanel: true, applyMode: true, deferNotify: false );
	}

	public async Task SaveAsync( CancellationToken ct = default )
	{
		ThemeSettings previousGlobal = UIStorage.GlobalData.Theme;
		ThemeSettings snapshot = this.PrepareSaveSnapshot();
		try {
			await UIStorage.SaveAsync( ct );
			this._savedSettings = snapshot;
		} catch {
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
		foreach( BaseTheme theme in EnumerateDictionaries( resources ).OfType<BaseTheme>() ) {
			theme.ColorOverrideDictionary = colorOverride;
			themes++;
		}
#pragma warning restore CS0618
		if( themes == 0 )
			HackLogger.Warn( nameof( ThemeService ), "No Material theme found in the app resources; the color preset only recolors brushes." );

		foreach( (string key, IReadOnlyDictionary<string, uint> scheme, bool isDark) in new (string Key, IReadOnlyDictionary<string, uint> Scheme, bool IsDark)[] { ( "Default", activeScheme, activeIsDark ), ( "Light", lightScheme, false ), ( "Dark", darkScheme, true ) } ) {
			if( TryGetThemeDict( resources, key ) is not { } td ) {
				continue;
			}
			foreach( string role in MaterialRoles.Names.Where( MaterialRoles.IsAppRole ) ) {
				ThemeResources.Set( td, MaterialRoles.ColorKey( role ), UiColors.ToUiColor( scheme[ role ] ) );
				RecolorIn( td, MaterialRoles.BrushKey( role ), scheme[ role ] );
			}
			RecolorIn( td, TableViewRowAlternateKey, ThemePresets.AlternateRowTint( scheme, isDark ) );
		}

		static ResourceDictionary BuildThemeColors( IReadOnlyDictionary<string, uint> scheme )
		{
			ResourceDictionary colors = new();
			foreach( (string role, string colorKey) in NonAppMaterialColorKeys ) {
				colors[ colorKey ] = UiColors.ToUiColor( scheme[ role ] );
			}
			return colors;
		}
	}

	private void ApplyScheme( bool skipThemeDictionaryWalk = false )
	{
		AppPalette targetPalette = ThemePresets.Palette( this.Palette );
		IReadOnlyDictionary<string, uint> scheme = ThemeRules.DisplayScheme(
			targetPalette, this._settings.OverridesFor( targetPalette.IsDark ), this.HighContrastText );
		IReadOnlyDictionary<string, uint> fluentBrushes = MaterialRoles.FluentBrushes( scheme );
		ResourceDictionary resources = Application.Current.Resources;

		foreach( (string key, string role) in MaterialRoles.AppBrushes ) {
			RecolorIn( resources, key, scheme[ role ] );
		}
		if( ThemeResources.TryGetBrush<LinearGradientBrush>( MaterialRoles.TabUnderlineBrushKey ) is { GradientStops.Count: >= 4 } underline ) {
			Color primary = UiColors.ToUiColor( scheme[ MaterialRoles.Primary ] );
			underline.GradientStops[ ^2 ].Color = primary;
			underline.GradientStops[ ^1 ].Color = primary;
		}

		string targetDictKey = ThemeRules.ResolveActiveThemeDictionaryKey( targetPalette.IsDark );
		if( this.PresetApplies ) {
			foreach( string role in MaterialRoles.Names ) {
				RecolorIn( resources, MaterialRoles.BrushKey( role ), scheme[ role ] );
			}
			foreach( (string key, uint argb) in fluentBrushes ) {
				RecolorIn( resources, key, argb );
			}
		} else if( fluentBrushes.TryGetValue( "AccentFillColorDefaultBrush", out uint accentArgb ) ) {
			RecolorIn( resources, "AccentFillColorDefaultBrush", accentArgb );
		}

		if( !skipThemeDictionaryWalk ) {
			foreach( string dictKey in this.TargetDictKeys( targetDictKey ) ) {
				this.RecolorThemeDictionaries( resources, dictKey, scheme, fluentBrushes );
			}
		}
		this.SyncActiveRoleBrushes( scheme );
		this._applied = scheme;
	}

	private void SyncActiveRoleBrushes( IReadOnlyDictionary<string, uint> scheme )
	{
		foreach( (string role, SolidColorBrush brush) in this._activeRoleBrushes ) {
			if( scheme.TryGetValue( role, out uint argb ) ) {
				SetBrushColor( brush, argb );
			}
		}
	}

	private void RecolorThemeDictionaries(
		ResourceDictionary resources,
		string themeKey,
		IReadOnlyDictionary<string, uint> scheme,
		IReadOnlyDictionary<string, uint> fluentBrushes )
	{
		foreach( ThemeDictionaryBinding binding in this.GetThemeBindings( resources, themeKey, fluentBrushes ) ) {
			if( binding.ThemeDictionary is { } td ) {
				foreach( (string role, string colorKey) in binding.ColorEntries ) {
					SetColorIfChanged( td, colorKey, scheme[ role ] );
				}
				foreach( (string role, SolidColorBrush brush) in binding.RoleBrushes ) {
					SetBrushColor( brush, scheme[ role ] );
				}
				foreach( (string key, SolidColorBrush brush) in binding.FluentBrushes ) {
					if( fluentBrushes.TryGetValue( key, out uint argb ) ) {
						SetBrushColor( brush, argb );
					}
				}
			}
			if( binding.OverrideDictionary is { } od ) {
				foreach( (string role, string colorKey) in NonAppMaterialColorKeys ) {
					SetColorIfChanged( od, colorKey, scheme[ role ] );
				}
			}
		}
	}

	private ThemeDictionaryBinding[] GetThemeBindings(
		ResourceDictionary root,
		string themeKey,
		IReadOnlyDictionary<string, uint> fluentBrushes )
	{
		(ResourceDictionary Dict, BaseTheme? Base)[] dictionaries = this.GetThemeableDictionaries( root );
		if( this._themeBindingsByKey.TryGetValue( themeKey, out ThemeDictionaryBinding[]? cached ) ) {
			return cached;
		}

		List<ThemeDictionaryBinding> bindings = [];
		foreach( (ResourceDictionary dict, BaseTheme? baseTheme) in dictionaries ) {
			ResourceDictionary? td = TryGetThemeDict( dict, themeKey );
			List<(string Role, string ColorKey)> colorEntries = [];
			List<(string Role, SolidColorBrush Brush)> roleBrushes = [];
			List<(string Key, SolidColorBrush Brush)> fluentTargets = [];

			if( td is not null ) {
				foreach( string role in MaterialRoles.Names ) {
					string colorKey = MaterialRoles.ColorKey( role );
					if( td.ContainsKey( colorKey ) ) {
						colorEntries.Add( ( role, colorKey ) );
					}
					if( td.TryGetValue( MaterialRoles.BrushKey( role ), out object? b ) && b is SolidColorBrush sb ) {
						roleBrushes.Add( ( role, sb ) );
					}
				}
				foreach( string key in fluentBrushes.Keys ) {
					if( td.TryGetValue( key, out object? fb ) && fb is SolidColorBrush fsb ) {
						fluentTargets.Add( ( key, fsb ) );
					}
				}
			}

#pragma warning disable CS0618
			ResourceDictionary? od = baseTheme?.ColorOverrideDictionary is { } overrideDict
				? TryGetThemeDict( overrideDict, themeKey )
				: null;
#pragma warning restore CS0618
			if( colorEntries.Count > 0 || roleBrushes.Count > 0 || fluentTargets.Count > 0 || od is not null ) {
				bindings.Add( new ThemeDictionaryBinding( td, [ .. colorEntries ], [ .. roleBrushes ], [ .. fluentTargets ], od ) );
			}
		}
		return this._themeBindingsByKey[ themeKey ] = [ .. bindings ];
	}

	private (ResourceDictionary Dict, BaseTheme? Base)[] GetThemeableDictionaries( ResourceDictionary root )
	{
		if( ReferenceEquals( this._cachedResourcesRoot, root ) && this._themeableDictionaries is { } cached ) {
			return cached;
		}
		this._themeBindingsByKey.Clear();
		this._cachedResourcesRoot = root;
#pragma warning disable CS0618
		return this._themeableDictionaries =
		[
			.. EnumerateDictionaries( root )
				.Select( static d => ( Dict: d, Base: d as BaseTheme ) )
				.Where( static pair => pair.Dict.ThemeDictionaries.Count > 0 || pair.Base is not null )
		];
#pragma warning restore CS0618
	}

	// ------------------------------------------------------------------ refresh, coalescing & helpers

	private string[] TargetDictKeys( string targetDictKey )
		=> this.PresetApplies ? [ targetDictKey, "Default" ] : [ targetDictKey ];

	private void ApplyUpdate( bool recolorScheme, bool updatePanel, bool applyMode, bool deferNotify )
	{
		this.CancelDeferredThemeChanged();
		if( recolorScheme ) {
			this.ApplyScheme();
		}
		this.UpdateDerivedBrushes( updatePanel );
		if( deferNotify ) {
			if( !applyMode ) {
				this.ApplyToRoots( applyMode: false );
			}
			this.ScheduleModeAndThemeChanged( applyMode );
			return;
		}
		this.ApplyToRoots( applyMode );
		this.ThemeChanged?.Invoke();
	}

	private void ScheduleModeAndThemeChanged( bool applyMode )
	{
		this._pendingApplyMode |= applyMode;
		int version = ++this._themeUpdateVersion;
		if( DispatcherQueue.GetForCurrentThread() is not { } dq ) {
			this.FlushPendingMode();
			this.ThemeChanged?.Invoke();
			return;
		}
		dq.TryEnqueue( DispatcherQueuePriority.Low, () =>
		{
			if( version != this._themeUpdateVersion ) {
				return;
			}
			this.FlushPendingMode();
			dq.TryEnqueue( DispatcherQueuePriority.Low, () =>
			{
				if( version == this._themeUpdateVersion ) {
					this.ThemeChanged?.Invoke();
				}
			} );
		} );
	}

	private void FlushPendingMode()
	{
		if( !this._pendingApplyMode ) {
			return;
		}
		this._pendingApplyMode = false;
		this.ApplyToRoots( applyMode: true );
	}

	private void PrewarmThemeBindings()
	{
		if( Application.Current?.Resources is not { } resources ) {
			return;
		}
		IReadOnlyDictionary<string, uint> fluentBrushes = MaterialRoles.FluentBrushes( this._applied );
		foreach( string key in (string[])[ "Light", "Dark", "Default" ] ) {
			_ = this.GetThemeBindings( resources, key, fluentBrushes );
		}
	}

	private void PersistPresetChoice()
	{
		foreach( ThemeSettings target in (ThemeSettings[])[ this._savedSettings, UIStorage.GlobalData.Theme ] ) {
			target.Palette = this._settings.Palette;
			target.Mode = this._settings.Mode;
			target.Form = this._settings.Form;
		}
		UIStorage.SaveSafe();
	}

	private void UpdateDerivedBrushes( bool updatePanel )
	{
		ResourceDictionary resources = Application.Current.Resources;
		if( updatePanel ) {
			RecolorIn( resources, PanelStrokeKey, ThemePresets.PanelStroke( ThemePresets.Palette( this.Palette ), ThemePresets.Form( this.Form ) ) );
		}

		uint alternate = ThemePresets.AlternateRowTint( this._applied, this.IsDarkActive );
		uint selected = this._applied[ MaterialRoles.SecondaryContainer ];
		uint layer = this._applied[ MaterialRoles.OnSecondaryContainer ] & 0x00FFFFFF;
		uint selectedHover = ThemePresets.Blend( 0x14000000 | layer, selected );
		uint selectedPressed = ThemePresets.Blend( 0x1F000000 | layer, selected );
		string targetDictKey = this.IsDarkActive ? "Dark" : "Light";
		foreach( string dictKey in this.TargetDictKeys( targetDictKey ) ) {
			if( TryGetThemeDict( resources, dictKey ) is not { } td ) {
				continue;
			}
			RecolorIn( td, TableViewRowAlternateKey, alternate );
			RecolorIn( td, "TableViewRowBackgroundSelected", selected );
			RecolorIn( td, "TableViewRowBackgroundSelectedPointerOver", selectedHover );
			RecolorIn( td, "TableViewRowBackgroundSelectedPressed", selectedPressed );
		}
	}

	private void ApplyToRoots( bool applyMode )
	{
		ElementTheme targetMode = this.TargetThemeMode;
		foreach( FrameworkElement root in this.LiveRoots() ) {
			this.ApplyRootMode( root, targetMode, applyMode );
		}
	}

	private void ApplyRootMode( FrameworkElement root, ElementTheme targetMode, bool applyMode )
	{
		if( applyMode && root.RequestedTheme != targetMode ) {
			root.RequestedTheme = targetMode;
		}
		this.UpdateOwnedBackground( root, targetMode );
	}

	private void UpdateOwnedBackground( FrameworkElement root, ElementTheme targetMode )
	{
		if( !this._ownedBackgrounds.TryGetValue( root, out SolidColorBrush? owned ) ) {
			return;
		}
		bool themeIsDark = targetMode == ElementTheme.Dark;
		owned.Color = themeIsDark == this.IsDarkActive && this._applied.TryGetValue( MaterialRoles.Background, out uint bg )
			? UiColors.ToUiColor( bg )
			: themeIsDark == this._startupDark && ThemeResources.TryGetBrush<SolidColorBrush>( PageBackgroundKey ) is { } brush
				? brush.Color
				: themeIsDark ? Color.FromArgb( 0xFF, 0x20, 0x20, 0x20 ) : Color.FromArgb( 0xFF, 0xF3, 0xF3, 0xF3 );
	}

	private ThemeSettings PrepareSaveSnapshot()
	{
		this.FlushDeferredThemeChanged();
		ThemeSettings snapshot = ThemeRules.CloneSettings( this._settings );
		UIStorage.GlobalData.Theme = ThemeRules.CloneSettings( snapshot );
		return snapshot;
	}

	private void ScheduleCoalescedThemeChanged()
	{
		this._themeChangePending = true;
		if( this._coalesceTimer is null ) {
			if( DispatcherQueue.GetForCurrentThread() is not { } queue ) {
				this.FlushDeferredThemeChanged();
				return;
			}
			this._coalesceTimer = queue.CreateTimer();
			this._coalesceTimer.Interval = TimeSpan.FromMilliseconds( ColorDragCoalesceMs );
			this._coalesceTimer.IsRepeating = false;
			this._coalesceTimer.Tick += ( _, _ ) => this.FlushDeferredThemeChanged();
		}
		if( !this._coalesceTimer.IsRunning ) {
			this._coalesceTimer.Start();
		}
	}

	private void CancelDeferredThemeChanged()
	{
		this._coalesceTimer?.Stop();
		this._themeChangePending = false;
	}

	private void FlushDeferredThemeChanged()
	{
		this._coalesceTimer?.Stop();
		if( !this._themeChangePending ) {
			return;
		}
		this._themeChangePending = false;
		this.ApplyScheme();
		this.UpdateDerivedBrushes( updatePanel: false );
		this.ApplyToRoots( applyMode: false );
		this.ThemeChanged?.Invoke();
	}

	private bool MatchesStartupApplied( PaletteName palette )
	{
		if( _startupApplied is not (PaletteName appliedPalette, bool appliedHc, IReadOnlyDictionary<string, uint> appliedScheme)
			|| appliedPalette != palette
			|| appliedHc != this.HighContrastText ) {
			return false;
		}
		AppPalette target = ThemePresets.Palette( palette );
		IReadOnlyDictionary<string, uint> scheme = ThemeRules.DisplayScheme(
			target, this._settings.OverridesFor( target.IsDark ), this.HighContrastText );
		return scheme.Count == appliedScheme.Count && scheme.All( kv => appliedScheme.TryGetValue( kv.Key, out uint av ) && av == kv.Value );
	}

	private void DropUnknownOverrides()
	{
		int dropped = ThemeRules.DropUnknownOverrides( this._settings );
		_ = ThemeRules.DropUnknownOverrides( this._savedSettings );
		_ = ThemeRules.DropUnknownOverrides( UIStorage.GlobalData.Theme );
		if( dropped > 0 ) {
			HackLogger.Info(
				nameof( ThemeService ),
				$"Reset {dropped} saved theme color(s) from the old Windows-style color list; the Theme Editor now edits Material colors." );
		}
	}

	private void EnsureOwnedBackground( FrameworkElement root )
	{
		switch( root ) {
			case Panel { Background: null } p:
				p.Background = this.CreateOwnedBackground( root );
				break;
			case Control { Background: null } c:
				c.Background = this.CreateOwnedBackground( root );
				break;
			case Border { Background: null } b:
				b.Background = this.CreateOwnedBackground( root );
				break;
		}
	}

	private SolidColorBrush CreateOwnedBackground( FrameworkElement root )
	{
		SolidColorBrush owned = new();
		this._ownedBackgrounds.AddOrUpdate( root, owned );
		return owned;
	}

	private IEnumerable<FrameworkElement> LiveRoots()
	{
		this._roots.RemoveAll( static r => !r.TryGetTarget( out _ ) );
		for( int i = 0; i < this._roots.Count; i++ ) {
			if( this._roots[ i ].TryGetTarget( out FrameworkElement? root ) ) {
				yield return root;
			}
		}
	}

	private static T ReadSavedSection<T>( Func<AppUiConfig, T?> selector, string label ) where T : new()
	{
		try {
			AppUiConfig config = UIStorage.IsLoaded ? UIStorage.GlobalData : AppSettingsStore.LoadUiConfig();
			return selector( config ) ?? new T();
		} catch( Exception ex ) {
			HackLogger.Warn( nameof( ThemeService ), $"Could not read {label}: {ex.Message}", ex );
			return new T();
		}
	}

	private static IEnumerable<ResourceDictionary> EnumerateDictionaries( ResourceDictionary root )
	{
		yield return root;
		foreach( ResourceDictionary merged in root.MergedDictionaries ) {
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