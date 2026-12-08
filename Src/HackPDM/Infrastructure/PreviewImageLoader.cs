using System;
using System.Threading;
using System.Threading.Tasks;
#if WINDOWS
using System.IO;

using HackPDM.Core.Configuration;

using Windows.Storage;
using Windows.Storage.FileProperties;
#endif

using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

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
		if( token.IsCancellationRequested )
			return ValueTask.FromCanceled<ImageSource?>( token );
		return bytes is { Length: > 0 }
			? LoadFromBytesCoreAsync( bytes, token )
			: ValueTask.FromResult<ImageSource?>( null );
	}

	private static async ValueTask<ImageSource?> LoadFromBytesCoreAsync( byte[] bytes, CancellationToken token )
	{
		token.ThrowIfCancellationRequested();
		BitmapImage image = new() { DecodePixelWidth = MaxPreviewDecodePixels };
		await BitmapImageLoader.LoadFromBytesAsync( image, bytes );
		token.ThrowIfCancellationRequested();
		return image;
	}

	public ValueTask<ImageSource?> FromFileIconAsync( string? filePath, uint size = 512, CancellationToken token = default )
	{
		if( token.IsCancellationRequested )
			return ValueTask.FromCanceled<ImageSource?>( token );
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
		try
		{
			token.ThrowIfCancellationRequested();
			if( !await Task.Run( () => File.Exists( filePath ), token ) )
				return null;

			StorageFile file = await StorageFile.GetFileFromPathAsync( filePath );
			token.ThrowIfCancellationRequested();
			using StorageItemThumbnail? thumbnail = await file.GetThumbnailAsync(
				ThumbnailMode.SingleItem, size, ThumbnailOptions.ResizeThumbnail );
			if( thumbnail is null )
				return null;

			token.ThrowIfCancellationRequested();
			BitmapImage image = new() { DecodePixelWidth = (int)Math.Clamp( size, 1, MaxPreviewDecodePixels ) };
			await image.SetSourceAsync( thumbnail );
			token.ThrowIfCancellationRequested();
			return image;
		}
		catch( OperationCanceledException ) when( token.IsCancellationRequested )
		{
			throw;
		}
		catch( Exception ex )
		{
			HackLogger.Debug( nameof( PreviewImageLoader ), $"Failed to get file icon for '{filePath}': {ex.Message}", ex );
			return null;
		}
	}
#endif
}
