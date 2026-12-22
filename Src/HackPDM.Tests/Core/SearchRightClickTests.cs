using System;
using System.Collections.Generic;

using HackPDM.Controls;
using HackPDM.Core.Queries;
using HackPDM.Core.Services;

namespace HackPDM.Tests.Core;

public sealed class SearchRightClickTests
{
	[Fact]
	public void ContextMenuRules_EmptySelection_DisablesAllActions()
	{
		SearchRow[] empty = [];

		Assert.False( SearchPolicy.CanLocateSelected( empty, isOperationLocked: false ) );
		Assert.False( SearchPolicy.CanCheckout( empty, false, false, false, isOperationLocked: false ) );
		Assert.False( SearchPolicy.CanCheckoutSubmenu( empty, false, false, false, isOperationLocked: false ) );
		Assert.False( SearchPolicy.CanUndoCheckout( empty, false, false, isOperationLocked: false ) );
		Assert.False( SearchPolicy.CanOpen( empty, false, isOperationLocked: false ) );
	}

	[Fact]
	public void ContextMenuRules_NullListOrNullElement_MatchesGuardContract()
	{
		Assert.Throws<ArgumentNullException>( () => SearchPolicy.CanLocateSelected( null!, isOperationLocked: false ) );
		Assert.Throws<ArgumentNullException>( () => SearchPolicy.CanCheckout( null!, false, false, false, isOperationLocked: false ) );
		Assert.Throws<ArgumentNullException>( () => SearchPolicy.CanUndoCheckout( null!, false, false, isOperationLocked: false ) );
		Assert.Throws<ArgumentNullException>( () => SearchPolicy.CanOpen( null!, false, isOperationLocked: false ) );

		// EntryActionRules.CanLocateSearchResult tolerates a null element, while checkout/undo/open throw
		// if ViewModel.SelectedResults fails to filter nulls out before evaluating context-menu commands.
		SearchRow?[] withNull = [ null ];
		Assert.False( SearchPolicy.CanLocateSelected( withNull!, isOperationLocked: false ) );
		Assert.Throws<ArgumentNullException>( () => SearchPolicy.CanCheckout( withNull!, false, false, false, isOperationLocked: false ) );
		Assert.Throws<ArgumentNullException>( () => SearchPolicy.CanUndoCheckout( withNull!, false, false, isOperationLocked: false ) );
		Assert.Throws<ArgumentNullException>( () => SearchPolicy.CanOpen( withNull!, false, isOperationLocked: false ) );
	}

	[Fact]
	public void ContextMenuRules_MixedRemoteAndLocalRows_EnablesOnlyEligibleActions()
	{
		SearchRow remote = new() { Id = 42, Name = "Bracket.sldprt", Directory = @"root\Parts" };
		SearchRow localOnly = new() { Id = null, Name = "Temp.sldprt", Directory = @"C:\Vault\Parts" };
		SearchRow localBlankDir = new() { Id = 0, Name = "Orphan.sldprt", Directory = "   " };

		SearchRow[] multi = [ remote, localOnly ];
		Assert.False( SearchPolicy.CanLocateSelected( multi, isOperationLocked: false ) );
		Assert.True( SearchPolicy.CanCheckout( multi, resultsAreLocalOnly: false, resultsAreDeletedRemotely: false, resultsAreCheckedOutMe: false, isOperationLocked: false ) );
		Assert.True( SearchPolicy.CanCheckoutSubmenu( multi, resultsAreLocalOnly: false, resultsAreDeletedRemotely: false, resultsAreCheckedOutMe: false, isOperationLocked: false ) );
		Assert.True( SearchPolicy.CanUndoCheckout( multi, resultsAreLocalOnly: false, resultsAreDeletedRemotely: false, isOperationLocked: false ) );
		Assert.True( SearchPolicy.CanOpen( multi, resultsAreDeletedRemotely: false, isOperationLocked: false ) );

		SearchRow[] localOnlySelection = [ localOnly ];
		Assert.True( SearchPolicy.CanLocateSelected( localOnlySelection, isOperationLocked: false ) );
		Assert.False( SearchPolicy.CanCheckout( localOnlySelection, resultsAreLocalOnly: false, resultsAreDeletedRemotely: false, resultsAreCheckedOutMe: false, isOperationLocked: false ) );
		Assert.False( SearchPolicy.CanUndoCheckout( localOnlySelection, resultsAreLocalOnly: false, resultsAreDeletedRemotely: false, isOperationLocked: false ) );
		Assert.True( SearchPolicy.CanOpen( localOnlySelection, resultsAreDeletedRemotely: false, isOperationLocked: false ) );

		SearchRow[] orphanSelection = [ localBlankDir ];
		Assert.False( SearchPolicy.CanCheckout( orphanSelection, resultsAreLocalOnly: false, resultsAreDeletedRemotely: false, resultsAreCheckedOutMe: false, isOperationLocked: false ) );
		Assert.False( SearchPolicy.CanUndoCheckout( orphanSelection, resultsAreLocalOnly: false, resultsAreDeletedRemotely: false, isOperationLocked: false ) );
		Assert.False( SearchPolicy.CanOpen( orphanSelection, resultsAreDeletedRemotely: false, isOperationLocked: false ) );
	}

	[Fact]
	public void ContextMenuRules_DeletedCheckedOutOrLocked_DisablesMutatingActions()
	{
		SearchRow remote = new() { Id = 17, Name = "Shaft.sldprt", Directory = @"root\Shafts" };
		SearchRow[] single = [ remote ];

		// Checked-out-to-me results keep Undo Checkout and Open enabled while disabling Checkout submenu.
		Assert.False( SearchPolicy.CanCheckout( single, false, false, resultsAreCheckedOutMe: true, isOperationLocked: false ) );
		Assert.False( SearchPolicy.CanCheckoutSubmenu( single, false, false, resultsAreCheckedOutMe: true, isOperationLocked: false ) );
		Assert.True( SearchPolicy.CanUndoCheckout( single, false, false, isOperationLocked: false ) );
		Assert.True( SearchPolicy.CanOpen( single, false, isOperationLocked: false ) );

		// Deleted-remotely results disable Checkout, Undo Checkout, and Open, while keeping Locate enabled.
		Assert.True( SearchPolicy.CanLocateSelected( single, isOperationLocked: false ) );
		Assert.False( SearchPolicy.CanCheckout( single, false, resultsAreDeletedRemotely: true, false, isOperationLocked: false ) );
		Assert.False( SearchPolicy.CanUndoCheckout( single, false, resultsAreDeletedRemotely: true, isOperationLocked: false ) );
		Assert.False( SearchPolicy.CanOpen( single, resultsAreDeletedRemotely: true, isOperationLocked: false ) );

		// Local-only search results disable Checkout and Undo Checkout, keep Locate and Open enabled.
		Assert.True( SearchPolicy.CanLocateSelected( single, isOperationLocked: false ) );
		Assert.False( SearchPolicy.CanCheckout( single, resultsAreLocalOnly: true, false, false, isOperationLocked: false ) );
		Assert.False( SearchPolicy.CanUndoCheckout( single, resultsAreLocalOnly: true, false, isOperationLocked: false ) );

		// Operation lock disables every context-menu action uniformly.
		Assert.False( SearchPolicy.CanLocateSelected( single, isOperationLocked: true ) );
		Assert.False( SearchPolicy.CanCheckout( single, false, false, false, isOperationLocked: true ) );
		Assert.False( SearchPolicy.CanCheckoutSubmenu( single, false, false, false, isOperationLocked: true ) );
		Assert.False( SearchPolicy.CanUndoCheckout( single, false, false, isOperationLocked: true ) );
		Assert.False( SearchPolicy.CanOpen( single, false, isOperationLocked: true ) );
	}

	[Fact]
	public void EntrySelectionRules_StaleAnchorAndNullSelectionItems_AreHandledSafely()
	{
		SearchRow rowA = new() { Id = 1, Name = "A.sldprt", Directory = @"root\A" };
		SearchRow rowB = new() { Id = 2, Name = "B.sldprt", Directory = @"root\B" };
		SearchRow rowC = new() { Id = 3, Name = "C.sldprt", Directory = @"root\C" };
		List<object> items = [ rowA, rowB, rowC ];

		// Stale anchor index past the end of Items after a search Reset must fall back to clickedIndex.
		(List<object> shifted, int nextAnchor) = EntrySelectionRules.ComputeExtendedSelection(
			items,
			currentSelected: [ rowA ],
			anchorIndex: 99,
			clickedIndex: 1,
			clickedItem: rowB,
			ctrl: false,
			shift: true );
		Assert.Equal( [ rowB ], shifted );
		Assert.Equal( 1, nextAnchor );

		// SelectionMatches must distinguish null vs non-null entries cleanly without throwing.
		Assert.True( EntrySelectionRules.SelectionMatches( [ null! ], [ null! ] ) );
		Assert.False( EntrySelectionRules.SelectionMatches( [ rowA ], [ null! ] ) );
		Assert.False( EntrySelectionRules.SelectionMatches( [ null!, rowA ], [ rowA, rowB ] ) );
		Assert.True( EntrySelectionRules.SelectionMatches( [ rowB, rowA ], [ rowA, rowB ] ) );
	}

	[Fact]
	public void EntrySelectionRules_RightClickSelectionReplacement_AndCtrlToggleStayDeterministic()
	{
		SearchRow rowA = new() { Id = 1, Name = "A.sldprt", Directory = @"root\A" };
		SearchRow rowB = new() { Id = 2, Name = "B.sldprt", Directory = @"root\B" };
		List<object> items = [ rowA, rowB ];

		(List<object> replaced, int anchor) = EntrySelectionRules.ComputeExtendedSelection(
			items,
			currentSelected: [ rowA ],
			anchorIndex: 0,
			clickedIndex: 1,
			clickedItem: rowB,
			ctrl: false,
			shift: false );
		Assert.Equal( [ rowB ], replaced );
		Assert.Equal( 1, anchor );

		// If the control itself just added rowB on pointer-down, Ctrl-click must keep it selected.
		(List<object> kept, bool changed, bool wasSelectedBefore) = EntrySelectionRules.ComputeToggleSelection(
			currentSelected: [ rowA, rowB ],
			item: rowB,
			wasJustAddedByControl: true );
		Assert.False( wasSelectedBefore );
		Assert.False( changed );
		Assert.Equal( [ rowA, rowB ], kept );
	}
}