using Jellyfin.Plugin.GuestAccess.Security;
using Xunit;

namespace Jellyfin.Plugin.GuestAccess.Tests;

public sealed class OpenAttemptLimiterTests
{
    private DateTimeOffset _now = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void AnAddressIsRefusedOnceItUsesUpItsFailures()
    {
        var limiter = new OpenAttemptLimiter(() => _now);
        for (var i = 0; i < 3; i++)
        {
            Assert.False(limiter.IsBlocked("203.0.113.5", 3));
            limiter.RecordFailure("203.0.113.5");
        }

        Assert.True(limiter.IsBlocked("203.0.113.5", 3));
        Assert.False(limiter.IsBlocked("203.0.113.6", 3));
    }

    [Fact]
    public void TheWindowResets()
    {
        var limiter = new OpenAttemptLimiter(() => _now);
        for (var i = 0; i < 5; i++)
        {
            limiter.RecordFailure("203.0.113.5");
        }

        Assert.True(limiter.IsBlocked("203.0.113.5", 5));
        _now += OpenAttemptLimiter.Window;
        Assert.False(limiter.IsBlocked("203.0.113.5", 5));
        limiter.RecordFailure("203.0.113.5");
        Assert.False(limiter.IsBlocked("203.0.113.5", 5));
    }

    [Fact]
    public void ZeroDisablesTheLimit()
    {
        var limiter = new OpenAttemptLimiter(() => _now);
        for (var i = 0; i < 100; i++)
        {
            limiter.RecordFailure(null);
        }

        Assert.False(limiter.IsBlocked(null, 0));
        Assert.True(limiter.IsBlocked(null, 100));
    }
}
