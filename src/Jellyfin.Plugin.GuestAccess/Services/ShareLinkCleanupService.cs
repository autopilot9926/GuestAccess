using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.GuestAccess.Models;
using Jellyfin.Plugin.GuestAccess.Security;
using Jellyfin.Plugin.GuestAccess.Storage;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.GuestAccess.Services;

/// <summary>Cleanly expires links and tears down temporary guest state.</summary>
public sealed class ShareLinkCleanupService : IShareLinkCleanupService
{
    private readonly ShareLinkStore _store;
    private readonly ILibraryManager _libraryManager;
    private readonly ItemTagService _itemTagService;
    private readonly JellyfinGuestUserService _guestUserService;
    private readonly WatchPartyService _watchPartyService;
    private readonly IUserManager _userManager;
    private readonly ILogger<ShareLinkCleanupService> _logger;

    /// <summary>Initializes a new instance of the <see cref="ShareLinkCleanupService"/> class.</summary>
    public ShareLinkCleanupService(
        ShareLinkStore store,
        ILibraryManager libraryManager,
        ItemTagService itemTagService,
        JellyfinGuestUserService guestUserService,
        WatchPartyService watchPartyService,
        IUserManager userManager,
        ILogger<ShareLinkCleanupService> logger)
    {
        _store = store;
        _libraryManager = libraryManager;
        _itemTagService = itemTagService;
        _guestUserService = guestUserService;
        _watchPartyService = watchPartyService;
        _userManager = userManager;
        _logger = logger;

        // Lets the plugin end every share when it is uninstalled: the plugin class is
        // created by Jellyfin, not by dependency injection, so it cannot ask for this.
        Plugin.RevokeAllHook = RevokeAllAsync;
        Security.GuestSessionPolicy.EndGuestHook = EndGuestAsync;
    }

    /// <inheritdoc />
    private async Task CleanupCoreAsync(CancellationToken cancellationToken)
    {
        var records = await _store.ListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var record in records)
        {
            var cleaned = await CleanupRecordInternalAsync(record, records, false, cancellationToken).ConfigureAwait(false);
            await HealShareTagAsync(cleaned, cancellationToken).ConfigureAwait(false);
        }

        await EndFinishedWatchPartiesAsync(cancellationToken).ConfigureAwait(false);
        await EndSharesOfRevokedCreatorsAsync(cancellationToken).ConfigureAwait(false);

        // Safety net: a guest account that outlived its share (failed teardown, then
        // purged) is removed here, whatever happened to its record.
        try
        {
            var live = (await _store.ListAsync(cancellationToken).ConfigureAwait(false))
                .Where(record => record.Status is ShareLinkStatus.Pending or ShareLinkStatus.Active or ShareLinkStatus.Redeeming or ShareLinkStatus.Redeemed)
                .ToList();
            await _guestUserService.PurgeOrphanedGuestUsersAsync(live, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "GuestAccess: the orphaned guest account sweep did not complete.");
        }
    }

    /// <summary>
    /// Pushes a live link's expiry to a new time. Only a link that can still be opened
    /// can be extended; an ended one stays ended.
    /// </summary>
    /// <param name="id">The record id.</param>
    /// <param name="expiresAtUtc">The new expiry.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The updated record, or null when there is no live record with that id.</returns>
    private async Task<ShareLinkRecord?> ExtendCoreAsync(Guid id, DateTimeOffset expiresAtUtc, CancellationToken cancellationToken)
    {
        var record = await _store.GetByIdAsync(id, cancellationToken).ConfigureAwait(false);
        if (record is null
            || record.ExpiresAtUtc <= DateTimeOffset.UtcNow
            || record.Status is not (ShareLinkStatus.Pending or ShareLinkStatus.Active or ShareLinkStatus.Redeeming or ShareLinkStatus.Redeemed))
        {
            return null;
        }

        record.ExpiresAtUtc = expiresAtUtc;
        await _store.UpdateAsync(record, cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("GuestAccess: record {RecordId} now expires at {ExpiresAt:u}.", record.Id, expiresAtUtc);
        return record;
    }

    /// <summary>
    /// Revokes a link, tears it down and removes its record. When teardown did not
    /// finish the record is kept (revoked) so the next cleanup pass retries it.
    /// </summary>
    /// <param name="id">The record id.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>Null when not found, true when removed, false when kept for a retry.</returns>
    private async Task<bool?> DeleteCoreAsync(Guid id, CancellationToken cancellationToken)
    {
        var record = await _store.GetByIdAsync(id, cancellationToken).ConfigureAwait(false);
        if (record is null)
        {
            return null;
        }

        if (record.Status is not (ShareLinkStatus.Expired or ShareLinkStatus.Revoked or ShareLinkStatus.Failed) || record.CleanupError is not null)
        {
            record = await RevokeAsync(id, cancellationToken).ConfigureAwait(false);
            if (record is null)
            {
                return null;
            }
        }

        if (record.CleanupError is not null)
        {
            return false;
        }

        await _store.DeleteAsync(id, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Ends every live share whose creator has been deleted, disabled or taken off
    /// the list of users who may share. Redemption checks this too; this pass is
    /// what signs out the guests who were already in.
    /// </summary>
    private async Task<int> EndSharesOfRevokedCreatorsCoreAsync(CancellationToken cancellationToken)
    {
        var config = Plugin.Instance?.Configuration ?? new Configuration.PluginConfiguration();
        var now = DateTimeOffset.UtcNow;
        var records = await _store.ListAsync(cancellationToken).ConfigureAwait(false);
        var ended = 0;
        foreach (var record in records)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (record.ExpiresAtUtc <= now
                || record.Status is not (ShareLinkStatus.Pending or ShareLinkStatus.Active or ShareLinkStatus.Redeeming or ShareLinkStatus.Redeemed)
                || ShareCreatorPolicy.Evaluate(config, record, _userManager, out _) != CreatorStanding.Revoked)
            {
                continue;
            }

            _logger.LogInformation("GuestAccess: ending record {RecordId}, its creator may no longer share.", record.Id);
            await RevokeAsync(record.Id, cancellationToken).ConfigureAwait(false);
            ended++;
        }

        return ended;
    }

    /// <summary>
    /// Tears down every watch party whose SyncPlay group has closed. A group closes
    /// when its last member leaves, and it cannot be reopened under the same id, so
    /// the link has nothing left to lead to.
    /// </summary>
    private async Task<int> EndFinishedWatchPartiesCoreAsync(CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var records = await _store.ListAsync(cancellationToken).ConfigureAwait(false);
        var ended = 0;
        foreach (var record in records)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!record.WatchParty
                || !record.WatchPartyGroupId.HasValue
                || record.ExpiresAtUtc <= now
                || record.Status is not (ShareLinkStatus.Active or ShareLinkStatus.Redeemed))
            {
                continue;
            }

            if (_watchPartyService.GroupExists(record.WatchPartyGroupId.Value, record.CreatedByUserId))
            {
                continue;
            }

            _logger.LogInformation(
                "GuestAccess: SyncPlay group {GroupId} closed, ending watch party {RecordId}.",
                record.WatchPartyGroupId.Value,
                record.Id);
            await RevokeAsync(record.Id, cancellationToken).ConfigureAwait(false);
            ended++;
        }

        return ended;
    }

    /// <summary>
    /// Puts a live share's tag back when Jellyfin has dropped it. A guide refresh
    /// replaces a channel's tags with the ones the tuner reports, and a metadata
    /// refresh does the same to any other item whose NFO or metadata provider brings
    /// tags of its own. Either way the guest stays signed in but can no longer open
    /// what was shared, which in the web client is a details page that never loads.
    /// </summary>
    /// <remarks>
    /// Only the shared item itself is checked, so this stays cheap enough to run on
    /// every guest page load. When its tag is gone the whole tree is tagged again,
    /// held to what a regular creator can still open, as redemption does.
    /// </remarks>
    private async Task HealShareTagCoreAsync(ShareLinkRecord record, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(record.AllowedTag)
            || record.ExpiresAtUtc <= DateTimeOffset.UtcNow
            || record.Status is not (ShareLinkStatus.Active or ShareLinkStatus.Redeemed))
        {
            return;
        }

        var item = TryGetItem(record.ItemId);
        if (item is null || HasTag(item, record.AllowedTag!))
        {
            return;
        }

        try
        {
            if (record.Kind == ShareKind.LiveTv)
            {
                await _itemTagService.EnsureTagAsync(item, record.AllowedTag!, cancellationToken).ConfigureAwait(false);
                _logger.LogInformation("GuestAccess: put the share tag back on channel {ItemId} after a guide refresh.", item.Id);
                return;
            }

            var config = Plugin.Instance?.Configuration ?? new Configuration.PluginConfiguration();
            if (ShareCreatorPolicy.Evaluate(config, record, _userManager, out var creator) == CreatorStanding.Revoked
                || (creator is not null && !ShareCreatorPolicy.CanOpen(creator, item)))
            {
                // The share is over; the next redemption or cleanup pass ends it.
                return;
            }

            Func<BaseItem, bool>? canInclude = creator is null ? null : candidate => ShareCreatorPolicy.CanOpen(creator, candidate);
            await _itemTagService.EnsureTagTreeAsync(item, record.AllowedTag!, canInclude, cancellationToken).ConfigureAwait(false);
            _logger.LogWarning(
                "GuestAccess: share {RecordId} had lost its tag on \"{ItemName}\" ({ItemId}), most likely to a metadata refresh, so its guest could not open it. Tagged it again.",
                record.Id,
                item.Name,
                item.Id);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "GuestAccess: could not restore the tag of share {RecordId} on item {ItemId}.", record.Id, item.Id);
        }
    }

    private static bool HasTag(BaseItem item, string tag)
    {
        return item.Tags?.Any(existing => string.Equals(existing, tag, StringComparison.OrdinalIgnoreCase)) == true;
    }

    /// <summary>Revokes a specific share link and immediately runs teardown.</summary>
    private async Task<ShareLinkRecord?> RevokeCoreAsync(Guid id, CancellationToken cancellationToken)
    {
        var record = await _store.GetByIdAsync(id, cancellationToken).ConfigureAwait(false);
        if (record is null)
        {
            return null;
        }

        record.Status = ShareLinkStatus.Revoked;
        record.CleanupError = null;
        await _store.UpdateAsync(record, cancellationToken).ConfigureAwait(false);

        var records = await _store.ListAsync(cancellationToken).ConfigureAwait(false);
        return await CleanupRecordInternalAsync(record, records, true, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Runs cleanup for one record by id.</summary>
    private async Task CleanupRecordCoreAsync(Guid id, bool force, CancellationToken cancellationToken)
    {
        var record = await _store.GetByIdAsync(id, cancellationToken).ConfigureAwait(false);
        if (record is null)
        {
            return;
        }

        var records = await _store.ListAsync(cancellationToken).ConfigureAwait(false);
        await CleanupRecordInternalAsync(record, records, force, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs a normal cleanup pass and then drops every record that is finished
    /// with, so the admin list does not grow forever. A link that can still be
    /// used is never removed, and neither is one whose guest is still watching.
    /// </summary>
    private async Task<int> PurgeFinishedCoreAsync(CancellationToken cancellationToken)
    {
        // Teardown first: this expires anything past its date and removes the guest
        // account and tags, so nothing is dropped from the store while it still has
        // state hanging off it.
        await CleanupAsync(cancellationToken).ConfigureAwait(false);

        var records = await _store.ListAsync(cancellationToken).ConfigureAwait(false);
        var removed = 0;
        foreach (var record in records)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // A record whose teardown failed is kept: it is what tells the next pass
            // there is still a guest account or tag to remove.
            if (record.Status is not (ShareLinkStatus.Expired or ShareLinkStatus.Revoked or ShareLinkStatus.Failed)
                || record.CleanupError is not null)
            {
                continue;
            }

            await _store.DeleteAsync(record.Id, cancellationToken).ConfigureAwait(false);
            removed++;
        }

        if (removed > 0)
        {
            _logger.LogInformation("GuestAccess: purged {Count} finished share-link record(s).", removed);
        }

        return removed;
    }

    private async Task<ShareLinkRecord> CleanupRecordInternalAsync(
        ShareLinkRecord record,
        IReadOnlyList<ShareLinkRecord> allRecords,
        bool force,
        CancellationToken cancellationToken)
    {
        record.CleanupAttempts += 1;
        var now = DateTimeOffset.UtcNow;
        var shouldExpire = record.ExpiresAtUtc <= now && record.Status is not ShareLinkStatus.Expired and not ShareLinkStatus.Revoked;
        if (shouldExpire)
        {
            record.Status = ShareLinkStatus.Expired;
        }

        var shouldTeardown = force
            || record.Status is ShareLinkStatus.Expired
            || record.Status is ShareLinkStatus.Revoked
            || record.Status is ShareLinkStatus.Failed;

        if (!shouldTeardown)
        {
            await _store.UpdateAsync(record, cancellationToken).ConfigureAwait(false);
            return record;
        }

        // The share URL carries the raw token, and it is kept on the record only so
        // the dashboard can offer "copy" while the link is still usable. Once the
        // link is torn down the token is dead weight, so drop it rather than leave
        // it sitting in the store for good.
        record.ShareUrl = null;

        var errors = new List<string>();
        _watchPartyService.ForgetShare(record.Id);

        try
        {
            await _guestUserService.DisableGuestUserAsync(record, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            errors.Add($"disable:{ex.Message}");
            _logger.LogWarning(ex, "GuestAccess: failed to disable guest user for record {RecordId}.", record.Id);
        }

        // While the guest's id is still known: a playlist's share list holds it.
        if (record.Kind == ShareKind.Playlist && record.GuestUserId.HasValue && TryGetItem(record.ItemId) is Playlist playlist)
        {
            try
            {
                await _guestUserService.RevokePlaylistAsync(playlist, record.GuestUserId.Value, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                errors.Add($"playlist:{ex.Message}");
                _logger.LogWarning(ex, "GuestAccess: failed to take the guest off playlist {ItemId} for record {RecordId}.", record.ItemId, record.Id);
            }
        }

        try
        {
            await _guestUserService.DeleteGuestUserAsync(record, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            errors.Add($"delete:{ex.Message}");
            _logger.LogWarning(ex, "GuestAccess: failed to delete guest user for record {RecordId}.", record.Id);
        }

        if (!string.IsNullOrWhiteSpace(record.AllowedTag) && !IsTagStillInUse(record, allRecords, now))
        {
            // Runs even when the shared item is gone: the members of a deleted
            // collection or playlist still carry the tag, and the library search
            // inside RemoveTagTreeAsync finds them without it.
            var item = TryGetItem(record.ItemId);
            try
            {
                var removed = await _itemTagService.RemoveTagTreeAsync(item, record.AllowedTag!, cancellationToken).ConfigureAwait(false);
                record.MetadataTouched |= removed;
            }
            catch (Exception ex)
            {
                errors.Add($"tag:{ex.Message}");
                _logger.LogWarning(ex, "GuestAccess: failed to remove tag {Tag} from record {RecordId}.", record.AllowedTag, record.Id);
            }
        }

        record.CleanupError = errors.Count == 0 ? null : string.Join(" | ", errors);
        await _store.UpdateAsync(record, cancellationToken).ConfigureAwait(false);
        return record;
    }

    private BaseItem? TryGetItem(string itemId)
    {
        if (!Guid.TryParse(itemId, out var id))
        {
            return null;
        }

        return _libraryManager.GetItemById(id);
    }

    private static bool IsTagStillInUse(ShareLinkRecord record, IReadOnlyList<ShareLinkRecord> allRecords, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(record.AllowedTag))
        {
            return false;
        }

        return allRecords.Any(other =>
            other.Id != record.Id
            && string.Equals(other.AllowedTag, record.AllowedTag, StringComparison.OrdinalIgnoreCase)
            && other.ExpiresAtUtc > now
            && other.Status is ShareLinkStatus.Pending
                or ShareLinkStatus.Active
                or ShareLinkStatus.Redeeming
                or ShareLinkStatus.Redeemed);
    }

    // Public entry points: each holds the lifecycle lock (see ShareLinkLock), so no
    // change to a share can interleave with a redemption or another change.

    /// <inheritdoc />
    public Task CleanupAsync(CancellationToken cancellationToken)
        => ShareLinkLock.RunAsync(() => CleanupCoreAsync(cancellationToken), cancellationToken);

    /// <summary>Pushes a live link's expiry to a new time; null when there is no live link with that id.</summary>
    public Task<ShareLinkRecord?> ExtendAsync(Guid id, DateTimeOffset expiresAtUtc, CancellationToken cancellationToken)
        => ShareLinkLock.RunAsync(() => ExtendCoreAsync(id, expiresAtUtc, cancellationToken), cancellationToken);

    /// <summary>Revokes if needed and removes a record. Null: not found; false: kept for a retry; true: removed.</summary>
    public Task<bool?> DeleteAsync(Guid id, CancellationToken cancellationToken)
        => ShareLinkLock.RunAsync(() => DeleteCoreAsync(id, cancellationToken), cancellationToken);

    /// <summary>Ends every live share whose creator may no longer share.</summary>
    public Task<int> EndSharesOfRevokedCreatorsAsync(CancellationToken cancellationToken)
        => ShareLinkLock.RunAsync(() => EndSharesOfRevokedCreatorsCoreAsync(cancellationToken), cancellationToken);

    /// <summary>Tears down every watch party whose SyncPlay group has closed.</summary>
    public Task<int> EndFinishedWatchPartiesAsync(CancellationToken cancellationToken)
        => ShareLinkLock.RunAsync(() => EndFinishedWatchPartiesCoreAsync(cancellationToken), cancellationToken);

    /// <summary>Puts a live share's tag back when Jellyfin has dropped it.</summary>
    public Task HealShareTagAsync(ShareLinkRecord record, CancellationToken cancellationToken)
        => ShareLinkLock.RunAsync(() => HealShareTagCoreAsync(record, cancellationToken), cancellationToken);

    /// <summary>Revokes a share link and immediately runs teardown.</summary>
    public Task<ShareLinkRecord?> RevokeAsync(Guid id, CancellationToken cancellationToken)
        => ShareLinkLock.RunAsync(() => RevokeCoreAsync(id, cancellationToken), cancellationToken);

    /// <summary>Runs cleanup for one record by id.</summary>
    public Task CleanupRecordAsync(Guid id, bool force, CancellationToken cancellationToken)
        => ShareLinkLock.RunAsync(() => CleanupRecordCoreAsync(id, force, cancellationToken), cancellationToken);

    /// <summary>
    /// Revokes every live share and removes every guest account this plugin created,
    /// whatever its record says. Used before disabling or uninstalling the plugin:
    /// once it is gone, nothing would hold guests to their share any more.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>How many live shares were revoked.</returns>
    public Task<int> RevokeAllAsync(CancellationToken cancellationToken)
        => ShareLinkLock.RunAsync(
            async () =>
            {
                var now = DateTimeOffset.UtcNow;
                var live = (await _store.ListAsync(cancellationToken).ConfigureAwait(false))
                    .Where(record => record.Status is ShareLinkStatus.Pending or ShareLinkStatus.Active or ShareLinkStatus.Redeeming or ShareLinkStatus.Redeemed)
                    .ToList();
                foreach (var record in live)
                {
                    await RevokeCoreAsync(record.Id, cancellationToken).ConfigureAwait(false);
                }

                await _guestUserService.PurgeOrphanedGuestUsersAsync(Array.Empty<ShareLinkRecord>(), cancellationToken).ConfigureAwait(false);
                _logger.LogInformation("GuestAccess: revoked all {Count} live share(s) and removed every guest account.", live.Count);
                return live.Count;
            },
            cancellationToken);

    /// <summary>
    /// Tears down whatever is left of a guest whose share is no longer live: its
    /// record when there is one (expired, revoked or failed), or the account itself
    /// when no record accounts for it.
    /// </summary>
    /// <param name="guestUserId">The guest account.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes with the teardown.</returns>
    public Task EndGuestAsync(Guid guestUserId, CancellationToken cancellationToken)
        => ShareLinkLock.RunAsync(
            async () =>
            {
                var records = await _store.ListAsync(cancellationToken).ConfigureAwait(false);
                var owned = records.Where(record => record.GuestUserId.HasValue && record.GuestUserId.Value.Equals(guestUserId)).ToList();
                foreach (var record in owned)
                {
                    await CleanupRecordInternalAsync(record, records, false, cancellationToken).ConfigureAwait(false);
                }

                var live = (await _store.ListAsync(cancellationToken).ConfigureAwait(false))
                    .Where(record => record.Status is ShareLinkStatus.Pending or ShareLinkStatus.Active or ShareLinkStatus.Redeeming or ShareLinkStatus.Redeemed)
                    .ToList();
                await _guestUserService.PurgeOrphanedGuestUsersAsync(live, cancellationToken).ConfigureAwait(false);
            },
            cancellationToken);

    /// <summary>Runs a cleanup pass and drops every finished record.</summary>
    public Task<int> PurgeFinishedAsync(CancellationToken cancellationToken)
        => ShareLinkLock.RunAsync(() => PurgeFinishedCoreAsync(cancellationToken), cancellationToken);
}
