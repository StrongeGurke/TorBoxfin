using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Mime;
using Jellyfin.Plugin.TorBoxfin.Services;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.TorBoxfin.Api;

public sealed record KeyRequest(string? ApiKey);

public sealed record AddRequest(string? Link, string? FileName, string? FileData, string? Password, string? Type);

public sealed record DeviceRequest(string? DeviceCode);

public sealed record SwitchRequest(string? Folder, string? Mount, bool Apply, string? Record);

/// <summary>Endpoints of the settings page. Administrators only. The API key can be set but never read.</summary>
[ApiController]
[Route("TorBoxfin")]
[Authorize(Policy = "RequiresElevation")]
[Produces(MediaTypeNames.Application.Json)]
public class AdminController : ControllerBase
{
    private const int ExpiryDays = 7;

    private readonly KeyStore _keys;
    private readonly TorBoxClient _client;
    private readonly StreamLinks _links;
    private readonly SyncService _sync;
    private readonly BackgroundSync _background;
    private readonly MediaLibrary _media;
    private readonly LibrarySetup _setup;
    private readonly MountSwitcher _switcher;
    private readonly ILibraryManager _libraryManager;
    private readonly StartCache _cache;
    private readonly LiveStreams _live;
    private readonly PrefetchService _prefetch;

    public AdminController(KeyStore keys, TorBoxClient client, StreamLinks links, SyncService sync, BackgroundSync background, MediaLibrary media, LibrarySetup setup, MountSwitcher switcher, ILibraryManager libraryManager, StartCache cache, LiveStreams live, PrefetchService prefetch)
    {
        _cache = cache;
        _live = live;
        _prefetch = prefetch;
        _keys = keys;
        _client = client;
        _links = links;
        _sync = sync;
        _background = background;
        _media = media;
        _setup = setup;
        _switcher = switcher;
        _libraryManager = libraryManager;
    }

    [HttpGet("Status")]
    public async Task<ActionResult<object>> Status([FromQuery] bool account, CancellationToken cancellationToken)
    {
        var plugin = Plugin.Instance!;
        var connected = _keys.ApiKey is not null;
        object? user = null;
        string? accountError = null;
        if (account && connected)
        {
            try
            {
                var me = await _client.AccountAsync(cancellationToken).ConfigureAwait(false);
                user = new { email = me.Email, plan = PlanName(me.Plan), paidUntil = me.PaidUntil };
            }
            catch (TorBoxException ex)
            {
                accountError = ex.Message;
            }
        }

        var report = _sync.LastReport;
        var libraries = _setup.Libraries();
        return Ok(new
        {
            version = typeof(Plugin).Assembly.GetName().Version?.ToString(3),
            connected,
            account = user,
            accountError,
            syncing = _sync.IsRunning,
            mediaInfo = new { running = _media.MediaInfo.Running, done = _media.MediaInfo.Done, total = _media.MediaInfo.Total, failed = _media.MediaInfo.Failed },
            items = _media.Count(plugin.LibraryRoot),
            libraryRoot = plugin.LibraryRoot,
            defaultServerUrl = _sync.ServerUrl,
            folders = new[] { (Name: LibraryPlanner.MoviesFolder, Type: "movies"), (Name: LibraryPlanner.ShowsFolder, Type: "tvshows") }.Select(f =>
            {
                var path = Path.Combine(plugin.LibraryRoot, f.Name);
                return new { name = f.Name, type = f.Type, path, library = libraries.FirstOrDefault(l => l.Folders.Contains(path, StringComparer.Ordinal))?.Name };
            }),
            libraries = libraries.Select(l => new { name = l.Name, type = l.Type }),
            lastSync = report is null ? null : new
            {
                finishedAt = report.FinishedAt,
                downloads = report.Downloads,
                movies = report.Movies,
                episodes = report.Episodes,
                added = report.Added,
                removed = report.Removed,
                heldBack = report.HeldBack,
                errors = report.Errors.Take(20),
                warnings = report.Warnings.Take(20),
            },
        });
    }

    [HttpPost("Key")]
    public async Task<ActionResult<object>> SetKey([FromBody] KeyRequest request, CancellationToken cancellationToken)
    {
        var key = request.ApiKey?.Trim();
        if (string.IsNullOrEmpty(key) || key.Length > 200 || key.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')))
        {
            return BadRequest(new { message = "That does not look like a TorBox API key." });
        }

        try
        {
            await _client.AccountAsync(cancellationToken, key).ConfigureAwait(false);
        }
        catch (TorBoxException ex)
        {
            return BadRequest(new { message = ex.Message });
        }

        Connect(key);
        return Ok(new { message = "Connected." });
    }

    [HttpDelete("Key")]
    public ActionResult<object> RemoveKey()
    {
        _keys.SetApiKey(null);
        _links.Forget();
        _sync.Forget();
        _cache.Clear();
        return Ok(new { message = "Disconnected. Your library files stay until you remove them." });
    }

    [HttpPost("DeviceLogin/Start")]
    public async Task<ActionResult<object>> StartDeviceLogin(CancellationToken cancellationToken)
    {
        try
        {
            var data = await _client.StartDeviceLoginAsync(cancellationToken).ConfigureAwait(false);
            return Ok(new
            {
                deviceCode = data.GetProperty("device_code").GetString(),
                code = data.GetProperty("code").GetString(),
                url = data.GetProperty("verification_url").GetString(),
                interval = data.TryGetProperty("interval", out var i) && i.TryGetInt32(out var seconds) ? Math.Max(seconds, 3) : 5,
            });
        }
        catch (Exception ex) when (ex is TorBoxException || ex is KeyNotFoundException || ex is InvalidOperationException)
        {
            return StatusCode(502, new { message = ex is TorBoxException ? ex.Message : "TorBox sent an unexpected answer." });
        }
    }

    [HttpPost("DeviceLogin/Poll")]
    public async Task<ActionResult<object>> PollDeviceLogin([FromBody] DeviceRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.DeviceCode))
        {
            return BadRequest(new { message = "No device code." });
        }

        try
        {
            var key = await _client.RedeemDeviceCodeAsync(request.DeviceCode, cancellationToken).ConfigureAwait(false);
            if (key is null)
            {
                return Ok(new { done = false });
            }

            Connect(key);
            return Ok(new { done = true });
        }
        catch (TorBoxException ex)
        {
            return StatusCode(502, new { message = ex.Message });
        }
    }

    /// <summary>Also handy for scripts that want new downloads to appear at once.</summary>
    [HttpPost("Sync")]
    public ActionResult<object> Sync()
    {
        if (_keys.ApiKey is null)
        {
            return Conflict(new { message = "Connect TorBox first." });
        }

        _background.Wake();
        return Accepted(new { message = "Sync started." });
    }

    /// <summary>Running and failed downloads, and those TorBox is about to delete.</summary>
    [HttpGet("Downloads")]
    public ActionResult<object> Downloads()
    {
        var all = _sync.Downloads;
        var soon = DateTimeOffset.UtcNow.AddDays(ExpiryDays);
        object Row(TorBoxDownload d) => new
        {
            name = d.Name,
            type = d.Kind.ToString(),
            state = d.State,
            progress = Math.Round(d.Progress * 100),
            size = d.Size,
            speed = d.Speed,
            eta = d.EtaSeconds,
            expiresAt = d.ExpiresAt,
        };
        var expiring = all.Where(d => d.Ready && d.ExpiresAt is { } at && at < soon && at > DateTimeOffset.UtcNow).OrderBy(d => d.ExpiresAt).ToList();
        var failed = all.Where(d => d.Failed).ToList();
        var running = all.Where(d => d.Running).ToList();
        return Ok(new
        {
            running = running.Take(50).Select(Row),
            failed = failed.Take(50).Select(Row),
            expiring = expiring.Take(50).Select(Row),
            runningCount = running.Count,
            failedCount = failed.Count,
            expiringCount = expiring.Count,
            expiryDays = ExpiryDays,
        });
    }

    [HttpPost("Downloads")]
    [RequestSizeLimit(16 * 1024 * 1024)]
    public async Task<ActionResult<object>> Add([FromBody] AddRequest request, CancellationToken cancellationToken)
    {
        if (_keys.ApiKey is null)
        {
            return Conflict(new { message = "Connect TorBox first." });
        }

        if (AddInput.Read(request.Link, request.FileName, request.FileData, request.Type) is not { } input)
        {
            return BadRequest(new { message = "Paste a magnet link or an http(s) link, or choose a .torrent or .nzb file (up to 10 MB)." });
        }

        try
        {
            await _client.AddAsync(input.Kind, input.Link, input.File, input.FileName, request.Password, cancellationToken).ConfigureAwait(false);
        }
        catch (TorBoxException ex)
        {
            return StatusCode(502, new { message = ex.Message });
        }

        _background.Wake();
        return Ok(new { message = input.Kind switch { DownloadKind.Torrent => "Added as a torrent.", DownloadKind.Usenet => "Added as a usenet download.", _ => "Added as a web download." } + " It appears in the library once TorBox has it." });
    }

    /// <summary>What is being streamed right now, and how much the cache saved.</summary>
    [HttpGet("Stats")]
    public ActionResult<object> Stats() => Ok(new
    {
        streams = _live.Active().Select(s => new { name = s.Name, size = s.Size, position = s.Position, bytesPerSecond = s.BytesPerSecond }),
        fromTorBox = _live.FromTorBox,
        fromCache = _live.FromCache,
        cacheBytes = _cache.Bytes,
        cacheLimit = _cache.Limit,
        preparing = _prefetch.Pending,
    });

    [HttpPost("ClearCache")]
    public ActionResult<object> ClearCache()
    {
        _cache.Clear();
        return Ok(new { message = "The cache is empty." });
    }

    [HttpPost("RemoveHeld")]
    public ActionResult<object> RemoveHeld()
    {
        _sync.ConfirmRemovals();
        _background.Wake();
        return Accepted(new { message = "Removing." });
    }

    [HttpPost("Libraries")]
    public async Task<ActionResult<object>> AddLibrary([FromQuery] string folder, [FromQuery] string library)
    {
        if (folder is not (LibraryPlanner.MoviesFolder or LibraryPlanner.ShowsFolder) || PathSafety.SanitizeName(library) is null)
        {
            return BadRequest(new { message = "Choose a folder and a valid library name." });
        }

        await _setup.AddAsync(library.Trim(), folder == LibraryPlanner.MoviesFolder ? "movies" : "tvshows", Path.Combine(Plugin.Instance!.LibraryRoot, folder)).ConfigureAwait(false);
        _ = _libraryManager.ValidateMediaLibrary(new Progress<double>(), CancellationToken.None);
        return Ok(new { message = "Added. Jellyfin is scanning now." });
    }

    [HttpPost("Switch")]
    public async Task<ActionResult<object>> Switch([FromBody] SwitchRequest request, CancellationToken cancellationToken)
    {
        if (_keys.ApiKey is null)
        {
            return Conflict(new { message = "Connect TorBox first." });
        }

        if (request.Folder is null || request.Mount is null || !Path.IsPathRooted(request.Folder) || !Path.IsPathRooted(request.Mount)
            || !Directory.Exists(request.Folder) || Path.GetPathRoot(request.Folder) == Path.GetFullPath(request.Folder) || Path.GetPathRoot(request.Mount) == Path.GetFullPath(request.Mount))
        {
            return BadRequest(new { message = "Enter the folder with the links and the folder where TorBox is mounted." });
        }

        try
        {
            // Not tied to the browser: closing the page must not stop a half finished switch.
            var r = await _switcher.RunAsync(request.Folder, request.Mount, request.Apply, request.Apply ? CancellationToken.None : cancellationToken).ConfigureAwait(false);

            // Jellyfin keeps property names as written, and the page expects these.
            return Ok(new { links = r.Links, matched = r.Matched, subtitles = r.Subtitles, unmatched = r.Unmatched, unmatchedNames = r.UnmatchedNames, watchStates = r.WatchStates, applied = r.Applied, record = r.Record });
        }
        catch (Exception ex) when (ex is TorBoxException || ex is IOException || ex is UnauthorizedAccessException)
        {
            return StatusCode(502, new { message = ex.Message });
        }
    }

    [HttpPost("Switch/Undo")]
    public async Task<ActionResult<object>> Undo([FromBody] SwitchRequest request)
    {
        var count = await _switcher.UndoAsync(request.Record ?? string.Empty, CancellationToken.None).ConfigureAwait(false);
        return count < 0 ? NotFound(new { message = "There is no record of that switch." }) : Ok(new { restored = count });
    }

    /// <summary>Reads a piece from the middle of one film, the way a player seeks.</summary>
    [HttpPost("SpeedTest")]
    public async Task<ActionResult<object>> SpeedTest(CancellationToken cancellationToken)
    {
        const int Length = 32 * 1024 * 1024;
        var root = Plugin.Instance!.LibraryRoot;
        var candidates = Directory.Exists(root) ? Directory.EnumerateFiles(root, "*.strm", SearchOption.AllDirectories).Take(500).ToList() : new List<string>();
        if (candidates.Count == 0 || _links.TryRead(await System.IO.File.ReadAllTextAsync(candidates[Random.Shared.Next(candidates.Count)], cancellationToken).ConfigureAwait(false)) is not { } file)
        {
            return Conflict(new { message = "Sync the library first." });
        }

        try
        {
            var clock = Stopwatch.StartNew();
            var url = await _links.ResolveAsync(file.Kind, file.DownloadId, file.FileId, null, true, cancellationToken).ConfigureAwait(false);
            var linkSeconds = clock.Elapsed.TotalSeconds;
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Range = new RangeHeaderValue(0, Length - 1);
            clock.Restart();
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var buffer = new byte[1 << 16];
            long total = 0;
            double? first = null;
            int read;
            while (total < Length && (read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                first ??= clock.Elapsed.TotalSeconds;
                total += read;
            }

            var seconds = Math.Max(clock.Elapsed.TotalSeconds, 0.001);
            return Ok(new { linkSeconds = Math.Round(linkSeconds, 2), seekSeconds = Math.Round(first ?? seconds, 2), megabitPerSecond = Math.Round(total * 8 / seconds / 1e6), bytes = total });
        }
        catch (Exception ex) when (ex is HttpRequestException || ex is IOException || ex is TorBoxException)
        {
            return StatusCode(502, new { message = ex is TorBoxException ? ex.Message : "The download failed." });
        }
    }

    private void Connect(string key)
    {
        _keys.SetApiKey(key);
        _links.Forget();
        _background.Wake();
    }

    private static string PlanName(int plan) => plan switch
    {
        1 => "Essential",
        2 => "Pro",
        3 => "Standard",
        _ => "Free",
    };
}
