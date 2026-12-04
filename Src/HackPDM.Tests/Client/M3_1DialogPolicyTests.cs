using HackPDM.Common;

namespace HackPDM.Tests.Client;

public sealed class M3_1DialogPolicyTests
{
	[Fact]
	public void FailClosedNativeResult_ReturnsCancel_AndIsNotApprovedForConfirm()
	{
		DialogResult fallback = DialogPolicy.FailClosedNativeResult();
		Assert.Equal( DialogResult.Cancel, fallback );
		Assert.False( DialogPolicy.IsConfirmResultApproved( fallback ) );
	}

	[Theory]
	[InlineData( DialogResult.Yes, true )]
	[InlineData( DialogResult.OK, true )]
	[InlineData( DialogResult.No, false )]
	[InlineData( DialogResult.Cancel, false )]
	[InlineData( DialogResult.Abort, false )]
	[InlineData( DialogResult.None, false )]
	public void IsConfirmResultApproved_HandlesAllDialogResults( DialogResult result, bool expected )
		=> Assert.Equal( expected, DialogPolicy.IsConfirmResultApproved( result ) );

	[Theory]
	[InlineData( false, false, false )]
	[InlineData( true, false, true )]
	[InlineData( false, true, true )]
	[InlineData( true, true, true )]
	public void ResolveToggleAction_ClosesDetachedOrDockedOpenPanels( bool isDetachedOpen, bool isDockedOpen, bool expectedClose )
		=> Assert.Equal(
			expectedClose ? PanelToggleAction.Close : PanelToggleAction.Show,
			DialogPolicy.ResolveToggleAction( isDetachedOpen, isDockedOpen ) );

	[Fact]
	public void ComputeDialogSize_AddsRoomForIcon_AndClampsHeightBounds()
	{
		var noIcon = DialogPolicy.ComputeDialogSize( "Short message", hasIcon: false );
		var withIcon = DialogPolicy.ComputeDialogSize( "Short message", hasIcon: true );
		Assert.True( withIcon.Width > noIcon.Width );
		Assert.InRange( noIcon.Height, 260, 480 );

		string hugeMessage = string.Join( '\n', Enumerable.Repeat( "Line of text", 40 ) );
		var clamped = DialogPolicy.ComputeDialogSize( hugeMessage, hasIcon: true );
		Assert.Equal( 616, clamped.Width );
		Assert.Equal( 480, clamped.Height );
	}
}
