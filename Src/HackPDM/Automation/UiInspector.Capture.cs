using System;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;

using HackPDM.Common;
using HackPDM.Core.Automation;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;

namespace HackPDM.Automation;

internal static partial class UiInspector
{
	/// <summary>Captures premultiplied BGRA pixel data for <paramref name="element"/> on the UI thread.</summary>
	public static async Task<(byte[] Bgra, int Width, int Height)> CapturePixelsAsync( UIElement element )
	{
		await UiDispatcher.YieldSliceAsync();
		RenderTargetBitmap bitmap = new();
		await bitmap.RenderAsync( element );
		await UiDispatcher.YieldSliceAsync();
		var pixels = await bitmap.GetPixelsAsync();
		await UiDispatcher.YieldSliceAsync();
		byte[] bgra = WindowsRuntimeBufferExtensions.ToArray( pixels );
		int width = bitmap.PixelWidth;
		int height = bitmap.PixelHeight;
		if( width <= 0 || height <= 0 || bgra.Length < (long)width * height * 4 )
			throw new AutomationException( AutomationErrorCodes.InvalidArguments, "captured element has empty bounds (0x0)" );
		return ( bgra, width, height );
	}

	/// <summary>Renders <paramref name="element"/> on the UI thread and encodes PNG bytes on a background thread.</summary>
	public static async Task<(byte[] Png, int Width, int Height)> CaptureAsync( UIElement element, CancellationToken token = default )
	{
		(byte[] bgra, int width, int height) = await CapturePixelsAsync( element );
		byte[] png = await Task.Run( () => Core.Automation.PngEncoder.FromBgra( bgra, width, height ), token ).ConfigureAwait( false );
		return ( png, width, height );
	}
}
