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

/// <summary>One download as TorBox reports it, finished or not.</summary>
public sealed record TorBoxDownload(DownloadKind Kind, long Id, string Name, string State, double Progress, long Size, long Speed, long? EtaSeconds, bool Ready, DateTimeOffset? ExpiresAt)
{
    public bool Failed => State.StartsWith("failed", StringComparison.OrdinalIgnoreCase) || State.StartsWith("error", StringComparison.OrdinalIgnoreCase);

    public bool Running => !Ready && !Failed;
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

    /// <summary>Files that would be removed, but are kept for now because so many vanished at once.</summary>
    public int HeldBack { get; set; }

    /// <summary>TorBox did not answer, or refused the key.</summary>
    public bool ListingFailed { get; set; }

    public List<string> Errors { get; } = new();

    public List<string> Warnings { get; } = new();
}
