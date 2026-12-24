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

/// <summary>The few parts of the official TorBox API (https://api-docs.torbox.app) that are needed here. </summary>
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
        => (await ListAllAsync(cancellationToken).ConfigureAwait(false)).Files;

    /// <summary>The finished files and every download with its state, from one listing.</summary>
    public async Task<(List<TorBoxFile> Files, List<TorBoxDownload> Downloads)> ListAllAsync(CancellationToken cancellationToken)
    {
        var files = new List<TorBoxFile>();
        var downloads = new List<TorBoxDownload>();
        for (var offset = 0; ; offset += PageSize)
        {
            var data = await SendAsync(Get($"downloads/mylist?files=true&bypass_cache=true&limit={PageSize}&offset={offset}", Key), cancellationToken).ConfigureAwait(false);
            if (data.ValueKind != JsonValueKind.Array)
            {
                throw new TorBoxException("TorBox sent a list in an unexpected form.");
            }

            files.AddRange(Parse(data));
            downloads.AddRange(ParseDownloads(data));
            if (data.GetArrayLength() < PageSize)
            {
                return (files, downloads);
            }
        }
    }

    public static IEnumerable<TorBoxDownload> ParseDownloads(JsonElement list)
    {
        foreach (var item in list.EnumerateArray())
        {
            if (Kind(item) is not { } kind || !item.TryGetProperty("id", out var id) || !id.TryGetInt64(out var number))
            {
                continue;
            }

            yield return new TorBoxDownload(
                kind,
                number,
                Text(item, "name") ?? number.ToString(),
                Text(item, "download_state") ?? string.Empty,
                Math.Clamp(Number(item, "progress") ?? 0, 0, 1),
                (long)(Number(item, "size") ?? 0),
                (long)(Number(item, "download_speed") ?? 0),
                Number(item, "eta") is { } eta && eta > 0 ? (long)eta : null,
                Flag(item, "download_present"),
                DateTimeOffset.TryParse(Text(item, "expires_at"), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var expires) ? expires : null);
        }
    }

    /// <summary>Adds a magnet link, a link or a .torrent or .nzb file to the account.</summary>
    public async Task AddAsync(DownloadKind kind, string? link, byte[]? file, string? fileName, string? password, CancellationToken cancellationToken)
    {
        var (route, field) = kind switch
        {
            DownloadKind.Torrent => ("torrents/createtorrent", "magnet"),
            DownloadKind.Usenet => ("usenet/createusenetdownload", "link"),
            _ => ("webdl/createwebdownload", "link"),
        };
        HttpContent content;
        if (kind == DownloadKind.WebDl)
        {
            var fields = new Dictionary<string, string> { [field] = link ?? throw new TorBoxException("A web download needs a link.") };
            if (!string.IsNullOrEmpty(password))
            {
                fields["password"] = password;
            }

            content = new FormUrlEncodedContent(fields);
        }
        else
        {
            var form = new MultipartFormDataContent();
            if (file is not null)
            {
                form.Add(new ByteArrayContent(file), "file", fileName ?? "upload");
            }
            else
            {
                form.Add(new StringContent(link ?? throw new TorBoxException("There is nothing to add.")), field);
            }

            if (!string.IsNullOrEmpty(password) && kind == DownloadKind.Usenet)
            {
                form.Add(new StringContent(password), "password");
            }

            content = form;
        }

        var request = new HttpRequestMessage(HttpMethod.Post, _base + route) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Key);
        await SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    public static IEnumerable<TorBoxFile> Parse(JsonElement list)
    {
        foreach (var item in list.EnumerateArray())
        {
            var kind = Kind(item);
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

    private static DownloadKind? Kind(JsonElement item) => Text(item, "download_type") switch
    {
        "torrent" => DownloadKind.Torrent,
        "usenet" => DownloadKind.Usenet,
        "webdl" => DownloadKind.WebDl,
        _ => null,
    };

    private static double? Number(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetDouble() : null;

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
