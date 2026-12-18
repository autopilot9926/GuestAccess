using System;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.GuestAccess.Storage;

/// <summary>
/// Serialises every operation that changes a share's lifecycle: redemption, revoke,
/// extend, delete and the cleanup passes.
/// </summary>
/// <remarks>
/// Each of them reads a record, works for a while (creating or deleting a guest account,
/// tagging a tree) and writes the record back whole. Without one lock around all of them
/// a revoke landing during a redemption was silently undone: the redemption wrote back its
/// older copy as "Redeemed", or created the guest account after the revoke had already
/// torn it down, and the guest kept a working token. Reproduced 25 times out of 25
/// against a live Jellyfin 12.4 server before this lock existed.
/// The lock is re-entrant within one async flow, so a locked operation can call another
/// (delete calls revoke, a cleanup pass ends watch parties) without deadlocking.
/// </remarks>
public static class ShareLinkLock
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly AsyncLocal<int> Depth = new();

    /// <summary>Runs <paramref name="body"/> holding the lifecycle lock.</summary>
    /// <typeparam name="T">The result type.</typeparam>
    /// <param name="body">The operation.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The operation's result.</returns>
    public static async Task<T> RunAsync<T>(Func<Task<T>> body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (Depth.Value > 0)
        {
            return await body().ConfigureAwait(false);
        }

        await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        Depth.Value++;
        try
        {
            return await body().ConfigureAwait(false);
        }
        finally
        {
            Depth.Value--;
            Gate.Release();
        }
    }

    /// <summary>Runs <paramref name="body"/> holding the lifecycle lock.</summary>
    /// <param name="body">The operation.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes with the operation.</returns>
    public static Task RunAsync(Func<Task> body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        return RunAsync(
            async () =>
            {
                await body().ConfigureAwait(false);
                return true;
            },
            cancellationToken);
    }
}
