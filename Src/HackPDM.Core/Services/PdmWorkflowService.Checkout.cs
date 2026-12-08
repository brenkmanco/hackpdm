using HackPDM.Core.Odoo;
using HackPDM.Core.Odoo.Models;
using HackPDM.Core.Ops;
using HackPDM.Core.Pdm;
using HackPDM.Core.Queries;

namespace HackPDM.Core.Services;

public sealed partial class PdmWorkflowService
{
	public Task CheckoutAsync( IReadOnlyList<int> entryIds, CancellationToken token )
		=> CheckoutAsync( entryIds, includeDependencies: false, token );

	public Task CheckoutAsync( IReadOnlyList<int> entryIds, bool includeDependencies = false, CancellationToken token = default )
		=> ChangeCheckoutAsync( entryIds, checkout: true, includeDependencies, revertLocalChanges: false, preExpandedIds: null, token );

	public Task CheckoutLatestAsync( IReadOnlyList<int> entryIds )
		=> CheckoutLatestAsync( entryIds, includeDependencies: false, CancellationToken.None );

	public Task CheckoutLatestAsync( IReadOnlyList<int> entryIds, CancellationToken token )
		=> CheckoutLatestAsync( entryIds, includeDependencies: false, token );

	public async Task CheckoutLatestAsync( IReadOnlyList<int> entryIds, bool includeDependencies, CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		if( !HasItemsOrThrowIfLocked( entryIds, "Checkout" ) )
			return;
		using IDisposable operationLease = _operationLock.AcquireOrThrow( "Checkout" );
		IReadOnlyList<int>? expanded = await GetLatestCoreAsync(
			entryIds,
			preExpandedIds: null,
			DownloadResumeKind.CheckoutLatest,
			checkoutEntryIds: entryIds,
			token ).ConfigureAwait( false );
		if( expanded is { Count: > 0 } )
		{
			await ChangeCheckoutAsync(
				entryIds,
				checkout: true,
				includeDependencies,
				revertLocalChanges: false,
				preExpandedIds: includeDependencies ? expanded : entryIds,
				token ).ConfigureAwait( false );
		}
	}

	public Task UnCheckoutAsync( IReadOnlyList<int> entryIds )
		=> UnCheckoutAsync( entryIds, includeDependencies: false, revertLocalChanges: false, CancellationToken.None );

	public Task UnCheckoutAsync( IReadOnlyList<int> entryIds, CancellationToken token )
		=> UnCheckoutAsync( entryIds, includeDependencies: false, revertLocalChanges: false, token );

	public Task UnCheckoutAsync( IReadOnlyList<int> entryIds, bool includeDependencies, bool revertLocalChanges = false, CancellationToken token = default )
		=> ChangeCheckoutAsync( entryIds, checkout: false, includeDependencies, revertLocalChanges, preExpandedIds: null, token );

	public async Task<CheckoutPlan> PlanCheckoutAsync(
		IReadOnlyList<int> entryIds,
		bool checkout,
		bool includeDependencies = false,
		CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		if( entryIds is null or { Count: 0 } )
			return new CheckoutPlan( [], [], [] );

		int[] selected = [ .. entryIds.Distinct() ];
		HashSet<int> selectedSet = [ .. selected ];
		IReadOnlyList<int> dependencyIds = includeDependencies
			? [ .. ( await QueryDependencies.ExpandWithDependenciesAsync( selected, Log, token ).ConfigureAwait( false ) ).Where( id => !selectedSet.Contains( id ) ) ]
			: [];

		if( checkout )
			return new CheckoutPlan( selected, dependencyIds, [] );

		int[] allIds = [ .. selected, .. dependencyIds ];
		int me = OdooDefaults.Instance.OdooId;
		Result<List<HpEntry>> entriesResult = await QueryDependencies.SearchEntriesByIdChunksAsync(
			allIds,
			OdooDomain.Where( nameof( HpEntry.checkout_user ), Operators.Equal, me ),
			new( Excluded: HeavyEntryFields ),
			token ).ConfigureAwait( false );
		if( !entriesResult.Ok || entriesResult.Value is not { Count: > 0 } entries )
			return new CheckoutPlan( selected, dependencyIds, [] );

		List<string> modifiedPaths = await OpCheckout.FindModifiedLocalPathsAsync( entries, token ).ConfigureAwait( false );
		return new CheckoutPlan( selected, dependencyIds, modifiedPaths );
	}

	private Task ChangeCheckoutAsync(
		IReadOnlyList<int> entryIds,
		bool checkout,
		bool includeDependencies,
		bool revertLocalChanges,
		IReadOnlyList<int>? preExpandedIds,
		CancellationToken externalToken )
	{
		externalToken.ThrowIfCancellationRequested();
		string opName = checkout ? "Checkout" : "Undo Checkout";
		if( !HasItemsOrThrowIfLocked( entryIds, opName ) )
			return Task.CompletedTask;

		string opTitle = checkout ? "Checkout Files" : "UnCheckout Files";
		return OpRunner.RunAsync(
			OpCheckout.Workflow,
			new OpCheckout.WorkflowRequest( entryIds, checkout, includeDependencies, revertLocalChanges, preExpandedIds, opTitle ),
			CreateOpContext(),
			new OpRunOptions(
				OperationName: opName,
				Caption: opTitle,
				SuspendWatcher: true,
				OnCancelledAsync: ext => ext.IsCancellationRequested
					? Task.CompletedTask
					: reporter.NotifyAsync( checkout ? "Cancelled Checkout" : "Cancelled UnCheckout" ) ),
			externalToken );
	}
}
