using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Sef.Contracts;

namespace Sef.Client;

public sealed record SefIssueResult(CouponResponse Coupon, bool Replayed);

public sealed class SefUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

public sealed class SefProblemException(string code, int status, string message) : Exception(message)
{
    public string Code { get; } = code;

    public int Status { get; } = status;
}

public sealed class SefClient(HttpClient http, string? bearerToken = null)
{
    private static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;

    public async Task<SefIssueResult> IssueCouponAsync(IssueCouponRequest request, CancellationToken ct)
    {
        var (status, coupon) = await SendAsync<CouponResponse>(HttpMethod.Post, "v1/coupons", request, ct);
        return new SefIssueResult(coupon, status == HttpStatusCode.OK);
    }

    public async Task<CouponResponse> GetCouponAsync(Guid id, CancellationToken ct) =>
        (await SendAsync<CouponResponse>(HttpMethod.Get, $"v1/coupons/{id}", null, ct)).Body;

    public async Task<CouponResponse> GetCouponByKeyAsync(string idempotencyKey, CancellationToken ct) =>
        (await SendAsync<CouponResponse>(HttpMethod.Get, $"v1/coupons/by-key/{Uri.EscapeDataString(idempotencyKey)}", null, ct)).Body;

    public async Task<CouponListResponse> ListCouponsAsync(DateTimeOffset from, DateTimeOffset to, int page, int pageSize, CancellationToken ct) =>
        (await SendAsync<CouponListResponse>(HttpMethod.Get,
            $"v1/coupons?from={Uri.EscapeDataString(from.ToUniversalTime().ToString("O"))}&to={Uri.EscapeDataString(to.ToUniversalTime().ToString("O"))}&page={page}&pageSize={pageSize}",
            null, ct)).Body;

    public async Task<RejectedCouponListResponse> ListRejectedAsync(CancellationToken ct) =>
        (await SendAsync<RejectedCouponListResponse>(HttpMethod.Get, "v1/coupons/rejected", null, ct)).Body;

    public async Task<CouponResponse> RetryCouponAsync(Guid id, CancellationToken ct) =>
        (await SendAsync<CouponResponse>(HttpMethod.Post, $"v1/coupons/{id}/retry", null, ct)).Body;

    public async Task<OutboxStatusResponse> GetOutboxStatusAsync(CancellationToken ct) =>
        (await SendAsync<OutboxStatusResponse>(HttpMethod.Get, "v1/outbox/status", null, ct)).Body;

    public async Task<TenantResponse> GetTenantAsync(CancellationToken ct) =>
        (await SendAsync<TenantResponse>(HttpMethod.Get, "v1/tenant", null, ct)).Body;

    public async Task<TenantResponse> BindLocalTenantAsync(Guid tenantId, CancellationToken ct) =>
        (await SendAsync<TenantResponse>(HttpMethod.Put, "v1/local/tenant", new LocalTenantRequest(tenantId), ct)).Body;

    public async Task<IReadOnlyList<RegisterResponse>> ListRegistersAsync(CancellationToken ct) =>
        (await SendAsync<RegisterResponse[]>(HttpMethod.Get, "v1/registers", null, ct)).Body;

    public async Task<RegisterResponse> CreateRegisterAsync(CreateRegisterRequest request, CancellationToken ct) =>
        (await SendAsync<RegisterResponse>(HttpMethod.Post, "v1/registers", request, ct)).Body;

    public async Task<VerifyRegisterResponse> VerifyRegisterAsync(Guid id, CancellationToken ct) =>
        (await SendAsync<VerifyRegisterResponse>(HttpMethod.Post, $"v1/registers/{id}/verify", null, ct)).Body;

    public async Task<RegisterResponse> OnboardRegisterAsync(Guid id, OnboardRegisterRequest request, CancellationToken ct) =>
        (await SendAsync<RegisterResponse>(HttpMethod.Post, $"v1/registers/{id}/onboard", request, ct)).Body;

    public async Task<RegisterResponse> UploadCertificateAsync(Guid id, UploadCertificateRequest request, CancellationToken ct) =>
        (await SendAsync<RegisterResponse>(HttpMethod.Put, $"v1/registers/{id}/certificate", request, ct)).Body;

    public async Task<RegisterResponse> SetNumberingFloorAsync(Guid registerId, NumberingFloorRequest request, CancellationToken ct) =>
        (await SendAsync<RegisterResponse>(HttpMethod.Put, $"v1/registers/{registerId}/numbering-floor", request, ct)).Body;

    private async Task<(HttpStatusCode Status, T Body)> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        HttpStatusCode status;
        string text;
        try
        {
            using var request = new HttpRequestMessage(method, path);
            if (bearerToken is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
            if (body is not null) request.Content = JsonContent.Create(body, body.GetType(), options: Json);
            using var response = await http.SendAsync(request, ct);
            status = response.StatusCode;
            text = await response.Content.ReadAsStringAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
        {
            throw new SefUnavailableException($"The SEF could not be reached ({method} {path}).", ex);
        }

        var code = (int)status;
        if (code is >= 200 and < 300)
        {
            return (status, Parse<T>(text) ?? throw new SefUnavailableException($"The SEF answered {code} without a readable body ({method} {path})."));
        }
        if (Parse<ProblemResponse>(text) is { Code.Length: > 0 } problem)
        {
            throw new SefProblemException(problem.Code, code, problem.Message);
        }
        if (code >= 500 || status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests)
        {
            throw new SefUnavailableException($"The SEF answered {code} ({method} {path}).");
        }
        var fallback = status switch
        {
            HttpStatusCode.Unauthorized => ProblemCodes.Unauthorized,
            HttpStatusCode.Forbidden => ProblemCodes.Forbidden,
            HttpStatusCode.NotFound => ProblemCodes.NotFound,
            _ => ProblemCodes.Validation,
        };
        throw new SefProblemException(fallback, code, $"The SEF answered {code} ({method} {path}).");
    }

    private static T? Parse<T>(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return default;
        try
        {
            return JsonSerializer.Deserialize<T>(text, Json);
        }
        catch (JsonException)
        {
            return default;
        }
    }
}
