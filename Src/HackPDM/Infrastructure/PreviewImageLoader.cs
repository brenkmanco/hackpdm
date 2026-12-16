using System;
using System.Threading;
using System.Threading.Tasks;
#if WINDOWS
using System.IO;

using HackPDM.Core.Configuration;

using Microsoft.UI.Xaml.Media.Imaging;

using Windows.Storage;
using Windows.Storage.FileProperties;
#endif

using Microsoft.UI.Xaml.Media;

namespace HackPDM.Infrastructure;

[System.ComponentModel.Bindable( true )]
public sealed record EntryPreview( byte[]? ImageBytes, string? LocalFilePath );

public interface IPreviewImageLoader
{
	ValueTask<ImageSource?> FromBytesAsync( byte[]? bytes, CancellationToken token = default );
	ValueTask<ImageSource?> FromFileIconAsync( string? filePath, uint size = 512, CancellationToken token = default );
}

public sealed class PreviewImageLoader : IPreviewImageLoader
{
	private const int MaxPreviewDecodePixels = 512;

	public ValueTask<ImageSource?> FromBytesAsync( byte[]? bytes, CancellationToken token = default )
	{
		if( token.IsCancellationRequested || bytes is not { Length: > 0 } )
			return ValueTask.FromResult<ImageSource?>( null );
		return LoadFromBytesCoreAsync( bytes, token );
	}

	private static async ValueTask<ImageSource?> LoadFromBytesCoreAsync( byte[] bytes, CancellationToken token )
	{
		if( token.IsCancellationRequested )
			return null;
#if WINDOWS
		return await RunOnUiAsync( async () =>
		{
			if( token.IsCancellationRequested )
				return null;
			BitmapImage image = new() { DecodePixelWidth = MaxPreviewDecodePixels };
			await BitmapImageLoader.LoadFromBytesAsync( image, bytes );
			return token.IsCancellationRequested ? null : (ImageSource?)image;
		}, token );
#else
		BitmapImageLoader.DecodedBgraBitmap? decoded = await Task.Run( () =>
			token.IsCancellationRequested
				? null
				: BitmapImageLoader.TryDecodeBgra( bytes, MaxPreviewDecodePixels ) );
		return decoded is { } bmp && !token.IsCancellationRequested
			? BitmapImageLoader.CreateWriteableBitmap( bmp )
			: null;
#endif
	}

	public ValueTask<ImageSource?> FromFileIconAsync( string? filePath, uint size = 512, CancellationToken token = default )
	{
		if( token.IsCancellationRequested )
			return ValueTask.FromResult<ImageSource?>( null );
#if WINDOWS
		return string.IsNullOrEmpty( filePath )
			? ValueTask.FromResult<ImageSource?>( null )
			: LoadFileIconCoreAsync( filePath, size, token );
#else
		_ = ( filePath, size );
		return ValueTask.FromResult<ImageSource?>( null );
#endif
	}

#if WINDOWS
	private static async ValueTask<ImageSource?> LoadFileIconCoreAsync( string filePath, uint size, CancellationToken token )
	{
		try {
			if( token.IsCancellationRequested )
				return null;
			string fullPath = Path.GetFullPath( filePath );
			if( !await Task.Run( () => !token.IsCancellationRequested && File.Exists( fullPath ), token ) )
				return null;

			StorageFile file = await StorageFile.GetFileFromPathAsync( fullPath );
			if( token.IsCancellationRequested )
				return null;
			using StorageItemThumbnail? thumbnail = await file.GetThumbnailAsync(
				ThumbnailMode.SingleItem, size, ThumbnailOptions.ResizeThumbnail );
			if( thumbnail is null || token.IsCancellationRequested )
				return null;

			int decodeWidth = (int)Math.Clamp( size, 1, MaxPreviewDecodePixels );
			return await RunOnUiAsync( async () =>
			{
				if( token.IsCancellationRequested )
					return null;
				BitmapImage image = new() { DecodePixelWidth = decodeWidth };
				await image.SetSourceAsync( thumbnail );
				return token.IsCancellationRequested ? null : (ImageSource?)image;
			}, token );
		} catch( OperationCanceledException ) when( token.IsCancellationRequested ) {
			return null;
		} catch( Exception ex ) {
			HackLogger.Debug( nameof( PreviewImageLoader ), $"Failed to get file icon for '{filePath}': {ex.Message}", ex );
			return null;
		}
	}

	private static async Task<ImageSource?> RunOnUiAsync( Func<Task<ImageSource?>> work, CancellationToken token )
	{
		if( UiDispatcher.Current.HasThreadAccess )
			return await work();
		Task<ImageSource?>? inner = null;
		await UiDispatcher.Current.RunAsync( () => inner = work(), token ).ConfigureAwait( false );
		return inner is not null ? await inner.ConfigureAwait( false ) : null;
	}
#endif
}