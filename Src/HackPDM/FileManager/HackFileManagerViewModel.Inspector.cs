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
	private int? _activePreviewVersionId;
	private EntryRow? _currentDetailEntry;
	private bool _isClearingDetails;
	private bool _isDetailsPaneVisible = true;
	private bool _isPreviewPaneVisible = true;
	private bool _previewLoadedForCurrent;

	internal bool IsClearingDetails => this._isClearingDetails;
	public string? PreviewTargetLabel { get; private set; }

	private int? ActiveHistoryVersionIdForUpload
		=> string.Equals( this.SelectedDetailTab, PdmConstants.HistoryTab, StringComparison.Ordinal )
			&& this.SelectedHistory?.Version is int histId and > 0
			? histId
			: null;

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
		this._currentDetailEntry = null;
		this._activePreviewVersionId = null;
		this.PreviewTargetLabel = null;
		this._previewLoadedForCurrent = false;
		this.ClearDetailCollections();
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

	public Task PreviewVersionAsync( int? versionId, string? localPath = null, string? displayLabel = null )
		=> this.LoadPreviewCoreAsync(
			versionId is > 0 || !string.IsNullOrEmpty( localPath ),
			versionId is > 0 ? versionId : null,
			displayLabel,
			async token => {
				(byte[]? bytes, _) = await this.FetchPreviewBytesAsync(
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
		=> this.LoadPreviewCoreAsync(
			entry is not null,
			entry?.LatestId is > 0 ? entry.LatestId : null,
			entry is not null && !string.IsNullOrWhiteSpace( entry.Name ) ? entry.Name : null,
			async token => {
				(byte[]? image, string? localPath) = await this.FetchPreviewBytesAsync(
					entry!.LatestId,
					() => entry.LocalFile is { Exists: true } local
						&& PwaPaths.IsInside( local.FullName )
						&& !PwaPaths.IsReparsePointOrSymlink( local.FullName )
						? local.FullName
						: null,
					token );
				if( !token.IsCancellationRequested && ReferenceEquals( this._currentDetailEntry, entry ) ) {
					this._previewLoadedForCurrent = true;
				}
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

		string? localPath = await Task.Run( () => token.IsCancellationRequested ? null : resolveLocalPath(), token );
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
		int? previewedVersionId,
		string? displayLabel,
		Func<CancellationToken, Task<EntryPreview?>> fetchPreview,
		string errorContext )
	{
		if( this.IsDisposed ) {
			return;
		}

		int generation = Interlocked.Increment( ref this._previewVersionGeneration );
		this._activePreviewVersionId = hasTarget ? previewedVersionId : null;
		this.PreviewTargetLabel = hasTarget ? displayLabel : null;
		this.Preview = null;
		if( !hasTarget || !this._isPreviewPaneVisible ) {
			CtsHelper.CancelAndDispose( ref this._previewCancellation );
			this.IsPreviewLoading = false;
			return;
		}
		await this.RunSlotLoadAsync( ref this._previewCancellation, async token => {
			this.IsPreviewLoading = true;
			try {
				if( token.IsCancellationRequested ) {
					return;
				}
				EntryPreview? preview = await fetchPreview( token );
				if( !token.IsCancellationRequested
					&& !this.IsDisposed
					&& generation == Volatile.Read( ref this._previewVersionGeneration )
					&& preview is not null ) {
					this.Preview = preview;
				}
			} finally {
				if( !this.IsDisposed && generation == Volatile.Read( ref this._previewVersionGeneration ) ) {
					this.IsPreviewLoading = false;
				}
			}
		}, $"Loading preview for {errorContext}" );
	}

	private Task UploadPreviewImageCoreAsync()
	{
		if( this._pickers is null || this.IsDisposed ) {
			return Task.CompletedTask;
		}

		return this.RunSerializedOperationAsync( "Upload Preview Image", async () => {
			if( this.IsDisposed ) {
				return;
			}

			EntryRow? entry = this.SelectedEntries is [ { } single ] ? single : null;
			int? historyVersionId = this.ActiveHistoryVersionIdForUpload;
			int? targetVersionId = entry is null
				? null
				: historyVersionId ?? ( entry.LatestId is int latestId and > 0 ? latestId : null );
			if( targetVersionId is not int versionId ) {
				await this.Dialogs.ShowMessageAsync(
					"Select a single committed file (or a version in History) to upload a preview image.",
					"Upload Preview Image", MessageBoxButtons.OK, MessageBoxIcon.Information );
				return;
			}

			int generationAtStart = Volatile.Read( ref this._previewVersionGeneration );
			string? filePath = await this._pickers.PickOpenFileAsync( PreviewImageValidator.SupportedExtensions );
			if( string.IsNullOrEmpty( filePath ) || this.IsDisposed ) {
				return;
			}

			byte[] bytes;
			try {
				bytes = await File.ReadAllBytesAsync( filePath, this._pageCancellation.Token );
			} catch( OperationCanceledException ) {
				return;
			} catch( Exception ex ) {
				await this.Dialogs.ShowMessageAsync(
					$"Could not read the selected image: {ex.Message}",
					"Upload Preview Image",
					MessageBoxButtons.OK,
					MessageBoxIcon.Error );
				return;
			}

			if( await Task.Run( () => PreviewImageValidator.Validate( bytes ), this._pageCancellation.Token ) is { } validationError ) {
				await this.Dialogs.ShowMessageAsync( validationError, "Invalid Image", MessageBoxButtons.OK, MessageBoxIcon.Warning );
				return;
			}

			Result<bool> result = await this._details.UploadPreviewImageAsync( versionId, bytes, CancellationToken.None );
			if( !result.Ok || !result.Value ) {
				await this.Dialogs.ShowMessageAsync(
					result.Error ?? "Could not upload the preview image.",
					"Upload Preview Image",
					MessageBoxButtons.OK,
					MessageBoxIcon.Error );
				return;
			}

			bool stillShowingTarget = !this.IsDisposed
				&& generationAtStart == Volatile.Read( ref this._previewVersionGeneration )
				&& ReferenceEquals( this._currentDetailEntry, entry )
				&& this._activePreviewVersionId == versionId;
			if( stillShowingTarget ) {
				Interlocked.Increment( ref this._previewVersionGeneration );
				CtsHelper.CancelAndDispose( ref this._previewCancellation );
				this.IsPreviewLoading = false;
				this.Preview = new EntryPreview( bytes, null );
			}

			string targetKind = historyVersionId.HasValue ? "history version" : "latest version";
			this.Reporter.Log( StatusMessage.SUCCESS, $"Updated preview image for {entry?.Name ?? $"version {versionId}"} ({targetKind} v{versionId})." );
		} );
	}
}