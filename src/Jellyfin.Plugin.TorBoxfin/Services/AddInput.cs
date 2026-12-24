namespace Jellyfin.Plugin.TorBoxfin.Services;

public sealed record AddInput(DownloadKind Kind, string? Link, byte[]? File, string? FileName)
{
    private const int MaxFileBytes = 10 * 1024 * 1024;

    /// <summary>Works out what was pasted or chosen. Null when it is nothing TorBox can take.</summary>
    public static AddInput? Read(string? link, string? fileName, string? fileData, string? type)
    {
        if (!string.IsNullOrEmpty(fileData))
        {
            var extension = Path.GetExtension(fileName ?? string.Empty).ToLowerInvariant();
            if (extension is not (".torrent" or ".nzb") || fileData.Length > MaxFileBytes / 3 * 4 + 4)
            {
                return null;
            }

            var bytes = new byte[fileData.Length];
            return Convert.TryFromBase64String(fileData, bytes, out var length) && length > 0
                ? new AddInput(extension == ".torrent" ? DownloadKind.Torrent : DownloadKind.Usenet, null, bytes[..length], "upload" + extension)
                : null;
        }

        link = link?.Trim();
        if (string.IsNullOrEmpty(link) || link.Length > 4000 || link.Any(char.IsControl))
        {
            return null;
        }

        if (link.StartsWith("magnet:?", StringComparison.OrdinalIgnoreCase))
        {
            return new AddInput(DownloadKind.Torrent, link, null, null);
        }

        if (!Uri.TryCreate(link, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return null;
        }

        // Indexers hand out NZB links without the extension, so the choice on the page wins.
        var usenet = type == "usenet" || (type != "web" && (uri.AbsolutePath.EndsWith(".nzb", StringComparison.OrdinalIgnoreCase) || uri.Query.Contains("t=get", StringComparison.OrdinalIgnoreCase)));
        return new AddInput(usenet ? DownloadKind.Usenet : DownloadKind.WebDl, link, null, null);
    }
}
