using System;

namespace HackPDM.Core.Configuration;

public enum WindowLockPolicy
{
	PartialMainShell,
	Exempt,
	LockEntireWindow,
}

public enum ShellShortcutKind
{
	None,
	ToggleStatus,
	GoBack,
	ToggleSearch,
	NavigatePage,
}

public enum ShellFocusTarget
{
	None,
	StatusDrawer,
	StatusRail,
}

/// <summary>Pure WinUI-free policy rules governing which UI surfaces, shortcuts, and focus targets remain interactive during an operation lock.</summary>
public static class UiLockPolicy
{
	public static WindowLockPolicy ClassifyWindow(
		string? presetKey,
		string? windowTypeName,
		string? contentPageTypeName )
	{
		if( string.Equals( windowTypeName, "MainWindow", StringComparison.Ordinal )
			|| string.Equals( presetKey, WindowPresetKeys.MainWindow, StringComparison.Ordinal )
			|| string.Equals( contentPageTypeName, "HomeView", StringComparison.Ordinal ) ) {
			return WindowLockPolicy.PartialMainShell;
		}

		if( IsExemptPreset( presetKey ) || IsExemptPage( contentPageTypeName ) )
			return WindowLockPolicy.Exempt;

		return WindowLockPolicy.LockEntireWindow;
	}

	public static bool IsNavRailItemEnabled( bool isUiLocked, bool isStatusItem, bool baseEnabled = true )
		=> isStatusItem ? baseEnabled : !isUiLocked && baseEnabled;

	public static bool IsShortcutAllowed( ShellShortcutKind shortcut, bool isUiLocked ) => shortcut switch {
		ShellShortcutKind.None or ShellShortcutKind.ToggleStatus => true,
		_ => !isUiLocked,
	};

	public static bool IsMainHostInputAllowed( ShellShortcutKind shortcut, bool isUiLocked )
		=> !isUiLocked || shortcut == ShellShortcutKind.ToggleStatus;

	public static bool ShouldEvictFocus(
		bool hasFocusedElement,
		bool isFocusedOnStatusRail,
		bool isFocusedInStatusDrawer,
		bool isFocusedInShellOverlay )
		=> hasFocusedElement && !isFocusedOnStatusRail && !isFocusedInStatusDrawer && !isFocusedInShellOverlay;

	public static ShellFocusTarget ResolveLockedFocusTarget(
		bool isStatusDrawerOpen,
		bool hasStatusDrawerTarget,
		bool hasStatusRailItem )
	{
		if( isStatusDrawerOpen && hasStatusDrawerTarget )
			return ShellFocusTarget.StatusDrawer;
		if( hasStatusRailItem )
			return ShellFocusTarget.StatusRail;
		return ShellFocusTarget.None;
	}

	public static bool ShouldActivateWindowOnStatusShow( bool hasOpenModalDialog )
		=> !hasOpenModalDialog;

	public static string FormatLockTooltip( string? activeOperation )
	{
		string active = string.IsNullOrWhiteSpace( activeOperation ) ? "An operation" : activeOperation.Trim();
		return $"{active} is in progress. Use the Status Dialog to monitor or cancel.";
	}

	private static bool IsExemptPreset( string? presetKey )
		=> string.Equals( presetKey, WindowPresetKeys.StatusDialogView, StringComparison.Ordinal )
			|| string.Equals( presetKey, WindowPresetKeys.StatusDialogViewMinimal, StringComparison.Ordinal )
			|| string.Equals( presetKey, WindowPresetKeys.MessageBox, StringComparison.Ordinal );

	private static bool IsExemptPage( string? contentPageTypeName )
		=> string.Equals( contentPageTypeName, "StatusDialogView", StringComparison.Ordinal )
			|| string.Equals( contentPageTypeName, "MessageBox", StringComparison.Ordinal );
}