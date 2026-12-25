using System.Collections.Concurrent;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TorBoxfin.Services;

/// <summary>
/// Loads what a player asks for first before it asks: when somebody opens the page of a film, while
/// the previous episode plays, and in the background for what is likely to be watched next.
/// </summary>
public sealed class PrefetchService : BackgroundService
{
    public const long HeadBytes = 16L << 20;
    public const long TailBytes = 4L << 20;

    private const long BeforeResume = 4L << 20;
    private const int MaxPrepared = 100;

    private static readonly TimeSpan Interval = TimeSpan.FromHours(6);
    private static readonly TimeSpan Throttle = TimeSpan.FromMinutes(10);

    private readonly StreamLinks _links;
    private readonly StartCache _cache;
    private readonly LiveStreams _live;
    private readonly SeekIndexService _seekIndex;
    private readonly MediaLibrary _media;
    private readonly KeyStore _keys;
    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _users;
    private readonly IUserDataManager _userData;
    private readonly ISessionManager _sessions;
    private readonly ILogger<PrefetchService> _logger;
    private readonly SemaphoreSlim _requested = new(0, 1);
    private readonly SemaphoreSlim _slots = new(2, 2);
    private readonly ConcurrentDictionary<Guid, DateTime> _recent = new();
    private int _pending;

    public PrefetchService(StreamLinks links, StartCache cache, LiveStreams live, SeekIndexService seekIndex, MediaLibrary media, KeyStore keys, ILibraryManager libraryManager, IUserManager users, IUserDataManager userData, ISessionManager sessions, ILogger<PrefetchService> logger)
    {
        _links = links;
        _cache = cache;
        _live = live;
        _seekIndex = seekIndex;
        _media = media;
        _keys = keys;
        _libraryManager = libraryManager;
        _users = users;
        _userData = userData;
        _sessions = sessions;
        _logger = logger;
    }

    /// <summary>How many files are still to be prepared in the background.</summary>
    public int Pending => _pending;

    /// <summary>Without the relay, players never see the cache of this server.</summary>
    private static bool Enabled => Plugin.Instance?.Configuration is { InstantStart: true, DirectFromTorBox: false, StartCacheGb: > 0 };

    /// <summary>Asks for the prepared files to be renewed soon.</summary>
    public void Refresh()
    {
        try
        {
            _requested.Release();
        }
        catch (SemaphoreFullException)
        {
        }
    }

    /// <summary>Somebody is about to play this.</summary>
    public async Task PrepareAsync(BaseItem item, double? fraction)
    {
        if (_links.LinkOf(item) is not { } link || _links.TryRead(link) is not { } file || _keys.ApiKey is null
            || (_recent.TryGetValue(item.Id, out var last) && DateTime.UtcNow - last < Throttle))
        {
            return;
        }

        if (_recent.Count > 1000)
        {
            _recent.Clear();
        }

        _recent[item.Id] = DateTime.UtcNow;
        try
        {
            if (Enabled)
            {
                await LoadAsync(file, fraction, CancellationToken.None).ConfigureAwait(false);
            }

            await _seekIndex.EnsureAsync(item).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            _logger.LogDebug("TorBoxfin could not prepare {Name}: {Message}", item.Name, ex.Message);
        }
    }

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _sessions.PlaybackStart += OnPlaybackStart;
        return base.StartAsync(cancellationToken);
    }

    public override Task StopAsync(CancellationToken cancellationToken)
    {
        _sessions.PlaybackStart -= OnPlaybackStart;
        return base.StopAsync(cancellationToken);
    }

    public override void Dispose()
    {
        _requested.Dispose();
        _slots.Dispose();
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(2), stoppingToken).ConfigureAwait(false);
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    _cache.Trim();
                    if (Enabled && Plugin.Instance!.Configuration.PrepareInBackground && _keys.ApiKey is not null)
                    {
                        await PrepareLikelyAsync(stoppingToken).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning("TorBoxfin could not prepare instant start: {Message}", ex.Message);
                }
                finally
                {
                    _pending = 0;
                }

                await _requested.WaitAsync(Interval, stoppingToken).ConfigureAwait(false);

                // New files need a moment until Jellyfin knows them, and several requests are answered once.
                await Task.Delay(TimeSpan.FromMinutes(2), stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static bool IsExpected(Exception ex)
        => ex is HttpRequestException || ex is IOException || ex is UnauthorizedAccessException || ex is TorBoxException || ex is TimeoutException || ex is RangeException || ex is OperationCanceledException;

    private void OnPlaybackStart(object? sender, PlaybackProgressEventArgs e)
    {
        if (e.Item is Episode episode && Plugin.Instance?.Configuration.PreloadNextEpisode == true && _links.LinkOf(episode) is not null)
        {
            _ = Task.Run(() => PrepareNextAsync(episode));
        }
    }

    private async Task PrepareNextAsync(Episode episode)
    {
        try
        {
            var next = _libraryManager.GetItemList(new InternalItemsQuery
                {
                    IncludeItemTypes = new[] { BaseItemKind.Episode },
                    AncestorIds = new[] { episode.SeriesId },
                    IsVirtualItem = false,
                    Recursive = true,
                })
                .OrderBy(i => i.ParentIndexNumber ?? 0)
                .ThenBy(i => i.IndexNumber ?? 0)
                .SkipWhile(i => i.Id != episode.Id)
                .Skip(1)
                .FirstOrDefault();
            if (next is not null)
            {
                // The episode that has just started comes first.
                await Task.Delay(TimeSpan.FromSeconds(20)).ConfigureAwait(false);
                await PrepareAsync(next, null).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "TorBoxfin could not prepare the next episode");
        }
    }

    private async Task PrepareLikelyAsync(CancellationToken cancellationToken)
    {
#if JELLYFIN_1011
        var users = _users.Users.ToList();
#else
        var users = _users.GetUsers().ToList();
#endif
        var ranked = new List<(int Rank, DateTime When, double? Fraction, (DownloadKind Kind, long DownloadId, long FileId) File)>();
        foreach (var item in _media.Items(Plugin.Instance!.LibraryRoot))
        {
            if (_links.LinkOf(item) is not { } link || _links.TryRead(link) is not { } file)
            {
                continue;
            }

            var rank = 2;
            var when = item.DateCreated;
            double? fraction = null;
            foreach (var user in users)
            {
                var data = _userData.GetUserData(user, item);
                if (data is { PlaybackPositionTicks: > 0 } && item.RunTimeTicks > 0)
                {
                    var played = data.LastPlayedDate ?? DateTime.MinValue;
                    if (rank > 0 || played > when)
                    {
                        (rank, when, fraction) = (0, played, (double)data.PlaybackPositionTicks / item.RunTimeTicks.Value);
                    }
                }
                else if (rank == 2 && data is { Played: false, IsFavorite: true })
                {
                    rank = 1;
                }
            }

            ranked.Add((rank, when, fraction, file));
        }

        // A fifth of the cache stays free for what people open themselves.
        var room = (int)Math.Min(MaxPrepared, _cache.Limit * 4 / 5 / (HeadBytes + TailBytes));
        var chosen = ranked.OrderBy(r => r.Rank).ThenByDescending(r => r.When).DistinctBy(r => r.File).Take(room).ToList();
        _pending = chosen.Count;
        var failures = 0;
        foreach (var (_, _, fraction, file) in chosen)
        {
            while (_live.Active().Count > 0)
            {
                // Whoever is watching gets the whole connection.
                await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
            }

            try
            {
                if (await LoadAsync(file, fraction, cancellationToken).ConfigureAwait(false))
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
                }

                failures = 0;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested && IsExpected(ex))
            {
                _logger.LogDebug("TorBoxfin could not prepare a file: {Message}", ex.Message);
                if (++failures >= 3)
                {
                    // TorBox is down or asks to slow down. The next round continues.
                    return;
                }
            }

            _pending--;
        }
    }

    /// <summary>True when something had to be loaded.</summary>
    private async Task<bool> LoadAsync((DownloadKind Kind, long DownloadId, long FileId) id, double? fraction, CancellationToken cancellationToken)
    {
        await _slots.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(3));
            var file = new TorBoxCloudFile(_links, id);
            var loaded = false;
            var total = _cache.Total(file.Key);
            if (total is null)
            {
                using var part = await file.OpenAsync(0, 0, false, timeout.Token).ConfigureAwait(false);
                total = part.Total;
            }

            foreach (var (start, end) in Wanted(total.Value, fraction))
            {
                if (_cache.Find(file.Key, start) is { } piece && piece.End >= end)
                {
                    _cache.Touch(piece);
                    continue;
                }

                loaded |= await _cache.PutAsync(file.Key, start, end, total.Value, target => new CloudStream(file, null).CopyAsync(start, end, null, target, timeout.Token)).ConfigureAwait(false);
            }

            return loaded;
        }
        finally
        {
            _slots.Release();
        }
    }

    /// <summary>The beginning, the end, where many files keep their index, and the place to resume from.</summary>
    public static IEnumerable<(long Start, long End)> Wanted(long total, double? fraction)
    {
        if (total <= 0)
        {
            yield break;
        }

        yield return (0, Math.Min(HeadBytes, total) - 1);
        if (total > HeadBytes)
        {
            yield return (Math.Max(HeadBytes, total - TailBytes), total - 1);
        }

        if (fraction is > 0 and < 1)
        {
            // Whole megabytes, so that nearly the same place is not stored twice.
            var start = Math.Max(HeadBytes, ((long)(total * fraction.Value) - BeforeResume) >> 20 << 20);
            var end = Math.Min(start + HeadBytes, total - TailBytes) - 1;
            if (end > start)
            {
                yield return (start, end);
            }
        }
    }
}
