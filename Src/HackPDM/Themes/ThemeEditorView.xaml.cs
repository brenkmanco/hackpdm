using System;
using System.Threading;

using HackPDM.Common;
using HackPDM.Core.Configuration;
using HackPDM.Core.Theming;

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
	public ThemeEditorViewModel ViewModel { get; } = AppComposition.CreateThemeEditor();

	// true while the view model is driving the picker, so its ColorChanged isn't sent back as an edit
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

		CancellationTokenSource cts = CtsHelper.Replace( ref _loadCts );
		CancellationToken token = cts.Token;
		try
		{
			await UiDispatcher.YieldAsync( DispatcherQueuePriority.Low, token );
			if( _unloaded || !IsLoaded || token.IsCancellationRequested )
				return;
			ViewModel.IsColorListLoaded = true;

			int nextColorIndex = ViewModel.DisplayedColors.Count;
			while( nextColorIndex < ViewModel.Colors.Count )
			{
				await System.Threading.Tasks.Task.Delay( 16, token );
				await UiDispatcher.YieldAsync( DispatcherQueuePriority.Low, token );
				if( _unloaded || !IsLoaded || token.IsCancellationRequested )
					return;
				int batchEnd = Math.Min( nextColorIndex + 3, ViewModel.Colors.Count );
				for( ; nextColorIndex < batchEnd; nextColorIndex++ )
					ViewModel.DisplayedColors.Add( ViewModel.Colors[ nextColorIndex ] );
				if( ColorList is not null && ViewModel.SelectedColor is { } selected
					&& ViewModel.DisplayedColors.Contains( selected )
					&& !ReferenceEquals( ColorList.SelectedItem, selected ) )
				{
					ColorList.SelectedItem = selected;
				}
			}

			await System.Threading.Tasks.Task.Delay( 16, token );
			await UiDispatcher.YieldAsync( DispatcherQueuePriority.Low, token );
			if( _unloaded || !IsLoaded || token.IsCancellationRequested )
				return;
			ViewModel.IsPickerLoaded = true;
			ShowInPicker( ArgbColor.TryParse( ViewModel.SelectedColor?.Hex, out var c ) ? c : null );

			await System.Threading.Tasks.Task.Delay( 16, token );
			await UiDispatcher.YieldAsync( DispatcherQueuePriority.Low, token );
			if( _unloaded || !IsLoaded || token.IsCancellationRequested )
				return;
			ViewModel.IsPreviewTopLoaded = true;

			await System.Threading.Tasks.Task.Delay( 16, token );
			await UiDispatcher.YieldAsync( DispatcherQueuePriority.Low, token );
			if( _unloaded || !IsLoaded || token.IsCancellationRequested )
				return;
			ViewModel.IsPreviewButtonsLoaded = true;

			await System.Threading.Tasks.Task.Delay( 16, token );
			await UiDispatcher.YieldAsync( DispatcherQueuePriority.Low, token );
			if( _unloaded || !IsLoaded || token.IsCancellationRequested )
				return;
			ViewModel.IsPreviewMiddleLoaded = true;

			await System.Threading.Tasks.Task.Delay( 16, token );
			await UiDispatcher.YieldAsync( DispatcherQueuePriority.Low, token );
			if( _unloaded || !IsLoaded || token.IsCancellationRequested )
				return;
			ViewModel.IsPreviewInputs2Loaded = true;

			await System.Threading.Tasks.Task.Delay( 16, token );
			await UiDispatcher.YieldAsync( DispatcherQueuePriority.Low, token );
			if( _unloaded || !IsLoaded || token.IsCancellationRequested )
				return;
			ViewModel.IsPreviewNavLoaded = true;
			FillNavigationSamples();

			await System.Threading.Tasks.Task.Delay( 16, token );
			await UiDispatcher.YieldAsync( DispatcherQueuePriority.Low, token );
			if( _unloaded || !IsLoaded || token.IsCancellationRequested )
				return;
			ViewModel.IsPreviewListsLoaded = true;
			FillListSample();

			await System.Threading.Tasks.Task.Delay( 16, token );
			await UiDispatcher.YieldAsync( DispatcherQueuePriority.Low, token );
			if( _unloaded || !IsLoaded || token.IsCancellationRequested )
				return;
			ViewModel.IsPreviewTreeLoaded = true;
			await UiDispatcher.YieldAsync( DispatcherQueuePriority.Low, token );
			if( _unloaded || !IsLoaded || token.IsCancellationRequested )
				return;
			FillTreeSample();

			await System.Threading.Tasks.Task.Delay( 16, token );
			await UiDispatcher.YieldAsync( DispatcherQueuePriority.Low, token );
			if( _unloaded || !IsLoaded || token.IsCancellationRequested )
				return;
			ViewModel.IsPreviewTableLoaded = true;
			await UiDispatcher.YieldAsync( DispatcherQueuePriority.Low, token );
			if( _unloaded || !IsLoaded || token.IsCancellationRequested )
				return;
			FillTableSample();

			await System.Threading.Tasks.Task.Delay( 16, token );
			await UiDispatcher.YieldAsync( DispatcherQueuePriority.Low, token );
			if( _unloaded || !IsLoaded || token.IsCancellationRequested )
				return;
			ViewModel.IsPreviewStatusLoaded = true;
		}
		catch( OperationCanceledException ) { }
		catch( Exception ex )
		{
			HackLogger.Warn( "ThemeEditor", $"Phased theme preview load failed: {ex.Message}", ex );
		}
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
		if( _syncingPicker )
			return;
		ViewModel.SetSelectedColor( args.NewColor.ToArgbColor() );
	}

	private async void ShowDialog_Click( object sender, RoutedEventArgs e )
	{
		if( _dialogOpen )
			return;
		_dialogOpen = true;
		try
		{
			var dialog = new ContentDialog
			{
				XamlRoot = XamlRoot,
				Title = "Dialog",
				Content = "Message boxes and confirmations use this surface.",
				PrimaryButtonText = "OK",
				CloseButtonText = "Cancel",
				DefaultButton = ContentDialogButton.Primary,
				RequestedTheme = ActualTheme,
			};
			await dialog.ShowAsync();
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

	#region Sample data for the preview

	private void FillNavigationSamples()
	{
		if( SampleBreadcrumb is not null )
			SampleBreadcrumb.ItemsSource = new[] { "root", "projects", "widget", "parts" };
	}

	private void FillListSample()
	{
		if( SampleList is not null && SampleList.ItemsSource is null )
		{
			SampleList.ItemsSource = new[] { "List item", "Selected list item", "Another item" };
			SampleList.SelectedIndex = 1;
		}
		// (RichEditBox.Document isn't implemented in Uno, so the rich edit sample starts empty)
	}

	private void FillTreeSample()
	{
		if( SampleTree is not null && SampleTree.RootNodes.Count == 0 )
		{
			var root = new TreeViewNode { Content = "root", IsExpanded = true };
			var projects = new TreeViewNode { Content = "projects", IsExpanded = true };
			projects.Children.Add( new TreeViewNode { Content = "widget" } );
			projects.Children.Add( new TreeViewNode { Content = "gadget" } );
			root.Children.Add( projects );
			root.Children.Add( new TreeViewNode { Content = "library" } );
			SampleTree.RootNodes.Add( root );
		}
	}

	private void FillTableSample()
	{
		if( SampleTable is not null && SampleTable.ItemsSource is null )
		{
			SampleTable.ItemsSource = new[]
			{
				new SampleRow( "bracket.sldprt", "ok", "1.2 MB", "admin" ),
				new SampleRow( "housing.sldasm", "checked out", "4.8 MB", "jdoe" ),
				new SampleRow( "drawing.slddrw", "local only", "860 KB", "" ),
				new SampleRow( "spec.pdf", "remote only", "210 KB", "admin" ),
			};
		}
	}

	#endregion
}
