using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using Jellyfin.Plugin.TorBoxfin.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Jellyfin.Plugin.TorBoxfin.Api;

/// <summary>
/// The .strm address is only reachable from the server, so players must ask Jellyfin for the
/// stream instead of opening it themselves. That is still the original file, without transcoding.
/// </summary>
public sealed class PlaybackInfoFilter : IAsyncResultFilter
{
    /// <summary>Longer than reading an index usually takes.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(3);

    private readonly StreamLinks _links;
    private readonly SeekIndexService _seekIndex;
    private readonly ILibraryManager _libraryManager;

    public PlaybackInfoFilter(StreamLinks links, SeekIndexService seekIndex, ILibraryManager libraryManager)
    {
        _links = links;
        _seekIndex = seekIndex;
        _libraryManager = libraryManager;
    }

    /// <summary>
    /// Keeps players away from the local address. A source that needs no repackaging is described
    /// like a file on the server, so every player asks Jellyfin's stream address for it. Android TV
    /// cannot start a source that allows neither direct play nor comes with a TranscodingUrl.
    /// </summary>
    public static void ServeThroughJellyfin(MediaSourceInfo source)
    {
        source.IsRemote = false;
        if (source.TranscodingUrl is null)
        {
            source.Protocol = MediaProtocol.File;
        }
        else
        {
            source.SupportsDirectPlay = false;
        }
    }

    public async Task OnResultExecutionAsync(ResultExecutingContext context, ResultExecutionDelegate next)
    {
        if (context.Result is ObjectResult { Value: PlaybackInfoResponse response })
        {
            var indexes = new List<Task>();
            foreach (var source in response.MediaSources)
            {
                if (_links.TryRead(source.Path) is null)
                {
                    continue;
                }

                ServeThroughJellyfin(source);

                // Jellyfin needs the index only when it repackages the video for this player.
                if (source.TranscodingUrl is not null && Guid.TryParse(source.Id, out var id) && _libraryManager.GetItemById(id) is { } item)
                {
                    indexes.Add(_seekIndex.EnsureAsync(item));
                }
            }

            if (indexes.Count > 0)
            {
                await Task.WhenAny(Task.WhenAll(indexes), Task.Delay(Patience, context.HttpContext.RequestAborted)).ConfigureAwait(false);
            }
        }

        await next().ConfigureAwait(false);
    }
}

/// <summary>When somebody opens a film or episode, its start is loaded before they press play.</summary>
public sealed class BrowseFilter : IResultFilter
{
    private readonly ILibraryManager _libraryManager;
    private readonly PrefetchService _prefetch;

    public BrowseFilter(ILibraryManager libraryManager, PrefetchService prefetch)
    {
        _libraryManager = libraryManager;
        _prefetch = prefetch;
    }

    public void OnResultExecuting(ResultExecutingContext context)
    {
    }

    public void OnResultExecuted(ResultExecutedContext context)
    {
        if (context.Result is not ObjectResult { Value: BaseItemDto dto }
            || _libraryManager.GetItemById(dto.Id) is not { Path: { } path } item
            || !path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var position = dto.UserData?.PlaybackPositionTicks ?? 0;
        double? fraction = position > 0 && dto.RunTimeTicks > 0 ? (double)position / dto.RunTimeTicks.Value : null;
        _ = Task.Run(() => _prefetch.PrepareAsync(item, fraction));
    }
}

/// <summary>
/// Answers Jellyfin's own stream and download requests for TorBox items: either relayed through
/// the server, or with a redirect so the player loads straight from TorBox. Jellyfin has already
/// checked the request's permissions when this runs. Transcoding is left to Jellyfin.
/// </summary>
public sealed class DirectStreamFilter : IAsyncActionFilter
{
    private readonly StreamLinks _links;
    private readonly ILibraryManager _libraryManager;
    private readonly Relay _relay;

    public DirectStreamFilter(StreamLinks links, ILibraryManager libraryManager, Relay relay)
    {
        _relay = relay;
        _links = links;
        _libraryManager = libraryManager;
    }

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var result = await ResultAsync(context).ConfigureAwait(false);
        if (result is null)
        {
            await next().ConfigureAwait(false);
        }
        else
        {
            context.Result = result;
        }
    }

    private async Task<IActionResult?> ResultAsync(ActionExecutingContext context)
    {
        if (context.ActionDescriptor is not ControllerActionDescriptor action)
        {
            return null;
        }

        var request = context.HttpContext.Request;
        var download = action.ControllerName == "Library" && action.ActionName is "GetDownload" or "GetFile";
        var stream = action.ControllerName == "Videos"
            && action.ActionName.StartsWith("GetVideoStream", StringComparison.Ordinal)
            && string.Equals(request.Query["static"], "true", StringComparison.OrdinalIgnoreCase);
        if (!download && !stream)
        {
            return null;
        }

        var requested = stream && Guid.TryParse(request.Query["mediaSourceId"], out var source) ? source : (Guid?)null;
        if (requested is null && !Guid.TryParse(context.RouteData.Values["itemId"]?.ToString(), out source))
        {
            return null;
        }

        var id = requested ?? Guid.Parse(context.RouteData.Values["itemId"]!.ToString()!);

        // Jellyfin's download actions check the user's library access themselves. Answering in their
        // place must not skip that: GetItemById with a user returns nothing for hidden items.
        var item = download
            ? _libraryManager.GetItemById<BaseItem>(id, UserId(context.HttpContext.User))
            : _libraryManager.GetItemById(id);
        if (item?.Path is null || !item.Path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase) || !File.Exists(item.Path) || new FileInfo(item.Path).Length > 4096)
        {
            return null;
        }

        var url = await File.ReadAllTextAsync(item.Path, context.HttpContext.RequestAborted).ConfigureAwait(false);
        if (_links.TryRead(url) is not { } file)
        {
            return null;
        }

        var name = new Uri(url.Trim()).AbsolutePath;
        var saveAs = download ? Path.GetFileNameWithoutExtension(item.Path) + Path.GetExtension(name) : null;
        if (Plugin.Instance?.Configuration.DirectFromTorBox != true)
        {
            return _relay.Answer(file, name, saveAs);
        }

        try
        {
            var target = await _links.ResolveAsync(file.Kind, file.DownloadId, file.FileId, PublicAddress(context.HttpContext.Connection.RemoteIpAddress), false, context.HttpContext.RequestAborted).ConfigureAwait(false);
            return new RedirectResult(target.AbsoluteUri);
        }
        catch (TorBoxException)
        {
            return _relay.Answer(file, name, saveAs);
        }
    }

    /// <summary>Empty for API keys, which may see everything.</summary>
    private static Guid UserId(ClaimsPrincipal user)
        => Guid.TryParse(user.FindFirst("Jellyfin-UserId")?.Value, out var id) ? id : Guid.Empty;

    /// <summary>TorBox picks the nearest server for this address. Local addresses say nothing.</summary>
    private static string? PublicAddress(IPAddress? address)
    {
        if (address is null)
        {
            return null;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (IPAddress.IsLoopback(address) || address.IsIPv6LinkLocal || address.IsIPv6UniqueLocal)
        {
            return null;
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            if (b[0] == 10 || (b[0] == 192 && b[1] == 168) || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 100 && b[1] is >= 64 and <= 127))
            {
                return null;
            }
        }

        return address.ToString();
    }
}
