using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using Jellyfin.Plugin.TorBoxfin.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Jellyfin.Plugin.TorBoxfin.Api;

/// <summary>
/// The .strm address is only reachable from the server, so players must ask Jellyfin for the
/// stream instead of opening it themselves. That is still the original file, without transcoding.
/// </summary>
public sealed class PlaybackInfoFilter : IResultFilter
{
    private readonly StreamLinks _links;

    public PlaybackInfoFilter(StreamLinks links)
    {
        _links = links;
    }

    public void OnResultExecuting(ResultExecutingContext context)
    {
        if (context.Result is not ObjectResult { Value: PlaybackInfoResponse response })
        {
            return;
        }

        foreach (var source in response.MediaSources)
        {
            if (_links.TryRead(source.Path) is not null)
            {
                source.SupportsDirectPlay = false;
                source.IsRemote = false;
            }
        }
    }

    public void OnResultExecuted(ResultExecutedContext context)
    {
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

    public DirectStreamFilter(StreamLinks links, ILibraryManager libraryManager)
    {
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
        if (Plugin.Instance?.Configuration.DirectFromTorBox != true)
        {
            return new RelayResult(_links, file, name);
        }

        try
        {
            var target = await _links.ResolveAsync(file.Kind, file.DownloadId, file.FileId, PublicAddress(context.HttpContext.Connection.RemoteIpAddress), false, context.HttpContext.RequestAborted).ConfigureAwait(false);
            return new RedirectResult(target.AbsoluteUri);
        }
        catch (TorBoxException)
        {
            return new RelayResult(_links, file, name);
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
