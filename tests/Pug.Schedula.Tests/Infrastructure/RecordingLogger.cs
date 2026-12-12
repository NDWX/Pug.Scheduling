using Microsoft.Extensions.Logging;

namespace Pug.Scheduling.Tests.Infrastructure;

/// <summary>
/// A logger that keeps every entry, so a test can assert what was logged, at which level and with
/// which exception.
/// </summary>
internal sealed class RecordingLogger<T> : ILogger<T>
{
	internal sealed record Entry( LogLevel Level, string Message, Exception? Exception );

	private readonly List<Entry> _entries = new();

	internal IReadOnlyList<Entry> Entries
	{
		get
		{
			lock( _entries )
				return _entries.ToList();
		}
	}

	public IDisposable? BeginScope<TState>( TState state ) where TState : notnull => null;

	public bool IsEnabled( LogLevel logLevel ) => true;

	public void Log<TState>( LogLevel logLevel, EventId eventId, TState state, Exception? exception,
							Func<TState, Exception?, string> formatter )
	{
		lock( _entries )
			_entries.Add( new Entry( logLevel, formatter( state, exception ), exception ) );
	}
}
