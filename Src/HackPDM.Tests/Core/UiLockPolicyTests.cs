using HackPDM.Core.Configuration;

namespace HackPDM.Tests.Core;

public sealed class UiLockPolicyTests
{
	[Theory]
	[InlineData( WindowPresetKeys.MainWindow, "Window", "Frame", WindowLockPolicy.PartialMainShell )]
	[InlineData( "TemplateWindow", "MainWindow", "HomeView", WindowLockPolicy.PartialMainShell )]
	[InlineData( null, null, "HomeView", WindowLockPolicy.PartialMainShell )]
	[InlineData( WindowPresetKeys.StatusDialogView, "Window", "StatusDialogView", WindowLockPolicy.Exempt )]
	[InlineData( WindowPresetKeys.StatusDialogViewMinimal, "Window", "Frame", WindowLockPolicy.Exempt )]
	[InlineData( WindowPresetKeys.MessageBox, "Window", "MessageBox", WindowLockPolicy.Exempt )]
	[InlineData( "TemplateWindow", "Window", "StatusDialogView", WindowLockPolicy.Exempt )]
	[InlineData( null, "Window", "MessageBox", WindowLockPolicy.Exempt )]
	[InlineData( WindowPresetKeys.SearchOdooView, "Window", "SearchOdooView", WindowLockPolicy.LockEntireWindow )]
	[InlineData( WindowPresetKeys.SearchOdooViewMinimal, "Window", "SearchOdooView", WindowLockPolicy.LockEntireWindow )]
	[InlineData( WindowPresetKeys.PipWindow, "PipWindow", null, WindowLockPolicy.LockEntireWindow )]
	[InlineData( WindowPresetKeys.DependencyGraph, "Window", "DependencyGraphView", WindowLockPolicy.LockEntireWindow )]
	[InlineData( WindowPresetKeys.AppSettings, "Window", "ApplicationSettingsView", WindowLockPolicy.LockEntireWindow )]
	[InlineData( WindowPresetKeys.ApplicationSettingsView, "Window", "ApplicationSettingsView", WindowLockPolicy.LockEntireWindow )]
	[InlineData( WindowPresetKeys.ConfigSettings, "Window", "ConfigurationView", WindowLockPolicy.LockEntireWindow )]
	[InlineData( WindowPresetKeys.OdooSettingsView, "Window", "OdooSettingsView", WindowLockPolicy.LockEntireWindow )]
	[InlineData( WindowPresetKeys.HackSettingsView, "Window", "HackSettingsView", WindowLockPolicy.LockEntireWindow )]
	[InlineData( WindowPresetKeys.OdooFileTypeManagerView, "Window", "OdooFileTypeManagerView", WindowLockPolicy.LockEntireWindow )]
	[InlineData( WindowPresetKeys.ProfileManager, "Window", "ProfileManagerView", WindowLockPolicy.LockEntireWindow )]
	[InlineData( WindowPresetKeys.HackFileManager, "Window", "HackFileManagerView", WindowLockPolicy.LockEntireWindow )]
	[InlineData( "TemplateWindow", "Window", "ThemeEditorView", WindowLockPolicy.LockEntireWindow )]
	[InlineData( null, "Window", null, WindowLockPolicy.LockEntireWindow )]
	public void ClassifyWindow_MapsMainExemptAndSecondaryWindowsAccurately(
		string? presetKey,
		string? windowTypeName,
		string? contentPageTypeName,
		WindowLockPolicy expected )
	{
		WindowLockPolicy actual = UiLockPolicy.ClassifyWindow( presetKey, windowTypeName, contentPageTypeName );
		Assert.Equal( expected, actual );
	}

	[Theory]
	[InlineData( true, true, true, true )]
	[InlineData( true, true, false, false )]
	[InlineData( true, false, true, false )]
	[InlineData( true, false, false, false )]
	[InlineData( false, true, true, true )]
	[InlineData( false, true, false, false )]
	[InlineData( false, false, true, true )]
	[InlineData( false, false, false, false )]
	public void IsNavRailItemEnabled_KeepsOnlyStatusInteractiveWhileLocked(
		bool isUiLocked,
		bool isStatusItem,
		bool baseEnabled,
		bool expected )
	{
		Assert.Equal( expected, UiLockPolicy.IsNavRailItemEnabled( isUiLocked, isStatusItem, baseEnabled ) );
	}

	[Theory]
	[InlineData( ShellShortcutKind.ToggleStatus, true, true )]
	[InlineData( ShellShortcutKind.ToggleStatus, false, true )]
	[InlineData( ShellShortcutKind.GoBack, true, false )]
	[InlineData( ShellShortcutKind.GoBack, false, true )]
	[InlineData( ShellShortcutKind.ToggleSearch, true, false )]
	[InlineData( ShellShortcutKind.ToggleSearch, false, true )]
	[InlineData( ShellShortcutKind.NavigatePage, true, false )]
	[InlineData( ShellShortcutKind.NavigatePage, false, true )]
	[InlineData( ShellShortcutKind.None, true, true )]
	[InlineData( ShellShortcutKind.None, false, true )]
	public void IsShortcutAllowed_PermitsOnlyToggleStatusShortcutWhenLocked(
		ShellShortcutKind shortcut,
		bool isUiLocked,
		bool expected )
	{
		Assert.Equal( expected, UiLockPolicy.IsShortcutAllowed( shortcut, isUiLocked ) );
	}

	[Theory]
	[InlineData( ShellShortcutKind.ToggleStatus, true, true )]
	[InlineData( ShellShortcutKind.None, true, false )]
	[InlineData( ShellShortcutKind.GoBack, true, false )]
	[InlineData( ShellShortcutKind.ToggleSearch, true, false )]
	[InlineData( ShellShortcutKind.NavigatePage, true, false )]
	[InlineData( ShellShortcutKind.None, false, true )]
	public void IsMainHostInputAllowed_BlocksNonStatusKeysWhileLocked(
		ShellShortcutKind shortcut,
		bool isUiLocked,
		bool expected )
	{
		Assert.Equal( expected, UiLockPolicy.IsMainHostInputAllowed( shortcut, isUiLocked ) );
	}

	[Theory]
	[InlineData( false, false, false, false, false )]
	[InlineData( true, false, false, false, true )]
	[InlineData( true, true, false, false, false )]
	[InlineData( true, false, true, false, false )]
	[InlineData( true, false, false, true, false )]
	public void ShouldEvictFocus_EvictsOnlyFromLockedSubtrees(
		bool hasFocusedElement,
		bool isFocusedOnStatusRail,
		bool isFocusedInStatusDrawer,
		bool isFocusedInShellOverlay,
		bool expected )
	{
		bool actual = UiLockPolicy.ShouldEvictFocus(
			hasFocusedElement, isFocusedOnStatusRail, isFocusedInStatusDrawer, isFocusedInShellOverlay );
		Assert.Equal( expected, actual );
	}

	[Theory]
	[InlineData( true, true, true, ShellFocusTarget.StatusDrawer )]
	[InlineData( true, false, true, ShellFocusTarget.StatusRail )]
	[InlineData( false, true, true, ShellFocusTarget.StatusRail )]
	[InlineData( false, false, false, ShellFocusTarget.None )]
	public void ResolveLockedFocusTarget_PrefersStatusDrawerThenStatusRail(
		bool isStatusDrawerOpen,
		bool hasStatusDrawerTarget,
		bool hasStatusRailItem,
		ShellFocusTarget expected )
	{
		ShellFocusTarget actual = UiLockPolicy.ResolveLockedFocusTarget(
			isStatusDrawerOpen, hasStatusDrawerTarget, hasStatusRailItem );
		Assert.Equal( expected, actual );
	}

	[Fact]
	public void ShouldActivateWindowOnStatusShow_DefersWhenModalMessageBoxIsOpen()
	{
		Assert.False( UiLockPolicy.ShouldActivateWindowOnStatusShow( hasOpenModalDialog: true ) );
		Assert.True( UiLockPolicy.ShouldActivateWindowOnStatusShow( hasOpenModalDialog: false ) );
	}

	[Theory]
	[InlineData( null, "An operation is in progress. Use the Status Dialog to monitor or cancel." )]
	[InlineData( "   ", "An operation is in progress. Use the Status Dialog to monitor or cancel." )]
	[InlineData( "  Checkout  ", "Checkout is in progress. Use the Status Dialog to monitor or cancel." )]
	public void FormatLockTooltip_NormalizesOperationName( string? activeOp, string expected )
	{
		Assert.Equal( expected, UiLockPolicy.FormatLockTooltip( activeOp ) );
	}
}