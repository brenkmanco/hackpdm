using System.Collections.Concurrent;

namespace HackPDM.Tests.Mocks;

/// <summary>Thread-safe mock logger recording <see cref="StatusMessage"/> notifications from PDM operations.</summary>
public class MockStatusLogger
{
	private readonly ConcurrentQueue<(StatusMessage Status, string Message)> _records = new();

	public int Count => _records.Count;

	public void Log( StatusMessage status, string message ) => _records.Enqueue( ( status, message ) );

	public bool HasMessageContaining( string text, StringComparison comparison = StringComparison.OrdinalIgnoreCase )
		=> _records.Any( r => r.Message.Contains( text, comparison ) );

	public static implicit operator Action<StatusMessage, string>( MockStatusLogger logger ) => logger.Log;
}
