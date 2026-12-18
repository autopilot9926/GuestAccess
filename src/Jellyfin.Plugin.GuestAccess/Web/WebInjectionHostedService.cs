using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.GuestAccess.Web;

/// <summary>
/// Makes sure the web client loads the plugin's script, without ever touching a file of
/// the Jellyfin installation.
/// </summary>
/// <remarks>
/// The script tag is added to <c>index.html</c> in memory, as the page is served (see
/// <see cref="IndexHtmlScriptStartupFilter"/>). When the File Transformation plugin is
/// installed, the tag is also registered with it, which covers setups where something
/// else answers the page first. Nothing is written to disk: installing the plugin is all
/// it takes, and removing it leaves the installation exactly as it was.
/// </remarks>
public sealed class WebInjectionHostedService : IHostedService, IDisposable
{
    private const int FileTransformationAttempts = 6;
    private static readonly TimeSpan FileTransformationRetryDelay = TimeSpan.FromSeconds(5);

    private readonly ILogger<WebInjectionHostedService> _logger;
    private readonly CancellationTokenSource _stopping = new();

    /// <summary>Initializes a new instance of the <see cref="WebInjectionHostedService"/> class.</summary>
    /// <param name="logger">The logger.</param>
    public WebInjectionHostedService(ILogger<WebInjectionHostedService> logger)
    {
        _logger = logger;
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _ = RegisterWithFileTransformationAsync(_stopping.Token);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        _stopping.Cancel();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public void Dispose() => _stopping.Dispose();

    /// <summary>
    /// File Transformation may not be ready the moment this starts, so a failed
    /// registration is tried again a few times before giving up.
    /// </summary>
    private async Task RegisterWithFileTransformationAsync(CancellationToken cancellationToken)
    {
        try
        {
            for (var attempt = 1; attempt <= FileTransformationAttempts; attempt++)
            {
                if (FileTransformationRegistration.TryRegister(_logger) != FileTransformationRegistration.Outcome.Failed)
                {
                    return;
                }

                await Task.Delay(FileTransformationRetryDelay, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "GuestAccess: registering with File Transformation stopped.");
        }
    }
}
