using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TorBoxfin.Services;

public sealed record MediaInfoState(bool Running, int Done, int Total, int Failed);

/// <summary>Work on the Jellyfin items that TorBoxfin created.</summary>
public sealed class MediaLibrary
{
    private readonly ILibraryManager _libraryManager;
    private readonly IFileSystem _fileSystem;
    private readonly ILogger<MediaLibrary> _logger;
    private readonly StreamLinks _links;
    private readonly SeekIndexService _seekIndex;
    private readonly ReplacedFiles _replaced;
    private (string Root, int Count, DateTime At) _counted = (string.Empty, 0, DateTime.MinValue);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _done;
    private int _total;
    private int _failed;

    public MediaLibrary(ILibraryManager libraryManager, IFileSystem fileSystem, ILogger<MediaLibrary> logger, StreamLinks links, SeekIndexService seekIndex, ReplacedFiles replaced)
    {
        _replaced = replaced;
        _seekIndex = seekIndex;
        _libraryManager = libraryManager;
        _fileSystem = fileSystem;
        _logger = logger;
        _links = links;
    }

    public MediaInfoState MediaInfo => new(_gate.CurrentCount == 0, _done, _total, _failed);

    /// <summary>
    /// Items in the plugin's folders, and every other .strm that points here: those switched from a
    /// mount, or imported by Sonarr and Radarr, live in folders of their own.
    /// </summary>
    public List<BaseItem> Items(string root)
    {
        var prefix = Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar;
        return _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Episode, BaseItemKind.Video, BaseItemKind.MusicVideo, BaseItemKind.Audio },
            IsVirtualItem = false,
            Recursive = true,
        }).Where(i => i.Path is not null && (i.Path.StartsWith(prefix, StringComparison.Ordinal) || _links.LinkOf(i) is not null)).ToList();
    }

    /// <summary>For the settings page, which asks every few seconds.</summary>
    public int Count(string root)
    {
        var counted = _counted;
        if (counted.Root != root || DateTime.UtcNow - counted.At > TimeSpan.FromSeconds(30))
        {
            _counted = counted = (root, Items(root).Count, DateTime.UtcNow);
        }

        return counted.Count;
    }

    /// <summary>
    /// Jellyfin only inspects a .strm file when it is first played. Reading duration, resolution and
    /// tracks up front gives quality badges, progress bars and resume from the start. Only the parts of
    /// a file that describe it are read.
    /// </summary>
    public async Task ReadMediaInfoAsync(string root, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        if (!await _gate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            var items = Items(root);
            var replaced = _replaced.All();
            var missing = items.Where(i => i.RunTimeTicks is null or <= 0 || replaced.Contains(i.Path)).ToList();
            _total = missing.Count;
            _done = 0;
            _failed = 0;
            // A few at a time: every probe asks TorBox for a link, and its limit is 300 a minute.
            var parallel = new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Plugin.Instance!.Configuration.MediaInfoParallel, 1, 8), CancellationToken = cancellationToken };
            await Parallel.ForEachAsync(missing, parallel, async (item, token) =>
            {
                try
                {
                    var options = new MetadataRefreshOptions(new DirectoryService(_fileSystem))
                    {
                        EnableRemoteContentProbe = true,
                        MetadataRefreshMode = MetadataRefreshMode.FullRefresh,
                    };
                    await item.RefreshMetadata(options, token).ConfigureAwait(false);
                    await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
                    if (item.RunTimeTicks is null or <= 0)
                    {
                        Interlocked.Increment(ref _failed);
                    }
                    else if (replaced.Contains(item.Path))
                    {
                        await _seekIndex.ForgetAsync(item, token).ConfigureAwait(false);
                        _replaced.Remove(item.Path);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Interlocked.Increment(ref _failed);
                    _logger.LogWarning("TorBoxfin could not read media info of {Name}: {Message}", item.Name, ex.Message);
                }

                var done = Interlocked.Increment(ref _done);
                progress?.Report(100.0 * done / _total);
            }).ConfigureAwait(false);

            if (_total > 0)
            {
                _logger.LogInformation("TorBoxfin read media info of {Count} items, {Failed} without result", _total, _failed);
            }

            await ReadSeekIndexesAsync(items, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>One after the other and only once per film, so that skipping is exact from the first play.</summary>
    private async Task ReadSeekIndexesAsync(List<BaseItem> items, CancellationToken cancellationToken)
    {
        int read = 0, failures = 0;
        foreach (var item in items.Where(_seekIndex.IsMissing))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await _seekIndex.EnsureAsync(item).ConfigureAwait(false))
            {
                read++;
                failures = 0;
            }
            else if (++failures >= 3)
            {
                // TorBox is down or asks to slow down. The next round continues.
                break;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken).ConfigureAwait(false);
        }

        if (read > 0)
        {
            _logger.LogInformation("TorBoxfin read the seek index of {Count} items", read);
        }
    }
}
