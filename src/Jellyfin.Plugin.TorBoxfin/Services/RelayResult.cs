using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.TorBoxfin.Services;

/// <summary>Passes a TorBox file on to the player byte for byte, with seeking.</summary>
public sealed class RelayResult : IActionResult
{
    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };

    private readonly StreamLinks _links;
    private readonly (DownloadKind Kind, long DownloadId, long FileId) _file;
    private readonly string _name;

    public RelayResult(StreamLinks links, (DownloadKind Kind, long DownloadId, long FileId) file, string name)
    {
        _links = links;
        _file = file;
        _name = name;
    }

    public async Task ExecuteResultAsync(ActionContext context)
    {
        var incoming = context.HttpContext.Request;
        var outgoing = context.HttpContext.Response;
        var cancellation = context.HttpContext.RequestAborted;
        try
        {
            using var response = await SendAsync(incoming, false, cancellation).ConfigureAwait(false);
            var answer = IsStale(response.StatusCode) ? await SendAsync(incoming, true, cancellation).ConfigureAwait(false) : response;
            using var owned = ReferenceEquals(answer, response) ? null : answer;

            outgoing.StatusCode = (int)answer.StatusCode;
            outgoing.ContentType = ContentType(_name);
            outgoing.ContentLength = answer.Content.Headers.ContentLength;
            outgoing.Headers.AcceptRanges = "bytes";
            if (answer.Content.Headers.ContentRange is { } contentRange)
            {
                outgoing.Headers.ContentRange = contentRange.ToString();
            }

            if (!HttpMethods.IsHead(incoming.Method))
            {
                await answer.Content.CopyToAsync(outgoing.Body, cancellation).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException || ex is IOException || ex is HttpRequestException || ex is TorBoxException)
        {
            // Usually the player stopped or skipped.
            if (!outgoing.HasStarted)
            {
                outgoing.StatusCode = StatusCodes.Status502BadGateway;
            }
        }
    }

    public static string ContentType(string name)
        => Path.GetExtension(name).ToLowerInvariant() switch
        {
            ".mp4" or ".m4v" => "video/mp4",
            ".webm" => "video/webm",
            ".mkv" => "video/x-matroska",
            ".avi" => "video/x-msvideo",
            ".ts" or ".m2ts" => "video/mp2t",
            ".mov" => "video/quicktime",
            _ => "application/octet-stream",
        };

    private static bool IsStale(HttpStatusCode status)
        => status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone;

    private async Task<HttpResponseMessage> SendAsync(HttpRequest incoming, bool fresh, CancellationToken cancellationToken)
    {
        var url = await _links.ResolveAsync(_file.Kind, _file.DownloadId, _file.FileId, null, fresh, cancellationToken).ConfigureAwait(false);
        using var request = new HttpRequestMessage(HttpMethods.IsHead(incoming.Method) ? HttpMethod.Head : HttpMethod.Get, url);
        if (RangeHeaderValue.TryParse(incoming.Headers.Range.ToString(), out var range))
        {
            request.Headers.Range = range;
        }

        return await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
    }
}
