using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.GuestAccess.Configuration;
using Jellyfin.Plugin.GuestAccess.Models;
using Jellyfin.Plugin.GuestAccess.Security;
using Jellyfin.Plugin.GuestAccess.Services;
using Jellyfin.Plugin.GuestAccess.Storage;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.GuestAccess.Api;

/// <summary>Request body for link creation.</summary>
public sealed class ShareLinkCreateRequest
{
    /// <summary>Gets or sets the Jellyfin item id.</summary>
    public string? ItemId { get; set; }

    /// <summary>Gets or sets an optional expiry in hours.</summary>
    public int? ExpiryHours { get; set; }

    /// <summary>Gets or sets whether the link may be redeemed once only.</summary>
    public bool? OneUse { get; set; }

    /// <summary>Gets or sets whether guests join a SyncPlay group opened in the creator's session.</summary>
    public bool? WatchParty { get; set; }

    /// <summary>Gets or sets whether only the host may pause, seek or change what plays in the party.</summary>
    public bool? HostOnlyControl { get; set; }

    /// <summary>Gets or sets an optional note, such as who the link is for.</summary>
    public string? Label { get; set; }

    /// <summary>Gets or sets how many people may watch a multi-use link at once (0 = no limit, null = plugin setting).</summary>
    public int? MaxViewers { get; set; }
}

/// <summary>Request body for extending a link.</summary>
public sealed class ShareLinkExtendRequest
{
    /// <summary>Gets or sets the number of hours to add to the current expiry.</summary>
    public int? AddHours { get; set; }

    /// <summary>Gets or sets an exact new expiry, as an alternative to <see cref="AddHours"/>.</summary>
    public DateTimeOffset? ExpiresAtUtc { get; set; }
}

/// <summary>Request body of the anonymous open endpoints.</summary>
public sealed class ShareLinkOpenRequest
{
    /// <summary>Gets or sets the raw token from the link's fragment.</summary>
    public string? Token { get; set; }
}

/// <summary>Response to link creation.</summary>
public sealed class ShareLinkCreateResponse
{
    /// <summary>Gets or sets the raw share URL.</summary>
    public string ShareUrl { get; set; } = string.Empty;

    /// <summary>Gets or sets the created record snapshot.</summary>
    public ShareLinkAdminRecordDto Record { get; set; } = new();
}

/// <summary>DTO returned by list and management endpoints.</summary>
public sealed class ShareLinkAdminRecordDto
{
    public Guid Id { get; set; }

    public string ItemId { get; set; } = string.Empty;

    public string ItemNameSnapshot { get; set; } = string.Empty;

    public string? LibraryId { get; set; }

    public Guid? CreatedByUserId { get; set; }

    public string? CreatedByUserName { get; set; }

    public DateTimeOffset CreatedAtUtc { get; set; }

    public DateTimeOffset? RedeemedAtUtc { get; set; }

    public DateTimeOffset ExpiresAtUtc { get; set; }

    public ShareLinkStatus Status { get; set; }

    public Guid? GuestUserId { get; set; }

    public string? GuestUserName { get; set; }

    public string? AllowedTag { get; set; }

    public bool OneUse { get; set; }

    public bool MetadataTouched { get; set; }

    public int CleanupAttempts { get; set; }

    public string? CleanupError { get; set; }

    public string? ShareUrl { get; set; }

    public ShareKind Kind { get; set; }

    public bool WatchParty { get; set; }

    public bool WatchPartyHostOnly { get; set; }

    public string? Label { get; set; }

    public int? MaxViewers { get; set; }

    public int EffectiveMaxViewers { get; set; }

    public int RedemptionCount { get; set; }

    public DateTimeOffset? LastRedeemedAtUtc { get; set; }

    public string? LastRedeemedFrom { get; set; }

    public int ActiveSessions { get; set; }

    public bool IsLive { get; set; }
}

/// <summary>Guest session state returned to the web client.</summary>
public sealed class ShareLinkGuestStateDto
{
    public bool IsGuest { get; set; }

    public string? AllowedItemId { get; set; }

    public Guid? ShareId { get; set; }

    public DateTimeOffset? ExpiresAtUtc { get; set; }

    public bool LockdownEnabled { get; set; }

    public string? HiddenSelectors { get; set; }

    public ShareKind? Kind { get; set; }

    public bool WatchParty { get; set; }

    public bool WatchPartyHostOnly { get; set; }
}

/// <summary>What the create popup needs to know, for whoever is signed in.</summary>
public sealed class ShareLinkCreateOptionsDto
{
    /// <summary>Gets or sets a value indicating whether the caller may create share links.</summary>
    public bool CanShare { get; set; }

    public bool Enabled { get; set; }

    public int DefaultExpiryHours { get; set; }

    public int MaxExpiryHours { get; set; }

    public bool OneUseDefault { get; set; }

    public bool WatchPartyEnabled { get; set; }

    public int MaxConcurrentViewers { get; set; }
}

/// <summary>An installed plugin, as offered in the guard's exception list.</summary>
public sealed class ShareLinkPluginDto
{
    /// <summary>Gets or sets the plugin id.</summary>
    public Guid Id { get; set; }

    /// <summary>Gets or sets the plugin's display name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether guests may currently reach it.</summary>
    public bool AllowedForGuests { get; set; }
}

/// <summary>Figures for the dashboard's overview.</summary>
public sealed class ShareLinkOverviewDto
{
    public bool Enabled { get; set; }

    public int Live { get; set; }

    public int Opened { get; set; }

    public int WatchParties { get; set; }

    public int Finished { get; set; }

    public int Failed { get; set; }

    public int GuestSessions { get; set; }

    public int GuestAccounts { get; set; }

    public DateTimeOffset? NextExpiryUtc { get; set; }

    public string ServerVersion { get; set; } = string.Empty;

    public string PluginVersion { get; set; } = string.Empty;
}

/// <summary>GuestAccess API surface.</summary>
[ApiController]
[Route("GuestAccess")]
public sealed class GuestAccessController : ControllerBase
{
    private const int MaxLabelLength = 120;
    private const int MaxViewersCeiling = 1000;
    private const string OpenPath = "/GuestAccess/Open#";
    private const int MaxOpenBodyBytes = 1024;
    private static readonly TimeSpan ThrottleDelay = TimeSpan.FromSeconds(3);

    private readonly ILibraryManager _libraryManager;
    private readonly ShareLinkCreationService _creationService;
    private readonly ShareLinkCleanupService _cleanupService;
    private readonly ShareLinkRedemptionService _redemptionService;
    private readonly ShareLinkStore _store;
    private readonly WatchPartyService _watchPartyService;
    private readonly IPluginManager _pluginManager;
    private readonly IUserManager _userManager;
    private readonly ISessionManager _sessionManager;
    private readonly ItemTagService _itemTagService;
    private readonly OpenAttemptLimiter _limiter;
    private readonly MediaBrowser.Controller.IServerApplicationHost _appHost;
    private readonly ILogger<GuestAccessController> _logger;

    /// <summary>Initializes a new instance of the <see cref="GuestAccessController"/> class.</summary>
    public GuestAccessController(
        ILibraryManager libraryManager,
        ShareLinkCreationService creationService,
        ShareLinkCleanupService cleanupService,
        ShareLinkRedemptionService redemptionService,
        ShareLinkStore store,
        WatchPartyService watchPartyService,
        IPluginManager pluginManager,
        IUserManager userManager,
        ISessionManager sessionManager,
        ItemTagService itemTagService,
        OpenAttemptLimiter limiter,
        MediaBrowser.Controller.IServerApplicationHost appHost,
        ILogger<GuestAccessController> logger)
    {
        _libraryManager = libraryManager;
        _creationService = creationService;
        _cleanupService = cleanupService;
        _redemptionService = redemptionService;
        _store = store;
        _watchPartyService = watchPartyService;
        _pluginManager = pluginManager;
        _userManager = userManager;
        _sessionManager = sessionManager;
        _itemTagService = itemTagService;
        _limiter = limiter;
        _appHost = appHost;
        _logger = logger;
    }

    private static PluginConfiguration Config => Plugin.Instance?.Configuration ?? new PluginConfiguration();

    /// <summary>Serves the client-side script injected into the web client.</summary>
    [HttpGet("ClientScript")]
    [AllowAnonymous]
    public ActionResult ClientScript()
    {
        SetNoStoreHeaders();
        Response.Headers["X-Content-Type-Options"] = "nosniff";

        var assembly = typeof(GuestAccessController).Assembly;
        var resourceName = assembly.GetManifestResourceNames()
            .FirstOrDefault(name => name.EndsWith(".Web.guestaccess.js", StringComparison.OrdinalIgnoreCase));
        if (resourceName is null)
        {
            return NotFound();
        }

        using var stream = assembly.GetManifestResourceStream(resourceName);
        if (stream is null)
        {
            return NotFound();
        }

        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return Content(reader.ReadToEnd(), "application/javascript; charset=utf-8");
    }

    /// <summary>Creates a new share link for an item.</summary>
    [HttpPost("Admin/Create")]
    [Authorize(AuthenticationSchemes = "CustomAuthentication")]
    public async Task<ActionResult<ShareLinkCreateResponse>> Create([FromBody] ShareLinkCreateRequest request, CancellationToken cancellationToken)
    {
        SetNoStoreHeaders();
        var config = Config;
        if (!TryGetSharer(config, out var sharer))
        {
            return Forbid();
        }

        if (!config.Enabled)
        {
            return StatusCode(503, new { error = "GuestAccess is disabled." });
        }

        if (request is null || string.IsNullOrWhiteSpace(request.ItemId))
        {
            return BadRequest(new { error = "Missing itemId." });
        }

        if (!Guid.TryParse(request.ItemId!.Trim(), out var itemId))
        {
            return BadRequest(new { error = "Invalid itemId." });
        }

        var expiryHours = request.ExpiryHours ?? config.DefaultExpiryHours;
        if (expiryHours <= 0)
        {
            return BadRequest(new { error = "Expiry must be positive." });
        }

        var maxExpiryHours = MaxExpiryHours(config);
        if (expiryHours > maxExpiryHours)
        {
            return BadRequest(new { error = $"Expiry exceeds the configured maximum of {maxExpiryHours} hours." });
        }

        if (request.MaxViewers is < 0 or > MaxViewersCeiling)
        {
            return BadRequest(new { error = $"Viewer limit must be between 0 and {MaxViewersCeiling}." });
        }

        var item = _libraryManager.GetItemById(itemId);

        // An item a regular user cannot open is answered exactly like one that does
        // not exist, so the endpoint cannot be used to probe for ids.
        if (item is null || (sharer is not null && !ShareCreatorPolicy.CanOpen(sharer, item)))
        {
            return NotFound(new { error = "Item not found." });
        }

        var kind = ShareableItemPolicy.Classify(item);
        if (!kind.HasValue)
        {
            _logger.LogWarning(
                "GuestAccess: create rejected, item {ItemId} \"{ItemName}\" is a {ItemType}, which cannot be shared.",
                itemId,
                item.Name,
                item.GetType().Name);
            return BadRequest(new { error = "This can't be shared. Share a title, a track, an album, a photo, a book, a collection, a playlist, a folder or a Live TV channel." });
        }

        // Null for an administrator. For a regular user, the share is held to what
        // they can open: a collection drops the members they cannot see, and anything
        // with a hidden item physically inside it is refused outright.
        Func<BaseItem, bool>? canInclude = null;
        if (sharer is not null)
        {
            canInclude = candidate => ShareCreatorPolicy.CanOpen(sharer, candidate);
            if (!ShareCreatorPolicy.CanShareItem(sharer, item, kind.Value) || !_itemTagService.CanCover(item, canInclude))
            {
                _logger.LogWarning("GuestAccess: create rejected, {UserName} cannot open everything in item {ItemId}.", sharer.Username, itemId);
                return StatusCode(StatusCodes.Status403Forbidden, new { error = "You can't share this: it contains something you don't have access to." });
            }

            var limit = config.MaxLinksPerUser;
            if (limit > 0 && await CountLiveLinksAsync(sharer.Id, cancellationToken).ConfigureAwait(false) >= limit)
            {
                return StatusCode(StatusCodes.Status429TooManyRequests, new { error = $"You already have {limit} active share links. Wait for one to expire, or ask an administrator to revoke one." });
            }
        }

        var watchParty = request.WatchParty == true;
        SessionInfo? hostSession = null;
        var creatorUserId = GetCurrentUserId();
        if (watchParty)
        {
            if (!config.WatchPartyEnabled)
            {
                return BadRequest(new { error = "Watch parties are turned off in the GuestAccess settings." });
            }

            if (sharer is not null && !ShareCreatorPolicy.CanHostWatchParty(sharer))
            {
                return StatusCode(StatusCodes.Status403Forbidden, new { error = "Your account is not allowed to start SyncPlay groups." });
            }

            if (!ShareableItemPolicy.SupportsWatchParty(kind.Value))
            {
                return BadRequest(new { error = "Only something that plays can be watched together." });
            }

            hostSession = await _watchPartyService.GetRequestSessionAsync(HttpContext, creatorUserId).ConfigureAwait(false);
            if (hostSession is null)
            {
                return BadRequest(new { error = "Start the watch party from the web client, so it can open a SyncPlay group for you." });
            }
        }

        try
        {
            var oneUse = request.OneUse ?? config.OneUseDefault;
            var creation = await _creationService.CreateAsync(
                item,
                creatorUserId,
                expiryHours,
                oneUse,
                watchParty,
                request.HostOnlyControl ?? true,
                canInclude,
                cancellationToken).ConfigureAwait(false);

            if (hostSession is not null)
            {
                try
                {
                    creation.Record.WatchPartyGroupId = _watchPartyService.StartGroup(hostSession, item.Name ?? string.Empty, cancellationToken);
                }
                catch (Exception ex)
                {
                    // A party without a group would be torn down on first use anyway;
                    // do it now and say so, rather than hand out a dead link.
                    _logger.LogWarning(ex, "GuestAccess: could not open a SyncPlay group for record {RecordId}.", creation.Record.Id);
                    await _cleanupService.RevokeAsync(creation.Record.Id, cancellationToken).ConfigureAwait(false);
                    return StatusCode(500, new { error = "Could not open a SyncPlay group for the watch party." });
                }
            }

            var shareUrl = BuildShareUrl(Request, creation.RawToken);
            creation.Record.ShareUrl = config.KeepShareUrlForRecopy ? shareUrl : null;
            creation.Record.Label = CleanLabel(request.Label);
            creation.Record.MaxViewers = request.MaxViewers;
            await _store.UpdateAsync(creation.Record, cancellationToken).ConfigureAwait(false);

            _logger.LogInformation(
                "GuestAccess: {UserName} created link {RecordId} for \"{ItemName}\", expires {ExpiresAt:u}.",
                sharer?.Username ?? GetCurrentUserName() ?? "API key",
                creation.Record.Id,
                creation.Record.ItemNameSnapshot,
                creation.Record.ExpiresAtUtc);

            var dto = ToDto(creation.Record, sharer is null);
            dto.ShareUrl = shareUrl;
            return Ok(new ShareLinkCreateResponse
            {
                ShareUrl = shareUrl,
                Record = dto
            });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "GuestAccess: create failed for item {ItemId}.", itemId);
            return StatusCode(500, new { error = "Failed to create share link." });
        }
    }

    /// <summary>
    /// Puts the calling guest's session into their watch party. The group comes from
    /// the share the guest account belongs to, never from the request.
    /// </summary>
    [HttpPost("WatchParty/Join")]
    [Authorize(AuthenticationSchemes = "CustomAuthentication")]
    public async Task<ActionResult> JoinWatchParty(CancellationToken cancellationToken)
    {
        SetNoStoreHeaders();
        if (!Config.Enabled)
        {
            return StatusCode(503, new { error = "GuestAccess is disabled." });
        }

        var result = await _watchPartyService.JoinAsync(GetCurrentUserId(), HttpContext, cancellationToken).ConfigureAwait(false);
        return result switch
        {
            WatchPartyJoinResult.Joined => Ok(new { status = "joined" }),
            WatchPartyJoinResult.Ended => StatusCode(StatusCodes.Status410Gone, new { status = "ended" }),
            WatchPartyJoinResult.NotShared => Conflict(new { status = "notShared" }),
            WatchPartyJoinResult.NotConnected => StatusCode(425, new { status = "notConnected" }),
            _ => NotFound(new { status = "notAParty" })
        };
    }

    /// <summary>
    /// Tells the web client whether the signed-in user may share, and with which
    /// defaults. Regular users cannot read the plugin configuration, so the few
    /// values the create popup needs are answered here.
    /// </summary>
    [HttpGet("CreateOptions")]
    [Authorize(AuthenticationSchemes = "CustomAuthentication")]
    public ActionResult<ShareLinkCreateOptionsDto> CreateOptions()
    {
        SetNoStoreHeaders();
        var config = Config;
        if (!TryGetSharer(config, out var sharer))
        {
            return Ok(new ShareLinkCreateOptionsDto());
        }

        return Ok(new ShareLinkCreateOptionsDto
        {
            CanShare = true,
            Enabled = config.Enabled,
            DefaultExpiryHours = config.DefaultExpiryHours,
            MaxExpiryHours = MaxExpiryHours(config),
            OneUseDefault = config.OneUseDefault,
            WatchPartyEnabled = config.WatchPartyEnabled && (sharer is null || ShareCreatorPolicy.CanHostWatchParty(sharer)),
            MaxConcurrentViewers = config.MaxConcurrentViewers
        });
    }

    /// <summary>Lists share links: all of them for an administrator, a regular user's own otherwise.</summary>
    [HttpGet("Admin/List")]
    [Authorize(AuthenticationSchemes = "CustomAuthentication")]
    public async Task<ActionResult<IEnumerable<ShareLinkAdminRecordDto>>> List(CancellationToken cancellationToken)
    {
        SetNoStoreHeaders();
        if (!TryGetSharer(Config, out var sharer))
        {
            return Forbid();
        }

        var records = await _store.ListAsync(cancellationToken).ConfigureAwait(false);
        if (sharer is not null)
        {
            return Ok(records
                .Where(record => IsOwnedBy(record, sharer.Id))
                .Select(record => Rebase(ToDto(record, false)))
                .ToArray());
        }

        return Ok(records.Select(record => Rebase(ToDto(record, true))).ToArray());
    }

    /// <summary>Revokes a share link and triggers cleanup.</summary>
    [HttpPost("Admin/Revoke/{id:guid}")]
    [Authorize(AuthenticationSchemes = "CustomAuthentication")]
    public async Task<ActionResult<ShareLinkAdminRecordDto>> Revoke(Guid id, CancellationToken cancellationToken)
    {
        SetNoStoreHeaders();
        if (!TryGetSharer(Config, out var sharer))
        {
            return Forbid();
        }

        if (!await CanManageAsync(sharer, id, cancellationToken).ConfigureAwait(false))
        {
            return NotFound(new { error = "Share link not found." });
        }

        var record = await _cleanupService.RevokeAsync(id, cancellationToken).ConfigureAwait(false);
        if (record is null)
        {
            return NotFound(new { error = "Share link not found." });
        }

        _logger.LogInformation("GuestAccess: link {RecordId} revoked by {UserName}.", id, sharer?.Username ?? GetCurrentUserName() ?? "API key");
        return Ok(ToDto(record, sharer is null));
    }

    /// <summary>Pushes a live link's expiry further out, within the configured maximum.</summary>
    [HttpPost("Admin/Extend/{id:guid}")]
    [Authorize(AuthenticationSchemes = "CustomAuthentication")]
    public async Task<ActionResult<ShareLinkAdminRecordDto>> Extend(Guid id, [FromBody] ShareLinkExtendRequest request, CancellationToken cancellationToken)
    {
        SetNoStoreHeaders();
        var config = Config;
        if (!TryGetSharer(config, out var sharer))
        {
            return Forbid();
        }

        if (!await CanManageAsync(sharer, id, cancellationToken).ConfigureAwait(false))
        {
            return NotFound(new { error = "Share link not found." });
        }

        var existing = await _store.GetByIdAsync(id, cancellationToken).ConfigureAwait(false);
        if (existing is null)
        {
            return NotFound(new { error = "Share link not found." });
        }

        var now = DateTimeOffset.UtcNow;
        DateTimeOffset target;
        if (request?.ExpiresAtUtc is { } exact)
        {
            target = exact.ToUniversalTime();
        }
        else if (request?.AddHours is { } hours && hours > 0)
        {
            target = (existing.ExpiresAtUtc > now ? existing.ExpiresAtUtc : now).AddHours(hours);
        }
        else
        {
            return BadRequest(new { error = "Give a number of hours to add or a new expiry date." });
        }

        var ceiling = now.AddHours(MaxExpiryHours(config));
        if (target <= now.AddMinutes(1))
        {
            return BadRequest(new { error = "The new expiry must be in the future." });
        }

        if (target > ceiling)
        {
            return BadRequest(new { error = $"The new expiry exceeds the configured maximum of {MaxExpiryHours(config)} hours from now." });
        }

        var record = await _cleanupService.ExtendAsync(id, target, cancellationToken).ConfigureAwait(false);
        if (record is null)
        {
            return Conflict(new { error = "Only a link that can still be opened can be extended." });
        }

        return Ok(Rebase(ToDto(record, sharer is null)));
    }

    /// <summary>Revokes a link if needed and removes its record.</summary>
    [HttpPost("Admin/Delete/{id:guid}")]
    [Authorize(AuthenticationSchemes = "CustomAuthentication")]
    public async Task<ActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        SetNoStoreHeaders();
        if (!TryGetSharer(Config, out var sharer))
        {
            return Forbid();
        }

        if (!await CanManageAsync(sharer, id, cancellationToken).ConfigureAwait(false))
        {
            return NotFound(new { error = "Share link not found." });
        }

        var outcome = await _cleanupService.DeleteAsync(id, cancellationToken).ConfigureAwait(false);
        return outcome switch
        {
            null => NotFound(new { error = "Share link not found." }),
            false => Ok(new { deleted = false, pending = true }),
            _ => Ok(new { deleted = true })
        };
    }

    /// <summary>Removes revoked, expired and failed share links from the store.</summary>
    [HttpPost("Admin/Cleanup")]
    [Authorize(AuthenticationSchemes = "CustomAuthentication")]
    public async Task<ActionResult> Cleanup(CancellationToken cancellationToken)
    {
        SetNoStoreHeaders();
        if (!User.IsInRole("Administrator"))
        {
            return Forbid();
        }

        var removed = await _cleanupService.PurgeFinishedAsync(cancellationToken).ConfigureAwait(false);
        return Ok(new { removed });
    }

    /// <summary>Revokes every live link and removes every guest account (before disabling the plugin).</summary>
    [HttpPost("Admin/RevokeAll")]
    [Authorize(AuthenticationSchemes = "CustomAuthentication")]
    public async Task<ActionResult> RevokeAll(CancellationToken cancellationToken)
    {
        SetNoStoreHeaders();
        if (!User.IsInRole("Administrator"))
        {
            return Forbid();
        }

        var revoked = await _cleanupService.RevokeAllAsync(cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("GuestAccess: {UserName} revoked all links.", GetCurrentUserName() ?? "API key");
        return Ok(new { revoked });
    }

    /// <summary>Figures for the top of the dashboard.</summary>
    [HttpGet("Admin/Overview")]
    [Authorize(AuthenticationSchemes = "CustomAuthentication")]
    public async Task<ActionResult<ShareLinkOverviewDto>> Overview(CancellationToken cancellationToken)
    {
        SetNoStoreHeaders();
        if (!User.IsInRole("Administrator"))
        {
            return Forbid();
        }

        var now = DateTimeOffset.UtcNow;
        var records = await _store.ListAsync(cancellationToken).ConfigureAwait(false);
        var live = records.Where(record => IsLive(record, now)).ToList();
        var guestIds = live.Where(record => record.GuestUserId.HasValue).Select(record => record.GuestUserId!.Value).ToHashSet();

        return Ok(new ShareLinkOverviewDto
        {
            Enabled = Config.Enabled,
            Live = live.Count,
            Opened = live.Count(record => record.RedemptionCount > 0 || record.RedeemedAtUtc.HasValue),
            WatchParties = live.Count(record => record.WatchParty),
            Finished = records.Count(record => record.Status is ShareLinkStatus.Expired or ShareLinkStatus.Revoked || (!IsLive(record, now) && record.Status != ShareLinkStatus.Failed)),
            Failed = records.Count(record => record.Status == ShareLinkStatus.Failed),
            GuestSessions = _sessionManager.Sessions.Count(session => guestIds.Contains(session.UserId)),
            GuestAccounts = _userManager.GetUsers().Count(user => string.Equals(user.AuthenticationProviderId, GuestAuthenticationProvider.ProviderId, StringComparison.Ordinal)),
            NextExpiryUtc = live.Count == 0 ? null : live.Min(record => record.ExpiresAtUtc),
            ServerVersion = _appHost.ApplicationVersionString,
            PluginVersion = typeof(GuestAccessController).Assembly.GetName().Version?.ToString() ?? string.Empty
        });
    }

    /// <summary>
    /// Lists the installed plugins so the config page can offer them as guard
    /// exceptions. GuestAccess itself is left out: it is always reachable, since the
    /// guest's browser fetches the lockdown script and guest state from it.
    /// </summary>
    [HttpGet("Admin/Plugins")]
    [Authorize(AuthenticationSchemes = "CustomAuthentication")]
    public ActionResult<IEnumerable<ShareLinkPluginDto>> Plugins()
    {
        SetNoStoreHeaders();
        if (!User.IsInRole("Administrator"))
        {
            return Forbid();
        }

        var allowed = Config.GuestAllowedPluginIds ?? Array.Empty<string>();
        var ownId = Plugin.Instance?.Id;

        var plugins = _pluginManager.Plugins
            .Where(plugin => !ownId.HasValue || plugin.Id != ownId.Value)
            .Select(plugin => new ShareLinkPluginDto
            {
                Id = plugin.Id,
                Name = plugin.Name,
                AllowedForGuests = allowed.Any(value => Guid.TryParse(value, out var parsed) && parsed == plugin.Id)
            })
            .OrderBy(plugin => plugin.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return Ok(plugins);
    }

    /// <summary>Returns the guest session state for the current authenticated user.</summary>
    [HttpGet("GuestState")]
    [Authorize(AuthenticationSchemes = "CustomAuthentication")]
    public async Task<ActionResult<ShareLinkGuestStateDto>> GuestState(CancellationToken cancellationToken)
    {
        SetNoStoreHeaders();

        var config = Config;
        var currentUserId = GetCurrentUserId();
        var currentUserName = GetCurrentUserName();

        if (currentUserId != Guid.Empty || !string.IsNullOrWhiteSpace(currentUserName))
        {
            var records = await _store.ListAsync(cancellationToken).ConfigureAwait(false);
            var match = records.FirstOrDefault(record =>
                !IsExpired(record) &&
                IsGuestSessionStatus(record.Status) &&
                (
                    (currentUserId != Guid.Empty && record.GuestUserId.HasValue && record.GuestUserId.Value == currentUserId) ||
                    (!string.IsNullOrWhiteSpace(currentUserName) &&
                     !string.IsNullOrWhiteSpace(record.GuestUserName) &&
                     string.Equals(record.GuestUserName, currentUserName, StringComparison.OrdinalIgnoreCase))
                ));

            if (match is not null)
            {
                await _cleanupService.HealShareTagAsync(match, cancellationToken).ConfigureAwait(false);
                return Ok(new ShareLinkGuestStateDto
                {
                    IsGuest = true,
                    AllowedItemId = match.ItemId,
                    ShareId = match.Id,
                    ExpiresAtUtc = match.ExpiresAtUtc,
                    LockdownEnabled = config.GuestModeLockdownEnabled,
                    HiddenSelectors = config.GuestHiddenSelectors,
                    Kind = match.Kind,
                    WatchParty = match.WatchParty,
                    WatchPartyHostOnly = match.WatchPartyHostOnly
                });
            }
        }

        return Ok(new ShareLinkGuestStateDto
        {
            IsGuest = false,
            LockdownEnabled = config.GuestModeLockdownEnabled,
            HiddenSelectors = config.GuestHiddenSelectors
        });
    }

    /// <summary>
    /// The page every share link opens. It carries no token: the token is in the URL
    /// fragment, which the browser keeps to itself, and the page posts it back below.
    /// </summary>
    [HttpGet("Open")]
    [AllowAnonymous]
    public ActionResult Open()
    {
        SetNoStoreHeaders();
        var nonceBytes = new byte[18];
        RandomNumberGenerator.Fill(nonceBytes);
        var nonce = Convert.ToBase64String(nonceBytes);

        Response.Headers["Content-Security-Policy"] =
            $"default-src 'none'; script-src 'nonce-{nonce}'; style-src 'unsafe-inline'; connect-src 'self'; img-src 'self' data:; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
        Response.Headers["Referrer-Policy"] = "no-referrer";
        Response.Headers["X-Frame-Options"] = "DENY";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
        return Content(ShareLinkRedemptionService.BuildOpenPageHtml(Request, nonce), "text/html; charset=utf-8");
    }

    /// <summary>Tells the open page whether a token can be used, without spending it.</summary>
    [HttpPost("Open/Check")]
    [AllowAnonymous]
    public async Task<ActionResult> OpenCheck(CancellationToken cancellationToken)
    {
        SetNoStoreHeaders();
        var request = await ReadOpenRequestAsync(cancellationToken).ConfigureAwait(false);
        if (request is null)
        {
            return StatusCode(StatusCodes.Status413PayloadTooLarge, new { status = "unavailable" });
        }

        var address = ClientAddress();
        await SlowDownIfNeededAsync(address, cancellationToken).ConfigureAwait(false);

        var token = request?.Token;
        if (!ShareTokenService.IsCanonicalToken(token)
            || !await _redemptionService.LooksRedeemableAsync(token, cancellationToken).ConfigureAwait(false))
        {
            _limiter.RecordFailure(address);
            return Ok(new { status = "unavailable" });
        }

        return Ok(new { status = "ok" });
    }

    /// <summary>Redeems a token and hands back the guest session for the open page to store.</summary>
    [HttpPost("Open/Redeem")]
    [AllowAnonymous]
    public async Task<ActionResult> OpenRedeem(CancellationToken cancellationToken)
    {
        SetNoStoreHeaders();
        var request = await ReadOpenRequestAsync(cancellationToken).ConfigureAwait(false);
        if (request is null)
        {
            return StatusCode(StatusCodes.Status413PayloadTooLarge, new { status = "unavailable" });
        }

        var address = ClientAddress();
        await SlowDownIfNeededAsync(address, cancellationToken).ConfigureAwait(false);

        var token = request?.Token;
        if (!ShareTokenService.IsCanonicalToken(token))
        {
            _limiter.RecordFailure(address);
            return Ok(new { status = "unavailable" });
        }

        var result = await _redemptionService.RedeemAsync(token, Request, cancellationToken).ConfigureAwait(false);
        if (result.AtCapacity)
        {
            return Ok(new { status = "busy" });
        }

        if (result.Session is null)
        {
            _limiter.RecordFailure(address);
            return Ok(new { status = "unavailable" });
        }

        return Ok(new
        {
            status = "ok",
            accessToken = result.Session.AccessToken,
            userId = result.Session.UserId,
            deviceId = result.Session.DeviceId,
            landingUrl = result.Session.LandingUrl
        });
    }

    /// <summary>
    /// Works out who is asking. False when they may not share at all. On true,
    /// <paramref name="sharer"/> is null for an administrator (or an API key, which
    /// has no user) and the user themselves for a regular user allowed to share.
    /// </summary>
    private bool TryGetSharer(PluginConfiguration config, out User? sharer)
    {
        sharer = null;
        if (User.IsInRole("Administrator"))
        {
            return true;
        }

        var userId = GetCurrentUserId();
        var user = userId == Guid.Empty ? null : _userManager.GetUserById(userId);
        if (!ShareCreatorPolicy.CanCreate(config, user))
        {
            return false;
        }

        sharer = user;
        return true;
    }

    /// <summary>
    /// An administrator manages every link; a regular user only their own. Someone
    /// else's link is answered as missing, so ids cannot be probed.
    /// </summary>
    private async Task<bool> CanManageAsync(User? sharer, Guid id, CancellationToken cancellationToken)
    {
        if (sharer is null)
        {
            return true;
        }

        var existing = await _store.GetByIdAsync(id, cancellationToken).ConfigureAwait(false);
        return existing is not null && IsOwnedBy(existing, sharer.Id);
    }

    private static bool IsOwnedBy(ShareLinkRecord record, Guid userId)
    {
        return record.CreatedByUserId.HasValue && record.CreatedByUserId.Value.Equals(userId);
    }

    private async Task<int> CountLiveLinksAsync(Guid userId, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var records = await _store.ListAsync(cancellationToken).ConfigureAwait(false);
        return records.Count(record => IsOwnedBy(record, userId) && IsLive(record, now));
    }

    private static bool IsLive(ShareLinkRecord record, DateTimeOffset now)
    {
        return record.ExpiresAtUtc > now
            && record.Status is ShareLinkStatus.Pending or ShareLinkStatus.Active or ShareLinkStatus.Redeeming or ShareLinkStatus.Redeemed;
    }

    private static int MaxExpiryHours(PluginConfiguration config)
    {
        return config.MaxExpiryHours > 0 ? config.MaxExpiryHours : 720;
    }

    private static string? CleanLabel(string? label)
    {
        if (string.IsNullOrWhiteSpace(label))
        {
            return null;
        }

        var cleaned = new string(label.Where(ch => !char.IsControl(ch)).ToArray()).Trim();
        if (cleaned.Length > MaxLabelLength)
        {
            cleaned = cleaned[..MaxLabelLength];
        }

        return cleaned.Length == 0 ? null : cleaned;
    }

    /// <summary>
    /// Rebuilds a stored share URL on the address the caller is using. The stored one
    /// took its host from the creator's request, which is not necessarily the address
    /// whoever reads the list should be handed.
    /// </summary>
    private ShareLinkAdminRecordDto Rebase(ShareLinkAdminRecordDto dto)
    {
        var url = dto.ShareUrl;
        if (string.IsNullOrEmpty(url))
        {
            return dto;
        }

        var index = url.LastIndexOf(OpenPath, StringComparison.Ordinal);
        dto.ShareUrl = index < 0
            ? null
            : BuildShareUrl(Request, url[(index + OpenPath.Length)..]);
        return dto;
    }

    private ShareLinkAdminRecordDto ToDto(ShareLinkRecord record, bool forAdministrator)
    {
        var now = DateTimeOffset.UtcNow;
        var pluginWideViewers = Config.MaxConcurrentViewers;
        var activeSessions = record.GuestUserId.HasValue && IsLive(record, now)
            ? _sessionManager.Sessions.Count(session => session.UserId.Equals(record.GuestUserId.Value))
            : 0;

        var dto = new ShareLinkAdminRecordDto
        {
            Id = record.Id,
            ItemId = record.ItemId,
            ItemNameSnapshot = record.ItemNameSnapshot,
            CreatedByUserId = record.CreatedByUserId,
            CreatedAtUtc = record.CreatedAtUtc,
            RedeemedAtUtc = record.RedeemedAtUtc,
            ExpiresAtUtc = record.ExpiresAtUtc,
            Status = record.Status,
            OneUse = record.OneUse,
            ShareUrl = IsLive(record, now) ? record.ShareUrl : null,
            Kind = record.Kind,
            WatchParty = record.WatchParty,
            WatchPartyHostOnly = record.WatchPartyHostOnly,
            Label = record.Label,
            MaxViewers = record.MaxViewers,
            EffectiveMaxViewers = record.EffectiveMaxViewers(pluginWideViewers),
            RedemptionCount = record.RedemptionCount,
            LastRedeemedAtUtc = record.LastRedeemedAtUtc,
            ActiveSessions = activeSessions,
            IsLive = IsLive(record, now)
        };

        if (!forAdministrator)
        {
            // A regular user sees what they need to manage their own links, not the
            // guest account, the tag, addresses or the server's cleanup errors.
            return dto;
        }

        dto.LibraryId = record.LibraryId;
        dto.CreatedByUserName = record.CreatedByUserId.HasValue
            ? _userManager.GetUserById(record.CreatedByUserId.Value)?.Username
            : null;
        dto.GuestUserId = record.GuestUserId;
        dto.GuestUserName = record.GuestUserName;
        dto.AllowedTag = record.AllowedTag;
        dto.MetadataTouched = record.MetadataTouched;
        dto.CleanupAttempts = record.CleanupAttempts;
        dto.CleanupError = record.CleanupError;
        dto.LastRedeemedFrom = record.LastRedeemedFrom;
        return dto;
    }

    private Guid GetCurrentUserId()
    {
        var claim = User.FindFirst("Jellyfin-UserId")?.Value ?? User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        return Guid.TryParse(claim, out var id) ? id : Guid.Empty;
    }

    private string? GetCurrentUserName()
    {
        return User.FindFirst("Jellyfin-UserName")?.Value
            ?? User.FindFirst(ClaimTypes.Name)?.Value
            ?? User.Identity?.Name;
    }

    /// <summary>
    /// An address over its failure allowance is slowed down, not refused. A 256-bit token
    /// cannot be guessed anyway, so a hard block would buy nothing against guessing and
    /// would let anyone sharing the address (a NAT, or every visitor when the reverse
    /// proxy is not declared to Jellyfin) lock real guests out.
    /// </summary>
    /// <summary>
    /// Reads the open endpoints' tiny JSON body by hand, at most <see cref="MaxOpenBodyBytes"/>.
    /// Model binding would read any size first, and a size attribute makes Jellyfin log
    /// an error for every oversized request, which anyone could use to flood the log.
    /// Null means too large; an unreadable body comes back as an empty request.
    /// </summary>
    private async Task<ShareLinkOpenRequest?> ReadOpenRequestAsync(CancellationToken cancellationToken)
    {
        if (Request.ContentLength > MaxOpenBodyBytes)
        {
            return null;
        }

        var buffer = new byte[MaxOpenBodyBytes + 1];
        var total = 0;
        int read;
        while (total < buffer.Length
            && (read = await Request.Body.ReadAsync(buffer.AsMemory(total, buffer.Length - total), cancellationToken).ConfigureAwait(false)) > 0)
        {
            total += read;
        }

        if (total > MaxOpenBodyBytes)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(buffer.AsMemory(0, total));
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (string.Equals(property.Name, "token", StringComparison.OrdinalIgnoreCase) && property.Value.ValueKind == JsonValueKind.String)
                {
                    return new ShareLinkOpenRequest { Token = property.Value.GetString() };
                }
            }
        }
        catch (JsonException)
        {
            // Not JSON: treated as no token at all.
        }
        catch (InvalidOperationException)
        {
            // Not an object.
        }

        return new ShareLinkOpenRequest();
    }

    private async Task SlowDownIfNeededAsync(string? address, CancellationToken cancellationToken)
    {
        if (_limiter.IsBlocked(address, Config.MaxFailedOpensPerAddress))
        {
            await Task.Delay(ThrottleDelay, cancellationToken).ConfigureAwait(false);
        }
    }

    private string? ClientAddress()
    {
        return HttpContext.Connection.RemoteIpAddress?.ToString();
    }

    private static bool IsExpired(ShareLinkRecord record)
    {
        return record.ExpiresAtUtc <= DateTimeOffset.UtcNow;
    }

    private static bool IsGuestSessionStatus(ShareLinkStatus status)
    {
        return status is ShareLinkStatus.Active or ShareLinkStatus.Redeeming or ShareLinkStatus.Redeemed;
    }

    private void SetNoStoreHeaders()
    {
        Response.Headers["Cache-Control"] = "no-store, no-cache, max-age=0, must-revalidate";
        Response.Headers["Pragma"] = "no-cache";
    }

    /// <summary>Gets a value indicating whether a configured public address is a plain absolute http(s) URL.</summary>
    /// <param name="value">The configured value.</param>
    /// <returns>True when it can be used to build links.</returns>
    public static bool IsUsableBaseUrl(string? value)
    {
        return !string.IsNullOrWhiteSpace(value)
            && Uri.TryCreate(value, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            && string.IsNullOrEmpty(uri.Query)
            && string.IsNullOrEmpty(uri.Fragment)
            && string.IsNullOrEmpty(uri.UserInfo);
    }

    private static string BuildShareUrl(HttpRequest request, string rawToken)
    {
        var config = Config;
        // The override is only used when it is a plain absolute http(s) address: anything
        // else (a typo, a javascript: or data: URL) falls back to the request's own address.
        var overrideUrl = config.PublicBaseUrlOverride?.Trim();
        var baseUrl = IsUsableBaseUrl(overrideUrl)
            ? overrideUrl!.TrimEnd('/')
            : $"{request.Scheme}://{request.Host}{request.PathBase}";

        // The token is base64url, so it needs no escaping, and in the fragment it is
        // never sent to the server or any proxy in front of it.
        return $"{baseUrl.TrimEnd('/')}{OpenPath}{rawToken}";
    }
}
