using Jellyfin.Plugin.GuestAccess.Lifecycle;
using Jellyfin.Plugin.GuestAccess.Security;
using Jellyfin.Plugin.GuestAccess.Services;
using Jellyfin.Plugin.GuestAccess.Storage;
using Jellyfin.Plugin.GuestAccess.Web;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Authentication;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.GuestAccess;

/// <summary>
/// Registers the foundational GuestAccess services used by later API and web
/// workers.
/// </summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        _ = applicationHost;

        // Registered as a global MVC filter so it sees every plugin's controllers,
        // not just this one's. Options are materialised after all plugin registrators
        // have run, so adding to the collection here is in time.
        serviceCollection.AddSingleton<GuestPluginApiGuard>();
        serviceCollection.Configure<MvcOptions>(options => options.Filters.AddService<GuestPluginApiGuard>());
        serviceCollection.AddSingleton<StreamGrantStore>();
        serviceCollection.AddSingleton<StreamAccessGuard>();
        serviceCollection.Configure<MvcOptions>(options => options.Filters.AddService<StreamAccessGuard>());

        serviceCollection.AddHostedService<WebInjectionHostedService>();
        serviceCollection.AddTransient<IStartupFilter, IndexHtmlScriptStartupFilter>();
        serviceCollection.AddSingleton<ShareLinkStore>();
        serviceCollection.AddSingleton<ShareTokenService>();
        serviceCollection.AddSingleton<OpenAttemptLimiter>();
        serviceCollection.AddSingleton<IItemTreeSource, ItemTreeSource>();
        serviceCollection.AddSingleton<ItemTagService>();
        serviceCollection.AddSingleton<WatchPartyService>();
        serviceCollection.AddSingleton<JellyfinGuestUserService>();
        serviceCollection.AddSingleton<IAuthenticationProvider, GuestAuthenticationProvider>();
        serviceCollection.AddSingleton<ShareLinkCreationService>();
        serviceCollection.AddSingleton<ShareLinkRedemptionService>();
        serviceCollection.AddSingleton<ShareLinkCleanupService>();
        serviceCollection.AddSingleton<IShareLinkCleanupService>(provider => provider.GetRequiredService<ShareLinkCleanupService>());
        serviceCollection.AddHostedService<StartupCleanupHostedService>();
        serviceCollection.AddHostedService<WatchPartyMonitorHostedService>();
    }
}
