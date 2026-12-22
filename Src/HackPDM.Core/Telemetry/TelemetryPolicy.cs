using System.Text;

namespace HackPDM.Core.Telemetry;

/// <summary>Pure policy resolution and formatting rules for client error/crash telemetry.</summary>
public static class TelemetryPolicy
{
	public const string TelemetryEnvVar = "HACKPDM_TELEMETRY";
	public const string ServerModeOff = "off";
	public const string ServerModeCrashesOnly = "crashes_only";
	public const string ServerModeErrors = "errors";

	public const int DefaultRetentionDays = 60;
	public const int MinRetentionDays = 1;
	public const int MaxRetentionDays = 3650;

	public const int DefaultMaxBundleMb = 50;
	public const int MinMaxBundleMb = 1;
	public const int MaxMaxBundleMb = 200;

	public static TelemetryMode ParseServerMode( string? raw )
	{
		if( string.IsNullOrWhiteSpace( raw ) ) {
			return TelemetryMode.Off;
		}

		return raw.Trim().ToLowerInvariant() switch {
			ServerModeCrashesOnly => TelemetryMode.CrashesOnly,
			ServerModeErrors => TelemetryMode.Errors,
			_ => TelemetryMode.Off,
		};
	}

	public static string ToServerString( TelemetryMode mode )
		=> mode switch {
			TelemetryMode.CrashesOnly => ServerModeCrashesOnly,
			TelemetryMode.Errors => ServerModeErrors,
			_ => ServerModeOff,
		};

	public static string ToServerString( TelemetryEventLevel level )
		=> level switch {
			TelemetryEventLevel.Critical => "critical",
			TelemetryEventLevel.Crash => "crash",
			_ => "error",
		};

	public static int ClampRetentionDays( int? raw )
		=> Math.Clamp( raw ?? DefaultRetentionDays, MinRetentionDays, MaxRetentionDays );

	public static int ClampMaxBundleMb( int? raw )
		=> Math.Clamp( raw ?? DefaultMaxBundleMb, MinMaxBundleMb, MaxMaxBundleMb );

	public static bool IsEnvDisabled( string? envValue )
	{
		if( string.IsNullOrWhiteSpace( envValue ) ) {
			return false;
		}

		return envValue.Trim().ToLowerInvariant() switch {
			"0" or "false" or "off" or "no" or "disabled" => true,
			_ => false,
		};
	}

	public static TelemetryMode ResolveEffectiveMode(
		TelemetryMode serverMode,
		LocalTelemetryPreference localPreference,
		bool envDisabled )
	{
		if( envDisabled || serverMode == TelemetryMode.Off || localPreference == LocalTelemetryPreference.Off ) {
			return TelemetryMode.Off;
		}

		if( localPreference == LocalTelemetryPreference.CrashesOnly || serverMode == TelemetryMode.CrashesOnly ) {
			return TelemetryMode.CrashesOnly;
		}

		return TelemetryMode.Errors;
	}

	public static bool ShouldCapture( TelemetryMode effectiveMode, TelemetryEventLevel level )
		=> effectiveMode switch {
			TelemetryMode.Errors => true,
			TelemetryMode.CrashesOnly => level == TelemetryEventLevel.Crash,
			_ => false,
		};

	public static string FormatPolicySummary( TelemetryRuntimeSnapshot snapshot )
	{
		StringBuilder sb = new();
		sb.Append( "Effective: " ).Append( FormatModeLabel( snapshot.EffectiveMode ) );
		sb.Append( " (server: " ).Append( FormatModeLabel( snapshot.ServerMode ) );
		sb.Append( ", local: " ).Append( FormatLocalPreferenceLabel( snapshot.LocalPreference ) );
		if( snapshot.EnvDisabled ) {
			sb.Append( ", env override: off" );
		}
		sb.Append( ')' );

		int pending = snapshot.PendingRollupCount + snapshot.PendingOutboxCount;
		if( pending > 0 ) {
			sb.Append( $" — {pending} pending" );
		}

		if( snapshot.RateLimited ) {
			sb.Append( " (rate limited)" );
		}

		if( !string.IsNullOrWhiteSpace( snapshot.LastError ) ) {
			sb.Append( $" — Last error: {snapshot.LastError}" );
		}

		return sb.ToString();
	}

	private static string FormatModeLabel( TelemetryMode mode )
		=> mode switch {
			TelemetryMode.Errors => "Errors & crashes",
			TelemetryMode.CrashesOnly => "Crashes only",
			_ => "Off",
		};

	private static string FormatLocalPreferenceLabel( LocalTelemetryPreference preference )
		=> preference switch {
			LocalTelemetryPreference.CrashesOnly => "Crashes only",
			LocalTelemetryPreference.Off => "Off",
			_ => "Follow server",
		};
}