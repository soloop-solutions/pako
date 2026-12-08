using Sef.Client;

namespace Pako.Api.Services.Sef;

public sealed class SefClientFactory(IHttpClientFactory http, SefCredentialStore credentials, SefModeOptions? options = null)
{
    public const string HttpClientName = "sef";

    public async Task<SefClient> ForCompanyAsync(Guid companyId, CancellationToken ct) =>
        options?.Mode == SefMode.Local ? ForToken(options.LocalToken!) : ForToken(await credentials.GetTokenAsync(companyId, ct));

    public SefClient ForToken(string token) => new(http.CreateClient(HttpClientName), token);

    public static IHttpClientBuilder AddHttpClient(IServiceCollection services, Uri baseUrl) =>
        services.AddHttpClient(HttpClientName, client =>
        {
            client.BaseAddress = baseUrl;
            client.Timeout = TimeSpan.FromSeconds(10);
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AllowAutoRedirect = false,
            SslOptions = new System.Net.Security.SslClientAuthenticationOptions
            {
                EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13,
            },
        }).RedactLoggedHeaders(_ => true);
}
