using System.Threading.Channels;

namespace Matcad.Services;

/// <summary>Lightweight DTO pushed to the real-time log stream (SSE). The path has no query string (tokens live there);
/// the country is the ISO code of the client address, or null when it is not known; the refusal is why a rule of Matcad turned the
/// request away (<see cref="Refusals"/>), null otherwise.</summary>
public record LogEntry(
    DateTime Timestamp, string Host, string Method, string Path,
    int Status, string RemoteIp, double DurationMs, string? Country = null, string? Refusal = null)
{
    /// <summary>The words for the two codes: the page shows and searches them.</summary>
    public string? CountryName => Country == null ? null : Config.Countries.NameOf(Country);
    public string? RefusalName => Refusal == null ? null : Refusals.NameOf(Refusal);
}

/// <summary>
/// Fan-out hub for the live log stream. The ingest service publishes entries;
/// SSE connections subscribe. Also keeps a small ring buffer so a freshly
/// opened stream can show recent activity immediately.
/// Dependency-free alternative to SignalR (the stream is one-directional).
/// </summary>
public class LogBroadcaster
{
    private const int RecentSize = 50;
    private readonly object _lock = new();
    private readonly LinkedList<LogEntry> _recent = new();
    private readonly List<Channel<LogEntry>> _subscribers = new();
    private bool _disabled;

    public IReadOnlyList<LogEntry> Recent()
    {
        lock (_lock) return _recent.ToList();
    }

    public void Publish(LogEntry entry)
    {
        lock (_lock)
        {
            if (_disabled) return;
            _recent.AddFirst(entry);
            while (_recent.Count > RecentSize) _recent.RemoveLast();
            foreach (var ch in _subscribers) ch.Writer.TryWrite(entry);
        }
    }

    /// <summary>The live log is switched off: what it kept is forgotten and every open stream ends (the page then says "Off").
    /// Called on every round of the ingest while it is off, so a stream that slipped in meanwhile ends too.</summary>
    public void Disable()
    {
        lock (_lock)
        {
            _disabled = true;
            _recent.Clear();
            foreach (var ch in _subscribers) ch.Writer.TryComplete();
            _subscribers.Clear();
        }
    }

    /// <summary>The live log is on (again): new entries are published.</summary>
    public void Enable()
    {
        lock (_lock) _disabled = false;
    }

    public (ChannelReader<LogEntry> Reader, IDisposable Lease) Subscribe()
    {
        var channel = Channel.CreateBounded<LogEntry>(
            new BoundedChannelOptions(200) { FullMode = BoundedChannelFullMode.DropOldest });
        // Also while disabled: the stream refuses to start when the setting is off, so this is the short time until the ingest
        // notices that the live log was switched on again (the stream itself checks the setting on every keep-alive).
        lock (_lock) _subscribers.Add(channel);
        return (channel.Reader, new Subscription(this, channel));
    }

    private void Unsubscribe(Channel<LogEntry> channel)
    {
        lock (_lock) _subscribers.Remove(channel);
        channel.Writer.TryComplete();
    }

    private sealed class Subscription : IDisposable
    {
        private readonly LogBroadcaster _owner;
        private readonly Channel<LogEntry> _channel;
        public Subscription(LogBroadcaster owner, Channel<LogEntry> channel) { _owner = owner; _channel = channel; }
        public void Dispose() => _owner.Unsubscribe(_channel);
    }
}
