using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.GuestAccess.Storage;

namespace Jellyfin.Plugin.GuestAccess.Security;

/// <summary>
/// Holds a guest to the life of its share on every request, instead of only when the
/// periodic cleanup next runs.
/// </summary>
/// <remarks>
/// A guest's Jellyfin token stays valid until its account is deleted, and the cleanup
/// pass that deletes it runs on a schedule. Without this check a guest kept watching for
/// up to the whole interval after the link expired. Now a request from a guest whose share
/// is no longer live is refused, and the teardown of that share is started right away.
/// </remarks>
public static class GuestSessionPolicy
{
    private static readonly TimeSpan EndRequestInterval = TimeSpan.FromSeconds(30);
    private static readonly ConcurrentDictionary<Guid, DateTimeOffset> LastEndRequest = new();

    /// <summary>Gets or sets the operation that tears down a guest's ended share; set by the cleanup service.</summary>
    internal static Func<Guid, CancellationToken, Task>? EndGuestHook { get; set; }

    /// <summary>Gets a value indicating whether a guest account still has a live share.</summary>
    /// <param name="store">The record store.</param>
    /// <param name="guestUserId">The guest account.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>True while the share can be used.</returns>
    public static async Task<bool> HasLiveShareAsync(ShareLinkStore store, Guid guestUserId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(store);
        return await store.GetActiveByGuestUserIdAsync(guestUserId, cancellationToken).ConfigureAwait(false) is not null;
    }

    /// <summary>Starts the teardown of a guest whose share has ended, at most every 30 seconds per guest.</summary>
    /// <param name="guestUserId">The guest account.</param>
    public static void RequestEnd(Guid guestUserId)
    {
        var hook = EndGuestHook;
        if (hook is null)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var last = LastEndRequest.GetOrAdd(guestUserId, DateTimeOffset.MinValue);
        if (now - last < EndRequestInterval || !LastEndRequest.TryUpdate(guestUserId, now, last))
        {
            return;
        }

        if (LastEndRequest.Count > 4096)
        {
            LastEndRequest.Clear();
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await hook(guestUserId, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // The scheduled cleanup retries; the request was already refused.
            }
        });
    }
}
