using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace Jellyfin.Plugin.TorBoxfin.Services;

/// <summary>Message is safe to show: it never contains the key or a download link.</summary>
public sealed class TorBoxException : Exception
{
    public TorBoxException(string message, HttpStatusCode? status = null)
        : base(message)
    {
        Status = status;
    }

    public HttpStatusCode? Status { get; }
}

/// <summary>The few parts of the official TorBox API (https://api-docs.torbox.app) that are needed here. Read only.</summary>
public sealed class TorBoxClient
{
    private const int PageSize = 1000;

    private readonly HttpClient _http;
    private readonly KeyStore _keys;
    private readonly string _base;

    public TorBoxClient(KeyStore keys)
        : this(keys, new HttpClient { Timeout = TimeSpan.FromSeconds(100) }, Environment.GetEnvironmentVariable("TORBOXFIN_API_BASE"))
    {
    }

    internal TorBoxClient(KeyStore keys, HttpClient http, string? baseUrl = null)
    {
        _keys = keys;
        _http = http;
        _base = (string.IsNullOrWhiteSpace(baseUrl) ? "https://api.torbox.app" : baseUrl.TrimEnd('/')) + "/v1/api/";
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("TorBoxfin/" + (typeof(TorBoxClient).Assembly.GetName().Version?.ToString(3) ?? "1"));
    }

    private string Key => _keys.ApiKey ?? throw new TorBoxException("No TorBox account is connected yet.");

    public async Task<Account> AccountAsync(CancellationToken cancellationToken, string? key = null)
    {
        var data = await SendAsync(Get("user/me", key ?? Key), cancellationToken).ConfigureAwait(false);
        return new Account(
            data.TryGetProperty("plan", out var plan) && plan.TryGetInt32(out var number) ? number : 0,
            Text(data, "email"),
            DateTimeOffset.TryParse(Text(data, "premium_expires_at"), out var until) ? until : null);
    }

    /// <summary>Every finished file of the account. Throws instead of returning a partial list.</summary>
    public async Task<List<TorBoxFile>> ListAsync(CancellationToken cancellationToken)
    {
        var files = new List<TorBoxFile>();
        for (var offset = 0; ; offset += PageSize)
        {
            var data = await SendAsync(Get($"downloads/mylist?files=true&bypass_cache=true&limit={PageSize}&offset={offset}", Key), cancellationToken).ConfigureAwait(false);
            if (data.ValueKind != JsonValueKind.Array)
            {
                throw new TorBoxException("TorBox sent a list in an unexpected form.");
            }

            files.AddRange(Parse(data));
            if (data.GetArrayLength() < PageSize)
            {
                return files;
            }
        }
    }

    public static IEnumerable<TorBoxFile> Parse(JsonElement list)
    {
        foreach (var item in list.EnumerateArray())
        {
            DownloadKind? kind = Text(item, "download_type") switch
            {
                "torrent" => DownloadKind.Torrent,
                "usenet" => DownloadKind.Usenet,
                "webdl" => DownloadKind.WebDl,
                _ => null,
            };
            if (kind is null || !Flag(item, "download_present") || !item.TryGetProperty("files", out var entries) || entries.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            var id = item.GetProperty("id").GetInt64();
            var name = Text(item, "name") ?? id.ToString();
            foreach (var file in entries.EnumerateArray())
            {
                var path = Text(file, "name") ?? Text(file, "short_name");
                if (path is null || Flag(file, "infected"))
                {
                    continue;
                }

                var size = file.TryGetProperty("size", out var s) && s.TryGetInt64(out var bytes) ? bytes : 0;
                yield return new TorBoxFile(kind.Value, id, file.GetProperty("id").GetInt64(), name, path.Trim('/'), size);
            }
        }
    }

    /// <summary>A fresh CDN link. TorBox lets a download start within three hours of this.</summary>
    public async Task<Uri> LinkAsync(DownloadKind kind, long downloadId, long fileId, string? userIp, CancellationToken cancellationToken)
    {
        var (route, parameter) = kind switch
        {
            DownloadKind.Torrent => ("torrents", "torrent_id"),
            DownloadKind.Usenet => ("usenet", "usenet_id"),
            _ => ("webdl", "web_id"),
        };
        var key = Key;
        var url = $"{route}/requestdl?token={Uri.EscapeDataString(key)}&{parameter}={downloadId}&file_id={fileId}";
        if (!string.IsNullOrEmpty(userIp))
        {
            url += "&user_ip=" + Uri.EscapeDataString(userIp);
        }

        var data = await SendAsync(Get(url, key), cancellationToken).ConfigureAwait(false);
        return Uri.TryCreate(data.ValueKind == JsonValueKind.String ? data.GetString() : null, UriKind.Absolute, out var link) && (link.Scheme == Uri.UriSchemeHttps || link.Scheme == Uri.UriSchemeHttp)
            ? link
            : throw new TorBoxException("TorBox sent no download link for this file.");
    }

    public async Task<JsonElement> StartDeviceLoginAsync(CancellationToken cancellationToken)
        => await SendAsync(new HttpRequestMessage(HttpMethod.Get, _base + "user/auth/device/start?app=TorBoxfin"), cancellationToken).ConfigureAwait(false);

    /// <summary>The key once the user has approved the code, null while TorBox is still waiting.</summary>
    public async Task<string?> RedeemDeviceCodeAsync(string deviceCode, CancellationToken cancellationToken)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, _base + "user/auth/device/token") { Content = JsonContent.Create(new Dictionary<string, string> { ["device_code"] = deviceCode }) };
        try
        {
            var data = await SendAsync(request, cancellationToken).ConfigureAwait(false);
            return Text(data, "access_token");
        }
        catch (TorBoxException ex) when (ex.Status == HttpStatusCode.BadRequest)
        {
            return null;
        }
    }

    private HttpRequestMessage Get(string relative, string key)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, _base + relative);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return request;
    }

    private async Task<JsonElement> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using (request)
        {
            try
            {
                using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    throw new TorBoxException("TorBox asks to slow down. Try again in a minute.", response.StatusCode);
                }

                JsonElement body;
                try
                {
                    body = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken).ConfigureAwait(false);
                }
                catch (JsonException)
                {
                    throw new TorBoxException($"TorBox answered with status {(int)response.StatusCode}.", response.StatusCode);
                }

                if (!response.IsSuccessStatusCode || !Flag(body, "success"))
                {
                    throw new TorBoxException(Text(body, "detail") ?? $"TorBox answered with status {(int)response.StatusCode}.", response.StatusCode);
                }

                return body.TryGetProperty("data", out var data) ? data : default;
            }
            catch (HttpRequestException ex)
            {
                // Only the kind of failure: the full message can name the request, which may carry the key.
                throw new TorBoxException("TorBox could not be reached (" + ex.HttpRequestError + ").");
            }
            catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TorBoxException("TorBox did not answer in time.");
            }
        }
    }

    private static string? Text(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool Flag(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
}
