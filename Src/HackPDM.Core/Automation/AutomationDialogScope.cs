using System.Text.Json.Nodes;

using HackPDM.Core.Pdm;

namespace HackPDM.Core.Automation;

/// <summary>How message boxes raised while an automation command runs are handled.</summary>
public enum AutomationDialogMode
{
	/// <summary>Show every dialog normally; the caller answers it with <c>dialogs.respond</c> (a <c>dialog.opened</c> event is raised).</summary>
	Show,
	/// <summary>Answer plain OK notices automatically; show anything that asks a question.</summary>
	AutoOk,
	/// <summary>Answer every dialog with its affirmative button (OK / Yes / Retry / Continue).</summary>
	AutoAccept,
	/// <summary>Answer every dialog with its negative button (Cancel / No).</summary>
	AutoDecline,
}

/// <summary>A dialog that was raised while an automation command ran.</summary>
public sealed record CapturedDialog(
	string Caption, string Message, MessageBoxButtons Buttons, DialogResult? AutoAnswer, DateTimeOffset Time );

/// <summary>Captures dialogs and status log lines produced during a scoped automation operation.</summary>
internal readonly struct DialogCaptureRun( AutomationArgs args, AutomationEventHub events, int maxLog )
{
	private readonly AutomationDialogMode _mode = AutomationDialogScope.ParseModeOrDefault( args );
	private readonly List<CapturedDialog> _dialogs = [];
	private readonly Lock _gate = new();
	private readonly long _startSeq = events.LastSequence;

	public IDisposable Begin() => AutomationDialogScope.Begin( this._mode, this._dialogs, this._gate );

	public List<object> DialogSummaries()
	{
		lock( this._gate ) {
			return this._dialogs.Select( static d => (object)new
			{
				d.Caption, d.Message, buttons = d.Buttons.ToString(), autoAnswer = d.AutoAnswer?.ToString(),
			} ).ToList();
		}
	}

	public List<JsonNode?> StatusLog() => events.PayloadsSince( this._startSeq, maxLog, "status.log" );
}

/// <summary>
/// Async-flow scope that decides how dialogs raised by an automation-initiated operation are answered, so a long
/// workflow (whose completion notice is a modal "Completed!" box) does not block an unattended caller.
/// </summary>
/// <remarks>
/// The scope flows with the <see cref="ExecutionContext"/> (AsyncLocal), so it covers <c>await</c>s and <c>Task.Run</c>
/// started inside the command, and nothing the user does in the UI at the same time. The UI's dialog service calls
/// <see cref="TryAutoAnswer"/> before showing a message box.
/// </remarks>
public static class AutomationDialogScope
{
	private static readonly AsyncLocal<Scope?> Current = new();
	internal static readonly string[] ModeNames = [ "auto_ok", "auto_accept", "auto_decline", "show" ];

	public static AutomationDialogMode? ActiveMode => Current.Value?.Mode;

	/// <summary>Starts a scope; dispose it to restore the previous one. Dialogs seen are appended to <paramref name="captured"/>.</summary>
	public static IDisposable Begin( AutomationDialogMode mode, List<CapturedDialog>? captured = null )
		=> Begin( mode, captured, gate: null );

	internal static IDisposable Begin( AutomationDialogMode mode, List<CapturedDialog>? captured, Lock? gate )
		=> Current.Value = new Scope( mode, captured ?? [], gate ?? new Lock(), Current.Value );

	/// <summary>
	/// Called by the dialog service. Returns true with the answer when the active scope answers the dialog without
	/// showing it; records the dialog in the scope either way.
	/// </summary>
	public static bool TryAutoAnswer( string? message, string? caption, MessageBoxButtons buttons, out DialogResult answer )
	{
		answer = DialogResult.None;
		if( Current.Value is not { } scope )
			return false;

		DialogResult? auto = scope.Mode switch
		{
			AutomationDialogMode.AutoOk when buttons == MessageBoxButtons.OK => DialogResult.OK,
			AutomationDialogMode.AutoAccept => Affirmative( buttons ),
			AutomationDialogMode.AutoDecline => Negative( buttons ),
			_ => null,
		};
		scope.Record( new CapturedDialog( caption ?? "", message ?? "", buttons, auto, DateTimeOffset.Now ) );
		if( auto is not { } value )
			return false;
		answer = value;
		return true;
	}

	public static DialogResult Affirmative( MessageBoxButtons buttons ) => buttons switch
	{
		MessageBoxButtons.YesNo or MessageBoxButtons.YesNoCancel => DialogResult.Yes,
		MessageBoxButtons.RetryCancel or MessageBoxButtons.AbortRetryIgnore => DialogResult.Retry,
		MessageBoxButtons.CancelTryContinue => DialogResult.Continue,
		_ => DialogResult.OK,
	};

	public static DialogResult Negative( MessageBoxButtons buttons ) => buttons switch
	{
		MessageBoxButtons.YesNo => DialogResult.No,
		MessageBoxButtons.AbortRetryIgnore => DialogResult.Abort,
		MessageBoxButtons.OK => DialogResult.OK,
		_ => DialogResult.Cancel,
	};

	public static bool TryParseMode( string? text, out AutomationDialogMode mode )
	{
		mode = AutomationDialogMode.AutoOk;
		return !string.IsNullOrWhiteSpace( text )
			&& Enum.TryParse( text.Replace( "_", "", StringComparison.Ordinal ), ignoreCase: true, out mode );
	}

	internal static AutomationDialogMode ParseModeOrDefault( AutomationArgs args )
		=> TryParseMode( args.String( "dialogs" ), out AutomationDialogMode parsed ) ? parsed : AutomationDialogMode.AutoOk;

	private sealed class Scope( AutomationDialogMode mode, List<CapturedDialog> captured, Lock gate, Scope? previous ) : IDisposable
	{
		private readonly Lock _gate = gate;
		public AutomationDialogMode Mode { get; } = mode;

		public void Record( CapturedDialog dialog )
		{
			lock( this._gate ) {
				captured.Add( dialog );
			}
		}

		public void Dispose()
		{
			if( ReferenceEquals( Current.Value, this ) ) {
				Current.Value = previous;
			}
		}
	}
}