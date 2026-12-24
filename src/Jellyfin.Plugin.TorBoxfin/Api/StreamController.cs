using Jellyfin.Plugin.TorBoxfin.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.TorBoxfin.Api;

/// <summary>The address inside .strm files. It answers with a redirect to a fresh TorBox link.</summary>
[ApiController]
[Route("TorBoxfin/Stream")]
[AllowAnonymous]
public class StreamController : ControllerBase
{
    private readonly StreamLinks _links;

    public StreamController(StreamLinks links)
    {
        _links = links;
    }

    [HttpGet("{kind}/{downloadId}/{fileId}/{name}")]
    [HttpHead("{kind}/{downloadId}/{fileId}/{name}")]
    public async Task<ActionResult> Get([FromRoute] DownloadKind kind, [FromRoute] long downloadId, [FromRoute] long fileId, [FromRoute] string name, [FromQuery] string? sig, CancellationToken cancellationToken)
    {
        if (!_links.IsValid(kind, downloadId, fileId, sig))
        {
            return NotFound();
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
