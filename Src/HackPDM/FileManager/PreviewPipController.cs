using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Controls;
using HackPDM.Core.Configuration;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.Infrastructure;
using HackPDM.Windowing;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace HackPDM.FileManager;

/// <summary>
/// Handles entry/version image preview decoding, cancellation, and the detachable Picture-in-Picture preview window.
/// </summary>
internal sealed class PreviewPipController(
	HackFileManagerViewModel viewModel,
	Func<Image?> getPreviewImage,
	Func<EntryTableView?> getHistoryTable,
	Func<EntryTableView?> getParentsTable,
	Func<EntryTableView?> getChildrenTable,
	Func<bool> isLeft ) : IDisposable
{
	private readonly IPreviewImageLoader _previewLoader = new PreviewImageLoader();
	private CancellationTokenSource? _previewDecodeCts;
	private PipWindow? _pipWindow;
	private int _previewRequest;

	public async Task ShowPreviewAsync( EntryPreview? preview )
	{
		CancellationTokenSource decodeCts = CtsHelper.Replace( ref _previewDecodeCts );
		int request = ++_previewRequest;
		if( preview is null )
		{
			if( getPreviewImage() is { } clearImage )
				clearImage.Source = null;
			viewModel.HasPreviewImage = false;
			viewModel.IsPreviewDecoding = false;
			SyncPipPreview();
			return;
		}

		viewModel.HasPreviewImage = false;
		viewModel.IsPreviewDecoding = true;
		SyncPipPreview();
		ImageSource? image = null;
		try
		{
			image = preview switch
			{
				{ ImageBytes: { Length: > 0 } bytes } => await _previewLoader.FromBytesAsync( bytes, decodeCts.Token ),
				{ LocalFilePath: { } path } => await _previewLoader.FromFileIconAsync( path, token: decodeCts.Token ),
				_ => null,
			};
		}
		catch( OperationCanceledException ) { }
		catch( Exception ex )
		{
			HackLogger.Warn( "FileManager", $"Preview failed to load: {ex.Message}", ex );
		}

		if( request == _previewRequest && !decodeCts.IsCancellationRequested && !isLeft() )
		{
			if( getPreviewImage() is { } previewImage )
				previewImage.Source = image;
			viewModel.HasPreviewImage = image is not null;
			viewModel.IsPreviewDecoding = false;
			SyncPipPreview();
		}
	}

	public void SyncPipPreview()
	{
		if( _pipWindow is null )
			return;
		string title = viewModel.SelectedEntries is [ EntryRow single ] && !string.IsNullOrWhiteSpace( single.Name )
			? $"Preview — {single.Name}"
			: "Preview";
		_pipWindow.SetPreview( getPreviewImage()?.Source, viewModel.PreviewStatusText, title );
	}

	public void TogglePip()
	{
		if( _pipWindow is not null )
		{
			ReturnPreviewToPage();
			return;
		}

		try
		{
			PipWindow pip = new();
			pip.ReturnRequested += OnPipReturnRequested;
			pip.Closed += OnPipWindowClosed;
			_pipWindow = pip;
			SyncPipPreview();
			pip.Activate();
		}
		catch( Exception ex )
		{
			_pipWindow = null;
			HackLogger.Error( "FileManager", $"Opening PiP preview window failed: {ex.Message}", ex );
		}
	}

	public void ReturnPreviewToPage()
	{
		if( DetachPip() is not { } pip )
			return;
		try
		{
			pip.Close();
		}
		catch
		{
		}
	}

	private PipWindow? DetachPip()
	{
		if( _pipWindow is not { } pip )
			return null;
		_pipWindow = null;
		pip.ReturnRequested -= OnPipReturnRequested;
		pip.Closed -= OnPipWindowClosed;
		return pip;
	}

	public void SyncHistorySelection()
	{
		if( viewModel.IsClearingDetails || getHistoryTable() is not { } historyTable )
			return;
		HistoryRow? row = historyTable.SelectedItem as HistoryRow;
		if( row is null && viewModel.SelectedHistory is null )
			return;
		viewModel.SelectedHistory = row;
		_ = viewModel.PreviewVersionAsync( row?.Version );
	}

	public void SyncParentSelection()
	{
		if( viewModel.IsClearingDetails || getParentsTable() is not { } parentsTable )
			return;
		ParentRow? row = parentsTable.SelectedItem as ParentRow;
		PreviewRelatedRow( row?.Version, row?.BasePath, row?.Name );
	}

	public void SyncChildrenSelection()
	{
		if( viewModel.IsClearingDetails || getChildrenTable() is not { } childrenTable )
			return;
		ChildrenRow? row = childrenTable.SelectedItem as ChildrenRow
			?? ( childrenTable.SelectedItems.Count == 1 ? childrenTable.SelectedItems[ 0 ] as ChildrenRow : null );
		PreviewRelatedRow( row?.Version, row?.BasePath, row?.Name );
	}

	private void PreviewRelatedRow( int? version, string? basePath, string? name )
		=> _ = viewModel.PreviewVersionAsync( version, ResolveLocalVaultPath( basePath, name ) );

	public void Dispose()
	{
		CtsHelper.CancelAndDispose( ref _previewDecodeCts );
		ReturnPreviewToPage();
	}

	private static string? ResolveLocalVaultPath( string? basePath, string? name )
	{
		if( string.IsNullOrEmpty( name ) )
			return null;
		string vault = PwaPaths.Vault;
		if( string.IsNullOrWhiteSpace( vault ) )
			return null;
		string relative = string.IsNullOrEmpty( basePath ) ? name : Path.Combine( basePath, name );
		return Path.Combine( vault, relative );
	}

	private void OnPipReturnRequested( object? sender, EventArgs e ) => ReturnPreviewToPage();

	private void OnPipWindowClosed( object sender, WindowEventArgs args ) => DetachPip();
}
