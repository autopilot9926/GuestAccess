using System;
using System.Collections.Concurrent;
using System.Linq;

namespace Jellyfin.Plugin.GuestAccess.Security;

/// <summary>
/// Counts failed link opens per client address and refuses an address that keeps
/// presenting dead or made-up tokens. Tokens are 256-bit random so guessing one is
/// not realistic, but the open endpoints are anonymous, and without a ceiling anyone
/// can make the server hash, look up and log as many tokens as they like.
/// </summary>
/// <remarks>
/// Only failures count: a guest reloading a good link is never slowed down. The
/// state is in memory and fixed-window, which is enough to blunt a scripted attempt
/// without adding storage. Behind a reverse proxy the address is whatever Jellyfin
/// resolved from its known-proxy settings.
/// </remarks>
public sealed class OpenAttemptLimiter
{
    /// <summary>The length of one counting window.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(10);

    private const int PruneThreshold = 4096;

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly Func<DateTimeOffset> _clock;

    /// <summary>Initializes a new instance of the <see cref="OpenAttemptLimiter"/> class.</summary>
    public OpenAttemptLimiter()
        : this(() => DateTimeOffset.UtcNow)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="OpenAttemptLimiter"/> class with a test clock.</summary>
    /// <param name="clock">The clock.</param>
    public OpenAttemptLimiter(Func<DateTimeOffset> clock)
    {
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    /// <summary>Gets a value indicating whether an address has used up its failures for the current window.</summary>
    /// <param name="address">The client address.</param>
    /// <param name="limit">Failures allowed per window; 0 or less disables the limit.</param>
    /// <returns>True when the address must be refused.</returns>
    public bool IsBlocked(string? address, int limit)
    {
        if (limit <= 0)
        {
            return false;
        }

        var key = Key(address);
        return _entries.TryGetValue(key, out var entry)
            && _clock() - entry.WindowStart < Window
            && entry.Failures >= limit;
    }

    /// <summary>Records a failed open from an address.</summary>
    /// <param name="address">The client address.</param>
    public void RecordFailure(string? address)
    {
        var now = _clock();
        _entries.AddOrUpdate(
            Key(address),
            _ => new Entry(now, 1),
            (_, existing) => now - existing.WindowStart >= Window
                ? new Entry(now, 1)
                : existing with { Failures = existing.Failures + 1 });

        if (_entries.Count > PruneThreshold)
        {
            Prune(now);
        }
    }

    private void Prune(DateTimeOffset now)
    {
        foreach (var stale in _entries.Where(pair => now - pair.Value.WindowStart >= Window).Select(pair => pair.Key).ToList())
        {
            _entries.TryRemove(stale, out _);
        }
    }

    private static string Key(string? address)
    {
        return string.IsNullOrWhiteSpace(address) ? "unknown" : address.Trim();
    }

    private sealed record Entry(DateTimeOffset WindowStart, int Failures);
}
