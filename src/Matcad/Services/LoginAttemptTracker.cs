using System.Net;
using System.Net.Sockets;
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
/// The client is its address, an IPv6 address by its /64 network (<see cref="ClientOf"/>): a connection usually gets a whole
/// /64, so its addresses are one client and cannot each start a fresh count.
///
/// The store is bounded: the keys are SHA-256 hashes of the normalised login (at most <see cref="MaxLoginLength"/>
/// characters) and the client, there are at most <c>capacity</c> of them, expired ones are pruned at most once per
/// <see cref="PruneInterval"/>, and when it is still full a tenth goes - never a counter that is over its limit inside its
/// window, which would let a flood of cheap requests from fresh addresses reset a tripped account. When nearly all of the
/// store holds someone back, an attempt that needs a new counter is refused instead (<see cref="MakeRoom"/>).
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

    private sealed class Entry(DateTimeOffset since, int limit, bool isAccount)
    {
        public int Count;
        public DateTimeOffset Since = since;
        public readonly int Limit = limit;
        public readonly bool IsAccount = isAccount;

        public bool Expired(DateTimeOffset now) => now - Since >= Window;

        /// <summary>Over its limit inside its window: it holds someone back, and dropping it would let the guessing start again.</summary>
        public bool HoldsBack(DateTimeOffset now) => Count > Limit && !Expired(now);
    }

    private readonly TimeProvider _time;
    private readonly ILogger<LoginAttemptTracker>? _log;
    private readonly AuditLog? _audit;
    private readonly int _capacity;
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private DateTimeOffset _lastPrune = DateTimeOffset.MinValue;
    private DateTimeOffset _noRoomUntil = DateTimeOffset.MinValue;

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
        var client = ClientOf(clientIp);
        var ticket = new AttemptTicket(
            Key($"{scope}\n{normalized}"),
            Key($"{scope}\n{normalized}\n{client}"),
            Key($"{scope}\n\n{client}"));

        bool allowed, tripped;
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            // The client first: one that is over its limit creates no keys for the accounts it makes up.
            var clientKnown = _entries.ContainsKey(ticket.Client);
            if (clientKnown && !Book(ticket.Client, MaxPerClient, isAccount: false, now, out _)) return null;
            // Room for the counters this attempt adds, made before any of them goes in, so an attempt never pushes out its own. None left
            // (nearly every counter holds someone back): the attempt is refused, as if over the limit, rather than one of those dropped.
            var missing = (clientKnown ? 0 : 1) + (_entries.ContainsKey(ticket.AccountOnClient) ? 0 : 1) + (_entries.ContainsKey(ticket.Account) ? 0 : 1);
            if (missing > 0 && !MakeRoom(now, missing, ticket)) return null;
            if (!clientKnown) Book(ticket.Client, MaxPerClient, isAccount: false, now, out _);
            var accountOnClient = Book(ticket.AccountOnClient, MaxPerAccountOnClient, isAccount: false, now, out _);
            var account = Book(ticket.Account, MaxPerAccount, isAccount: true, now, out tripped);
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

    // Under _gate, after MakeRoom made room for a new key. False when the counter is over its limit after this attempt; tripped = this attempt took it over.
    private bool Book(string key, int limit, bool isAccount, DateTimeOffset now, out bool tripped)
    {
        if (!_entries.TryGetValue(key, out var entry))
        {
            entry = new Entry(now, limit, isAccount);
            _entries[key] = entry;
        }
        else if (entry.Expired(now))
        {
            entry.Count = 0;
            entry.Since = now;
        }
        entry.Count++;
        tripped = entry.Count == limit + 1;
        return entry.Count <= limit;
    }

    /// <summary>
    /// Under _gate, before the <paramref name="needed"/> new counters of an attempt go in: false when there is no room for them. Expired counters are
    /// pruned at most once per <see cref="PruneInterval"/>; a store that is still full drops a tenth (one sort for every tenth of the capacity that comes
    /// in, not a scan per attempt). Never a counter of the attempt itself, and never one that holds someone back: dropping a tripped account counter
    /// would let the guessing start again. The least telling go first: expired ones, then the counters of a client and of an account on a client
    /// before those of an account, the lowest count, the oldest. When less than a tenth could go, the store is nearly all counters that hold someone
    /// back (a flood from very many addresses): new counters are refused without a new sort until the next prune.
    /// </summary>
    private bool MakeRoom(DateTimeOffset now, int needed, AttemptTicket ticket)
    {
        if (now - _lastPrune >= PruneInterval)
        {
            _lastPrune = now;
            foreach (var key in _entries.Where(e => e.Value.Expired(now) && !IsOf(ticket, e.Key)).Select(e => e.Key).ToList())
                _entries.Remove(key);
        }
        if (_entries.Count + needed <= _capacity) return true;
        if (now < _noRoomUntil) return false;

        var tenth = Math.Max(needed, _capacity / 10);
        var drop = _entries.Where(e => !e.Value.HoldsBack(now) && !IsOf(ticket, e.Key))
            .OrderBy(e => e.Value.Expired(now) ? 0 : e.Value.IsAccount ? 2 : 1)
            .ThenBy(e => e.Value.Count)
            .ThenBy(e => e.Value.Since)
            .Take(tenth).Select(e => e.Key).ToList();
        foreach (var key in drop)
            _entries.Remove(key);
        if (drop.Count < tenth) _noRoomUntil = now + PruneInterval;
        return _entries.Count + needed <= _capacity;
    }

    private static bool IsOf(AttemptTicket ticket, string key) => key == ticket.Account || key == ticket.AccountOnClient || key == ticket.Client;

    /// <summary>
    /// The client as it is counted: an IPv6 address by its /64 network (<c>2001:db8:1:2::/64</c>), an IPv4 address that came as IPv6
    /// (<c>::ffff:192.0.2.1</c>) as that IPv4 address, anything else as it is.
    /// </summary>
    internal static string? ClientOf(string? clientIp)
    {
        if (!IPAddress.TryParse(clientIp, out var address)) return clientIp;
        if (address.IsIPv4MappedToIPv6) return address.MapToIPv4().ToString();
        if (address.AddressFamily != AddressFamily.InterNetworkV6) return address.ToString();
        var bytes = address.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return new IPAddress(bytes) + "/64";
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
