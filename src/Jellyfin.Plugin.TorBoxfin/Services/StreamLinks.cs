using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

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
        return $"{Route}{file.Kind.ToString().ToLowerInvariant()}/{file.DownloadId}/{file.FileId}/video{extension}?sig={Sign(file.Kind, file.DownloadId, file.FileId)}";
    }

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
        var signature = uri.Query.StartsWith("?sig=", StringComparison.Ordinal) ? uri.Query[5..] : null;
        return parts.Length == 4 && Enum.TryParse<DownloadKind>(parts[0], true, out var kind) && long.TryParse(parts[1], out var download)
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

        var url = await _client.LinkAsync(kind, downloadId, fileId, userIp, cancellationToken).ConfigureAwait(false);
        if (_cache.Count > 2000)
        {
            _cache.Clear();
        }

        _cache[key] = (url, now + Keep);
        return url;
    }

    public void Forget() => _cache.Clear();
}
