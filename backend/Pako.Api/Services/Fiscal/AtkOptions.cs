using Pako.Fiscal.Xk;

namespace Pako.Api.Services.Fiscal;

public sealed class AtkOptions
{
    public const string TestHost = "fiskalizimi-test.atk-ks.org";
    public const string DefaultTestUrl = "https://" + TestHost + "/";

    public ulong ApplicationId { get; init; } = 1UL;
    public Uri BaseUrl { get; init; } = new(DefaultTestUrl);
    public SignatureEncoding SignatureEncoding { get; init; } = SignatureEncoding.Der;

    public static AtkOptions From(IConfiguration config, bool strict)
    {
        var problems = new List<string>();
        var rawId = config["ATK_APPLICATION_ID"];
        ulong applicationId = 1UL;
        if (!string.IsNullOrWhiteSpace(rawId))
        {
            if (!ulong.TryParse(rawId, out applicationId) || applicationId == 0) problems.Add("ATK_APPLICATION_ID must be a positive number.");
        }
        else if (strict)
        {
            problems.Add("ATK_APPLICATION_ID is required.");
        }

        var rawUrl = config["ATK_BASE_URL"];
        var baseUrl = new Uri(DefaultTestUrl);
        if (!string.IsNullOrWhiteSpace(rawUrl))
        {
            var url = rawUrl.Trim();
            if (!url.EndsWith('/')) url += "/";
            if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed)) problems.Add("ATK_BASE_URL is not a valid URL.");
            else
            {
                baseUrl = parsed;
                if (strict && parsed.Scheme != Uri.UriSchemeHttps) problems.Add("ATK_BASE_URL must use https.");
                if (strict && parsed.Host.Equals(TestHost, StringComparison.OrdinalIgnoreCase)) problems.Add("ATK_BASE_URL points at ATK's test environment.");
            }
        }
        else if (strict)
        {
            problems.Add("ATK_BASE_URL is required.");
        }

        if (problems.Count > 0) throw new InvalidOperationException("ATK fiscalization is misconfigured: " + string.Join(" ", problems));

        return new AtkOptions
        {
            ApplicationId = applicationId,
            BaseUrl = baseUrl,
            SignatureEncoding = string.Equals(config["ATK_SIGNATURE_ENCODING"], "P1363", StringComparison.OrdinalIgnoreCase)
                ? SignatureEncoding.IeeeP1363 : SignatureEncoding.Der,
        };
    }
}
