using System.Diagnostics;

namespace HackPDM.Tests.Core;

public class ShellLauncherTests
{
	[Theory]
	[InlineData( "plain", false )]
	[InlineData( "with spaces \"and\" $(cmd)", false )]
	[InlineData( "line\nbreak", true )]
	[InlineData( "carriage\rreturn", true )]
	[InlineData( "tab\tchar", true )]
	[InlineData( "null\0char", true )]
	[InlineData( "del\u007Fchar", true )]
	public void HasControlChars_DetectsAsciiControls( string value, bool expected )
		=> Assert.Equal( expected, ShellLauncher.HasControlChars( value ) );

	[Theory]
	[InlineData( null )]
	[InlineData( "" )]
	[InlineData( "   " )]
	[InlineData( "bad\npath" )]
	[InlineData( "bad\rpath" )]
	[InlineData( "bad\tpath" )]
	[InlineData( "bad\0path" )]
	public void TryNormalizeLocalPath_RejectsInvalidOrControlPaths( string? path )
		=> Assert.False( ShellLauncher.TryNormalizeLocalPath( path, out _ ) );

	[Fact]
	public void TryNormalizeLocalPath_NormalizesSpacesAndLeadingDash()
	{
		string withSpaces = Path.Combine( Path.GetTempPath(), "folder with spaces", "file $(cmd) \"q\".txt" );
		Assert.True( ShellLauncher.TryNormalizeLocalPath( withSpaces, out string normalized ) );
		Assert.Equal( Path.GetFullPath( withSpaces ), normalized );
		Assert.False( normalized.StartsWith( '-' ) );

		if( !OperatingSystem.IsWindows() )
		{
			Assert.True( ShellLauncher.TryNormalizeLocalPath( "-rf", out string dashNormalized ) );
			Assert.StartsWith( "/", dashNormalized );
			Assert.False( dashNormalized.StartsWith( '-' ) );
		}
	}

	[Theory]
	[InlineData( "https://example.com/path?a=1&b=2", "https://example.com/path?a=1&b=2" )]
	[InlineData( "HTTP://EXAMPLE.COM/release", "http://example.com/release" )]
	[InlineData( "https://example.com/a b\"c", "https://example.com/a%20b%22c" )]
	public void TryNormalizeWebUrl_AcceptsAndCanonicalizesHttpAndHttps( string input, string expected )
	{
		Assert.True( ShellLauncher.TryNormalizeWebUrl( input, out string normalized ) );
		Assert.Equal( expected, normalized );
	}

	[Theory]
	[InlineData( null )]
	[InlineData( "" )]
	[InlineData( "   " )]
	[InlineData( "file:///etc/passwd" )]
	[InlineData( "javascript:alert(1)" )]
	[InlineData( "ms-msdt:/id" )]
	[InlineData( "search-ms:query=foo" )]
	[InlineData( "-a Calculator" )]
	[InlineData( "https://" )]
	[InlineData( "http:///nohost" )]
	[InlineData( "https://example.com/\r\ninjected" )]
	[InlineData( "ht\ttps://example.com/" )]
	[InlineData( "https://example.com/\nfoo" )]
	[InlineData( "https://example.com/\0foo" )]
	public void TryNormalizeWebUrl_RejectsUnsafeSchemesControlsAndMissingHost( string? url )
	{
		Assert.False( ShellLauncher.TryNormalizeWebUrl( url, out _ ) );
		Assert.False( ShellLauncher.OpenUrl( url! ) );
	}

	[Theory]
	[InlineData( "/tmp/dir with spaces/file \"quoted\" $(id); true.txt" )]
	[InlineData( "-a Calculator" )]
	[InlineData( "https://example.com/a?x=1&y=$(id)" )]
	public void BuildStartInfo_PassesTargetAsSingleArgumentOnUnix( string target )
	{
		ProcessStartInfo info = ShellLauncher.BuildStartInfo( target );
		if( OperatingSystem.IsLinux() )
		{
			Assert.Equal( "xdg-open", info.FileName );
			Assert.False( info.UseShellExecute );
			Assert.Equal( "", info.Arguments );
			Assert.Equal( [ target ], info.ArgumentList );
		}
		else if( OperatingSystem.IsMacOS() )
		{
			Assert.Equal( "open", info.FileName );
			Assert.False( info.UseShellExecute );
			Assert.Equal( "", info.Arguments );
			Assert.Equal( [ target ], info.ArgumentList );
		}
		else
		{
			Assert.True( info.UseShellExecute );
			Assert.Equal( target, info.FileName );
		}
	}
}
