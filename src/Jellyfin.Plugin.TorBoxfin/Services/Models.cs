namespace Jellyfin.Plugin.TorBoxfin.Services;

public enum DownloadKind
{
    Torrent,
    Usenet,
    WebDl,
}

/// <summary>One file of one TorBox download.</summary>
public sealed record TorBoxFile(DownloadKind Kind, long DownloadId, long FileId, string DownloadName, string Path, long Size)
{
    public string Name => Path.Split('/')[^1];
}

public sealed record Account(int Plan, string? Email, DateTimeOffset? PaidUntil);

public sealed class SyncReport
{
    public DateTimeOffset StartedAt { get; set; }

    public DateTimeOffset FinishedAt { get; set; }

    public int Added { get; set; }

    public int Unchanged { get; set; }

    public int Removed { get; set; }

    public int Downloads { get; set; }

    public int Movies { get; set; }

    public int Episodes { get; set; }

    public bool LibraryChanged => Added > 0 || Removed > 0;

    public List<string> Errors { get; } = new();

    public List<string> Warnings { get; } = new();
}
