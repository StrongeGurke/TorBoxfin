using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using MediaBrowser.Controller.Entities;

namespace Jellyfin.Plugin.TorBoxfin.Services;

/// <summary>
/// The address written into .strm files points at this Jellyfin server, not at TorBox, so it never
/// expires and holds no key. It is signed, so only files the plugin published can be requested.
/// </summary>
public sealed class StreamLinks
{
    public const string Route = "/TorBoxfin/Stream/";

    private static readonly TimeSpan Keep = TimeSpan.FromMinutes(45);

    private readonly KeyStore _keys;
    private readonly TorBoxClient _client;
    private readonly ConcurrentDictionary<string, (Uri Url, DateTimeOffset Until)> _cache = new();
    private readonly ConcurrentDictionary<string, Lazy<Task<Uri>>> _asking = new();
    private volatile Dictionary<(DownloadKind, long, long), string> _names = new();

    public StreamLinks(KeyStore keys, TorBoxClient client)
    {
        _keys = keys;
        _client = client;
    }

    public string Sign(DownloadKind kind, long downloadId, long fileId)
    {
        using var hmac = new HMACSHA256(_keys.SigningSecret);
        var hash = hmac.ComputeHash(Encoding.ASCII.GetBytes($"{(int)kind}/{downloadId}/{fileId}"));
        return Convert.ToHexString(hash, 0, 16).ToLowerInvariant();
    }

    public bool IsValid(DownloadKind kind, long downloadId, long fileId, string? signature)
        => signature is not null && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Sign(kind, downloadId, fileId)), Encoding.ASCII.GetBytes(signature));

    public string PathFor(TorBoxFile file)
    {
        var extension = System.IO.Path.GetExtension(file.Name).ToLowerInvariant();
        return PathFor((file.Kind, file.DownloadId, file.FileId), extension);
    }

    /// <summary>The address ends in the real extension, because Jellyfin decides by it what a file can do.</summary>
    private string PathFor((DownloadKind Kind, long DownloadId, long FileId) file, string extension)
        => $"{Route}{file.Kind.ToString().ToLowerInvariant()}/{file.DownloadId}/{file.FileId}/{Sign(file.Kind, file.DownloadId, file.FileId)}/video{extension}";

    /// <summary>The same address in the current form. Older versions put the signature behind a question mark.</summary>
    public string? Modern(string? url)
        => TryRead(url) is { } file && new Uri(url!.Trim()) is var uri
            ? url.Trim()[..url.Trim().IndexOf(Route, StringComparison.OrdinalIgnoreCase)] + PathFor(file, System.IO.Path.GetExtension(uri.AbsolutePath).ToLowerInvariant())
            : null;

    /// <summary>The address behind a Jellyfin item, or null when the item is not ours.</summary>
    public string? LinkOf(BaseItem item)
    {
        if (item.Path is null || !item.Path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        // Jellyfin remembers the address once it has looked at the file.
        if (!string.IsNullOrEmpty(item.ShortcutPath))
        {
            if (TryRead(item.ShortcutPath) is not null)
            {
                return item.ShortcutPath;
            }

            if (!item.ShortcutPath.Contains(Route, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
        }

        try
        {
            var file = new FileInfo(item.Path);
            var url = file.Exists && file.Length <= 4096 ? File.ReadAllText(item.Path).Trim() : null;
            return TryRead(url) is null ? null : url;
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Remembers what the files are called, for people who look at what is playing.</summary>
    public void Remember(IEnumerable<TorBoxFile> files)
    {
        var names = new Dictionary<(DownloadKind, long, long), string>();
        foreach (var file in files)
        {
            names[(file.Kind, file.DownloadId, file.FileId)] = file.Name;
        }

        _names = names;
    }

    public string? NameOf((DownloadKind Kind, long DownloadId, long FileId) file) => _names.GetValueOrDefault(file);

    /// <summary>Reads the file a .strm address stands for, or null when it is not one of ours.</summary>
    public (DownloadKind Kind, long DownloadId, long FileId)? TryRead(string? url)
    {
        if (url is null || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
        {
            return null;
        }

        var at = uri.AbsolutePath.IndexOf(Route, StringComparison.OrdinalIgnoreCase);
        if (at < 0)
        {
            return null;
        }

        var parts = uri.AbsolutePath[(at + Route.Length)..].Split('/');
        var signature = parts.Length == 5 ? parts[3] : uri.Query.StartsWith("?sig=", StringComparison.Ordinal) ? uri.Query[5..] : null;
        return parts.Length is 4 or 5 && Enum.TryParse<DownloadKind>(parts[0], true, out var kind) && long.TryParse(parts[1], out var download)
            && long.TryParse(parts[2], out var file) && IsValid(kind, download, file, signature)
            ? (kind, download, file)
            : null;
    }

    /// <summary>A CDN link, reused for a while so that seeking does not ask TorBox again every time.</summary>
    public async Task<Uri> ResolveAsync(DownloadKind kind, long downloadId, long fileId, string? userIp, bool fresh, CancellationToken cancellationToken)
    {
        var key = $"{(int)kind}/{downloadId}/{fileId}/{userIp}";
        var now = DateTimeOffset.UtcNow;
        if (!fresh && _cache.TryGetValue(key, out var hit) && hit.Until > now)
        {
            return hit.Url;
        }

        // Several requests for the same file at once, as when a player starts, share one answer.
        var ask = _asking.GetOrAdd(key, _ => new Lazy<Task<Uri>>(() => AskAsync(key, kind, downloadId, fileId, userIp)));
        return await ask.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<Uri> AskAsync(string key, DownloadKind kind, long downloadId, long fileId, string? userIp)
    {
        Uri url;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            url = await _client.LinkAsync(kind, downloadId, fileId, userIp, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw new TorBoxException("TorBox did not answer in time.");
        }
        finally
        {
            _asking.TryRemove(key, out _);
        }

        var now = DateTimeOffset.UtcNow;
        if (_cache.Count > 2000)
        {
            foreach (var old in _cache.Where(c => c.Value.Until <= now).ToList())
            {
                _cache.TryRemove(old);
            }
        }

        _cache[key] = (url, now + Keep);
        return url;
    }

    public void Forget() => _cache.Clear();
}
