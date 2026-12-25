using System.Collections.Concurrent;
using Jellyfin.MediaEncoding.Keyframes;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TorBoxfin.Services;

/// <summary>
/// Gives Jellyfin the key frame positions of TorBox films. It reads them itself for local files only
/// and otherwise guesses, which makes skipping inexact when a film is repackaged for a browser.
/// </summary>
public sealed class SeekIndexService
{
    private readonly StreamLinks _links;
    private readonly StartCache _cache;
    private readonly IKeyframeRepository _repository;
    private readonly ILogger<SeekIndexService> _logger;
    private readonly ConcurrentDictionary<Guid, Lazy<Task<bool>>> _running = new();

    /// <summary>Files without a usable index are not read again until Jellyfin restarts or they change.</summary>
    private readonly ConcurrentDictionary<Guid, string> _without = new();

    public SeekIndexService(StreamLinks links, StartCache cache, IKeyframeRepository repository, ILogger<SeekIndexService> logger)
    {
        _links = links;
        _cache = cache;
        _repository = repository;
        _logger = logger;
    }

    /// <summary>True when there is something left to do for this item.</summary>
    public bool IsMissing(BaseItem item)
        => _links.LinkOf(item) is { } link && IsSupported(link) && !IsKnownWithout(item.Id, link)
            && (_repository.GetKeyframeData(item.Id).Count == 0 || _links.Modern(link) != link);

    /// <summary>True when the index was read, or the file is known to have none.</summary>
    public async Task<bool> EnsureAsync(BaseItem item)
    {
        if (_links.LinkOf(item) is not { } link || !IsSupported(link) || IsKnownWithout(item.Id, link))
        {
            return true;
        }

        var run = _running.GetOrAdd(item.Id, _ => new Lazy<Task<bool>>(() => ReadAsync(item, link)));
        try
        {
            return await run.Value.ConfigureAwait(false);
        }
        finally
        {
            _running.TryRemove(new KeyValuePair<Guid, Lazy<Task<bool>>>(item.Id, run));
        }
    }

    /// <summary>For an item that stands for another file now.</summary>
    public Task ForgetAsync(BaseItem item, CancellationToken cancellationToken) => _repository.DeleteKeyframeDataAsync(item.Id, cancellationToken);

    /// <summary>Only Matroska keeps its key frames in one place, and only there does Jellyfin use them.</summary>
    private static bool IsSupported(string link) => new Uri(link).AbsolutePath.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase);

    private bool IsKnownWithout(Guid itemId, string link) => _without.TryGetValue(itemId, out var known) && known == link;

    private async Task<bool> ReadAsync(BaseItem item, string link)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        try
        {
            if (_repository.GetKeyframeData(item.Id).Count == 0)
            {
                var file = new TorBoxCloudFile(_links, _links.TryRead(link)!.Value);
                var index = await MatroskaIndex.ReadAsync((offset, length, token) => ReadRangeAsync(file, offset, length, token), timeout.Token).ConfigureAwait(false);
                if (index is null)
                {
                    _without[item.Id] = link;
                    return true;
                }

                await _repository.SaveKeyframeDataAsync(item.Id, new KeyframeData(index.DurationTicks, index.KeyframeTicks), timeout.Token).ConfigureAwait(false);
            }

            // Jellyfin only uses the index when the address ends in .mkv, which those of older versions
            // did not. The .strm file itself stays as it is.
            if (_links.Modern(link) is { } modern && item.ShortcutPath != modern)
            {
                item.ShortcutPath = modern;
                await item.UpdateToRepositoryAsync(ItemUpdateType.MetadataImport, timeout.Token).ConfigureAwait(false);
            }

            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException || ex is IOException || ex is TorBoxException || ex is TimeoutException || ex is OperationCanceledException)
        {
            _logger.LogDebug("TorBoxfin could not read a seek index: {Message}", ex.Message);
            return false;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // For example an item that was deleted in the meantime. Playback works without the index.
            _without[item.Id] = link;
            _logger.LogDebug(ex, "TorBoxfin could not store a seek index");
            return true;
        }
    }

    private async Task<ReadOnlyMemory<byte>> ReadRangeAsync(TorBoxCloudFile file, long offset, int length, CancellationToken cancellationToken)
    {
        CloudPart? part = null;
        try
        {
            var total = _cache.Total(file.Key);
            if (total is null)
            {
                part = await file.OpenAsync(offset, offset + length - 1, false, cancellationToken).ConfigureAwait(false);
                total = part.Total;
            }

            var end = Math.Min(offset + length, total.Value) - 1;
            if (offset > end)
            {
                return ReadOnlyMemory<byte>.Empty;
            }

            using var memory = new MemoryStream((int)(end - offset + 1));
            var first = part;
            part = null;
            await new CloudStream(file, _cache).CopyAsync(offset, end, first, memory, cancellationToken).ConfigureAwait(false);
            return memory.ToArray();
        }
        catch (RangeException)
        {
            return ReadOnlyMemory<byte>.Empty;
        }
        finally
        {
            part?.Dispose();
        }
    }
}
