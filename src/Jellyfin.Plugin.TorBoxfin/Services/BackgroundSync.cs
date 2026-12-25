using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Model.Activity;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TorBoxfin.Services;

/// <summary>Checks TorBox every few minutes and reads media info of what is new.</summary>
public sealed class BackgroundSync : BackgroundService
{
    private readonly SyncService _sync;
    private readonly MediaLibrary _media;
    private readonly KeyStore _keys;
    private readonly PrefetchService _prefetch;
    private readonly IActivityManager _activity;
    private readonly ILogger<BackgroundSync> _logger;
    private readonly SemaphoreSlim _wake = new(0, 1);

    public BackgroundSync(SyncService sync, MediaLibrary media, KeyStore keys, PrefetchService prefetch, IActivityManager activity, ILogger<BackgroundSync> logger)
    {
        _prefetch = prefetch;
        _activity = activity;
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

    /// <summary>Tells the administrator in Jellyfin's activity log when TorBox stopped working, once.</summary>
    private async Task ReportAsync(SyncReport report)
    {
        if (!report.ListingFailed)
        {
            _failures = 0;
            return;
        }

        // Three in a row, so that a short outage is not reported.
        if (++_failures == 3)
        {
            await _activity.CreateAsync(new ActivityLog("TorBoxfin cannot reach your TorBox account", "TorBoxfin", Guid.Empty)
            {
                ShortOverview = report.Errors.FirstOrDefault() ?? "See the TorBoxfin page.",
                LogSeverity = LogLevel.Warning,
            }).ConfigureAwait(false);
        }
    }

    private int _failures;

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
                    await ReportAsync(report).ConfigureAwait(false);
                    if (report.Added > 0)
                    {
                        _prefetch.Refresh();
                    }

                    newItems |= report.Added > 0;
                    // A run that is still going has its list already and would miss them.
                    if (newItems && plugin.Configuration.ReadMediaInfo && !_media.MediaInfo.Running)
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
                minutes = Math.Min(minutes, Math.Clamp(Plugin.Instance?.Configuration.ActiveRefreshMinutes ?? 2, 2, 1440));
            }

            await _wake.WaitAsync(TimeSpan.FromMinutes(minutes), stoppingToken).ConfigureAwait(false);
        }
    }
}
