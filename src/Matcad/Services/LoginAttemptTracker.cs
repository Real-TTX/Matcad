using System.Security.Cryptography;
using System.Text;

namespace Matcad.Services;

/// <summary>The counters one sign-in attempt has been booked on (see <see cref="LoginAttemptTracker.Begin"/>): the keys are hashes, never the login itself.</summary>
public sealed record AttemptTicket(string Account, string AccountOnClient, string Client);

/// <summary>
/// Slows down password guessing on the admin login and on the Matcad login portal (which faces the internet).
/// An attempt is booked <b>before</b> the password is checked, so a burst of parallel requests cannot all slip through
/// a check that only looks at earlier failures; a successful sign-in takes its booking back. Once a counter is over its
/// limit inside the window, attempts are refused until the window has passed. In memory only; a restart clears it.
///
/// Three counters: per client address (guessing across many accounts), per account and client address (so one noisy
/// client does not lock a legitimate user out for long), and per account (whoever asks - a spoofed client address does
/// not help). A client over its own limit books nothing else, so it cannot fill the store with accounts. A browser that
/// signed in to the account before (<see cref="KnownDevices"/>) is not held back by the account counter, so whoever
/// trips it on purpose does not lock the owner out; its own two counters still hold.
///
/// The store is bounded: the keys are SHA-256 hashes of the normalised login (at most <see cref="MaxLoginLength"/>
/// characters) and the client, there are at most <c>capacity</c> of them, expired ones are pruned at most once per
/// <see cref="PruneInterval"/>, and when it is still full the oldest tenth goes.
/// </summary>
public sealed class LoginAttemptTracker
{
    public const int MaxPerAccount = 50;
    public const int MaxPerAccountOnClient = 8;
    public const int MaxPerClient = 30;

    /// <summary>The longest login that is looked at; the pages cut what is typed to it before anything is booked.</summary>
    public const int MaxLoginLength = 256;

    public const int DefaultCapacity = 100_000;
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan PruneInterval = TimeSpan.FromSeconds(60);

    private sealed class Entry(DateTimeOffset since)
    {
        public int Count;
        public DateTimeOffset Since = since;
    }

    private readonly TimeProvider _time;
    private readonly ILogger<LoginAttemptTracker>? _log;
    private readonly AuditLog? _audit;
    private readonly int _capacity;
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private DateTimeOffset _lastPrune = DateTimeOffset.MinValue;

    public LoginAttemptTracker(TimeProvider time, ILogger<LoginAttemptTracker>? log = null, AuditLog? audit = null, int capacity = DefaultCapacity)
    {
        _time = time;
        _log = log;
        _audit = audit;
        _capacity = Math.Max(10, capacity);
    }

    /// <summary>How many counters are kept (for the tests of the bound).</summary>
    public int Count { get { lock (_gate) return _entries.Count; } }

    /// <summary>The login as it is counted: cut to <see cref="MaxLoginLength"/>, trimmed, lower case.</summary>
    public static string Normalize(string? login)
    {
        var text = login ?? "";
        if (text.Length > MaxLoginLength) text = text[..MaxLoginLength];
        return text.Trim().ToLowerInvariant();
    }

    /// <summary>
    /// Books an attempt. Returns the ticket to hand to <see cref="Succeeded"/>, or null when the attempt is refused.
    /// <paramref name="knownDevice"/>: the browser proved an earlier sign-in to this account (a valid known-device cookie).
    /// </summary>
    public AttemptTicket? Begin(string scope, string login, string? clientIp, bool knownDevice = false)
    {
        var normalized = Normalize(login);
        var ticket = new AttemptTicket(
            Key($"{scope}\n{normalized}"),
            Key($"{scope}\n{normalized}\n{clientIp}"),
            Key($"{scope}\n\n{clientIp}"));

        bool allowed, tripped;
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            // The client first: one that is over its limit creates no keys for the accounts it makes up.
            if (!Book(ticket.Client, MaxPerClient, now, out _)) return null;
            var accountOnClient = Book(ticket.AccountOnClient, MaxPerAccountOnClient, now, out _);
            var account = Book(ticket.Account, MaxPerAccount, now, out tripped);
            allowed = accountOnClient && (account || knownDevice);
        }
        if (tripped) Report(scope, normalized); // outside the lock: the audit log writes to the database
        return allowed ? ticket : null;
    }

    /// <summary>
    /// The password was right: the account and client pair is clean again, and the attempt does not count against the client address.
    /// The account counter is cleared too, unless it is over its limit: then someone is guessing, and a known browser that got in must not reset that.
    /// </summary>
    public void Succeeded(AttemptTicket ticket)
    {
        lock (_gate)
        {
            _entries.Remove(ticket.AccountOnClient);
            if (_entries.TryGetValue(ticket.Account, out var account) && account.Count <= MaxPerAccount)
                _entries.Remove(ticket.Account);
            if (_entries.TryGetValue(ticket.Client, out var client))
                client.Count = Math.Max(0, client.Count - 1);
        }
    }

    // Under _gate. False when the counter is over its limit after this attempt; tripped = this attempt took it over.
    private bool Book(string key, int limit, DateTimeOffset now, out bool tripped)
    {
        if (!_entries.TryGetValue(key, out var entry))
        {
            MakeRoom(now);
            entry = new Entry(now);
            _entries[key] = entry;
        }
        else if (now - entry.Since >= Window)
        {
            entry.Count = 0;
            entry.Since = now;
        }
        entry.Count++;
        tripped = entry.Count == limit + 1;
        return entry.Count <= limit;
    }

    // Under _gate, before a new key goes in.
    private void MakeRoom(DateTimeOffset now)
    {
        if (now - _lastPrune >= PruneInterval)
        {
            _lastPrune = now;
            foreach (var key in _entries.Where(e => now - e.Value.Since >= Window).Select(e => e.Key).ToList())
                _entries.Remove(key);
        }
        if (_entries.Count < _capacity) return;
        // Still full: the oldest tenth goes (one sort for every tenth of the capacity that comes in, not a scan per attempt).
        foreach (var key in _entries.OrderBy(e => e.Value.Since).Take(Math.Max(1, _capacity / 10)).Select(e => e.Key).ToList())
            _entries.Remove(key);
    }

    private static string Key(string text) => Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private void Report(string scope, string login)
    {
        _log?.LogWarning("Sign-in for {Login} ({Scope}) is held back: more than {Max} attempts in {Minutes} minutes. Browsers that signed in to it before still get in.",
            login, scope, MaxPerAccount, (int)Window.TotalMinutes);
        _audit?.Record(scope == "admin" ? "User" : "Authentication", "sign-in held back (too many attempts)",
            scope == "admin" ? login : $"{scope}: {login}", "Matcad");
    }
}
