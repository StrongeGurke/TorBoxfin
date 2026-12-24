using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TorBoxfin.Services;

/// <summary>Checks TorBox every few minutes and reads media info of what is new.</summary>
public sealed class BackgroundSync : BackgroundService
{
    private readonly SyncService _sync;
    private readonly MediaLibrary _media;
    private readonly KeyStore _keys;
    private readonly ILogger<BackgroundSync> _logger;
    private readonly SemaphoreSlim _wake = new(0, 1);

    public BackgroundSync(SyncService sync, MediaLibrary media, KeyStore keys, ILogger<BackgroundSync> logger)
    {
        _sync = sync;
        _media = media;
        _keys = keys;
        _logger = logger;
    }

    /// <summary>Run now instead of at the next interval.</summary>
    public void Wake()
    {
        try
        {
            _wake.Release();
        }
        catch (SemaphoreFullException)
        {
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Let Jellyfin finish starting.
        await Task.Delay(TimeSpan.FromSeconds(20), stoppingToken).ConfigureAwait(false);
        var newItems = true;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (Plugin.Instance is { } plugin && _keys.ApiKey is not null)
                {
                    var report = await _sync.RunAsync(stoppingToken).ConfigureAwait(false);
                    newItems |= report.Added > 0;
                    if (newItems && plugin.Configuration.ReadMediaInfo)
                    {
                        // Jellyfin picks up new files after about a minute; probe them on the next round.
                        newItems = report.Added > 0;
                        _ = _media.ReadMediaInfoAsync(plugin.LibraryRoot, null, stoppingToken);
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "TorBoxfin background sync failed");
            }

            var minutes = Math.Clamp(Plugin.Instance?.Configuration.RefreshMinutes ?? 15, 2, 1440);
            // While something is downloading, look more often so it shows up soon after it is done.
            if (_sync.Downloads.Any(d => d.Running))
            {
                minutes = Math.Min(minutes, 2);
            }

            await _wake.WaitAsync(TimeSpan.FromMinutes(minutes), stoppingToken).ConfigureAwait(false);
        }
    }
}
