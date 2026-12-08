namespace HackPDM.Tests.Core;

public sealed class PreviewImageValidatorTests
{
	[Fact]
	public void Validate_AcceptsSupportedImageHeaders()
	{
		Assert.Null( PreviewImageValidator.Validate( [ .. TestKit.PngHeader, 0x00 ] ) );
		Assert.Null( PreviewImageValidator.Validate( [ 0xFF, 0xD8, 0xFF, 0xE0 ] ) );
		Assert.Null( PreviewImageValidator.Validate( "GIF89a\0\0"u8.ToArray() ) );
		Assert.Null( PreviewImageValidator.Validate( "BM\0\0"u8.ToArray() ) );
		Assert.Null( PreviewImageValidator.Validate( "RIFF\0\0\0\0WEBP"u8.ToArray() ) );
	}

	[Fact]
	public void Validate_RejectsEmptyOversizedAndNonImagePayloads()
	{
		Assert.NotNull( PreviewImageValidator.Validate( null ) );
		Assert.NotNull( PreviewImageValidator.Validate( [] ) );
		Assert.NotNull( PreviewImageValidator.Validate( "plain text"u8.ToArray() ) );

		byte[] oversized = new byte[ PreviewImageValidator.MaxBytes + 1 ];
		TestKit.PngHeader.CopyTo( oversized, 0 );
		Assert.NotNull( PreviewImageValidator.Validate( oversized ) );
	}
}
