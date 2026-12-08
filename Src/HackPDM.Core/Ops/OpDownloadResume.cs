using System.Text.Json;
using System.Text.Json.Serialization;

using HackPDM.Core.Configuration;
using HackPDM.Core.Odoo;
using HackPDM.Core.Odoo.Models;
using HackPDM.Core.Pdm;

namespace HackPDM.Core.Ops;

/// <summary>Download workflow kinds eligible for checkpointed restart resume.</summary>
public static class DownloadResumeKind
{
	public const string GetLatest = nameof( GetLatest );
	public const string CheckoutLatest = nameof( CheckoutLatest );
	public const string DownloadVersions = nameof( DownloadVersions );
}

/// <summary>Persisted download progress snapshot allowing interrupted downloads to resume across restarts.</summary>
public sealed class DownloadResumeState
{
	public int SchemaVersion { get; set; } = 1;
	public string AccountKey { get; set; } = string.Empty;
	public string VaultPath { get; set; } = string.Empty;
	public string OperationKind { get; set; } = DownloadResumeKind.GetLatest;
	public string Label { get; set; } = string.Empty;
	public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
	public DateTimeOffset UpdatedUtc { get; set; } = DateTimeOffset.UtcNow;
	public int TotalCount { get; set; }
	public int CompletedCount { get; set; }
	public int SkippedCount { get; set; }
	public long DownloadedBytes { get; set; }
	public int[] RemainingVersionIds { get; set; } = [];
	public int[] CheckoutEntryIds { get; set; } = [];
	public int[] PendingEntryIds { get; set; } = [];

	[JsonIgnore]
	public bool HasRemainingWork => RemainingVersionIds.Length > 0 || PendingEntryIds.Length > 0;

	[JsonIgnore]
	public int RemainingCount => RemainingVersionIds.Length > 0 ? RemainingVersionIds.Length : PendingEntryIds.Length;

	public string FormatSummary()
	{
		string title = string.IsNullOrWhiteSpace( Label ) ? "Download" : Label;
		if( RemainingVersionIds.Length > 0 && TotalCount > 0 )
		{
			string bytesPart = DownloadedBytes > 0 ? $", {ByteSize.Format( DownloadedBytes )} downloaded" : string.Empty;
			return $"{title}: {CompletedCount}/{TotalCount} files ({RemainingVersionIds.Length} remaining{bytesPart})";
		}
		return RemainingVersionIds.Length > 0
			? $"{title}: {RemainingVersionIds.Length} file(s) remaining"
			: $"{title}: {PendingEntryIds.Length} entry(s) pending resolution";
	}

	internal DownloadResumeState Snapshot( int[] remaining )
	{
		DownloadResumeState copy = (DownloadResumeState)MemberwiseClone();
		copy.UpdatedUtc = DateTimeOffset.UtcNow;
		copy.RemainingVersionIds = remaining;
		return copy;
	}
}

[JsonSourceGenerationOptions( WriteIndented = false, PropertyNameCaseInsensitive = true )]
[JsonSerializable( typeof( DownloadResumeState ) )]
internal sealed partial class DownloadResumeJsonContext : JsonSerializerContext;

/// <summary>Atomically stores and clears the single active download resume checkpoint under local app data.</summary>
public sealed class OpDownloadResume( string? filePath = null )
{
	private readonly Lock _gate = new();

	public static OpDownloadResume Default { get; } = new();
	public string FilePath => filePath ?? Path.Combine( AppDataPaths.Data, "download-resume.json" );

	public static string BuildAccountKey( string? odooUrl, string? odooDb, string? odooUser, string? pwaPath )
		=> $"{odooUrl ?? ""}|{odooDb ?? ""}|{odooUser ?? ""}|{pwaPath ?? ""}";

	public static string CurrentAccountKey()
	{
		OdooConnectionSettings? conn = OdooDefaults.Instance?.Connection;
		return BuildAccountKey( conn?.OdooUrl, conn?.OdooDb, conn?.OdooUser, HackDefaults.Instance?.PwaPathAbsolute );
	}

	public static DownloadResumeState? GetStoredForCurrentAccount( OpDownloadResume? store = null )
		=> ( HackDefaults.Instance?.PersistDownloadResume ?? true )
			? ( store ?? Default ).LoadForAccount( CurrentAccountKey() ) : null;

	public DownloadResumeState? Load()
	{
		lock( _gate )
		{
			string path = FilePath;
			if( !File.Exists( path ) )
				return null;
			try
			{
				string json = File.ReadAllText( path );
				return string.IsNullOrWhiteSpace( json )
					? null : JsonSerializer.Deserialize( json, DownloadResumeJsonContext.Default.DownloadResumeState );
			}
			catch( Exception ex ) when(
				ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException )
			{
				HackLogger.Warn( nameof( OpDownloadResume ),
					$"Could not read saved download resume state '{path}': {ex.Message}", ex );
				return null;
			}
		}
	}

	public DownloadResumeState? LoadForAccount( string accountKey )
		=> !string.IsNullOrEmpty( accountKey ) && Load() is { HasRemainingWork: true } state
			&& string.Equals( state.AccountKey, accountKey, StringComparison.OrdinalIgnoreCase ) ? state : null;

	public void Save( DownloadResumeState state )
	{
		ArgumentNullException.ThrowIfNull( state );
		string json = JsonSerializer.Serialize( state, DownloadResumeJsonContext.Default.DownloadResumeState );
		lock( _gate )
			AtomicFileStore.WriteAtomic( FilePath, json );
	}

	public void Clear()
	{
		lock( _gate )
		{
			AtomicFileStore.TryDelete( FilePath );
			AtomicFileStore.TryDelete( FilePath + ".tmp" );
		}
	}
}

/// <summary>Maintains thread-safe in-memory progress and throttled atomic disk checkpoints during downloads.</summary>
internal sealed class DownloadCheckpointTracker
{
	private const long FlushIntervalMs = 2000;
	private const int FlushItemThreshold = 25;

	private readonly OpDownloadResume _store;
	private readonly Lock _gate = new();
	private readonly Lock _writeLock = new();
	private readonly DownloadResumeState _state;
	private readonly HashSet<int> _remainingVersionIds = [];
	private int _dirtyItems;
	private long _lastFlushTick = Environment.TickCount64;
	private long _latestStateSeq;
	private int _asyncFlushScheduled;
	private bool _cleared;

	public DownloadCheckpointTracker(
		OpDownloadResume store, string accountKey, string vaultPath, string operationKind, string label,
		IEnumerable<int>? pendingEntryIds = null, IEnumerable<int>? checkoutEntryIds = null,
		DownloadResumeState? existingState = null )
	{
		_store = store;
		_state = new()
		{
			AccountKey = accountKey,
			VaultPath = vaultPath,
			OperationKind = operationKind,
			Label = label,
			CreatedUtc = existingState?.CreatedUtc ?? DateTimeOffset.UtcNow,
			CheckoutEntryIds = PositiveIds( checkoutEntryIds ),
			PendingEntryIds = existingState is { RemainingVersionIds.Length: > 0 } ? [] : PositiveIds( pendingEntryIds ),
			TotalCount = existingState?.TotalCount ?? 0,
			CompletedCount = existingState?.CompletedCount ?? 0,
			SkippedCount = existingState?.SkippedCount ?? 0,
			DownloadedBytes = existingState?.DownloadedBytes ?? 0,
		};
		if( existingState is not null )
			ReplaceRemainingIdsLocked( existingState.RemainingVersionIds );
	}

	public void SetResolvedVersions( IReadOnlyList<HpVersion> toDownload, int totalCount, int skippedDelta )
	{
		lock( _gate )
		{
			if( _cleared )
				return;
			ReplaceRemainingIdsLocked( toDownload.Select( static v => v.id ?? 0 ) );
			_state.PendingEntryIds = [];
			if( _state.TotalCount <= 0 )
				_state.TotalCount = totalCount;
			_state.SkippedCount += skippedDelta;
			_state.CompletedCount = Math.Max( _state.CompletedCount, _state.TotalCount - _remainingVersionIds.Count );
			_dirtyItems++;
		}
		FlushSync();
	}

	public void MarkVersionCompleted( int versionId, long downloadedBytes )
	{
		if( versionId <= 0 )
			return;
		bool shouldFlush;
		lock( _gate )
		{
			if( _cleared )
				return;
			if( _remainingVersionIds.Remove( versionId ) )
				_state.CompletedCount++;
			if( downloadedBytes > 0 )
				_state.DownloadedBytes += downloadedBytes;
			long now = Environment.TickCount64;
			shouldFlush = ++_dirtyItems >= FlushItemThreshold || now - _lastFlushTick >= FlushIntervalMs;
			if( shouldFlush )
			{
				_dirtyItems = 0;
				_lastFlushTick = now;
			}
		}
		if( shouldFlush && Interlocked.CompareExchange( ref _asyncFlushScheduled, 1, 0 ) == 0 )
			_ = Task.Run( () => CaptureAndWrite( fromAsync: true ) );
	}

	public void SaveFailedOnly( IEnumerable<int> failedVersionIds )
	{
		lock( _gate )
		{
			_cleared = false;
			_state.PendingEntryIds = [];
			ReplaceRemainingIdsLocked( failedVersionIds );
			if( _state.TotalCount > 0 )
				_state.CompletedCount = Math.Max( 0, _state.TotalCount - _remainingVersionIds.Count );
		}
		if( HasWork() )
			FlushSync();
		else
			Clear();
	}

	public bool HasWork()
	{
		lock( _gate )
			return HasWorkLocked();
	}

	public void FlushSync() => CaptureAndWrite( fromAsync: false );

	public void Clear()
	{
		lock( _gate )
		{
			_cleared = true;
			_remainingVersionIds.Clear();
			_state.PendingEntryIds = [];
			_dirtyItems = 0;
			_latestStateSeq++;
		}
		lock( _writeLock )
			_store.Clear();
	}

	internal static int[] PositiveIds( IEnumerable<int>? ids )
		=> ids is null ? [] : [ .. ids.Where( static id => id > 0 ).Distinct() ];

	private bool HasWorkLocked()
		=> !_cleared && ( _remainingVersionIds.Count > 0 || _state.PendingEntryIds.Length > 0 );

	private void ReplaceRemainingIdsLocked( IEnumerable<int> ids )
	{
		_remainingVersionIds.Clear();
		foreach( int vid in ids )
		{
			if( vid > 0 )
				_remainingVersionIds.Add( vid );
		}
	}

	private void CaptureAndWrite( bool fromAsync )
	{
		DownloadResumeState? snapshot;
		long seq;
		try
		{
			lock( _gate )
			{
				if( fromAsync )
					Volatile.Write( ref _asyncFlushScheduled, 0 );
				else
				{
					_dirtyItems = 0;
					_lastFlushTick = Environment.TickCount64;
				}
				if( !HasWorkLocked() )
					return;
				snapshot = _state.Snapshot( [ .. _remainingVersionIds ] );
				seq = ++_latestStateSeq;
			}

			lock( _writeLock )
			{
				lock( _gate )
				{
					if( _cleared || seq < _latestStateSeq )
						return;
				}
				_store.Save( snapshot );
			}
		}
		catch( Exception ex )
		{
			if( fromAsync )
				Volatile.Write( ref _asyncFlushScheduled, 0 );
			HackLogger.Warn( nameof( OpDownloadResume ), $"Could not persist download checkpoint: {ex.Message}", ex );
		}
	}
}
