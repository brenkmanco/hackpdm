using HackPDM.Dialogs;

namespace HackPDM.Tests.Core;

public sealed class DialogTransitionRulesTests
{
	[Fact]
	public void PanelTransition_ShowDuringInFlightDetach_SupersedesAndPreventsDockRestore()
	{
		PanelTransitionState state = default;
		long detachGen = state.Next( PanelIntent.Detached );

		long showGen = state.Next( PanelIntent.Docked );

		Assert.True( showGen > detachGen );
		Assert.False( state.Owns( detachGen ) );
		Assert.True( state.Owns( showGen ) );
		Assert.Equal( PanelIntent.Docked, state.Intent );
		Assert.Equal(
			DetachCleanupAction.None,
			state.ResolveDetachCleanup( detachGen, completed: false, hasDetachedFromHome: true, wasDockedOpen: true, canOpen: true ) );
	}

	[Fact]
	public void PanelTransition_CloseThenShowDuringInFlightDetach_NeverRestoresOldDetach()
	{
		PanelTransitionState state = default;
		long detachGen = state.Next( PanelIntent.Detached );
		long closeGen = state.Next( PanelIntent.Closed );
		long showGen = state.Next( PanelIntent.Docked );

		Assert.True( showGen > closeGen && closeGen > detachGen );
		Assert.Equal( PanelIntent.Docked, state.Intent );
		Assert.Equal(
			DetachCleanupAction.None,
			state.ResolveDetachCleanup( detachGen, completed: false, hasDetachedFromHome: true, wasDockedOpen: true, canOpen: true ) );
	}

	[Fact]
	public void PanelTransition_SyncDetachDuringInFlightDetach_IsolatesNewGeneration()
	{
		PanelTransitionState state = default;
		long asyncDetachGen = state.Next( PanelIntent.Detached );
		long syncDetachGen = state.Next( PanelIntent.Detached );

		Assert.False( state.Owns( asyncDetachGen ) );
		Assert.True( state.Owns( syncDetachGen ) );
		Assert.Equal( PanelIntent.Detached, state.Intent );
		Assert.Equal(
			DetachCleanupAction.None,
			state.ResolveDetachCleanup( asyncDetachGen, completed: false, hasDetachedFromHome: true, wasDockedOpen: true, canOpen: true ) );
	}

	[Fact]
	public void PanelTransition_DockDuringInFlightDetach_PreventsDuplicateDockRestore()
	{
		PanelTransitionState state = default;
		long detachGen = state.Next( PanelIntent.Detached );
		long dockGen = state.Next( PanelIntent.Docked );

		Assert.False( state.Owns( detachGen ) );
		Assert.True( state.Owns( dockGen ) );
		Assert.Equal(
			DetachCleanupAction.None,
			state.ResolveDetachCleanup( detachGen, completed: false, hasDetachedFromHome: true, wasDockedOpen: true, canOpen: true ) );
	}

	[Fact]
	public void PanelTransition_OnClosedForCurrentOrPendingDuringDetach_SupersedesAndBlocksReDock()
	{
		PanelTransitionState state = default;
		long detachGen = state.Next( PanelIntent.Detached );

		bool handled = state.TryHandleWindowClosed( matchesCurrentOrPending: true, out long closedGen );

		Assert.True( handled );
		Assert.True( closedGen > detachGen );
		Assert.Equal( PanelIntent.Closed, state.Intent );
		Assert.Equal(
			DetachCleanupAction.None,
			state.ResolveDetachCleanup( detachGen, completed: false, hasDetachedFromHome: true, wasDockedOpen: true, canOpen: true ) );
	}

	[Fact]
	public void PanelTransition_StaleOnClosed_IsIgnoredWithoutChangingState()
	{
		PanelTransitionState state = default;
		long detachGen = state.Next( PanelIntent.Detached );

		bool handled = state.TryHandleWindowClosed( matchesCurrentOrPending: false, out long currentGen );

		Assert.False( handled );
		Assert.Equal( detachGen, currentGen );
		Assert.Equal( PanelIntent.Detached, state.Intent );
		Assert.True( state.Owns( detachGen ) );
	}

	[Fact]
	public void PanelTransition_TrySetIntent_OnlyUpdatesWhenGenerationIsCurrent()
	{
		PanelTransitionState state = default;
		long firstGen = state.Next( PanelIntent.Detached );
		long secondGen = state.Next( PanelIntent.Docked );

		Assert.False( state.TrySetIntent( firstGen, PanelIntent.Closed ) );
		Assert.Equal( PanelIntent.Docked, state.Intent );

		Assert.True( state.TrySetIntent( secondGen, PanelIntent.Closed ) );
		Assert.Equal( PanelIntent.Closed, state.Intent );
	}

	[Theory]
	[InlineData( true, true, true, true, nameof( DetachCleanupAction.None ) )]
	[InlineData( false, true, true, true, nameof( DetachCleanupAction.RestoreDocked ) )]
	[InlineData( false, false, true, true, nameof( DetachCleanupAction.ResetClosed ) )]
	[InlineData( false, true, false, true, nameof( DetachCleanupAction.ResetClosed ) )]
	[InlineData( false, true, true, false, nameof( DetachCleanupAction.ResetClosed ) )]
	public void ResolveDetachCleanup_ReturnsExpectedActionForOwningGeneration(
		bool completed,
		bool hasDetachedFromHome,
		bool wasDockedOpen,
		bool canOpen,
		string expectedName )
	{
		DetachCleanupAction expected = Enum.Parse<DetachCleanupAction>( expectedName );
		PanelTransitionState state = default;
		long gen = state.Next( PanelIntent.Detached );

		Assert.Equal(
			expected,
			state.ResolveDetachCleanup( gen, completed, hasDetachedFromHome, wasDockedOpen, canOpen ) );
	}

	[Theory]
	[InlineData( false, "StatusDialogView" )]
	[InlineData( true, "StatusDialogViewMinimal" )]
	public void ResolvePresetKey_SelectsPresetForMinimalMode( bool minimal, string expected )
		=> Assert.Equal( expected, DialogRules.ResolvePresetKey( minimal, "StatusDialogView", "StatusDialogViewMinimal" ) );
}
