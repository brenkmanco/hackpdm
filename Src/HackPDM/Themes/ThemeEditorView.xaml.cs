using System;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;
using HackPDM.Core.Theming;
using HackPDM.Infrastructure;

using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace HackPDM.Themes;

[Microsoft.UI.Xaml.Data.Bindable]
public sealed class SampleRow( string name, string status, string size, string modUser )
{
	public string Name { get; } = name;
	public string Status { get; } = status;
	public string Size { get; } = size;
	public string ModUser { get; } = modUser;
}

/// <summary>Theme editor plus a preview of every control type the app uses.</summary>
public sealed partial class ThemeEditorView : Page
{
	private const int PhaseDelayMs = 16;

	public ThemeEditorViewModel ViewModel { get; } = AppComposition.CreateThemeEditor();

	private bool _syncingPicker;
	private bool _dialogOpen;
	private bool _unloaded;
	private CancellationTokenSource? _loadCts;

	public ThemeEditorView()
	{
		InitializeComponent();
		Loaded += OnLoaded;
		Unloaded += OnUnloaded;
	}

	private async void OnLoaded( object sender, RoutedEventArgs e )
	{
		_unloaded = false;
		ViewModel.SelectedColorValueChanged -= ShowInPicker;
		ViewModel.SelectedColorValueChanged += ShowInPicker;

		CancellationToken token = CtsHelper.Replace( ref _loadCts ).Token;
		try
		{
			await UiDispatcher.YieldAsync( DispatcherQueuePriority.Low, token );
			if( !IsActive( token ) )
				return;

			ViewModel.IsColorListLoaded = true;
			for( int i = ViewModel.DisplayedColors.Count; i < ViewModel.Colors.Count; )
			{
				if( !await WaitPhaseAsync( PhaseDelayMs, token ) )
					return;
				int batchEnd = Math.Min( i + 3, ViewModel.Colors.Count );
				for( ; i < batchEnd; i++ )
					ViewModel.DisplayedColors.Add( ViewModel.Colors[ i ] );
				if( ColorList is not null && ViewModel.SelectedColor is { } sel
					&& ViewModel.DisplayedColors.Contains( sel )
					&& !ReferenceEquals( ColorList.SelectedItem, sel ) )
					ColorList.SelectedItem = sel;
			}

			(int DelayMs, Action Step)[] phases =
			[
				(PhaseDelayMs, () =>
				{
					ViewModel.IsPickerLoaded = true;
					ShowInPicker( ArgbColor.TryParse( ViewModel.SelectedColor?.Hex, out ArgbColor c ) ? c : null );
				}),
				(PhaseDelayMs, () => ViewModel.IsPreviewTopLoaded = true),
				(PhaseDelayMs, () => ViewModel.IsPreviewButtonsLoaded = true),
				(PhaseDelayMs, () => ViewModel.IsPreviewMiddleLoaded = true),
				(PhaseDelayMs, () => ViewModel.IsPreviewInputs2Loaded = true),
				(PhaseDelayMs, () =>
				{
					ViewModel.IsPreviewNavLoaded = true;
					if( SampleBreadcrumb is not null )
						SampleBreadcrumb.ItemsSource = new[] { "root", "projects", "widget", "parts" };
				}),
				(PhaseDelayMs, () =>
				{
					ViewModel.IsPreviewListsLoaded = true;
					if( SampleList is { ItemsSource: null } )
					{
						SampleList.ItemsSource = new[] { "List item", "Selected list item", "Another item" };
						SampleList.SelectedIndex = 1;
					}
				}),
				(PhaseDelayMs, () => ViewModel.IsPreviewTreeLoaded = true),
				(0, FillTreeSample),
				(PhaseDelayMs, () => ViewModel.IsPreviewTableLoaded = true),
				(0, FillTableSample),
				(PhaseDelayMs, () => ViewModel.IsPreviewStatusLoaded = true),
			];
			foreach( var (delayMs, step) in phases )
			{
				if( !await WaitPhaseAsync( delayMs, token ) )
					return;
				step();
			}
		}
		catch( OperationCanceledException )
		{
		}
		catch( Exception ex )
		{
			HackLogger.Warn( "ThemeEditor", $"Phased theme preview load failed: {ex.Message}", ex );
		}
	}

	private bool IsActive( CancellationToken token ) => !_unloaded && IsLoaded && !token.IsCancellationRequested;

	private async Task<bool> WaitPhaseAsync( int delayMs, CancellationToken token )
	{
		if( delayMs > 0 )
			await Task.Delay( delayMs, token );
		await UiDispatcher.YieldAsync( DispatcherQueuePriority.Low, token );
		return IsActive( token );
	}

	private void OnUnloaded( object sender, RoutedEventArgs e )
	{
		_unloaded = true;
		CtsHelper.CancelAndDispose( ref _loadCts );
		ViewModel.SelectedColorValueChanged -= ShowInPicker;
	}

	private void ColorList_SelectionChanged( object sender, SelectionChangedEventArgs e )
	{
		if( e.AddedItems.Count > 0 && e.AddedItems[ 0 ] is ThemeColorItem item )
			ViewModel.SelectedColor = item;
	}

	private void ShowInPicker( ArgbColor? color )
	{
		if( Picker is null )
			return;
		_syncingPicker = true;
		try
		{
			if( color is { } c )
				Picker.Color = c.ToUiColor();
		}
		finally
		{
			_syncingPicker = false;
		}
	}

	private void Picker_ColorChanged( ColorPicker sender, ColorChangedEventArgs args )
	{
		if( !_syncingPicker )
			ViewModel.SetSelectedColor( args.NewColor.ToArgbColor() );
	}

	private async void ShowDialog_Click( object sender, RoutedEventArgs e )
	{
		if( _dialogOpen )
			return;
		_dialogOpen = true;
		try
		{
			await new ContentDialog
			{
				XamlRoot = XamlRoot,
				Title = "Dialog",
				Content = "Message boxes and confirmations use this surface.",
				PrimaryButtonText = "OK",
				CloseButtonText = "Cancel",
				DefaultButton = ContentDialogButton.Primary,
				RequestedTheme = ActualTheme,
			}.ShowAsync();
		}
		catch( Exception ex )
		{
			HackLogger.Warn( "ThemeEditor", $"Preview dialog failed: {ex.Message}", ex );
		}
		finally
		{
			_dialogOpen = false;
		}
	}

	private void FillTreeSample()
	{
		if( SampleTree is not { RootNodes.Count: 0 } )
			return;
		TreeViewNode projects = new() { Content = "projects", IsExpanded = true };
		projects.Children.Add( new TreeViewNode { Content = "widget" } );
		projects.Children.Add( new TreeViewNode { Content = "gadget" } );
		TreeViewNode root = new() { Content = "root", IsExpanded = true };
		root.Children.Add( projects );
		root.Children.Add( new TreeViewNode { Content = "library" } );
		SampleTree.RootNodes.Add( root );
	}

	private void FillTableSample()
	{
		if( SampleTable is not { ItemsSource: null } )
			return;
		SampleTable.ItemsSource = new[]
		{
			new SampleRow( "bracket.sldprt", "ok", "1.2 MB", "admin" ),
			new SampleRow( "housing.sldasm", "checked out", "4.8 MB", "jdoe" ),
			new SampleRow( "drawing.slddrw", "local only", "860 KB", "" ),
			new SampleRow( "spec.pdf", "remote only", "210 KB", "admin" ),
		};
	}
}
