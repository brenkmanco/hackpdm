using HackPDM.Core.Configuration;

namespace HackPDM.Core.Odoo.Models;

public sealed class HpPDMCommit : HpRecord<HpPDMCommit>, IOdooModel<HpPDMCommit>
{
	public static string ModelName => "hp.pdm.commit";
	public static OdooFieldMap<HpPDMCommit> FieldMap { get; } = new(
		OdooField<HpPDMCommit>.String( nameof( name ), static ( r, v ) => r.name = v, static r => r.name ),
		OdooField<HpPDMCommit>.DateTime( nameof( committed_at ), static ( r, v ) => r.committed_at = v, static r => r.committed_at ),
		OdooField<HpPDMCommit>.DateTime( nameof( commit_finished_at ), static ( r, v ) => r.commit_finished_at = v, static r => r.commit_finished_at ),
		OdooField<HpPDMCommit>.Bool( nameof( committed ), static ( r, v ) => r.committed = v, static r => r.committed ),
		OdooField<HpPDMCommit>.Bool( nameof( errored ), static ( r, v ) => r.errored = v, static r => r.errored ),
		OdooField<HpPDMCommit>.String( nameof( message_exception ), static ( r, v ) => r.message_exception = v, static r => r.message_exception ),
		OdooField<HpPDMCommit>.String( nameof( commit_summary ), static ( r, v ) => r.commit_summary = v, static r => r.commit_summary ),
		OdooField<HpPDMCommit>.Many2One( nameof( node_by ), static ( r, v ) => r.node_by = v, static r => r.node_by ),
		OdooField<HpPDMCommit>.One2Many( nameof( staged_ids ), static ( r, v ) => r.staged_ids = v, static r => r.staged_ids ) );

	public static int CommitTimeoutMs { get; set; } = 15 * 60_000;

	public string? name { get; set; }
	public DateTime? committed_at { get; set; }
	public DateTime? commit_finished_at { get; set; }
	public bool? committed { get; set; }
	public bool? errored { get; set; }
	public string? message_exception { get; set; }
	public string? commit_summary { get; set; }
	public Many2One? node_by { get; set; }
	public One2Many? staged_ids { get; set; }

	public async Task<(bool Committed, string? Error)> ServerCommit( CancellationToken token = default )
	{
		(bool committed, string? error, _) = await this.ServerCommitDetailedAsync( token ).ConfigureAwait( false );
		return ( committed, error );
	}

	internal async Task<(bool Committed, string? Error, bool OutcomeUnknown)> ServerCommitDetailedAsync(
		CancellationToken token = default )
	{
		Result<IReadOnlyList<OdooRow>> response = await this.StartCommitRpcAsync( token ).ConfigureAwait( false );
		if( response.Ok ) {
			(bool committed, string? error) = this.ApplyServerRow( response.Value );
			return ( committed, error, false );
		}
		if( !response.IsTransportUnknown )
			return ( false, response.Error, false );
		return await this.ResolveAfterFailedStartAsync( response.Error, token ).ConfigureAwait( false );
	}

	private Task<Result<IReadOnlyList<OdooRow>>> StartCommitRpcAsync( CancellationToken token )
		=> OdooRpc.ExecuteAsync<IReadOnlyList<OdooRow>>( ModelName, "start_commit", [ this.id ], CommitTimeoutMs, token );

	/// <summary>Delays between checks of a commit whose <c>start_commit</c> call failed in transit.</summary>
	internal static int[] OutcomeRetryDelaysMs { get; set; } = [ 2_000, 5_000, 10_000 ];

	/// <summary>
	/// A failed <c>start_commit</c> call does not mean a failed commit (audit S6-02): Odoo keeps running a
	/// request after the client gives up on it, and the request may also never have arrived. Read the
	/// commit's state, and while it is still undecided call <c>start_commit</c> again. The server skips a
	/// commit that is already committed (or failed and cleared), and a retry racing the first request
	/// waits for its row lock, so the retry is safe and returns the real outcome.
	/// </summary>
	private async Task<(bool Committed, string? Error, bool OutcomeUnknown)> ResolveAfterFailedStartAsync(
		string? firstError, CancellationToken token )
	{
		HackLogger.Warn( nameof( HpPDMCommit ), $"start_commit for commit {this.id} failed ({firstError}); checking its outcome on the server" );
		string? lastError = firstError;
		foreach( int delayMs in OutcomeRetryDelaysMs ) {
			if( await this.ReadOutcomeAsync( token ).ConfigureAwait( false ) is { } decided )
				return ( decided.Committed, decided.Error, false );
			await Task.Delay( delayMs, token ).ConfigureAwait( false );
			Result<IReadOnlyList<OdooRow>> retry = await this.StartCommitRpcAsync( token ).ConfigureAwait( false );
			if( retry.Ok ) {
				(bool committed, string? error) = this.ApplyServerRow( retry.Value );
				return ( committed, error, false );
			}
			if( !retry.IsTransportUnknown )
				return ( false, retry.Error, false );
			lastError = retry.Error;
		}
		if( await this.ReadOutcomeAsync( token ).ConfigureAwait( false ) is { } finalOutcome )
			return ( finalOutcome.Committed, finalOutcome.Error, false );
		return ( false, $"{lastError ?? "no response from the server"}. The server may still finish this commit; refresh before committing again.", true );
	}

	/// <summary>The commit's outcome when the server has decided it (committed or errored), otherwise null.</summary>
	private async Task<(bool Committed, string? Error)?> ReadOutcomeAsync( CancellationToken token )
	{
		Result<IReadOnlyList<OdooRow>> state = await OdooRpc.ReadAsync(
			ModelName,
			[ id ?? 0 ],
			[ nameof( committed ), nameof( errored ), nameof( message_exception ) ],
			OdooRpc.LongTimeout,
			token ).ConfigureAwait( false );
		return state.Value is [ var row, .. ] && ( row.Bool( nameof( committed ) ) || row.Bool( nameof( errored ) ) )
			? ApplyServerRow( state.Value )
			: null;
	}

	private (bool Committed, string? Error) ApplyServerRow( IReadOnlyList<OdooRow>? rows )
	{
		if( rows is not [ var row, .. ] )
			return ( false, "the server did not complete the commit" );
		bool done = row.Bool( nameof( committed ) );
		committed = done;
		errored = row.Bool( nameof( errored ) );
		message_exception = row.Text( nameof( message_exception ) );
		return done ? ( true, null ) : ( false, message_exception ?? "the server did not complete the commit" );
	}

	public async Task<bool> ServerClear( CancellationToken token = default )
		=> ( await OdooRpc.ExecuteAsync<bool>( ModelName, "clear_commit", [ id ], OdooRpc.BulkTimeout, token ).ConfigureAwait( false ) ).ValueOr( false );
}