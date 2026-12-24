using System.Net.Http.Headers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.TorBoxfin.Services;

/// <summary>Everything needed to answer a player with a TorBox file.</summary>
public sealed class Relay
{
    private readonly StreamLinks _links;
    private readonly StartCache _cache;
    private readonly LiveStreams _live;

    public Relay(StreamLinks links, StartCache cache, LiveStreams live)
    {
        _links = links;
        _cache = cache;
        _live = live;
    }

    /// <param name="downloadName">Set to have browsers save the file under this name.</param>
    public IActionResult Answer((DownloadKind Kind, long DownloadId, long FileId) file, string name, string? downloadName = null)
        => new RelayResult(new TorBoxCloudFile(_links, file), _cache, _live, name, _links.NameOf(file) ?? name, downloadName);
}

/// <summary>Passes a TorBox file on to the player byte for byte, with seeking.</summary>
public sealed class RelayResult : IActionResult
{
    private readonly ICloudFile _file;
    private readonly StartCache _cache;
    private readonly LiveStreams _live;
    private readonly string _name;
    private readonly string _title;
    private readonly string? _downloadName;

    public RelayResult(ICloudFile file, StartCache cache, LiveStreams live, string name, string title, string? downloadName)
    {
        _file = file;
        _cache = cache;
        _live = live;
        _name = name;
        _title = title;
        _downloadName = downloadName;
    }

    public async Task ExecuteResultAsync(ActionContext context)
    {
        var incoming = context.HttpContext.Request;
        var outgoing = context.HttpContext.Response;
        var cancellation = context.HttpContext.RequestAborted;
        CloudPart? opened = null;
        try
        {
            var head = HttpMethods.IsHead(incoming.Method);
            var range = Range(incoming.Headers.Range.ToString());
            var total = _cache.Total(_file.Key);
            if (total is null)
            {
                // The first answer also tells the size. Only a range counted from the end needs it before.
                var direct = !head && range is not { From: null };
                opened = await OpenAsync(direct ? range?.From ?? 0 : 0, direct ? range?.To : 0, cancellation).ConfigureAwait(false);
                total = opened.Total;
                if (!direct)
                {
                    opened.Dispose();
                    opened = null;
                }
            }

            var start = range is null ? 0 : range.From ?? Math.Max(0, total.Value - range.To!.Value);
            var end = range is { From: not null, To: { } to } ? Math.Min(to, total.Value - 1) : total.Value - 1;
            if (start > end && total > 0)
            {
                throw new RangeException(total);
            }

            outgoing.StatusCode = range is null ? StatusCodes.Status200OK : StatusCodes.Status206PartialContent;
            outgoing.ContentType = ContentType(_name);
            outgoing.ContentLength = end - start + 1;
            outgoing.Headers.AcceptRanges = "bytes";
            if (range is not null)
            {
                outgoing.Headers.ContentRange = new ContentRangeHeaderValue(start, end, total.Value).ToString();
            }

            if (_downloadName is not null)
            {
                var disposition = new Microsoft.Net.Http.Headers.ContentDispositionHeaderValue("attachment");
                disposition.SetHttpFileName(_downloadName);
                outgoing.Headers.ContentDisposition = disposition.ToString();
            }

            if (head || total == 0)
            {
                return;
            }

            using var live = _live.Begin(_file.Key, _title, total.Value, start);
            var first = opened;
            opened = null;
            await new CloudStream(_file, _cache) { Progress = live.Count }.CopyAsync(start, end, first, outgoing.Body, cancellation).ConfigureAwait(false);
        }
        catch (RangeException ex) when (!outgoing.HasStarted)
        {
            outgoing.Clear();
            outgoing.StatusCode = StatusCodes.Status416RangeNotSatisfiable;
            if (ex.Total is { } size)
            {
                outgoing.Headers.ContentRange = "bytes */" + size;
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException || ex is IOException || ex is HttpRequestException || ex is TorBoxException || ex is TimeoutException || ex is RangeException)
        {
            // Usually the player stopped or skipped.
            if (!outgoing.HasStarted)
            {
                outgoing.Clear();
                outgoing.StatusCode = StatusCodes.Status502BadGateway;
            }
            else if (!cancellation.IsCancellationRequested)
            {
                // Closing the connection tells the player that something is missing, so that it asks again.
                context.HttpContext.Abort();
            }
        }
        finally
        {
            opened?.Dispose();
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

    private static RangeItemHeaderValue? Range(string header)
        => RangeHeaderValue.TryParse(header, out var value) && value.Unit == "bytes" && value.Ranges.Count == 1 ? value.Ranges.First() : null;

    private async Task<CloudPart> OpenAsync(long start, long? end, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await _file.OpenAsync(start, end, attempt > 1, cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException) when (attempt < 3)
            {
                await Task.Delay(300 * attempt, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
