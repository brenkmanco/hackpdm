using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Common;
using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Pdm;
using HackPDM.Core.Services;

namespace HackPDM.FileManager;

/// <summary>
/// Manages entry and version preview fetching, generation tracking, cancellation cleanup (<c>S3-03</c>),
/// and custom preview image validation &amp; upload.
/// </summary>
internal sealed class EntryPreviewController(
	IEntryDetailsService details,
	IDialogService dialogs,
	IOperationReporter reporter,
	IFilePickerService? pickers,
	IPdmOperationLock operationLock,
	CancellationTokenSource pageCancellation,
	Func<bool> isDisposed,
	Action<EntryPreview?> setPreview,
	Action<bool> setIsPreviewLoading ) : IDisposable
{
	private CancellationTokenSource? _previewCancellation;
	private int _previewVersionGeneration;

	public async Task LoadEntryPreviewAsync( EntryRow? entry )
	{
		if( isDisposed() )
			return;

		CancellationTokenSource nextPreview = CtsHelper.Replace( ref _previewCancellation );
		CancellationTokenSource? linkedPreview = CtsHelper.TryLink( nextPreview.Token, pageCancellation );
		if( linkedPreview is null )
			return;
		using CancellationTokenSource previewGuard = linkedPreview;
		CancellationToken token = linkedPreview.Token;
		int generation = Interlocked.Increment( ref _previewVersionGeneration );

		setPreview( null );
		if( entry is null )
		{
			setIsPreviewLoading( false );
			return;
		}

		setIsPreviewLoading( true );
		try
		{
			token.ThrowIfCancellationRequested();
			byte[]? image = entry.LatestId is int versionId
				? await details.GetPreviewImageAsync( versionId, token )
				: null;
			token.ThrowIfCancellationRequested();

			string? localPath = null;
			if( image is not { Length: > 0 } )
			{
				localPath = await Task.Run( () => entry.LocalFile is { Exists: true } local ? local.FullName : null, token );
				token.ThrowIfCancellationRequested();
				if( localPath is not null )
				{
					image = await details.GetLocalPreviewImageAsync( localPath, token );
					token.ThrowIfCancellationRequested();
				}
			}

			EntryPreview? preview = image is { Length: > 0 }
				? new EntryPreview( image, null )
				: entry.Status is FileStatus.Lo
					? new EntryPreview( null, localPath )
					: null;
			if( !token.IsCancellationRequested
				&& !isDisposed()
				&& generation == Volatile.Read( ref _previewVersionGeneration )
				&& preview is not null )
			{
				setPreview( preview );
			}
		}
		catch( OperationCanceledException ) { }
		catch( ObjectDisposedException ) { }
		catch( Exception e )
		{
			HackLogger.Warn( "FileManager", $"Loading preview for '{entry.Name}' failed: {e.Message}", e );
		}
		finally
		{
			// S3-03: always clear IsPreviewLoading if this generation is still the latest (even if cancelled/errored)
			if( !isDisposed() && generation == Volatile.Read( ref _previewVersionGeneration ) )
				setIsPreviewLoading( false );
		}
	}

	public async Task PreviewVersionAsync( int? versionId, string? localPath = null )
	{
		if( isDisposed() )
			return;
		CancellationTokenSource nextPreview = CtsHelper.Replace( ref _previewCancellation );
		CancellationTokenSource? linkedPreview = CtsHelper.TryLink( nextPreview.Token, pageCancellation );
		if( linkedPreview is null )
			return;
		using CancellationTokenSource previewGuard = linkedPreview;
		CancellationToken token = linkedPreview.Token;
		int generation = Interlocked.Increment( ref _previewVersionGeneration );

		setPreview( null );
		if( versionId is null or 0 && string.IsNullOrEmpty( localPath ) )
		{
			setIsPreviewLoading( false );
			return;
		}

		setIsPreviewLoading( true );
		try
		{
			token.ThrowIfCancellationRequested();
			byte[]? bytes = versionId is > 0
				? await details.GetPreviewImageAsync( versionId.Value, token )
				: null;
			token.ThrowIfCancellationRequested();
			if( bytes is not { Length: > 0 }
				&& !string.IsNullOrEmpty( localPath )
				&& await Task.Run( () => File.Exists( localPath ), token ) )
			{
				bytes = await details.GetLocalPreviewImageAsync( localPath, token );
			}

			if( !isDisposed() && !token.IsCancellationRequested && generation == Volatile.Read( ref _previewVersionGeneration ) )
				setPreview( bytes is { Length: > 0 } ? new EntryPreview( bytes, null ) : null );
		}
		catch( OperationCanceledException ) { }
		catch( ObjectDisposedException ) { }
		catch( Exception e )
		{
			HackLogger.Warn( "FileManager", $"Loading preview for version {versionId} failed: {e.Message}", e );
		}
		finally
		{
			if( !isDisposed() && generation == Volatile.Read( ref _previewVersionGeneration ) )
				setIsPreviewLoading( false );
		}
	}

	public async Task UploadPreviewImageAsync( EntryRow? entry, HistoryRow? selectedHistory )
	{
		if( pickers is null || isDisposed() )
			return;
		if( operationLock.IsLocked && !operationLock.IsHeldByCurrentFlow )
		{
			await dialogs.ShowMessageAsync(
				operationLock.FormatBusyMessage( "Upload Preview Image" ),
				"Operation In Progress",
				MessageBoxButtons.OK,
				MessageBoxIcon.Information );
			return;
		}

		int? targetVersionId = entry is null
			? null
			: selectedHistory?.Version is int histId and > 0
				? histId
				: entry.LatestId is int latestId and > 0
					? latestId
					: null;
		if( targetVersionId is not int versionId )
		{
			await dialogs.ShowMessageAsync(
				"Select a single committed file (or a version in History) to upload a preview image.",
				"Upload Preview Image", MessageBoxButtons.OK, MessageBoxIcon.Information );
			return;
		}

		string? filePath = await pickers.PickOpenFileAsync( PreviewImageValidator.SupportedExtensions );
		if( string.IsNullOrEmpty( filePath ) || isDisposed() )
			return;

		byte[] bytes;
		try { bytes = await File.ReadAllBytesAsync( filePath, pageCancellation.Token ); }
		catch( OperationCanceledException ) { return; }
		catch( Exception ex )
		{
			await dialogs.ShowMessageAsync( $"Could not read the selected image: {ex.Message}", "Upload Preview Image", MessageBoxButtons.OK, MessageBoxIcon.Error );
			return;
		}

		string? validationError = await Task.Run( () => PreviewImageValidator.Validate( bytes ), pageCancellation.Token );
		if( validationError is not null )
		{
			await dialogs.ShowMessageAsync( validationError, "Invalid Image", MessageBoxButtons.OK, MessageBoxIcon.Warning );
			return;
		}

		Result<bool> result;
		using( IDisposable? lease = operationLock.TryAcquire( "Upload Preview Image" ) )
		{
			if( lease is null )
			{
				await dialogs.ShowMessageAsync(
					operationLock.FormatBusyMessage( "Upload Preview Image" ),
					"Operation In Progress",
					MessageBoxButtons.OK,
					MessageBoxIcon.Information );
				return;
			}
			try { result = await details.UploadPreviewImageAsync( versionId, bytes, CancellationToken.None ); }
			catch( OperationCanceledException ) { return; }
		}
		if( !result.Ok || !result.Value )
		{
			await dialogs.ShowMessageAsync( result.Error ?? "Could not upload the preview image.", "Upload Preview Image", MessageBoxButtons.OK, MessageBoxIcon.Error );
			return;
		}

		setPreview( new EntryPreview( bytes, null ) );
		reporter.Log( StatusMessage.SUCCESS, $"Updated preview image for {entry?.Name ?? $"version {versionId}"} (v{versionId})." );
	}

	public void Dispose()
	{
		CtsHelper.CancelAndDispose( ref _previewCancellation );
	}
}
