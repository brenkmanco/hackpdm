using HackPDM.Core.Configuration;

namespace HackPDM.Core.Odoo.Models;

public sealed class HpPDMCommit : HpRecord<HpPDMCommit>, IOdooModel<HpPDMCommit>
{
	public static string ModelName => "hp.pdm.commit";
	public static string[] AllFields { get; } =
	[
		nameof( name ), nameof( committed_at ), nameof( commit_finished_at ),
		nameof( committed ), nameof( errored ), nameof( message_exception ),
		nameof( commit_summary ), nameof( node_by ), nameof( staged_ids ),
	];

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

	public override bool TrySetField( string field, object? value )
	{
		switch( field )
		{
			case nameof( name ): name = OdooValues.ReadString( value ); return true;
			case nameof( committed_at ): committed_at = OdooValues.ReadDateTime( value ); return true;
			case nameof( commit_finished_at ): commit_finished_at = OdooValues.ReadDateTime( value ); return true;
			case nameof( committed ): committed = OdooValues.ReadBool( value ); return true;
			case nameof( errored ): errored = OdooValues.ReadBool( value ); return true;
			case nameof( message_exception ): message_exception = OdooValues.ReadString( value ); return true;
			case nameof( commit_summary ): commit_summary = OdooValues.ReadString( value ); return true;
			case nameof( node_by ): node_by = OdooValues.ReadMany2One( value ); return true;
			case nameof( staged_ids ): staged_ids = OdooValues.ReadOne2Many( value ); return true;
			default: return false;
		}
	}

	public override Dictionary<string, object?> ToOdoo() => new()
	{
		[ nameof( name ) ] = name,
		[ nameof( committed_at ) ] = OdooValues.OutDateTime( committed_at ),
		[ nameof( commit_finished_at ) ] = OdooValues.OutDateTime( commit_finished_at ),
		[ nameof( committed ) ] = OdooValues.OutBool( committed ),
		[ nameof( errored ) ] = OdooValues.OutBool( errored ),
		[ nameof( message_exception ) ] = message_exception,
		[ nameof( commit_summary ) ] = commit_summary,
		[ nameof( node_by ) ] = node_by?.id,
		[ nameof( staged_ids ) ] = OdooValues.OutX2Many( staged_ids ),
	};

	public async Task<(bool Committed, string? Error)> ServerCommit( CancellationToken token = default )
	{
		Result<IReadOnlyList<OdooRow>> response = await OdooRpc.ExecuteAsync<IReadOnlyList<OdooRow>>(
			ModelName,
			"start_commit",
			[ id ],
			CommitTimeoutMs,
			token ).ConfigureAwait( false );
		if( response.Ok )
			return ApplyServerRow( response.Value );
		return await ResolveAfterFailedStartAsync( response.Error, token ).ConfigureAwait( false );
	}

	/// <summary>Delays between checks of a commit whose <c>start_commit</c> call failed in transit.</summary>
	internal static int[] OutcomeRetryDelaysMs { get; set; } = [ 2_000, 5_000, 10_000 ];

	/// <summary>
	/// A failed <c>start_commit</c> call does not mean a failed commit (audit S6-02): Odoo keeps running a
	/// request after the client gives up on it, and the request may also never have arrived. Read the
	/// commit's state, and while it is still undecided call <c>start_commit</c> again. The server skips a
	/// commit that is already committed (or failed and cleared), and a retry racing the first request
	/// waits for its row lock, so the retry is safe and returns the real outcome.
	/// </summary>
	private async Task<(bool Committed, string? Error)> ResolveAfterFailedStartAsync( string? firstError, CancellationToken token )
	{
		HackLogger.Warn( nameof( HpPDMCommit ), $"start_commit for commit {id} failed ({firstError}); checking its outcome on the server" );
		string? lastError = firstError;
		foreach( int delayMs in OutcomeRetryDelaysMs )
		{
			if( await ReadOutcomeAsync( token ).ConfigureAwait( false ) is { } decided )
				return decided;
			await Task.Delay( delayMs, token ).ConfigureAwait( false );
			Result<IReadOnlyList<OdooRow>> retry = await OdooRpc.ExecuteAsync<IReadOnlyList<OdooRow>>(
				ModelName, "start_commit", [ id ], CommitTimeoutMs, token ).ConfigureAwait( false );
			if( retry.Ok )
				return ApplyServerRow( retry.Value );
			lastError = retry.Error;
		}
		if( await ReadOutcomeAsync( token ).ConfigureAwait( false ) is { } final )
			return final;
		return ( false, $"{lastError ?? "no response from the server"}. The server may still finish this commit; refresh before committing again." );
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
		if( state.Value is not [ var row, .. ] )
			return null;
		if( row.Bool( nameof( committed ) ) || row.Bool( nameof( errored ) ) )
			return ApplyServerRow( state.Value );
		return null;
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
