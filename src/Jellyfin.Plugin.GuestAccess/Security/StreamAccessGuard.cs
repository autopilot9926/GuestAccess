using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.GuestAccess.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaInfo;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.GuestAccess.Security;

/// <summary>
/// Closes two holes in Jellyfin's media delivery endpoints.
/// </summary>
/// <remarks>
/// <para>
/// 1. Jellyfin serves <c>/Videos/{id}/stream</c>, <c>/Audio/{id}/stream</c> and subtitle
/// streams to anonymous callers. Item ids are an MD5 of the item type and file path, so
/// anyone who can guess a path can compute an id and download the file without an
/// account. Shared links put the server's address in front of people outside the
/// household, so this matters more once the plugin is in use.
/// </para>
/// <para>
/// 2. Signed-in users are not checked against the item either on those routes (nor on
/// HLS, attachments, lyrics, trickplay): a tag-restricted guest, or a user without
/// access to a library, can stream any item by id. Every other item route answers 404.
/// </para>
/// The filter authenticates the request itself, since anonymous routes do not run the
/// authentication handler, and then requires a user for the anonymous stream routes, or
/// a request that follows a signed-in one (see <see cref="StreamGrantStore"/>), and an
/// item the user can actually open for every media route. Administrators and API keys
/// are left alone. Everything is checked against Jellyfin's own access rules
/// (<see cref="ILibraryManager.GetItemById{T}(Guid, User)"/>), the same check the item
/// pages already make.
/// </remarks>
public sealed class StreamAccessGuard : IAsyncActionFilter
{
    private const string CoreApiAssemblyName = "Jellyfin.Api";
    private const string AuthScheme = "CustomAuthentication";

    /// <summary>Controllers whose actions hand out media bytes for an item.</summary>
    private static readonly HashSet<string> MediaControllers = new(StringComparer.Ordinal)
    {
        "Videos", "Audio", "UniversalAudio", "DynamicHls", "HlsSegment", "Subtitle",
        "VideoAttachments", "Lyrics", "Trickplay", "MediaSegments", "Library"
    };

    /// <summary>Library controller actions that hand out a file; the rest of that controller is not media.</summary>
    private static readonly HashSet<string> LibraryFileActions = new(StringComparer.Ordinal) { "GetDownload", "GetFile" };

    /// <summary>Argument names that carry the id of the item whose bytes are served.</summary>
    private static readonly HashSet<string> ItemArgumentNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "itemId", "routeItemId", "videoId", "mediaSourceId", "routeMediaSourceId"
    };

    private readonly IUserManager _userManager;
    private readonly ILibraryManager _libraryManager;
    private readonly Storage.ShareLinkStore _store;
    private readonly StreamGrantStore _grants;
    private readonly ILogger<StreamAccessGuard> _logger;

    /// <summary>Initializes a new instance of the <see cref="StreamAccessGuard"/> class.</summary>
    public StreamAccessGuard(IUserManager userManager, ILibraryManager libraryManager, Storage.ShareLinkStore store, StreamGrantStore grants, ILogger<StreamAccessGuard> logger)
    {
        _grants = grants;
        _store = store;
        _userManager = userManager;
        _libraryManager = libraryManager;
        _logger = logger;
    }

    /// <summary>Gets a value indicating whether an action is one of Jellyfin's media delivery actions.</summary>
    /// <param name="controller">The controller name.</param>
    /// <param name="action">The action name.</param>
    /// <returns>True for a media route.</returns>
    public static bool IsMediaAction(string controller, string action)
    {
        if (!MediaControllers.Contains(controller))
        {
            return false;
        }

        return !string.Equals(controller, "Library", StringComparison.Ordinal) || LibraryFileActions.Contains(action);
    }

    /// <summary>Gets a value indicating whether Jellyfin serves an action to anonymous callers that should not be.</summary>
    /// <param name="controller">The controller name.</param>
    /// <param name="action">The action name.</param>
    /// <returns>True for a stream route that must require a user.</returns>
    public static bool IsAnonymousStreamAction(string controller, string action)
    {
        return controller switch
        {
            "Videos" => action.StartsWith("GetVideoStream", StringComparison.Ordinal) || action.StartsWith("HeadVideoStream", StringComparison.Ordinal),
            "Audio" => action.StartsWith("GetAudioStream", StringComparison.Ordinal) || action.StartsWith("HeadAudioStream", StringComparison.Ordinal),
            "Subtitle" => action.StartsWith("GetSubtitle", StringComparison.Ordinal) && !action.StartsWith("GetSubtitlePlaylist", StringComparison.Ordinal),
            _ => false
        };
    }

    /// <inheritdoc />
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);

        if (context.ActionDescriptor is not ControllerActionDescriptor descriptor
            || !string.Equals(descriptor.ControllerTypeInfo.Assembly.GetName().Name, CoreApiAssemblyName, StringComparison.Ordinal))
        {
            await next().ConfigureAwait(false);
            return;
        }

        var config = Plugin.Instance?.Configuration ?? new Configuration.PluginConfiguration();
        if (!IsMediaAction(descriptor.ControllerName, descriptor.ActionName))
        {
            var executed = await next().ConfigureAwait(false);
            if (config.RequireAuthenticationForStreams)
            {
                RememberPlayableItems(context, executed);
            }

            return;
        }

        var principal = await ResolvePrincipalAsync(context).ConfigureAwait(false);

        if (principal is null)
        {
            if (config.RequireAuthenticationForStreams
                && IsAnonymousStreamAction(descriptor.ControllerName, descriptor.ActionName)
                && !await FollowsSignedInRequestAsync(context, config).ConfigureAwait(false))
            {
                _logger.LogInformation(
                    "GuestAccess: refused an anonymous {Controller}.{Action} request from {Address}.",
                    descriptor.ControllerName,
                    descriptor.ActionName,
                    context.HttpContext.Connection.RemoteIpAddress);
                context.Result = new UnauthorizedResult();
                return;
            }

            await next().ConfigureAwait(false);
            return;
        }

        if (principal.IsInRole("Administrator") || !TryGetUserId(principal, out var userId))
        {
            await next().ConfigureAwait(false);
            return;
        }

        var user = _userManager.GetUserById(userId);
        if (user is null)
        {
            context.Result = new UnauthorizedResult();
            return;
        }

        var isGuest = string.Equals(user.AuthenticationProviderId, GuestAuthenticationProvider.ProviderId, StringComparison.Ordinal);
        if (isGuest && !await GuestSessionPolicy.HasLiveShareAsync(_store, user.Id, context.HttpContext.RequestAborted).ConfigureAwait(false))
        {
            GuestSessionPolicy.RequestEnd(user.Id);
            context.Result = new UnauthorizedResult();
            return;
        }

        if (!isGuest && !config.EnforceStreamAccessForAllUsers)
        {
            await next().ConfigureAwait(false);
            return;
        }

        foreach (var item in NamedItems(context))
        {
            if (_libraryManager.GetItemById<BaseItem>(item.Id, user) is null)
            {
                _logger.LogInformation(
                    "GuestAccess: refused {UserName} {Controller}.{Action} on an item they cannot open ({ItemId}).",
                    user.Username,
                    descriptor.ControllerName,
                    descriptor.ActionName,
                    item.Id);
                context.Result = new NotFoundResult();
                return;
            }
        }

        await next().ConfigureAwait(false);
    }

    /// <summary>
    /// Records the titles a signed-in client has just been told how to play: the answer
    /// to a playback information request, and any item sent with its media sources, which
    /// is what a client uses to hand a title to an external player.
    /// </summary>
    private void RememberPlayableItems(ActionExecutingContext context, ActionExecutedContext executed)
    {
        if (executed.Exception is not null
            || executed.Result is not ObjectResult { Value: { } value }
            || context.HttpContext.User is not { Identity.IsAuthenticated: true } principal
            || !TryGetUserId(principal, out var userId))
        {
            return;
        }

        var ids = new HashSet<Guid>();
        switch (value)
        {
            case PlaybackInfoResponse { ErrorCode: null } info
                when context.ActionArguments.TryGetValue("itemId", out var argument) && argument is Guid itemId:
                AddPlayable(ids, itemId, info.MediaSources);
                break;
            case BaseItemDto item:
                AddPlayable(ids, item.Id, item.MediaSources);
                break;
            case QueryResult<BaseItemDto> { Items: not null } page:
                foreach (var item in page.Items)
                {
                    AddPlayable(ids, item.Id, item.MediaSources);
                }

                break;
            case IReadOnlyCollection<BaseItemDto> list:
                foreach (var item in list)
                {
                    AddPlayable(ids, item.Id, item.MediaSources);
                }

                break;
        }

        if (ids.Count > 0)
        {
            _grants.Grant(StreamGrantStore.AddressKey(context.HttpContext), userId, ids);
        }
    }

    private static void AddPlayable(HashSet<Guid> ids, Guid itemId, IReadOnlyList<MediaSourceInfo>? sources)
    {
        if (sources is null || sources.Count == 0)
        {
            return;
        }

        ids.Add(itemId);
        foreach (var source in sources)
        {
            if (Guid.TryParse(source.Id, out var sourceId))
            {
                ids.Add(sourceId);
            }
        }
    }

    /// <summary>
    /// Whether a stream request without a token continues what a signed-in client at the
    /// same address was just told to play. The account is checked again now, so a revoked
    /// share, a disabled user or a lost library right ends it on the next request.
    /// </summary>
    private async Task<bool> FollowsSignedInRequestAsync(ActionExecutingContext context, Configuration.PluginConfiguration config)
    {
        // Only for a client that sends no token at all. One that sends a dead token (a
        // revoked guest, a signed-out device) was told no, and stays refused.
        if (PresentsToken(context.HttpContext.Request))
        {
            return false;
        }

        var address = StreamGrantStore.AddressKey(context.HttpContext);
        var items = NamedItems(context).Select(item => item.Id).ToArray();
        foreach (var userId in _grants.FindUsers(address, items))
        {
            var user = _userManager.GetUserById(userId);
            if (user is null || user.HasPermission(PermissionKind.IsDisabled))
            {
                continue;
            }

            var isGuest = string.Equals(user.AuthenticationProviderId, GuestAuthenticationProvider.ProviderId, StringComparison.Ordinal);
            if (isGuest && !await GuestSessionPolicy.HasLiveShareAsync(_store, user.Id, context.HttpContext.RequestAborted).ConfigureAwait(false))
            {
                GuestSessionPolicy.RequestEnd(user.Id);
                continue;
            }

            if ((isGuest || config.EnforceStreamAccessForAllUsers)
                && items.Any(id => _libraryManager.GetItemById<BaseItem>(id, user) is null))
            {
                continue;
            }

            _grants.Renew(address!, userId, items);
            return true;
        }

        return false;
    }

    private static bool PresentsToken(HttpRequest request)
    {
        return request.Query.Keys.Any(key => key.Equals("ApiKey", StringComparison.OrdinalIgnoreCase) || key.Equals("api_key", StringComparison.OrdinalIgnoreCase))
            || request.Headers.ContainsKey("X-Emby-Token")
            || request.Headers.ContainsKey("X-MediaBrowser-Token")
            || request.Headers.Authorization.ToString().Contains("Token=", StringComparison.OrdinalIgnoreCase)
            || request.Headers["X-Emby-Authorization"].ToString().Contains("Token=", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The caller, authenticated by Jellyfin's own scheme. Anonymous routes do not run
    /// the scheme, so it is run here; a request with no or a bad token comes back null.
    /// </summary>
    private static async Task<ClaimsPrincipal?> ResolvePrincipalAsync(ActionExecutingContext context)
    {
        var current = context.HttpContext.User;
        if (current?.Identity?.IsAuthenticated == true)
        {
            return current;
        }

        try
        {
            var result = await context.HttpContext.AuthenticateAsync(AuthScheme).ConfigureAwait(false);
            return result.Succeeded && result.Principal?.Identity?.IsAuthenticated == true ? result.Principal : null;
        }
        catch (InvalidOperationException)
        {
            // No such scheme registered (unit tests, unusual hosts): treat as anonymous.
            return null;
        }
    }

    private IEnumerable<BaseItem> NamedItems(ActionExecutingContext context)
    {
        var seen = new HashSet<Guid>();
        foreach (var (name, argument) in context.ActionArguments)
        {
            if (!ItemArgumentNames.Contains(name))
            {
                continue;
            }

            Guid id;
            switch (argument)
            {
                case Guid guid:
                    id = guid;
                    break;
                case string text when Guid.TryParse(text, out var parsed):
                    id = parsed;
                    break;
                default:
                    continue;
            }

            if (id.Equals(Guid.Empty) || !seen.Add(id))
            {
                continue;
            }

            BaseItem? item;
            try
            {
                item = _libraryManager.GetItemById(id);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "GuestAccess: could not look up {Id}.", id);
                continue;
            }

            // An id that is not a library item (a live stream, a transcode) is not ours to judge.
            if (item is not null)
            {
                yield return item;
            }
        }
    }

    private static bool TryGetUserId(ClaimsPrincipal principal, out Guid userId)
    {
        var claim = principal.FindFirst("Jellyfin-UserId")?.Value ?? principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        return Guid.TryParse(claim, out userId) && !userId.Equals(Guid.Empty);
    }
}
