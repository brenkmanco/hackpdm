using HackPDM.Core.Configuration;

namespace HackPDM.Windowing;

/// <summary>Client facade over <see cref="UiLockPolicy"/> for window classification, rail gating, shortcuts, and lock tooltips.</summary>
public static class UiLockRules
{
	public static WindowLockPolicy ClassifyWindow(
		string? presetKey,
		string? windowTypeName,
		string? contentPageTypeName )
		=> UiLockPolicy.ClassifyWindow( presetKey, windowTypeName, contentPageTypeName );

	public static bool IsNavRailItemEnabled( bool isUiLocked, bool isStatusItem, bool baseEnabled = true )
		=> UiLockPolicy.IsNavRailItemEnabled( isUiLocked, isStatusItem, baseEnabled );

	public static bool IsShortcutAllowed( ShellShortcutKind shortcut, bool isUiLocked )
		=> UiLockPolicy.IsShortcutAllowed( shortcut, isUiLocked );

	public static bool IsMainHostInputAllowed( ShellShortcutKind shortcut, bool isUiLocked )
		=> UiLockPolicy.IsMainHostInputAllowed( shortcut, isUiLocked );

	public static string FormatLockTooltip( string? activeOperation )
		=> UiLockPolicy.FormatLockTooltip( activeOperation );
}