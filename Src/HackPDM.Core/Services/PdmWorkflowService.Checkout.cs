using HackPDM.Core.Odoo;
using HackPDM.Core.Odoo.Models;
using HackPDM.Core.Pdm;

namespace HackPDM.Core.Services;

public sealed partial class PdmWorkflowService
{
	public Task CheckoutAsync( IReadOnlyList<int> entryIds )
		=> CheckoutAsync( entryIds, includeDependencies: false, CancellationToken.None );

	public Task CheckoutAsync( IReadOnlyList<int> entryIds, CancellationToken token )
		=> CheckoutAsync( entryIds, includeDependencies: false, token );

	public Task CheckoutAsync( IReadOnlyList<int> entryIds, bool includeDependencies, CancellationToken token = default )
		=> ChangeCheckoutAsync( entryIds, checkout: true, includeDependencies, revertLocalChanges: false, preExpandedIds: null, token );

	public Task CheckoutLatestAsync( IReadOnlyList<int> entryIds )
		=> CheckoutLatestAsync( entryIds, includeDependencies: false, CancellationToken.None );

	public Task CheckoutLatestAsync( IReadOnlyList<int> entryIds, CancellationToken token )
		=> CheckoutLatestAsync( entryIds, includeDependencies: false, token );

	public async Task CheckoutLatestAsync( IReadOnlyList<int> entryIds, bool includeDependencies, CancellationToken token = default )
	{
		token.ThrowIfCancellationRequested();
		if( entryIds is null or { Count: < 1 } )
		{
			_operationLock.ThrowIfLockedByOther( "Checkout" );
			return;
		}
		using IDisposable operationLease = AcquireOperationLock( "Checkout" );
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
			? [ .. ( await PdmDependencyQueries.ExpandWithDependenciesAsync( selected, Log, token ).ConfigureAwait( false ) ).Where( id => !selectedSet.Contains( id ) ) ]
			: [];

		if( checkout )
			return new CheckoutPlan( selected, dependencyIds, [] );

		int[] allIds = [ .. selected, .. dependencyIds ];
		int me = OdooDefaults.Instance.OdooId;
		Result<List<HpEntry>> entriesResult = await PdmDependencyQueries.SearchEntriesByIdChunksAsync(
			allIds,
			OdooDomain.Where( nameof( HpEntry.checkout_user ), Operators.Equal, me ),
			new( Excluded: HeavyEntryFields ),
			token ).ConfigureAwait( false );
		if( !entriesResult.Ok || entriesResult.Value is not { Count: > 0 } entries )
			return new CheckoutPlan( selected, dependencyIds, [] );

		List<int> versionIds = [];
		List<(HpEntry Entry, string LocalPath, int VersionId)> candidates = [];
		foreach( HpEntry entry in entries )
		{
			if( entry.latest_version_id?.id is not int vid || vid <= 0 )
				continue;
			string? localPath = string.IsNullOrEmpty( entry.windows_complete_name ) ? null : PwaPaths.ToAbsolute( entry.windows_complete_name );
			if( localPath is not null && File.Exists( localPath ) )
			{
				versionIds.Add( vid );
				candidates.Add( ( entry, localPath, vid ) );
			}
		}

		List<string> modifiedPaths = [];
		if( versionIds.Count > 0 )
		{
			HpVersion[] versions = await PdmDependencyQueries.FetchVersionsByIdsChunkedAsync(
				versionIds,
				[ nameof( HpVersion.id ), nameof( HpVersion.checksum ), nameof( HpVersion.file_size ) ],
				pause: null,
				token ).ConfigureAwait( false );
			Dictionary<int, HpVersion> byVid = new( versions.Length );
			foreach( HpVersion v in versions )
			{
				if( v.id is int vid and > 0 )
					byVid[ vid ] = v;
			}
			foreach( var (_, localPath, vid) in candidates )
			{
				if( byVid.TryGetValue( vid, out HpVersion? ver )
					&& DownloadOperations.ExpectedChecksum( ver ) is { } expected
					&& Checksums.OfFile( localPath ) is { } actual
					&& !string.Equals( actual, expected, StringComparison.OrdinalIgnoreCase ) )
				{
					modifiedPaths.Add( localPath );
				}
			}
		}

		return new CheckoutPlan( selected, dependencyIds, modifiedPaths );
	}

	private async Task ChangeCheckoutAsync(
		IReadOnlyList<int> entryIds,
		bool checkout,
		bool includeDependencies,
		bool revertLocalChanges,
		IReadOnlyList<int>? preExpandedIds,
		CancellationToken externalToken )
	{
		externalToken.ThrowIfCancellationRequested();
		string opName = checkout ? "Checkout" : "Undo Checkout";
		if( entryIds is null or { Count: < 1 } )
		{
			_operationLock.ThrowIfLockedByOther( opName );
			return;
		}
		using IDisposable operationLease = AcquireOperationLock( opName );

		string opTitle = checkout ? "Checkout Files" : "UnCheckout Files";
		CancellationTokenSource cancellation = reporter.BeginOperation();
		using CancellationTokenRegistration extReg = LinkExternalCancellation( externalToken, cancellation );
		using IDisposable? watcherPause = localFiles?.Suspend();
		try
		{
			int me = OdooDefaults.Instance.OdooId;
			bool completed = await AsyncHelper.AsyncRunner( async () =>
			{
				IReadOnlyList<int> ids = preExpandedIds
					?? ( includeDependencies
						? await PdmDependencyQueries.ExpandWithDependenciesAsync( entryIds, Log, cancellation.Token ).ConfigureAwait( false )
						: entryIds );
				Result<List<HpEntry>> entriesResult = await PdmDependencyQueries.SearchEntriesByIdChunksAsync(
					ids,
					checkout ? null : OdooDomain.Where( nameof( HpEntry.checkout_user ), Operators.Equal, me ),
					new( Excluded: HeavyEntryFields ),
					cancellation.Token ).ConfigureAwait( false );
				if( !entriesResult.Ok )
				{
					string message = $"Could not fetch entries to {( checkout ? "check out" : "undo check out of" )}: {entriesResult.Error}";
					Log( StatusMessage.ERROR, message );
					await reporter.NotifyAsync( message, opTitle ).ConfigureAwait( false );
					return;
				}

				if( !checkout )
				{
					Result<List<HpEntry>> othersResult = await PdmDependencyQueries.SearchEntriesByIdChunksAsync(
						ids,
						OdooDomain.Where( nameof( HpEntry.checkout_user ), Operators.NotEqual, me ).And( nameof( HpEntry.checkout_user ), Operators.NotEqual, false ),
						FieldSelection.Only( nameof( HpEntry.id ), nameof( HpEntry.name ), nameof( HpEntry.checkout_user ) ),
						cancellation.Token ).ConfigureAwait( false );
					if( !othersResult.Ok )
					{
						string message = $"Could not check who has entries checked out: {othersResult.Error}";
						Log( StatusMessage.ERROR, message );
						await reporter.NotifyAsync( message, opTitle ).ConfigureAwait( false );
						return;
					}
					foreach( HpEntry other in othersResult.Value! )
						Log( StatusMessage.ERROR, $"Cannot undo the check out of {other.name}: it is checked out to {other.checkout_user?.name ?? "another user"}" );
				}
				if( entriesResult.Value is not { Count: > 0 } entries )
					return;

				reporter.SetTotal( entries.Count );
				HpEntry[] entryArray = [ .. entries ];
				string completionNotice = "Completed!";
				if( checkout )
				{
					await CheckoutOperations.CheckOutEntriesAsync( entryArray, Log, OnCheckoutProgress, cancellation.Token ).ConfigureAwait( false );
				}
				else
				{
					UnCheckoutSummary uncheckoutSummary = await CheckoutOperations.UnCheckOutEntriesDetailedAsync(
						entryArray,
						me,
						Log,
						OnCheckoutProgress,
						verifyLocalChanges: true,
						revertLocalChanges: revertLocalChanges,
						token: cancellation.Token ).ConfigureAwait( false );
					if( uncheckoutSummary.KeptModifiedCount > 0 )
						completionNotice = $"Completed! ({uncheckoutSummary.KeptModifiedCount} file(s) with local edits kept writable.)";
				}
				reporter.Complete();
				await reporter.NotifyAsync( completionNotice ).ConfigureAwait( false );
			}, opTitle, cancellation ).ConfigureAwait( false );
			if( !completed )
			{
				if( !externalToken.IsCancellationRequested )
					await reporter.NotifyAsync( checkout ? "Cancelled Checkout" : "Cancelled UnCheckout" ).ConfigureAwait( false );
				externalToken.ThrowIfCancellationRequested();
			}
		}
		catch( OperationCanceledException )
		{
			if( !externalToken.IsCancellationRequested )
				await reporter.NotifyAsync( checkout ? "Cancelled Checkout" : "Cancelled UnCheckout" ).ConfigureAwait( false );
			externalToken.ThrowIfCancellationRequested();
		}
		finally
		{
			reporter.Complete();
		}
	}

	private void OnCheckoutProgress( int processed, int total )
		=> reporter.SetProcessed( processed );
}
