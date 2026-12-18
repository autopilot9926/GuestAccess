using Jellyfin.Plugin.GuestAccess.Security;
using Jellyfin.Plugin.GuestAccess.Services;
using Jellyfin.Plugin.GuestAccess.Web;
using Xunit;

namespace Jellyfin.Plugin.GuestAccess.Tests;

/// <summary>Regression tests for the holes found while auditing a live Jellyfin 12.4 server.</summary>
public sealed class HardeningTests
{
    [Theory]
    [InlineData("Videos", "GetVideoStream", true, true)]
    [InlineData("Videos", "GetVideoStreamByContainer", true, true)]
    [InlineData("Videos", "HeadVideoStream", true, true)]
    [InlineData("Audio", "GetAudioStream", true, true)]
    [InlineData("Audio", "HeadAudioStreamByContainer", true, true)]
    [InlineData("Subtitle", "GetSubtitle", true, true)]
    [InlineData("Subtitle", "GetSubtitleWithTicks", true, true)]
    [InlineData("Subtitle", "GetSubtitlePlaylist", true, false)]
    [InlineData("DynamicHls", "GetMasterHlsVideoPlaylist", true, false)]
    [InlineData("HlsSegment", "GetHlsVideoSegmentLegacy", true, false)]
    [InlineData("UniversalAudio", "GetUniversalAudioStream", true, false)]
    [InlineData("VideoAttachments", "GetAttachment", true, false)]
    [InlineData("Trickplay", "GetTrickplayTileImage", true, false)]
    [InlineData("Library", "GetDownload", true, false)]
    [InlineData("Library", "GetFile", true, false)]
    [InlineData("Library", "GetMediaFolders", false, false)]
    [InlineData("Items", "GetItems", false, false)]
    [InlineData("Image", "GetItemImage", false, false)]
    public void MediaRoutesAreRecognised(string controller, string action, bool media, bool anonymousStream)
    {
        Assert.Equal(media, StreamAccessGuard.IsMediaAction(controller, action));
        Assert.Equal(anonymousStream, StreamAccessGuard.IsAnonymousStreamAction(controller, action));
    }

    [Fact]
    public void OnlyTheCanonicalSpellingOfATokenIsAccepted()
    {
        var bytes = new byte[32];
        System.Security.Cryptography.RandomNumberGenerator.Fill(bytes);
        var token = Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        Assert.True(ShareTokenService.IsCanonicalToken(token));
        Assert.False(ShareTokenService.IsCanonicalToken(token + "="));
        Assert.False(ShareTokenService.IsCanonicalToken(token.Replace('-', '+').Replace('_', '/')) && token.IndexOfAny(new[] { '-', '_' }) >= 0);
        Assert.False(ShareTokenService.IsCanonicalToken(token[..42]));
        Assert.False(ShareTokenService.IsCanonicalToken(token + "A"));
        Assert.False(ShareTokenService.IsCanonicalToken(null));
        Assert.False(ShareTokenService.IsCanonicalToken(" " + token[1..]));

        // The last character carries 2 spare bits: its siblings decode to the same bytes
        // and must be refused, so one secret has exactly one spelling.
        const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";
        var last = Alphabet.IndexOf(token[^1], StringComparison.Ordinal);
        for (var spare = 1; spare < 4; spare++)
        {
            var sibling = token[..^1] + Alphabet[(last & ~3) | ((last + spare) & 3)];
            Assert.False(ShareTokenService.IsCanonicalToken(sibling));
        }
    }

    [Fact]
    public async Task ANonCanonicalTokenIsNeverHashed()
    {
        using var temp = new TempStore();
        var service = new ShareTokenService(temp.Paths, Microsoft.Extensions.Logging.Abstractions.NullLogger<ShareTokenService>.Instance);
        var material = await service.GenerateAsync();

        Assert.Equal(material.TokenHash, await service.HashTokenAsync(material.Token));
        Assert.Null(await service.HashTokenAsync(material.Token + "="));
        Assert.NotEqual(material.TokenHash, await service.HashTokenAsync(material.Token.ToUpperInvariant()));
    }

    [Fact]
    public void TheDiskTagCanBeRemovedCleanly()
    {
        const string Page = "<html><body>\n<div>app</div>\n</body></html>";
        var injected = IndexHtmlScript.AddTo(Page);
        Assert.True(IndexHtmlScript.IsPresent(injected));

        var removed = IndexHtmlScript.RemoveFrom(injected);
        Assert.False(IndexHtmlScript.IsPresent(removed));
        Assert.Equal(Page, removed);
        Assert.Equal(Page, IndexHtmlScript.RemoveFrom(Page));
    }

    [Theory]
    [InlineData("Playlists", "CreatePlaylist", GuestCoreDecision.Deny)]
    [InlineData("Playlists", "AddItemToPlaylist", GuestCoreDecision.Deny)]
    [InlineData("Playlists", "RemoveItemFromPlaylist", GuestCoreDecision.Deny)]
    [InlineData("Playlists", "MoveItem", GuestCoreDecision.Deny)]
    [InlineData("Playlists", "UpdatePlaylist", GuestCoreDecision.Deny)]
    [InlineData("Playlists", "UpdatePlaylistUser", GuestCoreDecision.Deny)]
    [InlineData("Playlists", "GetPlaylistItems", GuestCoreDecision.Allow)]
    [InlineData("Playlists", "GetPlaylist", GuestCoreDecision.Allow)]
    [InlineData("QuickConnect", "AuthorizeQuickConnect", GuestCoreDecision.Deny)]
    [InlineData("QuickConnect", "GetQuickConnectEnabled", GuestCoreDecision.Allow)]
    public void GuestsCannotWritePlaylistsOrAuthorizeDevices(string controller, string action, GuestCoreDecision expected)
    {
        Assert.Equal(expected, GuestCoreRules.Evaluate(new GuestCall(controller, action), (_, _) => false));
    }

    [Theory]
    [InlineData("https://jellyfin.example.org", true)]
    [InlineData("http://192.168.1.10:8096/jellyfin", true)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("data:text/html,x", false)]
    [InlineData("ftp://example.org", false)]
    [InlineData("jellyfin.example.org", false)]
    [InlineData("https://user:pw@example.org", false)]
    [InlineData("https://example.org/?x=1", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void OnlyAPlainHttpBaseUrlIsUsedForLinks(string? value, bool usable)
    {
        Assert.Equal(usable, Jellyfin.Plugin.GuestAccess.Api.GuestAccessController.IsUsableBaseUrl(value));
    }

    [Fact]
    public async Task AnUnreadableStoreIsSetAsideNotOverwritten()
    {
        using var temp = new TempStore();
        var dir = Path.Combine(temp.Directory, "guestaccess");
        System.IO.Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "guestaccess.json");
        await File.WriteAllTextAsync(file, "{ not json");
        var store = new Jellyfin.Plugin.GuestAccess.Storage.ShareLinkStore(temp.Paths, Microsoft.Extensions.Logging.Abstractions.NullLogger<Jellyfin.Plugin.GuestAccess.Storage.ShareLinkStore>.Instance);

        Assert.Empty(await store.ListAsync());
        var aside = Assert.Single(System.IO.Directory.GetFiles(dir, "guestaccess.json.corrupt-*"));
        Assert.Equal("{ not json", await File.ReadAllTextAsync(aside));

        await store.UpsertAsync(TestSupport.ActiveRecord(Guid.NewGuid()));
        Assert.Single(await store.ListAsync());
        Assert.Equal("{ not json", await File.ReadAllTextAsync(aside));
    }
}
