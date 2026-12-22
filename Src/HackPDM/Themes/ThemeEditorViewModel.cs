using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.Core.Theming;

using Microsoft.UI.Xaml.Data;

namespace HackPDM.Themes;

/// <summary>One editable theme color in the editor list.</summary>
[Bindable]
public sealed partial class ThemeColorItem( ThemeColorKey key, bool isGroupStart ) : ObservableObject
{
	public ThemeColorKey Definition { get; } = key;
	public string Key => Definition.Key;
	public string Label => Definition.Label;
	public string Group => Definition.Group;
	public string Description => Definition.Description;
	public bool IsGroupStart { get; } = isGroupStart;

	[ObservableProperty] public partial string Hex { get; set; } = "";
	[ObservableProperty] public partial bool IsOverridden { get; set; }
}

/// <summary>Theme editor: pick light/dark/system, change shared theme colors live, and save them to AppConfig.json.</summary>
[Bindable]
public sealed partial class ThemeEditorViewModel : ObservableObject
{
	private const string SystemPaletteTitle = "System (light or dark)";
	private static readonly string[] SharedPaletteTitles = [ SystemPaletteTitle, .. ThemePresets.Palettes.Select( static p => p.Title ) ];
	private static readonly string[] SharedFormTitles = [ .. ThemePresets.Forms.Select( static f => f.Title ) ];

	private readonly ThemeService _theme;
	private readonly LoginSession? _session;

	public ThemeEditorViewModel( ThemeService theme, LoginSession? session = null )
	{
		_theme = theme;
		_session = session;
		string? previousGroup = null;
		foreach( ThemeColorKey key in ThemeColorCatalog.All )
		{
			Colors.Add( new( key, key.Group != previousGroup ) );
			previousGroup = key.Group;
		}
		SelectedPaletteIndex = PaletteIndex();
		SelectedFormIndex = FormIndex( _theme.Form );
		ShowTreeBranchLines = _theme.ShowTreeBranchLines;
		Refresh();
		HasUnsavedChanges = _theme.HasUnsavedChanges;
		SelectedColor = Colors.Count > 0 ? Colors[ 0 ] : null;
	}

	public string[] PaletteTitles => SharedPaletteTitles;
	public string[] FormTitles => SharedFormTitles;
	public ObservableCollection<ThemeColorItem> Colors { get; } = [];
	public ObservableCollection<ThemeColorItem> DisplayedColors { get; } = [];
	public string SavePath => _theme.SavePath;

	public event Action<ArgbColor?>? SelectedColorValueChanged;

	[ObservableProperty] public partial int SelectedPaletteIndex { get; set; } = -1;
	[ObservableProperty] public partial int SelectedFormIndex { get; set; } = -1;
	[ObservableProperty] public partial bool ShowTreeBranchLines { get; set; } = true;
	[ObservableProperty] public partial string FormDescription { get; set; } = "";
	[ObservableProperty] public partial bool ShowRestartNotice { get; set; }
	[ObservableProperty] public partial string HexInput { get; set; } = "";
	[ObservableProperty] public partial string EditingThemeText { get; set; } = "";
	[ObservableProperty] public partial string RestartNotice { get; set; } = "";
	[ObservableProperty] public partial string StatusText { get; set; } = "";

	[ObservableProperty]
	[NotifyCanExecuteChangedFor( nameof( ResetSelectedCommand ) )]
	public partial ThemeColorItem? SelectedColor { get; set; }

	[ObservableProperty]
	[NotifyCanExecuteChangedFor( nameof( ResetSelectedCommand ), nameof( ResetAllCommand ) )]
	public partial bool IsEditable { get; set; } = true;

	[ObservableProperty]
	[NotifyCanExecuteChangedFor( nameof( SaveCommand ), nameof( RevertCommand ) )]
	public partial bool HasUnsavedChanges { get; set; }

	[ObservableProperty]
	[NotifyCanExecuteChangedFor( nameof( SaveCommand ), nameof( RevertCommand ) )]
	public partial bool IsSaving { get; set; }

	[ObservableProperty] public partial bool IsColorListLoaded { get; set; }
	[ObservableProperty] public partial bool IsPickerLoaded { get; set; }
	[ObservableProperty] public partial bool IsPreviewTopLoaded { get; set; }
	[ObservableProperty] public partial bool IsPreviewButtonsLoaded { get; set; }
	[ObservableProperty] public partial bool IsPreviewMiddleLoaded { get; set; }
	[ObservableProperty] public partial bool IsPreviewInputs2Loaded { get; set; }
	[ObservableProperty] public partial bool IsPreviewNavLoaded { get; set; }
	[ObservableProperty] public partial bool IsPreviewListsLoaded { get; set; }
	[ObservableProperty] public partial bool IsPreviewTreeLoaded { get; set; }
	[ObservableProperty] public partial bool IsPreviewTableLoaded { get; set; }
	[ObservableProperty] public partial bool IsPreviewStatusLoaded { get; set; }

	partial void OnSelectedPaletteIndexChanged( int value )
	{
		if( value < 0 || value > ThemePresets.Palettes.Count || value == PaletteIndex() )
			return;
		_theme.SetPalette( value == 0 ? null : ThemePresets.Palettes[ value - 1 ].Name );
		SyncAfterEdit();
	}

	partial void OnSelectedFormIndexChanged( int value )
	{
		if( value < 0 || value >= ThemePresets.Forms.Count )
			return;
		FormDescription = ThemePresets.Forms[ value ].Description;
		if( ThemePresets.Forms[ value ].Name == _theme.Form )
			return;
		_theme.SetForm( ThemePresets.Forms[ value ].Name );
		SyncAfterEdit( publishSelected: false );
	}

	partial void OnShowTreeBranchLinesChanged( bool value )
	{
		if( value == _theme.ShowTreeBranchLines )
			return;
		_theme.SetShowTreeBranchLines( value, persistImmediately: false );
		HasUnsavedChanges = _theme.HasUnsavedChanges;
	}

	partial void OnSelectedColorChanged( ThemeColorItem? value ) => PublishSelected();

	public void SetSelectedColor( ArgbColor color )
	{
		string hex = color.ToString();
		if( !IsEditable || SelectedColor is not { } item || item.Hex == hex )
			return;
		_theme.SetColor( item.Key, color );
		item.Hex = hex;
		item.IsOverridden = true;
		HasUnsavedChanges = _theme.HasUnsavedChanges;
		HexInput = hex;
	}

	partial void OnHexInputChanged( string value )
	{
		if( !IsEditable || SelectedColor is not { } item || !ArgbColor.TryParse( value, out ArgbColor color ) || color.ToString() == item.Hex )
			return;
		SetSelectedColor( color );
		SelectedColorValueChanged?.Invoke( color );
	}

	private bool CanResetSelected() => IsEditable && SelectedColor is not null;
	private bool CanSaveOrRevert() => HasUnsavedChanges && !IsSaving;

	[RelayCommand( CanExecute = nameof( CanResetSelected ) )]
	private void ResetSelected()
	{
		if( SelectedColor is not { } item )
			return;
		_theme.ResetColor( item.Key );
		SyncAfterEdit( only: item );
	}

	[RelayCommand( CanExecute = nameof( IsEditable ) )]
	private void ResetAll()
	{
		_theme.ResetAll();
		SyncAfterEdit();
		StatusText = $"All {EditingThemeText.ToLowerInvariant()} colors restored to the defaults (not saved yet).";
	}

	[RelayCommand( CanExecute = nameof( CanSaveOrRevert ) )]
	private async Task SaveAsync()
	{
		IsSaving = true;
		try
		{
			await _theme.SaveAsync();
			HasUnsavedChanges = _theme.HasUnsavedChanges;
			string paletteTitle = ThemePresets.Palette( _theme.Palette ).Title;
			string formTitle = ThemePresets.Form( _theme.Form ).Title;
			bool needsRestart = _theme.NeedsRestart || _theme.StyleNeedsRestart;
			StatusText = needsRestart
				? $"Saved {DateTime.Now:t}. Restart HackPDM to finish switching to {paletteTitle} / {formTitle}."
				: $"Saved {DateTime.Now:t}. Loaded automatically at startup.";
			_session?.LogInfo(
				ProfileStatusCategory.Settings,
				$"Saved theme settings ({paletteTitle} / {formTitle}, branch lines: {( ShowTreeBranchLines ? "shown" : "hidden" )})." );
			if( needsRestart )
				_session?.LogWarning( ProfileStatusCategory.Settings, $"Restart HackPDM to finish applying {paletteTitle} / {formTitle} theme changes." );
		}
		catch( Exception ex )
		{
			StatusText = $"Save failed: {ex.Message}";
			_session?.LogError( ProfileStatusCategory.Settings, $"Failed to save theme settings to '{SavePath}': {ex.Message}" );
		}
		finally
		{
			IsSaving = false;
		}
	}

	[RelayCommand( CanExecute = nameof( CanSaveOrRevert ) )]
	private void Revert()
	{
		_theme.Revert();
		SelectedPaletteIndex = PaletteIndex();
		SelectedFormIndex = FormIndex( _theme.Form );
		ShowTreeBranchLines = _theme.ShowTreeBranchLines;
		SyncAfterEdit();
		StatusText = "Unsaved changes discarded.";
		_session?.LogInfo( ProfileStatusCategory.Settings, "Reverted unsaved theme settings changes." );
	}

	private void SyncAfterEdit( ThemeColorItem? only = null, bool publishSelected = true )
	{
		HasUnsavedChanges = _theme.HasUnsavedChanges;
		Refresh( only );
		if( publishSelected )
			PublishSelected();
	}

	private void Refresh( ThemeColorItem? only = null )
	{
		IReadOnlyDictionary<string, uint> scheme = _theme.GetEffectiveScheme();
		IList<ThemeColorItem> items = only is not null ? [ only ] : Colors;
		foreach( ThemeColorItem item in items )
		{
			item.Hex = scheme.TryGetValue( item.Key, out uint argb ) ? ArgbColor.FromPacked( argb ).ToString() : "";
			item.IsOverridden = _theme.IsOverridden( item.Key );
		}
		EditingThemeText = ThemePresets.Palette( _theme.Palette ).Title;
		IsEditable = !_theme.NeedsRestart;
		string? modeNotice = _theme.NeedsRestart
			? $"Previewing {EditingThemeText}. Restart HackPDM to finish the switch and edit its colors (menus and dialogs also follow it after the restart)."
			: null;
		string? styleNotice = _theme.StyleNeedsRestart
			? $"Panels and the dependency graph already show the {ThemePresets.Form( _theme.Form ).Title} style; restart HackPDM for buttons, lists and other controls to take its corners and spacing."
			: null;
		RestartNotice = string.Join( " ", new[] { modeNotice, styleNotice }.Where( static s => s is not null ) );
		ShowRestartNotice = _theme.NeedsRestart || _theme.StyleNeedsRestart;
	}

	private void PublishSelected()
	{
		ArgbColor? color = SelectedColor is { } item && ArgbColor.TryParse( item.Hex, out ArgbColor c ) ? c : null;
		HexInput = color?.ToString() ?? "";
		SelectedColorValueChanged?.Invoke( color );
	}

	private int PaletteIndex()
		=> _theme.FollowsSystem
			? 0
			: FindIndex( ThemePresets.Palettes, p => p.Name == _theme.Palette ) is int idx and >= 0 ? idx + 1 : -1;

	private static int FormIndex( FormName name ) => FindIndex( ThemePresets.Forms, f => f.Name == name );

	private static int FindIndex<T>( IReadOnlyList<T> items, Func<T, bool> predicate )
	{
		for( int i = 0; i < items.Count; i++ )
		{
			if( predicate( items[ i ] ) )
				return i;
		}
		return -1;
	}
}
