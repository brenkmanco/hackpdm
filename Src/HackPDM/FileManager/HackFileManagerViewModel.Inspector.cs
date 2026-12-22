using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;
using HackPDM.Dialogs;
using HackPDM.Infrastructure;

namespace HackPDM.FileManager;

public sealed partial class HackFileManagerViewModel
{
	private CancellationTokenSource? _detailsCancellation;
	private CancellationTokenSource? _previewCancellation;
	private int _previewVersionGeneration;
	private EntryRow? _currentDetailEntry;
	private bool _isClearingDetails;
	private bool _isDetailsPaneVisible = true;
	private bool _isPreviewPaneVisible = true;
	private bool _previewLoadedForCurrent;

	internal bool IsClearingDetails => _isClearingDetails;

	public void SetInspectorVisibility( bool showDetails, bool showPreview )
	{
		bool detailsShown = !_isDetailsPaneVisible && showDetails;
		bool previewShown = !_isPreviewPaneVisible && showPreview;
		_isDetailsPaneVisible = showDetails;
		_isPreviewPaneVisible = showPreview;
		if( IsDisposed || _currentDetailEntry is not { } entry )
			return;
		if( detailsShown && !DetailStore.IsTabLoaded( SelectedDetailTab, entry ) )
			_ = LoadDetailsAsync( entry, "Loading details" );
		if( previewShown && !_previewLoadedForCurrent )
			_ = LoadEntryPreviewAsync( entry );
	}

	private void DisposeInspector()
	{
		CtsHelper.CancelAndDispose( ref _detailsCancellation );
		CtsHelper.CancelAndDispose( ref _previewCancellation );
	}

	public void ClearDetails()
	{
		_currentDetailEntry = null;
		_previewLoadedForCurrent = false;
		ClearDetailCollections();
	}

	private void ClearDetailCollections() => UiGuards.RunSuppressed( ref _isClearingDetails, () => {
		SelectedHistory = null;
		DetailStore.Clear();
	} );

	public async Task ShowEntryDetailsAsync( EntryRow? entry )
	{
		if( IsDisposed || ( entry is null && _currentDetailEntry is null ) )
			return;
		_currentDetailEntry = entry;
		_previewLoadedForCurrent = false;
		ClearDetailCollections();
		await Task.WhenAll(
			LoadDetailsAsync( entry, "Loading details" ),
			LoadEntryPreviewAsync( entry ) );
	}

	public Task LoadSelectedDetailTabAsync( EntryRow? entry )
		=> LoadDetailsAsync( entry, "Switching detail tab" );

	public Task PreviewVersionAsync( int? versionId, string? localPath = null )
		=> LoadPreviewCoreAsync(
			versionId is > 0 || !string.IsNullOrEmpty( localPath ),
			async token => {
				(byte[]? bytes, _) = await FetchPreviewBytesAsync(
					versionId,
					() => !string.IsNullOrEmpty( localPath )
						&& PwaPaths.IsInside( localPath )
						&& !PwaPaths.IsReparsePointOrSymlink( localPath )
						&& File.Exists( localPath )
						? localPath
						: null,
					token );
				return bytes is { Length: > 0 } ? new EntryPreview( bytes, null ) : null;
			},
			$"version {versionId}" );

	private Task LoadEntryPreviewAsync( EntryRow? entry )
		=> LoadPreviewCoreAsync(
			entry is not null,
			async token => {
				(byte[]? image, string? localPath) = await FetchPreviewBytesAsync(
					entry!.LatestId,
					() => entry.LocalFile is { Exists: true } local
						&& PwaPaths.IsInside( local.FullName )
						&& !PwaPaths.IsReparsePointOrSymlink( local.FullName )
						? local.FullName
						: null,
					token );
				if( !token.IsCancellationRequested && ReferenceEquals( _currentDetailEntry, entry ) )
					_previewLoadedForCurrent = true;
				return image is { Length: > 0 }
					? new EntryPreview( image, null )
					: entry.Status is FileStatus.Lo ? new EntryPreview( null, localPath ) : null;
			},
			$"'{entry?.Name}'" );

	private async Task<(byte[]? Bytes, string? LocalPath)> FetchPreviewBytesAsync(
		int? versionId,
		Func<string?> resolveLocalPath,
		CancellationToken token )
	{
		if( token.IsCancellationRequested )
			return (null, null);
		byte[]? bytes = versionId is > 0 ? await _details.GetPreviewImageAsync( versionId.Value, token ) : null;
		if( token.IsCancellationRequested )
			return (null, null);
		if( bytes is { Length: > 0 } )
			return (bytes, null);

		string? localPath = await Task.Run( () => token.IsCancellationRequested ? null : resolveLocalPath() );
		if( token.IsCancellationRequested )
			return (null, null);
		if( localPath is not null )
			bytes = await _details.GetLocalPreviewImageAsync( localPath, token );
		return token.IsCancellationRequested ? (null, null) : (bytes, localPath);
	}

	private async Task LoadDetailsAsync( EntryRow? entry, string actionLabel )
	{
		if( IsDisposed )
			return;
		if( entry is null || !_isDetailsPaneVisible || DetailStore.IsTabLoaded( SelectedDetailTab, entry ) ) {
			CtsHelper.CancelAndDispose( ref _detailsCancellation );
			IsDetailsLoading = false;
			return;
		}

		await RunSlotLoadAsync( ref _detailsCancellation, async token => {
			IsDetailsLoading = true;
			try {
				await DetailStore.LoadTabAsync( SelectedDetailTab, entry, token, () => !IsDisposed );
			} finally {
				if( !token.IsCancellationRequested && !IsDisposed )
					IsDetailsLoading = false;
			}
		}, $"{actionLabel} ({SelectedDetailTab}) for '{entry.Name}'" );
	}

	private async Task LoadPreviewCoreAsync(
		bool hasTarget,
		Func<CancellationToken, Task<EntryPreview?>> fetchPreview,
		string errorContext )
	{
		if( IsDisposed )
			return;

		int generation = Interlocked.Increment( ref _previewVersionGeneration );
		Preview = null;
		if( !hasTarget || !_isPreviewPaneVisible ) {
			CtsHelper.CancelAndDispose( ref _previewCancellation );
			IsPreviewLoading = false;
			return;
		}
		await RunSlotLoadAsync( ref _previewCancellation, async token => {
			IsPreviewLoading = true;
			try {
				if( token.IsCancellationRequested )
					return;
				EntryPreview? preview = await fetchPreview( token );
				if( !token.IsCancellationRequested
					&& !IsDisposed
					&& generation == Volatile.Read( ref _previewVersionGeneration )
					&& preview is not null ) {
					Preview = preview;
				}
			} finally {
				if( !IsDisposed && generation == Volatile.Read( ref _previewVersionGeneration ) )
					IsPreviewLoading = false;
			}
		}, $"Loading preview for {errorContext}" );
	}

	private Task UploadPreviewImageCoreAsync()
	{
		if( _pickers is null || IsDisposed )
			return Task.CompletedTask;

		return RunSerializedOperationAsync( "Upload Preview Image", async () => {
			if( IsDisposed )
				return;

			EntryRow? entry = SelectedEntries is [ { } single ] ? single : null;
			int? targetVersionId = entry is null ? null
				: SelectedHistory?.Version is int histId and > 0 ? histId
				: entry.LatestId is int latestId and > 0 ? latestId
				: null;
			if( targetVersionId is not int versionId ) {
				await Dialogs.ShowMessageAsync(
					"Select a single committed file (or a version in History) to upload a preview image.",
					"Upload Preview Image", MessageBoxButtons.OK, MessageBoxIcon.Information );
				return;
			}

			string? filePath = await _pickers.PickOpenFileAsync( PreviewImageValidator.SupportedExtensions );
			if( string.IsNullOrEmpty( filePath ) || IsDisposed )
				return;

			byte[] bytes;
			try {
				bytes = await File.ReadAllBytesAsync( filePath, _pageCancellation.Token );
			} catch( OperationCanceledException ) {
				return;
			} catch( Exception ex ) {
				await Dialogs.ShowMessageAsync(
					$"Could not read the selected image: {ex.Message}",
					"Upload Preview Image",
					MessageBoxButtons.OK,
					MessageBoxIcon.Error );
				return;
			}

			if( await Task.Run( () => PreviewImageValidator.Validate( bytes ), _pageCancellation.Token ) is { } validationError ) {
				await Dialogs.ShowMessageAsync( validationError, "Invalid Image", MessageBoxButtons.OK, MessageBoxIcon.Warning );
				return;
			}

			Result<bool> result = await _details.UploadPreviewImageAsync( versionId, bytes, CancellationToken.None );
			if( !result.Ok || !result.Value ) {
				await Dialogs.ShowMessageAsync(
					result.Error ?? "Could not upload the preview image.",
					"Upload Preview Image",
					MessageBoxButtons.OK,
					MessageBoxIcon.Error );
				return;
			}

			Preview = new EntryPreview( bytes, null );
			Reporter.Log( StatusMessage.SUCCESS, $"Updated preview image for {entry?.Name ?? $"version {versionId}"} (v{versionId})." );
		} );
	}
}