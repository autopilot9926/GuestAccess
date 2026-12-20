using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Controller.SyncPlay;
using MediaBrowser.Controller.SyncPlay.Requests;
using MediaBrowser.Model.SyncPlay;
using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.GuestAccess.Compat;

/// <summary>
/// What depends on the version of Jellyfin. The plugin is built once per generation:
/// <list type="bullet">
/// <item>10.10 (net8.0): entities in Jellyfin.Data; a SyncPlay group cannot be looked up by id, and creating one returns nothing; a trigger type is a string.</item>
/// <item>10.11 (net9.0): entities moved to Jellyfin.Database.Implementations; <c>IUserManager.Users</c> became <c>GetUsers()</c> in 10.11.9, mid-generation.</item>
/// <item>12.x (net10.0): every version of a video is listed by <c>Video.GetAllVersions()</c>.</item>
/// </list>
/// Everything else the plugin uses is the same in all three, and is checked by building against
/// the oldest release of each generation.
/// </summary>
internal static class JellyfinCompat
{
    // Both names exist within 10.11, so the choice cannot be made when compiling: calling the wrong
    // one would throw MissingMethodException on part of the servers.
    private static readonly Func<IUserManager, IEnumerable<User>> GetUsersInvoker =
        (typeof(IUserManager).GetMethod("GetUsers", Type.EmptyTypes)
            ?? typeof(IUserManager).GetProperty("Users")?.GetMethod
            ?? throw new MissingMethodException(nameof(IUserManager), "GetUsers"))
        .CreateDelegate<Func<IUserManager, IEnumerable<User>>>();

    /// <summary>Lists the users.</summary>
    /// <param name="manager">The user manager.</param>
    /// <returns>The users.</returns>
    public static IReadOnlyList<User> ListUsers(this IUserManager manager) => GetUsersInvoker(manager).ToList();

    /// <summary>Gets the other versions of a video (a 4K and a 1080p file of the same film).</summary>
    /// <param name="video">The video.</param>
    /// <param name="library">The library, to resolve the versions stored beside the file.</param>
    /// <returns>The versions, without the video itself.</returns>
    public static IEnumerable<BaseItem> GetOtherVersions(Video video, ILibraryManager library)
    {
        ArgumentNullException.ThrowIfNull(video);
#if NET10_0_OR_GREATER
        _ = library;
        return video.GetAllVersions().Where(version => version is not null && !version.Id.Equals(video.Id)).Cast<BaseItem>().ToList();
#else
        ArgumentNullException.ThrowIfNull(library);

        // Only the primary version lists the others: from an alternate one, go to it first.
        var primary = video;
        if (Guid.TryParse(video.PrimaryVersionId, out var primaryId) && library.GetItemById(primaryId) is Video found)
        {
            primary = found;
        }

        var versions = new List<BaseItem> { primary };
        versions.AddRange(primary.GetLinkedAlternateVersions());
        foreach (var id in primary.GetLocalAlternateVersionIds())
        {
            if (library.GetItemById(id) is { } version)
            {
                versions.Add(version);
            }
        }

        return versions.Where(version => !version.Id.Equals(video.Id)).GroupBy(version => version.Id).Select(group => group.First()).ToList();
#endif
    }

    /// <summary>Creates the trigger of a task that runs at a fixed interval.</summary>
    /// <param name="interval">The interval.</param>
    /// <returns>The trigger.</returns>
    public static TaskTriggerInfo IntervalTrigger(TimeSpan interval) => new()
    {
#if NET9_0_OR_GREATER
        Type = TaskTriggerInfoType.IntervalTrigger,
#else
        Type = TaskTriggerInfo.TriggerInterval,
#endif
        IntervalTicks = interval.Ticks
    };

    /// <summary>Opens a SyncPlay group with a session in it.</summary>
    /// <param name="syncPlay">The SyncPlay manager.</param>
    /// <param name="session">The session that opens and joins the group.</param>
    /// <param name="name">The group's name.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The group's id.</returns>
    public static Guid NewGroup(ISyncPlayManager syncPlay, SessionInfo session, string name, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(syncPlay);
#if NET9_0_OR_GREATER
        return syncPlay.NewGroup(session, new NewGroupRequest(name), cancellationToken).GroupId;
#else
        // 10.10 returns nothing: the group is the newest one of that name the session can see,
        // and the session is in it.
        syncPlay.NewGroup(session, new NewGroupRequest(name), cancellationToken);
        var group = syncPlay.ListGroups(session, new ListGroupsRequest())
            .Where(candidate => string.Equals(candidate.GroupName, name, StringComparison.Ordinal)
                && candidate.Participants.Contains(session.UserName, StringComparer.OrdinalIgnoreCase))
            .OrderByDescending(candidate => candidate.LastUpdatedAt)
            .FirstOrDefault();
        return group?.GroupId ?? throw new InvalidOperationException("The SyncPlay group was not created.");
#endif
    }

    /// <summary>
    /// Gets a value indicating whether a session can see a SyncPlay group. Jellyfin hides a group
    /// whose queue holds anything the session's user cannot open.
    /// </summary>
    /// <param name="syncPlay">The SyncPlay manager.</param>
    /// <param name="session">The session.</param>
    /// <param name="groupId">The group.</param>
    /// <returns>True when the group exists and the session may join it.</returns>
    public static bool CanSeeGroup(ISyncPlayManager syncPlay, SessionInfo session, Guid groupId)
    {
        ArgumentNullException.ThrowIfNull(syncPlay);
#if NET9_0_OR_GREATER
        return syncPlay.GetGroup(session, groupId) is not null;
#else
        return syncPlay.ListGroups(session, new ListGroupsRequest()).Any(group => group.GroupId.Equals(groupId));
#endif
    }
}
