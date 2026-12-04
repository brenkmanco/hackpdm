using System.Collections.Specialized;
using System.Diagnostics;

using HackPDM.Status;

namespace HackPDM.Tests.Client;

public sealed class M4_2StatusLogicTests
{
	[Fact]
	public void LogDrainBuffer_PreservesOrderAndCoalescesProcessingBurstWithinCap()
	{
		var buffer = new LogDrainBuffer();
		buffer.Enqueue( new BasicStatusMessage { Status = StatusMessage.INFO, Message = "Start" }, historyLength: 200 );
		for( int i = 0; i < 40; i++ )
		{
			buffer.Enqueue( new BasicStatusMessage { Status = StatusMessage.PROCESSING, Message = $"File {i}" }, historyLength: 200 );
		}
		buffer.Enqueue( new BasicStatusMessage { Status = StatusMessage.SUCCESS, Message = "DoneFile" }, historyLength: 200 );
		buffer.Enqueue( new BasicStatusMessage { Status = StatusMessage.WARNING, Message = "MinorWarn" }, historyLength: 200 );
		buffer.Enqueue( new BasicStatusMessage { Status = StatusMessage.ERROR, Message = "BadErr" }, historyLength: 200 );

		Assert.True( buffer.Drain( string.Empty, out LogDrainBatch batch ) );
		Assert.True( batch.Status.Count <= LogDrainBuffer.IncrementalBatchCap );
		Assert.Contains( batch.Status, m => m.Message == "DoneFile" && m.Status == StatusMessage.SUCCESS );
		Assert.Equal( "DoneFile", batch.LatestProcessingMessage );
		Assert.Single( batch.Info );
		Assert.Single( batch.Warnings );
		Assert.Single( batch.ErrorsOnly );
		Assert.Equal( 2, batch.Error.Count );
		Assert.False( buffer.HasPending );
	}

	[Fact]
	public void TransferProgressModel_ResetsStaleStateOnNewOpAndAvoids100PercentOnCancelOrError()
	{
		long nowTick = 0;
		var model = new TransferProgressModel( () => nowTick, Stopwatch.Frequency );

		// Operation 1 completes 5/5 -> reaches 100%
		var (changed1, _) = model.SetInProcess( true, token: 1 );
		Assert.True( changed1 );
		model.ResetProgress( 5, expectedToken: 1 );
		Assert.Equal( 5, model.CaptureSnapshot().MaxCount );
		Assert.True( model.Advance( 3, 0, expectedToken: 1 ) );
		var (applied1, _, _, _) = model.CompleteProgress( expectedToken: 1 );
		Assert.True( applied1 );
		Assert.Equal( 5, model.CaptureSnapshot().TotalProcessed );
		Assert.Equal( OperationOutcome.Succeeded, model.LastOutcome );

		// Operation 2 starts with indeterminate progress -> stale counters reset (S3-09)
		var (changed2, _) = model.SetInProcess( true, token: 2 );
		Assert.True( changed2 );
		var snap2 = model.CaptureSnapshot();
		Assert.Equal( 0, snap2.MaxCount );
		Assert.Equal( 0, snap2.TotalProcessed );
		Assert.Equal( OperationOutcome.None, snap2.LastOutcome );

		// Operation 2 cancelled halfway must NOT snap to 100% (S3-09)
		model.ResetProgress( 10, expectedToken: 2 );
		Assert.Equal( 10, model.CaptureSnapshot().MaxCount );
		Assert.True( model.Advance( 4, 0, expectedToken: 2 ) );
		model.CompleteProgress( expectedToken: 2, wasCancelled: true );
		var snapCancelled = model.CaptureSnapshot();
		Assert.Equal( 4, snapCancelled.TotalProcessed );
		Assert.Equal( 10, snapCancelled.MaxCount );
		Assert.Equal( OperationOutcome.Cancelled, snapCancelled.LastOutcome );

		// Operation 3 with error logged does NOT snap to 100%
		model.SetInProcess( true, token: 3 );
		model.ResetProgress( 8, expectedToken: 3 );
		model.Advance( 2, 0, expectedToken: 3 );
		model.RecordLogOutcome( StatusMessage.ERROR );
		model.CompleteProgress( expectedToken: 3 );
		var snapErr = model.CaptureSnapshot();
		Assert.Equal( 2, snapErr.TotalProcessed );
		Assert.Equal( OperationOutcome.Failed, snapErr.LastOutcome );
	}

	[Fact]
	public void TransferProgressModel_RejectsStaleTokenUpdatesAndEnforcesMultiPhaseAutoClose()
	{
		var model = new TransferProgressModel();
		model.BeginOuterScope();
		model.SetInProcess( true, token: 10 );
		model.ResetProgress( 6, expectedToken: 10 );

		// Stale token 9 updates ignored (S3-20)
		Assert.False( model.ResetProgress( 99, expectedToken: 9 ) );
		Assert.False( model.Advance( 5, 0, expectedToken: 9 ) );
		Assert.False( model.AddDownloadedBytes( 4096, allowTimer: false, expectedToken: 9 ).Accepted );

		// Phase 1 completes with a warning, then Phase 2 runs inside same outer scope (S3-08)
		model.RecordLogOutcome( StatusMessage.WARNING );
		model.CompleteProgress( expectedToken: 10 );
		Assert.False( model.CanAutoClose( autoCloseEnabled: true ) );

		model.SetInProcess( true, token: 11 );
		model.ResetProgress( 2, expectedToken: 11 );
		model.CompleteProgress( expectedToken: 11 );
		// Outer scope still active? Wait: warning from phase 1 inside same outer scope persists!
		Assert.False( model.CanAutoClose( autoCloseEnabled: true ) );

		model.EndOuterScope();
		Assert.False( model.CanAutoClose( autoCloseEnabled: true ) );

		// Clean single-phase outer scope can auto-close when enabled
		model.BeginOuterScope();
		model.SetInProcess( true, token: 12 );
		model.ResetProgress( 1, expectedToken: 12 );
		model.CompleteProgress( expectedToken: 12 );
		Assert.False( model.CanAutoClose( autoCloseEnabled: true ) ); // outer scope still open
		Assert.True( model.EndOuterScope() );
		Assert.True( model.CanAutoClose( autoCloseEnabled: true ) );
		Assert.False( model.CanAutoClose( autoCloseEnabled: false ) );
	}

	[Fact]
	public void TransferProgressModel_ComputesEtaAndFormatsUiState()
	{
		long freq = 1000;
		long tick = 1000;
		var model = new TransferProgressModel( () => tick, freq );
		model.SetInProcess( true, token: 1 );
		model.ResetProgress( 10, expectedToken: 1 );

		tick = 2000;
		model.Advance( 5, 0, expectedToken: 1 );
		var snap = model.CaptureSnapshot();
		var ui = TransferProgressModel.BuildUiState( in snap, statusCount: 3 );

		Assert.True( ui.IsInProcess );
		Assert.False( ui.IsIndeterminate );
		Assert.Equal( "5/10 (50%)", ui.CompactProgressText );
		Assert.Equal( "ETA 1s", ui.EtaText );
		Assert.Equal( "Processing 5/10", ui.ProcessingSummaryText );
	}

	[Fact]
	public void TransferProgressModel_RejectsStaleSetInProcessFalseAndCompletesOverlappingOpsOutOfOrder()
	{
		var model = new TransferProgressModel();

		// Probe 1A.13: SetInProcess(false, staleToken) must NOT clear an active token
		model.SetInProcess( true, token: 1 );
		model.CompleteProgress( expectedToken: 1 );
		model.SetInProcess( true, token: 2 );
		var (staleCleared, _) = model.SetInProcess( false, token: 1 );
		Assert.False( staleCleared );
		Assert.True( model.IsInProcess );
		Assert.Equal( 2, model.ActiveToken );

		// Unknown token is also rejected
		var (unknownCleared, _) = model.SetInProcess( false, token: 999 );
		Assert.False( unknownCleared );
		Assert.True( model.IsInProcess );
		Assert.Equal( 2, model.ActiveToken );
		model.CompleteProgress( expectedToken: 2 );
		Assert.False( model.IsInProcess );

		// Probe 1A.14a: op1 starts, op2 overlaps, op1 finishes first, then op2 finishes
		model.SetInProcess( true, token: 10 );
		model.SetInProcess( true, token: 20 );
		Assert.Equal( 20, model.ActiveToken );

		var (appliedOp1, wasInProcess1, completed1, _) = model.CompleteProgress( expectedToken: 10 );
		Assert.True( appliedOp1 );
		Assert.True( wasInProcess1 );
		Assert.Equal( 10, completed1 );
		Assert.True( model.IsInProcess );
		Assert.False( model.IsStillCompleted( 10 ) );
		Assert.Equal( 20, model.ActiveToken );

		// Duplicate completion of op1 is rejected
		Assert.False( model.CompleteProgress( expectedToken: 10 ).Applied );

		var (appliedOp2, wasInProcess2, completed2, _) = model.CompleteProgress( expectedToken: 20 );
		Assert.True( appliedOp2 );
		Assert.True( wasInProcess2 );
		Assert.Equal( 20, completed2 );
		Assert.False( model.IsInProcess );
		Assert.True( model.IsStillCompleted( 20 ) );

		// Probe 1A.14b: op1 starts, op2 overlaps, op2 finishes first -> op1 promoted and completes cleanly
		model.SetInProcess( true, token: 30 );
		model.ResetProgress( 4, expectedToken: 30 );
		model.SetInProcess( true, token: 40 );
		var (applied40, _, _, _) = model.CompleteProgress( expectedToken: 40 );
		Assert.True( applied40 );
		Assert.True( model.IsInProcess );
		Assert.Equal( 30, model.ActiveToken );
		Assert.True( model.Advance( 2, 0, expectedToken: 30 ) );

		var (applied30, _, _, _) = model.CompleteProgress( expectedToken: 30 );
		Assert.True( applied30 );
		Assert.False( model.IsInProcess );
		Assert.True( model.IsStillCompleted( 30 ) );

		// Overlapping SetInProcess(false, op1) keeps op2 active until op2 clears
		model.SetInProcess( true, token: 50 );
		model.SetInProcess( true, token: 60 );
		Assert.False( model.SetInProcess( false, token: 50 ).Changed );
		Assert.True( model.IsInProcess );
		Assert.Equal( 60, model.ActiveToken );
		Assert.True( model.TryClearInProcess( 60 ).Changed );
		Assert.False( model.IsInProcess );
	}

	[Fact]
	public void LogDrainBuffer_PreservesFoundDuringBurstAndCapsNonTransientStatusToIncrementalLimit()
	{
		// Probe 1D.8b: StatusMessage.FOUND is priority (goes to Info) and must not be evicted by PROCESSING burst
		var burstBuffer = new LogDrainBuffer();
		burstBuffer.Enqueue( new BasicStatusMessage { Status = StatusMessage.FOUND, Message = "42 entries" }, historyLength: 10 );
		for( int i = 0; i < 100; i++ )
			burstBuffer.Enqueue( new BasicStatusMessage { Status = StatusMessage.PROCESSING, Message = $"Item {i}" }, historyLength: 10 );

		Assert.True( burstBuffer.Drain( string.Empty, out LogDrainBatch foundBatch ) );
		Assert.Single( foundBatch.Info );
		Assert.Equal( StatusMessage.FOUND, foundBatch.Info[ 0 ].Status );
		Assert.Equal( "42 entries", foundBatch.Info[ 0 ].Message );
		Assert.True( foundBatch.Status.Count <= LogDrainBuffer.IncrementalBatchCap );

		// Probe 1D.8: 15 SUCCESS + 50 PROCESSING must drain in <= 10 chunks without losing SUCCESS or triggering RingBuffer Reset
		var buffer = new LogDrainBuffer();
		for( int i = 0; i < 15; i++ )
			buffer.Enqueue( new BasicStatusMessage { Status = StatusMessage.SUCCESS, Message = $"Ok {i}" }, historyLength: 200 );
		for( int i = 0; i < 50; i++ )
			buffer.Enqueue( new BasicStatusMessage { Status = StatusMessage.PROCESSING, Message = $"Proc {i}" }, historyLength: 200 );

		var ring = new ObservableRingBuffer<BasicStatusMessage>( 200, newestFirst: true );
		int resetCount = 0;
		ring.CollectionChanged += ( _, e ) =>
		{
			if( e.Action == NotifyCollectionChangedAction.Reset )
				resetCount++;
		};

		var emittedSuccess = new List<string>();
		int drainCount = 0;
		string latest = string.Empty;
		while( buffer.Drain( latest, out LogDrainBatch batch ) )
		{
			drainCount++;
			latest = batch.LatestProcessingMessage;
			Assert.True( batch.Status.Count <= LogDrainBuffer.IncrementalBatchCap );
			ring.AddRange( batch.Status );
			foreach( var item in batch.Status )
			{
				if( item.Status == StatusMessage.SUCCESS && item.Message is not null )
					emittedSuccess.Add( item.Message );
			}
		}

		Assert.False( buffer.HasPending );
		Assert.Equal( 2, drainCount );
		Assert.Equal( 0, resetCount );
		Assert.Equal( 15, emittedSuccess.Count );
		for( int i = 0; i < 15; i++ )
			Assert.Equal( $"Ok {i}", emittedSuccess[ i ] );
	}
}
