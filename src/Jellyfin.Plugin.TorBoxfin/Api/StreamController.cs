using Jellyfin.Plugin.TorBoxfin.Services;
using System.Net;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.TorBoxfin.Api;

/// <summary>
/// The address inside .strm files. This server itself gets the film through the relay, so that a
/// broken connection does not end a conversion. Everybody else is sent to a fresh TorBox link.
/// </summary>
[ApiController]
[Route("TorBoxfin/Stream")]
[AllowAnonymous]
public class StreamController : ControllerBase
{
    private readonly StreamLinks _links;
    private readonly Relay _relay;

    public StreamController(StreamLinks links, Relay relay)
    {
        _relay = relay;
        _links = links;
    }

    [HttpGet("{kind}/{downloadId}/{fileId}/{sig}/{name}")]
    [HttpHead("{kind}/{downloadId}/{fileId}/{sig}/{name}")]
    public Task<IActionResult> Get([FromRoute] DownloadKind kind, [FromRoute] long downloadId, [FromRoute] long fileId, [FromRoute] string sig, [FromRoute] string name, CancellationToken cancellationToken)
        => AnswerAsync(kind, downloadId, fileId, name, sig, cancellationToken);

    /// <summary>The form up to version 1.1. Files with it may be anywhere, so it keeps working.</summary>
    [HttpGet("{kind}/{downloadId}/{fileId}/{name}")]
    [HttpHead("{kind}/{downloadId}/{fileId}/{name}")]
    public Task<IActionResult> GetOld([FromRoute] DownloadKind kind, [FromRoute] long downloadId, [FromRoute] long fileId, [FromRoute] string name, [FromQuery] string? sig, CancellationToken cancellationToken)
        => AnswerAsync(kind, downloadId, fileId, name, sig, cancellationToken);

    private async Task<IActionResult> AnswerAsync(DownloadKind kind, long downloadId, long fileId, string name, string? sig, CancellationToken cancellationToken)
    {
        if (!_links.IsValid(kind, downloadId, fileId, sig))
        {
            return NotFound();
        }

        if (HttpContext.Connection.RemoteIpAddress is { } address && IPAddress.IsLoopback(address))
        {
            return _relay.Answer((kind, downloadId, fileId), name);
        }

        try
        {
            var url = await _links.ResolveAsync(kind, downloadId, fileId, null, false, cancellationToken).ConfigureAwait(false);
            return Redirect(url.AbsoluteUri);
        }
        catch (TorBoxException ex)
        {
            return StatusCode(502, ex.Message);
        }
    }
}
