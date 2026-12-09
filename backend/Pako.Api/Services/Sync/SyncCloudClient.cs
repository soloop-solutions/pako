using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Pako.Api.Contracts;
using Pako.Api.Sync;

namespace Pako.Api.Services.Sync;

public sealed record CloudReply<T>(HttpStatusCode? Status, T? Body, string? Code)
{
    public bool Reached => Status is not null;
    public bool Ok => Status is { } s && (int)s is >= 200 and < 300;
}

public sealed class SyncCloudClient(HttpClient http, SyncOptions options)
{
    public const string EventsPath = "api/sync/events";
    public const string EpochsPath = "api/sync/epochs";
    public const string MasterPath = "api/sync/master";
    public const string HeartbeatPath = "api/sync/heartbeat";
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan MaxTimeout = TimeSpan.FromMinutes(10);
    private const long BytesPerExtraSecond = 102_400;

    public static TimeSpan RequestTimeout(long bodyBytes)
    {
        var timeout = Timeout + TimeSpan.FromSeconds(bodyBytes / BytesPerExtraSecond);
        return timeout < MaxTimeout ? timeout : MaxTimeout;
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static void Register(IServiceCollection services, SyncOptions options) =>
        services.AddHttpClient<SyncCloudClient>(client =>
        {
            client.BaseAddress = options.CloudUrl;
            client.Timeout = MaxTimeout;
        }).ConfigurePrimaryHttpMessageHandler(CreatePrimaryHandler).RedactLoggedHeaders(_ => true);

    public static SocketsHttpHandler CreatePrimaryHandler() => new()
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        AllowAutoRedirect = false,
        SslOptions = new System.Net.Security.SslClientAuthenticationOptions
        {
            EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13,
        },
    };

    public Task<CloudReply<SyncEventsResponse>> PostEventsAsync(SyncEventsRequest request, CancellationToken ct) =>
        PostAsync<SyncEventsResponse>(EventsPath, request, ct);

    public Task<CloudReply<object>> OpenEpochAsync(OpenEpochRequest request, CancellationToken ct) =>
        PostAsync<object>(EpochsPath, request, ct);

    public Task<CloudReply<object>> PostHeartbeatAsync(HeartbeatRequest request, CancellationToken ct) =>
        PostAsync<object>(HeartbeatPath, request, ct);

    public Task<CloudReply<MasterDataResponse>> GetMasterAsync(long cursor, CancellationToken ct) =>
        SendAsync<MasterDataResponse>(new HttpRequestMessage(HttpMethod.Get, $"{MasterPath}?cursor={cursor.ToString(System.Globalization.CultureInfo.InvariantCulture)}"), Timeout, ct);

    private Task<CloudReply<T>> PostAsync<T>(string path, object body, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(body, body.GetType(), Json);
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        return SendAsync<T>(new HttpRequestMessage(HttpMethod.Post, path) { Content = content }, RequestTimeout(bytes.Length), ct);
    }

    private async Task<CloudReply<T>> SendAsync<T>(HttpRequestMessage message, TimeSpan timeout, CancellationToken ct)
    {
        using var request = message;
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.HomeToken);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        try
        {
            using var response = await http.SendAsync(request, limit.Token);
            if (!response.IsSuccessStatusCode) return new CloudReply<T>(response.StatusCode, default, await CodeAsync(response, limit.Token));
            if (response.StatusCode == HttpStatusCode.NoContent || typeof(T) == typeof(object)) return new CloudReply<T>(response.StatusCode, default, null);
            try
            {
                return new CloudReply<T>(response.StatusCode, await response.Content.ReadFromJsonAsync<T>(Json, limit.Token), null);
            }
            catch (JsonException)
            {
                return new CloudReply<T>(response.StatusCode, default, null);
            }
        }
        catch (HttpRequestException)
        {
            return new CloudReply<T>(null, default, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new CloudReply<T>(null, default, null);
        }
    }

    private static async Task<string?> CodeAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var raw = await response.Content.ReadAsStringAsync(ct);
            if (string.IsNullOrWhiteSpace(raw)) return null;
            using var doc = JsonDocument.Parse(raw);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("code", out var code)
                && code.ValueKind == JsonValueKind.String
                ? code.GetString()
                : null;
        }
        catch (Exception e) when (e is JsonException or HttpRequestException)
        {
            return null;
        }
    }
}
