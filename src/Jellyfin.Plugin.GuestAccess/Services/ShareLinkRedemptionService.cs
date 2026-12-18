using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.GuestAccess.Models;
using Jellyfin.Plugin.GuestAccess.Security;
using Jellyfin.Plugin.GuestAccess.Storage;
using MediaBrowser.Controller.Authentication;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Controller.Session;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.GuestAccess.Services;

/// <summary>What a successful redemption hands the guest's browser.</summary>
public sealed class GuestSessionGrant
{
    /// <summary>Gets the Jellyfin access token minted for the guest.</summary>
    public string AccessToken { get; init; } = string.Empty;

    /// <summary>Gets the guest user id, in the 32-digit form jellyfin-web stores.</summary>
    public string UserId { get; init; } = string.Empty;

    /// <summary>Gets the device id the token was minted for.</summary>
    public string DeviceId { get; init; } = string.Empty;

    /// <summary>Gets the web-client URL the guest lands on, without the server id.</summary>
    public string LandingUrl { get; init; } = string.Empty;
}

/// <summary>Outcome of a redemption attempt.</summary>
public sealed class ShareLinkRedemptionResult
{
    /// <summary>Gets the guest session when one was minted, otherwise null.</summary>
    public GuestSessionGrant? Session { get; init; }

    /// <summary>
    /// Gets a value indicating whether the link is valid but already has as many
    /// viewers as it is allowed to have.
    /// </summary>
    public bool AtCapacity { get; init; }
}

/// <summary>Handles public share-link redemption.</summary>
public sealed class ShareLinkRedemptionService
{
    private readonly ILibraryManager _libraryManager;
    private readonly ShareLinkStore _store;
    private readonly ShareTokenService _tokenService;
    private readonly ItemTagService _itemTagService;
    private readonly JellyfinGuestUserService _guestUserService;
    private readonly ShareLinkCleanupService _cleanupService;
    private readonly WatchPartyService _watchPartyService;
    private readonly ISessionManager _sessionManager;
    private readonly IUserManager _userManager;
    private readonly ILogger<ShareLinkRedemptionService> _logger;

    /// <summary>Initializes a new instance of the <see cref="ShareLinkRedemptionService"/> class.</summary>
    public ShareLinkRedemptionService(
        ILibraryManager libraryManager,
        ShareLinkStore store,
        ShareTokenService tokenService,
        ItemTagService itemTagService,
        JellyfinGuestUserService guestUserService,
        ShareLinkCleanupService cleanupService,
        WatchPartyService watchPartyService,
        ISessionManager sessionManager,
        IUserManager userManager,
        ILogger<ShareLinkRedemptionService> logger)
    {
        _libraryManager = libraryManager;
        _store = store;
        _tokenService = tokenService;
        _itemTagService = itemTagService;
        _guestUserService = guestUserService;
        _cleanupService = cleanupService;
        _watchPartyService = watchPartyService;
        _sessionManager = sessionManager;
        _userManager = userManager;
        _logger = logger;
    }

    /// <summary>
    /// Whether a token names a link that is still worth trying to redeem. Reads only:
    /// it is what answers the link's first page, which must not spend a one-use link
    /// before the visitor has agreed to continue. Redemption checks everything again,
    /// and ends a link this lets through when it has to.
    /// </summary>
    public async Task<bool> LooksRedeemableAsync(string rawToken, CancellationToken cancellationToken)
    {
        var tokenHash = await _tokenService.HashTokenAsync(rawToken, cancellationToken).ConfigureAwait(false);
        if (tokenHash is null)
        {
            return false;
        }

        var record = await _store.GetByTokenHashAsync(tokenHash, cancellationToken).ConfigureAwait(false);
        return record is not null
            && record.ExpiresAtUtc > DateTimeOffset.UtcNow
            && record.Status != ShareLinkStatus.Revoked
            && record.Status != ShareLinkStatus.Failed
            && !(record.OneUse && record.Status == ShareLinkStatus.Redeemed);
    }

    /// <summary>Redeems a token and returns the redemption result.</summary>
    public async Task<ShareLinkRedemptionResult> RedeemAsync(string rawToken, HttpRequest request, CancellationToken cancellationToken)
    {
        // Under the lifecycle lock: two redemptions of a one-use token cannot both mint
        // a session, and a revoke can never interleave with a redemption and be undone.
        return await ShareLinkLock.RunAsync(() => RedeemInternalAsync(rawToken, request, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Runs a single redemption; callers must hold <see cref="ShareLinkLock"/>.</summary>
    private async Task<ShareLinkRedemptionResult> RedeemInternalAsync(string rawToken, HttpRequest request, CancellationToken cancellationToken)
    {
        var tokenHash = await _tokenService.HashTokenAsync(rawToken, cancellationToken).ConfigureAwait(false);
        if (tokenHash is null)
        {
            return new ShareLinkRedemptionResult();
        }

        var record = await _store.GetByTokenHashAsync(tokenHash, cancellationToken).ConfigureAwait(false);
        if (record is null)
        {
            return new ShareLinkRedemptionResult();
        }

        var now = DateTimeOffset.UtcNow;
        if (record.ExpiresAtUtc <= now)
        {
            await HandleTerminalRecordAsync(record, ShareLinkStatus.Expired, "Share link has expired.", cancellationToken).ConfigureAwait(false);
            return new ShareLinkRedemptionResult();
        }

        if (record.Status == ShareLinkStatus.Revoked || record.Status == ShareLinkStatus.Failed)
        {
            return new ShareLinkRedemptionResult();
        }

        // A regular user's share lives only while that user may still share. Checked
        // before anything is written, and again further down against the item.
        var config = Plugin.Instance?.Configuration ?? new Configuration.PluginConfiguration();
        var standing = ShareCreatorPolicy.Evaluate(config, record, _userManager, out var creator);
        if (standing == CreatorStanding.Revoked)
        {
            _logger.LogInformation("GuestAccess: record {RecordId} ended, its creator may no longer share.", record.Id);
            await HandleTerminalRecordAsync(record, ShareLinkStatus.Revoked, "The creator may no longer share.", cancellationToken).ConfigureAwait(false);
            return new ShareLinkRedemptionResult();
        }

        // A party whose group has closed is over, even if the monitor has not
        // noticed yet. The group id is on the record before the URL is handed out.
        if (record.WatchParty
            && (!record.WatchPartyGroupId.HasValue || !_watchPartyService.GroupExists(record.WatchPartyGroupId.Value, record.CreatedByUserId)))
        {
            await HandleTerminalRecordAsync(record, ShareLinkStatus.Revoked, "The watch party has ended.", cancellationToken).ConfigureAwait(false);
            return new ShareLinkRedemptionResult();
        }

        // Checked before any library write: re-tagging the whole tree on every hit
        // to an already-spent link would be a pointless metadata write storm.
        if (record.OneUse && record.Status == ShareLinkStatus.Redeemed)
        {
            return new ShareLinkRedemptionResult();
        }

        // Turn an over-the-ceiling viewer away before anything is written: no tag
        // work, no status change, no guest account touched. Jellyfin enforces the
        // same limit itself when the session is created, but it does so by throwing,
        // and a throw here would land in the failure path below and tear the whole
        // share down on the people already watching.
        if (IsAtViewerCeiling(record))
        {
            _logger.LogInformation(
                "GuestAccess: record {RecordId} is at its viewer ceiling; turning a viewer away.",
                record.Id);
            return new ShareLinkRedemptionResult { AtCapacity = true };
        }

        if (!Guid.TryParse(record.ItemId, out var itemId))
        {
            await HandleFailureAsync(record, "Shared item snapshot is invalid.", cancellationToken).ConfigureAwait(false);
            return new ShareLinkRedemptionResult();
        }

        var item = _libraryManager.GetItemById(itemId);
        if (item is null)
        {
            await HandleFailureAsync(record, "Shared item no longer exists.", cancellationToken).ConfigureAwait(false);
            return new ShareLinkRedemptionResult();
        }

        // Null for an administrator's share. For a regular user's, the share is held
        // to what they can open today, not what they could when they made the link.
        Func<BaseItem, bool>? canInclude = null;
        if (creator is not null)
        {
            var kind = ShareableItemPolicy.Classify(item);
            canInclude = candidate => ShareCreatorPolicy.CanOpen(creator, candidate);
            if (!kind.HasValue
                || !ShareCreatorPolicy.CanShareItem(creator, item, kind.Value)
                || !_itemTagService.CanCover(item, canInclude))
            {
                _logger.LogInformation("GuestAccess: record {RecordId} ended, its creator can no longer open what it shares.", record.Id);
                await HandleTerminalRecordAsync(record, ShareLinkStatus.Revoked, "The creator can no longer open the shared item.", cancellationToken).ConfigureAwait(false);
                return new ShareLinkRedemptionResult();
            }
        }

        if (!string.IsNullOrWhiteSpace(record.AllowedTag))
        {
            await _itemTagService.EnsureTagTreeAsync(item, record.AllowedTag!, canInclude, cancellationToken).ConfigureAwait(false);
            record.MetadataTouched = true;
        }

        // Jellyfin logs out any existing session for the same user and device id,
        // so every viewer of a multi-use link needs a device id of their own or
        // each new arrival would kick the previous one off. A one-use link has a
        // single viewer and keeps a stable id. The bootstrap page hands the id to
        // jellyfin-web so the browser uses it too, see GuestAppName.
        if (!record.OneUse
            || string.IsNullOrWhiteSpace(record.DeviceId)
            || !record.DeviceId.StartsWith(JellyfinGuestUserService.GuestDeviceIdPrefix, StringComparison.Ordinal))
        {
            record.DeviceId = JellyfinGuestUserService.GuestDeviceIdPrefix + Guid.NewGuid().ToString("N");
        }

        record.Status = ShareLinkStatus.Redeeming;
        record.CleanupError = null;
        await _store.UpdateAsync(record, cancellationToken).ConfigureAwait(false);

        // The account still needs a password so it can never be authenticated with a blank
        // login; it is generated fresh on every redemption and is never stored or sent
        // anywhere. The browser only ever receives a server-minted session token.
        var password = JellyfinGuestUserService.GeneratePassword();
        if (string.IsNullOrWhiteSpace(record.GuestUserName))
        {
            record.GuestUserName = JellyfinGuestUserService.BuildGuestUsername(record);
        }

        AuthenticationResult authResult;
        try
        {
            var user = await _guestUserService.EnsureGuestUserAsync(record, password, creator, cancellationToken).ConfigureAwait(false);
            record.GuestUserId = user.Id;
            record.GuestUserName = user.Username;

            if (item is Playlist playlist)
            {
                await _guestUserService.GrantPlaylistAsync(playlist, user.Id, cancellationToken).ConfigureAwait(false);
            }

            authResult = await _sessionManager.AuthenticateDirect(new AuthenticationRequest
            {
                Username = record.GuestUserName,
                UserId = record.GuestUserId.Value,
                App = JellyfinGuestUserService.GuestAppName,
                AppVersion = "1.0.0",
                DeviceId = record.DeviceId,
                DeviceName = "GuestAccess",
                RemoteEndPoint = request.HttpContext.Connection.RemoteIpAddress?.ToString()
            }).ConfigureAwait(false);

            record.RedeemedAtUtc ??= now;
            record.RedemptionCount++;
            record.LastRedeemedAtUtc = now;
            record.LastRedeemedFrom = request.HttpContext.Connection.RemoteIpAddress?.ToString();
            record.Status = ShareLinkStatus.Redeemed;
            record.CleanupError = null;
            await _store.UpdateAsync(record, cancellationToken).ConfigureAwait(false);
        }
        catch (MediaBrowser.Controller.Net.SecurityException ex)
        {
            // Backstop for the race between the ceiling check above and this call.
            // Jellyfin's own type, NOT System.Security.SecurityException. The link is
            // fine, so leave the record and the guest exactly as they were: marking
            // this failed would tear the account down and throw out everyone already
            // watching.
            _logger.LogInformation(ex, "GuestAccess: record {RecordId} hit its viewer ceiling while creating the session.", record.Id);
            record.Status = record.RedeemedAtUtc.HasValue ? ShareLinkStatus.Redeemed : ShareLinkStatus.Active;
            record.CleanupError = null;
            await _store.UpdateAsync(record, cancellationToken).ConfigureAwait(false);
            return new ShareLinkRedemptionResult { AtCapacity = true };
        }
        catch (Exception ex)
        {
            record.Status = ShareLinkStatus.Failed;
            record.CleanupError = ex.Message;
            await _store.UpdateAsync(record, cancellationToken).ConfigureAwait(false);
            _logger.LogWarning(ex, "GuestAccess: failed to prepare guest session for record {RecordId}.", record.Id);
            await TryCleanupAsync(record, cancellationToken).ConfigureAwait(false);
            return new ShareLinkRedemptionResult();
        }

        var pathBase = request.PathBase.Value ?? string.Empty;
        return new ShareLinkRedemptionResult
        {
            Session = new GuestSessionGrant
            {
                AccessToken = authResult.AccessToken,
                UserId = authResult.User.Id.ToString("N"),
                DeviceId = record.DeviceId!,
                LandingUrl = $"{pathBase}/web/index.html{BuildLandingRoute(item)}"
            }
        };
    }

    /// <summary>
    /// Returns true when the share already has as many viewers watching as it is
    /// allowed. Mirrors the limit Jellyfin applies when it creates a session, so we
    /// can refuse politely instead of letting it throw.
    /// </summary>
    private bool IsAtViewerCeiling(ShareLinkRecord record)
    {
        if (!record.GuestUserId.HasValue)
        {
            // Nobody has redeemed this link yet, so nothing can be at a ceiling.
            return false;
        }

        var ceiling = record.EffectiveMaxViewers(Plugin.Instance?.Configuration.MaxConcurrentViewers ?? 0);
        if (ceiling < 1)
        {
            // 0 means no limit, the same way Jellyfin reads it.
            return false;
        }

        var guestUserId = record.GuestUserId.Value;
        return _sessionManager.Sessions.Count(session => session.UserId.Equals(guestUserId)) >= ceiling;
    }

    private async Task HandleTerminalRecordAsync(ShareLinkRecord record, ShareLinkStatus terminalStatus, string reason, CancellationToken cancellationToken)
    {
        record.Status = terminalStatus;
        record.CleanupError = reason;
        await _store.UpdateAsync(record, cancellationToken).ConfigureAwait(false);
        await TryCleanupAsync(record, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleFailureAsync(ShareLinkRecord record, string reason, CancellationToken cancellationToken)
    {
        record.Status = ShareLinkStatus.Failed;
        record.CleanupError = reason;
        await _store.UpdateAsync(record, cancellationToken).ConfigureAwait(false);
        await TryCleanupAsync(record, cancellationToken).ConfigureAwait(false);
    }

    private async Task TryCleanupAsync(ShareLinkRecord record, CancellationToken cancellationToken)
    {
        try
        {
            await _cleanupService.CleanupRecordAsync(record.Id, true, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "GuestAccess: cleanup after failed redemption did not complete for record {RecordId}.", record.Id);
        }
    }

    /// <summary>
    /// Where the guest lands. A folder or photo album opens as a list of its
    /// contents; everything else, collections and channels included, on its page.
    /// </summary>
    internal static string BuildLandingRoute(BaseItem item)
    {
        var id = Uri.EscapeDataString(item.Id.ToString("D"));
        return item is PhotoAlbum || item.GetType() == typeof(Folder)
            ? $"#/list?parentId={id}"
            : $"#/details?id={id}";
    }

    /// <summary>
    /// The page every share link opens. The token travels in the URL fragment, which
    /// browsers never send to the server, so it stays out of reverse-proxy access logs,
    /// Referer headers and server-side history. The page reads it, drops it from the
    /// address bar, asks the server whether the link is usable (spending nothing), warns
    /// when this browser is signed in to a real account, and only then redeems it with a
    /// POST and stores the guest session the way jellyfin-web expects.
    /// </summary>
    /// <remarks>
    /// A preview bot that fetches the URL without running scripts never gets past the
    /// first step, and a POST is never issued by a link preview, so a one-use link
    /// cannot be burnt by a chat app unfurling it.
    /// </remarks>
    /// <param name="request">The current request, for the path base.</param>
    /// <param name="nonce">The CSP nonce of the inline script.</param>
    /// <returns>The page HTML.</returns>
    public static string BuildOpenPageHtml(HttpRequest request, string nonce)
    {
        var pathBase = request.PathBase.Value ?? string.Empty;
        var homeUrlJson = JsonSerializer.Serialize($"{pathBase}/web/");
        var infoUrlJson = JsonSerializer.Serialize($"{pathBase}/System/Info/Public");
        var guestStateUrlJson = JsonSerializer.Serialize($"{pathBase}/GuestAccess/GuestState");
        var meUrlJson = JsonSerializer.Serialize($"{pathBase}/Users/Me");
        var checkUrlJson = JsonSerializer.Serialize($"{pathBase}/GuestAccess/Open/Check");
        var redeemUrlJson = JsonSerializer.Serialize($"{pathBase}/GuestAccess/Open/Redeem");
        var pathBaseJson = JsonSerializer.Serialize(pathBase);
        var nonceAttr = System.Net.WebUtility.HtmlEncode(nonce);

        // jellyfin-web resolves the server address from LastConnectionMode; 2 (Manual) is
        // what it stores after a normal sign-in. _deviceId2 is where jellyfin-web keeps its
        // device id: giving it the one the token was minted for keeps the guest's requests
        // and WebSocket on a single session.
        return $$"""
<!doctype html>
<html>
<head>
  <meta charset="utf-8">
  <meta name="viewport" content="width=device-width, initial-scale=1">
  <meta name="referrer" content="no-referrer">
  <meta name="robots" content="noindex, nofollow">
  <title>Jellyfin</title>
  <style>
    body { font-family: system-ui, sans-serif; margin: 0; min-height: 100vh; display: grid; place-items: center; background: #101010; color: #e5e7eb; }
    main { max-width: 36rem; padding: 2rem; }
    .muted { color: #9ca3af; }
    .actions { display: flex; flex-wrap: wrap; gap: 0.75rem; margin-top: 1.5rem; }
    button, a.button { font: inherit; padding: 0.6rem 1.1rem; border-radius: 0.4rem; border: 1px solid #4b5563; background: transparent; color: inherit; cursor: pointer; text-decoration: none; }
    button.primary { background: #00a4dc; border-color: #00a4dc; color: #fff; }
    [hidden] { display: none !important; }
  </style>
</head>
<body>
<main>
  <div id="message">…</div>
  <div class="muted" id="detail"></div>
  <div id="warning" hidden>
    <p id="warnText"></p>
    <p class="muted" id="warnHint"></p>
    <div class="actions">
      <button type="button" class="primary" id="continue"></button>
      <button type="button" id="stay"></button>
    </div>
  </div>
  <div class="actions" id="homeRow" hidden><a class="button" id="home"></a></div>
</main>
<script nonce="{{nonceAttr}}">
(() => {
  const fr = /^fr/i.test(navigator.language || "");
  const T = fr ? {
    opening: "Ouverture du lien…",
    signing: "Connexion en cours…",
    preparing: "Préparation de l'accès temporaire.",
    unavailable: "Ce lien de partage n'est plus valide.",
    unavailableHint: "Il a peut-être expiré ou été révoqué. Demandez un nouveau lien à la personne qui vous l'a envoyé.",
    busy: "Ce lien est déjà utilisé par autant de personnes qu'il l'autorise.",
    busyHint: "Réessayez un peu plus tard.",
    throttled: "Trop de tentatives depuis votre adresse.",
    throttledHint: "Réessayez dans quelques minutes.",
    failed: "La connexion a échoué.",
    signedIn: "Ce navigateur est connecté à Jellyfin avec le compte ",
    signedInHint: "Continuer déconnecte ce compte ici et bascule ce navigateur sur un compte invité temporaire. Pour rester connecté, ouvrez le lien dans une fenêtre de navigation privée.",
    cont: "Continuer en invité",
    stay: "Rester connecté",
    home: "Ouvrir Jellyfin"
  } : {
    opening: "Opening your link…",
    signing: "Signing you in…",
    preparing: "Preparing temporary access.",
    unavailable: "This share link is no longer valid.",
    unavailableHint: "It may have expired or been revoked. Ask the person who sent it for a new one.",
    busy: "This link is being used by as many people as it allows right now.",
    busyHint: "Try again a little later.",
    throttled: "Too many attempts from your address.",
    throttledHint: "Try again in a few minutes.",
    failed: "Sign-in failed.",
    signedIn: "This browser is signed in to Jellyfin as ",
    signedInHint: "Continuing signs that account out here and switches this browser to a temporary guest account. To stay signed in, open the link in a private window instead.",
    cont: "Continue as guest",
    stay: "Keep me signed in",
    home: "Open Jellyfin"
  };
  const $ = (id) => document.getElementById(id);
  const homeUrl = {{homeUrlJson}};
  const show = (message, detail, withHome) => {
    $("message").textContent = message;
    $("detail").textContent = detail || "";
    $("warning").hidden = true;
    $("home").textContent = T.home;
    $("home").href = homeUrl;
    $("homeRow").hidden = !withHome;
  };
  show(T.opening);

  // The token lives in the fragment. Keep it for this tab only, and take it out of
  // the address bar and history straight away.
  const storeKey = "guestaccess.pendingToken";
  let token = decodeURIComponent((window.location.hash || "").replace(/^#/, "").replace(/^t=/, ""));
  try {
    if (token) { sessionStorage.setItem(storeKey, token); } else { token = sessionStorage.getItem(storeKey) || ""; }
  } catch (_) { /* storage blocked: the in-memory copy is enough */ }
  try { history.replaceState(null, "", window.location.pathname); } catch (_) { /* ignore */ }
  const forget = () => { try { sessionStorage.removeItem(storeKey); } catch (_) { /* ignore */ } };

  const timeout = () => (window.AbortSignal && AbortSignal.timeout ? AbortSignal.timeout(15000) : undefined);
  const getJson = (url, headers) => fetch(url, {
    credentials: "omit",
    headers: Object.assign({ "Accept": "application/json" }, headers || {}),
    signal: timeout()
  }).then((r) => (r.ok ? r.json() : null));
  const postToken = (url) => fetch(url, {
    method: "POST",
    credentials: "omit",
    headers: { "Accept": "application/json", "Content-Type": "application/json" },
    body: JSON.stringify({ token: token }),
    signal: timeout()
  }).then((r) => r.json().catch(() => ({ status: "unavailable" }))).then((body) => {
    // Jellyfin may answer PascalCase or camelCase depending on the client profile.
    const out = {};
    Object.keys(body || {}).forEach((k) => { out[k.charAt(0).toLowerCase() + k.slice(1)] = body[k]; });
    return out;
  });

  const explain = (status) => {
    forget();
    if (status === "busy") { show(T.busy, T.busyHint, true); return; }
    if (status === "throttled") { show(T.throttled, T.throttledHint, false); return; }
    show(T.unavailable, T.unavailableHint, true);
  };

  // The account this browser is signed in to on this server, when it is a real one
  // whose login still works. Null for no login, a dead one, or another guest.
  const signedInAccount = async (info) => {
    const raw = localStorage.getItem("jellyfin_credentials");
    if (!raw || !info) { return null; }
    const servers = (JSON.parse(raw) || {}).Servers || [];
    const server = servers.find((s) => s && s.Id === info.Id && s.AccessToken && s.UserId);
    if (!server) { return null; }
    const auth = { "Authorization": 'MediaBrowser Token="' + server.AccessToken + '"' };
    const state = await getJson({{guestStateUrlJson}}, auth);
    if (!state || (state.IsGuest ?? state.isGuest) !== false) { return null; }
    const me = await getJson({{meUrlJson}}, auth);
    const name = me && (me.Name ?? me.name);
    return name ? String(name) : null;
  };

  const redeem = async (info) => {
    show(T.signing, T.preparing);
    const result = await postToken({{redeemUrlJson}});
    if (!result || result.status !== "ok") { explain(result && result.status); return; }
    forget();
    const serverAddress = window.location.origin + {{pathBaseJson}};
    const credentials = {
      Servers: [{
        ManualAddress: serverAddress,
        manualAddressOnly: true,
        Name: info.ServerName || "Jellyfin",
        Id: info.Id,
        LastConnectionMode: 2,
        AccessToken: result.accessToken,
        UserId: result.userId,
        DateLastAccessed: Date.now()
      }]
    };
    try {
      localStorage.setItem("jellyfin_credentials", JSON.stringify(credentials));
      localStorage.setItem("_deviceId2", result.deviceId);
    } catch (_) { /* storage blocked: the redirect lands on the login screen */ }
    window.location.replace(result.landingUrl + "&serverId=" + encodeURIComponent(info.Id));
  };

  (async () => {
    if (!token) { explain("unavailable"); return; }
    const check = await postToken({{checkUrlJson}});
    if (!check || check.status !== "ok") { explain(check && check.status); return; }
    const info = await getJson({{infoUrlJson}});
    if (!info) { show(T.failed, "", true); return; }
    const name = await signedInAccount(info).catch(() => null);
    if (!name) { await redeem(info); return; }
    $("message").textContent = "";
    $("detail").textContent = "";
    $("warnText").textContent = T.signedIn + name + ".";
    $("warnHint").textContent = T.signedInHint;
    $("continue").textContent = T.cont;
    $("stay").textContent = T.stay;
    $("warning").hidden = false;
    $("continue").addEventListener("click", () => { redeem(info).catch(() => show(T.failed, "", true)); });
    $("stay").addEventListener("click", () => { forget(); window.location.replace(homeUrl); });
  })().catch((error) => {
    console.error(error);
    show(T.failed, "", true);
  });
})();
</script>
</body>
</html>
""";
    }
}
