using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.GuestAccess.Security;

/// <summary>
/// Remembers which titles the server has just told a signed-in client how to play, and
/// from which network address, so the stream request that follows can be recognised.
/// </summary>
/// <remarks>
/// Some official clients (Jellyfin for Android TV among them, and any client handing a
/// title to an external player) ask for the playback information with their token and
/// then open the stream URL without it. Refusing those requests broke direct play, and
/// allowing every anonymous stream would let anyone who works out an item id play it.
/// A grant ties the two requests together: same address, same title, and an account that
/// may still open it when the stream is requested. Grants live in memory only; after a
/// restart the client asks for the playback information again and gets a new one.
/// </remarks>
public sealed class StreamGrantStore
{
    /// <summary>How long an unused grant lasts. Every use renews it, so a long pause is fine.</summary>
    public static readonly TimeSpan IdleLifetime = TimeSpan.FromHours(6);

    /// <summary>How long a grant lasts at most, however often it is used.</summary>
    public static readonly TimeSpan MaxLifetime = TimeSpan.FromHours(24);

    private const int MaxEntries = 50000;

    private readonly object _gate = new();
    private readonly Dictionary<Key, Entry> _entries = new();
    private readonly Dictionary<(string Address, Guid ItemId), HashSet<Guid>> _users = new();
    private readonly Func<DateTimeOffset> _clock;

    /// <summary>Initializes a new instance of the <see cref="StreamGrantStore"/> class.</summary>
    public StreamGrantStore()
        : this(() => DateTimeOffset.UtcNow)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="StreamGrantStore"/> class with a test clock.</summary>
    /// <param name="clock">The clock.</param>
    public StreamGrantStore(Func<DateTimeOffset> clock)
    {
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    /// <summary>
    /// The network a request comes from. IPv6 is cut to its /64, the equivalent of one
    /// IPv4 address behind a home router, since a device changes the rest at will.
    /// </summary>
    /// <remarks>
    /// When a reverse proxy has not been declared to Jellyfin, every visitor arrives with
    /// the proxy's address. The header Jellyfin left unread then still carries the visitor
    /// as its last value, the one the proxy itself appended, so it is made part of the
    /// key. It only ever narrows the match: the connection's own address always counts.
    /// </remarks>
    /// <param name="context">The request context.</param>
    /// <returns>The key, or null when the address is unknown.</returns>
    public static string? AddressKey(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var remote = context.Connection.RemoteIpAddress;
        if (remote is null)
        {
            return null;
        }

        var forwarded = context.Request.Headers["X-Forwarded-For"].ToString();
        var last = forwarded.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();
        if (last is null)
        {
            return Network(remote);
        }

        return Network(remote) + "|" + (IPAddress.TryParse(last, out var visitor) ? Network(visitor) : last);
    }

    /// <summary>Records that an account was told, at an address, how to play some items.</summary>
    /// <param name="address">The address key.</param>
    /// <param name="userId">The signed-in account.</param>
    /// <param name="itemIds">The items and media sources.</param>
    public void Grant(string? address, Guid userId, IEnumerable<Guid> itemIds)
    {
        ArgumentNullException.ThrowIfNull(itemIds);
        if (string.IsNullOrEmpty(address) || userId.Equals(Guid.Empty))
        {
            return;
        }

        lock (_gate)
        {
            var now = _clock();
            foreach (var itemId in itemIds)
            {
                if (itemId.Equals(Guid.Empty))
                {
                    continue;
                }

                _entries[new Key(address, itemId, userId)] = new Entry(now, now);
                if (!_users.TryGetValue((address, itemId), out var users))
                {
                    users = new HashSet<Guid>();
                    _users[(address, itemId)] = users;
                }

                users.Add(userId);
            }

            if (_entries.Count > MaxEntries)
            {
                Prune(now);
            }
        }
    }

    /// <summary>The accounts granted every one of the items at an address.</summary>
    /// <param name="address">The address key.</param>
    /// <param name="itemIds">The items a stream request names.</param>
    /// <returns>The accounts; empty when the request matches no grant.</returns>
    public IReadOnlyList<Guid> FindUsers(string? address, IReadOnlyCollection<Guid> itemIds)
    {
        ArgumentNullException.ThrowIfNull(itemIds);
        if (string.IsNullOrEmpty(address) || itemIds.Count == 0)
        {
            return Array.Empty<Guid>();
        }

        lock (_gate)
        {
            var now = _clock();
            if (!_users.TryGetValue((address, itemIds.First()), out var candidates))
            {
                return Array.Empty<Guid>();
            }

            return candidates
                .Where(user => itemIds.All(item => _entries.TryGetValue(new Key(address, item, user), out var entry) && IsCurrent(entry, now)))
                .ToArray();
        }
    }

    /// <summary>Renews the grants a stream request has just used.</summary>
    /// <param name="address">The address key.</param>
    /// <param name="userId">The account they belong to.</param>
    /// <param name="itemIds">The items.</param>
    public void Renew(string address, Guid userId, IEnumerable<Guid> itemIds)
    {
        ArgumentNullException.ThrowIfNull(itemIds);
        lock (_gate)
        {
            var now = _clock();
            foreach (var itemId in itemIds)
            {
                var key = new Key(address, itemId, userId);
                if (_entries.TryGetValue(key, out var entry) && IsCurrent(entry, now))
                {
                    _entries[key] = entry with { UsedAt = now };
                }
            }
        }
    }

    private static bool IsCurrent(Entry entry, DateTimeOffset now)
    {
        return now - entry.UsedAt < IdleLifetime && now - entry.GrantedAt < MaxLifetime;
    }

    private static string Network(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return address.ToString();
        }

        var bytes = address.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return new IPAddress(bytes) + "/64";
    }

    /// <summary>Drops what has expired and, if that is not enough, the least recently used half.</summary>
    private void Prune(DateTimeOffset now)
    {
        var drop = _entries.Where(pair => !IsCurrent(pair.Value, now)).Select(pair => pair.Key).ToList();
        if (_entries.Count - drop.Count > MaxEntries / 2)
        {
            drop = _entries.OrderBy(pair => pair.Value.UsedAt).Take(_entries.Count - (MaxEntries / 2)).Select(pair => pair.Key).ToList();
        }

        foreach (var key in drop)
        {
            _entries.Remove(key);
            if (_users.TryGetValue((key.Address, key.ItemId), out var users) && users.Remove(key.UserId) && users.Count == 0)
            {
                _users.Remove((key.Address, key.ItemId));
            }
        }
    }

    private readonly record struct Key(string Address, Guid ItemId, Guid UserId);

    private readonly record struct Entry(DateTimeOffset GrantedAt, DateTimeOffset UsedAt);
}
