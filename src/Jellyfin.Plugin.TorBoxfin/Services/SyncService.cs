using System.Text.Json;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TorBoxfin.Services;

/// <summary>Keeps the library folder equal to the plan. Only files listed in its manifest are ever touched.</summary>
public sealed class SyncService
{
    private readonly TorBoxClient _client;
    private readonly StreamLinks _links;
    private readonly KeyStore _keys;
    private readonly ReplacedFiles _replaced;
    private readonly IServerApplicationHost _host;
    private readonly ILibraryMonitor _monitor;
    private readonly ILogger<SyncService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    internal HttpClient Http { get; init; } = new() { Timeout = TimeSpan.FromMinutes(5) };

    public SyncService(TorBoxClient client, StreamLinks links, KeyStore keys, ReplacedFiles replaced, IServerApplicationHost host, ILibraryMonitor monitor, ILogger<SyncService> logger)
    {
        _client = client;
        _links = links;
        _keys = keys;
        _replaced = replaced;
        _host = host;
        _monitor = monitor;
        _logger = logger;
    }

    public bool IsRunning => _gate.CurrentCount == 0;

    public SyncReport? LastReport { get; private set; }

    /// <summary>Every download of the account as of the last sync, finished or not.</summary>
    public IReadOnlyList<TorBoxDownload> Downloads { get; private set; } = Array.Empty<TorBoxDownload>();

    private volatile bool _removeNow;

    /// <summary>The next sync removes what was held back.</summary>
    public void ConfirmRemovals() => _removeNow = true;

    public void Forget() => Downloads = Array.Empty<TorBoxDownload>();

    private string? _localUrl;

    public string ServerUrl
    {
        get
        {
            var configured = Plugin.Instance!.Configuration.ServerUrl?.Trim();
            if (!string.IsNullOrEmpty(configured))
            {
                return configured.TrimEnd('/');
            }

            // Jellyfin reports the address of a network card, which changes with containers and VPNs.
            // The loopback address does not.
            // Jellyfin may log a warning on every call, and this runs once per file: ask only once.
            var local = new UriBuilder(_localUrl ??= _host.GetApiUrlForLocalAccess(allowHttps: false)) { Host = "127.0.0.1" };
            return local.Uri.AbsoluteUri.TrimEnd('/');
        }
    }

    public string StreamUrl(TorBoxFile file) => ServerUrl + _links.PathFor(file);

    private string ManifestPath => Path.Combine(_keys.Folder, "manifest.json");

    public async Task DownloadAsync(TorBoxFile file, string path, CancellationToken cancellationToken)
    {
        var url = await _links.ResolveAsync(file.Kind, file.DownloadId, file.FileId, null, false, cancellationToken).ConfigureAwait(false);
        byte[] content;
        try
        {
            content = await Http.GetByteArrayAsync(url, cancellationToken).ConfigureAwait(false);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Must not look like a cancelled sync, which would end it for all other files too.
            throw new TorBoxException("TorBox did not answer in time.");
        }

        await File.WriteAllBytesAsync(path, content, cancellationToken).ConfigureAwait(false);
    }

    public async Task<SyncReport> RunAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var report = new SyncReport { StartedAt = DateTimeOffset.UtcNow };
        try
        {
            await SyncAsync(report, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TorBoxException || ex is IOException || ex is UnauthorizedAccessException)
        {
            report.Errors.Add(ex.Message);
            report.ListingFailed = ex is TorBoxException;
            _logger.LogWarning("TorBoxfin sync failed: {Message}", ex.Message);
        }
        finally
        {
            report.FinishedAt = DateTimeOffset.UtcNow;
            LastReport = report;
            _gate.Release();
        }

        return report;
    }

    private async Task SyncAsync(SyncReport report, CancellationToken cancellationToken)
    {
        var plugin = Plugin.Instance!;
        var config = plugin.Configuration;
        var listing = await _client.ListAllAsync(cancellationToken).ConfigureAwait(false);
        Downloads = listing.Downloads;
        _links.Remember(listing.Files);
        var files = listing.Files
            .Where(f => f.Kind switch
            {
                DownloadKind.Torrent => config.IncludeTorrents,
                DownloadKind.Usenet => config.IncludeUsenet,
                _ => config.IncludeWebDownloads,
            })
            .ToList();
        var plan = LibraryPlanner.Build(files, Math.Max(0, config.MinVideoSizeMb) * 1024L * 1024, config.DownloadSubtitles, config.WriteFileTree, TitleRules.Parse(config.TitleRules));
        report.Downloads = files.Select(f => (f.Kind, f.DownloadId)).Distinct().Count();
        report.Movies = plan.Movies;
        report.Episodes = plan.Episodes;
        if (plan.HiddenDuplicates > 0)
        {
            report.Warnings.Add($"{plan.HiddenDuplicates} episode(s) exist more than once on TorBox. The largest file is shown.");
        }

        var root = plugin.LibraryRoot;
        Directory.CreateDirectory(root);
        var manifest = Load();
        if (manifest.Root != root)
        {
            // The folder was changed. What is in the old one stays there.
            manifest = new Manifest { Root = root };
        }

        // Removals that follow from a changed setting are intended.
        var settings = string.Join('|', config.IncludeTorrents, config.IncludeUsenet, config.IncludeWebDownloads, config.MinVideoSizeMb, config.DownloadSubtitles, config.WriteFileTree, config.TitleRules);
        var sameSettings = manifest.Settings is null || manifest.Settings == settings;
        if (plan.Files.Count == 0 && manifest.Files.Count > 0 && (sameSettings || listing.Files.Count == 0))
        {
            report.Warnings.Add($"TorBox listed no videos, so the {manifest.Files.Count} existing files were kept. Remove the folder yourself if that is intended.");
            return;
        }

        var wanted = new HashSet<string>(StringComparer.Ordinal);
        var changed = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            foreach (var planned in plan.Files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var path = Path.Combine(root, planned.Path);
                if (!PathSafety.IsUnder(root, path))
                {
                    continue;
                }

                wanted.Add(planned.Path);
                try
                {
                    if (await WriteAsync(planned, path, manifest, report, cancellationToken).ConfigureAwait(false))
                    {
                        changed.Add(ItemFolder(root, planned.Path));
                        if (report.Added % 25 == 0)
                        {
                            Save(manifest);
                        }
                    }
                }
                catch (Exception ex) when (ex is TorBoxException || ex is IOException || ex is HttpRequestException || ex is UnauthorizedAccessException)
                {
                    report.Errors.Add($"{planned.Path}: {(ex is HttpRequestException ? "download failed" : ex.Message)}");
                }
            }

            var obsolete = manifest.Files.Keys.Concat(OwnStreamFiles(root, manifest.Files.Keys)).Where(k => !wanted.Contains(k)).ToHashSet(StringComparer.Ordinal);
            if (config.ProtectRemovals && !_removeNow && (sameSettings || manifest.HeldSince is not null) && RemovalGuard.IsLarge(obsolete.Count, manifest.Files.Count))
            {
                manifest.HeldSince ??= DateTimeOffset.UtcNow;
                if (DateTimeOffset.UtcNow - manifest.HeldSince < RemovalGuard.Wait)
                {
                    report.HeldBack = obsolete.Count;
                    report.Warnings.Add($"{obsolete.Count} files are missing on TorBox at once. They are kept for {RemovalGuard.Wait.TotalHours:0} hours in case this is a temporary fault. Use 'Remove them now' if you deleted them on purpose.");
                    obsolete.Clear();
                }
            }

            if (report.HeldBack == 0)
            {
                manifest.HeldSince = null;
                _removeNow = false;
            }

            manifest.Settings = settings;
            if (report.HeldBack > 0)
            {
                _logger.LogWarning("TorBoxfin: {Count} missing files are kept for now", report.HeldBack);
            }

            foreach (var gone in obsolete)
            {
                var path = Path.Combine(root, gone);
                if (PathSafety.IsUnder(root, path) && File.Exists(path))
                {
                    File.Delete(path);
                    report.Removed++;
                    changed.Add(ItemFolder(root, gone));
                    Prune(root, Path.GetDirectoryName(path));
                }

                manifest.Files.Remove(gone);
            }
        }
        finally
        {
            Save(manifest);
        }

        foreach (var folder in changed)
        {
            _monitor.ReportFileSystemChanged(folder);
        }

        if (report.LibraryChanged)
        {
            _logger.LogInformation("TorBoxfin: {Added} added, {Removed} removed, {Movies} movies, {Episodes} episodes", report.Added, report.Removed, report.Movies, report.Episodes);
        }
    }

    private async Task<bool> WriteAsync(PlannedFile planned, string path, Manifest manifest, SyncReport report, CancellationToken cancellationToken)
    {
        var source = planned.Source;
        var stamp = planned.Subtitle ? $"{(int)source.Kind}/{source.DownloadId}/{source.FileId}/{source.Size}" : StreamUrl(source);
        var known = manifest.Files.TryGetValue(planned.Path, out var old);
        if (known && (old == stamp || (!planned.Subtitle && _links.Modern(old) == stamp)) && File.Exists(path))
        {
            report.Unchanged++;
            return false;
        }

        if (!known && File.Exists(path) && !(planned.Subtitle ? new FileInfo(path).Length == source.Size : IsOwn(path)))
        {
            report.Warnings.Add($"Left '{planned.Path}' alone: a file with this name already exists.");
            return false;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".part";
        if (planned.Subtitle)
        {
            await DownloadAsync(source, temp, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await File.WriteAllTextAsync(temp, stamp + "\n", cancellationToken).ConfigureAwait(false);
        }

        // The file tree is not part of a library.
        var replaced = !planned.Subtitle && File.Exists(path) && _links.TryRead(old) is { } before && before != _links.TryRead(stamp)
            && !planned.Path.StartsWith(LibraryPlanner.FilesFolder + "/", StringComparison.Ordinal);
        File.Move(temp, path, true);
        if (replaced)
        {
            _replaced.Add(path);
        }

        manifest.Files[planned.Path] = stamp;
        report.Added++;
        return true;
    }

    /// <summary>A .strm carrying our signature was written by this server, even if the manifest was lost.</summary>
    private bool IsOwn(string path)
    {
        var info = new FileInfo(path);
        return info.LinkTarget is null && info.Length < 4096 && _links.TryRead(File.ReadAllText(path)) is not null;
    }

    /// <summary>Files of ours that the manifest does not know. The known ones need not be opened to find out.</summary>
    private IEnumerable<string> OwnStreamFiles(string root, ICollection<string> known)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var top in new[] { LibraryPlanner.MoviesFolder, LibraryPlanner.ShowsFolder, LibraryPlanner.FilesFolder })
        {
            var folder = Path.Combine(root, top);
            if (!Directory.Exists(folder))
            {
                continue;
            }

            foreach (var path in Directory.EnumerateFiles(folder, "*.strm", options))
            {
                var relative = Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');
                if (!known.Contains(relative) && IsOwn(path))
                {
                    yield return relative;
                }
            }
        }
    }

    /// <summary>The movie or show folder, so Jellyfin only rescans what changed.</summary>
    private static string ItemFolder(string root, string relative)
    {
        var parts = relative.Split('/');
        return parts.Length > 2 ? Path.Combine(root, parts[0], parts[1]) : Path.Combine(root, parts[0]);
    }

    private static void Prune(string root, string? folder)
    {
        // The top folders are library locations and stay.
        while (folder is not null && PathSafety.IsUnder(root, folder) && Path.GetDirectoryName(folder) != root && !Directory.EnumerateFileSystemEntries(folder).Any())
        {
            Directory.Delete(folder);
            folder = Path.GetDirectoryName(folder);
        }
    }

    private Manifest Load()
    {
        try
        {
            if (!File.Exists(ManifestPath))
            {
                return new Manifest();
            }

            var saved = File.ReadAllBytes(ManifestPath);
            var manifest = JsonSerializer.Deserialize<Manifest>(saved) ?? new Manifest();
            manifest.Saved = saved;
            return manifest;
        }
        catch (JsonException)
        {
            return new Manifest();
        }
    }

    private void Save(Manifest manifest)
    {
        // Most syncs find nothing new. Writing the list anyway would wear out SD cards and SSDs.
        var content = JsonSerializer.SerializeToUtf8Bytes(manifest);
        if (manifest.Saved is { } saved && saved.AsSpan().SequenceEqual(content))
        {
            return;
        }

        Directory.CreateDirectory(_keys.Folder);
        File.WriteAllBytes(ManifestPath + ".tmp", content);
        File.Move(ManifestPath + ".tmp", ManifestPath, true);
        manifest.Saved = content;
    }

    private sealed class Manifest
    {
        /// <summary>The file as it is on disk.</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public byte[]? Saved { get; set; }

        public string Root { get; set; } = string.Empty;

        public DateTimeOffset? HeldSince { get; set; }

        public string? Settings { get; set; }

        public Dictionary<string, string> Files { get; set; } = new(StringComparer.Ordinal);
    }
}
