using System.ComponentModel;

using HackPDM.Automation;
using HackPDM.Controls;
using HackPDM.Dialogs;
using HackPDM.Graph;
using HackPDM.Settings;
using HackPDM.Themes;
using HackPDM.Windowing;

namespace HackPDM.Tests.Core;

public sealed class UiPureRulesTests
{
	private class FakeControlBase
	{
	}

	private sealed class FakeButtonBase : FakeControlBase
	{
	}

	private class ButtonBase
	{
	}

	private sealed class DerivedButton : ButtonBase
	{
	}

	private sealed class FakeViewModel : INotifyPropertyChanged
	{
		public event PropertyChangedEventHandler? PropertyChanged { add { } remove { } }
	}

	private sealed class ViewWithViewModel
	{
		public FakeViewModel ViewModel { get; } = new();
	}

	private sealed class ViewWithoutNotifyPropertyChanged
	{
		public string ViewModel => "not-a-vm";
	}

	[Fact]
	public void GraphViewRules_EvaluatesTransitionsFocusFormattingAndIndexing()
	{
		GraphTheme t1 = GraphTheme.Default;
		GraphTheme t2 = t1 with { Form = t1.Form with { Header = HeaderStyle.Strip } };
		GraphTheme t3 = t1 with { Form = t1.Form with { Layout = new LayoutOptions { ColumnGap = 200 } } };

		Assert.Equal( GraphThemeTransitionKind.CancelPendingOnly, GraphViewRules.EvaluateThemeTransition( t1, t1, 3, 3 ).Kind );
		Assert.Equal( GraphThemeTransitionKind.ApplyThemeOnly, GraphViewRules.EvaluateThemeTransition( t1, t2, 0, 3 ).Kind );
		Assert.Equal( GraphThemeTransitionKind.RecolorSync, GraphViewRules.EvaluateThemeTransition( t1, t2, 3, 3 ).Kind );
		Assert.Equal( GraphThemeTransitionKind.ArrangeAsync, GraphViewRules.EvaluateThemeTransition( t1, t3, 3, 3 ).Kind );

		Assert.True( GraphViewRules.CanCommitThemeArrangement( false, false, GraphLayoutResult.Empty, t2, t2, 5, 5 ) );
		Assert.False( GraphViewRules.CanCommitThemeArrangement( true, false, GraphLayoutResult.Empty, t2, t2, 5, 5 ) );
		Assert.Same( t2, GraphViewRules.ResolveFinalRenderTheme( t1, t2 ) );
		Assert.Same( t1, GraphViewRules.ResolveFinalRenderTheme( t1, t3 ) );

		FocusNodePlan plan = GraphViewRules.ComputeFocusPlan( [ 10, 20, 30 ], [ 10 ], 20 );
		Assert.Equal( 1, plan.SelectEntryIndex );
		Assert.False( plan.ClearListSelection );
		Assert.True( plan.ShouldReloadRoots );

		Assert.Equal( 0, GraphViewRules.ToLimit( double.NaN ) );
		Assert.Equal( 7, GraphViewRules.ToLimit( 6.6 ) );
		Assert.Equal( "depth 3 · branches 2", GraphViewRules.FormatLimitsSummary( new GraphLimits { MaxDepth = 3, MaxBranchDepth = 2 } ) );

		GraphNode n1 = new( 1, "asm.sldasm", "sldasm", 2048, "CAD", 1, false, false, @"root\asm.sldasm" );
		GraphNode n2 = new( 2, "part.sldprt", "sldprt", 1024, "CAD", 2, false, false, @"root\part.sldprt" );
		DependencyGraph graph = new( [ 1 ], [ n1, n2 ], [ new GraphEdge( 1, 2 ) ], Truncated: true );

		string status = GraphViewRules.FormatStatusText( graph, GraphDirection.Children, hiddenNodes: 1, selectedNode: n1 );
		Assert.Contains( "1 selected", status );
		Assert.Contains( "1 file used", status );
		Assert.Contains( "1 hidden", status );
		Assert.Contains( "stopped early", status );
		Assert.Contains( @"root\asm.sldasm", status );

		(Dictionary<int, GraphNode> byId, Dictionary<int, List<int>> children, Dictionary<int, List<int>> parents) =
			GraphViewRules.IndexGraph( graph );
		Assert.Equal( 2, byId.Count );
		Assert.Equal( [ 2 ], children[ 1 ] );
		Assert.Equal( [ 1 ], parents[ 2 ] );
	}

	[Fact]
	public void ThemeRules_AppliesValidOverridesPrunesUnknownsAndDetectsRestart()
	{
		AppPalette light = ThemePresets.Palette( PaletteName.Light );
		IReadOnlyDictionary<string, uint> scheme = ThemeRules.EffectiveScheme(
			light,
			new Dictionary<string, string>
			{
				[ MaterialRoles.Primary ] = "#FF112233",
				[ "UnknownRole" ] = "#FFFFFFFF",
				[ MaterialRoles.Secondary ] = "not-a-color",
			} );
		Assert.Equal( 0xFF112233u, scheme[ MaterialRoles.Primary ] );
		Assert.False( scheme.ContainsKey( "UnknownRole" ) );

		ThemeSettings settings = new()
		{
			Mode = AppThemeMode.Dark,
			Palette = PaletteName.Dark,
			Form = FormName.Modern,
			ShowTreeBranchLines = true,
			Light = new() { [ "BadKey" ] = "#000000", [ MaterialRoles.Primary ] = "#FF010203" },
			Dark = new() { [ "AlsoBad" ] = "#111111" },
		};
		ThemeSettings clone = ThemeRules.CloneSettings( settings );
		Assert.True( ThemeRules.SettingsEqual( settings, clone ) );

		int dropped = ThemeRules.DropUnknownOverrides( clone );
		Assert.Equal( 2, dropped );
		Assert.False( ThemeRules.SettingsEqual( settings, clone ) );

		Assert.True( ThemeRules.ResolveStartupDark( PaletteName.Dark ) );
		Assert.True( ThemeRules.NeedsRestart( PaletteName.Light, startupDark: true ) );
		Assert.False( ThemeRules.PresetApplies( PaletteName.Light, startupDark: true ) );
		Assert.True( ThemeRules.StyleNeedsRestart( FormName.Compact, FormName.Modern ) );
	}

	[Fact]
	public void WindowPresetRules_ResolvesScalesClampsAndCapturesBounds()
	{
		(int minW, int minH) = WindowPresetRules.MinimumDimensionsFor( WindowPresetKeys.StatusDialogViewMinimal, supportsUnconstrainedPopups: true );
		Assert.Equal( (560, 140), (minW, minH) );

		WindowConfigData saved = new()
		{
			Title = "Saved",
			PositionAndSize = ( 50, 60, 800, 560 ),
			HasSavedPosition = true,
			HasSavedSize = true,
			IsMaximized = false,
		};
		ResolvedPresetSpec spec = WindowPresetRules.BuildPreset( WindowPresetKeys.HackFileManager, saved, fallback: null, supportsUnconstrainedPopups: false );
		Assert.Equal( 800, spec.Width );
		Assert.Equal( 560, spec.Height );
		Assert.Equal( 760, spec.MinWidth );

		WindowConfigData undersized = new() { PositionAndSize = ( 0, 0, 800, 500 ), HasSavedSize = true };
		ResolvedPresetSpec fallbackSpec = WindowPresetRules.BuildPreset( WindowPresetKeys.HackFileManager, undersized, fallback: null, supportsUnconstrainedPopups: false );
		Assert.False( fallbackSpec.HasSavedSize );
		Assert.Equal( 900, fallbackSpec.Width );

		Assert.Equal( 150, WindowPresetRules.DipToPhysical( 100, 1.5 ) );
		Assert.Equal( 100, WindowPresetRules.PhysicalToDip( 150, 1.5 ) );

		ResolvedWindowBounds clamped = WindowPresetRules.ClampToWorkArea(
			0, 0, desiredX: 2500, desiredY: 2000, hasSavedPosition: true,
			physicalWidth: 800, physicalHeight: 600,
			workX: 0, workY: 0, workWidth: 1920, workHeight: 1080 );
		Assert.Equal( 1120, clamped.X );
		Assert.Equal( 480, clamped.Y );

		WindowConfigData captureTarget = new();
		WindowPresetRules.ApplyCapturedBounds( captureTarget, WindowPresetKeys.AppSettings, 10, 20, 700, 500, 640, 440, isProgrammaticSize: false, out bool updated );
		Assert.True( updated );
		Assert.True( captureTarget.HasSavedPosition );
		Assert.True( captureTarget.HasSavedSize );
		Assert.Equal( (10, 20, 700, 500), captureTarget.PositionAndSize );
	}

	[Fact]
	public void DialogRules_ComputesBoundsAndToggleActions()
	{
		Assert.Equal( DialogResult.Cancel, DialogRules.FailClosedNativeResult() );
		Assert.True( DialogRules.IsConfirmResultApproved( DialogResult.Yes ) );
		Assert.True( DialogRules.IsConfirmResultApproved( DialogResult.OK ) );
		Assert.False( DialogRules.IsConfirmResultApproved( DialogResult.No ) );
		Assert.Equal( PanelToggleAction.Close, DialogRules.ResolveToggleAction( isDetachedOpen: true, isDockedOpen: false ) );
		Assert.Equal( PanelToggleAction.Show, DialogRules.ResolveToggleAction( isDetachedOpen: false, isDockedOpen: false ) );

		(int smallW, int smallH) = DialogRules.ComputeDialogSize( "Hello", hasIcon: false );
		(int largeW, int largeH) = DialogRules.ComputeDialogSize( new string( 'x', 300 ) + "\n\n\n\n\n\n\n\n\n\n", hasIcon: true );
		Assert.Equal( 520, smallW );
		Assert.InRange( smallH, 260, 480 );
		Assert.Equal( 616, largeW );
		Assert.Equal( 480, largeH );
	}

	[Fact]
	public void EntrySelectionRules_HandlesShiftCtrlToggleAndMultisetEquality()
	{
		object[] items = [ "a", "b", "c", "d" ];
		(List<object> shiftTarget, int nextAnchor) = EntrySelectionRules.ComputeExtendedSelection(
			items, [ "a" ], anchorIndex: 1, clickedIndex: 3, clickedItem: "d", ctrl: false, shift: true );
		Assert.Equal( [ "b", "c", "d" ], shiftTarget );
		Assert.Equal( 1, nextAnchor );

		(List<object> toggled, bool changed, bool wasSelected) = EntrySelectionRules.ComputeToggleSelection(
			[ "a", "b" ], "b", wasJustAddedByControl: false );
		Assert.True( changed );
		Assert.True( wasSelected );
		Assert.Equal( [ "a" ], toggled );

		Assert.True( EntrySelectionRules.SelectionMatches( [ "a", "b", "a" ], [ "b", "a", "a" ] ) );
		Assert.False( EntrySelectionRules.SelectionMatches( [ "a", "b", "a" ], [ "a", "b", "b" ] ) );
	}

	[Fact]
	public void OdooFileTypeRules_ValidatesSessionEpochBuildsAndFiltersRows()
	{
		OdooDefaults defaults = new() { OdooId = 7, OdooUrl = "https://odoo.local", OdooDb = "pdm", OdooUser = "alice" };
		LoginSession session = new();
		session.LoggedInAs( "alice" );
		OdooSessionEpoch epoch = OdooFileTypeRules.CaptureEpoch( defaults, session );
		Assert.True( OdooFileTypeRules.IsStillValid( epoch, defaults, session ) );

		defaults.OdooId = 8;
		Assert.False( OdooFileTypeRules.IsStillValid( epoch, defaults, session ) );

		OdooLookupCache cache = new()
		{
			HpSettings = [],
			HpCategories = [ new HpCategory { id = 1, name = "CAD" } ],
			HpTypes = [ new HpType { file_ext = ".SLDPRT", cat_id = new Many2One { id = 1, name = "CAD" }, description = "Part" } ],
			HpEntryNameFilters = [ new HpEntryNameFilter { id = 5, name_proto = "~$*", name_regex = @"^~\$", description = "Lock" } ],
			RestrictTypes = true,
			RestrictProperties = false,
		};
		Assert.True( OdooFileTypeRules.IsCompleteLookupCache( cache ) );

		(List<FileTypeRow> types, List<FileTypeEntryFilterRow> filters, string summary) = OdooFileTypeRules.BuildRows( cache );
		Assert.Single( types );
		Assert.Equal( ".sldprt", types[ 0 ].Extension );
		Assert.Contains( "Restricted to registered types", summary );
		Assert.Contains( "Unrestricted", summary );

		(List<FileTypeRow> filteredTypes, List<FileTypeEntryFilterRow> filteredFilters) =
			OdooFileTypeRules.FilterRows( types, filters, "sldprt" );
		Assert.Single( filteredTypes );
		Assert.Empty( filteredFilters );
	}

	[Fact]
	public void ViewModelRules_CachesViewModelPropertyAndPrunesControlSubtrees()
	{
		Assert.NotNull( ViewModelRules.GetViewModelProperty( typeof( ViewWithViewModel ) ) );
		Assert.Null( ViewModelRules.GetViewModelProperty( typeof( ViewWithoutNotifyPropertyChanged ) ) );

		Assert.True( ViewModelRules.ShouldSkipSubtreeByTypeHierarchy( typeof( DerivedButton ) ) );
		Assert.False( ViewModelRules.ShouldSkipSubtreeByTypeHierarchy( typeof( FakeButtonBase ) ) );
	}
}