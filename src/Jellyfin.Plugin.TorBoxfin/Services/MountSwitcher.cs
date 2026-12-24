using System.Text.Json;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TorBoxfin.Services;

public sealed record SwitchReport(int Links, int Matched, int Subtitles, int Unmatched, IReadOnlyList<string> UnmatchedNames, int WatchStates, bool Applied, string? Record);

/// <summary>A link that was replaced, so it can be put back.</summary>
public sealed record SwitchedLink(string Link, string Target, string Created);

/// <summary>
/// For libraries made of symlinks into a mounted TorBox (rclone and similar): replaces each link
/// with a .strm of the same name, carries watch state over and records everything for undo.
/// </summary>
public sealed class MountSwitcher
{
    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly IUserDataManager _userData;
    private readonly TorBoxClient _client;
    private readonly SyncService _sync;
    private readonly KeyStore _keys;
    private readonly ITaskManager _tasks;
    private readonly ILogger<MountSwitcher> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public MountSwitcher(ILibraryManager libraryManager, IUserManager userManager, IUserDataManager userData, TorBoxClient client, SyncService sync, KeyStore keys, ITaskManager tasks, ILogger<MountSwitcher> logger)
    {
        _libraryManager = libraryManager;
        _userManager = userManager;
        _userData = userData;
        _client = client;
        _sync = sync;
        _keys = keys;
        _tasks = tasks;
        _logger = logger;
    }

    /// <summary>Finds the TorBox file behind a path relative to the mount.</summary>
    public static TorBoxFile? Match(ILookup<string, TorBoxFile> byName, string relative, long? size)
    {
        var parts = relative.Split('/');
        var candidates = byName[parts[^1]].ToList();
        if (size is { } known && candidates.Any(c => c.Size == known))
        {
            candidates = candidates.Where(c => c.Size == known).ToList();
        }

        if (candidates.Count < 2)
        {
            // A single name match still has to agree on the folder or the size.
            return candidates.FirstOrDefault(c => size == c.Size || Score(c, parts) > 1);
        }

        var ranked = candidates.Select(c => (File: c, Score: Score(c, parts))).OrderByDescending(c => c.Score).ToList();
        return ranked[0].Score > ranked[1].Score || ranked[0].File.Size == ranked[1].File.Size && ranked[0].Score > 1 ? ranked[0].File : null;
    }

    public async Task<SwitchReport> RunAsync(string folder, string mount, bool apply, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var links = FindLinks(folder, mount);
            var byName = (await _client.ListAsync(cancellationToken).ConfigureAwait(false)).ToLookup(f => f.Name, StringComparer.Ordinal);
            var matches = new List<(string Link, string Target, TorBoxFile File)>();
            var unmatched = new List<string>();
            foreach (var (link, target) in links)
            {
                var relative = Path.GetRelativePath(mount, target).Replace(Path.DirectorySeparatorChar, '/');
                long? size = null;
                var info = new FileInfo(target);
                if (info.Exists)
                {
                    size = info.Length;
                }

                var file = Match(byName, relative, size);
                if (file is not null && (LibraryPlanner.IsVideo(link) || LibraryPlanner.IsSubtitle(link)))
                {
                    matches.Add((link, target, file));
                }
                else
                {
                    unmatched.Add(Path.GetRelativePath(folder, link));
                }
            }

            var videos = matches.Count(m => LibraryPlanner.IsVideo(m.Link));
            var subtitles = matches.Count - videos;
            var names = unmatched.Order(StringComparer.OrdinalIgnoreCase).Take(50).ToList();
            if (!apply || matches.Count == 0)
            {
                return new SwitchReport(links.Count, videos, subtitles, unmatched.Count, names, 0, false, null);
            }

            var states = Capture(folder);
            var record = Path.Combine(_keys.Folder, $"switch-{DateTime.UtcNow:yyyyMMdd-HHmmss}.json");
            var done = new List<SwitchedLink>();
            Directory.CreateDirectory(_keys.Folder);
            foreach (var (link, target, file) in matches)
            {
                try
                {
                    var created = await ReplaceAsync(link, file, cancellationToken).ConfigureAwait(false);
                    if (created is not null)
                    {
                        done.Add(new SwitchedLink(link, target, created));
                        await File.WriteAllTextAsync(record, JsonSerializer.Serialize(done), CancellationToken.None).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is TorBoxException || ex is HttpRequestException)
                {
                    unmatched.Add(Path.GetRelativePath(folder, link));
                    _logger.LogWarning("TorBoxfin could not replace {Link}: {Message}", link, ex is HttpRequestException ? "download failed" : ex.Message);
                }
            }

            await ScanAsync(cancellationToken).ConfigureAwait(false);
            var restored = await RestoreAsync(folder, states, cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("TorBoxfin replaced {Count} mount links below {Folder}", done.Count, folder);
            return new SwitchReport(links.Count, done.Count(d => LibraryPlanner.IsVideo(d.Link)), done.Count(d => LibraryPlanner.IsSubtitle(d.Link)), unmatched.Count, unmatched.Take(50).ToList(), restored, true, record);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Puts the links of one run back.</summary>
    public async Task<int> UndoAsync(string record, CancellationToken cancellationToken)
    {
        var name = Path.GetFileName(record);
        var path = Path.Combine(_keys.Folder, name);
        if (!name.StartsWith("switch-", StringComparison.Ordinal) || !File.Exists(path))
        {
            return -1;
        }

        var count = 0;
        foreach (var item in JsonSerializer.Deserialize<List<SwitchedLink>>(await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false)) ?? new())
        {
            if (new FileInfo(item.Link).LinkTarget is not null)
            {
                continue;
            }

            File.Delete(item.Created);
            File.CreateSymbolicLink(item.Link, item.Target);
            count++;
        }

        File.Move(path, path + ".undone", true);
        await ScanAsync(cancellationToken).ConfigureAwait(false);
        return count;
    }

    /// <summary>
    /// Runs Jellyfin's library scan and waits for it. ValidateMediaLibrary only queues the scan and
    /// returns at once, long before the new items exist.
    /// </summary>
    private async Task ScanAsync(CancellationToken cancellationToken)
    {
        var scan = _tasks.ScheduledTasks.First(t => t.ScheduledTask.Key == "RefreshLibrary");
        var started = DateTime.UtcNow;
        _libraryManager.QueueLibraryScan();

        // A scan that was already running is cancelled and started again, so wait for one that began now.
        while (scan.State != TaskState.Idle || scan.LastExecutionResult is not { Status: TaskCompletionStatus.Completed } result || result.StartTimeUtc < started)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
            if (DateTime.UtcNow - started > TimeSpan.FromHours(2))
            {
                return;
            }
        }
    }

    private static int Score(TorBoxFile file, string[] relative)
    {
        var own = (file.Path.StartsWith(file.DownloadName + "/", StringComparison.Ordinal) ? file.Path : file.DownloadName + "/" + file.Path).Split('/');
        var score = 0;
        while (score < own.Length && score < relative.Length && string.Equals(own[^(score + 1)], relative[^(score + 1)], StringComparison.Ordinal))
        {
            score++;
        }

        return score;
    }

    private static List<(string Link, string Target)> FindLinks(string folder, string mount)
    {
        var prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(mount)) + Path.DirectorySeparatorChar;
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = true };
        var result = new List<(string, string)>();
        foreach (var entry in new DirectoryInfo(folder).EnumerateFiles("*", options))
        {
            if (entry.LinkTarget is { } target)
            {
                var full = Path.GetFullPath(target, entry.DirectoryName!);
                if (full.StartsWith(prefix, StringComparison.Ordinal))
                {
                    result.Add((entry.FullName, full));
                }
            }
        }

        return result;
    }

    private async Task<string?> ReplaceAsync(string link, TorBoxFile file, CancellationToken cancellationToken)
    {
        if (LibraryPlanner.IsVideo(link))
        {
            var strm = Path.ChangeExtension(link, ".strm");
            if (File.Exists(strm))
            {
                return null;
            }

            await File.WriteAllTextAsync(strm, _sync.StreamUrl(file) + "\n", cancellationToken).ConfigureAwait(false);
            File.Delete(link);
            return strm;
        }

        // A subtitle becomes a real file.
        var temp = link + ".part";
        await _sync.DownloadAsync(file, temp, cancellationToken).ConfigureAwait(false);
        File.Move(temp, link, true);
        return link;
    }

    private static string KeyOf(string folder, BaseItem item)
    {
        var relative = Path.GetRelativePath(folder, item.Path);
        return item.IsFolder ? relative : Path.Combine(Path.GetDirectoryName(relative) ?? string.Empty, Path.GetFileNameWithoutExtension(relative));
    }

    private List<BaseItem> ItemsBelow(string folder)
    {
        var prefix = Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar;
        return _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Episode, BaseItemKind.Video, BaseItemKind.MusicVideo, BaseItemKind.Series, BaseItemKind.Season },
            IsVirtualItem = false,
            Recursive = true,
        }).Where(i => i.Path is not null && i.Path.StartsWith(prefix, StringComparison.Ordinal)).ToList();
    }

    /// <summary>Everything about the items that would be lost if Jellyfin saw them as new.</summary>
    private Dictionary<string, Snapshot> Capture(string folder)
    {
        var users = Users();
        var sets = BoxSets();
        var result = new Dictionary<string, Snapshot>(StringComparer.Ordinal);
        foreach (var item in ItemsBelow(folder))
        {
            var states = new List<(Jellyfin.Database.Implementations.Entities.User, UserItemData)>();
            foreach (var user in users)
            {
                var data = _userData.GetUserData(user, item);
                if (data is not null && (data.Played || data.PlayCount > 0 || data.PlaybackPositionTicks > 0 || data.IsFavorite || data.Rating is not null))
                {
                    states.Add((user, data));
                }
            }

            var collections = sets.Where(s => s.GetLinkedChildren().Any(c => c.Id == item.Id)).Select(s => s.Id).ToList();
            result.TryAdd(KeyOf(folder, item), new Snapshot(item.Id, item.Path, item.DateCreated, new Dictionary<string, string>(item.ProviderIds), states, collections));
        }

        return result;
    }

    private async Task<int> RestoreAsync(string folder, Dictionary<string, Snapshot> snapshots, CancellationToken cancellationToken)
    {
        var restored = 0;
        var memberships = new Dictionary<Guid, List<(Snapshot Old, BaseItem New)>>();
        foreach (var item in ItemsBelow(folder))
        {
            if (!snapshots.TryGetValue(KeyOf(folder, item), out var old) || old.Id == item.Id)
            {
                continue;
            }

            foreach (var (user, data) in old.States)
            {
                var target = _userData.GetUserData(user, item);
                if (target is null)
                {
                    continue;
                }

                target.Played = data.Played;
                target.PlayCount = data.PlayCount;
                target.PlaybackPositionTicks = data.PlaybackPositionTicks;
                target.IsFavorite = data.IsFavorite;
                target.Rating = data.Rating;
                target.LastPlayedDate = data.LastPlayedDate;
                _userData.SaveUserData(user, item, target, UserDataSaveReason.Import, cancellationToken);
                restored++;
            }

            item.DateCreated = old.DateCreated;
            foreach (var (provider, id) in old.ProviderIds)
            {
                item.ProviderIds.TryAdd(provider, id);
            }

            await item.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, cancellationToken).ConfigureAwait(false);
            foreach (var set in old.Collections)
            {
                if (!memberships.TryGetValue(set, out var list))
                {
                    memberships[set] = list = new();
                }

                list.Add((old, item));
            }
        }

        foreach (var set in BoxSets())
        {
            if (!memberships.TryGetValue(set.Id, out var members))
            {
                continue;
            }

#pragma warning disable CS0618 // Older links are stored by path.
            set.LinkedChildren = set.LinkedChildren
                .Where(link => !members.Any(m => link.ItemId == m.Old.Id || link.ItemId == m.New.Id || string.Equals(link.Path, m.Old.Path, StringComparison.Ordinal)))
                .Concat(members.Select(m => LinkedChild.Create(m.New)))
                .ToArray();
#pragma warning restore CS0618
            await set.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, cancellationToken).ConfigureAwait(false);
        }

        return restored;
    }

    private List<BoxSet> BoxSets()
        => _libraryManager.GetItemList(new InternalItemsQuery { IncludeItemTypes = new[] { BaseItemKind.BoxSet }, Recursive = true }).OfType<BoxSet>().ToList();

    private IReadOnlyList<Jellyfin.Database.Implementations.Entities.User> Users()
    {
#if JELLYFIN_1011
        // Early 10.11 releases have a Users property, later ones a GetUsers method.
        var users = typeof(IUserManager).GetMethod("GetUsers", Type.EmptyTypes) is { } method
            ? method.Invoke(_userManager, null)
            : typeof(IUserManager).GetProperty("Users")!.GetValue(_userManager);
        return ((IEnumerable<Jellyfin.Database.Implementations.Entities.User>)users!).ToList();
#else
        return _userManager.GetUsers().ToList();
#endif
    }

    private sealed record Snapshot(Guid Id, string Path, DateTime DateCreated, Dictionary<string, string> ProviderIds, List<(Jellyfin.Database.Implementations.Entities.User User, UserItemData Data)> States, List<Guid> Collections);
}
