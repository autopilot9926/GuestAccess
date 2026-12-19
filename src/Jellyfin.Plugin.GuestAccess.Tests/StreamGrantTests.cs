using System.Net;
using System.Reflection;
using System.Reflection.Emit;
using System.Security.Claims;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.GuestAccess.Models;
using Jellyfin.Plugin.GuestAccess.Security;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.GuestAccess.Tests;

/// <summary>
/// Clients such as Jellyfin for Android TV ask how to play a title with their token and
/// then open the stream without it. Those streams play; every other anonymous one does not.
/// </summary>
public sealed class StreamGrantTests : IDisposable
{
    private const string Home = "203.0.113.10";
    private static readonly TypeInfo Controller = AssemblyBuilder
        .DefineDynamicAssembly(new AssemblyName("Jellyfin.Api"), AssemblyBuilderAccess.Run)
        .DefineDynamicModule("m").DefineType("AnyController", TypeAttributes.Public).CreateTypeInfo();

    private readonly TempStore _temp = new();
    private readonly Mock<IUserManager> _users = new();
    private readonly Mock<ILibraryManager> _library = new();
    private readonly User _regular = TestSupport.Regular();
    private readonly User _guest = TestSupport.Guest();
    private readonly Movie _movie = new() { Id = Guid.NewGuid() };
    private readonly Movie _secret = new() { Id = Guid.NewGuid() };
    private readonly StreamAccessGuard _guard;
    private DateTimeOffset _now = DateTimeOffset.UtcNow;

    public StreamGrantTests()
    {
        TestSupport.EnsurePlugin();
        foreach (var user in new[] { _regular, _guest })
        {
            _users.Setup(u => u.GetUserById(user.Id)).Returns(user);
            _library.Setup(l => l.GetItemById<BaseItem>(_movie.Id, user)).Returns(_movie);
        }

        _library.Setup(l => l.GetItemById(_movie.Id)).Returns(_movie);
        _library.Setup(l => l.GetItemById(_secret.Id)).Returns(_secret);
        _guard = new StreamAccessGuard(_users.Object, _library.Object, _temp.Store, new StreamGrantStore(() => _now), NullLogger<StreamAccessGuard>.Instance);
    }

    [Theory]
    [InlineData("Videos", "GetVideoStream")]
    [InlineData("Videos", "GetVideoStreamByContainer")]
    [InlineData("Audio", "GetAudioStreamByContainer")]
    public async Task AStreamWithoutATokenPlaysAfterItsPlaybackInfo(string controller, string action)
    {
        Assert.False(await Plays(controller: controller, action: action));
        await PlaybackInfo(_regular);
        Assert.True(await Plays(controller: controller, action: action));
    }

    [Fact]
    public async Task AnotherAddressOrAnotherTitleIsStillRefused()
    {
        await PlaybackInfo(_regular);

        Assert.False(await Plays(address: "198.51.100.7"));
        Assert.False(await Plays(item: _secret.Id));
        Assert.False(await Plays(source: _secret.Id));
    }

    [Fact]
    public async Task ADeadTokenIsNotTreatedAsNoToken()
    {
        await PlaybackInfo(_regular);

        Assert.False(await Plays(configure: r => r.QueryString = new QueryString("?ApiKey=dead")));
        Assert.False(await Plays(configure: r => r.Headers.Authorization = "MediaBrowser Token=\"dead\""));
        Assert.True(await Plays(configure: r => r.Headers.Authorization = "MediaBrowser Client=\"tv\""));
    }

    [Fact]
    public async Task VisitorsBehindAnUndeclaredProxyAreToldApart()
    {
        await PlaybackInfo(_regular, "172.18.0.2", r => r.Headers["X-Forwarded-For"] = Home);

        Assert.True(await Plays("172.18.0.2", configure: r => r.Headers["X-Forwarded-For"] = Home));
        Assert.False(await Plays("172.18.0.2", configure: r => r.Headers["X-Forwarded-For"] = "198.51.100.7"));

        // Writing the header oneself does not help: the proxy appends the real address.
        Assert.False(await Plays("172.18.0.2", configure: r => r.Headers["X-Forwarded-For"] = Home + ", 198.51.100.7"));
        Assert.False(await Plays("198.51.100.7", configure: r => r.Headers["X-Forwarded-For"] = Home));
    }

    [Fact]
    public async Task TheAccountIsCheckedAgainOnEveryRequest()
    {
        await PlaybackInfo(_regular);
        Assert.True(await Plays());

        _regular.SetPermission(PermissionKind.IsDisabled, true);
        Assert.False(await Plays());
        _regular.SetPermission(PermissionKind.IsDisabled, false);
        Assert.True(await Plays());

        _library.Setup(l => l.GetItemById<BaseItem>(_movie.Id, _regular)).Returns((BaseItem?)null);
        Assert.False(await Plays());
    }

    [Fact]
    public async Task AGuestsStreamEndsWithItsShare()
    {
        var share = TestSupport.ActiveRecord(_guest.Id);
        await _temp.Store.UpsertAsync(share);
        await PlaybackInfo(_guest);
        Assert.True(await Plays());

        share.Status = ShareLinkStatus.Revoked;
        await _temp.Store.UpdateAsync(share);
        Assert.False(await Plays());
    }

    [Fact]
    public async Task AnUnusedGrantExpiresAndAUsedOneLastsADay()
    {
        await PlaybackInfo(_regular);
        for (var i = 0; i < 4; i++)
        {
            _now += TimeSpan.FromHours(5);
            Assert.True(await Plays());
        }

        _now += TimeSpan.FromHours(5);
        Assert.False(await Plays());

        await PlaybackInfo(_regular);
        _now += StreamGrantStore.IdleLifetime;
        Assert.False(await Plays());
    }

    [Fact]
    public async Task AnItemSentWithItsSourcesCanGoToAnExternalPlayer()
    {
        await Run(_regular, Home, "UserLibrary", "GetItem", new(), new BaseItemDto { Id = _movie.Id });
        Assert.False(await Plays());

        await Run(_regular, Home, "TvShows", "GetEpisodes", new(), new MediaBrowser.Model.Querying.QueryResult<BaseItemDto>(new[] { new BaseItemDto { Id = _movie.Id, MediaSources = Sources() } }));
        Assert.True(await Plays());
        Assert.True(await Plays(controller: "Subtitle", action: "GetSubtitle"));
    }

    [Fact]
    public async Task AFailedOrAnonymousPlaybackInfoGrantsNothing()
    {
        await PlaybackInfo(null);
        Assert.False(await Plays());

        await Run(_regular, Home, "MediaInfo", "GetPostedPlaybackInfo", new() { ["itemId"] = _movie.Id }, new PlaybackInfoResponse { MediaSources = Sources(), ErrorCode = MediaBrowser.Model.Dlna.PlaybackErrorCode.NotAllowed });
        Assert.False(await Plays());
    }

    public void Dispose() => _temp.Dispose();

    private MediaSourceInfo[] Sources() => new[] { new MediaSourceInfo { Id = _movie.Id.ToString("N") } };

    private Task PlaybackInfo(User? user, string address = Home, Action<HttpRequest>? configure = null)
    {
        return Run(user, address, "MediaInfo", "GetPostedPlaybackInfo", new() { ["itemId"] = _movie.Id }, new PlaybackInfoResponse { MediaSources = Sources() }, configure);
    }

    private Task<bool> Plays(string address = Home, Guid? item = null, Guid? source = null, string controller = "Videos", string action = "GetVideoStream", Action<HttpRequest>? configure = null)
    {
        var subtitle = controller == "Subtitle";
        return Run(
            null,
            address,
            controller,
            action,
            new()
            {
                [subtitle ? "routeItemId" : "itemId"] = item ?? _movie.Id,
                [subtitle ? "routeMediaSourceId" : "mediaSourceId"] = (source ?? item ?? _movie.Id).ToString("N")
            },
            null,
            configure);
    }

    private async Task<bool> Run(User? user, string address, string controller, string action, Dictionary<string, object?> arguments, object? answer, Action<HttpRequest>? configure = null)
    {
        var http = new DefaultHttpContext { RequestServices = new ServiceCollection().BuildServiceProvider() };
        http.Connection.RemoteIpAddress = IPAddress.Parse(address);
        configure?.Invoke(http.Request);
        if (user is not null)
        {
            http.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("Jellyfin-UserId", user.Id.ToString("N")) }, "test"));
        }

        var descriptor = new ControllerActionDescriptor { ControllerName = controller, ActionName = action, ControllerTypeInfo = Controller };
        var actionContext = new ActionContext(http, new RouteData(), (ActionDescriptor)descriptor);
        var executing = new ActionExecutingContext(actionContext, new List<IFilterMetadata>(), arguments, new object());
        var reached = false;
        await _guard.OnActionExecutionAsync(executing, () =>
        {
            reached = true;
            return Task.FromResult(new ActionExecutedContext(actionContext, new List<IFilterMetadata>(), new object()) { Result = answer is null ? new EmptyResult() : new OkObjectResult(answer) });
        });
        return reached;
    }
}
