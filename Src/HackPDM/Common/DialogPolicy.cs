using System;

using HackPDM.Core.Pdm;

namespace HackPDM.Common;

internal enum PanelToggleAction
{
	Show,
	Close,
}

/// <summary>Pure WinUI-free policy helpers for dialog sizing, fail-closed fallbacks, and panel toggle decisions.</summary>
internal static class DialogPolicy
{
	public static DialogResult FailClosedNativeResult() => DialogResult.Cancel;

	public static bool IsConfirmResultApproved( DialogResult result )
		=> result is DialogResult.Yes or DialogResult.OK;

	public static PanelToggleAction ResolveToggleAction( bool isDetachedOpen, bool isDockedOpen )
		=> isDetachedOpen || isDockedOpen ? PanelToggleAction.Close : PanelToggleAction.Show;

	public static (int Width, int Height) ComputeDialogSize( string message, bool hasIcon )
	{
		string text = message ?? string.Empty;
		int lineBreaks = 0;
		for( int i = 0; i < text.Length; i++ )
		{
			if( text[ i ] == '\n' )
				lineBreaks++;
		}
		int width = text.Length > 260 ? 580 : 520;
		if( hasIcon )
			width += 36;
		int charsPerLine = hasIcon ? 54 : 58;
		int wrappedLines = Math.Max( 3, lineBreaks + 1 + text.Length / charsPerLine );
		int height = Math.Clamp( 170 + wrappedLines * 22, 260, 480 );
		return ( width, height );
	}
}
