using System;
using System.Collections.Generic;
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
	private Dictionary<string, Func<EntryRow, CancellationToken, Task>> _detailTabs = null!;
	private CancellationTokenSource? _detailsCancellation;
	private CancellationTokenSource? _previewCancellation;
	private int _previewVersionGeneration;
	private EntryRow? _currentDetailEntry;

	internal bool IsClearingDetails { get; private set; }

	private void InitializeDetailTabs() => _detailTabs = new()
	{
		[ PdmConstants.HistoryTab ] = DetailTab( _details.GetHistoryAsync, OHistories ),
		[ PdmConstants.ParentTab ] = DetailTab( _details.GetParentsAsync, OParents ),
		[ PdmConstants.ChildTab ] = DetailTab( _details.GetChildrenAsync, OChildren ),
		[ PdmConstants.PropertiesTab ] = DetailTab( _details.GetPropertiesAsync, OProperties ),
		[ PdmConstants.InfoTab ] = DetailTab( _details.GetVersionInfoAsync, OVersions ),
	};

	private void DisposeInspector()
	{
		CtsHelper.CancelAndDispose( ref _detailsCancellation );
		CtsHelper.CancelAndDispose( ref _previewCancellation );
	}

	public void ClearDetails()
	{
		_currentDetailEntry = null;
		ClearDetailCollections();
	}

	private void ClearDetailCollections()
	{
		IsClearingDetails = true;
		try
		{
			SelectedHistory = null;
			OHistories.ClearIfNonEmpty();
			OParents.ClearIfNonEmpty();
			OChildren.ClearIfNonEmpty();
			OProperties.ClearIfNonEmpty();
			OVersions.ClearIfNonEmpty();
		}
		finally
		{
			IsClearingDetails = false;
		}
	}

	public async Task ShowEntryDetailsAsync( EntryRow? entry )
	{
		if( IsDisposed || ( entry is null && _currentDetailEntry is null ) )
			return;
		_currentDetailEntry = entry;
		ClearDetailCollections();
		await Task.WhenAll(
			LoadDetailsAsync( entry, clearFirst: false, "Loading details" ),
			LoadEntryPreviewAsync( entry ) );
	}

	public Task LoadSelectedDetailTabAsync( EntryRow? entry )
		=> LoadDetailsAsync( entry, clearFirst: true, "Switching detail tab" );

	public Task PreviewVersionAsync( int? versionId, string? localPath = null )
		=> LoadPreviewCoreAsync(
			versionId is > 0 || !string.IsNullOrEmpty( localPath ),
			async token =>
			{
				byte[]? bytes = versionId is > 0 ? await _details.GetPreviewImageAsync( versionId.Value, token ) : null;
				token.ThrowIfCancellationRequested();
				if( bytes is not { Length: > 0 } && !string.IsNullOrEmpty( localPath ) && await Task.Run( () => File.Exists( localPath ), token ) )
					bytes = await _details.GetLocalPreviewImageAsync( localPath, token );
				return bytes is { Length: > 0 } ? new EntryPreview( bytes, null ) : null;
			},
			$"version {versionId}" );

	private Task LoadEntryPreviewAsync( EntryRow? entry )
		=> LoadPreviewCoreAsync(
			entry is not null,
			async token =>
			{
				byte[]? image = entry!.LatestId is int versionId ? await _details.GetPreviewImageAsync( versionId, token ) : null;
				token.ThrowIfCancellationRequested();

				string? localPath = null;
				if( image is not { Length: > 0 } )
				{
					localPath = await Task.Run( () => entry.LocalFile is { Exists: true } local ? local.FullName : null, token );
					token.ThrowIfCancellationRequested();
					if( localPath is not null )
						image = await _details.GetLocalPreviewImageAsync( localPath, token );
				}

				return image is { Length: > 0 }
					? new EntryPreview( image, null )
					: entry.Status is FileStatus.Lo ? new EntryPreview( null, localPath ) : null;
			},
			$"'{entry?.Name}'" );

	private async Task LoadDetailsAsync( EntryRow? entry, bool clearFirst, string actionLabel )
	{
		if( IsDisposed )
			return;
		if( clearFirst )
			ClearDetailCollections();

		await RunSlotLoadAsync( ref _detailsCancellation, async token =>
		{
			if( entry is null )
			{
				IsDetailsLoading = false;
				return;
			}
			IsDetailsLoading = true;
			try
			{
				if( SelectedDetailTab is { } tab && _detailTabs.TryGetValue( tab, out Func<EntryRow, CancellationToken, Task>? fill ) )
					await fill( entry, token );
			}
			finally
			{
				if( !token.IsCancellationRequested && !IsDisposed )
					IsDetailsLoading = false;
			}
		}, $"{actionLabel} ({SelectedDetailTab}) for '{entry?.Name}'" );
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
		await RunSlotLoadAsync( ref _previewCancellation, async token =>
		{
			if( !hasTarget )
			{
				IsPreviewLoading = false;
				return;
			}
			IsPreviewLoading = true;
			try
			{
				token.ThrowIfCancellationRequested();
				EntryPreview? preview = await fetchPreview( token );
				if( !token.IsCancellationRequested
					&& !IsDisposed
					&& generation == Volatile.Read( ref _previewVersionGeneration )
					&& preview is not null )
				{
					Preview = preview;
				}
			}
			finally
			{
				if( !IsDisposed && generation == Volatile.Read( ref _previewVersionGeneration ) )
					IsPreviewLoading = false;
			}
		}, $"Loading preview for {errorContext}" );
	}

	private async Task UploadPreviewImageCoreAsync()
	{
		if( _pickers is null || IsDisposed || !await EnsureNotLockedAsync( "Upload Preview Image" ) )
			return;

		EntryRow? entry = SelectedEntries is [ { } single ] ? single : null;
		int? targetVersionId = entry is null ? null
			: SelectedHistory?.Version is int histId and > 0 ? histId
			: entry.LatestId is int latestId and > 0 ? latestId
			: null;
		if( targetVersionId is not int versionId )
		{
			await Dialogs.ShowMessageAsync(
				"Select a single committed file (or a version in History) to upload a preview image.",
				"Upload Preview Image", MessageBoxButtons.OK, MessageBoxIcon.Information );
			return;
		}

		string? filePath = await _pickers.PickOpenFileAsync( PreviewImageValidator.SupportedExtensions );
		if( string.IsNullOrEmpty( filePath ) || IsDisposed )
			return;

		byte[] bytes;
		try
		{
			bytes = await File.ReadAllBytesAsync( filePath, _pageCancellation.Token );
		}
		catch( OperationCanceledException )
		{
			return;
		}
		catch( Exception ex )
		{
			await Dialogs.ShowMessageAsync(
				$"Could not read the selected image: {ex.Message}",
				"Upload Preview Image",
				MessageBoxButtons.OK,
				MessageBoxIcon.Error );
			return;
		}

		if( await Task.Run( () => PreviewImageValidator.Validate( bytes ), _pageCancellation.Token ) is { } validationError )
		{
			await Dialogs.ShowMessageAsync( validationError, "Invalid Image", MessageBoxButtons.OK, MessageBoxIcon.Warning );
			return;
		}

		Result<bool> result = default!;
		if( !await RunSerializedOperationAsync( "Upload Preview Image", async () =>
			result = await _details.UploadPreviewImageAsync( versionId, bytes, CancellationToken.None ) ) )
			return;
		if( !result.Ok || !result.Value )
		{
			await Dialogs.ShowMessageAsync(
				result.Error ?? "Could not upload the preview image.",
				"Upload Preview Image",
				MessageBoxButtons.OK,
				MessageBoxIcon.Error );
			return;
		}

		Preview = new EntryPreview( bytes, null );
		Reporter.Log( StatusMessage.SUCCESS, $"Updated preview image for {entry?.Name ?? $"version {versionId}"} (v{versionId})." );
	}

	private static Func<EntryRow, CancellationToken, Task> DetailTab<TRow>(
		Func<EntryRow, CancellationToken, Task<List<TRow>>> load,
		RangeObservableCollection<TRow> target )
		=> async ( entry, ct ) =>
		{
			List<TRow> rows = await load( entry, ct );
			ct.ThrowIfCancellationRequested();
			target.ReplaceAll( rows );
		};
}
