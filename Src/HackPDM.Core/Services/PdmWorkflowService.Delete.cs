using HackPDM.Core.Odoo;
using HackPDM.Core.Odoo.Models;
using HackPDM.Core.Pdm;

namespace HackPDM.Core.Services;

public sealed partial class PdmWorkflowService
{
	public Task LogicalDeleteAsync( IReadOnlyList<int> entryIds )
		=> LogicalDeleteAsync( entryIds, CancellationToken.None );

	public async Task LogicalDeleteAsync( IReadOnlyList<int> entryIds, CancellationToken externalToken )
	{
		externalToken.ThrowIfCancellationRequested();
		if( entryIds is null or { Count: < 1 } )
		{
			_operationLock.ThrowIfLockedByOther( "Delete" );
			return;
		}
		using IDisposable operationLease = AcquireOperationLock( "Delete" );

		CancellationTokenSource cancellation = reporter.BeginOperation();
		using CancellationTokenRegistration extReg = LinkExternalCancellation( externalToken, cancellation );
		try
		{
			HpEntry[]? entries = await HpEntry.GetRecordsByIdsAsync( entryIds, excludedFields: DeleteExcludedFields, token: cancellation.Token ).ConfigureAwait( false );
			bool completed = await AsyncHelper.AsyncRunner( () => DeleteOperations.SetDeletedAsync( entries, true, Log, cancellation.Token ), "Logically Delete Files", cancellation ).ConfigureAwait( false );
			if( !completed )
				externalToken.ThrowIfCancellationRequested();
		}
		catch( OperationCanceledException )
		{
			externalToken.ThrowIfCancellationRequested();
		}
		finally
		{
			reporter.Complete();
		}
	}

	public Task RestoreDeletedInDirectoryAsync( int directoryId, bool withSubdirectories = false )
		=> RestoreDeletedInDirectoryAsync( directoryId, withSubdirectories, CancellationToken.None );

	public async Task RestoreDeletedInDirectoryAsync( int directoryId, bool withSubdirectories, CancellationToken externalToken )
	{
		externalToken.ThrowIfCancellationRequested();
		using IDisposable operationLease = AcquireOperationLock( "Restore" );
		CancellationTokenSource cancellation = reporter.BeginOperation();
		using CancellationTokenRegistration extReg = LinkExternalCancellation( externalToken, cancellation );
		try
		{
			HpEntry[]? entries;
			if( withSubdirectories )
			{
				Result<IReadOnlyList<int>> idsResult = await HpDirectory.GetDirectoryEntryIDsAsync( directoryId, withSubEntries: true, withDeleted: true, token: cancellation.Token ).ConfigureAwait( false );
				if( !idsResult.Ok )
				{
					Log( StatusMessage.ERROR, $"Could not list the directory's entries: {idsResult.Error}" );
					return;
				}
				IReadOnlyList<int> ids = idsResult.ValueOr( [] );
				if( ids.Count == 0 )
					return;
				entries = await HpEntry.GetRecordsByIdsAsync(
					ids,
					searchFilters: OdooDomain.Where( nameof( HpEntry.deleted ), true ),
					excludedFields: DeleteExcludedFields,
					token: cancellation.Token ).ConfigureAwait( false );
			}
			else
			{
				entries = await HpEntry.GetRecordsByIdsAsync(
					null,
					searchFilters: OdooDomain.Where( nameof( HpEntry.deleted ), true ).And( nameof( HpEntry.dir_id ), directoryId ),
					excludedFields: DeleteExcludedFields,
					token: cancellation.Token ).ConfigureAwait( false );
			}

			if( entries is not { Length: > 0 } )
				return;

			bool completed = await AsyncHelper.AsyncRunner( () => DeleteOperations.SetDeletedAsync( entries, false, Log, cancellation.Token ), "Logically UnDelete Files", cancellation ).ConfigureAwait( false );
			if( !completed )
				externalToken.ThrowIfCancellationRequested();
		}
		catch( OperationCanceledException )
		{
			externalToken.ThrowIfCancellationRequested();
		}
		finally
		{
			reporter.Complete();
		}
	}

	public Task<bool> IsCurrentUserPdmAdminAsync()
		=> IsCurrentUserPdmAdminAsync( CancellationToken.None );

	public async Task<bool> IsCurrentUserPdmAdminAsync( CancellationToken token )
	{
		token.ThrowIfCancellationRequested();
		Result<bool> result = await OdooRpc.ExecuteAsync<bool>( "res.users", "has_group", [ "hackpdm.group_pdm_admin" ], token: token ).ConfigureAwait( false );
		return result.ValueOr( false );
	}

	public Task<bool> PermanentDeleteAsync( IReadOnlyList<int> entryIds )
		=> PermanentDeleteAsync( entryIds, CancellationToken.None );

	public async Task<bool> PermanentDeleteAsync( IReadOnlyList<int> entryIds, CancellationToken externalToken )
	{
		externalToken.ThrowIfCancellationRequested();
		if( entryIds is null or { Count: < 1 } )
		{
			_operationLock.ThrowIfLockedByOther( "Permanent Delete" );
			return false;
		}
		using IDisposable operationLease = AcquireOperationLock( "Permanent Delete" );
		bool deleted = false;
		CancellationTokenSource cancellation = reporter.BeginOperation();
		using CancellationTokenRegistration extReg = LinkExternalCancellation( externalToken, cancellation );
		try
		{
			bool completed = await AsyncHelper.AsyncRunner( async () =>
			{
				deleted = await DeleteOperations.PermanentDeleteEntry( entryIds, Log, cancellation.Token ).ConfigureAwait( false );
				if( deleted )
					Log( StatusMessage.SUCCESS, "Completed permanent delete" );
			}, "Permanently Delete Files", cancellation ).ConfigureAwait( false );
			if( !completed )
				externalToken.ThrowIfCancellationRequested();
			return deleted;
		}
		catch( OperationCanceledException )
		{
			externalToken.ThrowIfCancellationRequested();
			return false;
		}
		finally
		{
			reporter.Complete();
		}
	}
}
