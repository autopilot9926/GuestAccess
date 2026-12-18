using System;
using System.Collections.Generic;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Jellyfin.Plugin.GuestAccess.Configuration;

namespace Jellyfin.Plugin.GuestAccess;

/// <summary>
/// GuestAccess plugin. Creates expiring guest-share links for Jellyfin items
/// without persisting raw tokens.
/// </summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    /// <summary>Initializes a new instance of the <see cref="Plugin"/> class.</summary>
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
    }

    /// <summary>Gets the current plugin instance.</summary>
    public static Plugin? Instance { get; private set; }

    /// <summary>Gets or sets the operation that ends every share; set by the cleanup service.</summary>
    internal static Func<System.Threading.CancellationToken, System.Threading.Tasks.Task<int>>? RevokeAllHook { get; set; }

    /// <summary>
    /// Ends every share before the plugin goes. Without this, guest accounts and their
    /// tokens would outlive the plugin, and with it the filters that keep guests inside
    /// their share and off Jellyfin's open stream routes.
    /// </summary>
    public override void OnUninstalling()
    {
        var hook = RevokeAllHook;
        if (hook is not null)
        {
            try
            {
                using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(60));
                System.Threading.Tasks.Task.Run(() => hook(cts.Token)).Wait(TimeSpan.FromSeconds(65));
            }
            catch (Exception)
            {
                // Uninstalling must go ahead regardless; the orphan sweep of a later
                // reinstall, or the admin, can finish the job.
            }
        }

        base.OnUninstalling();
    }

    /// <inheritdoc />
    public override string Name => "GuestAccess";

    /// <inheritdoc />
    public override string Description =>
        "Secure, expiring guest links with full management from the dashboard.";

    /// <inheritdoc />
    public override Guid Id => Guid.Parse("9c5420fc-3692-415b-8ced-752f36e8d923");

    /// <inheritdoc />
    public IEnumerable<PluginPageInfo> GetPages() => new[]
    {
        new PluginPageInfo
        {
            Name = "GuestAccess",
            DisplayName = "GuestAccess",
            EmbeddedResourcePath = GetType().Namespace + ".Web.configPage.html",
            EnableInMainMenu = true,
            MenuSection = "server",
            MenuIcon = "link"
        }
    };
}
