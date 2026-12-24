using System.Net;
using System.Net.Http.Headers;

namespace Jellyfin.Plugin.TorBoxfin.Services;

/// <summary>Opens parts of one TorBox file on its content servers.</summary>
public sealed class TorBoxCloudFile : ICloudFile
{
    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        ConnectTimeout = TimeSpan.FromSeconds(10),
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
        PooledConnectionLifetime = TimeSpan.FromMinutes(15),
        AutomaticDecompression = DecompressionMethods.None,
    }) { Timeout = TimeSpan.FromSeconds(30) };

    private readonly StreamLinks _links;
    private readonly (DownloadKind Kind, long DownloadId, long FileId) _file;

    public TorBoxCloudFile(StreamLinks links, (DownloadKind Kind, long DownloadId, long FileId) file)
    {
        _links = links;
        _file = file;
    }

    public string Key => KeyOf(_file);

    public static string KeyOf((DownloadKind Kind, long DownloadId, long FileId) file) => $"{(int)file.Kind}/{file.DownloadId}/{file.FileId}";

    public async Task<CloudPart> OpenAsync(long start, long? end, bool fresh, CancellationToken cancellationToken)
    {
        var response = await SendAsync(start, end, fresh, cancellationToken).ConfigureAwait(false);
        if (!fresh && response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            // The link has expired.
            response.Dispose();
            response = await SendAsync(start, end, true, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            var range = response.Content.Headers.ContentRange;
            if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
            {
                throw new RangeException(range?.Length);
            }

            var total = response.StatusCode switch
            {
                HttpStatusCode.PartialContent when range?.From == start => range.Length,
                HttpStatusCode.OK when start == 0 => response.Content.Headers.ContentLength,
                _ => null,
            };
            if (total is null)
            {
                throw new HttpRequestException($"TorBox answered with status {(int)response.StatusCode}.");
            }

            return new CloudPart(await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), total.Value, response);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private async Task<HttpResponseMessage> SendAsync(long start, long? end, bool fresh, CancellationToken cancellationToken)
    {
        var url = await _links.ResolveAsync(_file.Kind, _file.DownloadId, _file.FileId, null, fresh, cancellationToken).ConfigureAwait(false);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Range = new RangeHeaderValue(start, end);
        try
        {
            return await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new HttpRequestException("TorBox did not answer in time.");
        }
    }
}
