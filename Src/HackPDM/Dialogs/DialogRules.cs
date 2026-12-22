using System;

using HackPDM.Core.Pdm;

namespace HackPDM.Dialogs;

internal enum PanelToggleAction
{
	Show,
	Close,
}

internal enum PanelIntent
{
	None,
	Closed,
	Docked,
	Detached,
}

internal enum DetachCleanupAction
{
	None,
	RestoreDocked,
	ResetClosed,
}

/// <summary>Pure generation and intent state machine coordinating dock/detach/close/window-closed transitions.</summary>
internal struct PanelTransitionState
{
	public long Generation { get; private set; }
	public PanelIntent Intent { get; private set; }

	public readonly bool Owns( long generation ) => generation == Generation;

	public long Next( PanelIntent intent )
	{
		Generation++;
		Intent = intent;
		return Generation;
	}

	public bool TrySetIntent( long generation, PanelIntent intent )
	{
		if( !Owns( generation ) )
			return false;
		Intent = intent;
		return true;
	}

	public readonly DetachCleanupAction ResolveDetachCleanup(
		long generation,
		bool completed,
		bool hasDetachedFromHome,
		bool wasDockedOpen,
		bool canOpen )
	{
		if( completed || !Owns( generation ) )
			return DetachCleanupAction.None;
		if( hasDetachedFromHome && wasDockedOpen && canOpen )
			return DetachCleanupAction.RestoreDocked;
		return DetachCleanupAction.ResetClosed;
	}

	public bool TryHandleWindowClosed( bool matchesCurrentOrPending, out long generation )
	{
		if( !matchesCurrentOrPending ) {
			generation = Generation;
			return false;
		}
		generation = Next( PanelIntent.Closed );
		return true;
	}
}

/// <summary>Pure WinUI-free policy helpers for dialog sizing, fail-closed fallbacks, and panel toggle decisions.</summary>
internal static class DialogRules
{
	public static DialogResult FailClosedNativeResult() => DialogResult.Cancel;

	public static bool IsConfirmResultApproved( DialogResult result )
		=> result is DialogResult.Yes or DialogResult.OK;

	public static PanelToggleAction ResolveToggleAction( bool isDetachedOpen, bool isDockedOpen )
		=> isDetachedOpen || isDockedOpen ? PanelToggleAction.Close : PanelToggleAction.Show;

	public static string ResolvePresetKey( bool minimal, string presetKey, string minimalPresetKey )
		=> minimal ? minimalPresetKey : presetKey;

	public static (int Width, int Height) ComputeDialogSize( string message, bool hasIcon )
	{
		string text = message ?? string.Empty;
		int lineBreaks = text.AsSpan().Count( '\n' );
		int width = ( text.Length > 260 ? 580 : 520 ) + ( hasIcon ? 36 : 0 );
		int charsPerLine = hasIcon ? 54 : 58;
		int wrappedLines = Math.Max( 3, lineBreaks + 1 + text.Length / charsPerLine );
		int height = Math.Clamp( 170 + wrappedLines * 22, 260, 480 );
		return ( width, height );
	}
}
